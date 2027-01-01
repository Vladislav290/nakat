using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Nakat.Core.Wim;

public enum WimStreamKind { Data, Reparse }

/// <summary>Поток данных файла: основной, именованный (ADS) или данные точки повторной обработки.</summary>
public readonly record struct WimStream(string Name, Sha1Key Hash, WimStreamKind Kind);

/// <summary>Сам файл или папка. Жёсткие ссылки — это несколько имён у одного объекта.</summary>
public sealed class WimInode
{
    public uint Attributes;
    public int SecurityId;
    public long CreationTime, LastAccessTime, LastWriteTime;
    public ulong LinkGroup;
    public uint ReparseTag;
    public ushort ReparseReserved, ReparseFlags;
    public WimStream[] Streams = [];
    public readonly List<WimDentry> Links = new(1);
    /// <summary>Расширенные атрибуты в формате WIM.</summary>
    public byte[]? ExtendedAttributes;
    public byte[]? ObjectId;

    public bool IsDirectory => (Attributes & 0x10) != 0;
    public bool IsReparse => (Attributes & 0x400) != 0;

    public Sha1Key MainData
    {
        get
        {
            foreach (WimStream s in Streams) if (s.Kind == WimStreamKind.Data && s.Name.Length == 0) return s.Hash;
            return default;
        }
    }
}

/// <summary>Имя в каталоге.</summary>
public sealed class WimDentry
{
    public required string Name;
    public string ShortName = "";
    public required WimInode Inode;
    public WimDentry? Parent;
    public List<WimDentry>? Children;
    /// <summary>Открытая папка на целевом диске, пока идёт установка.</summary>
    internal nint Handle;

    public string FullPath
    {
        get
        {
            if (Parent is null) return "";
            string parent = Parent.FullPath;
            return parent.Length == 0 ? Name : parent + "\\" + Name;
        }
    }
}

/// <summary>Каталог одной редакции: дерево файлов и таблица прав доступа.</summary>
public sealed class WimMetadata
{
    const int FixedDentry = 102;
    const int FixedStream = 38;
    const uint TagObjectId = 1, TagExtendedAttributes = 2;

    readonly byte[] _data;
    readonly (int Offset, int Length)[] _descriptors;
    readonly Dictionary<(ulong, Sha1Key), WimInode> _links = [];

    WimMetadata(byte[] data, (int, int)[] descriptors) { _data = data; _descriptors = descriptors; }

    public WimDentry Root { get; private set; } = null!;
    public List<WimInode> Inodes { get; } = [];
    public int DescriptorCount => _descriptors.Length;
    public int DentryCount { get; private set; }

    /// <summary>Дескриптор безопасности по номеру или пустой фрагмент.</summary>
    public ReadOnlySpan<byte> Descriptor(int id) =>
        (uint)id < (uint)_descriptors.Length ? _data.AsSpan(_descriptors[id].Offset, _descriptors[id].Length) : default;

    public static WimMetadata Parse(byte[] data)
    {
        if (data.Length < 8 + FixedDentry) throw new InvalidDataException(T("Каталог образа пустой."));
        long total = ReadUInt32LittleEndian(data);
        int count = (int)ReadUInt32LittleEndian(data.AsSpan(4));
        if (total == 0) total = 8;
        if (count < 0 || 8L + count * 8L > data.Length || total > data.Length) throw new InvalidDataException(T("Повреждена таблица прав доступа."));
        var descriptors = new (int, int)[count];
        long pos = 8 + count * 8L;
        for (int i = 0; i < count; i++)
        {
            long size = ReadInt64LittleEndian(data.AsSpan(8 + i * 8));
            if (size < 0 || pos + size > data.Length) throw new InvalidDataException(T("Повреждён дескриптор безопасности."));
            descriptors[i] = ((int)pos, (int)size);
            pos += size;
        }

        var m = new WimMetadata(data, descriptors);
        long rootOffset = Math.Max(total, 8);
        rootOffset = (rootOffset + 7) & ~7L;
        m.Root = m.ReadDentry(ref rootOffset, null, out long children) ?? throw new InvalidDataException(T("В каталоге нет корневой папки."));
        m.ReadTree(m.Root, children);
        return m;
    }

    void ReadTree(WimDentry root, long rootChildren)
    {
        var stack = new Stack<(WimDentry Directory, long Offset)>();
        stack.Push((root, rootChildren));
        while (stack.Count > 0)
        {
            (WimDentry directory, long offset) = stack.Pop();
            if (offset == 0) continue;
            directory.Children = [];
            while (ReadDentry(ref offset, directory, out long children) is { } child)
            {
                directory.Children.Add(child);
                if (child.Inode.IsDirectory && !child.Inode.IsReparse && children != 0) stack.Push((child, children));
                if (DentryCount > 5_000_000) throw new InvalidDataException(T("Каталог образа зациклен."));
            }
        }
    }

    WimDentry? ReadDentry(ref long offset, WimDentry? parent, out long children)
    {
        children = 0;
        if (offset < 0 || offset + 8 > _data.Length) throw new InvalidDataException(T("Каталог образа обрезан."));
        long length = ReadInt64LittleEndian(_data.AsSpan((int)offset));
        if (length < 8) return null;
        if (length < FixedDentry || offset + length > _data.Length) throw new InvalidDataException(T("Повреждена запись каталога образа."));
        ReadOnlySpan<byte> d = _data.AsSpan((int)offset, (int)length);

        uint attributes = ReadUInt32LittleEndian(d[8..]);
        bool reparse = (attributes & 0x400) != 0;
        children = ReadInt64LittleEndian(d[16..]);
        var mainHash = new Sha1Key(d.Slice(64, 20));
        ulong linkGroup = reparse ? 0 : ReadUInt64LittleEndian(d[88..]);
        int extraStreams = ReadUInt16LittleEndian(d[96..]);
        int shortBytes = ReadUInt16LittleEndian(d[98..]);
        int nameBytes = ReadUInt16LittleEndian(d[100..]);

        int p = FixedDentry;
        string name = "", shortName = "";
        if (nameBytes > 0) { name = Encoding.Unicode.GetString(d.Slice(p, nameBytes)); p += nameBytes + 2; }
        if (shortBytes > 0) { shortName = Encoding.Unicode.GetString(d.Slice(p, shortBytes)); p += shortBytes + 2; }
        if (parent is not null) ValidateName(name);

        long next = offset + ((length + 7) & ~7L);
        WimStream[] streams = ReadStreams(ref next, mainHash, extraStreams, reparse);

        // Группа ссылок и содержимое вместе: в старых образах встречаются ошибочные одинаковые номера групп.
        WimInode? inode = null;
        bool isDirectory = (attributes & 0x10) != 0;
        var key = (linkGroup, mainHash);
        if (linkGroup != 0 && !isDirectory) _links.TryGetValue(key, out inode);
        if (inode is null)
        {
            inode = new WimInode
            {
                Attributes = attributes,
                SecurityId = ReadInt32LittleEndian(d[12..]),
                CreationTime = ReadInt64LittleEndian(d[40..]),
                LastAccessTime = ReadInt64LittleEndian(d[48..]),
                LastWriteTime = ReadInt64LittleEndian(d[56..]),
                LinkGroup = linkGroup,
                Streams = streams,
            };
            if (reparse)
            {
                inode.ReparseTag = ReadUInt32LittleEndian(d[88..]);
                inode.ReparseReserved = ReadUInt16LittleEndian(d[92..]);
                inode.ReparseFlags = ReadUInt16LittleEndian(d[94..]);
            }
            ReadTaggedItems(d, (p + 7) & ~7, inode);
            if (linkGroup != 0 && !isDirectory) _links[key] = inode;
            if (parent is not null) Inodes.Add(inode);
        }

        var dentry = new WimDentry { Name = name, ShortName = shortName, Inode = inode, Parent = parent };
        inode.Links.Add(dentry);
        DentryCount++;
        offset = next;
        return dentry;
    }

    WimStream[] ReadStreams(ref long offset, Sha1Key mainHash, int extra, bool reparse)
    {
        if (extra == 0)
            return mainHash.IsZero ? [] : [new WimStream("", mainHash, reparse ? WimStreamKind.Reparse : WimStreamKind.Data)];

        var raw = new List<(string Name, Sha1Key Hash)>(extra + 1) { ("", mainHash) };
        for (int i = 0; i < extra; i++)
        {
            if (offset + FixedStream > _data.Length) throw new InvalidDataException(T("Повреждён список потоков файла."));
            ReadOnlySpan<byte> s = _data.AsSpan((int)offset);
            long length = ReadInt64LittleEndian(s);
            int nameBytes = ReadUInt16LittleEndian(s[36..]);
            if (length < FixedStream || offset + length > _data.Length || FixedStream + nameBytes > length) throw new InvalidDataException(T("Повреждён список потоков файла."));
            raw.Add((nameBytes > 0 ? Encoding.Unicode.GetString(s.Slice(FixedStream, nameBytes)) : "", new Sha1Key(s.Slice(16, 20))));
            offset += (length + 7) & ~7L;
        }

        // Безымянный поток с данными может лежать и в основном поле, и среди дополнительных.
        var result = new List<WimStream>();
        bool haveReparse = false, haveData = false;
        for (int i = 0; i < raw.Count; i++)
        {
            (string name, Sha1Key hash) = raw[i];
            if (name.Length > 0) result.Add(new WimStream(name, hash, WimStreamKind.Data));
            else if (hash.IsZero) continue;
            else if (reparse && !haveReparse) { haveReparse = true; result.Add(new WimStream("", hash, WimStreamKind.Reparse)); }
            else if (!haveData) { haveData = true; result.Add(new WimStream("", hash, WimStreamKind.Data)); }
        }
        return [.. result];
    }

    static void ReadTaggedItems(ReadOnlySpan<byte> d, int pos, WimInode inode)
    {
        while (pos + 8 <= d.Length)
        {
            uint tag = ReadUInt32LittleEndian(d[pos..]);
            int length = (int)ReadUInt32LittleEndian(d[(pos + 4)..]);
            if (tag == 0 || length < 0 || pos + 8 + length > d.Length) return;
            ReadOnlySpan<byte> data = d.Slice(pos + 8, length);
            if (tag == TagObjectId) inode.ObjectId = data.ToArray();
            else if (tag == TagExtendedAttributes) inode.ExtendedAttributes = data.ToArray();
            pos = (pos + 8 + length + 7) & ~7;
        }
    }

    /// <summary>Имя из образа не должно вывести за пределы целевой папки.</summary>
    static void ValidateName(string name)
    {
        if (name.Length is 0 or > 255 || name is "." or ".." || name.AsSpan().IndexOfAny('\\', '/', '\0') >= 0)
            throw new InvalidDataException(F($"Недопустимое имя файла в образе: «{name}»."));
    }
}
