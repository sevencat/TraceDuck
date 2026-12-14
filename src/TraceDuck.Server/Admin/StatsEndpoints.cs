using System.Diagnostics;
using Microsoft.Extensions.Logging;
using TraceDuck.Core.Storage;
using TraceDuck.Server.Auth;
using TraceDuck.Storage;

namespace TraceDuck.Server.Admin;

/// <summary>
/// 管理接口的依赖集合。
/// </summary>
/// <param name="Meta">元数据库（设置、API Key、日文件注册表）。</param>
/// <param name="Authorizer">管理员鉴权。</param>
/// <param name="Authenticator">API Key 校验（用于让缓存失效）。</param>
/// <param name="Limiter">按 IP 的鉴权失败限流。</param>
/// <param name="DayFiles">遥测存储目录（手动删除某天时使用）。</param>
/// <param name="StorageOptions">存储配置（设置项的回落值）。</param>
/// <param name="DataDirectory">数据根目录。</param>
/// <param name="FreeDiskBytes">剩余磁盘空间读取器。</param>
/// <param name="Version">程序版本。</param>
/// <param name="Logger">日志。</param>
/// <param name="Retention">保留策略清理（设置变更后立即触发一次）。</param>
public sealed record AdminDependencies(
    IMetaStore Meta,
    AdminAuthorizer Authorizer,
    ApiKeyAuthenticator Authenticator,
    AuthAttemptLimiter Limiter,
    IStorageCatalog DayFiles,
    StorageOptions StorageOptions,
    string DataDirectory,
    Func<long?> FreeDiskBytes,
    string Version,
    ILogger<AdminDependencies> Logger,
    RetentionService Retention)
{
    /// <summary>剩余磁盘空间（字节）。</summary>
    public long? GetFreeDiskBytes() => FreeDiskBytes();
}

/// <summary>
/// 统计与存储概览。设计文档 §9.9。
/// </summary>
public static class StatsEndpoints
{
    /// <summary>
    /// 构建 <c>/api/stats</c> 的响应体。
    /// </summary>
    public static object BuildSnapshot(StatsContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var metrics = context.Pipeline.Metrics;
        var dayFiles = context.Meta.ListDayFiles();

        return new
        {
            uptimeSeconds = (long)context.Uptime.Elapsed.TotalSeconds,
            version = context.Version,
            ingest = new
            {
                logsReceived = metrics.LogsReceived,
                logsAccepted = metrics.LogsAccepted,
                logsRejected = metrics.LogsRejected,
                logsWritten = metrics.LogsWritten,
                spansReceived = metrics.SpansReceived,
                spansAccepted = metrics.SpansAccepted,
                spansRejected = metrics.SpansRejected,
                spansWritten = metrics.SpansWritten,
                queueDepthLogs = context.Pipeline.LogQueueDepth,
                queueDepthSpans = context.Pipeline.SpanQueueDepth,
                queueCapacity = context.Pipeline.Capacity,
                lastFlushMs = metrics.LastWriteMilliseconds,
                writeFailures = metrics.WriteFailures,
                spoiledBatches = metrics.SpoiledBatches,
                spoolBytes = context.Pipeline.SpoolStore?.CurrentBytes ?? 0,
            },
            storage = new
            {
                dayFiles = dayFiles.Count,
                totalBytes = dayFiles.Sum(static d => d.SizeBytes ?? 0),
                trashBytes = context.TrashBytes,
                dataDir = context.DataDirectory,
                freeBytes = context.FreeBytes,
            },
            query = new
            {
                active = context.QueryMetrics.Active,
                queued = context.QueryMetrics.Queued,
                total = context.QueryMetrics.Total,
                avgDurationMs = context.QueryMetrics.AverageDurationMilliseconds,
                maxDurationMs = context.QueryMetrics.MaxDurationMilliseconds,
                timeouts = context.QueryMetrics.Timeouts,
                failed = context.QueryMetrics.Failed,
                rejected = context.QueryMetrics.Rejected,
                concurrencyLimit = context.QueryConcurrencyLimit,
            },
            warnings = BuildWarnings(context),
        };
    }

    private static IReadOnlyList<string> BuildWarnings(StatsContext context)
    {
        var warnings = new List<string>(2);
        var capacity = context.Pipeline.Capacity;
        var depth = context.Pipeline.LogQueueDepth;

        if (capacity > 0 && depth > capacity * 0.7)
        {
            warnings.Add($"日志队列深度 {depth} 已超过容量的 70%（{capacity}）。");
        }

        var spanDepth = context.Pipeline.SpanQueueDepth;
        if (capacity > 0 && spanDepth > capacity * 0.7)
        {
            warnings.Add($"Span 队列深度 {spanDepth} 已超过容量的 70%（{capacity}）。");
        }

        if (context.Pipeline.Metrics.SpoiledBatches > 0)
        {
            warnings.Add($"已有 {context.Pipeline.Metrics.SpoiledBatches} 个批次写入失败并进入 spool。");
        }

        if (context.QueryMetrics.Timeouts > 0)
        {
            warnings.Add($"查询超时累计 {context.QueryMetrics.Timeouts} 次（平均耗时 {context.QueryMetrics.AverageDurationMilliseconds} ms）。");
        }

        if (context.QueryMetrics.Rejected > 0)
        {
            warnings.Add($"查询并发已满导致拒绝累计 {context.QueryMetrics.Rejected} 次。");
        }

        return warnings;
    }
}

/// <summary>
/// 统计端点运行时需要的上下文。
/// </summary>
/// <param name="Pipeline">接入管线。</param>
/// <param name="Meta">元数据库。</param>
/// <param name="Uptime">进程启动计时。</param>
/// <param name="Version">程序版本。</param>
/// <param name="DataDirectory">数据目录。</param>
/// <param name="FreeBytes">磁盘剩余字节。</param>
/// <param name="TrashBytes">trash 目录占用字节。</param>
/// <param name="QueryMetrics">查询指标。</param>
/// <param name="QueryConcurrencyLimit">查询并发上限。</param>
public sealed record StatsContext(
    TraceDuck.Ingest.Pipeline.IngestionPipeline Pipeline,
    IMetaStore Meta,
    Stopwatch Uptime,
    string Version,
    string DataDirectory,
    long? FreeBytes,
    long TrashBytes,
    TraceDuck.Core.Query.QueryMetrics QueryMetrics,
    int QueryConcurrencyLimit);
