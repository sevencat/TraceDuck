using TraceDuck.Core.Ingest;
using TraceDuck.Core.Telemetry;

namespace TraceDuck.UnitTests;

public sealed class TraceAggregatorTests
{
    private static readonly DateTime Base = new(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Aggregate_ComputesSpanAndErrorCounts()
    {
        var spans = new[]
        {
            Span("t1", "s1", null, Base, 100, SpanStatus.Ok),
            Span("t1", "s2", "s1", Base.AddMilliseconds(10), 50, SpanStatus.Error),
            Span("t1", "s3", "s1", Base.AddMilliseconds(20), 20, SpanStatus.Unset),
        };

        var aggregate = Assert.Single(TraceAggregator.Aggregate(spans));

        Assert.Equal("t1", aggregate.TraceId);
        Assert.Equal(3, aggregate.SpanCount);
        Assert.Equal(1, aggregate.ErrorCount);
        Assert.True(aggregate.HasError);
        Assert.False(aggregate.IsIncomplete);
        Assert.Equal("s1", aggregate.RootSpanId);
        Assert.Equal("svc", aggregate.RootService);
        Assert.Equal("root-op", aggregate.RootOperation);
        Assert.Equal(Base, aggregate.StartTime);
        Assert.Equal(Base.AddMilliseconds(100), aggregate.EndTime);
        Assert.Equal(100_000, aggregate.DurationUs);
    }

    [Fact]
    public void Aggregate_DeduplicatesRepeatedSpanIds()
    {
        var span = Span("t1", "s1", null, Base, 100, SpanStatus.Ok);
        var duplicate = Span("t1", "s1", null, Base, 100, SpanStatus.Ok);

        var aggregate = Assert.Single(TraceAggregator.Aggregate([span, duplicate]));

        Assert.Equal(1, aggregate.SpanCount);
    }

    [Fact]
    public void Aggregate_WithoutRoot_IsIncomplete()
    {
        var spans = new[]
        {
            Span("t1", "s2", "missing", Base, 10, SpanStatus.Ok),
        };

        var aggregate = Assert.Single(TraceAggregator.Aggregate(spans));

        Assert.True(aggregate.IsIncomplete);
        Assert.Null(aggregate.RootSpanId);
        Assert.Null(aggregate.RootService);
    }

    [Fact]
    public void Aggregate_MultipleRoots_PicksEarliest()
    {
        var spans = new[]
        {
            Span("t1", "late", null, Base.AddSeconds(5), 10, SpanStatus.Ok),
            Span("t1", "early", null, Base, 10, SpanStatus.Ok),
        };

        var aggregate = Assert.Single(TraceAggregator.Aggregate(spans));

        Assert.Equal("early", aggregate.RootSpanId);
    }

    [Fact]
    public void Aggregate_SplitsByTraceId_AndSorts()
    {
        var spans = new[]
        {
            Span("b", "s1", null, Base, 10, SpanStatus.Ok),
            Span("a", "s1", null, Base, 10, SpanStatus.Ok),
        };

        var result = TraceAggregator.Aggregate(spans);

        Assert.Equal(2, result.Count);
        Assert.Equal("a", result[0].TraceId);
        Assert.Equal("b", result[1].TraceId);
    }

    [Fact]
    public void Aggregate_Empty_ReturnsEmpty()
    {
        Assert.Empty(TraceAggregator.Aggregate([]));
    }

    [Fact]
    public void Aggregate_EndBeforeStart_ClampsDurationToZero()
    {
        var span = Span("t1", "s1", null, Base, -100, SpanStatus.Ok);

        var aggregate = Assert.Single(TraceAggregator.Aggregate([span]));

        Assert.Equal(0, aggregate.DurationUs);
    }

    private static SpanEntry Span(
        string traceId,
        string spanId,
        string? parentSpanId,
        DateTime start,
        int durationMs,
        SpanStatus status) => new()
    {
        TraceId = traceId,
        SpanId = spanId,
        ParentSpanId = parentSpanId,
        ServiceName = "svc",
        OperationName = parentSpanId is null ? "root-op" : "child-op",
        StartTime = start,
        EndTime = start.AddMilliseconds(durationMs),
        DurationUs = durationMs * 1000L,
        Status = status,
    };
}
