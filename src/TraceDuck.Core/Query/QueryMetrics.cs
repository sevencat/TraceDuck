namespace TraceDuck.Core.Query;

/// <summary>
/// 查询运行指标。设计文档 §9.9 的 <c>query</c> 段。
/// <para>
/// 全部用 <see cref="Interlocked"/> 维护；<c>/api/stats</c> 直接读快照。
/// </para>
/// </summary>
public sealed class QueryMetrics
{
    private long _active;
    private long _queued;
    private long _total;
    private long _timeouts;
    private long _failed;
    private long _totalDurationMilliseconds;
    private long _maxDurationMilliseconds;
    private long _rejected;

    /// <summary>当前正在执行的查询数。</summary>
    public long Active => Interlocked.Read(ref _active);

    /// <summary>当前排队等待执行槽位的查询数。</summary>
    public long Queued => Interlocked.Read(ref _queued);

    /// <summary>累计执行的查询数（含失败与超时）。</summary>
    public long Total => Interlocked.Read(ref _total);

    /// <summary>超时次数。</summary>
    public long Timeouts => Interlocked.Read(ref _timeouts);

    /// <summary>失败次数（不含超时与主动取消）。</summary>
    public long Failed => Interlocked.Read(ref _failed);

    /// <summary>因并发上限被拒绝的次数。</summary>
    public long Rejected => Interlocked.Read(ref _rejected);

    /// <summary>平均耗时（毫秒）。</summary>
    public long AverageDurationMilliseconds
    {
        get
        {
            var total = Interlocked.Read(ref _total);

            return total == 0 ? 0 : Interlocked.Read(ref _totalDurationMilliseconds) / total;
        }
    }

    /// <summary>最大耗时（毫秒）。</summary>
    public long MaxDurationMilliseconds => Interlocked.Read(ref _maxDurationMilliseconds);

    /// <summary>查询开始执行。</summary>
    public void OnStarted() => Interlocked.Increment(ref _active);

    /// <summary>查询结束；<paramref name="durationMs"/> 为耗时。</summary>
    public void OnCompleted(long durationMs)
    {
        Interlocked.Decrement(ref _active);
        RecordTotal(durationMs);
    }

    /// <summary>超时（执行槽位已占用，因此会一并释放）。</summary>
    public void OnTimeout(long durationMs)
    {
        Interlocked.Increment(ref _timeouts);
        OnCompleted(durationMs);
    }

    /// <summary>失败（执行槽位已占用，因此会一并释放）。</summary>
    public void OnFailed(long durationMs)
    {
        Interlocked.Increment(ref _failed);
        OnCompleted(durationMs);
    }

    /// <summary>排队中。</summary>
    public void OnQueueEntered() => Interlocked.Increment(ref _queued);

    /// <summary>离开排队。</summary>
    public void OnQueueExited() => Interlocked.Decrement(ref _queued);

    /// <summary>
    /// 因超过并发上限被拒绝.
    /// <para>
    /// 注意：被拒绝的请求从未 <see cref="OnStarted"/>，因此这里不能走 <see cref="OnCompleted"/>，
    /// 否则会活跃计数减成负数。
    /// </para>
    /// </summary>
    public void OnRejected(long durationMs)
    {
        Interlocked.Increment(ref _rejected);
        RecordTotal(durationMs);
    }

    /// <summary>累计总数与耗时（不触碰活跃计数）。</summary>
    private void RecordTotal(long durationMs)
    {
        Interlocked.Increment(ref _total);

        var safeDuration = Math.Max(0, durationMs);
        Interlocked.Add(ref _totalDurationMilliseconds, safeDuration);

        // 记录峰值：CAS 循环避免"短耗时覆盖长大耗时"
        var current = Interlocked.Read(ref _maxDurationMilliseconds);

        while (safeDuration > current)
        {
            var previous = Interlocked.CompareExchange(ref _maxDurationMilliseconds, safeDuration, current);

            if (previous == current)
            {
                break;
            }

            current = previous;
        }
    }
}
