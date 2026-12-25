using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;

namespace AutoUnzip.Kernel;

/// <summary>一次环形缓冲解压的运行时统计（日志/诊断用）。</summary>
public sealed record RingBufferStats(
    int BlockCount,
    int BlockSize,
    long TotalBytes,
    int BlockWrites,
    int FileCount,
    long ElapsedMs);

/// <summary>
/// [新想法 2] 固定大小环形缓冲写入器：解压线程（单生产者）只把解码字节写入预分配内存块，
/// 独立落盘线程（单消费者）按序把块写入 stage 目录，块用完即归还，缓冲区满时生产者背压等待。
///
/// 线程边界：
///  · 生产者：调用 WriteEntryAsync 的解压线程；不直接碰磁盘文件，只写内存块 + 计算 CRC32。
///  · 消费者：构造时启动的后台 Task；串行写文件，保证条目内顺序、条目间完整。
///  · 有界 Channel（容量 = 块数）+ 空闲块池（块数个 byte[]）+ SemaphoreSlim 背压。
///  · 任一侧异常或 _abort() 为真 → 取消 Channel、两侧立即退出，异常向上传播。
/// </summary>
public sealed class RingBufferWriter : IDisposable
{
    public const int DefaultBlockCount = 6;
    public const int DefaultBlockSize = 1024 * 1024; // 1 MiB

    /// <summary>成功启用次数（诊断/验证用）。</summary>
    public static long SuccessCount;
    /// <summary>回退次数（诊断/验证用）。</summary>
    public static long FallbackCount;
    /// <summary>最近一次成功统计。</summary>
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

    /// <summary>消费者线程捕获的异常（区分「磁盘写入失败」与「用户中断」）。</summary>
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
            // 轮询 _abort()：暂停/终止时即使生产者正阻塞在满通道上也能立刻唤醒退出
            _abortTimer = new Timer(_ =>
            {
                try { if (_abort()) _cts.Cancel(); } catch (Exception) { }
            }, null, 20, 20);
        }
        _consumer = Task.Run(ConsumeLoopAsync);
    }

    /// <summary>注册一个条目及其相对路径（实际文件名由消费者在落盘时解析）。</summary>
    public int RegisterEntry(string relativeName)
    {
        var id = Interlocked.Increment(ref _nextEntryId);
        _entries[id] = relativeName;
        return id;
    }

    /// <summary>校验相对路径是否可安全落在 outDir 内（供预检调用）。</summary>
    public static string? ResolveSafeDestination(string outDir, string relativeName) =>
        FileOps.SafePathUnder(outDir, relativeName);

    /// <summary>
    /// 生产者：把单个条目的解码流分块写入环形缓冲；同时计算字节数与 CRC32。
    /// 返回 (解压字节数, CRC32)；末尾总发送一个 EndOfEntry 块，保证消费者关闭该文件。
    /// </summary>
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
            // 末尾块：携带最后不足一块的数据（可能 Length=0），通知消费者结束当前文件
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
            // 消费者已因落盘异常取消通道：把真实异常抛给上层，避免误判为「用户中断」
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

    /// <summary>结束写入并等待落盘线程全部完成；消费者异常在此处重新抛出。</summary>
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

/// <summary>标准 IEEE CRC32 查表（用于内存加速路径逐条目校验解码结果）。</summary>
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
