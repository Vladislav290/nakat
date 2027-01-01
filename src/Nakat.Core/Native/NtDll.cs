using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Nakat.Core.Native;

internal static unsafe partial class NtDll
{
    [StructLayout(LayoutKind.Sequential)]
    public struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public char* Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ObjectAttributes
    {
        public uint Length;
        public nint RootDirectory;
        public UnicodeString* ObjectName;
        public uint Attributes;
        public void* SecurityDescriptor;
        public void* SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct IoStatusBlock
    {
        public nint Status;
        public nint Information;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FileBasicInformation
    {
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public uint FileAttributes;
        public uint Reserved;
    }

    // Права доступа
    public const uint FILE_READ_DATA = 0x1;
    public const uint FILE_WRITE_DATA = 0x2;
    public const uint FILE_APPEND_DATA = 0x4;
    public const uint FILE_WRITE_EA = 0x10;
    public const uint FILE_TRAVERSE = 0x20;
    public const uint FILE_READ_ATTRIBUTES = 0x80;
    public const uint FILE_WRITE_ATTRIBUTES = 0x100;
    public const uint DELETE = 0x10000;
    public const uint READ_CONTROL = 0x20000;
    public const uint WRITE_DAC = 0x40000;
    public const uint WRITE_OWNER = 0x80000;
    public const uint SYNCHRONIZE = 0x100000;
    public const uint ACCESS_SYSTEM_SECURITY = 0x01000000;

    // Режим создания
    public const uint FILE_OPEN = 1;
    public const uint FILE_CREATE = 2;
    public const uint FILE_OPEN_IF = 3;

    // Опции
    public const uint FILE_DIRECTORY_FILE = 0x1;
    public const uint FILE_SEQUENTIAL_ONLY = 0x4;
    public const uint FILE_NO_INTERMEDIATE_BUFFERING = 0x8;
    public const uint FILE_SYNCHRONOUS_IO_NONALERT = 0x20;
    public const uint FILE_NON_DIRECTORY_FILE = 0x40;
    public const uint FILE_OPEN_FOR_BACKUP_INTENT = 0x4000;
    public const uint FILE_OPEN_REPARSE_POINT = 0x00200000;

    public const uint OBJ_CASE_INSENSITIVE = 0x40;

    // Классы информации
    public const int FileBasicInformationClass = 4;
    public const int FileLinkInformation = 11;
    public const int FileDispositionInformation = 13;
    public const int FileEndOfFileInformation = 20;
    public const int FileShortNameInformation = 40;

    // Коды состояния
    public const int STATUS_SUCCESS = 0;
    public const int STATUS_OBJECT_NAME_COLLISION = unchecked((int)0xC0000035);
    public const int STATUS_SHORT_NAMES_NOT_ENABLED_ON_VOLUME = unchecked((int)0xC000019F);
    public const int STATUS_ACCESS_DENIED = unchecked((int)0xC0000022);
    public const int STATUS_PRIVILEGE_NOT_HELD = unchecked((int)0xC0000061);

    // Части дескриптора безопасности
    public const uint OWNER = 1, GROUP = 2, DACL = 4, SACL = 8, LABEL = 0x10, ATTRIBUTE = 0x20, SCOPE = 0x40;

    [LibraryImport("ntdll.dll")]
    public static partial int NtCreateFile(out nint handle, uint access, ObjectAttributes* attributes, out IoStatusBlock status, long* allocationSize, uint fileAttributes, uint share, uint disposition, uint options, void* ea, uint eaLength);

    [LibraryImport("ntdll.dll")]
    public static partial int NtWriteFile(nint handle, nint ev, nint apc, nint apcContext, out IoStatusBlock status, void* buffer, uint length, long* offset, uint* key);

    [LibraryImport("ntdll.dll")]
    public static partial int NtSetInformationFile(nint handle, out IoStatusBlock status, void* info, uint length, int infoClass);

    [LibraryImport("ntdll.dll")]
    public static partial int NtQueryInformationFile(nint handle, out IoStatusBlock status, void* info, uint length, int infoClass);

    [LibraryImport("ntdll.dll")]
    public static partial int NtQueryDirectoryFile(nint handle, nint ev, nint apc, nint apcContext, out IoStatusBlock status, void* buffer, uint length, int infoClass, byte single, void* pattern, byte restart);

    [LibraryImport("ntdll.dll")]
    public static partial int NtSetSecurityObject(nint handle, uint information, void* descriptor);

    [LibraryImport("ntdll.dll")]
    public static partial int NtSetEaFile(nint handle, out IoStatusBlock status, void* buffer, uint length);

    [LibraryImport("ntdll.dll")]
    public static partial int NtFsControlFile(nint handle, nint ev, nint apc, nint apcContext, out IoStatusBlock status, uint code, void* inBuffer, uint inLength, void* outBuffer, uint outLength);

    [LibraryImport("ntdll.dll")]
    public static partial int NtClose(nint handle);

    [LibraryImport("ntdll.dll")]
    public static partial uint RtlNtStatusToDosError(int status);

    public static Win32Exception Error(int status, string what)
    {
        int win32 = (int)RtlNtStatusToDosError(status);
        return new Win32Exception(win32, $"{what}: {new Win32Exception(win32).Message} (NTSTATUS 0x{status:X8})");
    }

    /// <summary>Создать или открыть объект относительно открытой папки: быстрее разбора полного пути.</summary>
    public static int Create(nint parent, ReadOnlySpan<char> name, uint access, uint attributes, uint share, uint disposition, uint options, long allocation, out nint handle)
    {
        fixed (char* p = name)
        {
            var us = new UnicodeString { Length = (ushort)(name.Length * 2), MaximumLength = (ushort)(name.Length * 2), Buffer = p };
            var oa = new ObjectAttributes
            {
                Length = (uint)sizeof(ObjectAttributes),
                RootDirectory = parent,
                ObjectName = &us,
                Attributes = OBJ_CASE_INSENSITIVE,
            };
            long alloc = allocation;
            return NtCreateFile(out handle, access, &oa, out _, allocation > 0 ? &alloc : null, attributes, share, disposition, options, null, 0);
        }
    }
}
