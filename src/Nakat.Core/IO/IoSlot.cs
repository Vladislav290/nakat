using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Nakat.Core.Native;

namespace Nakat.Core.IO;

/// <summary>Буфер с собственной асинхронной операцией. Несколько таких держат очередь диска непустой.</summary>
internal sealed unsafe class IoSlot : IDisposable
{
    readonly NativeOverlapped* _overlapped;
    readonly nint _event;
    bool _pending;

    public IoSlot(int capacity)
    {
        Capacity = capacity;
        Buffer = (byte*)Kernel32.VirtualAlloc(null, (nuint)capacity, Kernel32.MEM_COMMIT_RESERVE, Kernel32.PAGE_READWRITE);
        if (Buffer == null) throw new OutOfMemoryException();
        _overlapped = (NativeOverlapped*)NativeMemory.AllocZeroed((nuint)sizeof(NativeOverlapped));
        _event = Kernel32.CreateEvent(0, true, false, 0);
        if (_event == 0) throw Kernel32.LastError("CreateEvent");
    }

    public byte* Buffer { get; }
    public int Capacity { get; }
    public long Offset { get; set; }
    public int Length { get; set; }
    public int Index { get; set; }
    public Span<byte> Data => new(Buffer, Length);

    /// <summary>Буфер свободен и его можно заполнять.</summary>
    public readonly SemaphoreSlim Free = new(1);
    /// <summary>Буфер заполнен и готов к записи.</summary>
    public readonly SemaphoreSlim Ready = new(0);

    public void Start(SafeFileHandle handle, bool write)
    {
        *_overlapped = default;
        _overlapped->OffsetLow = (int)Offset;
        _overlapped->OffsetHigh = (int)(Offset >> 32);
        _overlapped->EventHandle = _event;
        bool ok = write
            ? Kernel32.WriteFile(handle, Buffer, (uint)Length, null, _overlapped)
            : Kernel32.ReadFile(handle, Buffer, (uint)Length, null, _overlapped);
        if (!ok && Marshal.GetLastPInvokeError() is not Kernel32.ERROR_IO_PENDING) { _pending = false; throw Failure(write); }
        _pending = true;
    }

    public void Complete(SafeFileHandle handle, bool write)
    {
        if (!_pending) return;
        bool ok = Kernel32.GetOverlappedResult(handle, _overlapped, out uint done, true);
        _pending = false;
        if (!ok) throw Failure(write);
        if (done != Length) throw new IOException(F($"{Describe(write)}: обработано {done} из {Length} байт."));
    }

    /// <summary>Дождаться операции, даже если она уже не нужна: пока она идёт, память трогать нельзя.</summary>
    public void Abandon(SafeFileHandle handle)
    {
        if (!_pending) return;
        Kernel32.CancelIoEx(handle, _overlapped);
        Kernel32.GetOverlappedResult(handle, _overlapped, out _, true);
        _pending = false;
    }

    /// <summary>Вынутую или потерявшую связь флешку Windows называет «несуществующим устройством». Объясняем, что делать.</summary>
    Exception Failure(bool write) => Marshal.GetLastPInvokeError() is 21 or 55 or 433 or 1167 or 1617
        ? new IOException(T("Диск отключился во время работы. Подключите его в другой разъём, лучше прямо в компьютер, и начните заново. Если повторится, неисправен сам диск или разъём."))
        : Kernel32.LastError(Describe(write));

    string Describe(bool write) => F($"Ошибка {(write ? T("записи") : T("чтения"))} на отметке {Offset / 1048576.0:F0} МБ");

    public void Dispose()
    {
        if (_pending) throw new InvalidOperationException(T("Буфер освобождён во время операции."));
        Kernel32.CloseHandle(_event);
        NativeMemory.Free(_overlapped);
        Kernel32.VirtualFree(Buffer, 0, Kernel32.MEM_RELEASE);
        Free.Dispose();
        Ready.Dispose();
    }
}
