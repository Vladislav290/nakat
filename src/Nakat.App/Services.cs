using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Nakat.Core.Deploy;

namespace Nakat.App;

/// <summary>
/// Встроенные файлы: программа для WinPE и wimlib. Распаковываются в папку, куда могут писать только администраторы:
/// иначе обычная программа подменила бы библиотеку и получила права администратора.
/// </summary>
internal sealed class AgentFiles : IDisposable
{
    AgentFiles(string folder) => Folder = folder;

    public string Folder { get; }

    static string Temp => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp");

    static string CreateProtected(string name)
    {
        string path = Path.Combine(Temp, $"{name}-{Guid.NewGuid():N}");
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        foreach (WellKnownSidType sid in new[] { WellKnownSidType.BuiltinAdministratorsSid, WellKnownSidType.LocalSystemSid })
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null), FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).Create(security);
        return path;
    }

    static void Extract(string resource, string path)
    {
        using Stream source = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource) ?? throw new FileNotFoundException(F($"В сборке программы нет файла {resource}. Соберите её через build.ps1."));
        using FileStream target = File.Create(path);
        source.CopyTo(target);
    }

    public static AgentFiles CreateEmpty(string name) => new(CreateProtected(name));

    public static AgentFiles Extract()
    {
        var files = new AgentFiles(CreateProtected("NakatPe"));
        Extract("Nakat.Agent.exe", Path.Combine(files.Folder, "Nakat.Agent.exe"));
        Extract("libwim-15.dll", Path.Combine(files.Folder, "libwim-15.dll"));
        return files;
    }

    /// <summary>Подключить wimlib для самой программы.</summary>
    public static AgentFiles ExtractEngine()
    {
        foreach (string old in Directory.EnumerateDirectories(Temp, "Nakat-*")) Delete(old);
        var files = new AgentFiles(CreateProtected("Nakat"));
        string dll = Path.Combine(files.Folder, "libwim-15.dll");
        Extract("libwim-15.dll", dll);
        Engine.UseLibrary(dll);
        return files;
    }

    /// <summary>Загруженную DLL удалить нельзя, пока программа открыта: папку уберёт следующий запуск.</summary>
    public void Dispose() => Delete(Folder);

    static void Delete(string folder)
    {
        try { Directory.Delete(folder, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

internal static class AppLog
{
    static readonly Lock Gate = new();
    static readonly string File = Path.Combine(Path.GetTempPath(), $"Nakat-{DateTime.Now:yyyyMMdd-HHmmss}.log");

    /// <summary>Путь к журналу. Если писать было нечего, файл создаётся сейчас.</summary>
    public static string Ready()
    {
        if (!System.IO.File.Exists(File)) Write("Nakat");
        return File;
    }

    public static void Write(string line)
    {
        lock (Gate)
            try { System.IO.File.AppendAllText(File, line + Environment.NewLine); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

internal static partial class Power
{
    [StructLayout(LayoutKind.Sequential)]
    struct Status { public byte Line, Battery, Percent, Saver; public int Left, Full; }

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemPowerStatus(out Status status);
    [LibraryImport("kernel32.dll")]
    private static partial uint SetThreadExecutionState(uint flags);

    public static bool OnBattery => GetSystemPowerStatus(out Status s) && s.Line == 0 && (s.Battery & 128) == 0;
    public static void KeepAwake(bool on) => SetThreadExecutionState(on ? 0x80000001 : 0x80000000);
}

internal static partial class Firmware
{
    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFirmwareType(out int type);

    public static bool IsUefi => GetFirmwareType(out int type) && type == 2;
}

/// <summary>Подключение ISO как дисковода: нужно только установщику Microsoft.</summary>
internal static partial class IsoMount
{
    [StructLayout(LayoutKind.Sequential)]
    struct StorageType { public uint Device; public Guid Vendor; }

    [LibraryImport("virtdisk.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint OpenVirtualDisk(ref StorageType type, string path, uint access, uint flags, nint parameters, out nint handle);
    [LibraryImport("virtdisk.dll")]
    private static partial uint AttachVirtualDisk(nint handle, nint security, uint flags, uint provider, nint parameters, nint overlapped);
    [LibraryImport("virtdisk.dll")]
    private static unsafe partial uint GetVirtualDiskPhysicalPath(nint handle, ref uint size, char* path);
    [LibraryImport("kernel32.dll", EntryPoint = "QueryDosDeviceW", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial uint QueryDosDevice(string name, char* target, uint length);
    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    public static unsafe string FindSetup(string iso)
    {
        var type = new StorageType { Device = 1, Vendor = new Guid("EC984AEC-A0F9-47E9-901F-71415A66345B") };
        Check(OpenVirtualDisk(ref type, iso, 0x000D0000, 0, 0, out nint handle), T("Не удалось открыть ISO"));
        try
        {
            char* buffer = stackalloc char[260];
            uint size = 520;
            // ISO может быть уже подключён: второй такой же дисковод не нужен.
            if (GetVirtualDiskPhysicalPath(handle, ref size, buffer) != 0)
            {
                // Только чтение, диск остаётся подключённым после закрытия программы.
                Check(AttachVirtualDisk(handle, 0, 0x1 | 0x4, 0, 0, 0), T("Не удалось подключить ISO"));
                size = 520;
                Check(GetVirtualDiskPhysicalPath(handle, ref size, buffer), T("ISO подключён, но дисковод не найден"));
            }
            // Путь вида \\.\CDROM1. Path.GetFileName считает его корнем целиком и возвращает пустую строку.
            string path = new(buffer), device = @"\Device\" + path[(path.LastIndexOf('\\') + 1)..];
            for (int attempt = 0; attempt < 50; attempt++, Thread.Sleep(200))
                foreach (DriveInfo d in DriveInfo.GetDrives())
                {
                    if (d.DriveType != DriveType.CDRom || QueryDosDevice(d.Name.TrimEnd('\\'), buffer, 260) == 0) continue;
                    if (new string(buffer).Equals(device, StringComparison.OrdinalIgnoreCase) && File.Exists(d.Name + "setup.exe")) return d.Name + "setup.exe";
                }
            throw new IOException(T("В подключённом ISO не найден setup.exe."));
        }
        finally { CloseHandle(handle); }
    }

    static void Check(uint code, string what)
    {
        if (code != 0) throw new IOException($"{what}: {new Win32Exception((int)code).Message}");
    }
}
