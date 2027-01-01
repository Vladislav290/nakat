using System.Text;
using Nakat.Core.IO;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Nakat.Core.Flash;

/// <summary>Строит раздел FAT32 целиком в памяти: загрузочный сектор, обе таблицы FAT и каталоги. Файлы лежат подряд.</summary>
public static class Fat32Builder
{
    public const long MaxFileSize = uint.MaxValue;
    const uint EndOfChain = 0x0FFFFFFF;
    const int EntrySize = 32;

    public sealed record Result(IReadOnlyList<DiskSegment> Segments, long UsedLength, int ClusterSize);

    /// <param name="partitionOffset">Начало раздела на диске в байтах.</param>
    /// <param name="dataAlignment">Данные начинаются с границы, кратной блоку стирания флешки.</param>
    public static Result Build(FsNode root, long partitionOffset, long partitionLength, int sectorSize, string label, int dataAlignment = 4 << 20)
    {
        foreach (var (path, n) in root.Walk())
            if (!n.IsDirectory && n.Length > MaxFileSize) throw new NotSupportedException(F($"Файл «{path}» больше 4 ГБ и не помещается в FAT32."));

        long sectors = partitionLength / sectorSize;
        if (sectors > uint.MaxValue) sectors = uint.MaxValue;
        var (sectorsPerCluster, reserved, fatSectors, clusters) = Geometry(sectors, sectorSize, partitionOffset, dataAlignment);
        int cluster = sectorsPerCluster * sectorSize;

        // Раскладка: корень, папки, затем файлы в порядке расположения в ISO.
        long next = 2;
        var directories = new List<(FsNode Node, FsNode? Parent)> { (root, null) };
        for (int i = 0; i < directories.Count; i++)
        {
            FsNode d = directories[i].Node;
            d.ClusterCount = Math.Max(1, (DirectorySize(d, i == 0) + cluster - 1) / cluster);
            d.FirstCluster = next;
            next += d.ClusterCount;
            foreach (FsNode c in d.Children) if (c.IsDirectory) directories.Add((c, d));
        }
        var files = root.Walk().Select(x => x.Node).Where(n => !n.IsDirectory).OrderBy(n => n.Order).ToList();
        foreach (FsNode f in files)
        {
            f.ClusterCount = (f.Length + cluster - 1) / cluster;
            f.FirstCluster = f.ClusterCount == 0 ? 0 : next;
            next += f.ClusterCount;
        }
        long usedClusters = next - 2;
        if (usedClusters > clusters) throw new IOException(F($"На флешке не хватает места: нужно {(usedClusters * cluster + partitionOffset) / 1e9:F1} ГБ."));

        var fat = new byte[checked((int)(((next * 4 + sectorSize - 1) / sectorSize) * sectorSize))];
        WriteUInt32LittleEndian(fat, 0x0FFFFFF8);
        WriteUInt32LittleEndian(fat.AsSpan(4), EndOfChain);
        foreach (FsNode n in directories.Select(d => d.Node).Concat(files))
            for (long c = 0; c < n.ClusterCount; c++)
                WriteUInt32LittleEndian(fat.AsSpan((int)((n.FirstCluster + c) * 4)), c + 1 == n.ClusterCount ? EndOfChain : (uint)(n.FirstCluster + c + 1));

        uint serial = (uint)Random.Shared.Next();
        string cleanLabel = CleanLabel(label);
        byte[] reservedArea = BuildReserved(sectorSize, sectorsPerCluster, reserved, fatSectors, sectors, partitionOffset / sectorSize, cleanLabel, serial, clusters - usedClusters, next);

        var segments = new List<DiskSegment>();
        void Add(long offset, IRandomReader source, long length) => segments.Add(new DiskSegment(partitionOffset + offset, source, 0, length));
        Add(0, new MemoryReader(reservedArea), reservedArea.Length);
        Add((long)reserved * sectorSize, new MemoryReader(fat), fat.Length);
        Add((reserved + fatSectors) * sectorSize, new MemoryReader(fat), fat.Length);
        long data = (reserved + 2 * fatSectors) * sectorSize;
        long At(FsNode n) => data + (n.FirstCluster - 2) * cluster;

        for (int i = 0; i < directories.Count; i++)
        {
            var (node, parent) = directories[i];
            byte[] bytes = BuildDirectory(node, parent, i == 0 ? cleanLabel : null);
            Add(At(node), new MemoryReader(bytes), bytes.Length);
        }
        foreach (FsNode f in files) if (f.Length > 0) Add(At(f), f.Content!, f.Length);
        return new Result(segments, data + usedClusters * cluster, cluster);
    }

    static (int SectorsPerCluster, int Reserved, long FatSectors, long Clusters) Geometry(long sectors, int sectorSize, long partitionOffset, int alignment)
    {
        // Чем крупнее кластер, тем меньше таблица FAT. 32 КБ понимают все прошивки.
        for (int cluster = 32768; cluster >= sectorSize; cluster /= 2)
        {
            int spc = cluster / sectorSize;
            long fat = ((sectors / spc + 2) * 4 + sectorSize - 1) / sectorSize;
            long start = partitionOffset / sectorSize, align = alignment / sectorSize;
            long data = (start + 32 + 2 * fat + align - 1) / align * align - start;
            long reserved = data - 2 * fat;
            if (reserved > 65535) { reserved = 32; data = reserved + 2 * fat; }
            long clusters = (sectors - data) / spc;
            if (clusters >= 65525 + 16 && clusters < 0x0FFFFFF0) return (spc, (int)reserved, fat, clusters);
        }
        throw new NotSupportedException(T("Раздел слишком мал для FAT32."));
    }

    static byte[] BuildReserved(int sectorSize, int spc, int reserved, long fatSectors, long sectors, long hidden, string label, uint serial, long free, long nextFree)
    {
        var area = new byte[8 * sectorSize];
        Span<byte> b = area;
        b[0] = 0xEB; b[1] = 0x58; b[2] = 0x90;
        "MSDOS5.0"u8.CopyTo(b[3..]);
        WriteUInt16LittleEndian(b[11..], (ushort)sectorSize);
        b[13] = (byte)spc;
        WriteUInt16LittleEndian(b[14..], (ushort)reserved);
        b[16] = 2;
        b[21] = 0xF8;
        WriteUInt16LittleEndian(b[24..], 63);
        WriteUInt16LittleEndian(b[26..], 255);
        WriteUInt32LittleEndian(b[28..], (uint)hidden);
        WriteUInt32LittleEndian(b[32..], (uint)sectors);
        WriteUInt32LittleEndian(b[36..], (uint)fatSectors);
        WriteUInt32LittleEndian(b[44..], 2);
        WriteUInt16LittleEndian(b[48..], 1);
        WriteUInt16LittleEndian(b[50..], 6);
        b[64] = 0x80;
        b[66] = 0x29;
        WriteUInt32LittleEndian(b[67..], serial);
        Encoding.ASCII.GetBytes(label.PadRight(11)).CopyTo(b[71..]);
        "FAT32   "u8.CopyTo(b[82..]);
        // Пока bootsect не записал загрузчик BIOS: int 18h и остановка.
        b[90] = 0xCD; b[91] = 0x18; b[92] = 0xF4; b[93] = 0xEB; b[94] = 0xFD;
        b[510] = 0x55; b[511] = 0xAA;

        Span<byte> info = b[sectorSize..];
        WriteUInt32LittleEndian(info, 0x41615252);
        WriteUInt32LittleEndian(info[484..], 0x61417272);
        WriteUInt32LittleEndian(info[488..], (uint)free);
        WriteUInt32LittleEndian(info[492..], (uint)nextFree);
        info[510] = 0x55; info[511] = 0xAA;
        b[(2 * sectorSize + 510)..][0] = 0x55;
        b[(2 * sectorSize + 511)..][0] = 0xAA;
        b[..(2 * sectorSize)].CopyTo(b[(6 * sectorSize)..]);
        return area;
    }

    // ------------------------------------------------ Каталоги

    static int DirectorySize(FsNode d, bool isRoot)
    {
        int entries = isRoot ? 1 : 2;
        foreach (FsNode c in d.Children) entries += 1 + LongEntries(c.Name);
        return entries * EntrySize;
    }

    static int LongEntries(string name) => NeedsLongName(name) ? (name.Length + 12) / 13 : 0;

    static bool NeedsLongName(string name)
    {
        int dot = name.LastIndexOf('.');
        string b = dot < 0 ? name : name[..dot], e = dot < 0 ? "" : name[(dot + 1)..];
        return b.Length is 0 or > 8 || e.Length > 3 || (dot >= 0 && e.Length == 0) || !name.All(c => c == '.' || IsShortChar(c)) || name.Count(c => c == '.') > 1;
    }

    static bool IsShortChar(char c) => c is >= 'A' and <= 'Z' or >= '0' and <= '9' || "$%'-_@~`!(){}^#&".Contains(c);

    static byte[] BuildDirectory(FsNode d, FsNode? parent, string? label)
    {
        var bytes = new byte[DirectorySize(d, parent is null)];
        int pos = 0;
        if (parent is null)
        {
            Encoding.ASCII.GetBytes(label!.PadRight(11)).CopyTo(bytes.AsSpan());
            bytes[11] = 0x08;
            WriteTime(bytes.AsSpan(22), DateTime.Now);
            pos = EntrySize;
        }
        else
        {
            WriteShort(bytes.AsSpan(0, EntrySize), ".          "u8, d, d.FirstCluster);
            // Ссылка на корень по стандарту записывается нулём.
            WriteShort(bytes.AsSpan(EntrySize, EntrySize), "..         "u8, parent, parent.Name.Length == 0 ? 0 : parent.FirstCluster);
            pos = 2 * EntrySize;
        }

        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (FsNode c in d.Children) if (!NeedsLongName(c.Name)) used.Add(Plain(c.Name));
        foreach (FsNode c in d.Children)
        {
            bool isLong = NeedsLongName(c.Name);
            string shortName = isLong ? MakeShort(c.Name, used) : Plain(c.Name);
            byte[] raw = Encoding.ASCII.GetBytes(shortName);
            if (isLong)
            {
                byte sum = 0;
                foreach (byte x in raw) sum = (byte)(((sum & 1) << 7) + (sum >> 1) + x);
                int count = LongEntries(c.Name);
                for (int i = count; i >= 1; i--, pos += EntrySize) WriteLong(bytes.AsSpan(pos, EntrySize), c.Name, i, i == count, sum);
            }
            WriteShort(bytes.AsSpan(pos, EntrySize), raw, c, c.FirstCluster);
            pos += EntrySize;
        }
        return bytes;
    }

    static string Plain(string name)
    {
        int dot = name.LastIndexOf('.');
        return dot < 0 ? name.PadRight(11) : name[..dot].PadRight(8) + name[(dot + 1)..].PadRight(3);
    }

    static string MakeShort(string name, HashSet<string> used)
    {
        int dot = name.LastIndexOf('.');
        static string Clean(string s) => string.Concat(s.ToUpperInvariant().Where(c => c is not (' ' or '.')).Select(c => IsShortChar(c) ? c : '_'));
        string b = Clean(dot <= 0 ? name : name[..dot]), e = dot <= 0 ? "" : Clean(name[(dot + 1)..]);
        if (e.Length > 3) e = e[..3];
        if (b.Length == 0) b = "_";

        // Имя вида bootmgr.efi укладывается в 8.3 без хвоста ~1: загрузчик BIOS ищет BOOTMGR именно по короткому имени.
        bool lossless = b.Length <= 8 && name.Equals(e.Length == 0 ? b : b + "." + e, StringComparison.OrdinalIgnoreCase);
        if (lossless)
        {
            string direct = b.PadRight(8) + e.PadRight(3);
            if (used.Add(direct)) return direct;
        }
        for (int i = 1; ; i++)
        {
            string tail = "~" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            string candidate = (b[..Math.Min(b.Length, 8 - tail.Length)] + tail).PadRight(8) + e.PadRight(3);
            if (used.Add(candidate)) return candidate;
        }
    }

    static void WriteLong(Span<byte> e, string name, int index, bool last, byte checksum)
    {
        ReadOnlySpan<int> slots = [1, 3, 5, 7, 9, 14, 16, 18, 20, 22, 24, 28, 30];
        e[0] = (byte)(index | (last ? 0x40 : 0));
        e[11] = 0x0F;
        e[13] = checksum;
        for (int i = 0; i < 13; i++)
        {
            int at = (index - 1) * 13 + i;
            WriteUInt16LittleEndian(e[slots[i]..], at < name.Length ? name[at] : at == name.Length ? (ushort)0 : (ushort)0xFFFF);
        }
    }

    static void WriteShort(Span<byte> e, ReadOnlySpan<byte> name, FsNode n, long cluster)
    {
        name.CopyTo(e);
        e[11] = (byte)(n.IsDirectory ? 0x10 : 0x20);
        WriteTime(e[14..], n.Modified);
        WriteUInt16LittleEndian(e[18..], (ushort)ToDate(n.Modified));
        WriteUInt16LittleEndian(e[20..], (ushort)(cluster >> 16));
        WriteTime(e[22..], n.Modified);
        WriteUInt16LittleEndian(e[26..], (ushort)cluster);
        WriteUInt32LittleEndian(e[28..], n.IsDirectory ? 0 : (uint)n.Length);
    }

    static void WriteTime(Span<byte> e, DateTime t)
    {
        WriteUInt16LittleEndian(e, (ushort)(t.Hour << 11 | t.Minute << 5 | t.Second / 2));
        WriteUInt16LittleEndian(e[2..], (ushort)ToDate(t));
    }

    static int ToDate(DateTime t) => (Math.Clamp(t.Year, 1980, 2107) - 1980) << 9 | t.Month << 5 | t.Day;

    public static string CleanLabel(string label)
    {
        string s = string.Concat(label.ToUpperInvariant().Where(c => c is >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '-' or ' ')).Trim();
        if (s.Length > 11) s = s[..11].Trim();
        return s.Length == 0 ? "WINDOWS" : s;
    }
}
