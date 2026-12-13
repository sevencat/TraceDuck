namespace TraceDuck.Ingest.Pipeline;

/// <summary>
/// 接入侧计数器。设计文档 §7.7、§12。
/// <para>
/// 全部用 <see cref="Interlocked"/> 维护，可被任意线程读取，用于 <c>/api/stats</c>。
/// </para>
/// </summary>
public sealed class IngestMetrics
{
    private long _logsReceived;
    private long _logsAccepted;
    private long _logsRejected;
    private long _logsWritten;
    private long _spansReceived;
    private long _spansAccepted;
    private long _spansRejected;
    private long _spansWritten;
    private long _writeFailures;
    private long _spoiledBatches;
    private long _lastWriteMilliseconds;

    /// <summary>收到的日志条数。</summary>
    public long LogsReceived => Interlocked.Read(ref _logsReceived);

    /// <summary>成功入队的日志条数。</summary>
    public long LogsAccepted => Interlocked.Read(ref _logsAccepted);

    /// <summary>因队列满被拒绝的日志条数。</summary>
    public long LogsRejected => Interlocked.Read(ref _logsRejected);

    /// <summary>已落盘的日志条数。</summary>
    public long LogsWritten => Interlocked.Read(ref _logsWritten);

    /// <summary>收到的 Span 条数。</summary>
    public long SpansReceived => Interlocked.Read(ref _spansReceived);

    /// <summary>成功入队的 Span 条数。</summary>
    public long SpansAccepted => Interlocked.Read(ref _spansAccepted);

    /// <summary>因队列满被拒绝的 Span 条数。</summary>
    public long SpansRejected => Interlocked.Read(ref _spansRejected);

    /// <summary>已落盘的 Span 条数。</summary>
    public long SpansWritten => Interlocked.Read(ref _spansWritten);

    /// <summary>写入失败次数（含重试后仍失败）。</summary>
    public long WriteFailures => Interlocked.Read(ref _writeFailures);

    /// <summary>转入 spool 的批次数。</summary>
    public long SpoiledBatches => Interlocked.Read(ref _spoiledBatches);

    /// <summary>最近一次成功写入耗时（毫秒）。</summary>
    public long LastWriteMilliseconds => Interlocked.Read(ref _lastWriteMilliseconds);

    /// <summary>日志入队结果。</summary>
    public void OnLogReceived() => Interlocked.Increment(ref _logsReceived);

    /// <summary>日志入队成功。</summary>
    public void OnLogAccepted() => Interlocked.Increment(ref _logsAccepted);

    /// <summary>日志入队失败（队列满）。</summary>
    public void OnLogRejected(long count = 1) => Interlocked.Add(ref _logsRejected, count);

    /// <summary>日志落盘成功。</summary>
    public void OnLogsWritten(long count) => Interlocked.Add(ref _logsWritten, count);

    /// <summary>Span 入队结果。</summary>
    public void OnSpanReceived() => Interlocked.Increment(ref _spansReceived);

    /// <summary>Span 入队成功。</summary>
    public void OnSpanAccepted() => Interlocked.Increment(ref _spansAccepted);

    /// <summary>Span 入队失败（队列满）。</summary>
    public void OnSpanRejected(long count = 1) => Interlocked.Add(ref _spansRejected, count);

    /// <summary>Span 落盘成功。</summary>
    public void OnSpansWritten(long count) => Interlocked.Add(ref _spansWritten, count);

    /// <summary>写入失败。</summary>
    public void OnWriteFailure() => Interlocked.Increment(ref _writeFailures);

    /// <summary>批次进入 spool。</summary>
    public void OnSpoiledBatch() => Interlocked.Increment(ref _spoiledBatches);

    /// <summary>记录写入耗时。</summary>
    public void OnWriteCompleted(long milliseconds) => Interlocked.Exchange(ref _lastWriteMilliseconds, milliseconds);
}
