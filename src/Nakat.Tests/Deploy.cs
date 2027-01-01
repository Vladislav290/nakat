using Nakat.Core.Common;
using Nakat.Core.Deploy;
using Nakat.Core.Disks;

namespace Nakat.Tests;

internal static unsafe partial class Program
{
    static Action<JobProgress> Printer(IReadOnlyList<JobStep> steps)
    {
        int last = -1;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        double next = 0;
        return p =>
        {
            if (p.Step == last && clock.Elapsed.TotalSeconds < next) return;
            last = p.Step;
            next = clock.Elapsed.TotalSeconds + 15;
            if (p.Step < steps.Count) Console.WriteLine($"  {p.Overall * 100,3:F0}% {steps[p.Step].Title} | {p.Detail}{(p.BytesPerSecond > 0 ? $" | {p.BytesPerSecond / 1e6:F0} МБ/с" : "")}{(p.Left is { } l ? $" | осталось {l:mm\\:ss}" : "")}");
        };
    }

    /// <summary>NAKAT_TEST_SETUP=full включает все настройки сразу.</summary>
    internal static readonly SetupOptions TestSetup = Environment.GetEnvironmentVariable("NAKAT_TEST_SETUP") == "full"
        ? new() { UserName = "Nakat", Password = Environment.GetEnvironmentVariable("NAKAT_TEST_PASSWORD") ?? "Тест&<1>", AutoLogon = true, ComputerName = "NAKAT-PC", SkipQuestions = true, Regional = RegionalSettings.Current(), Light = Environment.GetEnvironmentVariable("NAKAT_TEST_PLAYBOOK") is not { Length: > 0 }, Degdid = true, BypassRequirements = true, PresetImage = 1 }
        : new() { UserName = "Nakat", SkipQuestions = true, Regional = RegionalSettings.Current() };

    /// <summary>NAKAT_TEST_PLAYBOOK и NAKAT_TEST_ENGINE: плейбук и архив движка, которые поедут в новую Windows.</summary>
    static (SetupOptions, string?) WithPlaybook(SetupOptions setup)
    {
        if (Environment.GetEnvironmentVariable("NAKAT_TEST_PLAYBOOK") is not { Length: > 0 } file) return (setup, null);
        using var playbook = Nakat.App.Playbook.Open(file);
        string payload = Directory.CreateTempSubdirectory("nakat-test").FullName;
        playbook.CopyTo(Path.Combine(payload, PlaybookFiles.Playbook));
        File.Copy(Environment.GetEnvironmentVariable("NAKAT_TEST_ENGINE")!, Path.Combine(payload, PlaybookFiles.Engine));
        return (setup with { Playbook = new PlaybookSetup($"{playbook.Name} {playbook.Version}", playbook.Id.ToString(), playbook.Minutes, playbook.NeedsInternet, playbook.NeedsDefenderOff, [.. playbook.Pages.SelectMany(p => p.Options).Where(o => o.Checked).Select(o => o.Name)]) }, payload);
    }

    /// <summary>Полная установка на виртуальный диск, тем же кодом, что и в программе.</summary>
    static int Install(string iso, int number, int index, bool uefi, bool drivers)
    {
        DiskInfo disk = VirtualDisk(number);
        (SetupOptions setup, string? payload) = WithPlaybook(TestSetup);

        new InstallJob(new InstallRequest(iso, index, disk, uefi, setup, drivers, payload), Printer(InstallJob.Steps), Console.WriteLine).Run(default);
        foreach (PartitionInfo p in DiskService.GetDisk(number)!.Partitions) Console.WriteLine($"  раздел {p.Number}: {p.Length / 1048576} МБ");
        return 0;
    }

    static Dictionary<string, string> Snapshot(string root) => Scan(root, false).Values
        .Where(n => !n.Path.StartsWith(@"\$Nakat", StringComparison.OrdinalIgnoreCase) && !(n.Path.Count(c => c == '\\') == 1 && n.Path.EndsWith(".sys")) && !n.Path.StartsWith(@"\DumpStack"))
        .ToDictionary(n => n.Path, n => $"{n.Attributes:X}|{n.Size}|{n.Creation}|{n.Security}|{n.Links}|{n.Reparse}", StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Сценарии переустановки на полной скорости, без WinPE: corrupt — образ испорчен посреди данных, должен сработать откат;
    /// halfback — питание пропало во время отката; keep и wipe — обычная переустановка.
    /// </summary>
    static int Reinstall(string iso, int number, string scenario, string agentFolder)
    {
        DiskInfo disk = VirtualDisk(number);
        VolumeInfo os = disk.Volumes.Where(v => v.FileSystem == "NTFS").MaxBy(v => v.Size)!;
        string root = DiskService.AssignLetter(os) + "\\", work = root + ReinstallPlan.Folder;
        Nakat.Core.Native.Privileges.EnableAll();
        // Первое чтение уточняет размеры файлов, открытых в момент обрыва питания. Сравниваем со вторым.
        int refreshed = Snapshot(root).Except(Snapshot(root)).Count();
        Dictionary<string, string> before = Snapshot(root);
        Console.WriteLine($"до: {before.Count} объектов (от самого чтения обновилось {refreshed})");
        ReinstallPlan plan = Stage(iso, number, 1, scenario != "wipe", agentFolder, out string store);

        if (scenario == "corrupt")
        {
            // Портим 64 КБ в середине install.wim внутри копии ISO: битый файл обнаружится, когда половина Windows уже распакована.
            using var image = WindowsImage.Open(work + @"\source.iso");
            long at = ((Nakat.Core.IO.ExtentReader)image.Iso.OpenFile(image.InstallPath)!).Extents[0].Offset + image.Wim!.Source.Length / 2;
            image.Dispose();
            using var f = File.OpenHandle(work + @"\source.iso", FileMode.Open, FileAccess.Write);
            RandomAccess.Write(f, new byte[65536], at);
            Console.WriteLine($"образ испорчен на отметке {at / 1e9:F2} ГБ");
        }
        if (scenario == "halfback")
        {
            // Старая система перенесена, часть уже возвращена, и тут «пропало питание».
            Directory.CreateDirectory(root + "Windows.old");
            foreach (string name in new[] { "Windows", "Users", "ProgramData" })
            {
                File.AppendAllText(work + @"\moved.txt", name + "\r\n");
                if (name != "Users") FileOps.Move(root + name, root + @"Windows.old\" + name);
            }
            Directory.CreateDirectory(root + @"Windows\System32");
            File.WriteAllText(root + @"Windows\System32\new.dll", "обрывок новой Windows");
            File.WriteAllText(work + @"\state.txt", "rollback\r\nWindows.old\r\n");
        }

        string outcome = "установлена";
        try { new ReinstallRunner(plan, null, Printer(ReinstallRunner.Steps), Console.WriteLine).Run(default); }
        catch (RolledBackException e) { outcome = "откат: " + e.Message; }
        Console.WriteLine("ИСХОД " + outcome);

        Dictionary<string, string> after = Snapshot(root);
        if (scenario is "corrupt" or "halfback")
        {
            // Даты папок верхнего уровня меняются от самих переносов, остальное обязано совпасть.
            var lost = before.Keys.Where(k => !after.ContainsKey(k)).ToList();
            var extra = after.Keys.Where(k => !before.ContainsKey(k)).ToList();
            var changed = before.Where(b => after.TryGetValue(b.Key, out string? a) && a != b.Value).Select(b => b.Key).ToList();
            Console.WriteLine($"после: {after.Count} объектов; пропало {lost.Count}, лишних {extra.Count}, изменилось {changed.Count}");
            foreach (string s in lost.Take(5).Concat(extra.Take(5)).Concat(changed.Take(5))) Console.WriteLine("    " + s);
            Console.WriteLine($"в $Nakat осталось: {string.Join(", ", Directory.EnumerateFileSystemEntries(work).Select(Path.GetFileName))}");
            return outcome.StartsWith("откат") && lost.Count + extra.Count + changed.Count == 0 ? 0 : 3;
        }
        Console.WriteLine("корень: " + string.Join(", ", Directory.EnumerateFileSystemEntries(root, "*", new EnumerationOptions { AttributesToSkip = 0 }).Select(Path.GetFileName)));
        Console.WriteLine($"рабочая папка удалена: {!Directory.Exists(work)}; метка старой Windows на месте новой: {File.Exists(root + @"Windows\old-marker.txt")}; хранилище {store}");
        if (Directory.Exists(root + @"Windows\Setup\Nakat"))
            foreach (string f in Directory.EnumerateFiles(root + @"Windows\Setup\Nakat")) Console.WriteLine($"  Setup\\Nakat\\{Path.GetFileName(f)}: {Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(f)))[..16]}");
        return outcome == "установлена" ? 0 : 3;
    }

    static int Stage(string iso, int number, int index, bool keepOld, string agentFolder)
    {
        Stage(iso, number, index, keepOld, agentFolder, out _);
        return 0;
    }

    /// <summary>Подготовка переустановки для Windows, которая стоит на виртуальном диске.</summary>
    static ReinstallPlan Stage(string iso, int number, int index, bool keepOld, string agentFolder, out string store)
    {
        DiskInfo disk = VirtualDisk(number);
        VolumeInfo os = disk.Volumes.Where(v => v.FileSystem == "NTFS").MaxBy(v => v.Size)!, system = disk.Volumes.First(v => v.FileSystem == "FAT32");
        string osLetter = DiskService.AssignLetter(os), systemLetter = DiskService.AssignLetter(system, "SYZ");
        try
        {
            var target = new OsTarget(osLetter + "\\", DiskService.ReadVolume(system.GuidPath)!, "UEFI", systemLetter + @"\EFI\Microsoft\Boot\BCD") { SdiOnSystemPartition = systemLetter };
            store = target.BcdStore!;
            (SetupOptions setup, string? payload) = WithPlaybook(TestSetup);
            var stager = new ReinstallStager(new ReinstallRequest(iso, index, keepOld, setup, false, agentFolder, payload), target, Printer(ReinstallStager.Steps), Console.WriteLine);
            stager.Run(default);
            foreach (string f in Directory.EnumerateFiles(osLetter + @"\$Nakat")) Console.WriteLine($"  {Path.GetFileName(f)}: {new FileInfo(f).Length / 1048576.0:F1} МБ");
            DiskService.FlushVolume(osLetter);
            DiskService.FlushVolume(systemLetter);
            return stager.Plan!;
        }
        finally { DiskService.RemoveLetter(systemLetter); }
    }
}
