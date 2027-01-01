using System.Numerics;
using Nakat.Core.IO;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Nakat.Core.Flash;

/// <summary>
/// Раздел exFAT для образов, которые нельзя разделить на .swm (сжатый install.esd больше 4 ГБ).
/// Все файлы непрерывны, поэтому цепочки FAT для них не нужны.
/// </summary>
public static class ExFatBuilder
{
    public static Fat32Builder.Result Build(FsNode root, long partitionOffset, long partitionLength, int sectorSize, string label, int dataAlignment = 4 << 20)
    {
        long sectors = partitionLength / sectorSize;
        int cluster = partitionLength >= 32L << 30 ? 128 << 10 : 32 << 10;
        int sectorShift = BitOperations.Log2((uint)sectorSize), clusterShift = BitOperations.Log2((uint)(cluster / sectorSize));
        long start = partitionOffset / sectorSize, align = dataAlignment / sectorSize;

        const int fatOffset = 128;
        long fatLength = ((sectors / (cluster / sectorSize) + 2) * 4 + sectorSize - 1) / sectorSize;
        long heap = (start + fatOffset + fatLength + align - 1) / align * align - start;
        long clusters = (sectors - heap) / (cluster / sectorSize);
        if (clusters < 16 || clusters > 0xFFFFFFF0) throw new NotSupportedException(T("Неподходящий размер раздела для exFAT."));

        byte[] upcase = BuildUpcase();
        long bitmapBytes = (clusters + 7) / 8;
        long next = 2;
        long Allocate(long bytes, out long count) { count = (bytes + cluster - 1) / cluster; long first = next; next += count; return first; }
        long bitmapCluster = Allocate(bitmapBytes, out long bitmapClusters);
        long upcaseCluster = Allocate(upcase.Length, out long upcaseClusters);

        var directories = new List<FsNode> { root };
        for (int i = 0; i < directories.Count; i++)
        {
            FsNode d = directories[i];
            int size = (i == 0 ? 96 : 0) + d.Children.Sum(c => EntryCount(c.Name) * 32);
            d.FirstCluster = Allocate(Math.Max(1, size), out d.ClusterCount);
            directories.AddRange(d.Children.Where(c => c.IsDirectory));
        }
        var files = root.Walk().Select(x => x.Node).Where(n => !n.IsDirectory).OrderBy(n => n.Order).ToList();
        foreach (FsNode f in files)
        {
            f.ClusterCount = 0;
            f.FirstCluster = f.Length == 0 ? 0 : Allocate(f.Length, out f.ClusterCount);
        }
        long used = next - 2;
        if (used > clusters) throw new IOException(F($"На флешке не хватает места: нужно {(used * cluster + partitionOffset) / 1e9:F1} ГБ."));

        // Цепочки FAT нужны только служебным объектам и корню.
        long lastChained = directories[0].FirstCluster + directories[0].ClusterCount;
        var fat = new byte[((lastChained * 4 + sectorSize - 1) / sectorSize) * sectorSize];
        WriteUInt32LittleEndian(fat, 0xFFFFFFF8);
        WriteUInt32LittleEndian(fat.AsSpan(4), 0xFFFFFFFF);
        void Chain(long first, long count)
        {
            for (long c = 0; c < count; c++) WriteUInt32LittleEndian(fat.AsSpan((int)((first + c) * 4)), c + 1 == count ? 0xFFFFFFFF : (uint)(first + c + 1));
        }
        Chain(bitmapCluster, bitmapClusters);
        Chain(upcaseCluster, upcaseClusters);
        Chain(root.FirstCluster, root.ClusterCount);

        var bitmap = new byte[bitmapBytes];
        bitmap.AsSpan(0, (int)(used / 8)).Fill(0xFF);
        if (used % 8 != 0) bitmap[used / 8] = (byte)((1 << (int)(used % 8)) - 1);

        byte[] boot = BuildBoot(sectorSize, start, sectors, fatOffset, fatLength, heap, clusters, root.FirstCluster, sectorShift, clusterShift, (int)(used * 100 / clusters));
        var segments = new List<DiskSegment>();
        void Add(long offset, IRandomReader source, long length) => segments.Add(new DiskSegment(partitionOffset + offset, source, 0, length));
        long At(long c) => heap * sectorSize + (c - 2) * cluster;
        Add(0, new MemoryReader(boot), boot.Length);
        Add((long)fatOffset * sectorSize, new MemoryReader(fat), fat.Length);
        Add(At(bitmapCluster), new MemoryReader(bitmap), bitmap.Length);
        Add(At(upcaseCluster), new MemoryReader(upcase), upcase.Length);
        for (int i = 0; i < directories.Count; i++)
        {
            byte[] bytes = BuildDirectory(directories[i], cluster, i == 0 ? (label, bitmapCluster, bitmapBytes, upcaseCluster, upcase) : null);
            Add(At(directories[i].FirstCluster), new MemoryReader(bytes), bytes.Length);
        }
        foreach (FsNode f in files) if (f.Length > 0) Add(At(f.FirstCluster), f.Content!, f.Length);
        return new Fat32Builder.Result(segments, At(2 + used), cluster);
    }

    static int EntryCount(string name) => 2 + (name.Length + 14) / 15;

    static byte[] BuildBoot(int sectorSize, long hidden, long sectors, int fatOffset, long fatLength, long heap, long clusters, long rootCluster, int sectorShift, int clusterShift, int percent)
    {
        var region = new byte[24 * sectorSize];
        Span<byte> b = region;
        b[0] = 0xEB; b[1] = 0x76; b[2] = 0x90;
        "EXFAT   "u8.CopyTo(b[3..]);
        WriteInt64LittleEndian(b[64..], hidden);
        WriteInt64LittleEndian(b[72..], sectors);
        WriteUInt32LittleEndian(b[80..], (uint)fatOffset);
        WriteUInt32LittleEndian(b[84..], (uint)fatLength);
        WriteUInt32LittleEndian(b[88..], (uint)heap);
        WriteUInt32LittleEndian(b[92..], (uint)clusters);
        WriteUInt32LittleEndian(b[96..], (uint)rootCluster);
        WriteUInt32LittleEndian(b[100..], (uint)Random.Shared.Next());
        WriteUInt16LittleEndian(b[104..], 0x0100);
        b[108] = (byte)sectorShift;
        b[109] = (byte)clusterShift;
        b[110] = 1;
        b[111] = 0x80;
        b[112] = (byte)percent;
        b.Slice(120, 390).Fill(0xF4);
        b[510] = 0x55; b[511] = 0xAA;
        for (int i = 1; i <= 8; i++) WriteUInt32LittleEndian(b[((i + 1) * sectorSize - 4)..], 0xAA550000);
        uint sum = 0;
        for (int i = 0; i < 11 * sectorSize; i++)
            if (i is not (106 or 107 or 112)) sum = ((sum & 1) != 0 ? 0x80000000 : 0) + (sum >> 1) + b[i];
        for (int i = 0; i < sectorSize; i += 4) WriteUInt32LittleEndian(b[(11 * sectorSize + i)..], sum);
        b[..(12 * sectorSize)].CopyTo(b[(12 * sectorSize)..]);
        return region;
    }

    /// <summary>Сжатая таблица регистра: латиница a–z, остальные символы без изменений.</summary>
    static byte[] BuildUpcase()
    {
        var words = new List<ushort> { 0xFFFF, 0x61 };
        for (ushort c = 'A'; c <= 'Z'; c++) words.Add(c);
        words.Add(0xFFFF);
        words.Add(0x10000 - 0x7B);
        var bytes = new byte[words.Count * 2];
        for (int i = 0; i < words.Count; i++) WriteUInt16LittleEndian(bytes.AsSpan(i * 2), words[i]);
        return bytes;
    }

    static byte[] BuildDirectory(FsNode d, int cluster, (string Label, long Bitmap, long BitmapBytes, long Upcase, byte[] UpcaseTable)? system)
    {
        var bytes = new byte[d.ClusterCount * cluster];
        int pos = 0;
        if (system is { } s)
        {
            string label = s.Label.Length > 11 ? s.Label[..11] : s.Label;
            bytes[0] = 0x83;
            bytes[1] = (byte)label.Length;
            for (int i = 0; i < label.Length; i++) WriteUInt16LittleEndian(bytes.AsSpan(2 + i * 2), label[i]);
            bytes[32] = 0x81;
            WriteUInt32LittleEndian(bytes.AsSpan(32 + 20), (uint)s.Bitmap);
            WriteInt64LittleEndian(bytes.AsSpan(32 + 24), s.BitmapBytes);
            bytes[64] = 0x82;
            uint sum = 0;
            foreach (byte x in s.UpcaseTable) sum = ((sum & 1) != 0 ? 0x80000000 : 0) + (sum >> 1) + x;
            WriteUInt32LittleEndian(bytes.AsSpan(64 + 4), sum);
            WriteUInt32LittleEndian(bytes.AsSpan(64 + 20), (uint)s.Upcase);
            WriteInt64LittleEndian(bytes.AsSpan(64 + 24), s.UpcaseTable.Length);
            pos = 96;
        }
        foreach (FsNode c in d.Children)
        {
            int count = EntryCount(c.Name);
            Span<byte> set = bytes.AsSpan(pos, count * 32);
            pos += set.Length;
            uint stamp = Stamp(c.Modified);
            set[0] = 0x85;
            set[1] = (byte)(count - 1);
            WriteUInt16LittleEndian(set[4..], (ushort)(c.IsDirectory ? 0x10 : 0x20));
            WriteUInt32LittleEndian(set[8..], stamp);
            WriteUInt32LittleEndian(set[12..], stamp);
            WriteUInt32LittleEndian(set[16..], stamp);

            long length = c.IsDirectory ? c.ClusterCount * cluster : c.Length;
            Span<byte> e = set[32..];
            e[0] = 0xC0;
            e[1] = (byte)(length > 0 ? 3 : 1);
            e[3] = (byte)c.Name.Length;
            ushort hash = 0;
            foreach (char ch in c.Name)
            {
                char u = ch is >= 'a' and <= 'z' ? (char)(ch - 32) : ch;
                hash = (ushort)(((hash & 1) << 15) + (hash >> 1) + (u & 0xFF));
                hash = (ushort)(((hash & 1) << 15) + (hash >> 1) + (u >> 8));
            }
            WriteUInt16LittleEndian(e[4..], hash);
            WriteInt64LittleEndian(e[8..], length);
            WriteUInt32LittleEndian(e[20..], (uint)c.FirstCluster);
            WriteInt64LittleEndian(e[24..], length);

            for (int i = 0; i < c.Name.Length; i++)
            {
                int entry = 64 + i / 15 * 32;
                set[entry] = 0xC1;
                WriteUInt16LittleEndian(set[(entry + 2 + i % 15 * 2)..], c.Name[i]);
            }
            ushort sum = 0;
            for (int i = 0; i < set.Length; i++) if (i is not (2 or 3)) sum = (ushort)(((sum & 1) << 15) + (sum >> 1) + set[i]);
            WriteUInt16LittleEndian(set[2..], sum);
        }
        return bytes;
    }

    static uint Stamp(DateTime t) =>
        (uint)((Math.Clamp(t.Year, 1980, 2107) - 1980) << 25 | t.Month << 21 | t.Day << 16 | t.Hour << 11 | t.Minute << 5 | t.Second / 2);
}
