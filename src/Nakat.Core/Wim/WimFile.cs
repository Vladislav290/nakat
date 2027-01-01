using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Nakat.Core.IO;
using Nakat.Core.Native;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Nakat.Core.Wim;

public enum WimCompression { None = 0, Xpress = 1, Lzx = 2, Lzms = 3 }

/// <summary>SHA-1 содержимого: ключ, по которому WIM связывает файлы и данные.</summary>
[InlineArray(20)]
public struct Sha1Bytes { byte _first; }

public readonly struct Sha1Key : IEquatable<Sha1Key>
{
    readonly ulong _a, _b;
    readonly uint _c;

    public Sha1Key(ReadOnlySpan<byte> hash)
    {
        _a = ReadUInt64LittleEndian(hash);
        _b = ReadUInt64LittleEndian(hash[8..]);
        _c = ReadUInt32LittleEndian(hash[16..]);
    }

    public bool IsZero => _a == 0 && _b == 0 && _c == 0;
    public bool Equals(Sha1Key o) => _a == o._a && _b == o._b && _c == o._c;
    public override bool Equals(object? obj) => obj is Sha1Key k && Equals(k);
    public override int GetHashCode() => (int)_a;

    public void CopyTo(Span<byte> target)
    {
        WriteUInt64LittleEndian(target, _a);
        WriteUInt64LittleEndian(target[8..], _b);
        WriteUInt32LittleEndian(target[16..], _c);
    }

    public override string ToString()
    {
        Span<byte> b = stackalloc byte[20];
        CopyTo(b);
        return Convert.ToHexStringLower(b);
    }
}

/// <summary>Большой ресурс ESD, в котором подряд упакованы данные многих файлов.</summary>
public sealed class SolidResource
{
    public required long Offset { get; init; }
    public required long SizeInWim { get; init; }
    public required long Size { get; init; }
    public required int ChunkSize { get; init; }
    public required WimCompression Compression { get; init; }

    /// <summary>Начало каждого сжатого куска в файле и ещё одна граница в конце.</summary>
    public required long[] ChunkOffsets { get; init; }
    public int ChunkCount => ChunkOffsets.Length - 1;
    public int ChunkLength(int index) => (int)Math.Min(ChunkSize, Size - (long)index * ChunkSize);
}

/// <summary>Уникальное содержимое. На одно содержимое может ссылаться много файлов.</summary>
public sealed class WimBlob
{
    public const byte FlagMetadata = 0x02, FlagCompressed = 0x04, FlagSpanned = 0x08, FlagSolid = 0x10;

    public required Sha1Key Hash { get; init; }
    /// <summary>Смещение в WIM, а для solid — внутри распакованного ресурса.</summary>
    public required long Offset { get; init; }
    public required long SizeInWim { get; init; }
    public required long Size { get; init; }
    public required byte Flags { get; init; }
    public required uint RefCount { get; init; }
    public SolidResource? Solid { get; init; }

    public bool IsMetadata => (Flags & FlagMetadata) != 0;
    public bool IsCompressed => (Flags & FlagCompressed) != 0;
}

/// <summary>Редакция Windows внутри install.wim.</summary>
public sealed record WimImageInfo(
    int Index, string Name, string DisplayName, string Edition, string Architecture, Version Version,
    string Language, long TotalBytes, long FileCount, long DirectoryCount, string InstallationType)
{
    /// <summary>Номер сборки вида 26300.1234.</summary>
    public string Build => Version.Revision > 0 ? $"{Version.Build}.{Version.Revision}" : Version.Build.ToString(CultureInfo.InvariantCulture);
    public bool IsWindows => Version.Major > 0;
}

/// <summary>WIM или ESD. Читается прямо из ISO, без монтирования и распаковки на диск.</summary>
public sealed class WimFile
{
    public const string DamagedMessage = "Данные в образе повреждены. Скорее всего, ISO скачался с ошибкой: скачайте его заново.";
    public const int HeaderSize = 208;
    public const uint FlagSpanned = 0x8, FlagReadOnly = 0x4, FlagRpFix = 0x80;
    const long SolidMagic = 0x100000000;

    public required IRandomReader Source { get; init; }
    public required byte[] Header { get; init; }
    public required uint Flags { get; init; }
    public required WimCompression Compression { get; init; }
    public required int ChunkSize { get; init; }
    public required int ImageCount { get; init; }
    public required int BootIndex { get; init; }
    public required byte[] XmlBytes { get; init; }
    public required IReadOnlyList<WimBlob> Metadata { get; init; }
    public required IReadOnlyList<WimBlob> Blobs { get; init; }
    public required IReadOnlyList<WimImageInfo> Images { get; init; }

    public bool HasSolid => Blobs.Any(b => b.Solid is not null);
    public bool RpFix => (Flags & FlagRpFix) != 0;

    internal readonly record struct ResHeader(long SizeInWim, byte Flags, long Offset, long Size)
    {
        public static ResHeader Read(ReadOnlySpan<byte> d)
        {
            ulong first = ReadUInt64LittleEndian(d);
            return new ResHeader((long)(first & 0xFFFFFFFFFFFFFF), (byte)(first >> 56), ReadInt64LittleEndian(d[8..]), ReadInt64LittleEndian(d[16..]));
        }

        public void Write(Span<byte> d)
        {
            WriteUInt64LittleEndian(d, (ulong)SizeInWim | ((ulong)Flags << 56));
            WriteInt64LittleEndian(d[8..], Offset);
            WriteInt64LittleEndian(d[16..], Size);
        }
    }

    public static WimFile Open(IRandomReader source)
    {
        var h = new byte[HeaderSize];
        if (source.Length < HeaderSize) throw new InvalidDataException(T("Файл образа Windows пустой."));
        source.Read(0, h);
        if (!h.AsSpan(0, 8).SequenceEqual("MSWIM\0\0\0"u8)) throw new InvalidDataException(T("Это не WIM/ESD или файл зашифрован."));
        uint flags = ReadUInt32LittleEndian(h.AsSpan(16));
        int chunk = (int)ReadUInt32LittleEndian(h.AsSpan(20));
        ushort totalParts = ReadUInt16LittleEndian(h.AsSpan(42));
        if (totalParts > 1) throw new InvalidDataException(T("Это одна часть разделённого образа (.swm). Нужен целый install.wim или install.esd."));

        WimCompression compression =
            (flags & 2) == 0 ? WimCompression.None :
            (flags & 0x00020000) != 0 || (flags & 0x00200000) != 0 ? WimCompression.Xpress :
            (flags & 0x00040000) != 0 ? WimCompression.Lzx :
            (flags & 0x00080000) != 0 ? WimCompression.Lzms :
            throw new InvalidDataException(T("Неизвестный вид сжатия WIM."));
        if (chunk == 0) chunk = 32768;

        var wim = new WimFileBuilder(source, compression, chunk);
        ResHeader table = ResHeader.Read(h.AsSpan(48)), xml = ResHeader.Read(h.AsSpan(72));
        var (metadata, blobs) = wim.ReadBlobTable(table);
        byte[] xmlBytes = wim.ReadPlain(xml);

        return new WimFile
        {
            Source = source, Header = h, Flags = flags, Compression = compression, ChunkSize = chunk,
            ImageCount = (int)ReadUInt32LittleEndian(h.AsSpan(44)),
            BootIndex = (int)ReadUInt32LittleEndian(h.AsSpan(120)),
            XmlBytes = xmlBytes, Metadata = metadata, Blobs = blobs, Images = ParseImages(xmlBytes),
        };
    }

    /// <summary>Каталог файлов одной редакции.</summary>
    public WimMetadata LoadMetadata(int index)
    {
        if (index < 1 || index > Metadata.Count) throw new ArgumentOutOfRangeException(nameof(index), T("В образе нет такой редакции."));
        return WimMetadata.Parse(ReadBlob(Metadata[index - 1]));
    }

    /// <summary>Прочитать содержимое целиком и проверить SHA-1.</summary>
    public byte[] ReadBlob(WimBlob blob)
    {
        var builder = new WimFileBuilder(Source, Compression, ChunkSize);
        byte[] data = blob.Solid is null
            ? builder.ReadResource(new ResHeader(blob.SizeInWim, blob.Flags, blob.Offset, blob.Size))
            : builder.ReadSolid(blob);
        if (new Sha1Key(SHA1.HashData(data)) is var actual && !actual.Equals(blob.Hash))
            throw new InvalidDataException(DamagedMessage);
        return data;
    }

    /// <summary>Таблица кусков: где в WIM начинается каждый сжатый кусок ресурса (плюс граница в конце).</summary>
    internal static long[] ParseChunkTable(ReadOnlySpan<byte> table, long resourceOffset, long sizeInWim, long size, int chunkSize)
    {
        int chunks = (int)((size + chunkSize - 1) / chunkSize);
        int entry = size > uint.MaxValue ? 8 : 4;
        long dataStart = resourceOffset + (long)(chunks - 1) * entry;
        var offsets = new long[chunks + 1];
        offsets[0] = dataStart;
        for (int i = 1; i < chunks; i++)
        {
            ReadOnlySpan<byte> e = table[((i - 1) * entry)..];
            offsets[i] = dataStart + (entry == 8 ? ReadInt64LittleEndian(e) : ReadUInt32LittleEndian(e));
        }
        offsets[chunks] = resourceOffset + sizeInWim;
        for (int i = 0; i < chunks; i++)
            if (offsets[i + 1] <= offsets[i]) throw new InvalidDataException(DamagedMessage);
        return offsets;
    }

    internal static int ChunkTableSize(long size, int chunkSize)
    {
        long chunks = (size + chunkSize - 1) / chunkSize;
        return checked((int)((chunks - 1) * (size > uint.MaxValue ? 8 : 4)));
    }

    static List<WimImageInfo> ParseImages(byte[] xml)
    {
        string text = Encoding.Unicode.GetString(xml).TrimStart('\uFEFF').TrimEnd('\0');
        var list = new List<WimImageInfo>();
        foreach (XElement image in XDocument.Parse(text).Root!.Elements("IMAGE"))
        {
            XElement? w = image.Element("WINDOWS"), v = w?.Element("VERSION");
            int N(string name) => int.TryParse(v?.Element(name)?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? n : 0;
            long L(string name) => long.TryParse(image.Element(name)?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long n) ? n : 0;
            string name = image.Element("NAME")?.Value ?? "";
            string arch = w?.Element("ARCH")?.Value switch { "0" => "x86", "5" => "ARM", "6" => "IA-64", "9" => "x64", "12" => "ARM64", _ => "" };
            list.Add(new WimImageInfo(
                (int?)image.Attribute("INDEX") ?? list.Count + 1,
                name,
                image.Element("DISPLAYNAME")?.Value is { Length: > 0 } display ? display : name,
                w?.Element("EDITIONID")?.Value ?? "",
                arch,
                v is null ? new Version(0, 0) : new Version(N("MAJOR"), N("MINOR"), N("BUILD"), N("SPBUILD")),
                w?.Element("LANGUAGES")?.Element("DEFAULT")?.Value ?? w?.Element("LANGUAGES")?.Element("LANGUAGE")?.Value ?? "",
                L("TOTALBYTES"), L("FILECOUNT"), L("DIRCOUNT"),
                w?.Element("INSTALLATIONTYPE")?.Value ?? ""));
        }
        return list;
    }

    /// <summary>Чтение ресурсов на этапе открытия и для одиночных файлов.</summary>
    internal sealed unsafe class WimFileBuilder(IRandomReader source, WimCompression compression, int chunkSize)
    {
        public byte[] ReadPlain(ResHeader r)
        {
            if ((r.Flags & WimBlob.FlagCompressed) != 0) return ReadResource(r);
            var data = new byte[checked((int)r.Size)];
            source.Read(r.Offset, data);
            return data;
        }

        public byte[] ReadResource(ResHeader r)
        {
            var output = new byte[checked((int)r.Size)];
            if ((r.Flags & WimBlob.FlagCompressed) == 0) { source.Read(r.Offset, output); return output; }
            if (r.Size == 0) return output;
            var input = new byte[checked((int)r.SizeInWim)];
            source.Read(r.Offset, input);
            long[] offsets = ParseChunkTable(input, 0, r.SizeInWim, r.Size, chunkSize);
            using var dec = new WimDecompressor(compression, chunkSize);
            fixed (byte* src = input, dst = output)
                for (int i = 0; i + 1 < offsets.Length; i++)
                {
                    long at = (long)i * chunkSize;
                    dec.Decompress(src + offsets[i], (int)(offsets[i + 1] - offsets[i]), dst + at, (int)Math.Min(chunkSize, r.Size - at));
                }
            return output;
        }

        public byte[] ReadSolid(WimBlob blob)
        {
            SolidResource s = blob.Solid!;
            var output = new byte[checked((int)blob.Size)];
            using var dec = s.Compression == WimCompression.None ? null : new WimDecompressor(s.Compression, s.ChunkSize);
            var chunk = new byte[s.ChunkSize];
            for (long done = 0; done < blob.Size;)
            {
                long at = blob.Offset + done;
                int index = (int)(at / s.ChunkSize), inside = (int)(at % s.ChunkSize), length = s.ChunkLength(index);
                var input = new byte[s.ChunkOffsets[index + 1] - s.ChunkOffsets[index]];
                source.Read(s.ChunkOffsets[index], input);
                fixed (byte* src = input, dst = chunk)
                {
                    if (dec is null) input.CopyTo(chunk, 0);
                    else dec.Decompress(src, input.Length, dst, length);
                }
                int n = (int)Math.Min(length - inside, blob.Size - done);
                chunk.AsSpan(inside, n).CopyTo(output.AsSpan((int)done));
                done += n;
            }
            return output;
        }

        public (List<WimBlob> Metadata, List<WimBlob> Blobs) ReadBlobTable(ResHeader header)
        {
            byte[] table = ReadPlain(header);
            var metadata = new List<WimBlob>();
            var blobs = new List<WimBlob>(table.Length / 50);
            var run = new List<SolidResource>();
            bool runHasBlobs = false;

            for (int pos = 0; pos + 50 <= table.Length; pos += 50)
            {
                ReadOnlySpan<byte> e = table.AsSpan(pos, 50);
                ResHeader r = ResHeader.Read(e);
                uint refs = ReadUInt32LittleEndian(e[26..]);
                var hash = new Sha1Key(e[30..]);

                if ((r.Flags & WimBlob.FlagSolid) != 0)
                {
                    if (r.Size == SolidMagic)
                    {
                        if (runHasBlobs) { run.Clear(); runHasBlobs = false; }
                        run.Add(ReadSolidDescriptor(r));
                        continue;
                    }
                    runHasBlobs = true;
                    long offset = r.Offset;
                    SolidResource? home = null;
                    foreach (SolidResource s in run)
                    {
                        if (offset + r.SizeInWim <= s.Size) { home = s; break; }
                        offset -= s.Size;
                    }
                    if (home is null) throw new InvalidDataException(T("Повреждена таблица данных ESD."));
                    blobs.Add(new WimBlob { Hash = hash, Offset = offset, SizeInWim = r.SizeInWim, Size = r.SizeInWim, Flags = r.Flags, RefCount = refs, Solid = home });
                    continue;
                }

                run.Clear();
                runHasBlobs = false;
                if (r.Offset + r.SizeInWim > source.Length) throw new InvalidDataException(T("Образ Windows обрезан: ISO скачан не полностью."));
                var blob = new WimBlob { Hash = hash, Offset = r.Offset, SizeInWim = r.SizeInWim, Size = r.Size, Flags = r.Flags, RefCount = refs };
                (blob.IsMetadata ? metadata : blobs).Add(blob);
            }
            return (metadata, blobs);
        }

        SolidResource ReadSolidDescriptor(ResHeader r)
        {
            var h = new byte[16];
            source.Read(r.Offset, h);
            long size = ReadInt64LittleEndian(h);
            int chunk = (int)ReadUInt32LittleEndian(h.AsSpan(8));
            uint format = ReadUInt32LittleEndian(h.AsSpan(12));
            if (chunk <= 0 || format > 3) throw new InvalidDataException(T("Повреждён заголовок ESD."));
            int count = checked((int)((size + chunk - 1) / chunk));
            var table = new byte[count * 4];
            source.Read(r.Offset + 16, table);
            var offsets = new long[count + 1];
            offsets[0] = r.Offset + 16 + table.Length;
            for (int i = 0; i < count; i++) offsets[i + 1] = offsets[i] + ReadUInt32LittleEndian(table.AsSpan(i * 4));
            if (offsets[count] > r.Offset + r.SizeInWim) throw new InvalidDataException(T("Повреждена таблица кусков ESD."));
            return new SolidResource { Offset = r.Offset, SizeInWim = r.SizeInWim, Size = size, ChunkSize = chunk, Compression = (WimCompression)format, ChunkOffsets = offsets };
        }
    }
}
