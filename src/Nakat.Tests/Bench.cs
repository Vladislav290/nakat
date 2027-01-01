using System.Diagnostics;
using System.Security.Cryptography;
using Nakat.Core.IO;
using Nakat.Core.Native;
using Nakat.Core.Wim;

namespace Nakat.Tests;

internal static unsafe partial class Program
{
    /// <summary>Чистая скорость процессора: чтение из памяти, распаковка и SHA-1 без записи файлов.</summary>
    static int CpuBench(string path, string inside, int threads)
    {
        WimFile wim = OpenWim(path, inside, out IDisposable owner);
        using var _ = owner;
        var blobs = wim.Blobs.Where(b => b.IsCompressed && b.Size < 4 << 20).OrderBy(b => b.Offset).Take(20000).ToList();
        long start = blobs[0].Offset, end = blobs[^1].Offset + blobs[^1].SizeInWim;
        var data = new byte[Math.Min(end - start, 1900L << 20)];
        var sw = Stopwatch.StartNew();
        Parallel.For(0, (data.Length + (8 << 20) - 1) / (8 << 20), new ParallelOptions { MaxDegreeOfParallelism = 4 }, i =>
            wim.Source.Read(start + i * (8L << 20), data.AsSpan(i * (8 << 20), Math.Min(8 << 20, data.Length - i * (8 << 20)))));
        Console.WriteLine($"чтение ISO: {data.Length / 1e6 / sw.Elapsed.TotalSeconds:F0} МБ/с");
        blobs = [.. blobs.Where(b => b.Offset + b.SizeInWim <= start + data.Length)];
        foreach (int n in new[] { 1, threads })
        {
            sw.Restart();
            long produced = 0;
            Parallel.ForEach(System.Collections.Concurrent.Partitioner.Create(0, blobs.Count, 64), new ParallelOptions { MaxDegreeOfParallelism = n }, range =>
            {
                using var dec = new WimDecompressor(wim.Compression, wim.ChunkSize);
                var output = new byte[4 << 20];
                long local = 0;
                Span<byte> hash = stackalloc byte[20];
                fixed (byte* src = data, dst = output)
                    for (int k = range.Item1; k < range.Item2; k++)
                    {
                        WimBlob b = blobs[k];
                        long[] o = WimFile.ParseChunkTable(new ReadOnlySpan<byte>(src + (b.Offset - start), (int)b.SizeInWim), 0, b.SizeInWim, b.Size, wim.ChunkSize);
                        for (int c = 0; c + 1 < o.Length; c++)
                            dec.Decompress(src + (b.Offset - start) + o[c], (int)(o[c + 1] - o[c]), dst + (long)c * wim.ChunkSize, (int)Math.Min(wim.ChunkSize, b.Size - (long)c * wim.ChunkSize));
                        SHA1.HashData(new ReadOnlySpan<byte>(dst, (int)b.Size), hash);
                        if (!new Sha1Key(hash).Equals(b.Hash)) throw new InvalidDataException();
                        local += b.Size;
                    }
                Interlocked.Add(ref produced, local);
            });
            Console.WriteLine($"распаковка LZX + SHA-1, потоков {n}: {produced / 1e6 / sw.Elapsed.TotalSeconds:F0} МБ/с");
        }
        return 0;
    }

    /// <summary>Сколько выдаёт сам диск при последовательной записи мимо кэша.</summary>
    static int DiskSpeed(string dir)
    {
        string path = Path.Combine(dir, "nakat-speed.tmp");
        try
        {
            using var h = Kernel32.CreateFile(path, Kernel32.GENERIC_READ | Kernel32.GENERIC_WRITE, 0, 0, 2, Kernel32.FILE_FLAG_NO_BUFFERING | Kernel32.FILE_FLAG_OVERLAPPED, 0);
            if (h.IsInvalid) throw Kernel32.LastError(path);
            var slots = Enumerable.Range(0, 4).Select(_ => new IoSlot(4 << 20)).ToArray();
            foreach (IoSlot s in slots) { s.Length = 4 << 20; Random.Shared.NextBytes(s.Data); }
            foreach (bool write in new[] { true, false })
            {
                const int blocks = 1024; // 4 ГБ
                var sw = Stopwatch.StartNew();
                double mark = 0;
                var parts = new List<string>();
                for (int i = 0; i < blocks; i++)
                {
                    IoSlot s = slots[i % 4];
                    s.Complete(h, write);
                    s.Offset = (long)i * s.Length;
                    s.Start(h, write);
                    if ((i + 1) % 256 == 0) { parts.Add($"{1024 * 1.048576 / (sw.Elapsed.TotalSeconds - mark):F0}"); mark = sw.Elapsed.TotalSeconds; }
                }
                foreach (IoSlot s in slots) s.Complete(h, write);
                Console.WriteLine($"{dir} {(write ? "запись" : "чтение")}: {blocks * 4 * 1.048576 / sw.Elapsed.TotalSeconds:F0} МБ/с (по гигабайтам: {string.Join(", ", parts)})");
            }
            foreach (IoSlot s in slots) s.Dispose();
        }
        finally { File.Delete(path); }
        return 0;
    }
}
