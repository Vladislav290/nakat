using System.Runtime.InteropServices;
using Nakat.Core.Native;

namespace Nakat.Core.Disks;

/// <summary>
/// Перенос и удаление системных папок, владелец которых TrustedInstaller.
/// По ссылкам не проходит никогда: ссылка переносится или удаляется как сама ссылка.
/// </summary>
public static unsafe class FileOps
{
    const int FileRenameInformation = 10;
    const int FileDirectoryInformation = 1;
    const int FileDispositionInformationEx = 64;
    const int STATUS_NO_MORE_FILES = unchecked((int)0x80000006);
    const int STATUS_OBJECT_NAME_NOT_FOUND = unchecked((int)0xC0000034);

    const uint Options = NtDll.FILE_OPEN_FOR_BACKUP_INTENT | NtDll.FILE_SYNCHRONOUS_IO_NONALERT | NtDll.FILE_OPEN_REPARSE_POINT;

    static string Nt(string path) => path.StartsWith(@"\\?\", StringComparison.Ordinal) ? @"\??\" + path[4..] : @"\??\" + path;

    /// <summary>Мгновенное переименование в пределах тома. Права на содержимое не важны.</summary>
    public static void Move(string from, string to)
    {
        int status = NtDll.Create(0, Nt(from), NtDll.DELETE | NtDll.SYNCHRONIZE, 0x80, 7, NtDll.FILE_OPEN, Options, 0, out nint h);
        if (status != 0) throw NtDll.Error(status, F($"Не удалось открыть «{from}»"));
        try
        {
            string target = Nt(to);
            int bytes = target.Length * 2;
            var buffer = new byte[24 + bytes];
            fixed (byte* p = buffer)
            {
                *(uint*)(p + 16) = (uint)bytes;
                target.AsSpan().CopyTo(new Span<char>(p + 20, target.Length));
                status = NtDll.NtSetInformationFile(h, out _, p, (uint)buffer.Length, FileRenameInformation);
            }
            if (status != 0) throw NtDll.Error(status, F($"Не удалось перенести «{from}»"));
        }
        finally { NtDll.NtClose(h); }
    }

    /// <summary>Удалить папку со всем содержимым. Возвращает число объектов, которые удалить не удалось.</summary>
    public static int DeleteTree(string path, Action<long>? onDeleted = null, CancellationToken ct = default)
    {
        int status = NtDll.Create(0, Nt(path), NtDll.DELETE | NtDll.FILE_READ_DATA | NtDll.FILE_READ_ATTRIBUTES | NtDll.SYNCHRONIZE, 0x80, 7, NtDll.FILE_OPEN, Options, 0, out nint root);
        if (status == STATUS_OBJECT_NAME_NOT_FOUND) return 0;
        if (status != 0) throw NtDll.Error(status, F($"Не удалось открыть «{path}»"));
        int failed = 0;
        long deleted = 0;
        try
        {
            if (IsPlainDirectory(root)) DeleteChildren(root, 0);
            if (Dispose(root) != 0) Interlocked.Increment(ref failed);
        }
        finally { NtDll.NtClose(root); }
        return failed;

        void DeleteChildren(nint directory, int depth)
        {
            List<(string Name, bool Directory)> entries = List(directory);
            void One((string Name, bool Directory) e)
            {
                ct.ThrowIfCancellationRequested();
                uint access = NtDll.DELETE | NtDll.FILE_READ_ATTRIBUTES | NtDll.SYNCHRONIZE | (e.Directory ? NtDll.FILE_READ_DATA : 0);
                if (NtDll.Create(directory, e.Name, access, 0x80, 7, NtDll.FILE_OPEN, Options, 0, out nint h) != 0) { Interlocked.Increment(ref failed); return; }
                try
                {
                    if (e.Directory && IsPlainDirectory(h)) DeleteChildren(h, depth + 1);
                    if (Dispose(h) != 0) Interlocked.Increment(ref failed);
                    else if (Interlocked.Increment(ref deleted) % 2000 == 0) onDeleted?.Invoke(Interlocked.Read(ref deleted));
                }
                finally { NtDll.NtClose(h); }
            }
            // Верхние уровни разбираем параллельно, глубже ветки уже независимы.
            if (depth < 3) Parallel.ForEach(entries, new ParallelOptions { CancellationToken = ct }, One);
            else foreach (var e in entries) One(e);
        }
    }

    static bool IsPlainDirectory(nint h)
    {
        NtDll.FileBasicInformation info;
        return NtDll.NtQueryInformationFile(h, out _, &info, 40, NtDll.FileBasicInformationClass) == 0 && (info.FileAttributes & 0x410) == 0x10;
    }

    static int Dispose(nint h)
    {
        // Удалить | POSIX | даже «только чтение».
        uint flags = 0x1 | 0x2 | 0x10;
        int status = NtDll.NtSetInformationFile(h, out _, &flags, 4, FileDispositionInformationEx);
        if (status == 0) return 0;
        var basic = new NtDll.FileBasicInformation { FileAttributes = 0x80 };
        NtDll.NtSetInformationFile(h, out _, &basic, 40, NtDll.FileBasicInformationClass);
        byte delete = 1;
        return NtDll.NtSetInformationFile(h, out _, &delete, 1, NtDll.FileDispositionInformation);
    }

    static List<(string, bool)> List(nint directory)
    {
        var result = new List<(string, bool)>();
        const int size = 64 << 10;
        byte* buffer = (byte*)NativeMemory.Alloc(size);
        try
        {
            bool first = true;
            while (true)
            {
                int status = NtDll.NtQueryDirectoryFile(directory, 0, 0, 0, out _, buffer, size, FileDirectoryInformation, 0, null, (byte)(first ? 1 : 0));
                first = false;
                if (status == STATUS_NO_MORE_FILES) return result;
                if (status != 0) return result;
                for (byte* p = buffer; ; p += *(uint*)p)
                {
                    uint attributes = *(uint*)(p + 56);
                    var name = new string((char*)(p + 64), 0, (int)(*(uint*)(p + 60) / 2));
                    if (name is not ("." or "..")) result.Add((name, (attributes & 0x10) != 0));
                    if (*(uint*)p == 0) break;
                }
            }
        }
        finally { NativeMemory.Free(buffer); }
    }
}
