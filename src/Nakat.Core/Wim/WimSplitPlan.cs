using Nakat.Core.IO;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Nakat.Core.Wim;

/// <summary>
/// Делит install.wim на install.swm, install2.swm… без временных файлов.
/// Сжатые данные не трогаются: заранее считаются только заголовки и таблицы частей,
/// а сами данные читаются из исходного WIM в момент записи на флешку.
/// </summary>
public static class WimSplitPlan
{
    public sealed record Part(string Name, IRandomReader Content);

    /// <summary>Чуть меньше 4 ГБ: предел размера файла в FAT32.</summary>
    public const long DefaultPartSize = 4000L << 20;

    public static bool CanSplit(WimFile wim, long partSize = DefaultPartSize) =>
        !wim.HasSolid && wim.Blobs.All(b => b.SizeInWim < partSize / 2);

    public static IReadOnlyList<Part> Create(WimFile wim, string baseName = "install", long partSize = DefaultPartSize)
    {
        if (!CanSplit(wim, partSize)) throw new NotSupportedException(T("Этот образ нельзя разделить на части."));

        // Каталоги редакций обязаны лежать в первой части, дальше данные в порядке их расположения.
        var groups = new List<List<WimBlob>> { new(wim.Metadata) };
        long overhead = WimFile.HeaderSize + wim.XmlBytes.Length + 4096;
        long used = overhead + wim.Metadata.Sum(m => m.SizeInWim + 50);
        foreach (WimBlob blob in wim.Blobs.OrderBy(b => b.Offset))
        {
            long need = blob.SizeInWim + 50;
            if (used + need > partSize)
            {
                groups.Add([]);
                used = overhead;
            }
            groups[^1].Add(blob);
            used += need;
        }

        var parts = new List<Part>();
        for (int i = 0; i < groups.Count; i++)
            parts.Add(BuildPart(wim, groups[i], i + 1, groups.Count, i == 0 ? $"{baseName}.swm" : $"{baseName}{i + 1}.swm"));
        return parts;
    }

    static Part BuildPart(WimFile wim, List<WimBlob> blobs, int number, int total, string name)
    {
        var header = (byte[])wim.Header.Clone();
        var table = new byte[blobs.Count * 50];
        var pieces = new List<(IRandomReader, long, long)> { (new MemoryReader(header), 0, header.Length) };

        long position = WimFile.HeaderSize;
        for (int i = 0; i < blobs.Count; i++)
        {
            WimBlob b = blobs[i];
            Span<byte> e = table.AsSpan(i * 50, 50);
            new WimFile.ResHeader(b.SizeInWim, b.Flags, position, b.Size).Write(e);
            WriteUInt16LittleEndian(e[24..], (ushort)number);
            WriteUInt32LittleEndian(e[26..], b.RefCount);
            b.Hash.CopyTo(e[30..]);

            // Соседние куски склеиваем, чтобы читать ISO крупными блоками.
            if (pieces.Count > 1 && pieces[^1] is var last && last.Item2 + last.Item3 == b.Offset) pieces[^1] = (last.Item1, last.Item2, last.Item3 + b.SizeInWim);
            else pieces.Add((wim.Source, b.Offset, b.SizeInWim));
            position += b.SizeInWim;
        }

        long tableOffset = position, xmlOffset = tableOffset + table.Length;
        pieces.Add((new MemoryReader(table), 0, table.Length));
        pieces.Add((new MemoryReader(wim.XmlBytes), 0, wim.XmlBytes.Length));

        WriteUInt32LittleEndian(header.AsSpan(16), wim.Flags | WimFile.FlagSpanned);
        WriteUInt16LittleEndian(header.AsSpan(40), (ushort)number);
        WriteUInt16LittleEndian(header.AsSpan(42), (ushort)total);
        new WimFile.ResHeader(table.Length, WimBlob.FlagMetadata, tableOffset, table.Length).Write(header.AsSpan(48));
        new WimFile.ResHeader(wim.XmlBytes.Length, WimBlob.FlagMetadata, xmlOffset, wim.XmlBytes.Length).Write(header.AsSpan(72));
        // Как у DISM: у частей нет загрузочного образа, а таблица целостности целого файла для них неверна.
        header.AsSpan(96, 52).Clear();
        return new Part(name, new ConcatReader(pieces));
    }
}
