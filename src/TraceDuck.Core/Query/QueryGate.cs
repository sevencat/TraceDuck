using System.Diagnostics;

namespace TraceDuck.Core.Query;

/// <summary>
/// 查询并发闸门。设计文档 §8.8：并发超过上限时排队，队列也满则拒绝（503）。
/// <para>
/// 用信号量实现：等待期间计入 <see cref="QueryMetrics.Queued"/>，超出等待上限直接拒绝，
/// 避免慢查询把请求全堆在内存里。
/// </para>
/// </summary>
public sealed class QueryGate : IDisposable
{
    private readonly SemaphoreSlim _slots;
    private readonly QueryMetrics _metrics;
    private readonly TimeSpan _maxWait;
    private bool _disposed;

    public QueryGate(int maxConcurrency, QueryMetrics metrics, TimeSpan? maxWait = null)
    {
        if (maxConcurrency < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxConcurrency), maxConcurrency, "并发上限必须大于 0。");
        }

        ArgumentNullException.ThrowIfNull(metrics);

        _slots = new SemaphoreSlim(maxConcurrency, maxConcurrency);
        _metrics = metrics;
        _maxWait = maxWait ?? TimeSpan.FromSeconds(10);
        MaxConcurrency = maxConcurrency;
    }

    /// <summary>并发上限。</summary>
    public int MaxConcurrency { get; }

    /// <summary>当前可用的槽位数。</summary>
    public int AvailableSlots => _slots.CurrentCount;

    /// <summary>
    /// 进入查询。
    /// </summary>
    /// <returns>
    /// 成功返回租约（<c>using</c> 包住整个查询，Dispose 时自动记录耗时并归还槽位）；
    /// 等待超时返回 <see langword="null"/>，调用方应返回 <c>503</c>。
    /// 超时/失败由调用方在租约上标记。
    /// </returns>
    public async Task<QueryLease?> TryEnterAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // 有空位直接进去，不记排队（绝大多数请求走这条路径）
        if (_slots.Wait(0))
        {
            return Start();
        }

        _metrics.OnQueueEntered();

        try
        {
            if (!await _slots.WaitAsync(_maxWait, cancellationToken).ConfigureAwait(false))
            {
                return null;
            }
        }
        finally
        {
            _metrics.OnQueueExited();
        }

        return Start();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _slots.Dispose();
    }

    private QueryLease Start()
    {
        _metrics.OnStarted();
        return new QueryLease(this, _metrics);
    }

    private void Release() => _slots.Release();

    /// <summary>查询租约：Dispose 时归还槽位并记录一次查询。</summary>
    public sealed class QueryLease : IDisposable
    {
        private readonly QueryGate _gate;
        private readonly QueryMetrics _metrics;
        private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
        private bool _released;
        private bool _timedOut;
        private bool _failed;

        internal QueryLease(QueryGate gate, QueryMetrics metrics)
        {
            _gate = gate;
            _metrics = metrics;
        }

        /// <summary>标记为超时（影响 <c>query.timeouts</c> 计数）。</summary>
        public void MarkTimeout() => _timedOut = true;

        /// <summary>标记为失败（影响 <c>query.failed</c> 计数）。</summary>
        public void MarkFailed() => _failed = true;

        public void Dispose()
        {
            if (_released)
            {
                return;
            }

            _released = true;
            _gate.Release();

            var elapsed = _stopwatch.ElapsedMilliseconds;

            if (_timedOut)
            {
                _metrics.OnTimeout(elapsed);
            }
            else if (_failed)
            {
                _metrics.OnFailed(elapsed);
            }
            else
            {
                _metrics.OnCompleted(elapsed);
            }
        }
    }
}
