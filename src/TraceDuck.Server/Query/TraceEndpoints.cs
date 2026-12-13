using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using TraceDuck.Core.Query;
using TraceDuck.Core.Time;
using TraceDuck.Query;
using TraceDuck.Query.Sql;
using TraceDuck.Server.Auth;

namespace TraceDuck.Server.Query;

/// <summary>
/// 链路查询端点。设计文档 §9.5、§9.6。
/// </summary>
public static class TraceEndpoints
{
    /// <summary>注册链路查询路由。</summary>
    public static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/traces/search", async (
            HttpContext context,
            TraceSearchRequest request,
            TraceQueryDependencies deps) =>
        {
            var failure = Authorize(context, deps.Authenticator, deps.Authorizer);
            if (failure is not null)
            {
                return failure;
            }

            if (!TryParseRange(request.From, request.To, out var range, out var rangeError, deps.Limits.MaxRangeDays))
            {
                return BadRequest("invalid-range", rangeError!);
            }

            var minDurationUs = request.MinDurationMs is > 0
                ? (long)(request.MinDurationMs.Value * 1000)
                : (long?)null;

            var tag = default(AttributeFilter?);

            if (request.Tag is not null)
            {
                if (string.IsNullOrWhiteSpace(request.Tag.Key)
                    || !LogSqlBuilder.AttributeKeyPattern().IsMatch(request.Tag.Key))
                {
                    return BadRequest("invalid-tag-key", $"Tag 键不合法：{request.Tag.Key}");
                }

                var op = (request.Tag.Op ?? "eq").Trim().ToLowerInvariant();

                if (op != "eq")
                {
                    return BadRequest("invalid-tag-op", $"Tag 过滤 v1 只支持 eq，收到 {request.Tag.Op}");
                }

                tag = new AttributeFilter(request.Tag.Key.Trim(), AttributeOperator.Eq, request.Tag.Value);
            }

            var filters = new TraceQueryFilters
            {
                RootService = string.IsNullOrWhiteSpace(request.Service) ? null : request.Service.Trim(),
                RootOperation = string.IsNullOrWhiteSpace(request.Operation) ? null : request.Operation.Trim(),
                MinDurationUs = minDurationUs,
                OnlyError = request.OnlyError ?? false,
                Tag = tag,
            };

            // durationDesc 先用开始时间倒序取页，再在服务层按耗时重排（数据量受页大小约束）
            var descending = !string.Equals(request.Sort, "asc", StringComparison.OrdinalIgnoreCase);

            // 并发闸门：与日志查询共用同一组槽位与指标
            var lease = await deps.Gate.TryEnterAsync(context.RequestAborted).ConfigureAwait(false);

            if (lease is null)
            {
                return Results.Json(
                    new { error = "query-busy", detail = "查询并发已满，请稍后重试。" },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            using (lease)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                timeout.CancelAfter(TimeSpan.FromSeconds(deps.Limits.TimeoutSeconds));

                try
                {
                    var result = await deps.Traces.SearchAsync(
                            range,
                            filters,
                            request.PageSize ?? 50,
                            request.Cursor,
                            descending,
                            timeout.Token)
                        .ConfigureAwait(false);

                    return Results.Ok(ToResponse(result));
                }
                catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
                {
                    lease.MarkTimeout();

                    return Results.Json(
                        new
                        {
                            error = "query-timeout",
                            detail = $"查询超过 {deps.Limits.TimeoutSeconds} 秒未完成，请缩小时间范围或增加过滤条件。",
                        },
                        statusCode: StatusCodes.Status504GatewayTimeout);
                }
                catch (Exception)
                {
                    lease.MarkFailed();
                    throw;
                }
            }
        });

        endpoints.MapGet("/api/traces/{traceId}", async (
            HttpContext context,
            string traceId,
            TraceQueryDependencies deps) =>
        {
            var failure = Authorize(context, deps.Authenticator, deps.Authorizer);
            if (failure is not null)
            {
                return failure;
            }

            if (!IsValidTraceId(traceId))
            {
                return BadRequest("invalid-trace-id", "traceId 必须是 32 位十六进制。");
            }

            var from = TryParseTimestamp(context.Request.Query["from"].ToString());
            var to = TryParseTimestamp(context.Request.Query["to"].ToString());

            if (from is not null && to is not null && from >= to)
            {
                return BadRequest("invalid-range", "from 必须早于 to。");
            }

            // 并发闸门：`using var` 对 null 安全，未拿到槽位时不会归还
            using var lease = await deps.Gate.TryEnterAsync(context.RequestAborted).ConfigureAwait(false);

            if (lease is null)
            {
                return Results.Json(
                    new { error = "query-busy", detail = "查询并发已满，请稍后重试。" },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            timeout.CancelAfter(TimeSpan.FromSeconds(deps.Limits.TimeoutSeconds));

            try
            {
                var detail = await deps.Traces
                    .GetDetailAsync(
                        traceId.ToLowerInvariant(),
                        from,
                        to,
                        Math.Max(1, deps.RetentionDays()),
                        timeout.Token)
                    .ConfigureAwait(false);

                if (detail is null)
                {
                    return Results.Json(
                        new { error = "not-found", detail = "链路不存在，可能已过保留期。" },
                        statusCode: StatusCodes.Status404NotFound);
                }

                return Results.Ok(new
                {
                    traceId = detail.TraceId,
                    startTime = detail.StartTime,
                    endTime = detail.EndTime,
                    totalDurationUs = detail.TotalDurationUs,
                    rootService = detail.RootService,
                    rootOperation = detail.RootOperation,
                    spanCount = detail.SpanCount,
                    errorCount = detail.ErrorCount,
                    services = detail.Services,
                    incomplete = detail.Incomplete,
                    orphanCount = detail.OrphanCount,
                    truncated = detail.Truncated,
                    warnings = detail.Warnings,
                    spans = detail.Spans.Select(static span => new
                    {
                        spanId = span.SpanId,
                        parentSpanId = span.ParentSpanId,
                        depth = span.Depth,
                        service = span.Service,
                        operation = span.Operation,
                        kind = span.Kind,
                        startTime = span.StartTime,
                        offsetUs = span.OffsetUs,
                        durationUs = span.DurationUs,
                        status = span.Status,
                        statusMessage = span.StatusMessage,
                        hasError = span.HasError,
                        isOrphan = span.IsOrphan,
                        hasChildren = span.HasChildren,
                        attributes = span.Attributes,
                        events = span.Events,
                    }),
                    logs = detail.Logs.Select(static log => new
                    {
                        logId = log.LogId,
                        timestamp = log.Timestamp,
                        level = log.Level,
                        service = log.Service,
                        spanId = log.SpanId,
                        messagePreview = log.MessagePreview,
                        attributes = log.Attributes,
                    }),
                    logsTruncated = detail.LogsTruncated,
                });
            }
            catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
            {
                lease.MarkTimeout();

                return Results.Json(
                    new
                    {
                        error = "query-timeout",
                        detail = $"查询超过 {deps.Limits.TimeoutSeconds} 秒未完成。",
                    },
                    statusCode: StatusCodes.Status504GatewayTimeout);
            }
        });
    }

    private static object ToResponse(TraceSearchResult result) => new
    {
        total = result.Total,
        totalIsExact = result.TotalIsExact,
        items = result.Items.Select(static item => new
        {
            traceId = item.TraceId,
            rootService = item.RootService,
            rootOperation = item.RootOperation,
            startTime = item.StartTime,
            endTime = item.EndTime,
            durationUs = item.DurationUs,
            spanCount = item.SpanCount,
            errorCount = item.ErrorCount,
            hasError = item.HasError,
            incomplete = item.IsIncomplete,
        }),
        nextCursor = result.NextCursor,
        hasMore = result.HasMore,
        scannedDays = result.ScannedDays,
        durationMs = result.DurationMs,
        warnings = result.Warnings,
    };

    private static IResult? Authorize(
        HttpContext context,
        ApiKeyAuthenticator authenticator,
        AdminAuthorizer authorizer)
    {
        var auth = authenticator.Authenticate(context.Request);

        if (auth.HasAnyScope(Core.Security.ApiKeyScope.Query))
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

    private static IResult BadRequest(string error, string detail) =>
        Results.Json(new { error, detail }, statusCode: StatusCodes.Status400BadRequest);

    private static bool IsValidTraceId(string value) =>
        value.Length == 32 && value.All(Uri.IsHexDigit);

    private static bool TryParseRange(
        string? from,
        string? to,
        out TimeRange range,
        out string? error,
        int maxRangeDays)
    {
        range = default;

        var start = TryParseTimestamp(from);
        var end = TryParseTimestamp(to);

        if (start is null || end is null)
        {
            error = "from / to 必填，且必须是 ISO 8601 时间（带 Z 或偏移）。";
            return false;
        }

        if (start >= end)
        {
            error = "结束时间必须晚于开始时间。";
            return false;
        }

        if (end - start > TimeSpan.FromDays(maxRangeDays))
        {
            error = $"时间跨度最多 {maxRangeDays} 天，请缩小范围。";
            return false;
        }

        range = TimeRange.Create(start.Value, end.Value, maxRangeDays);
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
/// 链路查询端点的依赖集合。
/// </summary>
/// <param name="Traces">链路查询服务。</param>
/// <param name="Limits">限制。</param>
/// <param name="Gate">并发闸门与指标（与日志查询共用）。</param>
/// <param name="RetentionDays">保留天数读取器（运行时以数据库设置为准）。</param>
/// <param name="Authenticator">API Key 校验。</param>
/// <param name="Authorizer">管理员鉴权。</param>
public sealed record TraceQueryDependencies(
    TraceQueryService Traces,
    QueryLimits Limits,
    QueryGate Gate,
    Func<int> RetentionDays,
    ApiKeyAuthenticator Authenticator,
    AdminAuthorizer Authorizer);
