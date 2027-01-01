using System.Text;
using Nakat.Core.IO;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Nakat.Core.Iso;

/// <summary>
/// Чтение UDF 1.02–2.01 (ECMA-167): этим форматом записаны все официальные ISO Windows.
/// ISO 9660 в них почти пустой и содержит только readme.txt.
/// </summary>
internal sealed class UdfReader
{
    const int Sector = 2048;
    const int MaxDepth = 64;

    readonly IRandomReader _r;
    long _partitionStart;
    int _blockSize = Sector;

    UdfReader(IRandomReader r) => _r = r;

    public static IsoEntry? TryRead(IRandomReader r, out string? label)
    {
        label = null;
        if (r.Length < 257L * Sector) return null;
        var udf = new UdfReader(r);
        byte[] anchor = udf.ReadSectors(256, 1);
        if (ReadUInt16LittleEndian(anchor) != 2 || !ChecksumOk(anchor)) return null;

        uint seqLength = ReadUInt32LittleEndian(anchor.AsSpan(16));
        uint seqLocation = ReadUInt32LittleEndian(anchor.AsSpan(20));
        byte[]? logical = null;
        var partitions = new Dictionary<ushort, uint>();
        for (uint i = 0; i < Math.Min(seqLength / Sector, 64); i++)
        {
            byte[] d = udf.ReadSectors(seqLocation + i, 1);
            ushort tag = ReadUInt16LittleEndian(d);
            if (tag == 8) break;
            if (!ChecksumOk(d)) continue;
            if (tag == 5) partitions[ReadUInt16LittleEndian(d.AsSpan(22))] = ReadUInt32LittleEndian(d.AsSpan(188));
            else if (tag == 6) logical = d;
        }
        if (logical is null || partitions.Count == 0) return null;

        udf._blockSize = (int)ReadUInt32LittleEndian(logical.AsSpan(212));
        if (udf._blockSize != Sector) return null;
        label = DString(logical.AsSpan(84, 128));

        // Нужна обычная карта разделов (тип 1). UDF 2.50 с отдельным разделом метаданных у ISO Windows не встречается.
        int mapsLength = (int)ReadUInt32LittleEndian(logical.AsSpan(264));
        if (mapsLength < 6 || logical[440] != 1) return null;
        ushort partitionNumber = ReadUInt16LittleEndian(logical.AsSpan(444));
        if (!partitions.TryGetValue(partitionNumber, out uint start)) return null;
        udf._partitionStart = start;

        uint fsdBlock = ReadUInt32LittleEndian(logical.AsSpan(252));
        byte[] fsd = udf.ReadBlocks(fsdBlock, 1);
        if (ReadUInt16LittleEndian(fsd) != 256) return null;
        uint rootBlock = ReadUInt32LittleEndian(fsd.AsSpan(404));
        return udf.ReadNode("", rootBlock, 0);
    }

    IsoEntry ReadNode(string name, uint icbBlock, int depth)
    {
        if (depth > MaxDepth) throw new InvalidDataException(T("В образе слишком глубокая вложенность папок."));
        byte[] icb = ReadBlocks(icbBlock, 1);
        ushort tag = ReadUInt16LittleEndian(icb);
        if (tag is not (261 or 266)) throw new InvalidDataException(F($"Повреждена запись файла «{name}» в ISO."));
        bool extended = tag == 266;

        byte fileType = icb[27];
        int adType = ReadUInt16LittleEndian(icb.AsSpan(34)) & 7;
        long length = (long)ReadUInt64LittleEndian(icb.AsSpan(56));
        DateTime modified = Timestamp(icb.AsSpan(extended ? 92 : 84, 12));
        int eaLength = (int)ReadUInt32LittleEndian(icb.AsSpan(extended ? 208 : 168));
        int adLength = (int)ReadUInt32LittleEndian(icb.AsSpan(extended ? 212 : 172));
        int adStart = (extended ? 216 : 176) + eaLength;
        if (adStart < 0 || adLength < 0 || adStart + adLength > icb.Length) throw new InvalidDataException(F($"Повреждена запись файла «{name}» в ISO."));

        byte[]? inline = null;
        List<Extent> extents = [];
        if (adType == 3) inline = icb.AsSpan(adStart, (int)Math.Min(length, adLength)).ToArray();
        else extents = ReadExtents(icb.AsSpan(adStart, adLength).ToArray(), adType, length);

        bool directory = fileType == 4;
        var entry = new IsoEntry { Name = name, IsDirectory = directory, Length = directory ? 0 : length, Modified = modified, Extents = extents, Inline = inline };
        if (directory) ReadDirectory(entry, inline ?? ReadExtentData(extents, length), depth);
        return entry;
    }

    void ReadDirectory(IsoEntry directory, byte[] data, int depth)
    {
        for (int pos = 0; pos + 38 <= data.Length;)
        {
            if (ReadUInt16LittleEndian(data.AsSpan(pos)) != 257) break;
            byte flags = data[pos + 18];
            int nameLength = data[pos + 19];
            uint icb = ReadUInt32LittleEndian(data.AsSpan(pos + 24));
            int implLength = ReadUInt16LittleEndian(data.AsSpan(pos + 36));
            int nameStart = pos + 38 + implLength;
            if (nameStart + nameLength > data.Length) throw new InvalidDataException(T("Повреждён каталог ISO."));
            bool deleted = (flags & 4) != 0, parent = (flags & 8) != 0;
            if (!deleted && !parent && nameLength > 1)
                directory.Children.Add(ReadNode(CString(data.AsSpan(nameStart, nameLength)), icb, depth + 1));
            pos += (38 + implLength + nameLength + 3) & ~3;
        }
    }

    List<Extent> ReadExtents(byte[] ads, int type, long length)
    {
        int size = type switch { 0 => 8, 1 => 16, _ => throw new InvalidDataException(T("Неизвестный тип размещения файла в UDF.")) };
        var list = new List<Extent>();
        long total = 0;
        for (int pos = 0; pos + size <= ads.Length && total < length;)
        {
            uint raw = ReadUInt32LittleEndian(ads.AsSpan(pos));
            uint block = ReadUInt32LittleEndian(ads.AsSpan(pos + 4));
            long bytes = raw & 0x3FFFFFFF;
            uint kind = raw >> 30;
            pos += size;
            if (bytes == 0) break;
            if (kind == 3)
            {
                // Описания не поместились в запись файла, продолжение в отдельном блоке.
                byte[] next = ReadBlocks(block, 1);
                if (ReadUInt16LittleEndian(next) != 258) throw new InvalidDataException(T("Повреждён список фрагментов файла в ISO."));
                int nextLength = (int)ReadUInt32LittleEndian(next.AsSpan(20));
                ads = next.AsSpan(24, Math.Min(nextLength, next.Length - 24)).ToArray();
                pos = 0;
                continue;
            }
            if (kind != 0) throw new InvalidDataException(T("В ISO есть незаписанные фрагменты: образ повреждён."));
            long take = Math.Min(bytes, length - total);
            list.Add(new Extent((_partitionStart + block) * Sector, take));
            total += take;
        }
        return list;
    }

    byte[] ReadExtentData(List<Extent> extents, long length)
    {
        if (length > 64 << 20) throw new InvalidDataException(T("Каталог ISO неправдоподобно большой."));
        var data = new byte[length];
        new ExtentReader(_r, extents, length).Read(0, data);
        return data;
    }

    byte[] ReadSectors(long sector, int count)
    {
        var b = new byte[count * Sector];
        _r.Read(sector * Sector, b);
        return b;
    }

    byte[] ReadBlocks(long block, int count) => ReadSectors(_partitionStart + block, count);

    static bool ChecksumOk(ReadOnlySpan<byte> tag)
    {
        byte sum = 0;
        for (int i = 0; i < 16; i++) if (i != 4) sum += tag[i];
        return sum == tag[4];
    }

    static string DString(ReadOnlySpan<byte> field)
    {
        int n = field[^1];
        return n is > 1 and < 128 ? CString(field[..n]) : "";
    }

    static string CString(ReadOnlySpan<byte> s) => s[0] switch
    {
        8 => Encoding.Latin1.GetString(s[1..]),
        16 => Encoding.BigEndianUnicode.GetString(s[1..]),
        _ => throw new InvalidDataException(T("Неизвестная кодировка имени в UDF.")),
    };

    static DateTime Timestamp(ReadOnlySpan<byte> t)
    {
        int year = ReadInt16LittleEndian(t[2..]);
        try { return year is < 1980 or > 2107 ? new DateTime(2024, 1, 1) : new DateTime(year, t[4], t[5], t[6], t[7], Math.Min((int)t[8], 59)); }
        catch (ArgumentOutOfRangeException) { return new DateTime(2024, 1, 1); }
    }
}
