using System.Text;
using Nakat.Core.IO;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Nakat.Core.Iso;

/// <summary>ISO 9660 с длинными именами Joliet или Rock Ridge: сборки WinPE, LiveCD, утилиты.</summary>
internal sealed class Iso9660Reader
{
    const int Sector = 2048;
    readonly IRandomReader _r;
    readonly bool _joliet;
    readonly HashSet<uint> _visited = [];

    Iso9660Reader(IRandomReader r, bool joliet) { _r = r; _joliet = joliet; }

    public static IsoEntry? TryRead(IRandomReader r, out string format)
    {
        format = "ISO 9660";
        byte[]? primary = null, joliet = null;
        var d = new byte[Sector];
        for (int i = 16; i < 48 && (i + 1L) * Sector <= r.Length; i++)
        {
            r.Read((long)i * Sector, d);
            if (!d.AsSpan(1, 5).SequenceEqual("CD001"u8) || d[0] == 255) break;
            if (d[0] == 1) primary ??= (byte[])d.Clone();
            else if (d[0] == 2 && d[88] == 0x25 && d[89] == 0x2F && d[90] is 0x40 or 0x43 or 0x45) joliet ??= (byte[])d.Clone();
        }
        if (primary is null) return null;
        if (joliet is not null)
        {
            format = "ISO 9660 (Joliet)";
            return new Iso9660Reader(r, true).ReadRoot(joliet);
        }
        return new Iso9660Reader(r, false).ReadRoot(primary);
    }

    IsoEntry ReadRoot(byte[] descriptor)
    {
        var root = new IsoEntry { Name = "", IsDirectory = true };
        ReadDirectory(root, ReadUInt32LittleEndian(descriptor.AsSpan(158)), ReadUInt32LittleEndian(descriptor.AsSpan(166)), 0);
        return root;
    }

    void ReadDirectory(IsoEntry directory, uint block, uint length, int depth)
    {
        if (depth > 64 || length > 64 << 20 || !_visited.Add(block)) return;
        var data = new byte[length];
        _r.Read((long)block * Sector, data);

        string? pendingName = null;
        var pending = new List<Extent>();
        long pendingLength = 0;

        for (int pos = 0; pos + 33 < data.Length;)
        {
            int size = data[pos];
            if (size == 0) { pos = (pos / Sector + 1) * Sector; continue; }
            if (pos + size > data.Length) break;
            ReadOnlySpan<byte> rec = data.AsSpan(pos, size);
            pos += size;

            uint fileBlock = ReadUInt32LittleEndian(rec[2..]) + rec[1];
            uint fileLength = ReadUInt32LittleEndian(rec[10..]);
            byte flags = rec[25];
            int nameLength = rec[32];
            if (nameLength == 1 && rec[33] is 0 or 1) continue;

            string name = ReadName(rec, nameLength);
            DateTime modified = ReadTime(rec.Slice(18, 7));

            if ((flags & 2) != 0)
            {
                var child = new IsoEntry { Name = name, IsDirectory = true, Modified = modified };
                directory.Children.Add(child);
                ReadDirectory(child, fileBlock, fileLength, depth + 1);
                continue;
            }

            // Файлы больше 4 ГБ хранятся несколькими записями подряд с одним именем.
            if (pendingName is not null && pendingName != name) { pending.Clear(); pendingLength = 0; }
            pendingName = name;
            pending.Add(new Extent((long)fileBlock * Sector, fileLength));
            pendingLength += fileLength;
            if ((flags & 0x80) != 0) continue;
            directory.Children.Add(new IsoEntry { Name = name, Length = pendingLength, Modified = modified, Extents = [.. pending] });
            pendingName = null;
            pending.Clear();
            pendingLength = 0;
        }
    }

    string ReadName(ReadOnlySpan<byte> rec, int nameLength)
    {
        ReadOnlySpan<byte> raw = rec.Slice(33, nameLength);
        if (!_joliet && RockRidgeName(rec, nameLength) is { } rr) return rr;
        string name = _joliet ? Encoding.BigEndianUnicode.GetString(raw) : Encoding.ASCII.GetString(raw);
        int version = name.LastIndexOf(';');
        if (version > 0) name = name[..version];
        return name.TrimEnd('.');
    }

    static string? RockRidgeName(ReadOnlySpan<byte> rec, int nameLength)
    {
        int pos = 33 + nameLength + (nameLength % 2 == 0 ? 1 : 0);
        var sb = new StringBuilder();
        while (pos + 4 <= rec.Length)
        {
            int len = rec[pos + 2];
            if (len < 4 || pos + len > rec.Length) break;
            if (rec[pos] == 'N' && rec[pos + 1] == 'M' && len > 5) sb.Append(Encoding.UTF8.GetString(rec.Slice(pos + 5, len - 5)));
            pos += len;
        }
        return sb.Length > 0 ? sb.ToString() : null;
    }

    static DateTime ReadTime(ReadOnlySpan<byte> t)
    {
        try { return new DateTime(1900 + t[0], t[1], t[2], t[3], t[4], Math.Min((int)t[5], 59)); }
        catch (ArgumentOutOfRangeException) { return new DateTime(2024, 1, 1); }
    }
}
