using TraceDuck.Core.Query;

namespace TraceDuck.UnitTests;

public sealed class TraceTreeBuilderTests
{
    private static readonly DateTime Base = new(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Build_NormalTree_ProducesDepthFirstOrder()
    {
        var spans = new[]
        {
            Span("root", null, 0, 100),
            Span("a", "root", 10, 40),
            Span("b", "root", 60, 30),
            Span("a1", "a", 12, 10),
        };

        var result = TraceTreeBuilder.Build(spans);

        Assert.Equal(["root", "a", "a1", "b"], result.Spans.Select(static s => s.SpanId));
        Assert.Equal([0, 1, 2, 1], result.Spans.Select(static s => s.Depth));
        Assert.Equal(0, result.OrphanCount);
        Assert.False(result.Truncated);
        Assert.True(result.HasRoot);
        Assert.Equal(Base, result.StartTime);
        Assert.Equal(Base.AddMilliseconds(100), result.EndTime);
        Assert.Equal(100_000, result.TotalDurationUs);
    }

    [Fact]
    public void Build_ComputesOffsets()
    {
        var spans = new[]
        {
            Span("root", null, 0, 100),
            Span("child", "root", 25, 10),
        };

        var result = TraceTreeBuilder.Build(spans);
        var child = result.Spans.Single(static s => s.SpanId == "child");

        Assert.Equal(25_000, child.OffsetUs);
        Assert.Equal(10_000, child.DurationUs);
    }

    [Fact]
    public void Build_MarksHasChildren()
    {
        var spans = new[]
        {
            Span("root", null, 0, 100),
            Span("leaf", "root", 1, 5),
        };

        var result = TraceTreeBuilder.Build(spans);

        Assert.True(result.Spans[0].HasChildren);
        Assert.False(result.Spans[1].HasChildren);
    }

    [Fact]
    public void Build_MissingParent_BecomesOrphanRoot()
    {
        var spans = new[]
        {
            Span("orphan", "not-in-set", 5, 10),
        };

        var result = TraceTreeBuilder.Build(spans);

        var row = Assert.Single(result.Spans);
        Assert.Equal(0, row.Depth);
        Assert.True(row.IsOrphan);
        Assert.Equal(1, result.OrphanCount);
        Assert.False(result.HasRoot);
    }

    [Fact]
    public void Build_DuplicateSpanIds_KeepsFirst()
    {
        var spans = new[]
        {
            Span("dup", null, 0, 10),
            Span("dup", null, 0, 10),
            Span("dup", null, 0, 10),
        };

        var result = TraceTreeBuilder.Build(spans);

        Assert.Single(result.Spans);
        Assert.Equal(2, result.DuplicateCount);
    }

    [Fact]
    public void Build_Cycle_DoesNotLoopForever()
    {
        // a → b → a：建树必须能停下来
        var spans = new[]
        {
            Span("a", "b", 0, 10),
            Span("b", "a", 1, 5),
        };

        var result = TraceTreeBuilder.Build(spans);

        // 两个节点都互为父，都不是根 → 都是孤儿根，但遍历仍需终止
        Assert.True(result.Spans.Count >= 1);
        Assert.True(result.Spans.Count <= 2);
    }

    [Fact]
    public void Build_RespectsMaxSpans()
    {
        var spans = Enumerable.Range(0, 50)
            .Select(i => Span($"s{i}", i == 0 ? null : "s0", i, 1))
            .ToArray();

        var result = TraceTreeBuilder.Build(spans, maxSpans: 10);

        Assert.Equal(10, result.Spans.Count);
        Assert.True(result.Truncated);
    }

    [Fact]
    public void Build_ClockSkew_ClampsOffsetToZero()
    {
        var spans = new[]
        {
            Span("root", null, 0, 100),
            // 子节点开始时间早于根（时钟倒挂）
            Span("skewed", "root", -50, 10),
        };

        var result = TraceTreeBuilder.Build(spans);

        Assert.All(result.Spans, static s => Assert.True(s.OffsetUs >= 0));
    }

    [Fact]
    public void Build_Empty_ReturnsEmpty()
    {
        var result = TraceTreeBuilder.Build([]);

        Assert.Empty(result.Spans);
        Assert.Equal(0, result.TotalDurationUs);
    }

    [Fact]
    public void Build_MultipleRoots_SortedByStartTime()
    {
        var spans = new[]
        {
            Span("late", null, 50, 10),
            Span("early", null, 0, 10),
        };

        var result = TraceTreeBuilder.Build(spans);

        Assert.Equal(["early", "late"], result.Spans.Select(static s => s.SpanId));
    }

    [Fact]
    public void Build_CollectsServicesAndErrors()
    {
        var spans = new[]
        {
            Span("root", null, 0, 100, "order-api"),
            Span("child", "root", 10, 10, "pay-api", "Error"),
        };

        var result = TraceTreeBuilder.Build(spans);

        Assert.Equal(["order-api", "pay-api"], result.Services);
        Assert.Equal(1, result.ErrorCount);
        Assert.True(result.Spans.Single(static s => s.SpanId == "child").HasError);
    }

    [Fact]
    public void Build_PathContainsAncestors()
    {
        var spans = new[]
        {
            Span("root", null, 0, 100),
            Span("a", "root", 10, 40),
            Span("a1", "a", 12, 10),
        };

        var result = TraceTreeBuilder.Build(spans);

        Assert.Equal("root/a/a1", result.Spans.Single(static s => s.SpanId == "a1").Path);
    }

    [Fact]
    public void FindRoot_PicksEarliestRootSpan()
    {
        var spans = new[]
        {
            Span("late", null, 50, 10),
            Span("early", null, 0, 10),
            Span("child", "early", 5, 1),
        };

        var root = TraceTreeBuilder.FindRoot(spans);

        Assert.NotNull(root);
        Assert.Equal("early", root!.SpanId);
    }

    [Fact]
    public void FindRoot_ReturnsNullWithoutRoot()
    {
        Assert.Null(TraceTreeBuilder.FindRoot([Span("a", "missing", 0, 1)]));
    }

    private static TraceSpanRow Span(
        string spanId,
        string? parentSpanId,
        double startOffsetMs,
        double durationMs,
        string service = "svc",
        string status = "Ok") => new(
        "trace1",
        spanId,
        parentSpanId,
        service,
        $"op-{spanId}",
        "Internal",
        Base.AddMilliseconds(startOffsetMs),
        Base.AddMilliseconds(startOffsetMs + durationMs),
        (long)(durationMs * 1000),
        status,
        null,
        null,
        null);
}
