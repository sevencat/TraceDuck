using System.Diagnostics;
using TraceDuck.Storage;
using TraceDuck.Storage.Logging;

var builder = WebApplication.CreateBuilder(args);
var uptime = Stopwatch.StartNew();

// 存储配置：TraceDuck 节点，缺失时用默认值（data/ 位于 exe 同级）
var storageOptions = builder.Configuration.GetSection("TraceDuck").Get<StorageOptions>() ?? new StorageOptions();

// 启动即初始化存储；失败直接退出并打印原因（不带着半可用状态启动）
StorageEnvironment environment;

try
{
    environment = StorageEnvironment.Open(storageOptions, AppContext.BaseDirectory);
}
catch (Exception ex)
{
    Console.Error.WriteLine($"TraceDuck 启动失败：{ex.Message}");
    return 1;
}

// 内部日志：控制台 + <DataDir>/logs/traceduck-yyyyMMdd.log（UTC 按天滚动，默认保留 7 天）
var fileLoggingEnabled = builder.Configuration.GetValue("Logging:File:Enabled", true);
var fileLoggerOptions = new FileLoggerOptions
{
    Directory = environment.Paths.LogsDirectory,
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

builder.Services.AddSingleton(environment);
builder.Services.AddSingleton(environment.Paths);
builder.Services.AddSingleton(environment.Meta);
builder.Services.AddSingleton(environment.DayFiles);

var app = builder.Build();

app.Logger.LogInformation(
    "TraceDuck 启动：DataDir={DataDir} 保留 {RetentionDays} 天 磁盘上限 {MaxDiskBytes} 字节（0 表示不限）",
    environment.Paths.Root,
    environment.Options.RetentionDays,
    environment.Options.MaxDiskBytes);

app.Logger.LogInformation(
    "内部日志：{LogDirectory}（保留 {RetainDays} 天，按 UTC 天滚动）",
    environment.Paths.LogsDirectory,
    fileLoggerOptions.RetainDays);

// 存活探针：进程活着即 200
app.MapGet("/healthz", (StorageEnvironment env) => Results.Ok(new
{
    status = "ok",
    uptimeSeconds = (long)uptime.Elapsed.TotalSeconds,
    logFile = fileLogger?.CurrentFilePath,
}));

// 就绪探针：元数据库可读、数据目录可写才 200
app.MapGet("/readyz", (StorageEnvironment env) =>
{
    var (ready, reason) = env.CheckReadiness();

    return ready
        ? Results.Ok(new { status = "ready" })
        : Results.Json(new { status = "not-ready", reason }, statusCode: StatusCodes.Status503ServiceUnavailable);
});

// 临时根路由：前端尚未构建时给出明确提示，而不是空白页
app.MapGet("/", () => Results.Text(
    "TraceDuck 服务已启动。Web UI 尚未构建（web/ → src/TraceDuck.Server/WebUI/index.html.gz）。",
    "text/plain; charset=utf-8"));

app.Lifetime.ApplicationStopping.Register(environment.Dispose);

try
{
    app.Run();
}
finally
{
    environment.Dispose();
}

return 0;
