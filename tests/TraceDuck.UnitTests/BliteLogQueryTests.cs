using TraceDuck.Core.Query;
using TraceDuck.Core.Storage;
using TraceDuck.Core.Telemetry;
using TraceDuck.Core.Time;
using TraceDuck.Query;
using TraceDuck.Query.Blite;
using TraceDuck.Storage;
using TraceDuck.Storage.Blite;
using TraceDuck.Storage.Meta;

namespace TraceDuck.UnitTests;

/// <summary>
/// BLite 版日志检索。设计文档 §8.3、§9.3。
/// <para>
/// 断言的都是"用户能看到的语义"：排序、分页、关键词、属性过滤、总数、直方图、facets、详情。
/// </para>
/// </summary>
public sealed class BliteLogQueryTests : IDisposable
{
    private static readonly DateOnly Day = new(2026, 12, 13);

    private readonly string _root;
    private readonly StoragePaths _paths;
    private readonly SqliteMetaStore _meta;
    private readonly BliteDayStore _store;
    private readonly BliteTelemetryWriter _writer;
    private readonly BliteLogQueryStore _service;

    public BliteLogQueryTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "traceduck-blite-query", Guid.NewGuid().ToString("N"));
        _paths = new StoragePaths(_root);
        _paths.EnsureCreated();

        _meta = new SqliteMetaStore(Path.Combine(_paths.MetaDirectory, "system.sqlite"));
        _store = new BliteDayStore(_paths, _meta);
        _writer = new BliteTelemetryWriter(_store, _meta);
        _service = new BliteLogQueryStore(_store, new QueryLimits());
    }

    [Fact]
    public async Task Search_ReturnsNewestFirst_WithTotalOnFirstPageOnly()
    {
        await SeedAsync();

        var range = Range();
        var result = await _service.SearchAsync(range, Empty(), 2, null, true, 0, [], CancellationToken.None);

        Assert.Equal(4, result.Total);
        Assert.Equal(2, result.Items.Count);
        Assert.True(result.HasMore);
        Assert.NotNull(result.NextCursor);
        // 倒序：最后写入的 msg-3 排第一
        Assert.Equal("msg-3", result.Items[0].MessagePreview);
        Assert.Equal("msg-2 timeout", result.Items[1].MessagePreview);

        var second = await _service.SearchAsync(
            range, Empty(), 2, result.NextCursor, true, 0, [], CancellationToken.None);

        Assert.Equal("msg-1", second.Items[0].MessagePreview);
        Assert.Equal("msg-0", second.Items[1].MessagePreview);
        Assert.False(second.HasMore);
        Assert.Null(second.NextCursor);
        // 第 2 页不重复统计总数
        Assert.Equal(0, second.Total);
    }

    [Fact]
    public async Task Search_AscendingOrder()
    {
        await SeedAsync();

        var result = await _service.SearchAsync(Range(), Empty(), 10, null, false, 0, [], CancellationToken.None);

        Assert.Equal(
            ["msg-0", "msg-1", "msg-2 timeout", "msg-3"],
            result.Items.Select(static i => i.MessagePreview));
    }

    [Fact]
    public async Task Search_KeywordMatchesMessageAndException()
    {
        await SeedAsync();

        // 只有 msg-2 命中：正文含 timeout，异常堆栈里也有一处
        var byMessage = await _service.SearchAsync(
            Range(), new LogQueryFilters { Keyword = "timeout" }, 10, null, true, 0, [], CancellationToken.None);

        Assert.Equal(1, byMessage.Total);
        Assert.Equal("msg-2 timeout", byMessage.Items[0].MessagePreview);
        Assert.True(byMessage.Items[0].HasException);
    }

    [Fact]
    public async Task Search_KeywordEscapesLikeWildcards()
    {
        await SeedAsync();

        // 没有日志正文含字面量 '%'，若不转义会被当成通配符命中全部
        var result = await _service.SearchAsync(
            Range(), new LogQueryFilters { Keyword = "%" }, 10, null, true, 0, [], CancellationToken.None);

        Assert.Equal(0, result.Total);
    }

    [Fact]
    public async Task Search_FiltersByServiceAndLevel()
    {
        await SeedAsync();

        var byService = await _service.SearchAsync(
            Range(), new LogQueryFilters { Services = ["api"] }, 10, null, true, 0, [], CancellationToken.None);

        Assert.Equal(2, byService.Total);
        Assert.All(byService.Items, static i => Assert.Equal("api", i.Service));

        var byLevel = await _service.SearchAsync(
            Range(), new LogQueryFilters { Levels = ["Error"] }, 10, null, true, 0, [], CancellationToken.None);

        Assert.Equal(1, byLevel.Total);
        Assert.Equal("Error", byLevel.Items[0].Level);
    }

    [Fact]
    public async Task Search_FiltersByTraceId()
    {
        await SeedAsync();

        var result = await _service.SearchAsync(
            Range(), new LogQueryFilters { TraceId = "trace-a" }, 10, null, true, 0, [], CancellationToken.None);

        Assert.Equal(2, result.Total);
        Assert.All(result.Items, static i => Assert.Equal("trace-a", i.TraceId));
    }

    [Fact]
    public async Task Search_AttributeFilters()
    {
        await SeedAsync();

        async Task<int> CountAsync(AttributeFilter filter)
        {
            var result = await _service.SearchAsync(
                Range(), new LogQueryFilters { Attributes = [filter] }, 10, null, true, 0, [], CancellationToken.None);

            return (int)result.Total;
        }

        // 4 条日志里 3 条是 ORD-1，1 条是 ORD-2
        Assert.Equal(3, await CountAsync(new AttributeFilter("order.id", AttributeOperator.Eq, "ORD-1")));
        Assert.Equal(4, await CountAsync(new AttributeFilter("order.id", AttributeOperator.Exists, null)));
        Assert.Equal(1, await CountAsync(new AttributeFilter("order.id", AttributeOperator.Neq, "ORD-1")));
        Assert.Equal(1, await CountAsync(new AttributeFilter("order.note", AttributeOperator.Contains, "urgent")));
        Assert.Equal(0, await CountAsync(new AttributeFilter("nope", AttributeOperator.Exists, null)));
    }

    [Fact]
    public async Task Search_HistogramFillsEmptyBucketsAcrossWindow()
    {
        await SeedAsync();

        var range = Range();
        var result = await _service.SearchAsync(range, Empty(), 10, null, true, 60, [], CancellationToken.None);

        Assert.NotEmpty(result.Histogram);
        // 桶覆盖整个查询窗口，首桶起点与末桶终点贴合窗口（空桶也要补齐）
        Assert.Equal(range.From, result.Histogram[0].From);
        Assert.Equal(range.To, result.Histogram[^1].To);
        Assert.Equal(4, result.Histogram.Sum(static b => b.Count));
        Assert.Equal(1, result.Histogram.Sum(static b => b.ErrorCount));
    }

    [Fact]
    public async Task Search_FacetsIgnoreOwnDimension()
    {
        await SeedAsync();

        var result = await _service.SearchAsync(
            Range(),
            new LogQueryFilters { Services = ["api"] },
            10,
            null,
            true,
            0,
            ["service", "level"],
            CancellationToken.None);

        // service 维度忽略自身筛选：应看到全部服务各 2 条
        Assert.Equal(2, result.Facets["service"].Count);
        Assert.All(result.Facets["service"], static f => Assert.Equal(2, f.Count));
        // level 维度受 service 筛选约束：api 的两条是 Info + Error
        Assert.Equal(2, result.Facets["level"].Count);
    }

    [Fact]
    public async Task Search_CrossDayMergesAndSorts()
    {
        var first = new DateTime(2026, 12, 12, 23, 59, 0, DateTimeKind.Utc);
        var second = new DateTime(2026, 12, 13, 0, 1, 0, DateTimeKind.Utc);

        await _writer.WriteLogsAsync(
            [Log(first, "yesterday"), Log(second, "today")],
            CancellationToken.None);

        var range = TimeRange.Create(first.AddMinutes(-1), second.AddMinutes(1), 7);
        var result = await _service.SearchAsync(range, Empty(), 10, null, true, 0, [], CancellationToken.None);

        Assert.Equal(2, result.Total);
        Assert.Equal(["today", "yesterday"], result.Items.Select(static i => i.MessagePreview));
        Assert.Equal(2, result.ScannedDays.Count);
        Assert.Equal(2, result.ScannedPartitions);
    }

    [Fact]
    public async Task Search_EmptyWhenNoDayFileInRange()
    {
        var result = await _service.SearchAsync(
            TimeRange.Create(new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                new DateTime(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc), 7),
            Empty(),
            10,
            null,
            true,
            0,
            [],
            CancellationToken.None);

        Assert.Empty(result.Items);
        Assert.Equal(0, result.Total);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public async Task GetDetail_ReturnsFullMessageAndAttributes()
    {
        var timestamp = new DateTime(2026, 12, 13, 11, 0, 0, DateTimeKind.Utc);
        var entry = Log(timestamp, "hello");
        await _writer.WriteLogsAsync([entry], CancellationToken.None);

        var detail = await _service.GetDetailAsync(entry.LogId, timestamp, CancellationToken.None);

        Assert.NotNull(detail);
        Assert.Equal("hello", detail.Message);
        Assert.Equal("svc", detail.Service);
        Assert.Equal("prod", detail.Environment);
        Assert.Equal("ORD-1", detail.Attributes!["order.id"]);
        Assert.Equal(timestamp, detail.Timestamp);
    }

    [Fact]
    public async Task GetDetail_MissingDayReturnsNull()
    {
        var detail = await _service.GetDetailAsync(
            Guid.NewGuid(), new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), CancellationToken.None);

        Assert.Null(detail);
    }

    // ---------------- 数据准备 ----------------

    private static TimeRange Range() => TimeRange.Create(
        new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc),
        new DateTime(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc),
        7);

    private static LogQueryFilters Empty() => new();

    private async Task SeedAsync()
    {
        await _writer.WriteLogsAsync(
            [
                Log(new DateTime(2026, 12, 13, 11, 0, 0, DateTimeKind.Utc), "msg-0"),
                Log(new DateTime(2026, 12, 13, 11, 1, 0, DateTimeKind.Utc), "msg-1", level: TelemetryLevel.Warn),
                Log(
                    new DateTime(2026, 12, 13, 11, 2, 0, DateTimeKind.Utc),
                    "msg-2 timeout",
                    service: "api",
                    level: TelemetryLevel.Error,
                    traceId: "trace-a",
                    exception: "System.TimeoutException: gateway timeout"),
                Log(
                    new DateTime(2026, 12, 13, 11, 3, 0, DateTimeKind.Utc),
                    "msg-3",
                    service: "api",
                    traceId: "trace-a",
                    attributes: new Dictionary<string, string>
                    {
                        ["order.id"] = "ORD-2",
                        ["order.note"] = "urgent restock",
                    }),
            ],
            CancellationToken.None);
    }

    private static LogEntry Log(
        DateTime timestamp,
        string message,
        string service = "svc",
        TelemetryLevel level = TelemetryLevel.Info,
        string? traceId = null,
        string? exception = null,
        Dictionary<string, string>? attributes = null) => new()
    {
        LogId = Guid.NewGuid(),
        Timestamp = timestamp,
        ServiceName = service,
        Environment = "prod",
        HostName = "h1",
        LoggerName = "Test",
        Level = level,
        Message = message,
        Exception = exception,
        TraceId = traceId,
        Attributes = attributes ?? new Dictionary<string, string> { ["order.id"] = "ORD-1" },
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
