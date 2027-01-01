using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Nakat.Core.Native;

namespace Nakat.Core.Disks;

public enum DiskBus { Unknown = 0, Scsi = 1, Ata = 3, Usb = 7, Raid = 8, Sas = 10, Sata = 11, Sd = 12, Mmc = 13, Virtual = 14, VirtualFile = 15, Spaces = 16, Nvme = 17, Ufs = 19 }

public enum PartitionStyle { Mbr = 0, Gpt = 1, None = 2 }

public sealed record VolumeInfo(string GuidPath, IReadOnlyList<string> MountPoints, string Label, string FileSystem, long Size, long Free, int Disk, long Offset)
{
    /// <summary>Буква вида «D:» или пустая строка.</summary>
    public string Letter => MountPoints.FirstOrDefault(m => m.Length == 3 && m[1] == ':')?[..2] ?? "";
}

public sealed record PartitionInfo(int Number, long Offset, long Length, Guid GptType, Guid GptId, byte MbrType, bool Active);

public sealed record DiskInfo(
    int Number, string Model, string Serial, long Size, int SectorSize, DiskBus Bus, bool Removable, bool Rotational,
    PartitionStyle Style, uint Signature, IReadOnlyList<PartitionInfo> Partitions, IReadOnlyList<VolumeInfo> Volumes, bool IsSystem, string? BlockReason)
{
    /// <summary>Номер диска может поменяться, если что-то вынули. Перед стиранием сверяем отпечаток.</summary>
    public string Fingerprint => $"{Model}|{Serial}|{Size}|{Bus}";
    public bool IsExternal => Bus is DiskBus.Usb or DiskBus.Sd or DiskBus.Mmc || Removable;
    public long UsedBytes => Volumes.Sum(v => Math.Max(0, v.Size - v.Free));

    public string BusName => Bus switch
    {
        DiskBus.Usb => "USB", DiskBus.Nvme => "NVMe", DiskBus.Sata => "SATA", DiskBus.Ata => "ATA", DiskBus.Sd => T("SD-карта"), DiskBus.Mmc => "eMMC",
        DiskBus.Raid => "RAID", DiskBus.Scsi => "SCSI", DiskBus.Sas => "SAS", DiskBus.Virtual or DiskBus.VirtualFile => T("виртуальный"), DiskBus.Spaces => T("пул дисков"), DiskBus.Ufs => "UFS", _ => T("диск"),
    };
}

/// <summary>Сведения о дисках и томах напрямую от драйверов, без WMI: работает и в WinPE.</summary>
public static unsafe class DiskService
{
    const uint IOCTL_DISK_GET_DRIVE_GEOMETRY_EX = 0x000700A0;
    const uint IOCTL_DISK_GET_DRIVE_LAYOUT_EX = 0x00070050;
    const uint IOCTL_DISK_UPDATE_PROPERTIES = 0x00070140;
    const uint IOCTL_DISK_DELETE_DRIVE_LAYOUT = 0x0007C100;
    const uint IOCTL_DISK_GET_DISK_ATTRIBUTES = 0x000700F0;
    const uint IOCTL_DISK_SET_DISK_ATTRIBUTES = 0x0007C0F4;
    const uint IOCTL_DISK_IS_WRITABLE = 0x00070024;
    const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400;
    const uint IOCTL_STORAGE_GET_DEVICE_NUMBER = 0x002D1080;
    const uint IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS = 0x00560000;
    const uint FSCTL_LOCK_VOLUME = 0x00090018;
    const uint FSCTL_DISMOUNT_VOLUME = 0x00090020;

    static readonly Guid[] PoolTypes =
    [
        new("5808C8AA-7E8F-42E0-85D2-E1E90434CFB3"), new("AF9B60A0-1431-4F62-BC68-3311714A69AD"), new("E75CAF8F-F680-4CEE-AFA3-B001E56EFC2D"),
    ];

    public static SafeFileHandle OpenDisk(int number, uint access, uint flags = 0) =>
        Kernel32.CreateFile($@"\\.\PhysicalDrive{number}", access, Kernel32.FILE_SHARE_READ | Kernel32.FILE_SHARE_WRITE, 0, Kernel32.OPEN_EXISTING, flags, 0);

    public static IReadOnlyList<DiskInfo> GetDisks()
    {
        List<VolumeInfo> volumes = GetVolumes();
        HashSet<int> system = SystemDisks(volumes);
        var disks = new List<DiskInfo>();
        for (int n = 0; n < 64; n++)
            if (ReadDisk(n, volumes, system) is { } d) disks.Add(d);
        return disks;
    }

    public static DiskInfo? GetDisk(int number) => GetDisks().FirstOrDefault(d => d.Number == number);

    static DiskInfo? ReadDisk(int number, List<VolumeInfo> volumes, HashSet<int> system)
    {
        using SafeFileHandle h = OpenDisk(number, Kernel32.GENERIC_READ);
        if (h.IsInvalid) return null;
        byte* b = stackalloc byte[1024];
        if (!Ioctl(h, IOCTL_DISK_GET_DRIVE_GEOMETRY_EX, null, 0, b, 1024, out _)) return null;
        int sector = *(int*)(b + 20);
        long size = *(long*)(b + 24);
        if (size <= 0) return null;

        string model = "", serial = "";
        var bus = DiskBus.Unknown;
        bool removable = false, rotational = false;
        uint* query = stackalloc uint[3];
        query[0] = 0; query[1] = 0; query[2] = 0;
        if (Ioctl(h, IOCTL_STORAGE_QUERY_PROPERTY, query, 12, b, 1024, out uint got) && got >= 36)
        {
            string Text(uint offset) => offset == 0 || offset >= got ? "" : Encoding.ASCII.GetString(MemoryMarshal.CreateReadOnlySpanFromNullTerminated(b + offset)).Trim();
            string vendor = Text(*(uint*)(b + 12)), product = Text(*(uint*)(b + 16));
            model = vendor.Length > 0 && !product.StartsWith(vendor, StringComparison.OrdinalIgnoreCase) ? $"{vendor} {product}" : product;
            serial = Text(*(uint*)(b + 24));
            removable = b[10] != 0;
            bus = (DiskBus)(*(int*)(b + 28));
        }
        query[0] = 7;
        if (Ioctl(h, IOCTL_STORAGE_QUERY_PROPERTY, query, 12, b, 1024, out got) && got >= 9) rotational = b[8] != 0;

        var (style, signature, partitions) = ReadLayout(h);
        bool isSystem = system.Contains(number);
        string? reason =
            isSystem ? T("здесь работает ваша Windows") :
            partitions.Any(p => p.MbrType == 0x42 || PoolTypes.Contains(p.GptType)) ? T("входит в пул или динамический том") :
            bus == DiskBus.Spaces ? T("это пул дисков Windows") : null;
        return new DiskInfo(number, model.Length > 0 ? model : F($"Диск {number}"), serial, size, sector, bus, removable, rotational, style, signature, partitions,
            [.. volumes.Where(v => v.Disk == number).OrderBy(v => v.Offset)], isSystem, reason);
    }

    static (PartitionStyle, uint, List<PartitionInfo>) ReadLayout(SafeFileHandle h)
    {
        var list = new List<PartitionInfo>();
        const int size = 48 + 144 * 128;
        var buffer = new byte[size];
        fixed (byte* b = buffer)
        {
            if (!Ioctl(h, IOCTL_DISK_GET_DRIVE_LAYOUT_EX, null, 0, b, size, out _)) return (PartitionStyle.None, 0, list);
            var style = (PartitionStyle)(*(int*)b);
            int count = *(int*)(b + 4);
            for (int i = 0; i < count; i++)
            {
                byte* p = b + 48 + i * 144;
                long offset = *(long*)(p + 8), length = *(long*)(p + 16);
                int number = *(int*)(p + 24);
                if (length == 0) continue;
                if (style == PartitionStyle.Gpt) list.Add(new PartitionInfo(number, offset, length, *(Guid*)(p + 32), *(Guid*)(p + 48), 0, false));
                else if (p[32] != 0) list.Add(new PartitionInfo(number, offset, length, default, default, p[32], p[33] != 0));
            }
            return (style, style == PartitionStyle.Mbr ? *(uint*)(b + 8) : 0, list);
        }
    }

    public static List<VolumeInfo> GetVolumes()
    {
        var list = new List<VolumeInfo>();
        char* name = stackalloc char[64];
        nint find = Kernel32.FindFirstVolume(name, 64);
        if (find == -1) return list;
        do
        {
            if (ReadVolume(new string(name)) is { } v) list.Add(v);
        }
        while (Kernel32.FindNextVolume(find, name, 64));
        Kernel32.FindVolumeClose(find);
        return list;
    }

    public static VolumeInfo? ReadVolume(string guidPath)
    {
        // Доступ 0 не будит дисковод и не мешает другим программам.
        using SafeFileHandle h = Kernel32.CreateFile(guidPath.TrimEnd('\\'), 0, 3, 0, Kernel32.OPEN_EXISTING, 0, 0);
        if (h.IsInvalid) return null;
        byte* b = stackalloc byte[256];
        if (!Ioctl(h, IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS, null, 0, b, 256, out _) || *(int*)b < 1) return null;
        int disk = *(int*)(b + 8);
        long offset = *(long*)(b + 16);

        var mounts = new List<string>();
        var paths = new char[1024];
        fixed (char* p = paths)
            if (Kernel32.GetVolumePathNamesForVolumeName(guidPath, p, 1024, out uint n) && n > 1)
                mounts.AddRange(new string(paths, 0, (int)n).Split('\0', StringSplitOptions.RemoveEmptyEntries));

        char* label = stackalloc char[64];
        char* fs = stackalloc char[32];
        label[0] = fs[0] = '\0';
        Kernel32.GetVolumeInformation(guidPath, label, 64, out _, out _, out _, fs, 32);
        Kernel32.GetDiskFreeSpaceEx(guidPath, out _, out long total, out long free);
        return new VolumeInfo(guidPath, mounts, new string(label), new string(fs), total, free, disk, offset);
    }

    static HashSet<int> SystemDisks(List<VolumeInfo> volumes)
    {
        var set = new HashSet<int>();
        string windows = Path.GetPathRoot(Environment.SystemDirectory)!;
        foreach (VolumeInfo v in volumes)
            if (v.MountPoints.Any(m => m.Equals(windows, StringComparison.OrdinalIgnoreCase))) set.Add(v.Disk);

        // Загрузочный раздел бывает на другом диске, его тоже нельзя трогать.
        if (SystemPartition() is { } boot) set.Add(boot.Disk);
        return set;
    }

    /// <summary>Раздел, с которого загрузилась эта Windows (EFI или активный).</summary>
    static (int Disk, int Partition)? SystemPartition()
    {
        if (Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\Setup", "SystemPartition", null) is not string device) return null;
        using SafeFileHandle h = Kernel32.CreateFile(@"\\?\GLOBALROOT" + device, 0, 3, 0, Kernel32.OPEN_EXISTING, 0, 0);
        uint* number = stackalloc uint[3];
        return !h.IsInvalid && Ioctl(h, IOCTL_STORAGE_GET_DEVICE_NUMBER, null, 0, number, 12, out _) && number[0] == 7 ? ((int)number[1], (int)number[2]) : null;
    }

    public static VolumeInfo? SystemVolume()
    {
        if (SystemPartition() is not { } boot || GetDisk(boot.Disk) is not { } disk) return null;
        PartitionInfo? part = disk.Partitions.FirstOrDefault(p => p.Number == boot.Partition);
        return disk.Volumes.FirstOrDefault(v => v.Offset == part?.Offset);
    }

    /// <summary>Том, на котором лежит файл или папка.</summary>
    public static VolumeInfo? VolumeOf(string path)
    {
        char* root = stackalloc char[260];
        char* guid = stackalloc char[64];
        if (!Kernel32.GetVolumePathName(Path.GetFullPath(path), root, 260)) return null;
        return Kernel32.GetVolumeNameForVolumeMountPoint(new string(root), guid, 64) ? ReadVolume(new string(guid)) : null;
    }

    // ------------------------------------------------ Захват и очистка

    /// <summary>
    /// Последняя проверка перед стиранием: диск тот же самый, не системный и не хранит исходный ISO.
    /// Вызывается непосредственно перед записью, а не только в окне программы.
    /// </summary>
    public static DiskInfo Revalidate(DiskInfo chosen, string? sourceFile)
    {
        DiskInfo now = GetDisk(chosen.Number) ?? throw new IOException(T("Выбранный диск отключён."));
        if (now.Fingerprint != chosen.Fingerprint) throw new IOException(T("Диски поменялись местами после выбора. Обновите список и выберите диск заново."));
        if (now.BlockReason is { } reason) throw new IOException(F($"Этот диск стирать нельзя: {reason}."));
        if (sourceFile is not null && VolumeOf(sourceFile)?.Disk == now.Number) throw new IOException(T("ISO лежит на том же диске, который нужно стереть. Перенесите ISO на другой диск."));
        return now;
    }

    /// <summary>Закрыть доступ к томам диска, чтобы никто не писал на него во время работы.</summary>
    public static List<SafeFileHandle> LockVolumes(DiskInfo disk, CancellationToken ct)
    {
        var handles = new List<SafeFileHandle>();
        try
        {
            foreach (VolumeInfo v in disk.Volumes)
            {
                SafeFileHandle h = Kernel32.CreateFile(v.GuidPath.TrimEnd('\\'), Kernel32.GENERIC_READ | Kernel32.GENERIC_WRITE, 3, 0, Kernel32.OPEN_EXISTING, 0, 0);
                if (h.IsInvalid) { h.Dispose(); continue; }
                handles.Add(h);
                bool locked = false;
                for (int attempt = 0; attempt < 24 && !locked; attempt++)
                {
                    ct.ThrowIfCancellationRequested();
                    locked = Ioctl(h, FSCTL_LOCK_VOLUME, null, 0, null, 0, out _);
                    if (locked) break;
                    // Две секунды ждём вежливо, потом отключаем том: стирание диска уже подтверждено.
                    if (attempt == 8) Ioctl(h, FSCTL_DISMOUNT_VOLUME, null, 0, null, 0, out _);
                    Thread.Sleep(250);
                }
                if (!locked) throw new IOException(F($"Диск занят другой программой{(v.Letter.Length > 0 ? " (" + v.Letter + ")" : "")}. Закройте окна и файлы с этого диска и повторите."));
                Ioctl(h, FSCTL_DISMOUNT_VOLUME, null, 0, null, 0, out _);
            }
            return handles;
        }
        catch
        {
            foreach (SafeFileHandle h in handles) h.Dispose();
            throw;
        }
    }

    public static void EnsureWritable(int number)
    {
        using SafeFileHandle h = OpenDisk(number, Kernel32.GENERIC_READ | Kernel32.GENERIC_WRITE);
        if (h.IsInvalid) throw Kernel32.LastError(T("Нет доступа к диску"));
        // GET_DISK_ATTRIBUTES: версия, резерв, 64-битные флаги: 1 — отключён, 2 — только чтение.
        long* state = stackalloc long[2];
        if (Ioctl(h, IOCTL_DISK_GET_DISK_ATTRIBUTES, null, 0, state, 16, out _) && (state[1] & 3) != 0)
        {
            byte* set = stackalloc byte[40];
            new Span<byte>(set, 40).Clear();
            *(uint*)set = 40;
            *(long*)(set + 16) = 3;
            Ioctl(h, IOCTL_DISK_SET_DISK_ATTRIBUTES, set, 40, null, 0, out _);
            Ioctl(h, IOCTL_DISK_UPDATE_PROPERTIES, null, 0, null, 0, out _);
        }
        if (!Ioctl(h, IOCTL_DISK_IS_WRITABLE, null, 0, null, 0, out _))
            throw new IOException(T("Диск защищён от записи. Проверьте переключатель на флешке или картридере."));
    }

    public static void DeleteLayout(int number)
    {
        using SafeFileHandle h = OpenDisk(number, Kernel32.GENERIC_READ | Kernel32.GENERIC_WRITE);
        if (h.IsInvalid) throw Kernel32.LastError(T("Нет доступа к диску"));
        // На пустом диске таблицы нет, ошибка здесь ожидаема.
        Ioctl(h, IOCTL_DISK_DELETE_DRIVE_LAYOUT, null, 0, null, 0, out _);
        Ioctl(h, IOCTL_DISK_UPDATE_PROPERTIES, null, 0, null, 0, out _);
    }

    public static void Rescan(int number)
    {
        using SafeFileHandle h = OpenDisk(number, Kernel32.GENERIC_READ | Kernel32.GENERIC_WRITE);
        if (!h.IsInvalid) Ioctl(h, IOCTL_DISK_UPDATE_PROPERTIES, null, 0, null, 0, out _);
    }

    /// <summary>Дождаться, пока Windows покажет том, начинающийся с нужного смещения.</summary>
    public static VolumeInfo WaitForVolume(int disk, long offset, TimeSpan timeout, CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            VolumeInfo? v = GetVolumes().FirstOrDefault(v => v.Disk == disk && v.Offset == offset);
            if (v is not null) return v;
            if (sw.Elapsed > timeout) throw new IOException(T("Windows не увидела новый раздел. Переподключите диск и повторите."));
            Thread.Sleep(200);
        }
    }

    /// <summary>Временно назначить тому свободную букву. Возвращает «W:».</summary>
    public static string AssignLetter(VolumeInfo volume, string preferred = "WSRVUTQPONMLKJIHGFEXYZD")
    {
        if (volume.Letter.Length > 0) return volume.Letter;
        uint used = Kernel32.GetLogicalDrives();
        foreach (char c in preferred)
            if ((used & 1u << (c - 'A')) == 0 && Kernel32.SetVolumeMountPoint($@"{c}:\", volume.GuidPath)) return $"{c}:";
        throw Kernel32.LastError(T("Не удалось назначить букву диска"));
    }

    /// <summary>Дописать на диск всё, что Windows держит в кэше.</summary>
    public static void FlushVolume(string letter)
    {
        using SafeFileHandle h = Kernel32.CreateFile($@"\\.\{letter.TrimEnd('\\')}", Kernel32.GENERIC_READ | Kernel32.GENERIC_WRITE, 3, 0, Kernel32.OPEN_EXISTING, 0, 0);
        if (!h.IsInvalid) Kernel32.FlushFileBuffers(h);
    }

    public static void RemoveLetter(string letter) => Kernel32.DeleteVolumeMountPoint(letter.TrimEnd('\\') + "\\");

    internal static bool Ioctl(SafeFileHandle h, uint code, void* input, uint inputSize, void* output, uint outputSize, out uint returned) =>
        Kernel32.DeviceIoControl(h, code, input, inputSize, output, outputSize, out returned, null);
}
