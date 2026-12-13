using System.Diagnostics;
using System.Reflection;
using TraceDuck.Ingest.Otlp;
using TraceDuck.Ingest.Pipeline;
using TraceDuck.Core.Query;
using TraceDuck.Core.Storage;
using TraceDuck.Core.Telemetry;
using TraceDuck.Query;
using TraceDuck.Server.Admin;
using TraceDuck.Server.Auth;
using TraceDuck.Server.Ingest;
using TraceDuck.Server.Query;
using TraceDuck.Server.Storage;
using TraceDuck.Server.WebUi;
using TraceDuck.Storage;
using TraceDuck.Storage.Logging;
using TraceDuck.Storage.Writers;

var builder = WebApplication.CreateBuilder(args);
var uptime = Stopwatch.StartNew();

// ---------- 配置 ----------

var storageOptions = builder.Configuration.GetSection("TraceDuck").Get<StorageOptions>() ?? new StorageOptions();
var ingestOptions = builder.Configuration.GetSection("Ingest").Get<IngestOptions>() ?? new IngestOptions();
var httpOptions = builder.Configuration.GetSection("Ingest:Http").Get<IngestHttpOptions>() ?? new IngestHttpOptions();
var telemetryLimits = builder.Configuration.GetSection("Ingest:Limits").Get<TelemetryLimits>() ?? TelemetryLimits.Default;
var queryLimits = builder.Configuration.GetSection("Query").Get<QueryLimits>() ?? new QueryLimits();
var adminToken = builder.Configuration.GetValue<string>("Auth:AdminToken");

// 鉴权配置：管理员令牌 + 按 IP 的失败限流
var authOptions = builder.Configuration.GetSection("Auth").Get<AuthOptions>() ?? new AuthOptions();
authOptions.AdminToken = adminToken;

if (authOptions.Validate() is { } authError)
{
    Console.Error.WriteLine($"TraceDuck 启动失败：{authError}");
    return 1;
}

// 查询限制先校验再启动：非法值不能带病运行
if (queryLimits.Validate() is { } queryLimitError)
{
    Console.Error.WriteLine($"TraceDuck 启动失败：{queryLimitError}");
    return 1;
}

// ---------- 存储 ----------

StorageRuntime storage;

try
{
    storage = await StorageRuntime.OpenAsync(storageOptions, queryLimits, AppContext.BaseDirectory);
}
catch (Exception ex)
{
    Console.Error.WriteLine($"TraceDuck 启动失败：{ex.Message}");
    return 1;
}

// spool 固定落在数据目录下，避免与实例锁/日文件分处不同磁盘
ingestOptions.SpoolDirectory = storage.Paths.SpoolDirectory;
httpOptions.Validate();
ingestOptions.Validate();

// ---------- 内部日志 ----------

var fileLoggingEnabled = builder.Configuration.GetValue("Logging:File:Enabled", true);
var fileLoggerOptions = new FileLoggerOptions
{
    Directory = storage.Paths.LogsDirectory,
    RetainDays = builder.Configuration.GetValue("Logging:RetainDays", 7),
    MinLevel = builder.Configuration.GetValue("Logging:File:MinLevel", LogLevel.Information),
    MaxFileBytes = builder.Configuration.GetValue("Logging:File:MaxFileBytes", 32L * 1024 * 1024),
};

FileLoggerProvider? fileLogger = null;

if (fileLoggingEnabled)
{
    fileLogger = new FileLoggerProvider(fileLoggerOptions);
    fileLogger.PurgeExpiredFiles();
    builder.Logging.AddProvider(fileLogger);
}

builder.Services.AddSingleton(storage);
builder.Services.AddSingleton(storage.Paths);
builder.Services.AddSingleton(storage.Options);

// 接入层只依赖抽象：具体后端由 StorageRuntime 按 Storage:Backend 装配
builder.Services.AddSingleton(storage.Meta);
builder.Services.AddSingleton(storage.Catalog);
builder.Services.AddSingleton(storage.Writer);
builder.Services.AddSingleton(storage.Logs);
builder.Services.AddSingleton(storage.Traces);
builder.Services.AddSingleton(storage.Metadata);
builder.Services.AddSingleton(GetVersion());

// DuckDB 后端额外注册具体类型：集成测试与诊断需要直接拿 DayFileHandle 读原始分区表、
// 以及直接调用具体写入器。SQLite 后端不注册（它没有日文件句柄这个概念）。
if (storage.DuckDbEnvironment is { } duckEnvironment)
{
    builder.Services.AddSingleton(duckEnvironment);
    builder.Services.AddSingleton(duckEnvironment.DayFiles);

    if (storage.Writer is TelemetryWriter duckWriter)
    {
        builder.Services.AddSingleton(duckWriter);
    }
}

builder.Services.AddSingleton(ingestOptions);
builder.Services.AddSingleton(httpOptions);
builder.Services.AddSingleton(telemetryLimits);
builder.Services.AddSingleton(queryLimits);
builder.Services.AddSingleton<QueryMetrics>();
builder.Services.AddSingleton(sp => new QueryGate(20, sp.GetRequiredService<QueryMetrics>()));
builder.Services.AddSingleton<IngestionPipeline>();
builder.Services.AddSingleton<ApiKeyAuthenticator>();
builder.Services.AddSingleton(authOptions);
builder.Services.AddSingleton(sp => new AuthAttemptLimiter(authOptions, sp.GetService<TimeProvider>()));
builder.Services.AddSingleton(sp => new KeyRateLimiter(httpOptions.RequestsPerMinute));
builder.Services.AddSingleton(sp => new AdminAuthorizer(
    sp.GetRequiredService<ApiKeyAuthenticator>(),
    authOptions,
    sp.GetRequiredService<AuthAttemptLimiter>()));
builder.Services.AddSingleton(sp => new IngestDependencies(
    sp.GetRequiredService<IngestionPipeline>(),
    sp.GetRequiredService<ApiKeyAuthenticator>(),
    sp.GetRequiredService<KeyRateLimiter>(),
    httpOptions,
    telemetryLimits,
    sp.GetRequiredService<ILogger<IngestDependencies>>()));
builder.Services.AddSingleton(sp => new AdminDependencies(
    storage.Meta,
    sp.GetRequiredService<AdminAuthorizer>(),
    sp.GetRequiredService<ApiKeyAuthenticator>(),
    sp.GetRequiredService<AuthAttemptLimiter>(),
    storage.Catalog,
    storage.Options,
    storage.Paths.Root,
    storage.GetFreeDiskBytes,
    GetVersion(),
    sp.GetRequiredService<ILogger<AdminDependencies>>()));
builder.Services.AddSingleton(sp => new QueryDependencies(
    storage.Logs,
    queryLimits,
    sp.GetRequiredService<QueryGate>(),
    sp.GetRequiredService<ApiKeyAuthenticator>(),
    sp.GetRequiredService<AdminAuthorizer>()));
builder.Services.AddSingleton(sp => new TraceQueryDependencies(
    storage.Traces,
    queryLimits,
    sp.GetRequiredService<QueryGate>(),
    () => storage.Meta.GetSettingInt("retention_days", storage.Options.RetentionDays),
    sp.GetRequiredService<ApiKeyAuthenticator>(),
    sp.GetRequiredService<AdminAuthorizer>()));
builder.Services.AddSingleton(sp => new MetadataDependencies(
    storage.Metadata,
    queryLimits,
    sp.GetRequiredService<ApiKeyAuthenticator>(),
    sp.GetRequiredService<AdminAuthorizer>()));

var app = builder.Build();

// ---------- 启动顺序：管线 → spool 重放 ----------

var pipeline = app.Services.GetRequiredService<IngestionPipeline>();
pipeline.Start();

app.Logger.LogInformation(
    "TraceDuck 启动：DataDir={DataDir} 保留 {RetentionDays} 天 磁盘上限 {MaxDiskBytes} 字节（0 表示不限）",
    storage.Paths.Root,
    storage.Options.RetentionDays,
    storage.Options.MaxDiskBytes);

app.Logger.LogInformation(
    "接入管线：队列容量 {Capacity}，批大小 {BatchSize}，刷盘间隔 {FlushIntervalMs} ms，限流 {RateLimit}",
    ingestOptions.ChannelCapacity,
    ingestOptions.BatchSize,
    ingestOptions.FlushIntervalMs,
    httpOptions.RateLimitEnabled ? $"{httpOptions.RequestsPerMinute} 请求/分钟/Key" : "已关闭");

app.Logger.LogInformation(
    "内部日志：{LogDirectory}（保留 {RetainDays} 天，按 UTC 天滚动）",
    storage.Paths.LogsDirectory,
    fileLoggerOptions.RetainDays);

if (!app.Services.GetRequiredService<AdminAuthorizer>().HasAdminToken)
{
    app.Logger.LogWarning(
        "未配置 Auth:AdminToken：管理接口（/api/settings、/api/stats）仅允许本机访问。远程访问请在 appsettings.json 中配置。");
}

// 启动时重放上次遗留的 spool 批次
var replay = await pipeline.ReplaySpoolAsync();
if (replay.Replayed > 0 || replay.Failed > 0)
{
    app.Logger.LogInformation(
        "spool 重放：成功 {Replayed} 个，失败 {Failed} 个",
        replay.Replayed,
        replay.Failed);

    foreach (var error in replay.Errors)
    {
        app.Logger.LogWarning("spool 重放失败：{Error}", error);
    }
}

// 后台每 30 秒重放一次 spool（设计文档 §7.5）
var spoolReplayTask = Task.Run(async () =>
{
    using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));

    try
    {
        while (await timer.WaitForNextTickAsync(app.Lifetime.ApplicationStopping))
        {
            var result = await pipeline.ReplaySpoolAsync(app.Lifetime.ApplicationStopping);

            if (result.Replayed > 0)
            {
                app.Logger.LogInformation("spool 后台重放：成功 {Replayed} 个", result.Replayed);
            }
        }
    }
    catch (OperationCanceledException)
    {
        // 正常退出
    }
});

// ---------- 基础探针 ----------

app.MapGet("/healthz", () => Results.Ok(new
{
    status = "ok",
    uptimeSeconds = (long)uptime.Elapsed.TotalSeconds,
    logFile = fileLogger?.CurrentFilePath,
}));

app.MapGet("/readyz", (StorageRuntime runtime) =>
{
    var (ready, reason) = runtime.CheckReadiness();

    return ready
        ? Results.Ok(new { status = "ready" })
        : Results.Json(new { status = "not-ready", reason }, statusCode: StatusCodes.Status503ServiceUnavailable);
});

// ---------- 接入 / 管理路由 ----------

IngestEndpoints.Map(app);
AuthEndpoints.Map(app);
ApiKeyEndpoints.Map(app);
SettingsEndpoints.Map(app);
LogEndpoints.Map(app);
TraceEndpoints.Map(app);
MetadataEndpoints.Map(app);

app.MapGet("/api/stats", (HttpContext context, AdminDependencies deps) =>
{
    var failure = deps.Authorizer.Authorize(context, out _);
    if (failure is not null)
    {
        return failure;
    }

    var snapshot = StatsEndpoints.BuildSnapshot(new StatsContext(
        pipeline,
        storage.Meta,
        uptime,
        GetVersion(),
        storage.Paths.Root,
        storage.GetFreeDiskBytes(),
        GetDirectoryBytes(storage.Paths.TrashDirectory),
        app.Services.GetRequiredService<QueryMetrics>(),
        app.Services.GetRequiredService<QueryGate>().MaxConcurrency));

    return Results.Ok(snapshot);
});

// 内嵌 Web UI：SPA 回退到单文件 index.html（/api、/v1 等前缀不会被吞掉）
var requireFrontendBuild = builder.Configuration.GetValue("Frontend:RequireBuild", true);

try
{
    WebUiEndpoints.Map(app, requireFrontendBuild);
}
catch (InvalidOperationException ex)
{
    // 开发期常先起后端再构前端：这里只告警，仍然提供 API
    app.Logger.LogWarning("{Message}", ex.Message);
}

// ---------- 关闭：先排空管线，再释放存储 ----------

app.Lifetime.ApplicationStopping.Register(() =>
{
    try
    {
        pipeline.StopAsync().GetAwaiter().GetResult();
    }
    catch (Exception ex)
    {
        app.Logger.LogWarning(ex, "关闭时排空接入管线失败。");
    }
});

try
{
    app.Run();
}
finally
{
    try
    {
        await spoolReplayTask.WaitAsync(TimeSpan.FromSeconds(5));
    }
    catch (Exception)
    {
        // 后台重放任务的退出不影响关闭
    }

    await pipeline.DisposeAsync();
    storage.Dispose();
}

return 0;

static string GetVersion() =>
    Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "0.0.0";

static long GetDirectoryBytes(string directory)
{
    if (!Directory.Exists(directory))
    {
        return 0;
    }

    long total = 0;

    foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
    {
        try
        {
            total += new FileInfo(file).Length;
        }
        catch (IOException)
        {
            // 文件刚被删除
        }
    }

    return total;
}

/// <summary>
/// 供集成测试（<c>WebApplicationFactory&lt;Program&gt;</c>）引用入口程序集。
/// </summary>
public partial class Program
{
}
