using System.Diagnostics;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TraceDuck.Core.Ingest;
using TraceDuck.Core.Telemetry;

namespace TraceDuck.Ingest.Pipeline;

/// <summary>队列深度计数，供 <see cref="IngestionPipeline"/> 与 <see cref="IngestMetrics"/> 共享。</summary>
public sealed class QueueDepth
{
    private int _value;

    /// <summary>当前深度。</summary>
    public int Value => Volatile.Read(ref _value);

    /// <summary>入队 +1。</summary>
    public void Increment() => Interlocked.Increment(ref _value);

    /// <summary>出队 -1。</summary>
    public void Decrement() => Interlocked.Decrement(ref _value);
}

/// <summary>
/// 接入管线：有界队列 + 攒批 + 串行写入 + 失败进 spool。设计文档 §7.1 ~ §7.5。
/// <para>
/// 每条信号（日志、Span）各有一个有界 <see cref="Channel{T}"/> 与一个独立的攒批循环；
/// 队列满时 <see cref="TryEnqueueLog"/> / <see cref="TryEnqueueSpan"/> 直接返回 <c>false</c>，
/// 由接入层转成 429 或 OTLP 的 partialSuccess，绝不静默丢弃。
/// </para>
/// </summary>
public sealed class IngestionPipeline : IAsyncDisposable
{
    private readonly IngestOptions _options;
    private readonly ITelemetrySink _sink;
    private readonly IngestMetrics _metrics;
    private readonly SpoolStore? _spool;
    private readonly ILogger _logger;

    private readonly Channel<LogEntry> _logs;
    private readonly Channel<SpanEntry> _spans;
    private readonly QueueDepth _logDepth = new();
    private readonly QueueDepth _spanDepth = new();

    private readonly object _startGate = new();
    private CancellationTokenSource? _cts;
    private Task? _logLoop;
    private Task? _spanLoop;
    private int _activeWrites;
    private int _pendingBatches;

    public IngestionPipeline(
        IngestOptions options,
        ITelemetrySink sink,
        ILogger<IngestionPipeline>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(sink);

        options.Validate();

        _options = options;
        _sink = sink;
        _metrics = new IngestMetrics();
        _logger = (ILogger?)logger ?? NullLogger.Instance;

        _spool = string.IsNullOrWhiteSpace(options.SpoolDirectory)
            ? null
            : new SpoolStore(options.SpoolDirectory, options.SpoolMaxBytes);

        _logs = Channel.CreateBounded<LogEntry>(new BoundedChannelOptions(options.ChannelCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
        });

        _spans = Channel.CreateBounded<SpanEntry>(new BoundedChannelOptions(options.ChannelCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
        });
    }

    /// <summary>计数器。</summary>
    public IngestMetrics Metrics => _metrics;

    /// <summary>队列容量（每个信号）。</summary>
    public int Capacity => _options.ChannelCapacity;

    /// <summary>当前积压的日志条数。</summary>
    public int LogQueueDepth => _logDepth.Value;

    /// <summary>当前积压的 Span 条数。</summary>
    public int SpanQueueDepth => _spanDepth.Value;

    /// <summary>spool 存储；未配置时为 <see langword="null"/>。</summary>
    public SpoolStore? SpoolStore => _spool;

    /// <summary>
    /// 尝试入队一条日志。
    /// </summary>
    /// <returns>队列满时返回 <c>false</c>，调用方应返回 429 / partialSuccess。</returns>
    public bool TryEnqueueLog(LogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        _metrics.OnLogReceived();

        if (!_logs.Writer.TryWrite(entry))
        {
            _metrics.OnLogRejected();
            return false;
        }

        _logDepth.Increment();
        _metrics.OnLogAccepted();
        return true;
    }

    /// <summary>
    /// 尝试入队一条 Span。
    /// </summary>
    /// <returns>队列满时返回 <c>false</c>。</returns>
    public bool TryEnqueueSpan(SpanEntry span)
    {
        ArgumentNullException.ThrowIfNull(span);

        _metrics.OnSpanReceived();

        if (!_spans.Writer.TryWrite(span))
        {
            _metrics.OnSpanRejected();
            return false;
        }

        _spanDepth.Increment();
        _metrics.OnSpanAccepted();
        return true;
    }

    /// <summary>
    /// 启动攒批循环。重复调用无副作用。
    /// </summary>
    public void Start()
    {
        lock (_startGate)
        {
            if (_cts is not null)
            {
                return;
            }

            _cts = new CancellationTokenSource();
            var token = _cts.Token;

            _logLoop = Task.Run(
                () => PumpAsync(_logs.Reader, _logDepth, WriteLogBatchAsync, token),
                token);

            _spanLoop = Task.Run(
                () => PumpAsync(_spans.Reader, _spanDepth, WriteSpanBatchAsync, token),
                token);

            _logger.LogInformation(
                "接入管线已启动：队列容量 {Capacity}，批大小 {BatchSize}，刷盘间隔 {FlushIntervalMs} ms，spool={Spool}",
                _options.ChannelCapacity,
                _options.BatchSize,
                _options.FlushIntervalMs,
                _spool?.Directory ?? "禁用");
        }
    }

    /// <summary>
    /// 停止攒批循环，并把队列中剩余条目写掉。设计文档 §7.6。
    /// </summary>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        Task? logLoop;
        Task? spanLoop;

        lock (_startGate)
        {
            if (_cts is null)
            {
                return;
            }

            logLoop = _logLoop;
            spanLoop = _spanLoop;

            _logs.Writer.TryComplete();
            _spans.Writer.TryComplete();
        }

        // writer 已 Complete：两条循环读完剩余条目后自然退出
        if (logLoop is not null && spanLoop is not null)
        {
            await Task.WhenAll(logLoop, spanLoop)
                .WaitAsync(TimeSpan.FromSeconds(15), cancellationToken)
                .ConfigureAwait(false);
        }

        lock (_startGate)
        {
            _cts?.Dispose();
            _cts = null;
            _logLoop = null;
            _spanLoop = null;
        }
    }

    /// <summary>
    /// 等待队列排空并完成在途写入。测试与关闭流程使用。
    /// </summary>
    /// <returns>是否在超时前排空。</returns>
    public async Task<bool> FlushAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();

        while (stopwatch.Elapsed < timeout)
        {
            if (IsDrained())
            {
                return true;
            }

            await Task.Delay(5, cancellationToken).ConfigureAwait(false);
        }

        return IsDrained();
    }

    private bool IsDrained() =>
        LogQueueDepth == 0
        && SpanQueueDepth == 0
        && Volatile.Read(ref _pendingBatches) == 0
        && Volatile.Read(ref _activeWrites) == 0;

    /// <summary>重放 spool 中残留的批次。设计文档 §7.5。</summary>
    public async Task<SpoolReplayResult> ReplaySpoolAsync(CancellationToken cancellationToken = default)
    {
        if (_spool is null)
        {
            return new SpoolReplayResult(0, 0, []);
        }

        return await _spool
            .ReplayAsync(_sink.WriteLogsAsync, _sink.WriteSpansAsync, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        try
        {
            await StopAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 关闭期间的异常只影响“剩余数据是否落盘”，不应掩盖原始错误
        }
    }

    private async Task PumpAsync<T>(
        ChannelReader<T> reader,
        QueueDepth depth,
        Func<T[], CancellationToken, Task> writeBatch,
        CancellationToken cancellationToken)
    {
        var batch = new List<T>(_options.BatchSize);

        try
        {
            while (true)
            {
                batch.Clear();

                // 1) 等第一条
                if (!await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    break;
                }

                var deadline = DateTime.UtcNow.AddMilliseconds(_options.FlushIntervalMs);
                var closed = false;
                var holdsBatch = false;

                // 2) 攒够批大小，或等到刷盘间隔
                while (batch.Count < _options.BatchSize)
                {
                    while (batch.Count < _options.BatchSize && reader.TryRead(out var item))
                    {
                        batch.Add(item);
                        depth.Decrement();

                        if (!holdsBatch)
                        {
                            // 从这一刻起，这批数据已经离开队列但还没落盘，Flush 必须等它
                            holdsBatch = true;
                            Interlocked.Increment(ref _pendingBatches);
                        }
                    }

                    if (batch.Count >= _options.BatchSize)
                    {
                        break;
                    }

                    var remaining = deadline - DateTime.UtcNow;
                    if (remaining <= TimeSpan.Zero)
                    {
                        break;
                    }

                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(remaining);

                    try
                    {
                        if (!await reader.WaitToReadAsync(timeout.Token).ConfigureAwait(false))
                        {
                            closed = true;
                            break;
                        }
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        // 到达刷盘间隔
                        break;
                    }
                }

                if (batch.Count > 0)
                {
                    try
                    {
                        await WriteBatchWithRetryAsync(batch.ToArray(), writeBatch, cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        if (holdsBatch)
                        {
                            Interlocked.Decrement(ref _pendingBatches);
                        }
                    }
                }

                if (closed)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 正常停止
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "攒批循环异常退出。");
        }
    }

    private async Task WriteBatchWithRetryAsync<T>(
        T[] batch,
        Func<T[], CancellationToken, Task> writeBatch,
        CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _activeWrites);
        var stopwatch = Stopwatch.StartNew();

        try
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    await writeBatch(batch, cancellationToken).ConfigureAwait(false);

                    _metrics.OnWriteCompleted(stopwatch.ElapsedMilliseconds);
                    return;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _metrics.OnWriteFailure();

                    if (attempt >= _options.WriteRetries)
                    {
                        _logger.LogError(ex, "批次写入失败，进入 spool（{Count} 条）。", batch.Length);
                        Spool(batch);
                        return;
                    }

                    var delay = TimeSpan.FromMilliseconds(200 * Math.Pow(3, attempt));
                    _logger.LogWarning(
                        ex,
                        "批次写入失败（第 {Attempt} 次），{Delay} ms 后重试。",
                        attempt + 1,
                        delay.TotalMilliseconds);

                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            Interlocked.Decrement(ref _activeWrites);
        }
    }

    private void Spool<T>(T[] batch)
    {
        if (_spool is null)
        {
            return;
        }

        try
        {
            switch (batch)
            {
                case LogEntry[] logs:
                    _spool.SaveLogs(logs);
                    break;
                case SpanEntry[] spans:
                    _spool.SaveSpans(spans);
                    break;
                default:
                    return;
            }

            _metrics.OnSpoiledBatch();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "写入 spool 失败，本批（{Count} 条）已丢弃。", batch.Length);
        }
    }

    private async Task WriteLogBatchAsync(LogEntry[] batch, CancellationToken cancellationToken)
    {
        await _sink.WriteLogsAsync(batch, cancellationToken).ConfigureAwait(false);
        _metrics.OnLogsWritten(batch.Length);
    }

    private async Task WriteSpanBatchAsync(SpanEntry[] batch, CancellationToken cancellationToken)
    {
        await _sink.WriteSpansAsync(batch, cancellationToken).ConfigureAwait(false);
        _metrics.OnSpansWritten(batch.Length);
    }
}
