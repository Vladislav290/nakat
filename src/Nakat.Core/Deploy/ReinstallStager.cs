using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;
using Nakat.Core.Common;
using Nakat.Core.Disks;
using Nakat.Core.Iso;
using Nakat.Core.Native;
using Nakat.Core.Wim;

namespace Nakat.Core.Deploy;

public sealed record ReinstallRequest(string IsoPath, int ImageIndex, bool KeepOldFiles, SetupOptions Setup, bool CopyDrivers, string AgentFolder, string? Payload = null);

/// <summary>Какую Windows переустанавливаем. По умолчанию текущую, в тестах — на виртуальном диске.</summary>
public sealed record OsTarget(string Root, VolumeInfo SystemVolume, string Firmware, string? BcdStore)
{
    /// <summary>
    /// Только для тестов. Раздел внутри подключённого VHD bcdedit записывает как путь к самому файлу VHD,
    /// и виртуальная машина его не находит. Тогда boot.sdi кладётся на загрузочный раздел с этой буквой.
    /// </summary>
    public string? SdiOnSystemPartition { get; init; }

    public static OsTarget Current()
    {
        string root = Path.GetPathRoot(Environment.SystemDirectory)!;
        Kernel32.GetFirmwareType(out int type);
        return new OsTarget(root, DiskService.SystemVolume() ?? throw new IOException(T("Не найден загрузочный раздел этой Windows.")), type == 2 ? "UEFI" : "BIOS", null);
    }
}

/// <summary>
/// Готовит переустановку поверх работающей Windows. На этом этапе старая система не меняется:
/// появляется только папка $Nakat и одноразовая загрузочная запись. Если среда WinPE не запустится,
/// компьютер в следующий раз загрузится в прежнюю Windows.
/// </summary>
public sealed class ReinstallStager(ReinstallRequest request, OsTarget target, Action<JobProgress>? onProgress, Action<string>? onLog)
{
    public static readonly IReadOnlyList<JobStep> Steps =
    [
        new("Проверка образа и диска", 5), new("Копия образа", 30), new("Драйверы этого компьютера", 20), new("Среда установки", 35), new("Загрузочная запись", 10),
    ];

    /// <summary>Место под новую Windows, файл подкачки и первый запуск.</summary>
    public const long RequiredFree = 25L << 30;

    readonly JobReporter _report = new(Steps, onProgress, onLog);
    string Work => Path.Combine(target.Root, ReinstallPlan.Folder);

    /// <summary>Готовое задание, то же самое лежит внутри WinPE.</summary>
    public ReinstallPlan? Plan { get; private set; }

    public void Run(CancellationToken ct)
    {
        Privileges.EnableAll();
        _report.Begin(0, T("Открываю образ"));
        string letter = target.Root.TrimEnd('\\');
        VolumeInfo os = DiskService.VolumeOf(target.Root) ?? throw new IOException(T("Не найден системный том."));
        if (!os.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase)) throw new IOException(T("Переустановка поверх возможна только на NTFS."));
        if (EncryptedPercent(letter) > 0)
            throw new IOException(F($"Диск {letter} зашифрован BitLocker. Сначала отключите шифрование: «Параметры → Конфиденциальность и защита → Шифрование устройства». Иначе после перезагрузки Windows запросит ключ восстановления."));

        using WindowsImage image = WindowsImage.Open(request.IsoPath);
        WimImageInfo edition = image.Editions.FirstOrDefault(e => e.Index == request.ImageIndex) ?? throw new InvalidDataException(T("В образе нет выбранной редакции."));
        if (edition.Architecture != "x64") throw new InvalidDataException(F($"Образ для {edition.Architecture}, а этот компьютер — x64."));
        IsoEntry bootWim = image.Iso.Root.Find("sources\\boot.wim") ?? throw new InvalidDataException(T("В ISO нет boot.wim, переустановка поверх с ним невозможна."));
        IsoEntry bootSdi = image.Iso.Root.Find("boot\\boot.sdi") ?? throw new InvalidDataException(T("В ISO нет boot.sdi, переустановка поверх с ним невозможна."));
        // Каталог редакции читается целиком с проверкой SHA-1: битый ISO выясняется сейчас, а не после перезагрузки.
        _ = image.Wim!.LoadMetadata(edition.Index);

        // Остатки прошлой подготовки могут занимать до 10 ГБ. Убираем их до подсчёта свободного места.
        if (Path.GetFullPath(request.IsoPath).StartsWith(Work + "\\", StringComparison.OrdinalIgnoreCase))
            throw new IOException(F($"Этот ISO лежит в рабочей папке {Work}, она будет очищена. Перенесите его в другое место."));
        CleanStaging();
        os = DiskService.ReadVolume(os.GuidPath) ?? os;

        bool sameVolume = DiskService.VolumeOf(request.IsoPath)?.GuidPath == os.GuidPath;
        long need = RequiredFree + (sameVolume ? 0 : image.Iso.Length) + 2 * bootWim.Length;
        if (os.Free < need) throw new IOException(F($"На {letter} свободно {os.Free / 1e9:F0} ГБ, а нужно {need / 1e9:F0} ГБ: старая Windows сохраняется, пока не встанет новая."));

        IReadOnlyList<DiskInfo> disks = DiskService.GetDisks();
        VolumeAddress osAddress = Address(disks, os), systemAddress = Address(disks, target.SystemVolume);

        try
        {
            Directory.CreateDirectory(Work);
            File.SetAttributes(Work, FileAttributes.Hidden | FileAttributes.Directory | FileAttributes.NotContentIndexed);

            _report.Begin(1, T("Подготавливаю образ"));
            string copy = Path.Combine(Work, "source.iso");
            if (sameVolume && Kernel32.CreateHardLink(copy, Path.GetFullPath(request.IsoPath), 0)) _report.Log(T("ISO на этом же диске: копировать не нужно"));
            else CopyIso(copy, ct);

            _report.Begin(2, request.CopyDrivers ? T("Сохраняю драйверы") : "");
            string drivers = Path.Combine(Work, "drivers");
            bool haveDrivers = request.CopyDrivers && DeploySteps.ExportDrivers(drivers, _report, ct) > 0;

            if (request.Payload is { } payload)
            {
                DirectoryInfo store = Directory.CreateDirectory(Path.Combine(Work, ReinstallPlan.Payload));
                Protect(store);
                foreach (string file in Directory.EnumerateFiles(payload)) File.Copy(file, Path.Combine(store.FullName, Path.GetFileName(file)), true);
            }

            _report.Begin(3, T("Извлекаю WinPE"));
            string temp = Path.Combine(Work, "pe");
            Protect(Directory.CreateDirectory(temp));
            string sourceWim = Path.Combine(temp, "boot.wim");
            long done = 0;
            image.Iso.ExtractFile(bootWim, sourceWim, n => _report.Report(0.4 * (done += n) / bootWim.Length, T("Извлекаю WinPE")), ct);
            image.Iso.ExtractFile(bootSdi, Path.Combine(Work, "boot.sdi"), null, ct);

            string pe = "{" + Guid.NewGuid() + "}", options = "{" + Guid.NewGuid() + "}";
            var plan = new ReinstallPlan
            {
                Os = osAddress, System = systemAddress, Firmware = target.Firmware,
                ImageFile = "source.iso", ImageIndex = edition.Index, EditionName = edition.DisplayName, Architecture = edition.Architecture, Language = edition.Language,
                Interface = Code, KeepOldFiles = request.KeepOldFiles, OriginalIsoName = Path.GetFileName(request.IsoPath), Setup = request.Setup,
                PeEntry = pe, PeOptions = options, PreviousDefault = CurrentDefault(),
            };
            Plan = plan;
            _report.Report(0.45, T("Собираю среду установки"));
            PeBuilder.Build(sourceWim, Path.Combine(Work, "boot.wim"), PeFiles(temp, plan, haveDrivers ? drivers : null));
            if (request.Setup.Password.Length > 0) Protect(new FileInfo(Path.Combine(Work, "boot.wim")));
            ct.ThrowIfCancellationRequested();
            Directory.Delete(temp, true);

            _report.Begin(4, T("Добавляю одноразовую загрузку"));
            AddBootEntry(letter, pe, options);
            _report.Finish();
        }
        catch
        {
            TryUndo();
            throw;
        }
    }

    /// <summary>В задании может лежать пароль будущего пользователя. Читать его должны только администраторы.</summary>
    static void Protect(FileSystemInfo item)
    {
        FileSystemSecurity s = item is DirectoryInfo ? new DirectorySecurity() : new FileSecurity();
        s.SetAccessRuleProtection(true, false);
        foreach (WellKnownSidType sid in new[] { WellKnownSidType.BuiltinAdministratorsSid, WellKnownSidType.LocalSystemSid })
            s.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null), FileSystemRights.FullControl,
                item is DirectoryInfo ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit : InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow));
        if (item is DirectoryInfo d) d.SetAccessControl((DirectorySecurity)s); else ((FileInfo)item).SetAccessControl((FileSecurity)s);
    }

    static VolumeAddress Address(IReadOnlyList<DiskInfo> disks, VolumeInfo volume)
    {
        DiskInfo disk = disks.First(d => d.Number == volume.Disk);
        PartitionInfo part = disk.Partitions.FirstOrDefault(p => p.Offset == volume.Offset) ?? throw new IOException(T("Раздел не найден в таблице диска."));
        return VolumeAddress.Of(disk, part);
    }

    void CopyIso(string copy, CancellationToken ct)
    {
        using var source = new IO.FileReader(request.IsoPath);
        using var handle = File.OpenHandle(copy, FileMode.Create, FileAccess.Write, FileShare.None, FileOptions.None, source.Length);
        var buffer = new byte[8 << 20];
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (long pos = 0; pos < source.Length;)
        {
            ct.ThrowIfCancellationRequested();
            int n = (int)Math.Min(buffer.Length, source.Length - pos);
            source.Read(pos, buffer.AsSpan(0, n));
            RandomAccess.Write(handle, buffer.AsSpan(0, n), pos);
            pos += n;
            _report.Report((double)pos / source.Length, T("Копирую ISO на системный диск"), pos / Math.Max(0.1, clock.Elapsed.TotalSeconds));
        }
    }

    /// <summary>Что кладём внутрь WinPE: программу, задание и драйверы контроллеров дисков.</summary>
    List<(string, string)> PeFiles(string temp, ReinstallPlan plan, string? drivers)
    {
        string job = Path.Combine(temp, "job.json"), shell = Path.Combine(temp, "winpeshl.ini");
        File.WriteAllText(job, JsonSerializer.Serialize(plan, PlanJson.Default.ReinstallPlan));
        File.WriteAllText(shell, "[LaunchApps]\r\n%SYSTEMDRIVE%\\nakat\\Nakat.Agent.exe\r\n");
        var files = new List<(string, string)> { (job, @"\nakat\job.json"), (shell, @"\Windows\System32\winpeshl.ini") };
        foreach (string file in Directory.EnumerateFiles(request.AgentFolder)) files.Add((file, @"\nakat\" + Path.GetFileName(file)));
        // В WinPE есть только курсив Segoe UI. Обычное начертание берём из этой же Windows.
        foreach (string font in new[] { "segoeui.ttf", "seguisb.ttf" })
        {
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), font);
            if (File.Exists(path)) files.Add((path, @"\nakat\" + font));
        }
        if (drivers is null) return files;

        // Без драйвера контроллера (например, Intel RST/VMD) WinPE не увидит системный диск.
        string storage = Path.Combine(temp, "drivers");
        int count = 0;
        foreach (string inf in Directory.EnumerateFiles(drivers, "*.inf", SearchOption.AllDirectories))
        {
            if (!Regex.IsMatch(File.ReadAllText(inf), @"(?im)^\s*Class\s*=\s*""?(SCSIAdapter|HDC)""?\s*(;.*)?$")) continue;
            string folder = Path.Combine(storage, (++count).ToString(System.Globalization.CultureInfo.InvariantCulture));
            CopyFolder(Path.GetDirectoryName(inf)!, folder);
        }
        if (count > 0)
        {
            files.Add((storage, @"\nakat\drivers"));
            _report.Log(F($"Драйверов дисковых контроллеров для WinPE: {count}"));
        }
        return files;
    }

    static void CopyFolder(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (string dir in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories)) Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, dir)));
        foreach (string file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories)) File.Copy(file, Path.Combine(to, Path.GetRelativePath(from, file)), true);
    }

    // ------------------------------------------------ Загрузочная запись

    SystemTool.Result Bcd(params string[] arguments) =>
        SystemTool.Run("bcdedit.exe", target.BcdStore is null ? arguments : ["/store", target.BcdStore, .. arguments]);

    string CurrentDefault()
    {
        Match m = Regex.Match(Bcd("/enum", "{bootmgr}", "/v").Output, @"(?im)^\s*default\s+(\{[0-9a-f-]{36}\})");
        return m.Success ? m.Groups[1].Value : "";
    }

    void AddBootEntry(string letter, string pe, string options)
    {
        string loader = target.Firmware == "UEFI" ? @"\Windows\System32\boot\winload.efi" : @"\Windows\System32\boot\winload.exe";
        string ramdisk = $@"ramdisk=[{letter}]\{ReinstallPlan.Folder}\boot.wim,{options}";
        Bcd("/create", options, "/d", "Nakat", "/device").Check(T("Не удалось создать загрузочную запись"));
        if (target.SdiOnSystemPartition is { } system)
        {
            File.Copy(Path.Combine(Work, "boot.sdi"), system + @"\boot.sdi", true);
            Bcd("/set", options, "ramdisksdidevice", "boot").Check(T("Загрузочная запись"));
            Bcd("/set", options, "ramdisksdipath", @"\boot.sdi").Check(T("Загрузочная запись"));
        }
        else
        {
            Bcd("/set", options, "ramdisksdidevice", "partition=" + letter).Check(T("Загрузочная запись"));
            Bcd("/set", options, "ramdisksdipath", $@"\{ReinstallPlan.Folder}\boot.sdi").Check(T("Загрузочная запись"));
        }
        Bcd("/create", pe, "/d", "Nakat: Windows reinstall", "/application", "osloader").Check(T("Не удалось создать загрузочную запись"));
        foreach (var (name, value) in new[] { ("device", ramdisk), ("osdevice", ramdisk), ("path", loader), ("systemroot", @"\Windows"), ("winpe", "yes"), ("detecthal", "yes") })
            Bcd("/set", pe, name, value).Check(T("Загрузочная запись"));
        // Одноразово: если что-то пойдёт не так, следующая загрузка снова будет в прежнюю Windows.
        Bcd("/set", "{bootmgr}", "bootsequence", pe).Check(T("Не удалось назначить разовую загрузку"));
        File.WriteAllText(Path.Combine(Work, "bcd.txt"), pe + "\r\n" + options);
        _report.Log(T("Одноразовая загрузка в WinPE назначена"));
    }

    /// <summary>Отменить подготовку: убрать загрузочную запись и рабочую папку.</summary>
    public void TryUndo()
    {
        try
        {
            CleanStaging();
            _report.Log(T("Подготовка отменена, система не изменена"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _report.Log(T("Не всё удалось убрать: ") + e.Message); }
    }

    void CleanStaging()
    {
        if (!Directory.Exists(Work)) return;
        string list = Path.Combine(Work, "bcd.txt");
        if (File.Exists(list))
        {
            Bcd("/deletevalue", "{bootmgr}", "bootsequence");
            foreach (string id in File.ReadAllLines(list)) if (Regex.IsMatch(id, @"^\{[0-9a-f-]{36}\}$")) Bcd("/delete", id);
        }
        Directory.Delete(Work, true);
    }

    /// <summary>Доля зашифрованных данных BitLocker в процентах. Подписи в выводе переводятся, а число с процентом есть всегда.</summary>
    static double EncryptedPercent(string letter)
    {
        SystemTool.Result r = SystemTool.Run("manage-bde.exe", ["-status", letter]);
        Match m = Regex.Match(r.Output, @"(\d+)(?:[.,]\d+)?\s*%");
        return m.Success ? double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : 0;
    }
}
