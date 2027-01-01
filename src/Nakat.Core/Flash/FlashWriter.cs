using System.Diagnostics;
using System.IO.Hashing;
using Microsoft.Win32.SafeHandles;
using Nakat.Core.Disks;
using Nakat.Core.IO;
using Nakat.Core.Native;

namespace Nakat.Core.Flash;

public sealed record FlashProgress(bool Checking, long Done, long Total, double BytesPerSecond);

public sealed record FlashResult(long Bytes, TimeSpan WriteTime, TimeSpan VerifyTime)
{
    public double WriteSpeed => Bytes / Math.Max(0.001, WriteTime.TotalSeconds);
}

/// <summary>
/// Пишет план диска одним последовательным потоком: крупные блоки, мимо кэша Windows,
/// несколько операций в очереди, чтобы накопитель не простаивал между ними.
/// Чтение ISO идёт параллельно на других ядрах.
/// </summary>
public sealed unsafe class FlashWriter
{
    const int BlockSize = 4 << 20;
    const int SlotCount = 16;
    const int QueueDepth = 4;
    const int Retries = 3;

    readonly DiskImagePlan _plan;
    readonly Action<FlashProgress>? _progress;
    readonly List<Extent> _blocks = [];
    readonly ulong[] _hashes;
    readonly Stopwatch _clock = new();
    long _done;
    double _speed;
    long _lastBytes;
    double _lastTime;

    public FlashWriter(DiskImagePlan plan, Action<FlashProgress>? progress = null)
    {
        _plan = plan;
        _progress = progress;
        // Блоки выровнены по 4 МБ от начала диска: так флешка реже переписывает свои страницы.
        foreach (Extent r in plan.WriteRanges)
            for (long pos = r.Offset; pos < r.Offset + r.Length;)
            {
                long end = Math.Min(r.Offset + r.Length, (pos / BlockSize + 1) * BlockSize);
                _blocks.Add(new Extent(pos, end - pos));
                pos = end;
            }
        if (_blocks.Count == 0 || _blocks[0].Offset != 0) throw new InvalidOperationException(T("План диска должен начинаться с нулевого сектора."));
        _hashes = new ulong[_blocks.Count];
    }

    /// <summary>Стереть физический диск и записать на него план.</summary>
    public FlashResult WriteToDisk(DiskInfo disk, bool verify, CancellationToken ct)
    {
        if (_plan.Length != disk.Size) throw new InvalidOperationException(T("План составлен для диска другого размера."));
        DiskService.EnsureWritable(disk.Number);
        List<SafeFileHandle> locks = DiskService.LockVolumes(disk, ct);
        try
        {
            DiskService.DeleteLayout(disk.Number);
            using SafeFileHandle device = DiskService.OpenDisk(disk.Number, Kernel32.GENERIC_READ | Kernel32.GENERIC_WRITE,
                Kernel32.FILE_FLAG_NO_BUFFERING | Kernel32.FILE_FLAG_OVERLAPPED);
            if (device.IsInvalid) throw Kernel32.LastError(T("Не удалось открыть диск для записи"));
            return Write(device, verify, ct);
        }
        finally
        {
            foreach (SafeFileHandle h in locks) h.Dispose();
            DiskService.Rescan(disk.Number);
        }
    }

    /// <summary>Запись в любой открытый дескриптор: диск или файл образа.</summary>
    internal FlashResult Write(SafeFileHandle device, bool verify, CancellationToken ct)
    {
        var slots = new IoSlot[SlotCount];
        for (int i = 0; i < slots.Length; i++) slots[i] = new IoSlot(BlockSize);
        try
        {
            // Таблицу разделов пишем последней: пока её нет, Windows не пытается открыть недописанную флешку.
            Extent first = _blocks[0];
            WriteBlock(device, slots[0], first, zero: true);
            _clock.Restart();
            WriteAll(device, slots, ct);
            Kernel32.FlushFileBuffers(device);
            TimeSpan writeTime = _clock.Elapsed, verifyTime = TimeSpan.Zero;
            if (verify)
            {
                _clock.Restart();
                VerifyAll(device, slots, ct);
                verifyTime = _clock.Elapsed;
            }
            ct.ThrowIfCancellationRequested();
            WriteBlock(device, slots[0], first, zero: false);
            Kernel32.FlushFileBuffers(device);
            if (verify && !ReadBack(device, slots[0], 0)) throw VerifyError(0);
            return new FlashResult(_plan.BytesToWrite, writeTime, verifyTime);
        }
        finally
        {
            foreach (IoSlot s in slots)
            {
                s.Abandon(device);
                s.Dispose();
            }
        }
    }

    void WriteBlock(SafeFileHandle device, IoSlot slot, Extent block, bool zero)
    {
        slot.Offset = block.Offset;
        slot.Length = (int)block.Length;
        if (zero) slot.Data.Clear();
        else
        {
            _plan.Read(block.Offset, slot.Data);
            _hashes[0] = XxHash3.HashToUInt64(slot.Data);
        }
        slot.Start(device, true);
        slot.Complete(device, true);
    }

    void WriteAll(SafeFileHandle device, IoSlot[] slots, CancellationToken ct)
    {
        Begin();
        long total = _plan.BytesToWrite;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        int next = 0; // блок 0 записан отдельно
        Exception? failure = null;
        int producers = Math.Clamp(Environment.ProcessorCount, 2, 4);
        var threads = new Thread[producers];
        for (int t = 0; t < producers; t++)
        {
            threads[t] = new Thread(() =>
            {
                try
                {
                    while (true)
                    {
                        int i = Interlocked.Increment(ref next);
                        if (i >= _blocks.Count) return;
                        IoSlot s = slots[i % slots.Length];
                        s.Free.Wait(stop.Token);
                        s.Index = i;
                        s.Offset = _blocks[i].Offset;
                        s.Length = (int)_blocks[i].Length;
                        _plan.Read(s.Offset, s.Data);
                        _hashes[i] = XxHash3.HashToUInt64(s.Data);
                        s.Ready.Release();
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception e)
                {
                    Interlocked.CompareExchange(ref failure, e, null);
                    stop.Cancel();
                }
            }) { IsBackground = true, Name = F($"Чтение ISO {t + 1}") };
            threads[t].Start();
        }

        var inFlight = new Queue<IoSlot>();
        try
        {
            void Finish()
            {
                IoSlot s = inFlight.Dequeue();
                CompleteWithRetry(device, s);
                Advance(false, s.Length, total);
                s.Free.Release();
            }
            for (int i = 1; i < _blocks.Count; i++)
            {
                IoSlot s = slots[i % slots.Length];
                s.Ready.Wait(stop.Token);
                s.Start(device, true);
                inFlight.Enqueue(s);
                if (inFlight.Count >= QueueDepth) Finish();
            }
            while (inFlight.Count > 0) Finish();
        }
        catch (OperationCanceledException) when (failure is not null) { throw new IOException(F($"Не удалось прочитать ISO: {failure.Message}"), failure); }
        finally
        {
            stop.Cancel();
            foreach (Thread t in threads) t.Join();
            foreach (IoSlot s in inFlight) s.Abandon(device);
        }
    }

    void CompleteWithRetry(SafeFileHandle device, IoSlot s)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { s.Complete(device, true); return; }
            catch (Exception) when (attempt < Retries)
            {
                // Дешёвые флешки и плохие кабели иногда сбоят на одном блоке.
                Thread.Sleep(200 << attempt);
                s.Start(device, true);
            }
        }
    }

    void VerifyAll(SafeFileHandle device, IoSlot[] slots, CancellationToken ct)
    {
        Begin();
        long total = _plan.BytesToWrite;
        var inFlight = new Queue<IoSlot>();
        try
        {
            void Finish()
            {
                IoSlot s = inFlight.Dequeue();
                s.Complete(device, false);
                if (XxHash3.HashToUInt64(s.Data) != _hashes[s.Index] && !ReadBack(device, s, s.Index)) throw VerifyError(s.Index);
                Advance(true, s.Length, total);
            }
            for (int i = 1; i < _blocks.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (inFlight.Count >= QueueDepth) Finish();
                IoSlot s = slots[i % slots.Length];
                s.Index = i;
                s.Offset = _blocks[i].Offset;
                s.Length = (int)_blocks[i].Length;
                s.Start(device, false);
                inFlight.Enqueue(s);
            }
            while (inFlight.Count > 0) Finish();
        }
        finally { foreach (IoSlot s in inFlight) s.Abandon(device); }
    }

    bool ReadBack(SafeFileHandle device, IoSlot s, int index)
    {
        s.Offset = _blocks[index].Offset;
        s.Length = (int)_blocks[index].Length;
        s.Data.Clear();
        s.Start(device, false);
        s.Complete(device, false);
        return XxHash3.HashToUInt64(s.Data) == _hashes[index];
    }

    IOException VerifyError(int index) =>
        new(F($"Проверка не прошла: данные на отметке {_blocks[index].Offset / 1048576.0:F0} МБ прочитались не такими, какими были записаны. Флешка неисправна или её объём подделан."));

    void Begin()
    {
        _done = 0;
        _speed = 0;
        _lastBytes = 0;
        _lastTime = 0;
    }

    void Advance(bool checking, int bytes, long total)
    {
        _done += bytes;
        double now = _clock.Elapsed.TotalSeconds;
        if (now - _lastTime < 0.2 && _done < total) return;
        double current = (_done - _lastBytes) / Math.Max(0.001, now - _lastTime);
        _speed = _speed == 0 ? current : _speed * 0.7 + current * 0.3;
        _lastBytes = _done;
        _lastTime = now;
        _progress?.Invoke(new FlashProgress(checking, _done, total, _speed));
    }
}
