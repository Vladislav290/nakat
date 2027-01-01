using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Nakat.Core.Native;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Nakat.Tests;

internal static unsafe partial class Program
{
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileValidData(SafeFileHandle file, long length);

    /// <summary>
    /// Виртуальный диск фиксированного размера без долгого заполнения нулями.
    /// Динамический VHDX на ходу расширяется и добавляет паузы, которых у настоящего диска нет.
    /// </summary>
    static int MakeVhd(string path, long size)
    {
        Privileges.EnableAll();
        using (var f = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            f.SetLength(size + 512);
            if (!SetFileValidData(f.SafeFileHandle, size + 512)) throw Kernel32.LastError("SetFileValidData");
            // Начало и конец обнуляем, чтобы старые данные не приняли за разметку диска.
            var zero = new byte[16 << 20];
            f.Position = 0; f.Write(zero);
            f.Position = size - zero.Length; f.Write(zero);

            var b = new byte[512];
            "conectix"u8.CopyTo(b);
            WriteUInt32BigEndian(b.AsSpan(8), 2);
            WriteUInt32BigEndian(b.AsSpan(12), 0x00010000);
            WriteUInt64BigEndian(b.AsSpan(16), ulong.MaxValue);
            WriteUInt32BigEndian(b.AsSpan(24), (uint)(DateTime.UtcNow - new DateTime(2000, 1, 1)).TotalSeconds);
            "nkt "u8.CopyTo(b.AsSpan(28));
            WriteUInt32BigEndian(b.AsSpan(32), 0x000A0000);
            "Wi2k"u8.CopyTo(b.AsSpan(36));
            WriteInt64BigEndian(b.AsSpan(40), size);
            WriteInt64BigEndian(b.AsSpan(48), size);
            WriteUInt16BigEndian(b.AsSpan(56), 65535);
            b[58] = 16; b[59] = 255;
            WriteUInt32BigEndian(b.AsSpan(60), 2);
            Guid.NewGuid().TryWriteBytes(b.AsSpan(68));
            uint sum = 0;
            foreach (byte x in b) sum += x;
            WriteUInt32BigEndian(b.AsSpan(64), ~sum);
            f.Position = size;
            f.Write(b);
        }
        Console.WriteLine($"{path}: {size >> 30} ГБ");
        return 0;
    }
}
