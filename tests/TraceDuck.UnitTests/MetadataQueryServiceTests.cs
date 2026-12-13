using TraceDuck.Core.Query;
using TraceDuck.Core.Telemetry;
using TraceDuck.Core.Time;
using TraceDuck.Query;
using TraceDuck.Storage;
using TraceDuck.Storage.Writers;

namespace TraceDuck.UnitTests;

/// <summary>元数据聚合：服务名、环境、操作名。设计文档 §9.7。</summary>
public sealed class MetadataQueryServiceTests : IAsyncLifetime
{
    private static readonly DateTime Base = new(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "traceduck-meta", Guid.NewGuid().ToString("N"));

    private StorageEnvironment _environment = null!;
    private TelemetryWriter _writer = null!;
    private MetadataQueryService _service = null!;

    public async Task InitializeAsync()
    {
        _environment = StorageEnvironment.Open(new StorageOptions { DataDir = _root }, AppContext.BaseDirectory);
        _writer = new TelemetryWriter(_environment.DayFiles, _environment.Meta);
        _service = new MetadataQueryService(new QueryRouter(_environment.DayFiles));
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
        var logs = new List<LogEntry>
        {
            Log(Base.AddSeconds(1), "order-api", "prod"),
            Log(Base.AddSeconds(2), "order-api", "prod"),
            Log(Base.AddSeconds(3), "order-api", "staging"),
            Log(Base.AddSeconds(4), "pay-api", "prod"),
        };

        var spans = new List<SpanEntry>
        {
            Span("t1", "s1", "order-api", "POST /orders"),
            Span("t1", "s2", "order-api", "SELECT orders"),
            Span("t2", "s3", "pay-api", "POST /pay"),
            // 只上报 Traces 的服务：日志里没有，服务列表也要出现
            Span("t3", "s4", "inventory-api", "GET /stock"),
        };

        await _writer.WriteLogsAsync(logs, CancellationToken.None);
        await _writer.WriteSpansAsync(spans, CancellationToken.None);
    }

    private static LogEntry Log(DateTime timestamp, string service, string environment) => new()
    {
        LogId = UuidV7.NewGuid(timestamp),
        Timestamp = timestamp,
        ServiceName = service,
        Environment = environment,
        Level = TelemetryLevel.Info,
        Message = "x",
    };

    private static SpanEntry Span(string traceId, string spanId, string service, string operation) => new()
    {
        TraceId = traceId.PadRight(32, '0'),
        SpanId = spanId.PadRight(16, '0'),
        ServiceName = service,
        OperationName = operation,
        Kind = SpanKind.Server,
        StartTime = Base,
        EndTime = Base.AddMilliseconds(10),
        DurationUs = 10_000,
        Status = SpanStatus.Ok,
    };

    private static TimeRange Range() => TimeRange.Create(Base, Base.AddMinutes(10), 7);

    private Task<MetadataResult> QueryAsync(bool withOperations = false, string? service = null) =>
        _service.QueryAsync(Range(), withOperations, service, 50, CancellationToken.None);

    [Fact]
    public async Task Services_MergesLogsAndSpans()
    {
        var result = await QueryAsync();

        var names = result.Services.Select(static s => s.Name).ToArray();

        Assert.Contains("order-api", names);
        Assert.Contains("pay-api", names);

        // 只在 Traces 里出现的服务也必须出现在列表里
        Assert.Contains("inventory-api", names);
    }

    [Fact]
    public async Task Services_CountIsSumOfLogsAndSpans()
    {
        var result = await QueryAsync();

        var orderApi = result.Services.Single(static s => s.Name == "order-api");

        // 3 条日志 + 2 个 Span
        Assert.Equal(5, orderApi.Count);
    }

    [Fact]
    public async Task Services_SortedByCountDescending()
    {
        var result = await QueryAsync();

        var counts = result.Services.Select(static s => s.Count).ToArray();

        Assert.Equal(counts.OrderByDescending(static c => c), counts);
    }

    [Fact]
    public async Task Environments_CollectedFromLogs()
    {
        var result = await QueryAsync();

        Assert.Contains("prod", result.Environments.Select(static e => e.Name));
        Assert.Contains("staging", result.Environments.Select(static e => e.Name));
    }

    [Fact]
    public async Task Operations_OnlyWhenRequested()
    {
        var without = await QueryAsync();
        Assert.Empty(without.Operations);

        var with = await QueryAsync(withOperations: true);
        Assert.NotEmpty(with.Operations);
        Assert.Contains("POST /orders", with.Operations.Select(static o => o.Name));
    }

    [Fact]
    public async Task Operations_FilteredByService()
    {
        var result = await QueryAsync(withOperations: true, service: "pay-api");

        var names = result.Operations.Select(static o => o.Name).ToArray();

        Assert.Contains("POST /pay", names);
        Assert.DoesNotContain("POST /orders", names);
    }

    [Fact]
    public async Task Operations_FilterCannotBreakSql()
    {
        // 服务名带引号时不能拼出非法 SQL（内部用参数绑定）
        var result = await QueryAsync(withOperations: true, service: "o'rd; DROP TABLE spans_1000; --");

        Assert.Empty(result.Operations);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public async Task EmptyWindow_ReturnsEmpty()
    {
        var result = await _service.QueryAsync(
            TimeRange.Create(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc), 7),
            withOperations: true,
            service: null,
            50,
            CancellationToken.None);

        Assert.Empty(result.Services);
        Assert.Empty(result.Environments);
        Assert.Empty(result.Operations);
        Assert.Empty(result.ScannedDays);
    }

    [Fact]
    public async Task SecondQuery_IsServedFromCache()
    {
        var first = await QueryAsync();
        var second = await QueryAsync();

        // 缓存命中：返回同一个对象实例（避免测试里比较耗时这种不稳定指标）
        Assert.Same(first, second);
    }

    [Fact]
    public async Task Invalidate_ForcesReload()
    {
        var first = await QueryAsync();

        _service.Invalidate();

        var second = await QueryAsync();

        Assert.NotSame(first, second);
        Assert.Equal(first.Services.Count, second.Services.Count);
    }

    [Fact]
    public async Task Limit_CapsResultSize()
    {
        var result = await _service.QueryAsync(Range(), withOperations: false, service: null, limit: 1, CancellationToken.None);

        Assert.Single(result.Services);
    }
}
