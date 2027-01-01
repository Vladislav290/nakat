using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Nakat.Core.Native;

namespace Nakat.Core.Disks;

/// <summary>Разделы, созданные под новую Windows.</summary>
public sealed record WindowsLayout(VolumeInfo System, VolumeInfo Windows, VolumeInfo? Recovery);

/// <summary>Разметка диска напрямую через драйвер: занимает меньше секунды и не требует diskpart.</summary>
public static unsafe class Partitioner
{
    const uint IOCTL_DISK_CREATE_DISK = 0x0007C058;
    const uint IOCTL_DISK_SET_DRIVE_LAYOUT_EX = 0x0007C054;
    const uint IOCTL_DISK_UPDATE_PROPERTIES = 0x00070140;

    static readonly Guid EspType = new("C12A7328-F81F-11D2-BA4B-00A0C93EC93B");
    static readonly Guid MsrType = new("E3C9E316-0B5C-4DB8-817D-F92DF00215AE");
    static readonly Guid DataType = new("EBD0A0A2-B9E5-4433-87C0-68B6B72699C7");
    static readonly Guid RecoveryType = new("DE94BBA4-06D1-4D40-A16A-BFD50179D6AC");

    const long Megabyte = 1 << 20;
    public const long MinimumDiskSize = 32L << 30;

    sealed record Spec(long Offset, long Length, Guid Gpt, byte Mbr, bool Active, ulong Attributes, string Name);

    /// <summary>
    /// Стереть диск и разметить его так же, как это делает установщик Windows.
    /// UEFI: EFI 300 МБ, MSR 16 МБ, Windows, восстановление 1 ГБ. BIOS: активный раздел 500 МБ и Windows.
    /// </summary>
    public static WindowsLayout PrepareForWindows(DiskInfo disk, bool uefi, CancellationToken ct)
    {
        if (disk.Size < MinimumDiskSize) throw new IOException(F($"Диск слишком мал для Windows: {disk.Size / 1e9:F0} ГБ, нужно не меньше {MinimumDiskSize / 1e9:F0} ГБ."));
        if (!uefi && disk.Size > 2L << 40) throw new IOException(T("Диск больше 2 ТБ нельзя использовать в режиме BIOS. Выберите UEFI."));

        long end = disk.Size / Megabyte * Megabyte - Megabyte;
        var specs = new List<Spec>();
        if (uefi)
        {
            long recovery = disk.Size >= 64L << 30 ? 1024 * Megabyte : 0;
            specs.Add(new Spec(Megabyte, 300 * Megabyte, EspType, 0, false, 0, "EFI system partition"));
            specs.Add(new Spec(301 * Megabyte, 16 * Megabyte, MsrType, 0, false, 0, "Microsoft reserved partition"));
            specs.Add(new Spec(317 * Megabyte, end - recovery - 317 * Megabyte, DataType, 0, false, 0, "Basic data partition"));
            if (recovery > 0) specs.Add(new Spec(end - recovery, recovery, RecoveryType, 0, false, 0x8000000000000001, "Recovery"));
        }
        else
        {
            specs.Add(new Spec(Megabyte, 500 * Megabyte, default, 0x0C, true, 0, ""));
            specs.Add(new Spec(501 * Megabyte, end - 501 * Megabyte, default, 0x07, false, 0, ""));
        }

        DiskService.EnsureWritable(disk.Number);
        List<SafeFileHandle> locks = DiskService.LockVolumes(disk, ct);
        try { DiskService.DeleteLayout(disk.Number); }
        finally { foreach (SafeFileHandle h in locks) h.Dispose(); }

        WriteLayout(disk, uefi, specs);
        VolumeInfo system = Format(disk.Number, specs[0], "FAT32", uefi ? "SYSTEM" : "BOOT", ct);
        Spec windowsSpec = specs[uefi ? 2 : 1];
        VolumeInfo windows = Format(disk.Number, windowsSpec, "NTFS", "Windows", ct);
        VolumeInfo? re = uefi && specs.Count > 3 ? Format(disk.Number, specs[3], "NTFS", "Recovery", ct) : null;
        return new WindowsLayout(system, windows, re);
    }

    static void WriteLayout(DiskInfo disk, bool gpt, List<Spec> specs)
    {
        using SafeFileHandle h = DiskService.OpenDisk(disk.Number, Kernel32.GENERIC_READ | Kernel32.GENERIC_WRITE);
        if (h.IsInvalid) throw Kernel32.LastError(T("Нет доступа к диску"));

        // Стираем прежние таблицы и начало каждого будущего раздела, чтобы Windows не узнала в нём старую файловую систему.
        Zero(h, 0);
        Zero(h, disk.Size / Megabyte * Megabyte - Megabyte);
        foreach (Spec s in specs) Zero(h, s.Offset);

        byte* create = stackalloc byte[24];
        new Span<byte>(create, 24).Clear();
        uint signature = (uint)Random.Shared.Next(1, int.MaxValue);
        Guid id = Guid.NewGuid();
        *(int*)create = gpt ? 1 : 0;
        if (gpt) { *(Guid*)(create + 4) = id; *(uint*)(create + 20) = 128; }
        else *(uint*)(create + 4) = signature;
        if (!DiskService.Ioctl(h, IOCTL_DISK_CREATE_DISK, create, 24, null, 0, out _)) throw Kernel32.LastError(T("Не удалось создать таблицу разделов"));
        DiskService.Ioctl(h, IOCTL_DISK_UPDATE_PROPERTIES, null, 0, null, 0, out _);

        // У MBR всегда четыре записи, пустые тоже нужно передать.
        int count = gpt ? specs.Count : 4;
        int size = 48 + count * 144;
        var buffer = new byte[size];
        fixed (byte* b = buffer)
        {
            *(int*)b = gpt ? 1 : 0;
            *(int*)(b + 4) = count;
            if (gpt)
            {
                *(Guid*)(b + 8) = id;
                *(long*)(b + 24) = 34L * disk.SectorSize;
                *(long*)(b + 32) = disk.Size - 67L * disk.SectorSize;
                *(int*)(b + 40) = 128;
            }
            else *(uint*)(b + 8) = signature;
            for (int i = 0; i < count; i++)
            {
                byte* p = b + 48 + i * 144;
                *(int*)p = gpt ? 1 : 0;
                p[28] = 1;
                if (i >= specs.Count) continue;
                Spec s = specs[i];
                *(long*)(p + 8) = s.Offset;
                *(long*)(p + 16) = s.Length;
                *(int*)(p + 24) = i + 1;
                if (gpt)
                {
                    *(Guid*)(p + 32) = s.Gpt;
                    *(Guid*)(p + 48) = Guid.NewGuid();
                    *(ulong*)(p + 64) = s.Attributes;
                    s.Name.AsSpan().CopyTo(new Span<char>(p + 72, 36));
                }
                else
                {
                    p[32] = s.Mbr;
                    p[33] = (byte)(s.Active ? 1 : 0);
                    p[34] = 1;
                    *(uint*)(p + 36) = (uint)(s.Offset / disk.SectorSize);
                }
            }
            if (!DiskService.Ioctl(h, IOCTL_DISK_SET_DRIVE_LAYOUT_EX, b, (uint)size, null, 0, out _)) throw Kernel32.LastError(T("Не удалось разметить диск"));
        }
        DiskService.Ioctl(h, IOCTL_DISK_UPDATE_PROPERTIES, null, 0, null, 0, out _);
    }

    static void Zero(SafeFileHandle h, long offset)
    {
        void* zero = NativeMemory.AllocZeroed((nuint)Megabyte);
        try
        {
            NativeOverlapped ov = default;
            ov.OffsetLow = (int)offset;
            ov.OffsetHigh = (int)(offset >> 32);
            uint written;
            if (!Kernel32.WriteFile(h, zero, (uint)Megabyte, &written, &ov)) throw Kernel32.LastError(T("Не удалось очистить диск"));
        }
        finally { NativeMemory.Free(zero); }
    }

    // ------------------------------------------------ Форматирование

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate void FormatExProc([MarshalAs(UnmanagedType.LPWStr)] string root, uint media, [MarshalAs(UnmanagedType.LPWStr)] string fs,
        [MarshalAs(UnmanagedType.LPWStr)] string label, int quick, uint cluster, delegate* unmanaged[Stdcall]<int, int, void*, byte> callback);

    [ThreadStatic] static int _formatResult;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static byte OnFormat(int command, int action, void* argument)
    {
        // 11 — готово, в аргументе признак успеха; остальные коды ошибок приходят перед ним.
        if (command == 11) _formatResult = argument != null && *(byte*)argument != 0 ? 1 : -1;
        return 1;
    }

    static VolumeInfo Format(int disk, Spec spec, string fs, string label, CancellationToken ct)
    {
        VolumeInfo v = DiskService.WaitForVolume(disk, spec.Offset, TimeSpan.FromSeconds(20), ct);
        FormatVolume(v.GuidPath, fs, label);
        return DiskService.ReadVolume(v.GuidPath) ?? throw new IOException(T("Раздел пропал после форматирования."));
    }

    /// <summary>Быстрое форматирование системной библиотекой, той же, что и у Проводника.</summary>
    public static void FormatVolume(string guidPath, string fs, string label)
    {
        nint lib = NativeLibrary.Load(Path.Combine(Environment.SystemDirectory, "fmifs.dll"));
        try
        {
            var format = Marshal.GetDelegateForFunctionPointer<FormatExProc>(NativeLibrary.GetExport(lib, "FormatEx"));
            for (int attempt = 0; attempt < 4; attempt++)
            {
                _formatResult = 0;
                format(guidPath.TrimEnd('\\'), 0x0C, fs, label, 1, 0, &OnFormat);
                if (_formatResult == 1 && DiskService.ReadVolume(guidPath)?.FileSystem.Equals(fs, StringComparison.OrdinalIgnoreCase) == true) return;
                Thread.Sleep(700);
            }
            throw new IOException(F($"Не удалось отформатировать раздел в {fs}."));
        }
        finally { NativeLibrary.Free(lib); }
    }
}
