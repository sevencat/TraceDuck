using TraceDuck.Core.Query;
using TraceDuck.Core.Telemetry;
using TraceDuck.Core.Time;
using TraceDuck.Query;
using TraceDuck.Storage;
using TraceDuck.Storage.Writers;

namespace TraceDuck.UnitTests;

/// <summary>日志检索：过滤、分页、直方图、facets、详情。设计文档 §8.3。</summary>
public sealed class LogQueryServiceTests : IAsyncLifetime
{
    private static readonly DateTime Base = new(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "traceduck-query", Guid.NewGuid().ToString("N"));

    private StorageEnvironment _environment = null!;
    private TelemetryWriter _writer = null!;
    private LogQueryService _service = null!;

    public async Task InitializeAsync()
    {
        _environment = StorageEnvironment.Open(new StorageOptions { DataDir = _root }, AppContext.BaseDirectory);
        _writer = new TelemetryWriter(_environment.DayFiles, _environment.Meta);
        _service = new LogQueryService(new QueryRouter(_environment.DayFiles), new QueryLimits());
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

    // ---------------- 播种 ----------------

    private async Task SeedAsync()
    {
        var logs = new List<LogEntry>
        {
            Log(Base.AddSeconds(1), "order-api", TelemetryLevel.Info, "create order ok", orderId: "ORD-1"),
            Log(Base.AddSeconds(2), "order-api", TelemetryLevel.Error, "create order failed: timeout", orderId: "ORD-2", exception: "System.TimeoutException: boom"),
            Log(Base.AddSeconds(3), "pay-api", TelemetryLevel.Warn, "payment slow", orderId: "ORD-3"),
            Log(Base.AddSeconds(4), "pay-api", TelemetryLevel.Info, "payment ok", orderId: "ORD-4"),
            Log(Base.AddSeconds(5), "inventory-api", TelemetryLevel.Debug, "stock check", orderId: "ORD-5"),

            // 昨天的一条，用于验证跨天与按天裁剪
            Log(new DateTime(2026, 12, 12, 23, 0, 0, DateTimeKind.Utc), "order-api", TelemetryLevel.Fatal, "yesterday crash", null),
        };

        await _writer.WriteLogsAsync(logs, CancellationToken.None);
    }

    private static LogEntry Log(
        DateTime timestamp,
        string service,
        TelemetryLevel level,
        string message,
        string? orderId,
        string? exception = null,
        string? traceId = null) => new()
    {
        LogId = UuidV7.NewGuid(timestamp),
        Timestamp = timestamp,
        ServiceName = service,
        Level = level,
        Message = message,
        Exception = exception,
        TraceId = traceId,
        Attributes = orderId is null ? null : new Dictionary<string, string> { ["order.id"] = orderId },
        Environment = "prod",
    };

    private static TimeRange Range(DateTime from, DateTime to) => TimeRange.Create(from, to, 7);

    // ---------------- 基本检索 ----------------

    [Fact]
    public async Task Search_ReturnsAllInWindow_OrderedDescending()
    {
        var result = await SearchAsync(Range(Base, Base.AddMinutes(10)));

        Assert.Equal(5, result.Total);
        Assert.Equal(5, result.Items.Count);
        Assert.True(result.TotalIsExact);

        // 倒序：最新在前
        Assert.Equal("stock check", result.Items[0].MessagePreview);
        Assert.Equal("create order ok", result.Items[^1].MessagePreview);

        // 只有那条 Error 带异常堆栈
        Assert.Equal(1, result.Items.Count(static item => item.HasException));
    }

    [Fact]
    public async Task Search_Ascending_ReversesOrder()
    {
        var result = await _service.SearchAsync(
            Range(Base, Base.AddMinutes(10)),
            new LogQueryFilters(),
            100,
            null,
            descending: false,
            0,
            [],
            CancellationToken.None);

        Assert.Equal("create order ok", result.Items[0].MessagePreview);
        Assert.Equal("stock check", result.Items[^1].MessagePreview);
    }

    [Fact]
    public async Task Search_FiltersByService()
    {
        var result = await SearchAsync(
            Range(Base, Base.AddMinutes(10)),
            new LogQueryFilters { Services = ["pay-api"] });

        Assert.Equal(2, result.Total);
        Assert.All(result.Items, static item => Assert.Equal("pay-api", item.Service));
    }

    [Fact]
    public async Task Search_FiltersByMultipleLevels()
    {
        var result = await SearchAsync(
            Range(Base, Base.AddMinutes(10)),
            new LogQueryFilters { Levels = ["Error", "Fatal", "Warn"] });

        Assert.Equal(2, result.Total);
        Assert.All(result.Items, static item => Assert.Contains(item.Level, new[] { "Error", "Warn" }));
    }

    [Fact]
    public async Task Search_KeywordMatchesMessageAndException()
    {
        var result = await SearchAsync(
            Range(Base, Base.AddMinutes(10)),
            new LogQueryFilters { Keyword = "timeout" });

        Assert.Equal(1, result.Total);
        Assert.True(result.Items[0].HasException);
    }

    [Fact]
    public async Task Search_KeywordTreatsPercentAsLiteral()
    {
        // 库里没有含 "%" 的日志；如果 % 被当成通配符，这里会匹配到全部
        var result = await SearchAsync(
            Range(Base, Base.AddMinutes(10)),
            new LogQueryFilters { Keyword = "%" });

        Assert.Equal(0, result.Total);
    }

    [Fact]
    public async Task Search_AttributeFilter_UsesQuotedJsonPath()
    {
        var result = await SearchAsync(
            Range(Base, Base.AddMinutes(10)),
            new LogQueryFilters
            {
                Attributes = [new AttributeFilter("order.id", AttributeOperator.Eq, "ORD-2")],
            });

        Assert.Equal(1, result.Total);
        Assert.Equal("create order failed: timeout", result.Items[0].MessagePreview);
        Assert.Equal("ORD-2", result.Items[0].Attributes!["order.id"]);
    }

    [Fact]
    public async Task Search_AttributeContains()
    {
        var result = await SearchAsync(
            Range(Base, Base.AddMinutes(10)),
            new LogQueryFilters
            {
                Attributes = [new AttributeFilter("order.id", AttributeOperator.Contains, "ORD-")],
            });

        Assert.Equal(5, result.Total);
    }

    [Fact]
    public async Task Search_CombinedFilters_AreAnded()
    {
        var result = await SearchAsync(
            Range(Base, Base.AddMinutes(10)),
            new LogQueryFilters
            {
                Services = ["order-api"],
                Levels = ["Error"],
                Keyword = "timeout",
            });

        Assert.Equal(1, result.Total);
    }

    [Fact]
    public async Task Search_EmptyWindow_ReturnsNothing()
    {
        var result = await SearchAsync(Range(Base.AddHours(5), Base.AddHours(6)));

        Assert.Equal(0, result.Total);
        Assert.Empty(result.Items);
    }

    [Fact]
    public async Task Search_OutsideRetention_ReturnsNothing()
    {
        var result = await SearchAsync(Range(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc)));

        Assert.Equal(0, result.Total);
        Assert.Empty(result.ScannedDays);
    }

    // ---------------- 跨天 ----------------

    [Fact]
    public async Task Search_AcrossMidnight_ReturnsBothDays()
    {
        var result = await SearchAsync(Range(
            new DateTime(2026, 12, 12, 22, 0, 0, DateTimeKind.Utc),
            Base.AddMinutes(10)));

        Assert.Equal(6, result.Total);
        Assert.Equal(2, result.ScannedDays.Count);
        Assert.Contains("20261212", result.ScannedDays);
        Assert.Contains("20261213", result.ScannedDays);
    }

    // ---------------- 分页 ----------------

    [Fact]
    public async Task Search_Pagination_IsStableAndComplete()
    {
        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;

        do
        {
            var page = await _service.SearchAsync(
                Range(Base, Base.AddMinutes(10)),
                new LogQueryFilters(),
                2,
                cursor,
                descending: true,
                0,
                [],
                CancellationToken.None);

            seen.AddRange(page.Items.Select(static i => i.LogId.ToString("D")));
            cursor = page.NextCursor;
            pages++;

            Assert.True(pages < 10, "分页未终止");
        }
        while (cursor is not null);

        Assert.Equal(5, seen.Count);
        Assert.Equal(5, seen.Distinct().Count());
        Assert.Equal(3, pages);
    }

    [Fact]
    public async Task Search_LastPage_HasNoNextCursor()
    {
        var result = await SearchAsync(Range(Base, Base.AddMinutes(10)), pageSize: 100);

        Assert.False(result.HasMore);
        Assert.Null(result.NextCursor);
    }

    // ---------------- 直方图 ----------------

    [Fact]
    public async Task Search_Histogram_CoversAllRows()
    {
        var result = await _service.SearchAsync(
            Range(Base, Base.AddMinutes(10)),
            new LogQueryFilters(),
            100,
            null,
            descending: true,
            30,
            [],
            CancellationToken.None);

        Assert.NotEmpty(result.Histogram);
        Assert.Equal(5, result.Histogram.Sum(static b => b.Count));
        Assert.Equal(1, result.Histogram.Sum(static b => b.ErrorCount));
        Assert.All(result.Histogram, static b => Assert.True(b.To > b.From));
    }

    // ---------------- facets ----------------

    [Fact]
    public async Task Search_Facets_CountExcludingOwnDimension()
    {
        var result = await _service.SearchAsync(
            Range(Base, Base.AddMinutes(10)),
            new LogQueryFilters { Services = ["order-api"] },
            100,
            null,
            descending: true,
            0,
            ["service", "level"],
            CancellationToken.None);

        // service facet 不受自身筛选影响：应能看到所有服务
        var serviceFacet = result.Facets["service"];
        Assert.Contains(serviceFacet, static v => v.Value == "pay-api");
        Assert.Contains(serviceFacet, static v => v.Value == "order-api");

        // level facet 受 service 筛选影响：只有 order-api 的两个级别
        var levelFacet = result.Facets["level"];
        Assert.Equal(2, levelFacet.Count);
        Assert.Contains(levelFacet, static v => v.Value == "Error");
    }

    [Fact]
    public async Task Search_Facets_SortedByCountDescending()
    {
        var result = await _service.SearchAsync(
            Range(Base, Base.AddMinutes(10)),
            new LogQueryFilters(),
            100,
            null,
            descending: true,
            0,
            ["service"],
            CancellationToken.None);

        var counts = result.Facets["service"].Select(static v => v.Count).ToArray();

        Assert.Equal(counts.OrderByDescending(static c => c), counts);
        Assert.Equal(2, result.Facets["service"][0].Count);
    }

    // ---------------- 详情 ----------------

    [Fact]
    public async Task GetDetail_ReturnsFullTextAndException()
    {
        var all = await SearchAsync(Range(Base, Base.AddMinutes(10)));
        var target = all.Items.Single(static i => i.HasException);

        var detail = await _service.GetDetailAsync(target.LogId, target.Timestamp, CancellationToken.None);

        Assert.NotNull(detail);
        Assert.Equal(target.LogId, detail!.LogId);
        Assert.Equal("create order failed: timeout", detail.Message);
        Assert.Contains("TimeoutException", detail.Exception!, StringComparison.Ordinal);
        Assert.Equal("prod", detail.Environment);
        Assert.Equal("ORD-2", detail.Attributes!["order.id"]);
    }

    [Fact]
    public async Task GetDetail_Missing_ReturnsNull()
    {
        var detail = await _service.GetDetailAsync(Guid.NewGuid(), Base, CancellationToken.None);

        Assert.Null(detail);
    }

    [Fact]
    public async Task GetDetail_WrongDay_ReturnsNull()
    {
        var all = await SearchAsync(Range(Base, Base.AddMinutes(10)));

        // 用正确 ID 但错误的日期定位：不应该跨天找到
        var detail = await _service.GetDetailAsync(
            all.Items[0].LogId,
            Base.AddDays(-5),
            CancellationToken.None);

        Assert.Null(detail);
    }

    private Task<LogSearchResult> SearchAsync(
        TimeRange range,
        LogQueryFilters? filters = null,
        int pageSize = 100) =>
        _service.SearchAsync(
            range,
            filters ?? new LogQueryFilters(),
            pageSize,
            null,
            descending: true,
            0,
            [],
            CancellationToken.None);
}
