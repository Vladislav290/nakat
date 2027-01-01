using System.Text;
using Nakat.Core.IO;
using Nakat.Core.Iso;
using Nakat.Core.Wim;

namespace Nakat.Core.Flash;

public enum FlashMode
{
    /// <summary>Файлы ISO на FAT32: так загружаются установщики Windows.</summary>
    WindowsFiles,
    /// <summary>Образ байт в байт, как в balenaEtcher: Linux и готовые образы дисков.</summary>
    RawImage,
}

public enum FlashTable { Mbr, Gpt }

public sealed record FlashOptions
{
    public FlashTable Table { get; init; } = FlashTable.Mbr;
    public string Label { get; init; } = "";
    /// <summary>Содержимое autounattend.xml или null.</summary>
    public string? AnswerFile { get; init; }
    /// <summary>Папка с движком и плейбуком: попадает на флешку в папку nakat.</summary>
    public string? Payload { get; init; }
}

public sealed record FlashPlan(DiskImagePlan Image, FlashMode Mode, IReadOnlyList<FlashPartition> Partitions, string Summary)
{
    /// <summary>Загрузчик старого BIOS после записи ставит bootsect из самой Windows.</summary>
    public bool WantsBiosBootCode { get; init; }
}

public static class FlashPlanner
{
    const long Megabyte = 1 << 20;

    /// <summary>Для тестов: вести себя так, будто install.wim нельзя разделить, как сжатый install.esd.</summary>
    internal static bool TreatAsIndivisible { get; set; }

    public static FlashMode DetectMode(IsoImage iso) =>
        iso.Root.Find("sources") is not null || iso.Root.Find("bootmgr") is not null || !iso.IsHybrid ? FlashMode.WindowsFiles : FlashMode.RawImage;

    /// <summary>Сколько места нужно на флешке.</summary>
    public static long RequiredBytes(IsoImage iso, FlashMode mode) =>
        mode == FlashMode.RawImage ? iso.Length : iso.Root.Walk().Sum(e => e.Entry.Length) + 64 * Megabyte;

    public static FlashPlan Create(IsoImage iso, FlashMode mode, long diskSize, int sectorSize, FlashOptions options) =>
        mode == FlashMode.RawImage ? Raw(new FileReader(iso.Path), diskSize, sectorSize) : Files(iso, diskSize, sectorSize, options);

    public static FlashPlan Raw(IRandomReader image, long diskSize, int sectorSize)
    {
        if (image.Length > diskSize) throw new IOException(F($"Образ ({image.Length / 1e9:F1} ГБ) больше флешки ({diskSize / 1e9:F1} ГБ)."));
        long length = (image.Length + sectorSize - 1) / sectorSize * sectorSize;
        var ranges = new List<Extent> { new(0, length) };
        AddTail(ranges, diskSize);
        var plan = new DiskImagePlan(diskSize, [new DiskSegment(0, image, 0, image.Length)], ranges);
        return new FlashPlan(plan, FlashMode.RawImage, [], T("образ байт в байт"));
    }

    static FlashPlan Files(IsoImage iso, long diskSize, int sectorSize, FlashOptions options)
    {
        FsNode tree = FsNode.FromIso(iso);
        if (!tree.Walk().Any(x => !x.Node.IsDirectory)) throw new InvalidDataException(T("В ISO нет файлов: образ повреждён."));
        string label = Fat32Builder.CleanLabel(options.Label.Length > 0 ? options.Label : iso.Label);
        if (options.AnswerFile is { } answer) tree.Put("autounattend.xml", new MemoryReader(Encoding.UTF8.GetBytes(answer)), 0);

        if (options.Payload is { } payload)
            foreach (string file in Directory.EnumerateFiles(payload))
                tree.Put($"{Deploy.PlaybookFiles.UsbFolder}\\{Path.GetFileName(file)}", new MemoryReader(File.ReadAllBytes(file)), 0);

        string summary = "FAT32";
        FsNode? data = null;
        if (tree.Find("sources\\install.wim") is { } wimNode && wimNode.Length > Fat32Builder.MaxFileSize)
        {
            WimFile wim = WimFile.Open(wimNode.Content!);
            if (!TreatAsIndivisible && WimSplitPlan.CanSplit(wim))
            {
                tree.Remove("sources\\install.wim");
                var parts = WimSplitPlan.Create(wim);
                for (int i = 0; i < parts.Count; i++) tree.Put("sources\\" + parts[i].Name, parts[i].Content, wimNode.Order + i);
                summary = F($"FAT32, install.wim разделён на {parts.Count} части .swm");
            }
        }
        if (tree.Walk().Any(x => x.Node.Length > Fat32Builder.MaxFileSize))
        {
            // Неделимый файл: загрузка с маленького FAT32, полный набор файлов рядом на exFAT.
            data = tree;
            tree = BootOnly(data);
            summary = T("FAT32 для загрузки + exFAT для файлов больше 4 ГБ");
        }

        FlashTable table = diskSize > 2L << 40 ? FlashTable.Gpt : options.Table;
        long end = (diskSize - (table == FlashTable.Gpt ? Megabyte : 0)) / Megabyte * Megabyte;
        // Поле размера в MBR 32-битное.
        if (table == FlashTable.Mbr) end = Math.Min(end, (uint.MaxValue - 4096L) * sectorSize);

        var partitions = new List<FlashPartition>();
        var segments = new List<DiskSegment>();
        var ranges = new List<Extent>();
        if (data is null)
        {
            var p = new FlashPartition(Megabyte, end - Megabyte, 0x0C, "Windows Setup");
            partitions.Add(p);
            var fs = Fat32Builder.Build(tree, p.Offset, p.Length, sectorSize, label);
            segments.AddRange(fs.Segments);
            ranges.Add(new Extent(0, p.Offset + fs.UsedLength));
        }
        else
        {
            long bootSize = (tree.Walk().Sum(x => x.Node.Length + 65536) + 256 * Megabyte) / Megabyte * Megabyte;
            var boot = new FlashPartition(Megabyte, bootSize, 0x0C, "Windows Boot");
            var files = new FlashPartition(Megabyte + bootSize, end - Megabyte - bootSize, 0x07, "Windows Setup");
            if (files.Length < 64 * Megabyte) throw new IOException(T("Флешка слишком маленькая для этого образа."));
            partitions.AddRange([boot, files]);
            var bootFs = Fat32Builder.Build(tree, boot.Offset, boot.Length, sectorSize, "BOOT");
            var dataFs = ExFatBuilder.Build(data, files.Offset, files.Length, sectorSize, label);
            segments.AddRange(bootFs.Segments);
            segments.AddRange(dataFs.Segments);
            ranges.Add(new Extent(0, boot.Offset + bootFs.UsedLength));
            ranges.Add(new Extent(files.Offset, dataFs.UsedLength));
        }
        segments.AddRange(table == FlashTable.Gpt ? PartitionTables.Gpt(partitions, diskSize, sectorSize) : PartitionTables.Mbr(partitions, sectorSize));
        AddTail(ranges, diskSize);
        return new FlashPlan(new DiskImagePlan(diskSize, segments, ranges), FlashMode.WindowsFiles, partitions, summary)
        {
            WantsBiosBootCode = table == FlashTable.Mbr && tree.Find("bootmgr") is not null,
        };
    }

    static FsNode BootOnly(FsNode full)
    {
        FsNode root = FsNode.Directory();
        foreach (var (path, n) in full.Walk())
        {
            if (n.IsDirectory) continue;
            bool inSources = path.StartsWith("sources\\", StringComparison.OrdinalIgnoreCase);
            if (inSources && !path.Equals("sources\\boot.wim", StringComparison.OrdinalIgnoreCase)) continue;
            if (n.Length > Fat32Builder.MaxFileSize) continue;
            root.Put(path, n.Content!, n.Order);
        }
        return root;
    }

    /// <summary>В конце диска могла остаться старая копия GPT. Её нужно затереть, иначе Windows увидит прежние разделы.</summary>
    static void AddTail(List<Extent> ranges, long diskSize)
    {
        long lastEnd = ranges[^1].Offset + ranges[^1].Length;
        long tail = Math.Max(lastEnd, diskSize - Megabyte);
        if (tail < diskSize) ranges.Add(new Extent(tail, diskSize - tail));
    }
}
