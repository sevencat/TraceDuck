using TraceDuck.Core.Query;
using TraceDuck.Core.Storage;
using TraceDuck.Core.Telemetry;
using TraceDuck.Core.Time;
using TraceDuck.Query.Blite;
using TraceDuck.Storage;
using TraceDuck.Storage.Blite;
using TraceDuck.Storage.Meta;

namespace TraceDuck.UnitTests;

/// <summary>
/// BLite 版链路与元数据查询。设计文档 §8.4 ~ §8.6、§9.7。
/// <para>
/// 与对拍测试互补：这里验证翻页、缓存、缺失日期、Tag 候选上限等"SQLite 实现自身"的行为。
/// </para>
/// </summary>
public sealed class BliteTraceQueryTests : IDisposable
{
    private static readonly TimeRange Range = TimeRange.Create(
        new DateTime(2026, 12, 13, 9, 0, 0, DateTimeKind.Utc),
        new DateTime(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc),
        7);

    private readonly string _root;
    private readonly SqliteMetaStore _meta;
    private readonly BliteDayStore _store;
    private readonly BliteTelemetryWriter _writer;
    private readonly BliteTraceQueryStore _traces;
    private readonly BliteMetadataQueryStore _metadata;

    public BliteTraceQueryTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "traceduck-blite-trace", Guid.NewGuid().ToString("N"));
        var paths = new StoragePaths(_root);
        paths.EnsureCreated();

        _meta = new SqliteMetaStore(Path.Combine(paths.MetaDirectory, "system.sqlite"));
        _store = new BliteDayStore(paths, _meta);
        _writer = new BliteTelemetryWriter(_store, _meta);

        var limits = new QueryLimits();
        _traces = new BliteTraceQueryStore(_store, limits);
        _metadata = new BliteMetadataQueryStore(_store);
    }

    [Fact]
    public async Task Search_ReturnsNewestFirst_AndPagesWithCursor()
    {
        await SeedAsync();

        var first = await _traces.SearchAsync(Range, new TraceQueryFilters(), 2, null, true, CancellationToken.None);

        Assert.Equal(3, first.Total);
        Assert.Equal(2, first.Items.Count);
        Assert.True(first.HasMore);
        Assert.NotNull(first.NextCursor);
        // 倒序：开始时间最晚的在前
        Assert.Equal("trace-3", first.Items[0].TraceId);
        Assert.Equal("trace-2", first.Items[1].TraceId);

        var second = await _traces.SearchAsync(
            Range, new TraceQueryFilters(), 2, first.NextCursor, true, CancellationToken.None);

        Assert.Single(second.Items);
        Assert.Equal("trace-1", second.Items[0].TraceId);
        Assert.False(second.HasMore);
        Assert.Null(second.NextCursor);
    }

    [Fact]
    public async Task Search_FiltersByRootServiceAndError()
    {
        await SeedAsync();

        var byService = await _traces.SearchAsync(
            Range, new TraceQueryFilters { RootService = "gateway" }, 10, null, true, CancellationToken.None);

        Assert.All(byService.Items, static i => Assert.Equal("gateway", i.RootService));

        var onlyError = await _traces.SearchAsync(
            Range, new TraceQueryFilters { OnlyError = true }, 10, null, true, CancellationToken.None);

        Assert.All(onlyError.Items, static i => Assert.True(i.HasError));
        Assert.NotEmpty(onlyError.Items);
    }

    [Fact]
    public async Task Search_FiltersByMinDuration()
    {
        await SeedAsync();

        var result = await _traces.SearchAsync(
            Range, new TraceQueryFilters { MinDurationUs = 100_000 }, 10, null, true, CancellationToken.None);

        Assert.All(result.Items, static i => Assert.True(i.DurationUs >= 100_000));
    }

    [Fact]
    public async Task Search_TagFilterMatchesSpanAttributes()
    {
        await SeedAsync();

        var match = await _traces.SearchAsync(
            Range,
            new TraceQueryFilters { Tag = new AttributeFilter("order.id", AttributeOperator.Eq, "ORD-1") },
            10,
            null,
            true,
            CancellationToken.None);

        Assert.NotEmpty(match.Items);
        Assert.Contains(match.Warnings, static w => w.Contains("Tag 过滤", StringComparison.Ordinal));

        var none = await _traces.SearchAsync(
            Range,
            new TraceQueryFilters { Tag = new AttributeFilter("order.id", AttributeOperator.Eq, "ORD-NOPE") },
            10,
            null,
            true,
            CancellationToken.None);

        Assert.Empty(none.Items);

        // 非法属性键直接判空，不拼 SQL
        var invalid = await _traces.SearchAsync(
            Range,
            new TraceQueryFilters { Tag = new AttributeFilter("bad\"key", AttributeOperator.Eq, "x") },
            10,
            null,
            true,
            CancellationToken.None);

        Assert.Empty(invalid.Items);
    }

    [Fact]
    public async Task Search_EmptyWhenNoDayFile()
    {
        var result = await _traces.SearchAsync(
            TimeRange.Create(
                new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                new DateTime(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc),
                7),
            new TraceQueryFilters(),
            10,
            null,
            true,
            CancellationToken.None);

        Assert.Empty(result.Items);
        Assert.Equal(0, result.Total);
    }

    [Fact]
    public async Task Detail_MissingTraceReturnsNull()
    {
        await SeedAsync();

        var detail = await _traces.GetDetailAsync("trace-nope", null, null, 7, CancellationToken.None);

        Assert.Null(detail);
    }

    [Fact]
    public async Task Detail_BuildsTreeWithChildrenAndErrors()
    {
        await SeedAsync();

        var from = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
        var to = new DateTime(2026, 12, 13, 11, 0, 0, DateTimeKind.Utc);
        var detail = await _traces.GetDetailAsync("trace-1", from, to, 7, CancellationToken.None);

        Assert.NotNull(detail);
        Assert.Equal(2, detail.SpanCount);
        Assert.Equal(1, detail.ErrorCount);
        Assert.Equal("gateway", detail.RootService);

        // 根在前，子节点 depth=1 且带 HasChildren 标记
        Assert.Equal("s-root", detail.Spans[0].SpanId);
        Assert.Equal(0, detail.Spans[0].Depth);
        Assert.True(detail.Spans[0].HasChildren);
        Assert.Equal(1, detail.Spans[1].Depth);
        Assert.Equal("s-child", detail.Spans[1].SpanId);
        Assert.True(detail.Spans[1].HasError);
    }

    [Fact]
    public async Task Detail_IncludesRelatedLogs()
    {
        await SeedAsync();

        var from = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
        var to = new DateTime(2026, 12, 13, 11, 0, 0, DateTimeKind.Utc);
        var detail = await _traces.GetDetailAsync("trace-1", from, to, 7, CancellationToken.None);

        Assert.NotNull(detail);
        Assert.Equal(2, detail.Logs.Count);
        Assert.All(detail.Logs, static l => Assert.Equal("trace-1", l.TraceId));
        // 关联日志按时间升序
        Assert.True(detail.Logs[0].Timestamp <= detail.Logs[1].Timestamp);
    }

    [Fact]
    public async Task Metadata_AggregatesServicesEnvironmentsOperations()
    {
        await SeedAsync();

        var result = await _metadata.QueryAsync(Range, withOperations: true, null, 50, CancellationToken.None);

        // 日志侧与 Span 侧合并：gateway + pay
        Assert.Equal(2, result.Services.Count);
        Assert.All(result.Services, static s => Assert.True(s.Count > 0));
        Assert.Equal(["prod"], result.Environments.Select(static e => e.Name));
        Assert.NotEmpty(result.Operations);
        Assert.Single(result.ScannedDays);
    }

    [Fact]
    public async Task Metadata_FiltersOperationsByService()
    {
        await SeedAsync();

        var result = await _metadata.QueryAsync(Range, withOperations: true, "gateway", 50, CancellationToken.None);

        // 只剩 gateway 的两个操作，pay 的 ChargeCard 被排除
        Assert.Equal(2, result.Operations.Count);
        Assert.Equal(
            ["GET /", "GET /late"],
            result.Operations.Select(static o => o.Name).OrderBy(static n => n, StringComparer.Ordinal));
        Assert.DoesNotContain(result.Operations, static o => o.Name == "ChargeCard");
    }

    [Fact]
    public async Task Metadata_CachesRepeatedQueries()
    {
        await SeedAsync();

        var first = await _metadata.QueryAsync(Range, withOperations: true, null, 50, CancellationToken.None);

        // 写入新数据后，缓存未失效时不重复聚合
        await _writer.WriteSpansAsync(
            [Span("trace-new", "n-root", null, "cache-probe", "GET /cache", new DateTime(2026, 12, 13, 10, 30, 0, DateTimeKind.Utc), 10, SpanStatus.Ok)],
            CancellationToken.None);

        var cached = await _metadata.QueryAsync(Range, withOperations: true, null, 50, CancellationToken.None);
        Assert.Equal(first.Services.Count, cached.Services.Count);

        _metadata.Invalidate();

        var refreshed = await _metadata.QueryAsync(Range, withOperations: true, null, 50, CancellationToken.None);
        Assert.Contains(refreshed.Services, static s => s.Name == "cache-probe");
    }

    [Fact]
    public async Task Metadata_EmptyWhenNoDayFile()
    {
        var result = await _metadata.QueryAsync(
            TimeRange.Create(
                new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                new DateTime(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc),
                7),
            withOperations: true,
            null,
            50,
            CancellationToken.None);

        Assert.Empty(result.Services);
        Assert.Empty(result.Operations);
    }

    // ---------------- 数据 ----------------

    private async Task SeedAsync()
    {
        var start = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);

        var spans = new List<SpanEntry>
        {
            Span("trace-1", "s-root", null, "gateway", "GET /", start, 100, SpanStatus.Ok),
            Span("trace-1", "s-child", "s-root", "pay", "ChargeCard", start.AddMilliseconds(10), 20, SpanStatus.Error),
            Span("trace-2", "t2-root", null, "pay", "POST /pay", start.AddMinutes(5), 50, SpanStatus.Ok),
            Span("trace-3", "t3-root", null, "gateway", "GET /late", start.AddMinutes(30), 300, SpanStatus.Ok),
        };

        var logs = new List<LogEntry>
        {
            Log("trace-1", "s-root", start, "root log", "gateway"),
            Log("trace-1", "s-child", start.AddMilliseconds(12), "child log", "pay", TelemetryLevel.Error),
            Log("trace-2", "t2-root", start.AddMinutes(5), "pay log", "pay"),
        };

        await _writer.WriteSpansAsync(spans, CancellationToken.None);
        await _writer.WriteLogsAsync(logs, CancellationToken.None);
    }

    private static SpanEntry Span(
        string traceId,
        string spanId,
        string? parentSpanId,
        string service,
        string operation,
        DateTime start,
        int durationMs,
        SpanStatus status) => new()
    {
        TraceId = traceId,
        SpanId = spanId,
        ParentSpanId = parentSpanId,
        ServiceName = service,
        Environment = "prod",
        OperationName = operation,
        Kind = SpanKind.Server,
        StartTime = start,
        EndTime = start.AddMilliseconds(durationMs),
        DurationUs = durationMs * 1000L,
        Status = status,
        Attributes = new Dictionary<string, string> { ["order.id"] = "ORD-1" },
    };

    private static LogEntry Log(
        string traceId,
        string spanId,
        DateTime timestamp,
        string message,
        string service,
        TelemetryLevel level = TelemetryLevel.Info) => new()
    {
        LogId = Guid.NewGuid(),
        Timestamp = timestamp,
        ServiceName = service,
        Environment = "prod",
        Level = level,
        Message = message,
        TraceId = traceId,
        SpanId = spanId,
    };

    public void Dispose()
    {
        _writer.Dispose();
        _store.Dispose();
        _meta.Dispose();

        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // 临时目录清理失败不影响结论
        }
    }
}
