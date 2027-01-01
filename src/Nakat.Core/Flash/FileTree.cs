using Nakat.Core.IO;
using Nakat.Core.Iso;

namespace Nakat.Core.Flash;

/// <summary>Файл или папка будущей флешки. Содержимое читается только в момент записи.</summary>
public sealed class FsNode
{
    public required string Name { get; init; }
    public bool IsDirectory { get; init; }
    public IRandomReader? Content { get; init; }
    public long Length => Content?.Length ?? 0;
    public DateTime Modified { get; init; } = new(2024, 1, 1);
    /// <summary>Порядок записи: файлы кладём так же, как они лежат в ISO.</summary>
    public long Order { get; init; }
    public List<FsNode> Children { get; } = [];

    // Заполняет построитель файловой системы
    internal long FirstCluster;
    internal long ClusterCount;

    public static FsNode Directory(string name = "") => new() { Name = name, IsDirectory = true };

    public FsNode? Child(string name) => Children.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    public FsNode? Find(string path)
    {
        FsNode n = this;
        foreach (string part in path.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            if (n.Child(part) is not { } next) return null;
            n = next;
        }
        return n;
    }

    /// <summary>Добавить или заменить файл, создав недостающие папки.</summary>
    public void Put(string path, IRandomReader content, long order = -1)
    {
        string[] parts = path.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        FsNode dir = this;
        foreach (string part in parts[..^1])
        {
            FsNode? next = dir.Child(part);
            if (next is null) dir.Children.Add(next = Directory(part));
            dir = next;
        }
        if (dir.Child(parts[^1]) is { } old) dir.Children.Remove(old);
        dir.Children.Add(new FsNode { Name = parts[^1], Content = content, Modified = DateTime.Now, Order = order });
    }

    public void Remove(string path)
    {
        int slash = path.LastIndexOf('\\');
        FsNode? dir = slash < 0 ? this : Find(path[..slash]);
        FsNode? child = dir?.Child(path[(slash + 1)..]);
        if (child is not null) dir!.Children.Remove(child);
    }

    public IEnumerable<(string Path, FsNode Node)> Walk(string prefix = "")
    {
        foreach (FsNode c in Children)
        {
            string p = prefix.Length == 0 ? c.Name : prefix + "\\" + c.Name;
            yield return (p, c);
            foreach (var x in c.Walk(p)) yield return x;
        }
    }

    public static FsNode FromIso(IsoImage iso)
    {
        FsNode root = Directory();
        Copy(iso.Root, root);
        return root;

        void Copy(IsoEntry from, FsNode to)
        {
            foreach (IsoEntry e in from.Children)
            {
                var node = e.IsDirectory
                    ? new FsNode { Name = e.Name, IsDirectory = true, Modified = e.Modified }
                    : new FsNode { Name = e.Name, Content = iso.OpenFile(e), Modified = e.Modified, Order = e.FirstOffset };
                to.Children.Add(node);
                if (e.IsDirectory) Copy(e, node);
            }
        }
    }
}

/// <summary>Кусок будущего диска: откуда брать данные для диапазона байт. Пропуски читаются как нули.</summary>
public readonly record struct DiskSegment(long Offset, IRandomReader Source, long SourceOffset, long Length);

/// <summary>
/// Готовый план диска. Он целиком описан в памяти, поэтому на флешку уходит один непрерывный поток,
/// а не тысячи мелких обновлений таблицы FAT, на которых обычное копирование и теряет скорость.
/// </summary>
public sealed class DiskImagePlan : IRandomReader
{
    readonly DiskSegment[] _segments;
    readonly long[] _starts;

    public DiskImagePlan(long diskSize, IEnumerable<DiskSegment> segments, IReadOnlyList<Extent> writeRanges)
    {
        Length = diskSize;
        _segments = [.. segments.Where(s => s.Length > 0).OrderBy(s => s.Offset)];
        for (int i = 1; i < _segments.Length; i++)
            if (_segments[i - 1].Offset + _segments[i - 1].Length > _segments[i].Offset)
                throw new InvalidOperationException(T("Ошибка плана диска: фрагменты пересекаются."));
        if (_segments.Length > 0 && _segments[^1].Offset + _segments[^1].Length > diskSize) throw new InvalidOperationException(T("Данные не помещаются на диск."));
        _starts = [.. _segments.Select(s => s.Offset)];
        WriteRanges = writeRanges;
    }

    /// <summary>Размер всего диска.</summary>
    public long Length { get; }

    /// <summary>Что нужно записать. Свободное место файловой системы сюда не входит.</summary>
    public IReadOnlyList<Extent> WriteRanges { get; }
    public long BytesToWrite => WriteRanges.Sum(r => r.Length);

    public void Read(long offset, Span<byte> buffer)
    {
        buffer.Clear();
        int i = Array.BinarySearch(_starts, offset);
        if (i < 0) i = Math.Max(0, ~i - 1);
        for (; i < _segments.Length && _segments[i].Offset < offset + buffer.Length; i++)
        {
            DiskSegment s = _segments[i];
            long from = Math.Max(offset, s.Offset), to = Math.Min(offset + buffer.Length, s.Offset + s.Length);
            if (from >= to) continue;
            s.Source.Read(s.SourceOffset + (from - s.Offset), buffer.Slice((int)(from - offset), (int)(to - from)));
        }
    }
}
