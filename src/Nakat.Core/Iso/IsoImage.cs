using System.Buffers.Binary;
using System.Text;
using Nakat.Core.IO;

namespace Nakat.Core.Iso;

/// <summary>Файл или папка внутри ISO.</summary>
public sealed class IsoEntry
{
    public required string Name { get; init; }
    public bool IsDirectory { get; init; }
    public long Length { get; init; }
    public DateTime Modified { get; init; }
    public IReadOnlyList<Extent> Extents { get; init; } = [];
    public byte[]? Inline { get; init; }
    public List<IsoEntry> Children { get; } = [];

    /// <summary>Место в образе: файлы пишутся в этом порядке, чтобы ISO читался строго подряд.</summary>
    public long FirstOffset => Extents.Count > 0 ? Extents[0].Offset : 0;

    public IsoEntry? Find(string path)
    {
        IsoEntry current = this;
        foreach (string part in path.Split('\\', '/', StringSplitOptions.RemoveEmptyEntries))
        {
            IsoEntry? next = current.Children.FirstOrDefault(c => c.Name.Equals(part, StringComparison.OrdinalIgnoreCase));
            if (next is null) return null;
            current = next;
        }
        return current;
    }

    public IEnumerable<(string Path, IsoEntry Entry)> Walk(string prefix = "")
    {
        foreach (IsoEntry child in Children)
        {
            string path = prefix.Length == 0 ? child.Name : prefix + "\\" + child.Name;
            yield return (path, child);
            if (child.IsDirectory)
                foreach (var item in child.Walk(path)) yield return item;
        }
    }
}

/// <summary>ISO, разобранный без монтирования: UDF, Joliet или обычный ISO 9660.</summary>
public sealed class IsoImage : IDisposable
{
    readonly FileReader _file;

    IsoImage(FileReader file, IsoEntry root, string format, string label, bool hybrid)
    {
        _file = file;
        Root = root;
        Format = format;
        Label = label;
        IsHybrid = hybrid;
    }

    public string Path => _file.Path;
    public long Length => _file.Length;
    public IsoEntry Root { get; }
    public string Format { get; }
    public string Label { get; }

    /// <summary>В начале есть таблица разделов: такой образ можно писать на флешку байт в байт.</summary>
    public bool IsHybrid { get; }

    public static IsoImage Open(string path)
    {
        var file = new FileReader(path);
        try
        {
            if (file.Length < 17 * 2048) throw new InvalidDataException(T("Это не ISO: файл слишком маленький."));
            string label = ReadLabel(file);
            bool hybrid = DetectHybrid(file);
            IsoEntry? root = UdfReader.TryRead(file, out string? udfLabel);
            if (root is not null) return new IsoImage(file, root, "UDF", label.Length > 0 ? label : udfLabel ?? "", hybrid);
            root = Iso9660Reader.TryRead(file, out string format);
            if (root is not null) return new IsoImage(file, root, format, label, hybrid);
            if (hybrid || path.EndsWith(".img", StringComparison.OrdinalIgnoreCase)) return new IsoImage(file, new IsoEntry { Name = "", IsDirectory = true }, T("образ диска"), label, true);
            throw new InvalidDataException(T("Не удалось прочитать ISO: файл повреждён, скачан не полностью или это не образ диска."));
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    public IRandomReader OpenFile(IsoEntry entry) =>
        entry.Inline is not null ? new MemoryReader(entry.Inline) : new ExtentReader(_file, entry.Extents, entry.Length);

    public IRandomReader? OpenFile(string path)
    {
        IsoEntry? e = Root.Find(path);
        return e is null || e.IsDirectory ? null : OpenFile(e);
    }

    public byte[] ReadAll(IsoEntry entry)
    {
        var data = new byte[entry.Length];
        OpenFile(entry).Read(0, data);
        return data;
    }

    /// <summary>Скопировать один файл из ISO на диск.</summary>
    public void ExtractFile(IsoEntry entry, string target, Action<long>? onBytes = null, CancellationToken ct = default)
    {
        IRandomReader source = OpenFile(entry);
        using var handle = File.OpenHandle(target, FileMode.Create, FileAccess.Write, FileShare.None, FileOptions.None, entry.Length);
        byte[] buffer = new byte[4 << 20];
        for (long pos = 0; pos < entry.Length;)
        {
            ct.ThrowIfCancellationRequested();
            int n = (int)Math.Min(buffer.Length, entry.Length - pos);
            source.Read(pos, buffer.AsSpan(0, n));
            RandomAccess.Write(handle, buffer.AsSpan(0, n), pos);
            pos += n;
            onBytes?.Invoke(n);
        }
    }

    static string ReadLabel(FileReader file)
    {
        var sector = new byte[2048];
        file.Read(16 * 2048, sector);
        return sector[0] == 1 && sector.AsSpan(1, 5).SequenceEqual("CD001"u8)
            ? Encoding.ASCII.GetString(sector, 40, 32).Trim(' ', '\0')
            : "";
    }

    static bool DetectHybrid(FileReader file)
    {
        var mbr = new byte[512];
        file.Read(0, mbr);
        if (mbr[510] != 0x55 || mbr[511] != 0xAA) return false;
        for (int i = 0; i < 4; i++)
        {
            int e = 446 + i * 16;
            uint start = BinaryPrimitives.ReadUInt32LittleEndian(mbr.AsSpan(e + 8));
            uint count = BinaryPrimitives.ReadUInt32LittleEndian(mbr.AsSpan(e + 12));
            if (mbr[e + 4] != 0 && count > 0 && (mbr[e] is 0 or 0x80) && start < file.Length / 512) return true;
        }
        return false;
    }

    public void Dispose() => _file.Dispose();
}
