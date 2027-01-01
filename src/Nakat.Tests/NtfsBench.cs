using System.Diagnostics;
using System.Security.Cryptography;
using Nakat.Core.Native;

namespace Nakat.Tests;

internal static unsafe partial class Program
{
    static int LinkBench(string root)
    {
        RequireVirtualDisk(root);
        Privileges.EnableAll();
        int round = 0;
        foreach (var (threads, burners, data) in new[] { (1, 0, 0), (1, 0, 65536), (4, 0, 65536), (1, 4, 65536), (4, 4, 65536) })
        {
            string a = Path.Combine(root, $"a{round}"), b = Path.Combine(root, $"z{round++}");
            Directory.CreateDirectory(a);
            bool stop = false;
            var burn = Enumerable.Range(0, burners).Select(_ => new Thread(() => { double x = 1; while (!Volatile.Read(ref stop)) x = Math.Sqrt(x + 1); }) { IsBackground = true }).ToList();
            burn.ForEach(t => t.Start());
            var hist = new long[24];
            var payload = new byte[Math.Max(1, data)];
            const uint dirAccess = NtDll.FILE_READ_DATA | NtDll.FILE_WRITE_DATA | NtDll.FILE_APPEND_DATA | NtDll.FILE_TRAVERSE | NtDll.SYNCHRONIZE;
            const uint dirOptions = NtDll.FILE_DIRECTORY_FILE | NtDll.FILE_OPEN_FOR_BACKUP_INTENT | NtDll.FILE_SYNCHRONOUS_IO_NONALERT;
            NtDll.Create(0, @"\??\" + a, dirAccess, 0x80, 7, NtDll.FILE_OPEN, dirOptions, 0, out nint source);
            var workers = Enumerable.Range(0, threads).Select(t => new Thread(() =>
            {
                Directory.CreateDirectory(b + "_" + t);
                NtDll.Create(0, @"\??\" + b + "_" + t, dirAccess, 0x80, 7, NtDll.FILE_OPEN, dirOptions, 0, out nint target);
                byte* info = stackalloc byte[64];
                fixed (byte* p = payload)
                    for (int i = t; i < 6000; i += threads)
                    {
                        string name = $"f{i:D5}.bin";
                        NtDll.Create(source, name, NtDll.FILE_WRITE_DATA | NtDll.FILE_WRITE_ATTRIBUTES | NtDll.SYNCHRONIZE, 0x80, 0, NtDll.FILE_CREATE, NtDll.FILE_NON_DIRECTORY_FILE | NtDll.FILE_OPEN_FOR_BACKUP_INTENT | NtDll.FILE_SYNCHRONOUS_IO_NONALERT, 0, out nint h);
                        long zero = 0;
                        if (data > 0) NtDll.NtWriteFile(h, 0, 0, 0, out _, p, (uint)data, &zero, null);
                        new Span<byte>(info, 64).Clear();
                        *(nint*)(info + 8) = target;
                        *(uint*)(info + 16) = (uint)name.Length * 2;
                        name.AsSpan().CopyTo(new Span<char>(info + 20, name.Length));
                        long q = Stopwatch.GetTimestamp();
                        int s = NtDll.NtSetInformationFile(h, out _, info, (uint)(20 + name.Length * 2 + 4), NtDll.FileLinkInformation);
                        long us = (Stopwatch.GetTimestamp() - q) * 1_000_000 / Stopwatch.Frequency;
                        if (s != 0) throw NtDll.Error(s, "link");
                        Interlocked.Increment(ref hist[System.Numerics.BitOperations.Log2((ulong)Math.Max(1, us))]);
                        NtDll.NtClose(h);
                    }
                NtDll.NtClose(target);
            })).ToList();
            var sw = Stopwatch.StartNew();
            workers.ForEach(t => t.Start());
            workers.ForEach(t => t.Join());
            Volatile.Write(ref stop, true);
            NtDll.NtClose(source);
            Console.WriteLine($"ссылки: потоков {threads}, посторонняя нагрузка {burners}, данных {data / 1024} КБ: {sw.Elapsed.TotalSeconds:F1} с |" + string.Concat(Enumerable.Range(3, 16).Where(k => hist[k] > 0).Select(k => $" {(k < 10 ? (1 << k) + "мкс" : (1 << (k - 10)) + "мс")}:{hist[k]}")));
        }
        return 0;
    }

    /// <summary>Какие операции в общей папке мешают друг другу. Режим: что защищено пользовательской блокировкой.</summary>
    static int ContentionBench(string root)
    {
        RequireVirtualDisk(root);
        Privileges.EnableAll();
        int round = 0;
        const uint dirAccess = NtDll.FILE_READ_DATA | NtDll.FILE_WRITE_DATA | NtDll.FILE_APPEND_DATA | NtDll.FILE_TRAVERSE | NtDll.SYNCHRONIZE;
        const uint dirOptions = NtDll.FILE_DIRECTORY_FILE | NtDll.FILE_OPEN_FOR_BACKUP_INTENT | NtDll.FILE_SYNCHRONOUS_IO_NONALERT;
        nint Dir(string p) { Directory.CreateDirectory(p); NtDll.Create(0, @"\??\" + p, dirAccess, 0x80, 7, NtDll.FILE_OPEN, dirOptions, 0, out nint h); return h; }
        foreach (string mode in new[] { "без блокировок", "блокировка ссылки", "блокировка ссылки и закрытия", "общий источник, разные цели" })
        {
            string b = Path.Combine(root, $"c{round++}");
            nint common = Dir(b + "_t");
            var gate = new object();
            var hist = new long[24];
            var closeHist = new long[24];
            var payload = new byte[30000];
            var workers = Enumerable.Range(0, 4).Select(t => new Thread(() =>
            {
                nint source = mode[0] == (char)0x43E ? common : Dir($"{b}_s{t}");
                nint target = mode[0] == (char)0x43E ? Dir($"{b}_d{t}") : common;
                byte* info = stackalloc byte[64];
                fixed (byte* p = payload)
                    for (int i = t; i < 6000; i += 4)
                    {
                        string name = $"f{i:D5}.bin";
                        NtDll.Create(source, name, NtDll.FILE_WRITE_DATA | NtDll.FILE_WRITE_ATTRIBUTES | NtDll.SYNCHRONIZE, 0x80, 0, NtDll.FILE_CREATE, NtDll.FILE_NON_DIRECTORY_FILE | NtDll.FILE_OPEN_FOR_BACKUP_INTENT | NtDll.FILE_SYNCHRONOUS_IO_NONALERT, 0, out nint h);
                        long zero = 0;
                        NtDll.NtWriteFile(h, 0, 0, 0, out _, p, (uint)payload.Length, &zero, null);
                        new Span<byte>(info, 64).Clear();
                        *(nint*)(info + 8) = target;
                        *(uint*)(info + 16) = (uint)name.Length * 2;
                        name.AsSpan().CopyTo(new Span<char>(info + 20, name.Length));
                        bool lockLink = mode.StartsWith("блокировка"), lockClose = mode.EndsWith("закрытия");
                        long q;
                        if (lockLink) Monitor.Enter(gate);
                        q = Stopwatch.GetTimestamp();
                        int s = NtDll.NtSetInformationFile(h, out _, info, (uint)(20 + name.Length * 2 + 4), NtDll.FileLinkInformation);
                        long us = (Stopwatch.GetTimestamp() - q) * 1_000_000 / Stopwatch.Frequency;
                        if (lockLink && !lockClose) Monitor.Exit(gate);
                        q = Stopwatch.GetTimestamp();
                        NtDll.NtClose(h);
                        long cu = (Stopwatch.GetTimestamp() - q) * 1_000_000 / Stopwatch.Frequency;
                        if (lockClose) Monitor.Exit(gate);
                        if (s != 0) throw NtDll.Error(s, "link");
                        Interlocked.Increment(ref hist[System.Numerics.BitOperations.Log2((ulong)Math.Max(1, us))]);
                        Interlocked.Increment(ref closeHist[System.Numerics.BitOperations.Log2((ulong)Math.Max(1, cu))]);
                    }
            })).ToList();
            var sw = Stopwatch.StartNew();
            workers.ForEach(t => t.Start());
            workers.ForEach(t => t.Join());
            string Show(long[] x) => string.Concat(Enumerable.Range(3, 16).Where(k => x[k] > 0).Select(k => $" {(k < 10 ? (1 << k) + "мкс" : (1 << (k - 10)) + "мс")}:{x[k]}"));
            Console.WriteLine($"{mode}: {sw.Elapsed.TotalSeconds:F2} с | ссылка{Show(hist)} | закрытие{Show(closeHist)}");
        }
        return 0;
    }

    /// <summary>Цена отдельных операций NTFS в микросекундах и то, как она растёт с числом потоков.</summary>
    static int NtfsBench(string root)
    {
        RequireVirtualDisk(root);
        Privileges.EnableAll();
        const int files = 6000;
        const uint access = NtDll.FILE_WRITE_DATA | NtDll.FILE_APPEND_DATA | NtDll.FILE_WRITE_ATTRIBUTES | NtDll.SYNCHRONIZE | NtDll.DELETE;
        const uint options = NtDll.FILE_NON_DIRECTORY_FILE | NtDll.FILE_OPEN_FOR_BACKUP_INTENT | NtDll.FILE_SYNCHRONOUS_IO_NONALERT;
        byte[] data = new byte[16384];
        int round = 0;

        void Run(string title, int threads, bool sameDir, long alloc, int write, bool link, bool flushless = false)
        {
            string dir = Path.Combine(root, $"b{round++}");
            var handles = new nint[threads];
            for (int t = 0; t < threads; t++)
            {
                string d = sameDir ? dir : $"{dir}_{t}";
                Directory.CreateDirectory(d);
                int s = NtDll.Create(0, @"\??\" + d, NtDll.FILE_READ_DATA | NtDll.FILE_WRITE_DATA | NtDll.FILE_APPEND_DATA | NtDll.FILE_TRAVERSE | NtDll.SYNCHRONIZE, 0x80, 7, NtDll.FILE_OPEN,
                    NtDll.FILE_DIRECTORY_FILE | NtDll.FILE_OPEN_FOR_BACKUP_INTENT | NtDll.FILE_SYNCHRONOUS_IO_NONALERT, 0, out handles[t]);
                if (s != 0) throw NtDll.Error(s, d);
            }
            long create = 0, writing = 0, linking = 0, closing = 0;
            var sw = Stopwatch.StartNew();
            var pool = Enumerable.Range(0, threads).Select(t => new Thread(() =>
            {
                long c = 0, w = 0, l = 0, z = 0;
                fixed (byte* p = data)
                    for (int i = t; i < files; i += threads)
                    {
                        long a = Stopwatch.GetTimestamp();
                        int s = NtDll.Create(handles[t], $"file_{i:D6}.dat", access, 0x80, 0, NtDll.FILE_CREATE, options, alloc, out nint h);
                        if (s != 0) throw NtDll.Error(s, "create");
                        long b = Stopwatch.GetTimestamp();
                        c += b - a;
                        if (write > 0)
                        {
                            long zero = 0;
                            NtDll.NtWriteFile(h, 0, 0, 0, out _, p, (uint)write, &zero, null);
                            a = Stopwatch.GetTimestamp();
                            w += a - b;
                            b = a;
                        }
                        NtDll.NtClose(h);
                        a = Stopwatch.GetTimestamp();
                        z += a - b;
                    }
                Interlocked.Add(ref create, c); Interlocked.Add(ref writing, w); Interlocked.Add(ref linking, l); Interlocked.Add(ref closing, z);
            })).ToArray();
            foreach (Thread t in pool) t.Start();
            foreach (Thread t in pool) t.Join();
            double us = 1e6 / Stopwatch.Frequency / files;
            Console.WriteLine($"{title,-46} {files / sw.Elapsed.TotalSeconds,7:F0} файлов/с | создание {create * us,5:F0} мкс, запись {writing * us,4:F0}, закрытие {closing * us,4:F0}");
            foreach (nint h in handles) NtDll.NtClose(h);
        }

        Run("разогрев", 1, true, 0, 0, false);
        Run("1 поток, пустые", 1, true, 0, 0, false);
        Run("1 поток, 16К без резерва места", 1, true, 0, 16384, false);
        Run("1 поток, 16К с резервом места", 1, true, 16384, 16384, false);
        Run("1 поток, 500 байт", 1, true, 0, 500, false);
        Run("4 потока, одна папка, 16К без резерва", 4, true, 0, 16384, false);
        Run("4 потока, одна папка, 16К с резервом", 4, true, 16384, 16384, false);
        Run("4 потока, разные папки, 16К без резерва", 4, false, 0, 16384, false);
        Run("4 потока, разные папки, 16К с резервом", 4, false, 16384, 16384, false);

        // Хеш
        byte[] block = new byte[1 << 20];
        Random.Shared.NextBytes(block);
        foreach (int size in new[] { 4096, 65536, 1 << 20 })
        {
            var sw = Stopwatch.StartNew();
            long total = 0;
            while (sw.ElapsedMilliseconds < 300) { SHA1.HashData(block.AsSpan(0, size)); total += size; }
            Console.WriteLine($"SHA-1 блоками {size / 1024} КБ: {total / 1e6 / sw.Elapsed.TotalSeconds:F0} МБ/с");
        }
        var (_, ebx, _, _) = System.Runtime.Intrinsics.X86.X86Base.CpuId(7, 0);
        Console.WriteLine($"SHA-NI: {(ebx >> 29 & 1) == 1}, AVX2: {(ebx >> 5 & 1) == 1}, AVX-512F: {(ebx >> 16 & 1) == 1}");
        return 0;
    }
}
