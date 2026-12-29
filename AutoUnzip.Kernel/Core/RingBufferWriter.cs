using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;
namespace AutoUnzip.Kernel;
public sealed record RingBufferStats(
    int BlockCount,
    int BlockSize,
    long TotalBytes,
    int BlockWrites,
    int FileCount,
    long ElapsedMs);
public sealed class RingBufferWriter : IDisposable
{
    public const int DefaultBlockCount = 6;
    public const int DefaultBlockSize = 1024 * 1024; // 1 MiB
    public static long SuccessCount;
    public static long FallbackCount;
    public static RingBufferStats? LastStats;
    private sealed class Block
    {
        public byte[] Data = Array.Empty<byte>();
        public int Length;
        public int EntryId;
        public bool EndOfEntry;
    }
    private readonly string _outDir;
    private readonly int _blockCount;
    private readonly int _blockSize;
    private readonly Func<bool>? _abort;
    private readonly Func<string, Exception?>? _injectWriteError;
    private readonly Channel<Block> _channel;
    private readonly ConcurrentQueue<byte[]> _freeBuffers = new();
    private readonly SemaphoreSlim _freeSlots;
    private readonly ConcurrentDictionary<int, string> _entries = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Timer? _abortTimer;
    private readonly Task _consumer;
    private readonly System.Diagnostics.Stopwatch _sw = System.Diagnostics.Stopwatch.StartNew();
    private int _nextEntryId;
    private long _totalBytes;
    private int _blockWrites;
    private int _fileCount;
    private volatile ExceptionDispatchInfo? _consumerError;
    private volatile bool _completed;
    private bool _disposed;
    public Exception? ConsumerError => _consumerError?.SourceException;
    public RingBufferWriter(string outDir, int blockCount = DefaultBlockCount,
        int blockSize = DefaultBlockSize, Func<bool>? abort = null,
        Func<string, Exception?>? injectWriteError = null)
    {
        _outDir = Path.GetFullPath(outDir);
        _blockCount = Math.Clamp(blockCount, 4, 8);
        _blockSize = Math.Max(4096, blockSize);
        _abort = abort;
        _injectWriteError = injectWriteError;
        _freeSlots = new SemaphoreSlim(_blockCount, _blockCount);
        for (int i = 0; i < _blockCount; i++)
            _freeBuffers.Enqueue(new byte[_blockSize]);
        _channel = Channel.CreateBounded<Block>(new BoundedChannelOptions(_blockCount)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false,
        });
        if (_abort != null)
        {
            _abortTimer = new Timer(_ =>
            {
                try { if (_abort()) _cts.Cancel(); } catch (Exception) { }
            }, null, 20, 20);
        }
        _consumer = Task.Run(ConsumeLoopAsync);
    }
    public int RegisterEntry(string relativeName)
    {
        var id = Interlocked.Increment(ref _nextEntryId);
        _entries[id] = relativeName;
        return id;
    }
    public static string? ResolveSafeDestination(string outDir, string relativeName) =>
        FileOps.SafePathUnder(outDir, relativeName);
    public async Task<(long bytes, uint crc32)> WriteEntryAsync(int entryId, Stream source, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        var token = linked.Token;
        byte[]? current = null;
        var crc = Crc32Table.Initial;
        long total = 0;
        try
        {
            while (true)
            {
                CheckAbort(token);
                if (current == null)
                {
                    await _freeSlots.WaitAsync(token).ConfigureAwait(false);
                    if (!_freeBuffers.TryDequeue(out current))
                    {
                        _freeSlots.Release();
                        throw new InvalidOperationException("环形缓冲空闲块池状态异常");
                    }
                }
                int read = await source.ReadAsync(current.AsMemory(0, _blockSize), token).ConfigureAwait(false);
                if (read == 0) break;
                crc = Crc32Table.Update(crc, current, read);
                total += read;
                await _channel.Writer.WriteAsync(new Block
                {
                    Data = current,
                    Length = read,
                    EntryId = entryId,
                    EndOfEntry = false,
                }, token).ConfigureAwait(false);
                current = null; // 已移交消费者
            }
            CheckAbort(token);
            current ??= await RentBufferAsync(token).ConfigureAwait(false);
            await _channel.Writer.WriteAsync(new Block
            {
                Data = current,
                Length = 0,
                EntryId = entryId,
                EndOfEntry = true,
            }, token).ConfigureAwait(false);
            current = null; // 已移交消费者，不由生产者归还
            return (total, Crc32Table.Finalize(crc));
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (_consumerError != null)
        {
            _consumerError.Throw();
            throw;
        }
        finally
        {
            if (current != null)
            {
                _freeBuffers.Enqueue(current);
                _freeSlots.Release();
            }
        }
    }
    private async Task<byte[]> RentBufferAsync(CancellationToken token)
    {
        await _freeSlots.WaitAsync(token).ConfigureAwait(false);
        if (_freeBuffers.TryDequeue(out var buf)) return buf;
        _freeSlots.Release();
        throw new InvalidOperationException("环形缓冲空闲块池状态异常");
    }
    public async Task<RingBufferStats> CompleteAsync(CancellationToken ct)
    {
        _channel.Writer.TryComplete();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        try
        {
            await _consumer.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_consumerError != null)
        {
            _consumerError.Throw();
        }
        _consumerError?.Throw();
        if (_abort?.Invoke() == true || linked.Token.IsCancellationRequested && !_completed)
            throw new OperationCanceledException();
        _completed = true;
        _sw.Stop();
        var stats = new RingBufferStats(_blockCount, _blockSize, _totalBytes,
            _blockWrites, _fileCount, _sw.ElapsedMilliseconds);
        LastStats = stats;
        Interlocked.Increment(ref SuccessCount);
        return stats;
    }
    private void CheckAbort(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_abort != null && _abort()) throw new OperationCanceledException();
    }
    private async Task ConsumeLoopAsync()
    {
        FileStream? currentFile = null;
        int currentEntryId = -1;
        try
        {
            while (await _channel.Reader.WaitToReadAsync(_cts.Token).ConfigureAwait(false))
            {
                while (_channel.Reader.TryRead(out var block))
                {
                    try
                    {
                        CheckAbort(_cts.Token);
                        if (block.EntryId != currentEntryId)
                        {
                            if (currentFile != null)
                            {
                                await currentFile.DisposeAsync().ConfigureAwait(false);
                                currentFile = null;
                            }
                            var path = ResolveDestination(block.EntryId);
                            var err = _injectWriteError?.Invoke(path);
                            if (err != null) throw err;
                            var dir = Path.GetDirectoryName(path);
                            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                            currentFile = new FileStream(path, FileMode.Create, FileAccess.Write,
                                FileShare.None, 65536, useAsync: true);
                            currentEntryId = block.EntryId;
                        }
                        if (block.Length > 0)
                        {
                            await currentFile!.WriteAsync(block.Data.AsMemory(0, block.Length), _cts.Token)
                                .ConfigureAwait(false);
                            _totalBytes += block.Length;
                            _blockWrites++;
                        }
                        if (block.EndOfEntry)
                        {
                            await currentFile!.FlushAsync(_cts.Token).ConfigureAwait(false);
                            await currentFile.DisposeAsync().ConfigureAwait(false);
                            currentFile = null;
                            currentEntryId = -1;
                            _fileCount++;
                        }
                    }
                    finally
                    {
                        _freeBuffers.Enqueue(block.Data);
                        _freeSlots.Release();
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _consumerError = ExceptionDispatchInfo.Capture(ex);
            try { _cts.Cancel(); } catch (Exception) { }
            try { _channel.Writer.TryComplete(ex); } catch (Exception) { }
        }
        finally
        {
            if (currentFile != null)
            {
                try { currentFile.Dispose(); } catch (Exception) { }
            }
        }
    }
    private string ResolveDestination(int entryId)
    {
        var name = _entries.TryGetValue(entryId, out var n) ? n : "";
        var path = FileOps.SafePathUnder(_outDir, name);
        if (path == null)
            throw new InvalidDataException($"压缩包内存在非法路径，已拦截：{name}");
        return path;
    }
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts.Cancel(); } catch (Exception) { }
        try { _channel.Writer.TryComplete(); } catch (Exception) { }
        _abortTimer?.Dispose();
        try { _consumer.Wait(3000); } catch (Exception) { }
        _freeSlots.Dispose();
        _cts.Dispose();
    }
}
internal static class Crc32Table
{
    public const uint Initial = 0xFFFFFFFFu;
    private static readonly uint[] Table = Build();
    private static uint[] Build()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[i] = c;
        }
        return table;
    }
    public static uint Update(uint crc, byte[] data, int length)
    {
        for (int i = 0; i < length; i++)
            crc = Table[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
        return crc;
    }
    public static uint Finalize(uint crc) => crc ^ Initial;
}
