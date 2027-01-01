using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using Nakat.Core.Native;
using Nakat.Core.Wim;

namespace Nakat.Tests;

internal static unsafe partial class Program
{
    /// <summary>Установка образа нашим движком в указанный том.</summary>
    static int Apply(string path, string inside, int index, string target, int workers)
    {
        RequireVirtualDisk(target);
        WimFile wim = OpenWim(path, inside, out IDisposable owner);
        using var _ = owner;
        var applier = new TurboApplier(wim, index, target, new ApplyOptions { Workers = workers });
        Console.WriteLine($"цель {target}, потоков {workers}, данных {applier.DataBytes / 1e9:F2} ГБ");
        using var done = new ManualResetEventSlim();
        var stages = new List<(string, double)>();
        var clock = Stopwatch.StartNew();
        var monitor = new Thread(() =>
        {
            string last = "";
            double next = 5;
            while (!done.Wait(50))
            {
                ApplyProgress p = applier.Snapshot();
                double t = clock.Elapsed.TotalSeconds;
                if (p.Stage != last) { stages.Add((p.Stage, t)); last = p.Stage; }
                if (t >= next) { Console.WriteLine($"  {t,5:F0} с  {p.Stage}  {p.BytesDone / 1e9:F2}/{p.BytesTotal / 1e9:F2} ГБ  файлов {p.FilesDone}/{p.FilesTotal}"); next += 10; }
            }
        });
        monitor.Start();
        ApplyResult r;
        TimeSpan cpu = Process.GetCurrentProcess().TotalProcessorTime;
        try { r = applier.Run(); }
        finally { done.Set(); monitor.Join(); }
        cpu = Process.GetCurrentProcess().TotalProcessorTime - cpu;
        for (int i = 0; i < stages.Count; i++)
            Console.WriteLine($"  {stages[i].Item1}: {(i + 1 < stages.Count ? stages[i + 1].Item2 : clock.Elapsed.TotalSeconds) - stages[i].Item2:F1} с");
        Console.WriteLine($"ИТОГ {r.Elapsed.TotalSeconds:F1} с | файлов {r.Files}, папок {r.Directories}, ссылок {r.HardLinks}, {r.Bytes / 1e9:F2} ГБ | {r.Bytes / 1e6 / r.Elapsed.TotalSeconds:F0} МБ/с | загрузка ядер {cpu.TotalSeconds / r.Elapsed.TotalSeconds:F1}");
        Console.WriteLine($"предупреждений {r.Warnings.Count}");
        foreach (string w in r.Warnings.Take(10)) Console.WriteLine("  " + w);
        return 0;
    }

    /// <summary>Стенд отказывается писать на любой настоящий диск.</summary>
    static void RequireVirtualDisk(string path)
    {
        var volume = Nakat.Core.Disks.DiskService.VolumeOf(path) ?? throw new InvalidOperationException("Том не найден: " + path);
        var disk = Nakat.Core.Disks.DiskService.GetDisk(volume.Disk);
        if (disk is null || disk.IsSystem || disk.Bus is not (Nakat.Core.Disks.DiskBus.VirtualFile or Nakat.Core.Disks.DiskBus.Virtual))
            throw new InvalidOperationException($"Отказ: {path} находится на настоящем диске {volume.Disk}.");
    }

    // ------------------------------------------------ Сравнение двух установленных Windows

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 4)]
    struct FindData
    {
        public uint Attributes;
        public long Creation, Access, Write;
        public uint SizeHigh, SizeLow, Reserved0, Reserved1;
        public fixed char Name[260];
        public fixed char Alternate[14];
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct HandleInfo { public uint Attributes; public long Creation, Access, Write; public uint Serial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow; }

    [LibraryImport("kernel32.dll", EntryPoint = "FindFirstFileExW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint FindFirstFileEx(string path, int level, FindData* data, int search, nint filter, int flags);
    [LibraryImport("kernel32.dll", EntryPoint = "FindNextFileW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FindNextFile(nint find, FindData* data);
    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FindClose(nint find);
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandle(SafeFileHandle file, HandleInfo* info);
    [LibraryImport("ntdll.dll")]
    private static partial int NtQuerySecurityObject(SafeFileHandle handle, uint info, void* buffer, uint length, out uint needed);
    [LibraryImport("ntdll.dll")]
    private static partial int NtQueryEaFile(SafeFileHandle handle, void* io, void* buffer, uint length, byte single, void* list, uint listLength, uint* index, byte restart);

    sealed record Node(string Path, uint Attributes, long Creation, long Write, long Size, string Short, uint Links, ulong Id, string Security, bool AuditMark, string Ea, string Hash, string Reparse);

    /// <summary>Полный обход тома: имена, короткие имена, атрибуты, даты, права, EA, ссылки и SHA-1 содержимого.</summary>
    static ConcurrentDictionary<string, Node> Scan(string root, bool hash)
    {
        var result = new ConcurrentDictionary<string, Node>(StringComparer.OrdinalIgnoreCase);
        var hashes = new ConcurrentDictionary<ulong, string>();
        // Внутри Windows.old пути бывают длиннее 260 знаков.
        root = root.TrimEnd('\\');
        if (!root.StartsWith(@"\\")) root = @"\\?\" + root;
        var level = new List<string> { "" };
        while (level.Count > 0)
        {
            var next = new ConcurrentBag<string>();
            Parallel.ForEach(level, dir =>
            {
                FindData d;
                nint find = FindFirstFileEx($@"{root}{dir}\*", 0, &d, 0, 0, 2);
                if (find == -1) throw new IOException($"{root}{dir}: {Marshal.GetLastPInvokeError()}");
                do
                {
                    string name = new(d.Name);
                    if (name is "." or ".." || (dir.Length == 0 && name is "System Volume Information" or "$RECYCLE.BIN")) continue;
                    string rel = dir + "\\" + name;
                    result[rel] = Read(root, rel, d, hash, hashes);
                    if ((d.Attributes & 0x410) == 0x10) next.Add(rel);
                }
                while (FindNextFile(find, &d));
                FindClose(find);
            });
            level = [.. next];
        }
        return result;
    }

    static Node Read(string root, string rel, FindData d, bool hash, ConcurrentDictionary<ulong, string> hashes)
    {
        bool reparse = (d.Attributes & 0x400) != 0, directory = (d.Attributes & 0x10) != 0;
        using SafeFileHandle h = Kernel32.CreateFile(root + rel, Kernel32.GENERIC_READ | NtDll.ACCESS_SYSTEM_SECURITY, 7, 0, 3,
            Kernel32.FILE_FLAG_BACKUP_SEMANTICS | Kernel32.FILE_FLAG_SEQUENTIAL_SCAN | (reparse ? Kernel32.FILE_FLAG_OPEN_REPARSE_POINT : 0), 0);
        if (h.IsInvalid) throw Kernel32.LastError(root + rel);
        HandleInfo info;
        GetFileInformationByHandle(h, &info);
        byte* buffer = stackalloc byte[16384];
        bool read = NtQuerySecurityObject(h, 0x10F, buffer, 16384, out uint needed) == 0, mark = false;
        if (read && *(uint*)(buffer + 12) == 0)
        {
            // «Список аудита унаследован» без самого списка ничего не значит: DISM оставляет эту отметку случайно, от папки-родителя.
            mark = (*(ushort*)(buffer + 2) & 0x0800) != 0;
            *(ushort*)(buffer + 2) &= 0xF7FF;
        }
        string security = read ? Convert.ToHexString(SHA1.HashData(new ReadOnlySpan<byte>(buffer, (int)needed))) + ":" + (*(ushort*)(buffer + 2)).ToString("X4") : "?";
        NtDll.IoStatusBlock io;
        string ea = NtQueryEaFile(h, &io, buffer, 16384, 0, null, 0, null, 1) == 0 ? Convert.ToHexString(new ReadOnlySpan<byte>(buffer, (int)io.Information)) : "";
        string link = "";
        if (reparse && Kernel32.DeviceIoControl(h, 0x900A8, null, 0, buffer, 16384, out uint got, null)) link = Convert.ToHexString(new ReadOnlySpan<byte>(buffer, (int)got));
        long size = ((long)d.SizeHigh << 32) | d.SizeLow;
        ulong id = ((ulong)info.IndexHigh << 32) | info.IndexLow;
        string sha = "";
        if (hash && !directory && !reparse) sha = hashes.GetOrAdd(id, _ => HashFile(h));
        return new Node(rel, d.Attributes, d.Creation, d.Write, size, new string(d.Alternate), info.Links, id, security, mark, ea, sha, link);
    }

    static string HashFile(SafeFileHandle h)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        byte[] b = System.Buffers.ArrayPool<byte>.Shared.Rent(1 << 20);
        long pos = 0;
        while (true)
        {
            int n = RandomAccess.Read(h, b, pos);
            if (n == 0) break;
            sha.AppendData(b, 0, n);
            pos += n;
        }
        System.Buffers.ArrayPool<byte>.Shared.Return(b);
        return Convert.ToHexString(sha.GetHashAndReset());
    }

    static int Compare(string left, string right, bool hash)
    {
        Privileges.EnableAll();
        ConcurrentDictionary<string, Node> a = null!, b = null!;
        Parallel.Invoke(() => a = Scan(left, hash), () => b = Scan(right, hash));
        Console.WriteLine($"{left}: {a.Count} записей; {right}: {b.Count} записей");
        var diff = new SortedDictionary<string, List<string>>();
        void Add(string kind, string text) { if (!diff.TryGetValue(kind, out var l)) diff[kind] = l = []; l.Add(text); }
        foreach (Node n in a.Values)
        {
            if (!b.TryGetValue(n.Path, out Node? m)) { Add("нет справа", n.Path); continue; }
            if (Path.GetFileName(n.Path) != Path.GetFileName(m.Path)) Add("регистр имени", $"{n.Path} | {m.Path}");
            if (n.Attributes != m.Attributes) Add(n.Links > 1 && (n.Attributes ^ m.Attributes) is 0xA0 or 0x20 or 0x80 ? "признак «архивный» у файла с несколькими именами" : "атрибуты", $"{n.Path}: {n.Attributes:X} | {m.Attributes:X}, имён {n.Links}");
            if (n.Size != m.Size) Add("размер", $"{n.Path}: {n.Size} | {m.Size}");
            if (n.Creation != m.Creation) Add("дата создания", $"{n.Path}: {n.Creation} | {m.Creation}");
            if (n.Write != m.Write) Add("дата изменения", $"{n.Path}: {n.Write} | {m.Write}");
            if (n.Short != m.Short) Add("короткое имя", $"{n.Path}: «{n.Short}» | «{m.Short}»");
            if (n.Links != m.Links) Add("число ссылок", $"{n.Path}: {n.Links} | {m.Links}");
            if (n.Security != m.Security) Add("права", $"{n.Path}: {n.Security} | {m.Security}");
            if (n.AuditMark != m.AuditMark) Add("отметка аудита без самого списка", n.Path);
            if (n.Ea != m.Ea) Add("EA", $"{n.Path}: {n.Ea.Length} | {m.Ea.Length}");
            if (n.Reparse != m.Reparse) Add("ссылка", $"{n.Path}: {n.Reparse} | {m.Reparse}");
            if (n.Hash != m.Hash) Add("СОДЕРЖИМОЕ", $"{n.Path}: {n.Hash} | {m.Hash}");
        }
        foreach (Node m in b.Values) if (!a.ContainsKey(m.Path)) Add("нет слева", m.Path);

        // Жёсткие ссылки: одинаковые группы имён должны указывать на один файл с обеих сторон.
        var map = new Dictionary<ulong, ulong>();
        int broken = 0;
        foreach (Node n in a.Values.Where(n => n.Links > 1))
            if (b.TryGetValue(n.Path, out Node? m) && !(map.TryGetValue(n.Id, out ulong other) ? other == m.Id : map.TryAdd(n.Id, m.Id))) broken++;
        if (broken > 0) Add("группы ссылок", $"{broken}");

        foreach (var (kind, list) in diff)
        {
            Console.WriteLine($"РАЗЛИЧИЕ «{kind}»: {list.Count}");
            foreach (string s in list.Take(5)) Console.WriteLine("    " + s);
        }
        if (diff.Count == 0) Console.WriteLine($"ПОЛНОЕ СОВПАДЕНИЕ: имена, 8.3, атрибуты, даты, права, EA, ссылки{(hash ? " и SHA-1 содержимого" : "")}");
        return diff.Count == 0 ? 0 : 3;
    }
}
