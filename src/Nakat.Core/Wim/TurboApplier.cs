using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Nakat.Core.Native;

namespace Nakat.Core.Wim;

public sealed record ApplyProgress(string Stage, long BytesDone, long BytesTotal, long FilesDone, long FilesTotal);

public sealed record ApplyResult(long Files, long Directories, long HardLinks, long Bytes, TimeSpan Elapsed, IReadOnlyList<string> Warnings);

public sealed class ApplyOptions
{
    /// <summary>Рабочих потоков. По умолчанию по одному на каждый логический процессор.</summary>
    public int Workers { get; init; } = Environment.ProcessorCount;
    /// <summary>Сверять SHA-1 каждого файла с образом.</summary>
    public bool Verify { get; init; } = true;
    /// <summary>Записывать короткие имена 8.3 папкам верхних уровней.</summary>
    public bool ShortNames { get; init; } = true;
}

/// <summary>
/// Параллельная установка образа Windows.
/// DISM и wimlib распаковывают образ одним потоком и открывают каждый файл по несколько раз.
/// Здесь один поток читает образ строго подряд, а все ядра одновременно распаковывают,
/// сверяют SHA-1 и создают файлы. Каждый файл открывается один раз: данные, права, ссылки и даты
/// пишутся через один дескриптор.
/// </summary>
public sealed unsafe class TurboApplier
{
    const long LargeBlob = 4 << 20;       // крупнее — распаковываем частями на нескольких ядрах
    const int PieceSize = 2 << 20;
    const int BatchSize = 8 << 20;        // одно чтение из образа
    const int JobSize = 1 << 20;          // сколько сжатых мелких файлов в одном задании
    const long MaxGap = 512 << 10;        // ненужные данные короче этого проще прочитать, чем пропускать
    const int ReadAhead = 4;
    const int Sector = 4096;
    /// <summary>Файлы крупнее пишем мимо кэша Windows: иначе отложенный сброс забивает очередь диска и тормозит создание остальных файлов.</summary>
    const long DirectThreshold = 1 << 20;

    const uint FileAccess = NtDll.FILE_WRITE_DATA | NtDll.FILE_WRITE_EA | NtDll.FILE_READ_ATTRIBUTES |
        NtDll.FILE_WRITE_ATTRIBUTES | NtDll.DELETE | NtDll.READ_CONTROL | NtDll.WRITE_DAC | NtDll.WRITE_OWNER | NtDll.ACCESS_SYSTEM_SECURITY | NtDll.SYNCHRONIZE;
    const uint DirectoryAccess = NtDll.DELETE | NtDll.FILE_READ_DATA | NtDll.FILE_WRITE_DATA | NtDll.FILE_APPEND_DATA | NtDll.FILE_TRAVERSE | NtDll.FILE_WRITE_EA |
        NtDll.FILE_READ_ATTRIBUTES | NtDll.FILE_WRITE_ATTRIBUTES | NtDll.READ_CONTROL | NtDll.WRITE_DAC | NtDll.WRITE_OWNER | NtDll.ACCESS_SYSTEM_SECURITY | NtDll.SYNCHRONIZE;
    const uint FileOptions = NtDll.FILE_NON_DIRECTORY_FILE | NtDll.FILE_OPEN_FOR_BACKUP_INTENT | NtDll.FILE_SYNCHRONOUS_IO_NONALERT;
    const uint DirectoryOptions = NtDll.FILE_DIRECTORY_FILE | NtDll.FILE_OPEN_FOR_BACKUP_INTENT | NtDll.FILE_SYNCHRONOUS_IO_NONALERT;

    const uint FSCTL_SET_COMPRESSION = 0x0009C040;
    const uint FSCTL_SET_REPARSE_POINT = 0x000900A4;
    const uint FSCTL_SET_PERSISTENT_VOLUME_STATE = 0x00090238;
    const uint UnsettableAttributes = 0x10 | 0x200 | 0x400 | 0x800 | 0x4000 | 0x8000;

    readonly WimFile _wim;
    readonly WimMetadata _meta;
    readonly string _target;
    readonly ApplyOptions _options;
    readonly ConcurrentQueue<string> _warnings = new();
    int _warningCount;

    long _bytesDone, _bytesTotal, _filesDone, _filesTotal, _links;
    volatile string _stage = T("Подготовка");

    /// <param name="target">Корень тома («W:\» или «\\?\Volume{…}\») либо папка.</param>
    public TurboApplier(WimFile wim, int imageIndex, string target, ApplyOptions? options = null)
    {
        _wim = wim;
        _options = options ?? new ApplyOptions();
        _target = target;
        _meta = wim.LoadMetadata(imageIndex);
    }

    public WimMetadata Metadata => _meta;

    /// <summary>Сколько места займут данные без учёта служебных структур NTFS.</summary>
    public long DataBytes
    {
        get
        {
            var sizes = _wim.Blobs.DistinctBy(b => b.Hash).ToDictionary(b => b.Hash, b => b.Size);
            long sum = 0;
            foreach (WimInode i in _meta.Inodes)
                foreach (WimStream s in i.Streams)
                    if (sizes.TryGetValue(s.Hash, out long size)) sum += (size + 4095) & ~4095L;
            return sum;
        }
    }

    public ApplyProgress Snapshot() => new(_stage, Interlocked.Read(ref _bytesDone), _bytesTotal, Interlocked.Read(ref _filesDone), _filesTotal);

    // ---------------------------------------------------------------- План

    sealed class BlobWork
    {
        public required WimBlob Blob;
        public readonly List<WimInode> Targets = new(1);
        // Только для больших файлов
        public long[]? ChunkOffsets;
        public int PieceCount;
        public int NextPiece;
        public bool Committing;
        public bool Direct;
        public Dictionary<int, Piece>? Pending;
        public IncrementalHash? Hash;
        public nint[]? Handles;
        public long Written;
    }

    /// <summary>Распакованный фрагмент, который ждёт своей очереди на запись.</summary>
    readonly record struct Piece(NativeBuffer Buffer, int Offset, int Length);

    sealed class Job
    {
        public long Offset;
        public int Length;
        // Мелкие файлы целиком
        public List<BlobWork>? Whole;
        // Часть большого файла
        public BlobWork? Large;
        public int PieceIndex, FirstChunk, ChunkCount;
        // Кусок ESD
        public SolidResource? Solid;
        public int SolidChunk;
        public List<(BlobWork Work, int PieceIndex, int Offset, int Length)>? Slices;
        // Во время работы
        public SharedBuffer Input = null!;
        public int InputOffset;
        public NativeBuffer? Output;
    }

    sealed class Batch
    {
        public long Offset;
        public int Length;
        public readonly List<Job> Jobs = [];
    }

    List<Batch> BuildPlan(out List<WimInode> empty, out List<WimInode> special)
    {
        var blobs = new Dictionary<Sha1Key, WimBlob>(_wim.Blobs.Count);
        foreach (WimBlob b in _wim.Blobs) blobs.TryAdd(b.Hash, b);
        var work = new Dictionary<Sha1Key, BlobWork>(_wim.Blobs.Count);
        empty = [];
        special = [];
        foreach (WimInode inode in _meta.Inodes)
        {
            if (inode.IsDirectory)
            {
                if (inode.Streams.Length > 0) special.Add(inode);
                continue;
            }
            _filesTotal += inode.Links.Count;
            if (inode.Streams.Length == 0) { empty.Add(inode); continue; }
            foreach (WimStream s in inode.Streams)
                if (!s.Hash.IsZero && !blobs.ContainsKey(s.Hash))
                    throw new InvalidDataException(F($"В образе нет данных файла «{inode.Links[0].FullPath}»."));
            if (inode.Streams.Length > 1 || inode.Streams[0].Name.Length > 0 || inode.IsReparse) { special.Add(inode); continue; }
            Sha1Key key = inode.Streams[0].Hash;
            if (blobs[key].Size == 0) { empty.Add(inode); continue; }
            if (!work.TryGetValue(key, out BlobWork? w)) work[key] = w = new BlobWork { Blob = blobs[key] };
            w.Targets.Add(inode);
            _bytesTotal += w.Blob.Size;
        }

        var jobs = new List<Job>();
        PlanPlain([.. work.Values.Where(w => w.Blob.Solid is null).OrderBy(w => w.Blob.Offset)], jobs);
        PlanSolid([.. work.Values.Where(w => w.Blob.Solid is not null)], jobs);
        return GroupIntoBatches(jobs);
    }

    void PlanPlain(List<BlobWork> works, List<Job> jobs)
    {
        Job? small = null;
        foreach (BlobWork w in works)
        {
            WimBlob b = w.Blob;
            if (b.Size > LargeBlob)
            {
                small = null;
                PlanLarge(w, jobs);
                continue;
            }
            if (small is not null && (b.Offset + b.SizeInWim - small.Offset > JobSize || b.Offset - (small.Offset + small.Length) > MaxGap)) small = null;
            if (small is null) jobs.Add(small = new Job { Offset = b.Offset, Whole = [] });
            small.Whole!.Add(w);
            small.Length = (int)(b.Offset + b.SizeInWim - small.Offset);
        }
    }

    void PlanLarge(BlobWork w, List<Job> jobs)
    {
        WimBlob b = w.Blob;
        int chunk = b.IsCompressed ? _wim.ChunkSize : PieceSize;
        int chunks = (int)((b.Size + chunk - 1) / chunk);
        if (b.IsCompressed)
        {
            var table = new byte[WimFile.ChunkTableSize(b.Size, chunk)];
            _wim.Source.Read(b.Offset, table);
            w.ChunkOffsets = WimFile.ParseChunkTable(table, b.Offset, b.SizeInWim, b.Size, chunk);
        }
        else
        {
            w.ChunkOffsets = new long[chunks + 1];
            for (int i = 0; i <= chunks; i++) w.ChunkOffsets[i] = b.Offset + Math.Min((long)i * chunk, b.Size);
        }
        int perPiece = Math.Max(1, PieceSize / chunk);
        w.PieceCount = (chunks + perPiece - 1) / perPiece;
        w.Pending = [];
        for (int p = 0; p < w.PieceCount; p++)
        {
            int first = p * perPiece, count = Math.Min(perPiece, chunks - first);
            jobs.Add(new Job
            {
                Offset = w.ChunkOffsets[first],
                Length = (int)(w.ChunkOffsets[first + count] - w.ChunkOffsets[first]),
                Large = w, PieceIndex = p, FirstChunk = first, ChunkCount = count,
            });
        }
    }

    static void PlanSolid(List<BlobWork> works, List<Job> jobs)
    {
        foreach (var group in works.GroupBy(w => w.Blob.Solid!).OrderBy(g => g.Key.Offset))
        {
            SolidResource s = group.Key;
            var byChunk = new SortedDictionary<int, Job>();
            foreach (BlobWork w in group.OrderBy(w => w.Blob.Offset))
            {
                long start = w.Blob.Offset, end = start + w.Blob.Size;
                int first = (int)(start / s.ChunkSize), last = (int)((end - 1) / s.ChunkSize);
                w.PieceCount = last - first + 1;
                if (w.PieceCount > 1) w.Pending = [];
                for (int c = first; c <= last; c++)
                {
                    if (!byChunk.TryGetValue(c, out Job? job))
                        byChunk[c] = job = new Job
                        {
                            Offset = s.ChunkOffsets[c], Length = (int)(s.ChunkOffsets[c + 1] - s.ChunkOffsets[c]),
                            Solid = s, SolidChunk = c, Slices = [],
                        };
                    long chunkStart = (long)c * s.ChunkSize;
                    long from = Math.Max(start, chunkStart), to = Math.Min(end, chunkStart + s.ChunkSize);
                    job.Slices!.Add((w, c - first, (int)(from - chunkStart), (int)(to - from)));
                }
            }
            jobs.AddRange(byChunk.Values);
        }
    }

    static List<Batch> GroupIntoBatches(List<Job> jobs)
    {
        var batches = new List<Batch>();
        Batch? current = null;
        foreach (Job j in jobs)
        {
            if (current is not null)
            {
                long end = current.Offset + current.Length;
                if (j.Offset < end || j.Offset - end > MaxGap || j.Offset + j.Length - current.Offset > BatchSize) current = null;
            }
            if (current is null) batches.Add(current = new Batch { Offset = j.Offset });
            j.InputOffset = (int)(j.Offset - current.Offset);
            current.Length = j.InputOffset + j.Length;
            current.Jobs.Add(j);
        }
        return batches;
    }

    // ---------------------------------------------------------------- Выполнение

    public ApplyResult Run(CancellationToken ct = default)
    {
        // Параллельные циклы оборачивают ошибку в AggregateException, человеку нужна исходная.
        try { return RunCore(ct); }
        catch (AggregateException e)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(e.GetBaseException());
            throw;
        }
    }

    ApplyResult RunCore(CancellationToken ct)
    {
        Privileges.EnableAll();
        var sw = Stopwatch.StartNew();
        _stage = T("Разбор образа");
        List<Batch> batches = BuildPlan(out List<WimInode> empty, out List<WimInode> special);
        var directories = new List<WimDentry>();
        bool namesPaused = false;
        try
        {
            _stage = T("Создание папок");
            // Автоматические имена 8.3 на время распаковки выключаем: NTFS придумывала бы их для каждого из 200 тысяч объектов.
            namesPaused = _options.ShortNames && SetShortNameGeneration(false);
            CreateDirectories(directories, ct);
            _stage = T("Распаковка Windows");
            var parallel = new ParallelOptions { MaxDegreeOfParallelism = _options.Workers, CancellationToken = ct };
            Parallel.ForEach(empty, parallel, inode => Finish(CreateFile(inode, 0), inode));
            ExtractAll(batches, ct);
            foreach (WimInode inode in special) ApplySpecial(inode);

            _stage = T("Права и даты папок");
            Parallel.ForEach(directories, parallel, FinishDirectory);
        }
        finally
        {
            foreach (WimDentry d in directories)
            {
                if (d.Handle != 0) NtDll.NtClose(d.Handle);
                d.Handle = 0;
            }
            if (namesPaused) SetShortNameGeneration(true);
        }
        if (_options.ShortNames) SetTopShortNames();
        _stage = T("Сброс кэша на диск");
        FlushVolume();
        return new ApplyResult(_filesTotal, directories.Count, _links, _bytesTotal, sw.Elapsed, [.. _warnings]);
    }

    void CreateDirectories(List<WimDentry> all, CancellationToken ct)
    {
        int status = NtDll.Create(0, NtRoot, DirectoryAccess, 0x80, 7, NtDll.FILE_OPEN_IF, DirectoryOptions, 0, out nint root);
        if (status != 0) throw NtDll.Error(status, F($"Не удалось открыть целевой том {_target}"));
        _meta.Root.Handle = root;
        all.Add(_meta.Root);

        var level = new List<WimDentry> { _meta.Root };
        while (level.Count > 0)
        {
            var next = new ConcurrentBag<List<WimDentry>>();
            Parallel.ForEach(level, new ParallelOptions { MaxDegreeOfParallelism = _options.Workers, CancellationToken = ct }, parent =>
            {
                List<WimDentry>? created = null;
                foreach (WimDentry d in parent.Children ?? [])
                {
                    if (!d.Inode.IsDirectory) continue;
                    d.Handle = CreateDirectory(d);
                    (created ??= []).Add(d);
                }
                if (created is not null) next.Add(created);
            });
            level = [.. next.SelectMany(l => l)];
            all.AddRange(level);
        }
    }

    /// <summary>
    /// Создать папку или открыть уже существующую. По ссылкам не проходим никогда: в установленной Windows
    /// есть «Users\All Users» → C:\ProgramData, и переход по ней изменил бы права папки на другом диске.
    /// </summary>
    static nint CreateDirectory(WimDentry d)
    {
        const uint options = DirectoryOptions | NtDll.FILE_OPEN_REPARSE_POINT;
        for (int attempt = 0; ; attempt++)
        {
            int status = NtDll.Create(d.Parent!.Handle, d.Name, DirectoryAccess, 0x80, 7, NtDll.FILE_OPEN_IF, options, 0, out nint h);
            if (status != 0) throw NtDll.Error(status, F($"Не удалось создать папку «{d.FullPath}»"));
            NtDll.FileBasicInformation info;
            status = NtDll.NtQueryInformationFile(h, out _, &info, 40, NtDll.FileBasicInformationClass);
            if (status == 0 && (info.FileAttributes & 0x400) == 0) return h;
            NtDll.NtClose(h);
            if (status != 0 || attempt > 0) throw new IOException(F($"На месте папки «{d.FullPath}» стоит ссылка, заменить её не удалось."));
            // Убираем саму ссылку, не трогая то, на что она указывает, и создаём обычную папку.
            RemoveExisting(d, directory: true);
        }
    }

    void ExtractAll(List<Batch> batches, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        CancellationToken token = stop.Token;
        int workers = Math.Max(1, _options.Workers);
        bool solid = batches.Any(b => b.Jobs.Any(j => j.Solid is not null));
        int outputSize = Math.Max(PieceSize, _wim.ChunkSize);
        if (solid) outputSize = Math.Max(outputSize, batches.SelectMany(b => b.Jobs).Where(j => j.Solid is not null).Max(j => j.Solid!.ChunkSize));
        if (solid)
        {
            // Кусок ESD обычно 64 МБ: не занимаем распаковкой больше трети памяти.
            long budget = Math.Max(256L << 20, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 3);
            workers = (int)Math.Clamp(budget / (outputSize * 2L) - 2, 1, workers);
        }
        using var outputs = new BufferPool(solid ? workers + 2 : workers * 2 + 2);
        using var inputs = new BufferPool(ReadAhead + workers + 2);
        using var queue = new BlockingCollection<Job>(workers * 8);
        Exception? failure = null;
        void Fail(Exception e)
        {
            if (e is OperationCanceledException && token.IsCancellationRequested) return;
            Interlocked.CompareExchange(ref failure, e, null);
            stop.Cancel();
        }

        var threads = new Thread[workers];
        for (int i = 0; i < workers; i++)
        {
            threads[i] = new Thread(() =>
            {
                try { WorkerLoop(queue, token); }
                catch (Exception e) { Fail(e); }
            }) { IsBackground = true, Name = F($"Накат {i + 1}") };
            threads[i].Start();
        }

        var reads = new Queue<(Batch Batch, SharedBuffer Buffer, Task Task)>();
        try
        {
            int next = 0;
            while (next < batches.Count || reads.Count > 0)
            {
                while (next < batches.Count && reads.Count < ReadAhead)
                {
                    Batch batch = batches[next++];
                    var shared = new SharedBuffer(inputs.Rent(batch.Length, token), batch.Jobs.Count);
                    reads.Enqueue((batch, shared, Task.Run(() => _wim.Source.Read(batch.Offset, shared.Buffer.Span(0, batch.Length)), token)));
                }
                var (ready, buffer, task) = reads.Dequeue();
                task.GetAwaiter().GetResult();
                foreach (Job job in ready.Jobs)
                {
                    job.Input = buffer;
                    // Буфер под результат выдаём строго по порядку: иначе поздние части заняли бы всё и заблокировали раннюю.
                    if (job.Large is not null || job.Solid is not null) job.Output = outputs.Rent(outputSize, token);
                    queue.Add(job, token);
                }
            }
        }
        catch (Exception e) { Fail(e); }
        finally { queue.CompleteAdding(); }

        // Начатые чтения ещё пишут в буферы: освобождать память можно только после них.
        foreach (var read in reads)
        {
            try { read.Task.Wait(CancellationToken.None); }
            catch (AggregateException) { }
        }
        foreach (Thread t in threads) t.Join();
        foreach (Batch b in batches)
            foreach (Job j in b.Jobs)
            {
                CloseHandles(j.Large);
                foreach (var slice in j.Slices ?? []) CloseHandles(slice.Work);
            }
        ct.ThrowIfCancellationRequested();
        if (failure is not null) throw failure is IOException or InvalidDataException or System.ComponentModel.Win32Exception ? failure : new IOException(failure.Message, failure);

        static void CloseHandles(BlobWork? w)
        {
            if (w?.Handles is null) return;
            foreach (nint h in w.Handles) if (h != 0) NtDll.NtClose(h);
            w.Handles = null;
            w.Hash?.Dispose();
        }
    }

    void WorkerLoop(BlockingCollection<Job> queue, CancellationToken ct)
    {
        WimDecompressor? plain = _wim.Compression == WimCompression.None ? null : new WimDecompressor(_wim.Compression, _wim.ChunkSize);
        WimDecompressor? solid = null;
        byte* scratch = (byte*)NativeMemory.AlignedAlloc((nuint)LargeBlob, 4096);
        try
        {
            foreach (Job job in queue.GetConsumingEnumerable(ct))
            {
                byte* input = job.Input.Buffer.Pointer + job.InputOffset;
                if (job.Whole is not null)
                {
                    foreach (BlobWork w in job.Whole)
                    {
                        byte* src = input + (w.Blob.Offset - job.Offset);
                        byte* data = src;
                        if (w.Blob.IsCompressed)
                        {
                            DecompressWhole(w.Blob, src, scratch, plain!);
                            data = scratch;
                        }
                        WriteWhole(w, data, (int)w.Blob.Size, aligned: data == scratch);
                    }
                }
                else if (job.Large is { } large)
                {
                    int produced = 0;
                    long[] offsets = large.ChunkOffsets!;
                    int chunk = large.Blob.IsCompressed ? _wim.ChunkSize : PieceSize;
                    for (int c = job.FirstChunk; c < job.FirstChunk + job.ChunkCount; c++)
                    {
                        int packed = (int)(offsets[c + 1] - offsets[c]);
                        int size = (int)Math.Min(chunk, large.Blob.Size - (long)c * chunk);
                        byte* from = input + (offsets[c] - job.Offset);
                        if (large.Blob.IsCompressed) plain!.Decompress(from, packed, job.Output!.Pointer + produced, size);
                        else Buffer.MemoryCopy(from, job.Output!.Pointer + produced, size, size);
                        produced += size;
                    }
                    Commit(large, job.PieceIndex, new Piece(job.Output!, 0, produced));
                }
                else
                {
                    SolidResource s = job.Solid!;
                    int size = s.ChunkLength(job.SolidChunk);
                    solid ??= new WimDecompressor(s.Compression, s.ChunkSize);
                    NativeBuffer output = job.Output!;
                    output.AddUsers(job.Slices!.Count);
                    solid.Decompress(input, job.Length, output.Pointer, size);
                    foreach (var (work, piece, offset, length) in job.Slices!)
                    {
                        if (work.PieceCount > 1) Commit(work, piece, new Piece(output, offset, length));
                        else
                        {
                            WriteWhole(work, output.Pointer + offset, length, aligned: false);
                            output.Release();
                        }
                    }
                    output.Release();
                }
                job.Input.Release();
            }
        }
        finally
        {
            plain?.Dispose();
            solid?.Dispose();
            NativeMemory.AlignedFree(scratch);
        }
    }

    void DecompressWhole(WimBlob blob, byte* src, byte* dst, WimDecompressor dec)
    {
        int chunk = _wim.ChunkSize, size = (int)blob.Size;
        int chunks = (size + chunk - 1) / chunk;
        uint* table = (uint*)src;
        byte* data = src + (chunks - 1) * 4;
        long dataSize = blob.SizeInWim - (chunks - 1) * 4;
        long start = 0;
        for (int i = 0; i < chunks; i++)
        {
            long end = i + 1 < chunks ? table[i] : dataSize;
            if (end <= start || end > dataSize) throw new InvalidDataException(WimFile.DamagedMessage);
            dec.Decompress(data + start, (int)(end - start), dst + (long)i * chunk, Math.Min(chunk, size - i * chunk));
            start = end;
        }
    }

    void CheckHash(ReadOnlySpan<byte> actual, BlobWork w)
    {
        if (!new Sha1Key(actual).Equals(w.Blob.Hash))
            throw new InvalidDataException(F($"Файл «{w.Targets[0].Links[0].FullPath}» повреждён в образе: контрольная сумма не сошлась. Скачайте ISO заново."));
    }

    /// <param name="aligned">Буфер начинается с границы сектора, и после данных в нём есть место до следующей границы.</param>
    void WriteWhole(BlobWork w, byte* data, int length, bool aligned)
    {
        bool direct = aligned && length >= DirectThreshold;
        if (_options.Verify)
        {
            Span<byte> hash = stackalloc byte[20];
            SHA1.HashData(new ReadOnlySpan<byte>(data, length), hash);
            CheckHash(hash, w);
        }
        foreach (WimInode inode in w.Targets)
        {
            nint h = CreateFile(inode, length, direct);
            try
            {
                if (direct) WriteDirect(h, data, length, 0, inode);
                else Write(h, data, length, 0, inode);
            }
            catch
            {
                // Открытый файл не дал бы откатить установку: папку с ним нельзя переименовать.
                NtDll.NtClose(h);
                throw;
            }
            Finish(h, inode);
            Interlocked.Add(ref _bytesDone, length);
        }
    }

    /// <summary>Части большого файла распаковываются в любом порядке, но пишутся и хешируются строго подряд.</summary>
    void Commit(BlobWork w, int index, Piece piece)
    {
        lock (w)
        {
            w.Pending![index] = piece;
            if (w.Committing) return;
            w.Committing = true;
        }
        while (true)
        {
            Piece current;
            lock (w)
            {
                if (!w.Pending.Remove(w.NextPiece, out current)) { w.Committing = false; return; }
            }
            if (w.Handles is null)
            {
                if (_options.Verify) w.Hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
                w.Handles = new nint[w.Targets.Count];
                w.Direct = w.Blob.Solid is null;
                for (int i = 0; i < w.Handles.Length; i++) w.Handles[i] = CreateFile(w.Targets[i], w.Blob.Size, w.Direct);
            }
            byte* data = current.Buffer.Pointer + current.Offset;
            w.Hash?.AppendData(new ReadOnlySpan<byte>(data, current.Length));
            for (int i = 0; i < w.Handles.Length; i++)
                if (w.Direct) WriteDirect(w.Handles[i], data, current.Length, w.Written, w.Targets[i]);
                else Write(w.Handles[i], data, current.Length, w.Written, w.Targets[i]);
            Interlocked.Add(ref _bytesDone, (long)current.Length * w.Handles.Length);
            w.Written += current.Length;
            current.Buffer.Release();

            if (++w.NextPiece < w.PieceCount) continue;
            if (w.Hash is not null)
            {
                Span<byte> hash = stackalloc byte[20];
                w.Hash.GetHashAndReset(hash);
                CheckHash(hash, w);
                w.Hash.Dispose();
                w.Hash = null;
            }
            for (int i = 0; i < w.Handles.Length; i++)
            {
                nint h = w.Handles[i];
                w.Handles[i] = 0;
                Finish(h, w.Targets[i]);
            }
            return;
        }
    }

    // ---------------------------------------------------------------- Файлы

    nint CreateFile(WimInode inode, long size, bool direct = false)
    {
        WimDentry d = inode.Links[0];
        // Совсем маленькие файлы NTFS хранит прямо в MFT, место под них заранее не занимаем.
        long allocation = size > 700 ? size : 0;
        uint options = direct ? FileOptions | NtDll.FILE_NO_INTERMEDIATE_BUFFERING : FileOptions;
        // Включить сжатие NTFS разрешает, только если файл открыт и на чтение.
        uint access = (inode.Attributes & 0x800) != 0 ? FileAccess | NtDll.FILE_READ_DATA : FileAccess;
        int status;
        nint h;
        // Создание, ссылка и закрытие меняют запись папки. В одной папке делаем их по очереди:
        // столкнувшись со ссылкой, NTFS засыпает на 10 мс, а в System32 и INF таких столкновений тысячи.
        lock (d.Parent!)
        {
            status = NtDll.Create(d.Parent!.Handle, d.Name, access, 0x80, 0, NtDll.FILE_CREATE, options, allocation, out h);
            if (status == NtDll.STATUS_OBJECT_NAME_COLLISION)
            {
                RemoveExisting(d);
                status = NtDll.Create(d.Parent.Handle, d.Name, access, 0x80, 0, NtDll.FILE_CREATE, options, allocation, out h);
            }
        }
        if (status != 0) throw NtDll.Error(status, F($"Не удалось создать файл «{d.FullPath}»"));
        if (inode.Links.Count > 1)
        {
            // Размер и даты задаём раньше ссылок: NTFS копирует их в запись каждой папки именно в момент создания ссылки.
            // Иначе в System32 у тысяч файлов в списке стоял бы нулевой размер.
            if (size > 0)
            {
                long end = size;
                NtDll.NtSetInformationFile(h, out _, &end, 8, NtDll.FileEndOfFileInformation);
            }
            SetBasic(h, inode);
            try { for (int i = 1; i < inode.Links.Count; i++) CreateHardLink(h, inode.Links[i]); }
            catch
            {
                NtDll.NtClose(h);
                throw;
            }
        }
        return h;
    }

    static void RemoveExisting(WimDentry d, bool directory = false)
    {
        int status = NtDll.Create(d.Parent!.Handle, d.Name, NtDll.DELETE | NtDll.FILE_WRITE_ATTRIBUTES | NtDll.SYNCHRONIZE, 0x80, 7, NtDll.FILE_OPEN,
            (directory ? DirectoryOptions : FileOptions) | NtDll.FILE_OPEN_REPARSE_POINT, 0, out nint h);
        if (status != 0) throw NtDll.Error(status, F($"Файл «{d.FullPath}» уже существует и занят"));
        var basic = new NtDll.FileBasicInformation { FileAttributes = 0x80 };
        NtDll.NtSetInformationFile(h, out _, &basic, 40, NtDll.FileBasicInformationClass);
        byte delete = 1;
        status = NtDll.NtSetInformationFile(h, out _, &delete, 1, NtDll.FileDispositionInformation);
        NtDll.NtClose(h);
        if (status != 0) throw NtDll.Error(status, F($"Не удалось заменить файл «{d.FullPath}»"));
    }

    /// <summary>Запись мимо кэша идёт целыми секторами, лишний хвост потом отрезается.</summary>
    static void WriteDirect(nint handle, byte* data, int length, long offset, WimInode inode)
    {
        int rounded = (length + Sector - 1) & ~(Sector - 1);
        new Span<byte>(data + length, rounded - length).Clear();
        Write(handle, data, rounded, offset, inode);
        if (rounded == length) return;
        long end = offset + length;
        int status = NtDll.NtSetInformationFile(handle, out _, &end, 8, NtDll.FileEndOfFileInformation);
        if (status != 0) throw NtDll.Error(status, F($"Не удалось задать размер файла «{inode.Links[0].FullPath}»"));
    }

    static void Write(nint handle, byte* data, int length, long offset, WimInode inode)
    {
        long at = offset;
        int status = NtDll.NtWriteFile(handle, 0, 0, 0, out NtDll.IoStatusBlock io, data, (uint)length, &at, null);
        if (status != 0) throw NtDll.Error(status, F($"Не удалось записать файл «{inode.Links[0].FullPath}»"));
        if (io.Information != length) throw new IOException(F($"Файл «{inode.Links[0].FullPath}» записан не полностью."));
    }

    /// <summary>Расширенные атрибуты, права и даты через тот же дескриптор, затем закрытие.</summary>
    void Finish(nint handle, WimInode inode)
    {
        try
        {
            if (inode.ExtendedAttributes is not null) SetExtendedAttributes(handle, inode);
            if ((inode.Attributes & 0x800) != 0) SetCompression(handle);
            SetSecurity(handle, inode);
            SetBasic(handle, inode);
        }
        finally
        {
            lock (inode.Links[0].Parent!) NtDll.NtClose(handle);
        }
        Interlocked.Add(ref _filesDone, inode.Links.Count);
    }

    /// <summary>
    /// Имена 8.3 из образа для папок верхних уровней: на пути вида C:\PROGRA~1\COMMON~1 ещё ссылаются старые программы.
    /// Остальным объектам они не нужны: на томе, размеченном по инструкции Microsoft, коротких имён нет вообще.
    /// Папке можно сменить имя, только когда внутри ничего не открыто, поэтому это последний шаг.
    /// </summary>
    void SetTopShortNames()
    {
        foreach (WimDentry top in _meta.Root.Children ?? [])
        {
            if (!SetShortName(top)) return;
            if (top.Name.Equals("Windows", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (WimDentry d in top.Children ?? []) if (!SetShortName(d)) return;
        }
    }

    /// <returns>false, если том не принимает короткие имена и продолжать незачем.</returns>
    bool SetShortName(WimDentry d)
    {
        if (!d.Inode.IsDirectory || d.Inode.IsReparse || d.ShortName.Length is 0 or > 12) return true;
        int status = NtDll.Create(0, NtRoot.TrimEnd('\\') + "\\" + d.FullPath, NtDll.DELETE | NtDll.SYNCHRONIZE, 0x80, 7, NtDll.FILE_OPEN, DirectoryOptions | NtDll.FILE_OPEN_REPARSE_POINT, 0, out nint h);
        if (status != 0) return true;
        char* info = stackalloc char[16];
        *(uint*)info = (uint)d.ShortName.Length * 2;
        d.ShortName.AsSpan().CopyTo(new Span<char>(info + 2, 12));
        status = NtDll.NtSetInformationFile(h, out _, info, (uint)(4 + d.ShortName.Length * 2), NtDll.FileShortNameInformation);
        NtDll.NtClose(h);
        return status != NtDll.STATUS_SHORT_NAMES_NOT_ENABLED_ON_VOLUME;
    }

    /// <summary>Разрешить или запретить тому придумывать имена 8.3. Возвращает false, если этим управляет вся система, а не том.</summary>
    bool SetShortNameGeneration(bool enabled)
    {
        nint h = OpenVolume(NtDll.FILE_READ_ATTRIBUTES | NtDll.FILE_WRITE_DATA | NtDll.SYNCHRONIZE);
        if (h == 0) return false;
        // FILE_FS_PERSISTENT_VOLUME_INFORMATION: флаг «имена выключены», маска, версия, резерв.
        uint* state = stackalloc uint[4];
        state[0] = enabled ? 0u : 1u;
        state[1] = 1;
        state[2] = 1;
        state[3] = 0;
        int status = NtDll.NtFsControlFile(h, 0, 0, 0, out _, FSCTL_SET_PERSISTENT_VOLUME_STATE, state, 16, null, 0);
        NtDll.NtClose(h);
        return status == 0;
    }

    string NtRoot => _target.StartsWith(@"\\?\", StringComparison.Ordinal) ? @"\??\" + _target[4..] : @"\??\" + Path.GetFullPath(_target);

    void CreateHardLink(nint handle, WimDentry d)
    {
        int status;
        lock (d.Parent!)
        {
            status = TryLink(handle, d);
            if (status == NtDll.STATUS_OBJECT_NAME_COLLISION)
            {
                RemoveExisting(d);
                status = TryLink(handle, d);
            }
        }
        if (status != 0) throw NtDll.Error(status, F($"Не удалось создать жёсткую ссылку «{d.FullPath}»"));
        Interlocked.Increment(ref _links);
    }

    static int TryLink(nint handle, WimDentry d)
    {
        int bytes = d.Name.Length * 2;
        byte* info = stackalloc byte[24 + bytes];
        new Span<byte>(info, 24).Clear();
        *(nint*)(info + 8) = d.Parent!.Handle;
        *(uint*)(info + 16) = (uint)bytes;
        d.Name.AsSpan().CopyTo(new Span<char>(info + 20, d.Name.Length));
        return NtDll.NtSetInformationFile(handle, out _, info, (uint)(24 + bytes), NtDll.FileLinkInformation);
    }

    void SetSecurity(nint handle, WimInode inode)
    {
        ReadOnlySpan<byte> sd = _meta.Descriptor(inode.SecurityId);
        if (sd.Length < 20) return;
        byte* copy = stackalloc byte[Math.Min(sd.Length, 4096)];
        if (sd.Length > 4096) { Warn(F($"Слишком большой дескриптор прав у «{inode.Links[0].FullPath}»")); return; }
        sd.CopyTo(new Span<byte>(copy, sd.Length));
        // Без «запроса наследования» ядро сбрасывает признак унаследованных прав.
        ushort control = *(ushort*)(copy + 2);
        if ((control & 0x0400) != 0) control |= 0x0100;
        if ((control & 0x0800) != 0) control |= 0x0200;
        *(ushort*)(copy + 2) = control;

        // В образе встречается «SACL есть, но пустой». В установленной Windows такого признака нет, поэтому его не переносим.
        bool hasSacl = (control & 0x0010) != 0 && *(uint*)(copy + 12) != 0;
        uint info = NtDll.OWNER | NtDll.GROUP | NtDll.DACL | (hasSacl ? NtDll.SACL : 0);
        uint marks = hasSacl ? MarksInSacl(sd, (int)*(uint*)(copy + 12)) : 0;
        int status = NtDll.NtSetSecurityObject(handle, info | marks, copy);
        if (status != 0 && marks != 0)
        {
            Warn(F($"Не записана метка целостности «{inode.Links[0].FullPath}»: 0x{status:X8}"));
            status = NtDll.NtSetSecurityObject(handle, info, copy);
        }
        if (status != 0) throw NtDll.Error(status, F($"Не удалось записать права доступа «{inode.Links[0].FullPath}»"));
    }

    /// <summary>
    /// В списке аудита лежат ещё метка целостности, атрибуты и политика доступа. Ядро молча их выбрасывает,
    /// если не попросить о каждой отдельно. Метка нужна, например, корзине: без неё туда не смогут писать программы с пониженными правами.
    /// </summary>
    static uint MarksInSacl(ReadOnlySpan<byte> descriptor, int offset)
    {
        if (offset + 8 > descriptor.Length) return 0;
        ReadOnlySpan<byte> acl = descriptor[offset..];
        uint marks = 0;
        int position = 8;
        for (int left = BinaryPrimitives.ReadUInt16LittleEndian(acl[4..]); left > 0 && position + 4 <= acl.Length; left--)
        {
            marks |= acl[position] switch { 0x11 => NtDll.LABEL, 0x12 => NtDll.ATTRIBUTE, 0x13 => NtDll.SCOPE, _ => 0u };
            int size = BinaryPrimitives.ReadUInt16LittleEndian(acl[(position + 2)..]);
            if (size < 4) break;
            position += size;
        }
        return marks;
    }

    void SetBasic(nint handle, WimInode inode)
    {
        uint attributes = inode.Attributes & ~UnsettableAttributes;
        // NTFS отмечает «архивным» любой записанный файл, поэтому после обычной установки признак есть у всех файлов.
        if (!inode.IsDirectory) attributes |= 0x20;
        var basic = new NtDll.FileBasicInformation
        {
            CreationTime = inode.CreationTime,
            LastAccessTime = inode.LastAccessTime,
            LastWriteTime = inode.LastWriteTime,
            ChangeTime = inode.LastWriteTime,
            FileAttributes = attributes == 0 ? 0x80 : attributes,
        };
        int status = NtDll.NtSetInformationFile(handle, out _, &basic, 40, NtDll.FileBasicInformationClass);
        if (status != 0) Warn(F($"Не записаны даты и атрибуты «{inode.Links[0].FullPath}»: 0x{status:X8}"));
    }

    static void SetCompression(nint handle)
    {
        ushort format = 1;
        NtDll.NtFsControlFile(handle, 0, 0, 0, out _, FSCTL_SET_COMPRESSION, &format, 2, null, 0);
    }

    /// <summary>В WIM запись идёт без смещения следующей, для NTFS собираем FILE_FULL_EA_INFORMATION.</summary>
    void SetExtendedAttributes(nint handle, WimInode inode)
    {
        ReadOnlySpan<byte> src = inode.ExtendedAttributes;
        var output = new byte[src.Length * 2 + 64];
        int pos = 0, last = -1, o = 0;
        while (pos + 4 <= src.Length)
        {
            int valueLength = BinaryPrimitives.ReadUInt16LittleEndian(src[pos..]);
            int nameLength = src[pos + 2];
            byte flags = src[pos + 3];
            int body = nameLength + 1 + valueLength;
            if (nameLength == 0 || pos + 4 + body > src.Length) break;
            ReadOnlySpan<byte> name = src.Slice(pos + 4, nameLength);
            int next = (pos + 4 + body + 3) & ~3;
            // Атрибуты $Kernel.* может ставить только ядро, Windows создаст их сама.
            if (nameLength < 8 || !Ascii.EqualsIgnoreCase(name[..8], "$KERNEL."u8))
            {
                if (last >= 0) BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(last), o - last);
                last = o;
                output[o + 4] = flags;
                output[o + 5] = (byte)nameLength;
                BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(o + 6), (ushort)valueLength);
                src.Slice(pos + 4, body).CopyTo(output.AsSpan(o + 8));
                o = (o + 8 + body + 3) & ~3;
            }
            pos = next;
        }
        if (last < 0) return;
        fixed (byte* p = output)
        {
            int status = NtDll.NtSetEaFile(handle, out _, p, (uint)o);
            if (status != 0) Warn(F($"Не записаны расширенные атрибуты «{inode.Links[0].FullPath}»: 0x{status:X8}"));
        }
    }

    // ---------------------------------------------------------------- Редкие случаи

    /// <summary>Файлы с дополнительными потоками, символьные ссылки и точки соединения. Их в образе единицы.</summary>
    void ApplySpecial(WimInode inode)
    {
        WimDentry d = inode.Links[0];
        bool directory = inode.IsDirectory;
        nint handle = directory ? d.Handle : CreateFile(inode, 0);
        try { WriteStreams(handle, inode); }
        catch
        {
            if (!directory) NtDll.NtClose(handle);
            throw;
        }
        if (!directory) Finish(handle, inode);
    }

    void WriteStreams(nint handle, WimInode inode)
    {
        WimDentry d = inode.Links[0];
        foreach (WimStream s in inode.Streams)
        {
            byte[] data = s.Hash.IsZero ? [] : ReadBlob(s.Hash);
            if (s.Kind == WimStreamKind.Reparse) { SetReparse(handle, inode, data); continue; }
            if (s.Name.Length == 0)
            {
                fixed (byte* p = data) if (data.Length > 0) Write(handle, p, data.Length, 0, inode);
                continue;
            }
            int status = NtDll.Create(d.Parent!.Handle, d.Name + ":" + s.Name, NtDll.FILE_WRITE_DATA | NtDll.SYNCHRONIZE, 0x80, 7, NtDll.FILE_OPEN_IF,
                NtDll.FILE_OPEN_FOR_BACKUP_INTENT | NtDll.FILE_SYNCHRONOUS_IO_NONALERT | NtDll.FILE_OPEN_REPARSE_POINT, 0, out nint stream);
            if (status != 0) { Warn(F($"Не создан поток «{d.FullPath}:{s.Name}»: 0x{status:X8}")); continue; }
            try { fixed (byte* p = data) if (data.Length > 0) Write(stream, p, data.Length, 0, inode); }
            finally { NtDll.NtClose(stream); }
        }
    }

    Dictionary<Sha1Key, WimBlob>? _index;

    byte[] ReadBlob(Sha1Key key)
    {
        _index ??= _wim.Blobs.DistinctBy(b => b.Hash).ToDictionary(b => b.Hash);
        return _wim.ReadBlob(_index[key]);
    }

    void SetReparse(nint handle, WimInode inode, byte[] data)
    {
        // Исправленные при захвате ссылки хранят путь относительно корня образа. Установленная Windows видит себя на C:.
        if (_wim.RpFix && (inode.ReparseFlags & 1) == 0) RetargetToSystemDrive(inode.ReparseTag, data);
        var buffer = new byte[8 + data.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, inode.ReparseTag);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(4), (ushort)data.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(6), inode.ReparseReserved);
        data.CopyTo(buffer, 8);
        fixed (byte* p = buffer)
        {
            int status = NtDll.NtFsControlFile(handle, 0, 0, 0, out _, FSCTL_SET_REPARSE_POINT, p, (uint)buffer.Length, null, 0);
            if (status != 0) Warn(F($"Не создана ссылка «{inode.Links[0].FullPath}»: 0x{status:X8}"));
        }
    }

    static void RetargetToSystemDrive(uint tag, byte[] data)
    {
        int header = tag switch { 0xA000000C => 12, 0xA0000003 => 8, _ => 0 };
        if (header == 0 || data.Length < header) return;
        int substitute = header + BinaryPrimitives.ReadUInt16LittleEndian(data);
        int substituteLength = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(2));
        int print = header + BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(4));
        int printLength = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(6));
        if (substitute + substituteLength > data.Length || print + printLength > data.Length) return;
        Span<char> s = MemoryMarshal.Cast<byte, char>(data.AsSpan(substitute, substituteLength));
        Span<char> v = MemoryMarshal.Cast<byte, char>(data.AsSpan(print, printLength));
        if (s.Length >= 6 && s[..4].SequenceEqual(@"\??\") && s[5] == ':') s[4] = 'C';
        if (v.Length >= 2 && v[1] == ':') v[0] = 'C';
    }

    /// <summary>Том целиком. Возвращает 0, если цель — обычная папка, а не корень тома.</summary>
    nint OpenVolume(uint access)
    {
        string path = _target.TrimEnd('\\');
        string nt;
        if (path.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase)) nt = @"\??\" + path[4..];
        else if (path.Length == 2 && path[1] == ':') nt = @"\??\" + path;
        else return 0;
        return NtDll.Create(0, nt, access, 0x80, 3, NtDll.FILE_OPEN, NtDll.FILE_SYNCHRONOUS_IO_NONALERT, 0, out nint h) == 0 ? h : 0;
    }

    void FlushVolume()
    {
        nint h = OpenVolume(NtDll.FILE_WRITE_DATA | NtDll.SYNCHRONIZE);
        if (h == 0) return;
        using var safe = new Microsoft.Win32.SafeHandles.SafeFileHandle(h, true);
        Kernel32.FlushFileBuffers(safe);
    }

    void FinishDirectory(WimDentry d)
    {
        if (d.Inode.ExtendedAttributes is not null) SetExtendedAttributes(d.Handle, d.Inode);
        if ((d.Inode.Attributes & 0x800) != 0) SetCompression(d.Handle);
        SetSecurity(d.Handle, d.Inode);
        SetBasic(d.Handle, d.Inode);
    }

    void Warn(string text)
    {
        if (Interlocked.Increment(ref _warningCount) <= 200) _warnings.Enqueue(text);
    }

    // ---------------------------------------------------------------- Буферы

    /// <summary>Память вне кучи .NET с подсчётом пользователей.</summary>
    internal sealed class NativeBuffer(BufferPool pool)
    {
        public byte* Pointer { get; private set; }
        public int Capacity { get; private set; }
        int _users;

        public Span<byte> Span(int offset, int length) => new(Pointer + offset, length);

        public void Prepare(int size)
        {
            if (size > Capacity)
            {
                NativeMemory.AlignedFree(Pointer);
                Capacity = (size + 0xFFFF) & ~0xFFFF;
                Pointer = (byte*)NativeMemory.AlignedAlloc((nuint)Capacity, 4096);
            }
            _users = 1;
        }

        public void AddUsers(int count) => Interlocked.Add(ref _users, count);

        public void Release()
        {
            if (Interlocked.Decrement(ref _users) == 0) pool.Return(this);
        }

        public void Free()
        {
            NativeMemory.AlignedFree(Pointer);
            Pointer = null;
            Capacity = 0;
        }
    }

    internal sealed class BufferPool : IDisposable
    {
        readonly ConcurrentBag<NativeBuffer> _free = [];
        readonly List<NativeBuffer> _all = [];
        readonly SemaphoreSlim _slots;

        public BufferPool(int count)
        {
            _slots = new SemaphoreSlim(count);
            for (int i = 0; i < count; i++)
            {
                var b = new NativeBuffer(this);
                _all.Add(b);
                _free.Add(b);
            }
        }

        public NativeBuffer Rent(int size, CancellationToken ct)
        {
            _slots.Wait(ct);
            if (!_free.TryTake(out NativeBuffer? b)) throw new InvalidOperationException(T("Буферы закончились."));
            b.Prepare(size);
            return b;
        }

        public void Return(NativeBuffer b)
        {
            _free.Add(b);
            _slots.Release();
        }

        public void Dispose()
        {
            foreach (NativeBuffer b in _all) b.Free();
            _slots.Dispose();
        }
    }

    /// <summary>Прочитанный блок образа, который разбирают несколько заданий.</summary>
    internal sealed class SharedBuffer(NativeBuffer buffer, int users)
    {
        int _users = users;
        public NativeBuffer Buffer { get; } = buffer;
        public void Release()
        {
            if (Interlocked.Decrement(ref _users) == 0) Buffer.Release();
        }
    }
}
