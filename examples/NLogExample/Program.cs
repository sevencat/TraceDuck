using System.Diagnostics;
using NLog;
using TraceDuck.NLogExample;

const string SourceName = "TraceDuck.Example";

// 1. 加载 nlog.config（随生成目录复制）
var configPath = Path.Combine(AppContext.BaseDirectory, "nlog.config");
LogManager.Setup().LoadConfigurationFromFile(configPath);
var log = LogManager.GetCurrentClassLogger();

// 2. 打开 Activity 以便 ${traceid}/${spanid} 有值（真实服务里由 ASP.NET Core / OTel SDK 提供）
using var listener = new ActivityListener
{
    ShouldListenTo = source => source.Name == SourceName,
    Sample = (ref ActivityCreationOptions<ActivityContext> options) => ActivitySamplingResult.AllDataAndRecorded,
};
ActivitySource.AddActivityListener(listener);
using var source = new ActivitySource(SourceName);

var endpoint = System.Environment.GetEnvironmentVariable("TRACEDUCK_ENDPOINT")
               ?? "http://127.0.0.1:5080/api/ingest/logs";
var apiKey = System.Environment.GetEnvironmentVariable("TRACEDUCK_API_KEY");

// --dry-run：只把将要发送的 JSON 打到控制台，不真正请求（不需要 TraceDuck 在运行）
var dryRun = args.Contains("--dry-run")
             || string.Equals(System.Environment.GetEnvironmentVariable("TRACEDUCK_DRY_RUN"), "1", StringComparison.Ordinal);
if (dryRun && LogManager.Configuration?.FindTargetByName<TraceDuckTarget>("traceduck") is { } traceduckTarget)
{
    traceduckTarget.DryRun = true;
}

Console.WriteLine($"TraceDuck 示例：目标 {endpoint}{(dryRun ? "（dry-run，不发送）" : string.Empty)}");
if (string.IsNullOrWhiteSpace(apiKey))
{
    Console.WriteLine("提示：未设置 TRACEDUCK_API_KEY，服务端会返回 401（在 TraceDuck“设置 → API Keys”里创建 ingest Key）。");
}

Console.WriteLine("开始生成 20 个订单的日志……");

var random = new Random(20261213);

for (var i = 0; i < 20; i++)
{
    var orderId = $"ORD-{1000 + i}";
    var userId = $"u-{random.Next(100, 999)}";

    // 一个 Activity 对应一条调用链；同一 Activity 内打出的日志会带上相同 traceId/spanId
    using var orderActivity = source.StartActivity("POST /orders", ActivityKind.Server);
    orderActivity?.SetTag("order.id", orderId);

    Emit(log, LogLevel.Info, "order created",
        ("order.id", orderId),
        ("user.id", userId),
        ("order.amount", 128.50m + i),
        ("http.status_code", 200));

    using (var dbActivity = source.StartActivity("SELECT orders", ActivityKind.Client))
    {
        dbActivity?.SetTag("db.system", "postgresql");
        dbActivity?.SetTag("db.statement", "SELECT * FROM orders WHERE id = @id");

        Emit(log, LogLevel.Debug, "query executed",
            ("order.id", orderId),
            ("db.rows", 1));

        await Task.Delay(15);
    }

    if (i % 5 == 0)
    {
        Emit(log, LogLevel.Warn, "payment gateway slow",
            ("order.id", orderId),
            ("pay.elapsed_ms", 1800 + i * 10));
    }

    if (i == 7)
    {
        var ex = new TimeoutException("payment gateway did not respond within 3000ms");
        EmitWithException(log, LogLevel.Error, "payment failed", ex,
            ("order.id", orderId),
            ("pay.gateway", "acme-pay"),
            ("retry", 2));
    }

    if (i % 4 == 0)
    {
        Emit(log, LogLevel.Trace, "order detail snapshot",
            ("order.id", orderId),
            ("order.items", 3));
    }

    await Task.Delay(5);
}

Emit(log, LogLevel.Info, "example finished", ("batch.orders", 20));

// 3. 关闭 NLog，触发 Target 的最终刷盘（批量发送）
LogManager.Shutdown();

Console.WriteLine("已发送。打开 TraceDuck 的 Logs 页面按服务名 nlog-example 过滤即可看到。");
Console.WriteLine("提示：本示例走私有 JSON 接入（/api/ingest/logs）；轨迹数据请用 OTLP 接入。");

static void Emit(
    ILogger logger,
    LogLevel level,
    string message,
    params (string Key, object? Value)[] properties)
{
    Write(logger, level, message, null, properties);
}

static void EmitWithException(
    ILogger logger,
    LogLevel level,
    string message,
    Exception exception,
    params (string Key, object? Value)[] properties)
{
    Write(logger, level, message, exception, properties);
}

static void Write(
    ILogger logger,
    LogLevel level,
    string message,
    Exception? exception,
    (string Key, object? Value)[] properties)
{
    var logEvent = new LogEventInfo(level, logger.Name, message) { Exception = exception };
    foreach (var (key, value) in properties)
    {
        logEvent.Properties[key] = value;
    }

    logger.Log(logEvent);
}
