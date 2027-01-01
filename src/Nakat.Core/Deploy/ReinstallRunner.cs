using System.Text.RegularExpressions;
using Nakat.Core.Common;
using Nakat.Core.Disks;
using Nakat.Core.Native;
using Nakat.Core.Wim;

namespace Nakat.Core.Deploy;

/// <summary>Прежняя Windows возвращена на место после ошибки.</summary>
public sealed class RolledBackException(string message, Exception inner) : Exception(message, inner);

/// <summary>
/// Переустановка поверх, выполняется в WinPE. Порядок выбран так, чтобы старая Windows не терялась:
/// сначала она переносится в Windows.old (это переименование, секунды), затем рядом распаковывается новая.
/// При ошибке всё переносится обратно. При отключении питания WinPE запустится снова и продолжит.
/// </summary>
public sealed class ReinstallRunner(ReinstallPlan plan, string? storageDrivers, Action<JobProgress>? onProgress, Action<string>? onLog, Func<bool>? lastChance = null)
{
    public static readonly IReadOnlyList<JobStep> Steps =
    [
        new("Поиск диска и проверка образа", 3), new("Перенос старой Windows", 3), new("Распаковка Windows", 76), new("Драйверы", 8), new("Загрузчик", 4), new("Уборка", 6),
    ];

    /// <summary>Папки самой Windows. Остальные папки пользователя в корне диска остаются на месте, как и при установке от Microsoft.</summary>
    static readonly string[] SystemFolders =
    [
        "Windows", "Program Files", "Program Files (x86)", "Program Files (Arm)", "ProgramData", "Users", "PerfLogs", "Recovery", "inetpub",
        "Documents and Settings", "$Recycle.Bin", "$WinREAgent", "$WINDOWS.~BT", "$Windows.~WS", "$GetCurrent", "$SysReset", "Config.Msi", "MSOCache", "OneDriveTemp",
    ];

    /// <summary>В режиме «удалить всё» не трогаем рабочую папку, служебную папку тома и загрузчик: на старых ПК с BIOS он лежит прямо на диске C:.</summary>
    static readonly string[] NeverMove = [ReinstallPlan.Folder, "System Volume Information", "Boot", "bootmgr", "BOOTNXT", "BOOTSECT.BAK"];

    static readonly string[] PagingFiles = ["pagefile.sys", "swapfile.sys", "hiberfil.sys", "DumpStack.log", "DumpStack.log.tmp", "bootTel.dat"];

    readonly JobReporter _report = new(Steps, onProgress, onLog);
    string _root = "", _work = "", _system = "";

    string StateFile => Path.Combine(_work, "state.txt");

    public void Run(CancellationToken ct)
    {
        Privileges.EnableAll();
        _report.Begin(0, T("Ищу системный диск"));
        Locate(ct);
        // Питание пропало посреди отката: доводим до конца его, а не установку, иначе новые файлы легли бы поверх возвращённой Windows.
        if (ReadState() is { Phase: "rollback" } unfinished)
        {
            Rollback(unfinished.Old);
            throw new RolledBackException(T("Прошлая установка прервалась с ошибкой. Прежняя Windows возвращена на место."), new IOException(T("Откат продолжен после сбоя питания.")));
        }
        string imagePath = Path.Combine(_work, plan.ImageFile);
        using (WindowsImage image = WindowsImage.Open(imagePath))
        {
            WimImageInfo edition = image.Editions.FirstOrDefault(e => e.Index == plan.ImageIndex && e.DisplayName == plan.EditionName)
                ?? throw new InvalidDataException(T("Образ не совпадает с тем, который был выбран."));
            _report.Log(F($"Образ: {edition.DisplayName}, сборка {edition.Build}"));
            _ = image.Wim!.LoadMetadata(edition.Index);

            // Всё, что выше, ничего не меняло: при ошибке компьютер просто загрузится в прежнюю Windows.
            // Последняя возможность передумать. Прерванную установку продолжаем без вопросов: старая система уже перенесена.
            if (!File.Exists(StateFile) && lastChance?.Invoke() == false)
            {
                RemovePeEntries();
                TryDelete(_work);
                throw new OperationCanceledException(T("Переустановка отменена."));
            }
            _report.Begin(1, T("Переношу прежнюю Windows"));
            string old = PrepareMove(out bool alreadyMoved);
            try
            {
                if (!alreadyMoved) MoveOld(old);
                _report.Begin(2);
                DeploySteps.Apply(image.Wim!, edition.Index, _root, _report, ct);
                DeploySteps.WriteAnswerFile(_root, plan.Setup, plan.Architecture, plan.Language, _report);
                string payload = Path.Combine(_work, ReinstallPlan.Payload);
                if (Directory.Exists(payload)) PlaybookFiles.CopyTo(payload, _root);

                string drivers = Path.Combine(_work, "drivers");
                _report.Begin(3, Directory.Exists(drivers) ? T("Добавляю драйверы") : "");
                if (Directory.Exists(drivers)) DeploySteps.AddDrivers(_root, drivers, _report, ct);

                _report.Begin(4, T("Записываю загрузчик"));
                WriteBoot();
            }
            catch (Exception e)
            {
                _report.Log(T("ОШИБКА: ") + e);
                Rollback(old);
                throw new RolledBackException(T("Новая Windows не установлена, прежняя возвращена на место. ") + e.Message, e);
            }
        }

        // Новая система уже загружается сама. Ошибки уборки её не портят.
        _report.Begin(5, T("Убираю временные файлы"));
        CleanUp();
        _report.Finish();
    }

    // ------------------------------------------------ Поиск дисков

    void Locate(CancellationToken ct)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        int stage = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            IReadOnlyList<DiskInfo> disks = DiskService.GetDisks();
            if (plan.Os.Find(disks) is { } os && plan.System.Find(disks) is { } system)
            {
                _root = DiskService.AssignLetter(os.Volume, "CWVUTRQPONMLKJIHGFED") + "\\";
                _work = Path.Combine(_root, ReinstallPlan.Folder);
                if (!File.Exists(Path.Combine(_work, plan.ImageFile))) throw new IOException(F($"На диске {_root} нет подготовленного образа."));
                _system = DiskService.AssignLetter(DiskService.ReadVolume(system.Volume.GuidPath)!, "SYZTRQPONMLKJIHGFED");
                _report.Log(F($"Windows на диске {os.Disk.Number} ({os.Disk.Model}) → {_root}, загрузочный раздел → {_system}"));
                return;
            }

            // Диск не виден: контроллеру нужен драйвер, который мы взяли из прежней Windows.
            if (stage == 0 && storageDrivers is not null && Directory.Exists(storageDrivers))
                foreach (string inf in Directory.EnumerateFiles(storageDrivers, "*.inf", SearchOption.AllDirectories))
                    _report.Log(F($"Загружаю драйвер {Path.GetFileName(inf)}: код {SystemTool.Run("drvload.exe", [inf]).ExitCode}"));
            else if (stage == 1) SystemTool.Run("wpeinit.exe", []);
            stage++;
            if (clock.Elapsed.TotalSeconds > 90) throw new IOException(T("WinPE не видит системный диск. Скорее всего, ей нужен драйвер контроллера (Intel RST/VMD)."));
            Thread.Sleep(1500);
        }
    }

    // ------------------------------------------------ Старая Windows

    /// <summary>Куда переносить. Здесь же включается продолжение после сбоя питания: если оно не включилось, ничего не начинаем.</summary>
    string PrepareMove(out bool alreadyMoved)
    {
        alreadyMoved = false;
        if (ReadState() is { } state)
        {
            alreadyMoved = state.Phase == "moved";
            _report.Log(F($"Продолжаю прерванную установку, прежняя Windows в {state.Old}, перенос {(alreadyMoved ? T("закончен") : T("не закончен"))}"));
            return state.Old;
        }

        string old = plan.KeepOldFiles ? "Windows.old" : ReinstallPlan.Folder + "\\old";
        for (int i = 0; Directory.Exists(_root + old); i++) old = $"Windows.old.{i:D3}";
        if (!SetDefaultBoot(plan.PeEntry))
        {
            if (plan.PreviousDefault.Length > 0) SetDefaultBoot(plan.PreviousDefault);
            RemovePeEntries();
            throw new IOException(T("Загрузчик не принял настройку, которая нужна для продолжения после сбоя питания. Установка не начата."));
        }
        Directory.CreateDirectory(_root + old);
        SaveState("moving", old);
        return old;
    }

    void MoveOld(string old)
    {
        foreach (string file in PagingFiles)
            try { File.Delete(_root + file); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _report.Log(F($"Не удалён {file}: {e.Message}")); }

        IEnumerable<string> names = plan.KeepOldFiles
            ? SystemFolders
            : Directory.EnumerateFileSystemEntries(_root, "*", new EnumerationOptions { AttributesToSkip = 0 }).Select(p => Path.GetFileName(p)!)
                .Where(n => !NeverMove.Contains(n, StringComparer.OrdinalIgnoreCase));
        var moved = new List<string>();
        foreach (string name in names.ToList())
        {
            if (!Exists(_root + name)) continue;
            // Сначала запись, потом действие: при сбое между ними откат всё равно будет знать об этой папке.
            File.AppendAllText(Path.Combine(_work, "moved.txt"), name + "\r\n");
            FileOps.Move(_root + name, _root + old + "\\" + name);
            moved.Add(name);
        }
        SaveState("moved", old);
        _report.Log(F($"Перенесено в {old}: {string.Join(", ", moved)}"));
    }

    static bool Exists(string path)
    {
        try { File.GetAttributes(path); return true; }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return false; }
        catch (UnauthorizedAccessException) { return true; }
    }

    (string Phase, string Old)? ReadState() =>
        File.Exists(StateFile) && File.ReadAllLines(StateFile) is { Length: >= 2 } lines ? (lines[0], lines[1]) : null;

    void SaveState(string phase, string old)
    {
        string temp = StateFile + ".new";
        File.WriteAllText(temp, $"{phase}\r\n{old}\r\n");
        File.Move(temp, StateFile, true);
        DiskService.FlushVolume(_root.TrimEnd('\\'));
    }

    void Rollback(string old)
    {
        _report.Log(T("Возвращаю прежнюю Windows"));
        SaveState("rollback", old);
        string failed = Path.Combine(_work, "failed");
        Directory.CreateDirectory(failed);
        string list = Path.Combine(_work, "moved.txt");
        foreach (string name in File.Exists(list) ? File.ReadAllLines(list).Distinct().ToArray() : [])
        {
            if (name.Length == 0 || !Exists($"{_root}{old}\\{name}")) continue;
            if (Exists(_root + name)) FileOps.Move(_root + name, Path.Combine(failed, name + "." + Guid.NewGuid().ToString("N")[..6]));
            FileOps.Move($"{_root}{old}\\{name}", _root + name);
        }
        try { Directory.Delete(_root + old); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        // bcdboot мог заменить прежнюю запись своей, она указывает на ту же папку Windows и тоже годится.
        if (plan.PreviousDefault.Length > 0 && Tool("bcdedit.exe", "/store", BcdStore, "/enum", plan.PreviousDefault).ExitCode == 0) SetDefaultBoot(plan.PreviousDefault);
        RemovePeEntries();
        // Отметку снимаем последней: пока она есть, откат можно повторить.
        foreach (string f in new[] { list, StateFile }) if (File.Exists(f)) File.Delete(f);
        DiskService.FlushVolume(_root.TrimEnd('\\'));
        _report.Log(T("Прежняя Windows на месте"));

        // Недоустановленная система занимает до 15 ГБ. Журнал оставляем, остальное удаляем.
        foreach (string name in new[] { "failed", "drivers", ReinstallPlan.Payload, "boot.wim", "boot.sdi", "bcd.txt", plan.ImageFile }) TryDelete(Path.Combine(_work, name));
    }

    void TryDelete(string path)
    {
        try { FileOps.DeleteTree(path); }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception) { _report.Log(F($"Не удалено {path}: {e.Message}")); }
    }

    // ------------------------------------------------ Загрузчик

    string BcdStore => _system + (plan.Firmware == "UEFI" ? @"\EFI\Microsoft\Boot\BCD" : @"\Boot\BCD");

    /// <summary>Программа из WinPE, а если там её нет — из только что распакованной Windows той же версии.</summary>
    SystemTool.Result Tool(string exe, params string[] arguments)
    {
        string path = File.Exists(SystemTool.PathOf(exe)) ? SystemTool.PathOf(exe) : Path.Combine(_root, "Windows", "System32", exe);
        return SystemTool.Run(path, arguments);
    }

    /// <summary>
    /// Назначить запись по умолчанию. Одного default мало: если записи нет в displayorder, загрузчик её не замечает
    /// и открывает первую из списка. Поэтому вносим её в список и перечитываем, что получилось.
    /// </summary>
    bool SetDefaultBoot(string id)
    {
        Tool("bcdedit.exe", "/store", BcdStore, "/displayorder", id, "/addfirst");
        Tool("bcdedit.exe", "/store", BcdStore, "/set", "{bootmgr}", "default", id);
        string now = Tool("bcdedit.exe", "/store", BcdStore, "/enum", "{bootmgr}", "/v").Output;
        string escaped = Regex.Escape(id);
        bool done = Regex.IsMatch(now, $@"(?im)^\s*default\s+{escaped}") && Regex.IsMatch(now, $@"(?im)^\s*displayorder\s+{escaped}");
        _report.Log(F($"Загрузка по умолчанию {id}: {(done ? T("назначена") : T("НЕ назначена"))}"));
        DiskService.FlushVolume(_system);
        return done;
    }

    void RemovePeEntries()
    {
        Tool("bcdedit.exe", "/store", BcdStore, "/deletevalue", "{bootmgr}", "bootsequence");
        foreach (string id in new[] { plan.PeEntry, plan.PeOptions }) Tool("bcdedit.exe", "/store", BcdStore, "/delete", id);
    }

    void WriteBoot()
    {
        SystemTool.Result r = Tool("bcdboot.exe", _root + "Windows", "/s", _system, "/f", plan.Firmware);
        _report.Log("bcdboot: " + r.Output.Trim());
        r.Check(T("Не удалось записать загрузчик"));
        RemovePeEntries();
        // bcdboot обязан оставить запись по умолчанию на новую Windows. Проверяем, а не надеемся.
        string store = Tool("bcdedit.exe", "/store", BcdStore, "/enum", "{default}").Output;
        if (!Regex.IsMatch(store, @"(?i)\\windows\\system32\\winload\.(efi|exe)")) throw new IOException(T("Загрузчик записан, но новая Windows не выбрана для загрузки."));
        DiskService.FlushVolume(_system);
    }

    // ------------------------------------------------ Уборка

    void CleanUp()
    {
        try
        {
            string iso = Path.Combine(_work, plan.ImageFile);
            if (!plan.KeepOldFiles)
            {
                // Пользователь просил стереть всё, но сам образ ещё пригодится.
                string keep = _root + plan.OriginalIsoName;
                if (!Exists(keep)) FileOps.Move(iso, keep);
            }
            string panther = _root + @"Windows\Panther";
            Directory.CreateDirectory(panther);
            string log = Path.Combine(_work, "nakat.log");
            if (File.Exists(log)) File.Copy(log, Path.Combine(panther, "nakat.log"), true);
            int failed = FileOps.DeleteTree(_work.TrimEnd('\\'), n => _report.Report(Math.Min(0.95, n / 400000.0), F($"Удаляю старые файлы: {Num.Count(n)}")));
            _report.Log(failed == 0 ? T("Временные файлы удалены") : F($"Не удалено объектов: {failed}"));
            DiskService.FlushVolume(_root.TrimEnd('\\'));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { _report.Log(T("Уборка: ") + e.Message); }
    }

    /// <summary>Журнал пишется на сам диск, как только он найден.</summary>
    public string? LogFile => _work.Length > 0 && Directory.Exists(_work) ? Path.Combine(_work, "nakat.log") : null;
}
