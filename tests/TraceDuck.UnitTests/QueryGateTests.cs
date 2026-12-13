using TraceDuck.Core.Query;

namespace TraceDuck.UnitTests;

public sealed class QueryMetricsTests
{
    [Fact]
    public void StartedThenCompleted_TracksActiveAndAverage()
    {
        var metrics = new QueryMetrics();

        metrics.OnStarted();
        Assert.Equal(1, metrics.Active);

        metrics.OnCompleted(100);
        Assert.Equal(0, metrics.Active);
        Assert.Equal(1, metrics.Total);
        Assert.Equal(100, metrics.AverageDurationMilliseconds);

        metrics.OnStarted();
        metrics.OnCompleted(300);

        Assert.Equal(2, metrics.Total);
        Assert.Equal(200, metrics.AverageDurationMilliseconds);
        Assert.Equal(300, metrics.MaxDurationMilliseconds);
    }

    [Fact]
    public void Timeout_CountsAndCompletes()
    {
        var metrics = new QueryMetrics();

        metrics.OnStarted();
        metrics.OnTimeout(15_000);

        Assert.Equal(1, metrics.Timeouts);
        Assert.Equal(0, metrics.Active);
        Assert.Equal(1, metrics.Total);
    }

    [Fact]
    public void Failed_CountsAndCompletes()
    {
        var metrics = new QueryMetrics();

        metrics.OnStarted();
        metrics.OnFailed(50);

        Assert.Equal(1, metrics.Failed);
        Assert.Equal(0, metrics.Active);
        Assert.Equal(1, metrics.Total);
    }

    [Fact]
    public void Rejected_DoesNotTouchActive()
    {
        // 被拒绝的请求从未开始执行，活跃计数不能变负数
        var metrics = new QueryMetrics();

        metrics.OnRejected(1);

        Assert.Equal(1, metrics.Rejected);
        Assert.Equal(0, metrics.Active);
        Assert.Equal(1, metrics.Total);
    }

    [Fact]
    public void Max_IsNotOverwrittenByShorterQuery()
    {
        var metrics = new QueryMetrics();

        metrics.OnStarted();
        metrics.OnCompleted(500);

        metrics.OnStarted();
        metrics.OnCompleted(20);

        Assert.Equal(500, metrics.MaxDurationMilliseconds);
    }

    [Fact]
    public void QueueCounters_TrackInAndOut()
    {
        var metrics = new QueryMetrics();

        metrics.OnQueueEntered();
        metrics.OnQueueEntered();
        Assert.Equal(2, metrics.Queued);

        metrics.OnQueueExited();
        Assert.Equal(1, metrics.Queued);
    }

    [Fact]
    public void Average_IsZeroBeforeAnyQuery()
    {
        Assert.Equal(0, new QueryMetrics().AverageDurationMilliseconds);
    }
}

public sealed class QueryGateTests
{
    [Fact]
    public async Task Enter_WhenSlotFree_DoesNotQueue()
    {
        var metrics = new QueryMetrics();
        using var gate = new QueryGate(2, metrics);

        using (var lease = await gate.TryEnterAsync(CancellationToken.None))
        {
            Assert.NotNull(lease);
            Assert.Equal(1, metrics.Active);
            Assert.Equal(0, metrics.Queued);
        }

        Assert.Equal(0, metrics.Active);
        Assert.Equal(1, metrics.Total);
    }

    [Fact]
    public async Task Enter_WhenExhausted_ReturnsNullAfterWait()
    {
        var metrics = new QueryMetrics();
        using var gate = new QueryGate(1, metrics, TimeSpan.FromMilliseconds(150));

        var first = await gate.TryEnterAsync(CancellationToken.None);
        Assert.NotNull(first);

        var second = await gate.TryEnterAsync(CancellationToken.None);
        Assert.Null(second);

        // 排队期间计入 queued，退出后归零
        Assert.Equal(0, metrics.Queued);
        Assert.Equal(1, metrics.Active);

        first!.Dispose();
        Assert.Equal(0, metrics.Active);
    }

    [Fact]
    public async Task Enter_WaitsThenSucceeds_WhenSlotIsReleased()
    {
        var metrics = new QueryMetrics();
        using var gate = new QueryGate(1, metrics, TimeSpan.FromSeconds(5));

        var first = await gate.TryEnterAsync(CancellationToken.None);
        Assert.NotNull(first);

        var pending = gate.TryEnterAsync(CancellationToken.None);

        // 让出槽位后，排队的请求应拿到租约
        first!.Dispose();

        var second = await pending;

        Assert.NotNull(second);
        second!.Dispose();

        Assert.Equal(2, metrics.Total);
    }

    [Fact]
    public void Constructor_RejectsZeroConcurrency()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new QueryGate(0, new QueryMetrics()));
    }

    [Fact]
    public async Task Lease_MarksTimeoutAndFailure()
    {
        var metrics = new QueryMetrics();
        using var gate = new QueryGate(2, metrics);

        var timedOut = await gate.TryEnterAsync(CancellationToken.None);
        timedOut!.MarkTimeout();
        timedOut.Dispose();

        var failed = await gate.TryEnterAsync(CancellationToken.None);
        failed!.MarkFailed();
        failed.Dispose();

        Assert.Equal(1, metrics.Timeouts);
        Assert.Equal(1, metrics.Failed);
        Assert.Equal(2, metrics.Total);
    }

    [Fact]
    public async Task Lease_DisposeTwice_ReleasesOnce()
    {
        var metrics = new QueryMetrics();
        using var gate = new QueryGate(1, metrics);

        var lease = await gate.TryEnterAsync(CancellationToken.None);

        lease!.Dispose();
        lease.Dispose();

        // 重复 Dispose 不应把槽位释放两次（否则并发上限会被突破）
        Assert.Equal(1, gate.AvailableSlots);
        Assert.Equal(1, metrics.Total);
    }
}
