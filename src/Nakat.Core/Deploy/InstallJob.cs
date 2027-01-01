using System.Diagnostics;
using Nakat.Core.Common;
using Nakat.Core.Disks;
using Nakat.Core.Native;
using Nakat.Core.Wim;

namespace Nakat.Core.Deploy;

public sealed record InstallRequest(string IsoPath, int ImageIndex, DiskInfo Disk, bool Uefi, SetupOptions Setup, bool CopyDrivers, string? Payload = null);

/// <summary>Общие шаги развёртывания: одинаковы для установки на другой диск и для переустановки из WinPE.</summary>
public static class DeploySteps
{
    /// <summary>Распаковка образа с живым прогрессом.</summary>
    public static ApplyResult Apply(WimFile wim, int index, string targetRoot, JobReporter report, CancellationToken ct)
    {
        var applier = new TurboApplier(wim, index, targetRoot);
        using var done = new ManualResetEventSlim();
        var monitor = new Thread(() =>
        {
            var clock = Stopwatch.StartNew();
            long lastBytes = 0;
            double lastTime = 0, speed = 0;
            while (!done.Wait(250))
            {
                ApplyProgress p = applier.Snapshot();
                double now = clock.Elapsed.TotalSeconds;
                double current = (p.BytesDone - lastBytes) / Math.Max(0.001, now - lastTime);
                speed = speed == 0 ? current : speed * 0.8 + current * 0.2;
                lastBytes = p.BytesDone;
                lastTime = now;
                // Мелкие файлы дают мало байт, но много работы: учитываем и то, и другое.
                double fraction = p.BytesTotal == 0 ? 0 : 0.7 * p.BytesDone / p.BytesTotal + 0.3 * p.FilesDone / Math.Max(1, p.FilesTotal);
                string detail = p.FilesDone > 0 && p.FilesDone < p.FilesTotal ? F($"Файлов {Num.Count(p.FilesDone)} из {Num.Count(p.FilesTotal)}") : p.Stage;
                report.Report(fraction * 0.97, detail, p.FilesDone < p.FilesTotal ? speed : 0);
            }
        }) { IsBackground = true };
        monitor.Start();
        ApplyResult result;
        try { result = applier.Run(ct); }
        finally
        {
            done.Set();
            monitor.Join();
        }
        report.Log(F($"Распаковано {Num.Gigabytes(result.Bytes)}, файлов {Num.Count(result.Files)}, ссылок {Num.Count(result.HardLinks)} за {result.Elapsed.TotalSeconds:F0} с ({result.Bytes / 1e6 / result.Elapsed.TotalSeconds:F0} МБ/с)"));
        foreach (string w in result.Warnings) report.Log(T("  внимание: ") + w);
        return result;
    }

    public static void WriteAnswerFile(string windowsRoot, SetupOptions setup, string architecture, string language, JobReporter report)
    {
        if (AnswerFile.Build(setup, architecture, language, forInstaller: false) is not { } xml) return;
        string panther = Path.Combine(windowsRoot, "Windows", "Panther");
        Directory.CreateDirectory(panther);
        File.WriteAllText(Path.Combine(panther, "unattend.xml"), xml);
        report.Log(T("Настройки первого запуска записаны"));
    }

    /// <summary>Загрузчик ставит штатный bcdboot: он берёт подписанные файлы из самой установленной Windows.</summary>
    public static void WriteBootFiles(string windowsLetter, string systemLetter, string firmware, JobReporter report)
    {
        SystemTool.Result r = SystemTool.Run("bcdboot.exe", [$@"{windowsLetter}\Windows", "/s", systemLetter, "/f", firmware]);
        report.Log("bcdboot: " + r.Output.Trim());
        r.Check(T("Не удалось записать загрузчик"));
        if (firmware == "UEFI") return;
        r = SystemTool.Run("bootsect.exe", ["/nt60", systemLetter, "/mbr", "/force"]);
        report.Log("bootsect: " + r.Output.Trim());
        r.Check(T("Не удалось записать загрузочный сектор"));
    }

    /// <summary>Сохранить сторонние драйверы работающей Windows в папку.</summary>
    public static int ExportDrivers(string folder, JobReporter report, CancellationToken ct)
    {
        Directory.CreateDirectory(folder);
        SystemTool.Result r = SystemTool.Run("pnputil.exe", ["/export-driver", "*", folder], ct: ct);
        int count = Directory.EnumerateFiles(folder, "*.inf", SearchOption.AllDirectories).Count();
        report.Log(F($"Драйверов сохранено: {count} (pnputil, код {r.ExitCode})"));
        return count;
    }

    /// <summary>Добавить драйверы в выключенную Windows. Неподходящий драйвер не повод отменять всю установку.</summary>
    public static void AddDrivers(string windowsRoot, string folder, JobReporter report, CancellationToken ct)
    {
        string scratch = Path.Combine(windowsRoot, "Windows", "Temp");
        Directory.CreateDirectory(scratch);
        int done = 0;
        int total = Math.Max(1, Directory.EnumerateFiles(folder, "*.inf", SearchOption.AllDirectories).Count());
        SystemTool.Result r = SystemTool.Run("dism.exe",
            ["/English", $"/Image:{windowsRoot}", "/Add-Driver", $"/Driver:{folder}", "/Recurse", $"/ScratchDir:{scratch}"],
            line => { if (line.StartsWith("Installing", StringComparison.Ordinal)) report.Report((double)++done / total, F($"Драйверы: {Math.Min(done, total)} из {total}")); }, ct);
        report.Log(F($"Драйверы добавлены: {r.Output.Split('\n').Count(l => l.Contains("successfully", StringComparison.OrdinalIgnoreCase) && l.Contains("driver package", StringComparison.OrdinalIgnoreCase))} из {total}, код dism {r.ExitCode}"));
    }
}

/// <summary>Установка Windows на другой диск прямо из работающей системы, без флешки и перезагрузки.</summary>
public sealed class InstallJob(InstallRequest request, Action<JobProgress>? onProgress, Action<string>? onLog)
{
    public static readonly IReadOnlyList<JobStep> Steps =
    [
        new("Проверка образа", 2), new("Разметка диска", 3), new("Распаковка Windows", 80), new("Драйверы", 8), new("Загрузчик", 5), new("Завершение", 2),
    ];

    readonly JobReporter _report = new(Steps, onProgress, onLog);

    public void Run(CancellationToken ct)
    {
        Privileges.EnableAll();
        _report.Begin(0, T("Открываю образ"));
        using WindowsImage image = WindowsImage.Open(request.IsoPath);
        WimFile wim = image.Wim ?? throw new InvalidDataException(T("В этом ISO нет установщика Windows."));
        WimImageInfo edition = image.Editions.FirstOrDefault(e => e.Index == request.ImageIndex) ?? throw new InvalidDataException(T("В образе нет выбранной редакции."));
        _report.Log(F($"{edition.DisplayName}, сборка {edition.Build}, {edition.Architecture}"));
        long need = new TurboApplier(wim, edition.Index, "C:\\").DataBytes + (6L << 30);
        if (need > request.Disk.Size) throw new IOException(F($"Нужен диск не меньше {need / 1e9:F0} ГБ."));

        _report.Begin(1, T("Проверяю диск ещё раз"));
        DiskInfo disk = DiskService.Revalidate(request.Disk, request.IsoPath);
        _report.Log(F($"Диск {disk.Number}: {disk.Model}, {disk.Size / 1e9:F0} ГБ, {disk.BusName}"));
        WindowsLayout layout = Partitioner.PrepareForWindows(disk, request.Uefi, ct);

        var letters = new List<string>();
        string windows = "";
        try
        {
            windows = Letter(layout.Windows);
            string system = Letter(layout.System);

            _report.Begin(2);
            DeploySteps.Apply(wim, edition.Index, windows + "\\", _report, ct);
            DeploySteps.WriteAnswerFile(windows + "\\", request.Setup, edition.Architecture, edition.Language, _report);
            if (request.Payload is { } payload) PlaybookFiles.CopyTo(payload, windows + "\\");

            _report.Begin(3, request.CopyDrivers ? T("Сохраняю драйверы этого компьютера") : "");
            if (request.CopyDrivers)
            {
                string folder = windows + @"\$NakatDrivers";
                if (DeploySteps.ExportDrivers(folder, _report, ct) > 0) DeploySteps.AddDrivers(windows + "\\", folder, _report, ct);
            }

            _report.Begin(4, T("Записываю загрузчик"));
            DeploySteps.WriteBootFiles(windows, system, request.Uefi ? "UEFI" : "ALL", _report);
            if (layout.Recovery is { } recovery) InstallRecovery(windows, Letter(recovery));

            _report.Begin(5, T("Сбрасываю кэш на диск"));
            if (Directory.Exists(windows + @"\$NakatDrivers")) Directory.Delete(windows + @"\$NakatDrivers", true);
            foreach (string l in letters) DiskService.FlushVolume(l);
            _report.Finish();
        }
        finally
        {
            // Загрузочный раздел и восстановление должны остаться скрытыми, буква сохраняется только у самой Windows.
            foreach (string l in letters) if (l != windows) DiskService.RemoveLetter(l);
        }

        string Letter(VolumeInfo v)
        {
            // Букву новому разделу могла уже выдать сама Windows. Для сброса кэша и скрытия это ничего не меняет.
            string l = DiskService.AssignLetter(DiskService.ReadVolume(v.GuidPath) ?? v);
            letters.Add(l);
            return l;
        }
    }

    /// <summary>Среда восстановления на своём разделе. Без неё Windows тоже работает, поэтому ошибка не критична.</summary>
    void InstallRecovery(string windows, string recovery)
    {
        string source = windows + @"\Windows\System32\Recovery\Winre.wim";
        if (!File.Exists(source)) { _report.Log(T("В образе нет среды восстановления, пропускаю")); return; }
        string folder = recovery + @"\Recovery\WindowsRE";
        Directory.CreateDirectory(folder);
        File.Copy(source, folder + @"\Winre.wim", true);
        SystemTool.Result r = SystemTool.Run("reagentc.exe", ["/setreimage", "/path", folder, "/target", windows + @"\Windows"]);
        _report.Log(F($"Среда восстановления: код {r.ExitCode}"));
    }
}
