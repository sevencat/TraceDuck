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
/// DuckDB 与 SQLite 两个后端的链路 / 元数据对拍。设计文档 §5.10。
/// <para>
/// 同一份 Span 数据分别写入两个后端，断言列表、详情（含建树层级）、元数据聚合的
/// 可见结果完全一致。
/// </para>
/// </summary>
public sealed class TraceBackendParityTests : IDisposable
{
    private static readonly TimeRange Range = TimeRange.Create(
        new DateTime(2026, 12, 13, 9, 0, 0, DateTimeKind.Utc),
        new DateTime(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc),
        7);

    private readonly string _root;
    private readonly StorageEnvironment _duck;
    private readonly SqliteMetaStore _sqliteMeta;
    private readonly SqliteDayStore _sqliteStore;
    private readonly TelemetryWriter _duckWriter;
    private readonly SqliteTelemetryWriter _sqliteWriter;
    private readonly TraceQueryService _duckTraces;
    private readonly MetadataQueryService _duckMetadata;
    private readonly SqliteTraceQueryStore _sqliteTraces;
    private readonly SqliteMetadataQueryStore _sqliteMetadata;

    public TraceBackendParityTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "traceduck-trace-parity", Guid.NewGuid().ToString("N"));

        _duck = StorageEnvironment.Open(
            new StorageOptions { DataDir = Path.Combine(_root, "duck") },
            AppContext.BaseDirectory);

        var limits = new QueryLimits();
        _duckWriter = new TelemetryWriter(_duck.DayFiles, _duck.Meta);
        _duckTraces = new TraceQueryService(new QueryRouter(_duck.DayFiles), limits);
        _duckMetadata = new MetadataQueryService(new QueryRouter(_duck.DayFiles));

        var paths = new StoragePaths(Path.Combine(_root, "sqlite"));
        paths.EnsureCreated();
        _sqliteMeta = new SqliteMetaStore(Path.Combine(paths.MetaDirectory, "system.sqlite"));
        _sqliteStore = new SqliteDayStore(paths, _sqliteMeta);
        _sqliteWriter = new SqliteTelemetryWriter(_sqliteStore, _sqliteMeta);
        _sqliteTraces = new SqliteTraceQueryStore(_sqliteStore, limits);
        _sqliteMetadata = new SqliteMetadataQueryStore(_sqliteStore);
    }

    [Fact]
    public async Task TraceList_ProducesIdenticalResults()
    {
        await SeedAsync();

        var scenarios = new (string Name, TraceQueryFilters Filters, bool Descending)[]
        {
            ("全部", new TraceQueryFilters(), true),
            ("升序", new TraceQueryFilters(), false),
            ("仅错误", new TraceQueryFilters { OnlyError = true }, true),
            ("根服务", new TraceQueryFilters { RootService = "gateway" }, true),
            ("最小耗时", new TraceQueryFilters { MinDurationUs = 50_000 }, true),
            ("Tag", new TraceQueryFilters { Tag = new AttributeFilter("order.id", AttributeOperator.Eq, "ORD-1") }, true),
        };

        foreach (var (name, filters, descending) in scenarios)
        {
            var duck = await _duckTraces.SearchAsync(Range, filters, 100, null, descending, CancellationToken.None);
            var sqlite = await _sqliteTraces.SearchAsync(Range, filters, 100, null, descending, CancellationToken.None);

            Assert.Equal(duck.Items.Select(static i => i.TraceId), sqlite.Items.Select(static i => i.TraceId));
            Assert.Equal(duck.Total, sqlite.Total);
            Assert.Equal(duck.HasMore, sqlite.HasMore);
            Assert.Equal(duck.Items.Select(static i => i.SpanCount), sqlite.Items.Select(static i => i.SpanCount));
            Assert.Equal(duck.Items.Select(static i => i.ErrorCount), sqlite.Items.Select(static i => i.ErrorCount));
            Assert.Equal(duck.Items.Select(static i => i.DurationUs), sqlite.Items.Select(static i => i.DurationUs));
            Assert.Equal(duck.Items.Select(static i => i.RootService), sqlite.Items.Select(static i => i.RootService));

            Assert.True(
                duck.Items.Select(static i => i.TraceId).SequenceEqual(sqlite.Items.Select(static i => i.TraceId)),
                $"场景「{name}」顺序不一致");
        }
    }

    [Fact]
    public async Task TraceDetail_ProducesIdenticalTree()
    {
        await SeedAsync();

        var from = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
        var to = new DateTime(2026, 12, 13, 11, 0, 0, DateTimeKind.Utc);

        var duck = await _duckTraces.GetDetailAsync("trace-parity", from, to, 7, CancellationToken.None);
        var sqlite = await _sqliteTraces.GetDetailAsync("trace-parity", from, to, 7, CancellationToken.None);

        Assert.NotNull(duck);
        Assert.NotNull(sqlite);

        Assert.Equal(duck.SpanCount, sqlite.SpanCount);
        Assert.Equal(duck.ErrorCount, sqlite.ErrorCount);
        Assert.Equal(duck.StartTime, sqlite.StartTime);
        Assert.Equal(duck.EndTime, sqlite.EndTime);
        Assert.Equal(duck.TotalDurationUs, sqlite.TotalDurationUs);
        Assert.Equal(duck.RootService, sqlite.RootService);
        Assert.Equal(duck.RootOperation, sqlite.RootOperation);
        Assert.Equal(duck.Incomplete, sqlite.Incomplete);
        Assert.Equal(duck.OrphanCount, sqlite.OrphanCount);
        Assert.Equal(duck.Services, sqlite.Services);

        // 建树结果：顺序、层级、偏移都要一致
        Assert.Equal(duck.Spans.Count, sqlite.Spans.Count);

        for (var i = 0; i < duck.Spans.Count; i++)
        {
            Assert.Equal(duck.Spans[i].SpanId, sqlite.Spans[i].SpanId);
            Assert.Equal(duck.Spans[i].ParentSpanId, sqlite.Spans[i].ParentSpanId);
            Assert.Equal(duck.Spans[i].Depth, sqlite.Spans[i].Depth);
            Assert.Equal(duck.Spans[i].Path, sqlite.Spans[i].Path);
            Assert.Equal(duck.Spans[i].OffsetUs, sqlite.Spans[i].OffsetUs);
            Assert.Equal(duck.Spans[i].HasChildren, sqlite.Spans[i].HasChildren);
            Assert.Equal(duck.Spans[i].HasError, sqlite.Spans[i].HasError);
        }

        // 关联日志
        Assert.Equal(
            duck.Logs.Select(static l => l.LogId),
            sqlite.Logs.Select(static l => l.LogId));
    }

    [Fact]
    public async Task Metadata_ProducesIdenticalAggregates()
    {
        await SeedAsync();

        var duck = await _duckMetadata.QueryAsync(Range, withOperations: true, null, 50, CancellationToken.None);
        var sqlite = await _sqliteMetadata.QueryAsync(Range, withOperations: true, null, 50, CancellationToken.None);

        Assert.Equal(
            duck.Services.Select(static s => (s.Name, s.Count)),
            sqlite.Services.Select(static s => (s.Name, s.Count)));

        Assert.Equal(
            duck.Environments.Select(static e => (e.Name, e.Count)),
            sqlite.Environments.Select(static e => (e.Name, e.Count)));

        Assert.Equal(
            duck.Operations.Select(static o => (o.Name, o.Count)),
            sqlite.Operations.Select(static o => (o.Name, o.Count)));
    }

    // ---------------- 数据 ----------------

    /// <summary>
    /// 一条 3 层链路：root(gateway) → db(pay) + 子节点(pay)，外加一条错误 Span。
    /// 另有 4 条关联日志与 1 条落在窗口外。
    /// </summary>
    private async Task SeedAsync()
    {
        var start = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);

        var spans = new List<SpanEntry>
        {
            Span("trace-parity", "s-root", null, "gateway", "GET /orders", start, 200, SpanStatus.Ok),
            Span("trace-parity", "s-db", "s-root", "pay", "ChargeCard", start.AddMilliseconds(20), 100, SpanStatus.Ok),
            Span("trace-parity", "s-child", "s-db", "pay", "SendEmail", start.AddMilliseconds(60), 20, SpanStatus.Error),
            // 第二条链路，用于列表排序与筛选
            Span("trace-other", "o-root", null, "gateway", "GET /health", start.AddMinutes(10), 5, SpanStatus.Ok),
        };

        var logs = new List<LogEntry>
        {
            Log("trace-parity", "s-root", start, "root log", service: "gateway"),
            Log("trace-parity", "s-db", start.AddMilliseconds(25), "db log", service: "pay"),
            Log("trace-parity", "s-child", start.AddMilliseconds(70), "child log", service: "pay", level: TelemetryLevel.Error),
            Log("trace-parity", null, start.AddSeconds(1), "no-span log", service: "gateway"),
        };

        await _duckWriter.WriteSpansAsync(spans, CancellationToken.None);
        await _sqliteWriter.WriteSpansAsync(spans, CancellationToken.None);
        await _duckWriter.WriteLogsAsync(logs, CancellationToken.None);
        await _sqliteWriter.WriteLogsAsync(logs, CancellationToken.None);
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
        string? traceId,
        string? spanId,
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
