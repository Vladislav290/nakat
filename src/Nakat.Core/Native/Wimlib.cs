using System.Reflection;
using System.Runtime.InteropServices;

namespace Nakat.Core.Native;

/// <summary>Привязка к libwim-15.dll (wimlib 1.14.5, LGPL 2.1+). Берём декомпрессоры и правку boot.wim.</summary>
internal static unsafe partial class Wimlib
{
    const string Dll = "libwim-15";

    public const int ALL_IMAGES = -1;
    public const int OPEN_WRITE_ACCESS = 4;
    public const int EXPORT_BOOT = 1;
    public const int UPDATE_OP_ADD = 0;

    /// <summary>Точный путь к DLL. Нужен, когда библиотека распакована не рядом с программой.</summary>
    public static string? LibraryPath { get; set; }

    static Wimlib()
    {
        NativeLibrary.SetDllImportResolver(typeof(Wimlib).Assembly, static (name, assembly, search) =>
        {
            if (name != Dll) return 0;
            if (LibraryPath is { } explicitPath && File.Exists(explicitPath)) return NativeLibrary.Load(explicitPath);
            string near = Path.Combine(AppContext.BaseDirectory, "libwim-15.dll");
            return File.Exists(near) ? NativeLibrary.Load(near) : NativeLibrary.Load("libwim-15.dll", assembly, search);
        });
    }

    /// <summary>Вложенный union из wimlib.h: op, затем до четырёх полей по 8 байт.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    public struct UpdateCommand
    {
        [FieldOffset(0)] public int Op;
        [FieldOffset(8)] public char* SourceOrPath;
        [FieldOffset(16)] public char* WimTarget;
        [FieldOffset(24)] public char* Config;
        [FieldOffset(32)] public int AddFlags;
    }

    [LibraryImport(Dll, EntryPoint = "wimlib_create_decompressor")]
    public static partial int CreateDecompressor(int type, nuint maxBlockSize, out nint decompressor);

    [LibraryImport(Dll, EntryPoint = "wimlib_decompress")]
    public static partial int Decompress(void* compressed, nuint compressedSize, void* uncompressed, nuint uncompressedSize, nint decompressor);

    [LibraryImport(Dll, EntryPoint = "wimlib_free_decompressor")]
    public static partial void FreeDecompressor(nint decompressor);

    [LibraryImport(Dll, EntryPoint = "wimlib_open_wim", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int OpenWim(string path, int flags, out nint wim);

    [LibraryImport(Dll, EntryPoint = "wimlib_create_new_wim")]
    public static partial int CreateNewWim(int compression, out nint wim);

    [LibraryImport(Dll, EntryPoint = "wimlib_export_image", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int ExportImage(nint source, int sourceImage, nint destination, string? name, string? description, int flags);

    [LibraryImport(Dll, EntryPoint = "wimlib_update_image")]
    public static partial int UpdateImage(nint wim, int image, UpdateCommand* commands, nuint count, int flags);

    [LibraryImport(Dll, EntryPoint = "wimlib_write", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int Write(nint wim, string path, int image, int flags, uint threads);

    [LibraryImport(Dll, EntryPoint = "wimlib_overwrite")]
    public static partial int Overwrite(nint wim, int flags, uint threads);

    [LibraryImport(Dll, EntryPoint = "wimlib_free")]
    public static partial void Free(nint wim);

    [LibraryImport(Dll, EntryPoint = "wimlib_get_error_string")]
    public static partial char* GetErrorString(int code);

    [LibraryImport(Dll, EntryPoint = "wimlib_get_version_string")]
    public static partial char* GetVersionString();

    public static string Version => new(GetVersionString());

    public static void Check(int code, string what)
    {
        if (code != 0) throw new IOException($"{what}: {new string(GetErrorString(code))} (wimlib {code})");
    }
}

/// <summary>Декомпрессор одного потока. Объект не потокобезопасен, у каждого рабочего потока свой.</summary>
internal sealed unsafe class WimDecompressor : IDisposable
{
    nint _handle;

    public WimDecompressor(Wim.WimCompression type, int blockSize)
    {
        Wimlib.Check(Wimlib.CreateDecompressor((int)type, (nuint)blockSize, out _handle), T("Не удалось создать декомпрессор"));
    }

    public void Decompress(byte* source, int sourceSize, byte* target, int targetSize)
    {
        if (sourceSize == targetSize) Buffer.MemoryCopy(source, target, targetSize, sourceSize);
        else if (sourceSize <= 0 || sourceSize > targetSize || Wimlib.Decompress(source, (nuint)sourceSize, target, (nuint)targetSize, _handle) != 0)
            throw new InvalidDataException(Wim.WimFile.DamagedMessage);
    }

    public void Dispose()
    {
        if (_handle != 0) Wimlib.FreeDecompressor(_handle);
        _handle = 0;
    }
}
