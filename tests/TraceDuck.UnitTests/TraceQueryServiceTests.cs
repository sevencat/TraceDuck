using TraceDuck.Core.Query;
using TraceDuck.Core.Telemetry;
using TraceDuck.Core.Time;
using TraceDuck.Query;
using TraceDuck.Storage;
using TraceDuck.Storage.Writers;

namespace TraceDuck.UnitTests;

/// <summary>链路查询：列表、详情、建树、关联日志、Tag 过滤。设计文档 §8.4、§8.5。</summary>
public sealed class TraceQueryServiceTests : IAsyncLifetime
{
    private static readonly DateTime Base = new(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "traceduck-traceq", Guid.NewGuid().ToString("N"));

    private StorageEnvironment _environment = null!;
    private TelemetryWriter _writer = null!;
    private TraceQueryService _service = null!;

    private string _normalTrace = string.Empty;
    private string _errorTrace = string.Empty;

    public async Task InitializeAsync()
    {
        _environment = StorageEnvironment.Open(new StorageOptions { DataDir = _root }, AppContext.BaseDirectory);
        _writer = new TelemetryWriter(_environment.DayFiles, _environment.Meta);
        _service = new TraceQueryService(new QueryRouter(_environment.DayFiles), new QueryLimits());
        await SeedAsync();
    }

    public Task DisposeAsync()
    {
        _writer.Dispose();
        _environment.Dispose();

        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // 清理失败不影响结论
        }

        return Task.CompletedTask;
    }

    private async Task SeedAsync()
    {
        _normalTrace = new string('a', 32);
        _errorTrace = new string('b', 32);
        var slowTrace = new string('c', 32);

        var spans = new List<SpanEntry>
        {
            // 正常链路：root(100ms) → db(30ms) + pay(50ms)，跨 3 层
            Span(_normalTrace, "a-root", null, 0, 100, "order-api", "POST /orders", SpanStatus.Ok),
            Span(_normalTrace, "a-db", "a-root", 10, 30, "db", "SELECT orders", SpanStatus.Ok),
            Span(_normalTrace, "a-pay", "a-root", 50, 50, "pay-api", "HTTP pay", SpanStatus.Ok, orderId: "ORD-1"),
            Span(_normalTrace, "a-pay-child", "a-pay", 55, 10, "pay-api", "sign", SpanStatus.Ok),

            // 错误链路：root(200ms) → child(error)
            Span(_errorTrace, "b-root", null, 200, 200, "order-api", "POST /orders", SpanStatus.Error),
            Span(_errorTrace, "b-child", "b-root", 210, 20, "pay-api", "charge", SpanStatus.Error, orderId: "ORD-2"),

            // 慢链路，用于耗时过滤
            Span(slowTrace, "c-root", null, 400, 1500, "inventory-api", "GET /stock", SpanStatus.Ok),
        };

        var logs = new List<LogEntry>
        {
            Log(Base.AddMilliseconds(15), "order-api", TelemetryLevel.Info, "query executed", _normalTrace, "a-db"),
            Log(Base.AddMilliseconds(60), "pay-api", TelemetryLevel.Error, "payment failed", _normalTrace, "a-pay"),
            Log(Base.AddMilliseconds(215), "pay-api", TelemetryLevel.Error, "charge declined", _errorTrace, "b-child"),
            // 没有 trace_id 的日志，不应出现在链路关联日志里
            Log(Base.AddMilliseconds(20), "order-api", TelemetryLevel.Info, "unrelated", null, null),
        };

        await _writer.WriteLogsAsync(logs, CancellationToken.None);
        await _writer.WriteSpansAsync(spans, CancellationToken.None);
    }

    private static SpanEntry Span(
        string traceId,
        string spanId,
        string? parentSpanId,
        int startOffsetMs,
        int durationMs,
        string service,
        string operation,
        SpanStatus status,
        string? orderId = null) => new()
    {
        TraceId = traceId,
        SpanId = spanId,
        ParentSpanId = parentSpanId,
        ServiceName = service,
        OperationName = operation,
        Kind = parentSpanId is null ? SpanKind.Server : SpanKind.Internal,
        StartTime = Base.AddMilliseconds(startOffsetMs),
        EndTime = Base.AddMilliseconds(startOffsetMs + durationMs),
        DurationUs = durationMs * 1000L,
        Status = status,
        Attributes = orderId is null ? null : new Dictionary<string, string> { ["order.id"] = orderId },
    };

    private static LogEntry Log(
        DateTime timestamp,
        string service,
        TelemetryLevel level,
        string message,
        string? traceId,
        string? spanId) => new()
    {
        LogId = UuidV7.NewGuid(timestamp),
        Timestamp = timestamp,
        ServiceName = service,
        Level = level,
        Message = message,
        TraceId = traceId,
        SpanId = spanId,
    };

    private static TimeRange Range(DateTime from, DateTime to) => TimeRange.Create(from, to, 7);

    private Task<TraceSearchResult> SearchAsync(
        TraceQueryFilters? filters = null,
        int pageSize = 50) =>
        _service.SearchAsync(
            Range(Base, Base.AddMinutes(10)),
            filters ?? new TraceQueryFilters(),
            pageSize,
            null,
            descending: true,
            CancellationToken.None);

    // ---------------- 列表 ----------------

    [Fact]
    public async Task Search_ReturnsAllTracesOrderedByStartDescending()
    {
        var result = await SearchAsync();

        Assert.Equal(3, result.Total);
        Assert.Equal(3, result.Items.Count);

        // 倒序：开始时间最晚的在前（slowTrace 在 400ms）
        Assert.Equal(new string('c', 32), result.Items[0].TraceId);
        Assert.Equal(new string('a', 32), result.Items[^1].TraceId);
    }

    [Fact]
    public async Task Search_FillsCountsFromSummaryTable()
    {
        var result = await SearchAsync();
        var normal = result.Items.Single(static i => i.TraceId.StartsWith('a'));

        Assert.Equal(4, normal.SpanCount);
        Assert.Equal(0, normal.ErrorCount);
        Assert.False(normal.HasError);
        Assert.Equal("order-api", normal.RootService);
        Assert.Equal("POST /orders", normal.RootOperation);
        Assert.Equal(100_000, normal.DurationUs);

        var error = result.Items.Single(static i => i.TraceId.StartsWith('b'));

        Assert.Equal(2, error.SpanCount);
        Assert.Equal(2, error.ErrorCount);
        Assert.True(error.HasError);
    }

    [Fact]
    public async Task Search_FiltersOnlyError()
    {
        var result = await SearchAsync(new TraceQueryFilters { OnlyError = true });

        var item = Assert.Single(result.Items);
        Assert.Equal(new string('b', 32), item.TraceId);
    }

    [Fact]
    public async Task Search_FiltersByMinDuration()
    {
        // 正常链路 100ms、错误链路 200ms、慢链路 1.5s；门槛取 150ms 只留后两条
        var result = await SearchAsync(new TraceQueryFilters { MinDurationUs = 150_000 });

        Assert.Equal(2, result.Total);
        Assert.DoesNotContain(result.Items, static i => i.TraceId.StartsWith('a'));
        Assert.All(result.Items, static i => Assert.True(i.DurationUs >= 150_000));
    }

    [Fact]
    public async Task Search_FiltersByRootService()
    {
        var result = await SearchAsync(new TraceQueryFilters { RootService = "inventory-api" });

        var item = Assert.Single(result.Items);
        Assert.Equal("GET /stock", item.RootOperation);
    }

    [Fact]
    public async Task Search_FiltersByOperation()
    {
        var result = await SearchAsync(new TraceQueryFilters { RootOperation = "POST /orders" });

        Assert.Equal(2, result.Total);
    }

    [Fact]
    public async Task Search_EmptyWindow_ReturnsNothing()
    {
        var result = await _service.SearchAsync(
            Range(Base.AddHours(5), Base.AddHours(6)),
            new TraceQueryFilters(),
            50,
            null,
            descending: true,
            CancellationToken.None);

        Assert.Empty(result.Items);
        Assert.Equal(0, result.Total);

        // 日文件存在时仍会扫描（分区为空），这是预期行为：路由按"有没有文件"决定，不按"有没有数据"
        Assert.Single(result.ScannedDays);
    }

    [Fact]
    public async Task Search_DayWithoutFile_ReportsNoScannedDays()
    {
        var range = Range(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc));

        var result = await _service.SearchAsync(
            range,
            new TraceQueryFilters(),
            50,
            null,
            descending: true,
            CancellationToken.None);

        Assert.Empty(result.Items);
        Assert.Empty(result.ScannedDays);
    }

    [Fact]
    public async Task Search_Pagination_IsStable()
    {
        var first = await SearchAsync(pageSize: 2);

        Assert.Equal(2, first.Items.Count);
        Assert.True(first.HasMore);
        Assert.NotNull(first.NextCursor);

        var second = await _service.SearchAsync(
            Range(Base, Base.AddMinutes(10)),
            new TraceQueryFilters(),
            2,
            first.NextCursor,
            descending: true,
            CancellationToken.None);

        var firstIds = first.Items.Select(static i => i.TraceId).ToHashSet(StringComparer.Ordinal);
        var secondIds = second.Items.Select(static i => i.TraceId).ToHashSet(StringComparer.Ordinal);

        Assert.Empty(firstIds.Intersect(secondIds, StringComparer.Ordinal));
    }

    [Fact]
    public async Task Search_ByTag_MatchesSpanAttribute()
    {
        var result = await SearchAsync(new TraceQueryFilters
        {
            Tag = new AttributeFilter("order.id", AttributeOperator.Eq, "ORD-2"),
        });

        var item = Assert.Single(result.Items);
        Assert.Equal(new string('b', 32), item.TraceId);
        Assert.Contains(result.Warnings, static w => w.Contains("Tag", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Search_ByTag_NoMatch_ReturnsEmpty()
    {
        var result = await SearchAsync(new TraceQueryFilters
        {
            Tag = new AttributeFilter("order.id", AttributeOperator.Eq, "NOPE"),
        });

        Assert.Empty(result.Items);
    }

    // ---------------- 详情 ----------------

    [Fact]
    public async Task Detail_BuildsTreeAndRelatedLogs()
    {
        var detail = await _service.GetDetailAsync(
            _normalTrace,
            Base.AddMinutes(-1),
            Base.AddMinutes(5),
            7,
            CancellationToken.None);

        Assert.NotNull(detail);
        Assert.Equal(4, detail!.SpanCount);
        Assert.Equal(0, detail.ErrorCount);
        Assert.Equal("order-api", detail.RootService);
        Assert.Equal("POST /orders", detail.RootOperation);
        Assert.Equal(100_000, detail.TotalDurationUs);
        Assert.Equal(["db", "order-api", "pay-api"], detail.Services);
        Assert.False(detail.Incomplete);
        Assert.Equal(0, detail.OrphanCount);

        // 建树顺序：root → db → pay → pay-child（同级按开始时间）
        Assert.Equal("a-root", detail.Spans[0].SpanId);
        Assert.Equal(0, detail.Spans[0].Depth);
        Assert.Equal(1, detail.Spans[1].Depth);
        Assert.Equal("a-pay", detail.Spans[2].SpanId);
        Assert.Equal(2, detail.Spans[3].Depth);

        // 关联日志：只有带该 trace_id 的两条
        Assert.Equal(2, detail.Logs.Count);
        Assert.All(detail.Logs, static l => Assert.Equal("a".PadRight(32, 'a').Length, l.TraceId!.Length));
        Assert.Contains(detail.Logs, static l => l.MessagePreview == "query executed");
        Assert.DoesNotContain(detail.Logs, static l => l.MessagePreview == "unrelated");
    }

    [Fact]
    public async Task Detail_ComputesOffsets()
    {
        var detail = await _service.GetDetailAsync(_normalTrace, null, null, 7, CancellationToken.None);

        Assert.NotNull(detail);

        var pay = detail!.Spans.Single(static s => s.SpanId == "a-pay");

        Assert.Equal(50_000, pay.OffsetUs);
        Assert.Equal(50_000, pay.DurationUs);
    }

    [Fact]
    public async Task Detail_MarkedIncompleteWhenRootMissing()
    {
        // 单独写一条只有子 Span 的链路
        var orphanTrace = new string('d', 32);

        await _writer.WriteSpansAsync(
            [Span(orphanTrace, "d-child", "missing-parent", 500, 10, "svc", "op", SpanStatus.Ok)],
            CancellationToken.None);

        var detail = await _service.GetDetailAsync(orphanTrace, null, null, 7, CancellationToken.None);

        Assert.NotNull(detail);
        Assert.Equal(1, detail!.OrphanCount);
        Assert.Contains(detail.Warnings, static w => w.Contains("父节点", StringComparison.Ordinal));
        Assert.True(detail.RootService is null || detail.RootService == "svc");
    }

    [Fact]
    public async Task Detail_UnknownTrace_ReturnsNull()
    {
        var detail = await _service.GetDetailAsync(new string('f', 32), null, null, 7, CancellationToken.None);

        Assert.Null(detail);
    }

    [Fact]
    public async Task Detail_ErrorTraceMarksHasError()
    {
        var detail = await _service.GetDetailAsync(
            _errorTrace,
            Base.AddMinutes(-1),
            Base.AddMinutes(5),
            7,
            CancellationToken.None);

        Assert.NotNull(detail);
        Assert.Equal(2, detail!.ErrorCount);
        Assert.All(detail.Spans, static s => Assert.True(s.HasError));
        Assert.All(detail.Spans, static s => Assert.Equal("Error", s.Status));
    }

    [Fact]
    public async Task Detail_WithoutHint_FallsBackToRetentionScan()
    {
        var detail = await _service.GetDetailAsync(_normalTrace, null, null, 7, CancellationToken.None);

        Assert.NotNull(detail);
        Assert.Equal(4, detail!.SpanCount);
    }
}
