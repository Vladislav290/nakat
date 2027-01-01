using Microsoft.Win32.SafeHandles;

namespace Nakat.Core.IO;

/// <summary>Потокобезопасное чтение по смещению. Все движки читают источник только через него.</summary>
public interface IRandomReader
{
    long Length { get; }

    /// <summary>Прочитать ровно <paramref name="buffer"/>.Length байт или бросить исключение.</summary>
    void Read(long offset, Span<byte> buffer);
}

/// <summary>Обычный файл. Дескриптор асинхронный, поэтому чтения из разных потоков идут параллельно.</summary>
public sealed class FileReader : IRandomReader, IDisposable
{
    readonly SafeFileHandle _handle;

    public FileReader(string path)
    {
        Path = path;
        _handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        Length = RandomAccess.GetLength(_handle);
    }

    public string Path { get; }
    public long Length { get; }

    public void Read(long offset, Span<byte> buffer)
    {
        while (buffer.Length > 0)
        {
            int n = RandomAccess.Read(_handle, buffer, offset);
            if (n == 0) throw new EndOfStreamException(F($"Файл «{Path}» короче, чем должен быть: он повреждён или скачан не полностью."));
            offset += n;
            buffer = buffer[n..];
        }
    }

    public void Dispose() => _handle.Dispose();
}

/// <summary>Непрерывный кусок исходного файла.</summary>
public readonly record struct Extent(long Offset, long Length);

/// <summary>Файл, собранный из одного или нескольких кусков другого источника (файл внутри ISO).</summary>
public sealed class ExtentReader : IRandomReader
{
    readonly IRandomReader _source;
    readonly Extent[] _extents;
    readonly long[] _starts;

    public ExtentReader(IRandomReader source, IReadOnlyList<Extent> extents, long length)
    {
        _source = source;
        var merged = new List<Extent>();
        foreach (Extent e in extents)
        {
            if (e.Length == 0) continue;
            if (merged.Count > 0 && merged[^1].Offset + merged[^1].Length == e.Offset)
                merged[^1] = merged[^1] with { Length = merged[^1].Length + e.Length };
            else merged.Add(e);
        }
        _extents = [.. merged];
        _starts = new long[_extents.Length];
        long pos = 0;
        for (int i = 0; i < _extents.Length; i++) { _starts[i] = pos; pos += _extents[i].Length; }
        if (pos < length) throw new InvalidDataException(T("Описание файла в образе повреждено: не хватает данных."));
        Length = length;
    }

    public long Length { get; }
    public IReadOnlyList<Extent> Extents => _extents;

    public void Read(long offset, Span<byte> buffer)
    {
        if (offset < 0 || offset + buffer.Length > Length) throw new EndOfStreamException(T("Чтение за концом файла."));
        int i = Array.BinarySearch(_starts, offset);
        if (i < 0) i = ~i - 1;
        while (buffer.Length > 0)
        {
            long inside = offset - _starts[i];
            int n = (int)Math.Min(buffer.Length, _extents[i].Length - inside);
            _source.Read(_extents[i].Offset + inside, buffer[..n]);
            buffer = buffer[n..];
            offset += n;
            i++;
        }
    }
}

/// <summary>Данные в памяти.</summary>
public sealed class MemoryReader(byte[] data) : IRandomReader
{
    public long Length => data.Length;
    public void Read(long offset, Span<byte> buffer) => data.AsSpan((int)offset, buffer.Length).CopyTo(buffer);
}

/// <summary>Несколько источников подряд. Нужен, чтобы «на лету» собирать .swm без временных файлов.</summary>
public sealed class ConcatReader : IRandomReader
{
    readonly (IRandomReader Source, long SourceOffset, long Length)[] _parts;
    readonly long[] _starts;

    public ConcatReader(IReadOnlyList<(IRandomReader Source, long SourceOffset, long Length)> parts)
    {
        _parts = [.. parts.Where(p => p.Length > 0)];
        _starts = new long[_parts.Length];
        long pos = 0;
        for (int i = 0; i < _parts.Length; i++) { _starts[i] = pos; pos += _parts[i].Length; }
        Length = pos;
    }

    public long Length { get; }

    public void Read(long offset, Span<byte> buffer)
    {
        if (buffer.Length == 0) return;
        if (offset < 0 || offset + buffer.Length > Length) throw new EndOfStreamException(T("Чтение за концом файла."));
        int i = Array.BinarySearch(_starts, offset);
        if (i < 0) i = ~i - 1;
        while (buffer.Length > 0)
        {
            var (source, sourceOffset, length) = _parts[i];
            long inside = offset - _starts[i];
            int n = (int)Math.Min(buffer.Length, length - inside);
            source.Read(sourceOffset + inside, buffer[..n]);
            buffer = buffer[n..];
            offset += n;
            i++;
        }
    }
}
