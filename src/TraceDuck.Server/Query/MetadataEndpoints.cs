using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using TraceDuck.Core.Query;
using TraceDuck.Core.Security;
using TraceDuck.Core.Telemetry;
using TraceDuck.Core.Time;
using TraceDuck.Query;
using TraceDuck.Server.Auth;

namespace TraceDuck.Server.Query;

/// <summary>
/// 元数据端点。设计文档 §9.7。
/// <para>
/// 前端筛选下拉依赖这里：服务名、环境、操作名。带 10 秒缓存（服务层实现）。
/// </para>
/// </summary>
public static class MetadataEndpoints
{
    /// <summary>注册元数据路由。</summary>
    public static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/metadata/services", async (
            HttpContext context,
            MetadataDependencies deps) =>
        {
            var failure = Authorize(context, deps.Authenticator, deps.Authorizer);
            if (failure is not null)
            {
                return failure;
            }

            if (!TryParseRange(context, deps.Limits.MaxRangeDays, out var range, out var error))
            {
                return Results.Json(
                    new { error = "invalid-range", detail = error },
                    statusCode: StatusCodes.Status400BadRequest);
            }

            var withCounts = !string.Equals(
                context.Request.Query["withCounts"].ToString(),
                "false",
                StringComparison.OrdinalIgnoreCase);

            var result = await deps.Metadata
                .QueryAsync(range, withOperations: false, service: null, deps.Limits.MaxFacetValues, context.RequestAborted)
                .ConfigureAwait(false);

            return Results.Ok(new
            {
                services = result.Services.Select(service => new
                {
                    name = service.Name,
                    count = withCounts ? service.Count : 0,
                }),
                levels = AllLevels,
                environments = result.Environments.Select(static e => e.Name),
                scannedDays = result.ScannedDays,
                durationMs = result.DurationMs,
                warnings = result.Warnings,
            });
        });

        endpoints.MapGet("/api/metadata/operations", async (
            HttpContext context,
            MetadataDependencies deps) =>
        {
            var failure = Authorize(context, deps.Authenticator, deps.Authorizer);
            if (failure is not null)
            {
                return failure;
            }

            if (!TryParseRange(context, deps.Limits.MaxRangeDays, out var range, out var error))
            {
                return Results.Json(
                    new { error = "invalid-range", detail = error },
                    statusCode: StatusCodes.Status400BadRequest);
            }

            var service = context.Request.Query["service"].ToString();
            var withCounts = !string.Equals(
                context.Request.Query["withCounts"].ToString(),
                "false",
                StringComparison.OrdinalIgnoreCase);

            var result = await deps.Metadata
                .QueryAsync(
                    range,
                    withOperations: true,
                    string.IsNullOrWhiteSpace(service) ? null : service.Trim(),
                    deps.Limits.MaxFacetValues,
                    context.RequestAborted)
                .ConfigureAwait(false);

            return Results.Ok(new
            {
                service = string.IsNullOrWhiteSpace(service) ? null : service.Trim(),
                operations = result.Operations.Select(operation => new
                {
                    name = operation.Name,
                    count = withCounts ? operation.Count : 0,
                }),
                scannedDays = result.ScannedDays,
                durationMs = result.DurationMs,
                warnings = result.Warnings,
            });
        });
    }

    /// <summary>级别集合固定，不查库。</summary>
    private static readonly string[] AllLevels =
    [
        TelemetryLevel.Trace.ToWireValue(),
        TelemetryLevel.Debug.ToWireValue(),
        TelemetryLevel.Info.ToWireValue(),
        TelemetryLevel.Warn.ToWireValue(),
        TelemetryLevel.Error.ToWireValue(),
        TelemetryLevel.Fatal.ToWireValue(),
    ];

    private static IResult? Authorize(
        HttpContext context,
        ApiKeyAuthenticator authenticator,
        AdminAuthorizer authorizer)
    {
        var auth = authenticator.Authenticate(context.Request);

        if (auth.HasAnyScope(ApiKeyScope.Query))
        {
            return null;
        }

        if (authorizer.Authorize(context, out _) is null)
        {
            return null;
        }

        return auth.IsAuthenticated
            ? Results.Json(
                new { error = "forbidden", detail = "当前凭据缺少 query 作用域。" },
                statusCode: StatusCodes.Status403Forbidden)
            : Results.Json(
                new { error = "unauthorized" },
                statusCode: StatusCodes.Status401Unauthorized);
    }

    /// <summary>
    /// 解析时间窗：`from`/`to` 必填；缺失时默认最近 1 小时（下拉框不该因缺参而报错）。
    /// </summary>
    private static bool TryParseRange(
        HttpContext context,
        int maxRangeDays,
        out TimeRange range,
        out string? error)
    {
        var now = DateTime.UtcNow;
        var fromText = context.Request.Query["from"].ToString();
        var toText = context.Request.Query["to"].ToString();

        var from = TryParseTimestamp(fromText) ?? now.AddHours(-1);
        var to = TryParseTimestamp(toText) ?? now;

        if (from >= to)
        {
            range = default;
            error = "结束时间必须晚于开始时间。";
            return false;
        }

        if (to - from > TimeSpan.FromDays(maxRangeDays))
        {
            range = default;
            error = $"时间跨度最多 {maxRangeDays} 天。";
            return false;
        }

        range = TimeRange.Create(from, to, maxRangeDays);
        error = null;
        return true;
    }

    private static DateTime? TryParseTimestamp(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        if (!DateTimeOffset.TryParse(
                text,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed))
        {
            return null;
        }

        return DateTime.SpecifyKind(parsed.UtcDateTime, DateTimeKind.Utc);
    }
}

/// <summary>
/// 元数据端点的依赖集合。
/// </summary>
/// <param name="Metadata">元数据聚合服务。</param>
/// <param name="Limits">查询限制。</param>
/// <param name="Authenticator">API Key 校验。</param>
/// <param name="Authorizer">管理员鉴权。</param>
public sealed record MetadataDependencies(
    MetadataQueryService Metadata,
    QueryLimits Limits,
    ApiKeyAuthenticator Authenticator,
    AdminAuthorizer Authorizer);
