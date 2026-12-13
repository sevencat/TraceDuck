using TraceDuck.Core.Query;
using TraceDuck.Core.Storage;
using TraceDuck.Core.Telemetry;
using TraceDuck.Core.Time;
using TraceDuck.Query;
using TraceDuck.Query.Sqlite;
using TraceDuck.Storage;
using TraceDuck.Storage.Sqlite;
using TraceDuck.Storage.Writers;

namespace TraceDuck.UnitTests;

/// <summary>
/// DuckDB 与 SQLite 两个日志后端的对拍。设计文档 §5.10。
/// <para>
/// 同一份数据、同一组查询，断言两边返回的<b>可见结果</b>完全一致：
/// 只比较顺序稳定的部分（条数、ID 序列、级别、服务、总数、直方图计数、facets），
/// 不比较耗时、扫描分区数这类引擎相关的量。
/// </para>
/// <para>
/// 这是"换后端不改变行为"的兜底：任何一边的 SQL 语义漂移，这里都会红。
/// </para>
/// </summary>
public sealed class LogBackendParityTests : IDisposable
{
    private readonly string _root;
    private readonly StorageEnvironment _duck;
    private readonly SqliteMetaStore _sqliteMeta;
    private readonly SqliteDayStore _sqliteStore;
    private readonly TelemetryWriter _duckWriter;
    private readonly SqliteTelemetryWriter _sqliteWriter;
    private readonly LogQueryService _duckService;
    private readonly SqliteLogQueryStore _sqliteService;

    public LogBackendParityTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "traceduck-parity", Guid.NewGuid().ToString("N"));

        // DuckDB
        _duck = StorageEnvironment.Open(new StorageOptions { DataDir = Path.Combine(_root, "duck") }, AppContext.BaseDirectory);
        _duckWriter = new TelemetryWriter(_duck.DayFiles, _duck.Meta);
        _duckService = new LogQueryService(new QueryRouter(_duck.DayFiles), new QueryLimits());

        // SQLite
        var sqliteRoot = Path.Combine(_root, "sqlite");
        var paths = new StoragePaths(sqliteRoot);
        paths.EnsureCreated();
        _sqliteMeta = new SqliteMetaStore(Path.Combine(paths.MetaDirectory, "system.sqlite"));
        _sqliteStore = new SqliteDayStore(paths, _sqliteMeta);
        _sqliteWriter = new SqliteTelemetryWriter(_sqliteStore, _sqliteMeta);
        _sqliteService = new SqliteLogQueryStore(_sqliteStore, new QueryLimits());
    }

    [Fact]
    public async Task IdenticalData_ProducesIdenticalResults()
    {
        await SeedAsync();

        var range = TimeRange.Create(
            new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc),
            7);

        var scenarios = new (string Name, LogQueryFilters Filters, bool Descending)[]
        {
            ("全部", new LogQueryFilters(), true),
            ("升序", new LogQueryFilters(), false),
            ("关键词", new LogQueryFilters { Keyword = "timeout" }, true),
            ("服务", new LogQueryFilters { Services = ["api"] }, true),
            ("级别", new LogQueryFilters { Levels = ["Error", "Warn"] }, true),
            ("traceId", new LogQueryFilters { TraceId = "trace-a" }, true),
            ("属性等于", new LogQueryFilters { Attributes = [new AttributeFilter("order.id", AttributeOperator.Eq, "ORD-1")] }, true),
            ("属性存在", new LogQueryFilters { Attributes = [new AttributeFilter("order.id", AttributeOperator.Exists, null)] }, true),
            ("属性不等于", new LogQueryFilters { Attributes = [new AttributeFilter("order.id", AttributeOperator.Neq, "ORD-1")] }, true),
            ("组合", new LogQueryFilters { Services = ["api"], Levels = ["Info"], Keyword = "msg" }, true),
        };

        foreach (var (name, filters, descending) in scenarios)
        {
            var duck = await _duckService.SearchAsync(range, filters, 100, null, descending, 60, ["service", "level"], CancellationToken.None);
            var sqlite = await _sqliteService.SearchAsync(range, filters, 100, null, descending, 60, ["service", "level"], CancellationToken.None);

            AssertSame(duck, sqlite, name);
        }
    }

    [Fact]
    public async Task Paging_ProducesIdenticalPages()
    {
        await SeedAsync();

        var range = TimeRange.Create(
            new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc),
            7);

        string? duckCursor = null;
        string? sqliteCursor = null;

        for (var page = 0; page < 5; page++)
        {
            var duck = await _duckService.SearchAsync(
                range, new LogQueryFilters(), 3, duckCursor, true, 0, [], CancellationToken.None);
            var sqlite = await _sqliteService.SearchAsync(
                range, new LogQueryFilters(), 3, sqliteCursor, true, 0, [], CancellationToken.None);

            Assert.Equal(duck.Items.Select(static i => i.LogId), sqlite.Items.Select(static i => i.LogId));
            Assert.Equal(duck.HasMore, sqlite.HasMore);

            duckCursor = duck.NextCursor;
            sqliteCursor = sqlite.NextCursor;

            if (!duck.HasMore)
            {
                break;
            }
        }
    }

    [Fact]
    public async Task Detail_ReturnsIdenticalRow()
    {
        var entries = await SeedAsync();
        var target = entries.First(static e => e.Exception is not null);

        var duck = await _duckService.GetDetailAsync(target.LogId, target.Timestamp, CancellationToken.None);
        var sqlite = await _sqliteService.GetDetailAsync(target.LogId, target.Timestamp, CancellationToken.None);

        Assert.NotNull(duck);
        Assert.NotNull(sqlite);

        Assert.Equal(duck.LogId, sqlite.LogId);
        Assert.Equal(duck.Timestamp, sqlite.Timestamp);
        Assert.Equal(duck.Level, sqlite.Level);
        Assert.Equal(duck.Service, sqlite.Service);
        Assert.Equal(duck.Environment, sqlite.Environment);
        Assert.Equal(duck.Host, sqlite.Host);
        Assert.Equal(duck.Logger, sqlite.Logger);
        Assert.Equal(duck.Message, sqlite.Message);
        Assert.Equal(duck.Exception, sqlite.Exception);
        Assert.Equal(duck.TraceId, sqlite.TraceId);
        Assert.Equal(duck.Attributes!.OrderBy(static p => p.Key), sqlite.Attributes!.OrderBy(static p => p.Key));
    }

    // ---------------- 断言 ----------------

    private static void AssertSame(LogSearchResult duck, LogSearchResult sqlite, string scenario)
    {
        Assert.Equal(duck.Total, sqlite.Total);
        Assert.Equal(duck.HasMore, sqlite.HasMore);
        Assert.Equal(duck.Items.Count, sqlite.Items.Count);

        // 顺序必须完全一致：时间倒序 + log_id 兜底
        Assert.Equal(
            duck.Items.Select(static i => i.LogId),
            sqlite.Items.Select(static i => i.LogId));

        foreach (var (left, right) in duck.Items.Zip(sqlite.Items))
        {
            Assert.Equal(left.Timestamp, right.Timestamp);
            Assert.Equal(left.Level, right.Level);
            Assert.Equal(left.Service, right.Service);
            Assert.Equal(left.Environment, right.Environment);
            Assert.Equal(left.MessagePreview, right.MessagePreview);
            Assert.Equal(left.HasException, right.HasException);
            Assert.Equal(left.TraceId, right.TraceId);
        }

        // 直方图：桶数量与每桶计数都要一致（引擎无关的归并逻辑会补空桶）
        Assert.Equal(duck.Histogram.Count, sqlite.Histogram.Count);

        for (var i = 0; i < duck.Histogram.Count; i++)
        {
            Assert.Equal(duck.Histogram[i].From, sqlite.Histogram[i].From);
            Assert.Equal(duck.Histogram[i].To, sqlite.Histogram[i].To);
            Assert.Equal(duck.Histogram[i].Count, sqlite.Histogram[i].Count);
            Assert.Equal(duck.Histogram[i].ErrorCount, sqlite.Histogram[i].ErrorCount);
        }

        // facets：键集合与每个取值的计数一致（排序已在归并里统一）
        Assert.Equal(duck.Facets.Keys.OrderBy(static k => k), sqlite.Facets.Keys.OrderBy(static k => k));

        foreach (var dimension in duck.Facets.Keys)
        {
            Assert.Equal(
                duck.Facets[dimension].Select(static f => (f.Value, f.Count)),
                sqlite.Facets[dimension].Select(static f => (f.Value, f.Count)));
        }
    }

    // ---------------- 数据 ----------------

    private async Task<IReadOnlyList<LogEntry>> SeedAsync()
    {
        var entries = new List<LogEntry>
        {
            Log(new DateTime(2026, 12, 13, 11, 0, 0, DateTimeKind.Utc), "msg-0 order created"),
            Log(new DateTime(2026, 12, 13, 11, 1, 0, DateTimeKind.Utc), "msg-1 retry", level: TelemetryLevel.Warn),
            Log(
                new DateTime(2026, 12, 13, 11, 2, 0, DateTimeKind.Utc),
                "msg-2 timeout",
                service: "api",
                level: TelemetryLevel.Error,
                traceId: "trace-a",
                exception: "System.TimeoutException: gateway timeout\n   at Pay.Api.Call()"),
            Log(
                new DateTime(2026, 12, 13, 11, 3, 0, DateTimeKind.Utc),
                "msg-3 done",
                service: "api",
                traceId: "trace-a",
                attributes: new Dictionary<string, string>
                {
                    ["order.id"] = "ORD-2",
                    ["order.note"] = "urgent restock",
                }),
            // 跨天：前一天也要能被时间窗覆盖到时正确合并
            Log(new DateTime(2026, 12, 12, 23, 0, 0, DateTimeKind.Utc), "msg-yesterday"),
        };

        await _duckWriter.WriteLogsAsync(entries.ToArray(), CancellationToken.None);
        await _sqliteWriter.WriteLogsAsync(entries.ToArray(), CancellationToken.None);

        return entries;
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
        LoggerName = "Test.Logger",
        Level = level,
        Message = message,
        Exception = exception,
        TraceId = traceId,
        Attributes = attributes ?? new Dictionary<string, string> { ["order.id"] = "ORD-1" },
    };

    public void Dispose()
    {
        _duckWriter.Dispose();
        _duck.Dispose();
        _sqliteWriter.Dispose();
        _sqliteStore.Dispose();
        _sqliteMeta.Dispose();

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
