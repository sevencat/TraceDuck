using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using TraceDuck.Core.Storage;
using TraceDuck.Storage;

namespace TraceDuck.Server.Admin;

/// <summary>
/// 系统设置与存储管理。设计文档 §9.8、§9.9。
/// <para>
/// 设置项存在 <c>meta/system.blite</c> 的 <c>app_settings</c> 集合里，因此改完重启仍然生效。
/// 返回的 `retentionDays` 等值优先读数据库，缺失时回落到配置文件/默认值。
/// </para>
/// </summary>
public static class SettingsEndpoints
{
    /// <summary>设置键（与设计文档 §5.2 的默认设置表一致）。</summary>
    private const string RetentionDaysKey = "retention_days";
    private const string MaxDiskBytesKey = "max_disk_bytes";
    private const string LateWindowDaysKey = "late_window_days";
    private const string KeywordMaxHoursKey = "keyword_max_hours";

    /// <summary>注册设置与存储路由。</summary>
    public static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/settings", (HttpContext context, AdminDependencies deps) =>
        {
            var failure = deps.Authorizer.Authorize(context, out _);
            if (failure is not null)
            {
                return failure;
            }

            return Results.Ok(BuildSettings(deps));
        });

        endpoints.MapPut("/api/settings", async (HttpContext context, UpdateSettingsRequest request, AdminDependencies deps) =>
        {
            var failure = deps.Authorizer.Authorize(context, out _);
            if (failure is not null)
            {
                return failure;
            }

            var errors = new Dictionary<string, string>();
            var retention = request.RetentionDays;

            if (retention is not null && (retention < 1 || retention > 365))
            {
                errors["retentionDays"] = "保留天数必须在 1~365 之间。";
            }

            if (request.MaxDiskBytes is < 0)
            {
                errors["maxDiskBytes"] = "磁盘上限不能为负数（0 表示不限）。";
            }

            if (request.LateWindowDays is < 0)
            {
                errors["lateWindowDays"] = "晚到窗口不能为负数。";
            }

            if (request.KeywordMaxHours is < 1 or > 24)
            {
                errors["keywordMaxHours"] = "关键词时间窗必须在 1~24 小时之间。";
            }

            if (errors.Count > 0)
            {
                return Results.Json(
                    new { error = "invalid-request", errors },
                    statusCode: StatusCodes.Status400BadRequest);
            }

            if (retention is not null)
            {
                deps.Meta.SetSetting(RetentionDaysKey, retention.Value.ToString(CultureInfo.InvariantCulture));
            }

            if (request.MaxDiskBytes is not null)
            {
                deps.Meta.SetSetting(MaxDiskBytesKey, request.MaxDiskBytes.Value.ToString(CultureInfo.InvariantCulture));
            }

            if (request.LateWindowDays is not null)
            {
                deps.Meta.SetSetting(LateWindowDaysKey, request.LateWindowDays.Value.ToString(CultureInfo.InvariantCulture));
            }

            if (request.KeywordMaxHours is not null)
            {
                deps.Meta.SetSetting(KeywordMaxHoursKey, request.KeywordMaxHours.Value.ToString(CultureInfo.InvariantCulture));
            }

            deps.Logger.LogInformation(
                "设置已更新：retention={Retention} maxDisk={MaxDisk} lateWindow={LateWindow} keywordHours={KeywordHours}",
                retention,
                request.MaxDiskBytes,
                request.LateWindowDays,
                request.KeywordMaxHours);

            // 保留天数变更后立即触发一次清理（设计文档 §5.7.1）
            if (retention is not null)
            {
                try
                {
                    var result = await deps.Retention
                        .RunAsync(retention.Value, context.RequestAborted)
                        .ConfigureAwait(false);

                    if (result.DeletedDays.Count > 0)
                    {
                        deps.Logger.LogInformation(
                            "设置变更触发保留清理：删除过期日文件 {DeletedDays} 个。",
                            result.DeletedDays.Count);
                    }
                }
                catch (OperationCanceledException)
                {
                    // 客户端断开不影响已经保存的设置
                }
                catch (Exception ex)
                {
                    deps.Logger.LogWarning(ex, "设置变更后执行保留清理失败，将在下一轮重试。");
                }
            }

            return Results.Ok(BuildSettings(deps));
        });

        endpoints.MapGet("/api/storage/files", (HttpContext context, AdminDependencies deps) =>
        {
            var failure = deps.Authorizer.Authorize(context, out _);
            if (failure is not null)
            {
                return failure;
            }

            var records = deps.Meta.ListDayFiles();
            var files = records
                .OrderByDescending(static r => r.Day)
                .Select(static r => new
                {
                    day = r.Day.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
                    status = DayFileRecord.ToDbValue(r.Status),
                    sizeBytes = r.SizeBytes,
                    logCount = r.LogCount,
                    spanCount = r.SpanCount,
                    traceCount = r.TraceCount,
                    minTime = r.MinTime,
                    maxTime = r.MaxTime,
                    schemaVersion = r.SchemaVersion,
                    createdAt = r.CreatedAt,
                    closedAt = r.ClosedAt,
                })
                .ToArray();

            return Results.Ok(new
            {
                totalBytes = records.Sum(static r => r.SizeBytes ?? 0),
                freeBytes = deps.GetFreeDiskBytes(),
                dataDir = deps.DataDirectory,
                files,
            });
        });

        endpoints.MapDelete("/api/storage/files/{day}", async (HttpContext context, string day, AdminDependencies deps) =>
        {
            var failure = deps.Authorizer.Authorize(context, out _);
            if (failure is not null)
            {
                return failure;
            }

            if (!DateOnly.TryParseExact(day, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            {
                return Results.Json(
                    new { error = "invalid-request", detail = "day 必须是 yyyyMMdd 格式。" },
                    statusCode: StatusCodes.Status400BadRequest);
            }

            // 二次确认：必须带 confirm=yyyyMMdd，避免误点
            var confirm = context.Request.Query["confirm"].ToString();

            if (!string.Equals(confirm, day, StringComparison.Ordinal))
            {
                return Results.Json(
                    new { error = "confirmation-required", detail = $"请带 confirm={day} 查询参数确认删除。" },
                    statusCode: StatusCodes.Status400BadRequest);
            }

            var record = deps.Meta.GetDayFile(parsed);

            if (record is null)
            {
                return Results.NotFound(new { error = "not-found", detail = $"{day} 没有对应的日文件。" });
            }

            if (record.Status == DayFileStatus.Active)
            {
                return Results.Json(
                    new { error = "conflict", detail = "该日期正在写入（active），不能删除。" },
                    statusCode: StatusCodes.Status409Conflict);
            }

            var deleted = await deps.DayFiles.TryDeleteAsync(parsed, context.RequestAborted);

            if (!deleted)
            {
                return Results.NotFound(new { error = "not-found" });
            }

            deps.Logger.LogWarning("已手动删除日文件 {Day}（{Size} 字节）", day, record.SizeBytes);

            return Results.NoContent();
        });
    }

    private static object BuildSettings(AdminDependencies deps)
    {
        var options = deps.StorageOptions;

        return new
        {
            retentionDays = deps.Meta.GetSettingInt(RetentionDaysKey, options.RetentionDays),
            maxDiskBytes = ReadLong(deps, MaxDiskBytesKey, options.MaxDiskBytes),
            lateWindowDays = deps.Meta.GetSettingInt(LateWindowDaysKey, options.LateWindowDays),
            keywordMaxHours = deps.Meta.GetSettingInt(KeywordMaxHoursKey, 2),
            dataDir = deps.DataDirectory,
            diskUsedBytes = deps.Meta.ListDayFiles().Sum(static r => r.SizeBytes ?? 0),
            freeBytes = deps.GetFreeDiskBytes(),
            version = deps.Version,
        };
    }

    private static long ReadLong(AdminDependencies deps, string key, long fallback)
    {
        var text = deps.Meta.GetSetting(key);

        return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : fallback;
    }
}

/// <summary>
/// 更新设置的请求体。字段为 <c>null</c> 表示不改。
/// </summary>
/// <param name="RetentionDays">保留天数。</param>
/// <param name="MaxDiskBytes">磁盘上限（0 不限）。</param>
/// <param name="LateWindowDays">晚到数据可写回天数。</param>
/// <param name="KeywordMaxHours">关键词检索最大时间窗。</param>
public sealed record UpdateSettingsRequest(
    int? RetentionDays,
    long? MaxDiskBytes,
    int? LateWindowDays,
    int? KeywordMaxHours);
