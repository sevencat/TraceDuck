using System.Diagnostics;
using System.Reflection;
using NLog.Extensions.Logging;
using TraceDuck.Ingest.Otlp;
using TraceDuck.Ingest.Pipeline;
using TraceDuck.Core.Query;
using TraceDuck.Core.Storage;
using TraceDuck.Core.Telemetry;
using TraceDuck.Server.Admin;
using TraceDuck.Server.Auth;
using TraceDuck.Server.Ingest;
using TraceDuck.Server.Query;
using TraceDuck.Server.Storage;
using TraceDuck.Server.WebUi;
using TraceDuck.Storage;

/// <summary>
/// 服务入口：解析配置、装配存储与管线、注册端点并运行 Kestrel。
/// </summary>
/// <remarks>
/// 集成测试用 <c>WebApplicationFactory&lt;Program&gt;</c> 引用本程序集，所以这里必须是
/// 普通的 public 类——<c>static class</c> 不能作泛型实参。
/// </remarks>
public sealed class Program
{
    private Program()
    {
    }

    /// <summary>启动服务并阻塞到关闭；返回值作为进程退出码（0 表示正常）。</summary>
    public static async Task<int> Main(string[] args)
    {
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

        // ---------- 内部日志（NLog） ----------
        // 只负责加载 nlog.config：写哪个文件、怎么滚动、保留多久、什么级别，全部以配置文件为准，
        // 代码不再覆盖其中任何设置。
        LoadNLog(Path.Combine(AppContext.BaseDirectory, "nlog.config"));

        // 统一交给 NLog 输出：清掉默认控制台 Provider，否则同一条日志会打印两遍
        builder.Logging.ClearProviders();
        builder.Logging.AddNLog();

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

        builder.Services.AddSingleton(ingestOptions);
        builder.Services.AddSingleton(httpOptions);
        builder.Services.AddSingleton(telemetryLimits);
        builder.Services.AddSingleton(queryLimits);
        builder.Services.AddSingleton<QueryMetrics>();
        builder.Services.AddSingleton(sp => new QueryGate(20, sp.GetRequiredService<QueryMetrics>()));
        builder.Services.AddSingleton<IngestionPipeline>();
        builder.Services.AddSingleton(sp => new RetentionService(
            storage.Meta,
            storage.Catalog,
            storage.Paths,
            sp.GetService<TimeProvider>(),
            sp.GetRequiredService<ILogger<RetentionService>>()));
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
            sp.GetRequiredService<ILogger<AdminDependencies>>(),
            sp.GetRequiredService<RetentionService>()));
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

        var logFilePath = ResolveLogFilePath();

        if (logFilePath is not null)
        {
            app.Logger.LogInformation("内部日志：{LogFile}（由 nlog.config 决定）", logFilePath);
        }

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

        // 保留清理：启动后立即执行一次，之后每小时一次（设计文档 §5.7.1）
        var retentionEnabled = builder.Configuration.GetValue("Retention:Enabled", true);
        var retentionService = app.Services.GetRequiredService<RetentionService>();
        var retentionTask = Task.CompletedTask;

        if (retentionEnabled)
        {
            retentionTask = Task.Run(async () =>
            {
                try
                {
                    await retentionService
                        .RunAsync(CurrentRetentionDays(), app.Lifetime.ApplicationStopping)
                        .ConfigureAwait(false);

                    using var timer = new PeriodicTimer(TimeSpan.FromHours(1));

                    while (await timer.WaitForNextTickAsync(app.Lifetime.ApplicationStopping).ConfigureAwait(false))
                    {
                        await retentionService
                            .RunAsync(CurrentRetentionDays(), app.Lifetime.ApplicationStopping)
                            .ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    // 正常退出
                }
                catch (Exception ex)
                {
                    app.Logger.LogWarning(ex, "保留清理任务异常退出。");
                }

                int CurrentRetentionDays() =>
                    storage.Meta.GetSettingInt("retention_days", storage.Options.RetentionDays);
            });
        }

        // ---------- 基础探针 ----------

        app.MapGet("/healthz", () => Results.Ok(new
        {
            status = "ok",
            uptimeSeconds = (long)uptime.Elapsed.TotalSeconds,
            // 直接把 nlog.config 里文件目标的 fileName 渲染出来，避免这里再推算一遍路径
            logFile = logFilePath,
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

            try
            {
                await retentionTask.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception)
            {
                // 后台保留清理任务的退出不影响关闭
            }

            await pipeline.DisposeAsync();
            storage.Dispose();
        }

        return 0;
    }

    /// <summary>
    /// 加载 <c>nlog.config</c>。目录、滚动、保留、级别一律以配置文件为准，这里不做任何覆盖。
    /// </summary>
    /// <param name="configPath">配置文件的绝对路径。</param>
    /// <remarks>
    /// 配置缺失或写错时不能让服务起不来：退回"只输出控制台"的最小配置，并把原因打到 stderr。
    /// </remarks>
    private static void LoadNLog(string configPath)
    {
        if (File.Exists(configPath))
        {
            try
            {
                // 直接构造而不走 LogManager.Setup()：那个 fluent API 在 NLog 命名空间里，
                // 会和 Microsoft.Extensions.Logging.LogLevel 同名冲突。
                NLog.LogManager.Configuration = new NLog.Config.XmlLoggingConfiguration(configPath);
                return;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"读取 {configPath} 失败，回退到控制台日志：{ex.Message}");
            }
        }

        var fallback = new NLog.Config.LoggingConfiguration();
        var console = new NLog.Targets.ConsoleTarget("console")
        {
            Layout = "${longdate}|${level:uppercase=true:padding=-5}|${logger}|${message}${onexception:|${exception:format=tostring}}",
        };

        fallback.LoggingRules.Add(new NLog.Config.LoggingRule("*", NLog.LogLevel.Trace, console));
        NLog.LogManager.Configuration = fallback;
    }

    /// <summary>
    /// 渲染 nlog.config 里第一个文件目标的 <c>fileName</c>，供 <c>/healthz</c> 展示；没有则返回 <see langword="null"/>。
    /// </summary>
    /// <remarks>
    /// 沿 <c>AsyncTargetWrapper</c> 之类的包装链查找：配置里常写 <c>&lt;targets async="true"&gt;</c>，
    /// 真正的 <see cref="NLog.Targets.FileTarget"/> 会被包一层。
    /// </remarks>
    private static string? ResolveLogFilePath()
    {
        foreach (var target in NLog.LogManager.Configuration?.AllTargets ?? [])
        {
            var current = target;

            for (var depth = 0; depth < 8; depth++)
            {
                if (current is NLog.Targets.FileTarget file)
                {
                    try
                    {
                        var rendered = file.FileName?.Render(NLog.LogEventInfo.CreateNullEvent());
                        return string.IsNullOrWhiteSpace(rendered) ? null : Path.GetFullPath(rendered);
                    }
                    catch (Exception)
                    {
                        return null;
                    }
                }

                if (current is NLog.Targets.Wrappers.WrapperTargetBase { WrappedTarget: { } inner })
                {
                    current = inner;
                    continue;
                }

                break;
            }
        }

        return null;
    }

    private static string GetVersion() =>
        Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "0.0.0";

    private static long GetDirectoryBytes(string directory)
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
}
