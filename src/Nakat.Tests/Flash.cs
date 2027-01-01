using System.Diagnostics;
using System.IO.Hashing;
using Nakat.Core.Disks;
using Nakat.Core.Flash;
using Nakat.Core.IO;
using Nakat.Core.Iso;
using Nakat.Core.Native;

namespace Nakat.Tests;

internal static unsafe partial class Program
{
    static DiskInfo VirtualDisk(int number)
    {
        DiskInfo d = DiskService.GetDisk(number) ?? throw new InvalidOperationException("Нет диска " + number);
        if (d.IsSystem || d.Number == 0 || d.Bus is not (DiskBus.VirtualFile or DiskBus.Virtual)) throw new InvalidOperationException($"Отказ: диск {number} настоящий ({d.Model}).");
        return d;
    }

    static int Disks()
    {
        foreach (DiskInfo d in DiskService.GetDisks())
        {
            Console.WriteLine($"{d.Number}: {d.Model} | {d.BusName} | {d.Size / 1e9:F1} ГБ | сектор {d.SectorSize} | {d.Style} | съёмный {d.Removable} | HDD {d.Rotational} | запрет: {d.BlockReason ?? "-"}");
            foreach (PartitionInfo p in d.Partitions) Console.WriteLine($"     раздел {p.Number} @{p.Offset} {p.Length / 1e9:F2} ГБ {(d.Style == PartitionStyle.Gpt ? p.GptType.ToString() : $"тип {p.MbrType:X2} активный {p.Active}")}");
            foreach (VolumeInfo v in d.Volumes) Console.WriteLine($"     том {v.Letter,2} «{v.Label}» {v.FileSystem} @{v.Offset} свободно {v.Free / 1e9:F1} из {v.Size / 1e9:F1} ГБ");
        }
        return 0;
    }

    static int Flash(string isoPath, int number, string table, bool verify)
    {
        DiskInfo disk = VirtualDisk(number);
        FlashPlanner.TreatAsIndivisible = table.EndsWith("exfat");
        using IsoImage iso = IsoImage.Open(isoPath);
        (Nakat.Core.Deploy.SetupOptions setup, string? payload) = WithPlaybook(TestSetup);
        var sw = Stopwatch.StartNew();
        FlashPlan plan = FlashPlanner.Create(iso, FlashPlanner.DetectMode(iso), disk.Size, disk.SectorSize,
            new FlashOptions { Table = table.StartsWith("gpt") ? FlashTable.Gpt : FlashTable.Mbr, AnswerFile = Nakat.Core.Deploy.AnswerFile.Build(setup with { BypassRequirements = true }, "x64", "en-US", true), Payload = payload });
        Console.WriteLine($"план за {sw.ElapsedMilliseconds} мс: {plan.Summary}; записать {plan.Image.BytesToWrite / 1e9:F2} ГБ; разделов {plan.Partitions.Count}");
        double next = 2;
        var clock = Stopwatch.StartNew();
        FlashResult r = new FlashWriter(plan.Image, p =>
        {
            if (clock.Elapsed.TotalSeconds < next) return;
            next += 6;
            Console.WriteLine($"  {(p.Checking ? "проверка" : "запись")} {p.Done * 100 / p.Total}% {p.BytesPerSecond / 1e6:F0} МБ/с");
        }).WriteToDisk(DiskService.Revalidate(disk, isoPath), verify, default);
        Console.WriteLine($"записано за {r.WriteTime.TotalSeconds:F1} с = {r.WriteSpeed / 1e6:F0} МБ/с; проверка {r.VerifyTime.TotalSeconds:F1} с");
        if (plan.Partitions.Count > 0)
            foreach (FlashPartition p in plan.Partitions)
            {
                VolumeInfo v = DiskService.WaitForVolume(number, p.Offset, TimeSpan.FromSeconds(20));
                string letter = DiskService.AssignLetter(v, "FGHIJK");
                v = DiskService.ReadVolume(v.GuidPath)!;
                Console.WriteLine($"  том {letter} «{v.Label}» {v.FileSystem}, свободно {v.Free / 1e9:F1} из {v.Size / 1e9:F1} ГБ");
            }
        return 0;
    }

    /// <summary>Сверить каждый файл на флешке с тем же файлом в ISO.</summary>
    static int FlashCheck(string isoPath, string root)
    {
        using IsoImage iso = IsoImage.Open(isoPath);
        var expected = iso.Root.Walk().Where(e => !e.Entry.IsDirectory).ToDictionary(e => e.Path, e => e.Entry, StringComparer.OrdinalIgnoreCase);
        var actual = Directory.EnumerateFiles(root, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = true })
            .Select(p => Path.GetRelativePath(root, p)).Where(p => !p.StartsWith("System Volume Information")).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int same = 0;
        var bad = new System.Collections.Concurrent.ConcurrentBag<string>();
        Parallel.ForEach(expected, new ParallelOptions { MaxDegreeOfParallelism = 4 }, e =>
        {
            if (!actual.Contains(e.Key)) { bad.Add("нет на флешке: " + e.Key); return; }
            using var f = new FileReader(Path.Combine(root, e.Key));
            if (f.Length != e.Value.Length) { bad.Add($"размер: {e.Key} {f.Length} вместо {e.Value.Length}"); return; }
            if (!HashOf(f).SequenceEqual(HashOf(iso.OpenFile(e.Value)))) { bad.Add("содержимое: " + e.Key); return; }
            Interlocked.Increment(ref same);
        });
        Console.WriteLine($"совпало {same} из {expected.Count}; лишние: {string.Join(", ", actual.Where(a => !expected.ContainsKey(a)).Take(8))}");
        foreach (string b in bad.Take(10)) Console.WriteLine("  " + b);
        return bad.Count(b => !b.Contains("install.wim")) == 0 ? 0 : 3;
    }

    /// <summary>Сверить начало диска с образом байт в байт и убедиться, что конец диска очищен от старой GPT.</summary>
    static int RawCheck(string image, int number)
    {
        DiskInfo disk = VirtualDisk(number);
        using var file = new FileReader(image);
        using var device = DiskService.OpenDisk(number, Kernel32.GENERIC_READ);
        byte[] a = new byte[4 << 20], b = new byte[4 << 20];
        long different = 0;
        for (long pos = 0; pos < file.Length; pos += a.Length)
        {
            int n = (int)Math.Min(a.Length, file.Length - pos), rounded = (n + disk.SectorSize - 1) / disk.SectorSize * disk.SectorSize;
            file.Read(pos, a.AsSpan(0, n));
            for (int got = 0; got < rounded;) got += RandomAccess.Read(device, b.AsSpan(got, rounded - got), pos + got);
            if (!a.AsSpan(0, n).SequenceEqual(b.AsSpan(0, n))) different++;
        }
        for (int got = 0; got < 1 << 20;) got += RandomAccess.Read(device, b.AsSpan(got, (1 << 20) - got), disk.Size - (1 << 20) + got);
        bool clean = !b.AsSpan(0, 1 << 20).ContainsAnyExcept((byte)0);
        Console.WriteLine($"{file.Length:N0} байт образа, блоков с отличиями {different}, конец диска {(clean ? "пуст" : "НЕ ПУСТ")}; таблица {disk.Style}, разделов {disk.Partitions.Count}");
        return different == 0 ? 0 : 3;
    }

    /// <summary>Режим обновления: ISO подключается только для чтения, ищем его setup.exe. Сам установщик не запускаем.</summary>
    static int FindSetup(string iso)
    {
        Console.WriteLine("найден " + Nakat.App.IsoMount.FindSetup(iso));
        return 0;
    }

    static byte[] HashOf(IRandomReader r)
    {
        var h = new XxHash3();
        var buffer = new byte[1 << 20];
        for (long pos = 0; pos < r.Length;)
        {
            int n = (int)Math.Min(buffer.Length, r.Length - pos);
            r.Read(pos, buffer.AsSpan(0, n));
            h.Append(buffer.AsSpan(0, n));
            pos += n;
        }
        return h.GetCurrentHash();
    }
}
