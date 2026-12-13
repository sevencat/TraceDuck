using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using TraceDuck.Core.Query;
using TraceDuck.Core.Security;
using TraceDuck.Core.Time;
using TraceDuck.Query;
using TraceDuck.Query.Sql;
using TraceDuck.Server.Auth;

namespace TraceDuck.Server.Query;

/// <summary>
/// 日志查询端点。设计文档 §9.3、§9.4。
/// <para>
/// 校验顺序：认证 → 时间范围 → 关键词窗口 → 属性条件 → 执行。
/// 任何超限都返回 <c>400</c> 并说明"该怎么改"，而不是静默降级。
/// </para>
/// </summary>
public static class LogEndpoints
{
    /// <summary>注册日志查询路由。</summary>
    public static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/logs/search", async (
            HttpContext context,
            LogSearchRequest request,
            QueryDependencies deps) =>
        {
            var failure = Authorize(context, deps);
            if (failure is not null)
            {
                return failure;
            }

            if (!TryParseRange(request.From, request.To, out var range, out var rangeError, deps.Limits.MaxRangeDays))
            {
                return BadRequest("invalid-range", rangeError!);
            }

            if (!string.IsNullOrWhiteSpace(request.Keyword))
            {
                if (request.Keyword.Length > deps.Limits.MaxKeywordLength)
                {
                    return BadRequest(
                        "keyword-too-long",
                        $"关键词最多 {deps.Limits.MaxKeywordLength} 个字符。");
                }

                var maxKeywordWindow = TimeSpan.FromHours(deps.Limits.KeywordMaxHours);

                if (range.Duration > maxKeywordWindow)
                {
                    return BadRequest(
                        "keyword-range-too-large",
                        $"关键词检索最多 {deps.Limits.KeywordMaxHours} 小时，当前跨度 {range.Duration.TotalHours:F1} 小时，请缩小范围或去掉关键词。");
                }
            }

            if (request.Attributes is { Length: > 0 })
            {
                if (request.Attributes.Length > deps.Limits.MaxAttributeFilters)
                {
                    return BadRequest(
                        "too-many-attributes",
                        $"属性过滤最多 {deps.Limits.MaxAttributeFilters} 条。");
                }

                foreach (var attribute in request.Attributes)
                {
                    if (string.IsNullOrWhiteSpace(attribute.Key)
                        || !LogSqlBuilder.AttributeKeyPattern().IsMatch(attribute.Key))
                    {
                        return BadRequest("invalid-attribute-key", $"属性键不合法：{attribute.Key}");
                    }
                }
            }

            if (!TryBuildFilters(request, out var filters, out var filterError))
            {
                return BadRequest("invalid-filter", filterError!);
            }

            var facets = (request.Facets ?? ["service", "level"])
                .Where(static f => f is "service" or "level")
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            var descending = !string.Equals(request.Sort, "asc", StringComparison.OrdinalIgnoreCase);

            // 并发闸门：超过上限时排队，排队也满则 503（设计文档 §8.8）
            // `using var` 对 null 安全：未拿到槽位时不会误归还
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
                var result = await deps.Logs.SearchAsync(
                        range,
                        filters,
                        request.PageSize ?? deps.Limits.DefaultPageSize,
                        request.Cursor,
                        descending,
                        request.Histogram?.Buckets ?? 60,
                        facets,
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
        });

        endpoints.MapGet("/api/logs/{logId}", async (
            HttpContext context,
            string logId,
            QueryDependencies deps) =>
        {
            var failure = Authorize(context, deps);
            if (failure is not null)
            {
                return failure;
            }

            if (!Guid.TryParse(logId, out var parsedId))
            {
                return BadRequest("invalid-request", $"logId 不是合法的 UUID：{logId}");
            }

            var timestampText = context.Request.Query["timestamp"].ToString();

            if (!TryParseTimestamp(timestampText, out var timestamp))
            {
                return BadRequest("invalid-request", "必须带 timestamp 查询参数（ISO 8601），用于定位日文件与分区。");
            }

            var detail = await deps.Logs
                .GetDetailAsync(parsedId, timestamp, context.RequestAborted)
                .ConfigureAwait(false);

            if (detail is null)
            {
                return Results.Json(
                    new { error = "not-found", detail = "日志不存在，可能已过保留期。" },
                    statusCode: StatusCodes.Status404NotFound);
            }

            return Results.Ok(new
            {
                logId = detail.LogId,
                timestamp = detail.Timestamp,
                observedAt = detail.ObservedAt,
                level = detail.Level,
                service = detail.Service,
                environment = detail.Environment,
                host = detail.Host,
                logger = detail.Logger,
                message = detail.Message,
                exception = detail.Exception,
                traceId = detail.TraceId,
                spanId = detail.SpanId,
                attributes = detail.Attributes,
                resource = detail.Resource,
            });
        });
    }

    /// <summary>把查询结果投影成 API 契约的形状。</summary>
    private static object ToResponse(LogSearchResult result) => new
    {
        total = result.Total,
        totalIsExact = result.TotalIsExact,
        items = result.Items.Select(static item => new
        {
            logId = item.LogId,
            timestamp = item.Timestamp,
            level = item.Level,
            service = item.Service,
            environment = item.Environment,
            logger = item.Logger,
            messagePreview = item.MessagePreview,
            messageLength = item.MessageLength,
            hasException = item.HasException,
            traceId = item.TraceId,
            spanId = item.SpanId,
            attributes = item.Attributes,
        }),
        nextCursor = result.NextCursor,
        hasMore = result.HasMore,
        histogram = result.Histogram.Select(static bucket => new
        {
            from = bucket.From,
            to = bucket.To,
            count = bucket.Count,
            errorCount = bucket.ErrorCount,
        }),
        facets = result.Facets.ToDictionary(
            static pair => pair.Key,
            static pair => pair.Value.Select(static value => new { value = value.Value, count = value.Count })),
        scannedDays = result.ScannedDays,
        scannedPartitions = result.ScannedPartitions,
        durationMs = result.DurationMs,
        truncated = result.Truncated,
        warnings = result.Warnings,
    };

    private static IResult? Authorize(HttpContext context, QueryDependencies deps)
    {
        var auth = deps.Authenticator.Authenticate(context.Request);

        // admin 作用域本身已包含 query 位，因此查 Query 位即可
        if (auth.HasAnyScope(ApiKeyScope.Query))
        {
            return null;
        }

        // 浏览器 UI 用管理员令牌；未配置令牌时允许 loopback
        if (deps.Authorizer.Authorize(context, out _) is null)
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

    private static bool TryParseRange(
        string? from,
        string? to,
        out TimeRange range,
        out string? error,
        int maxRangeDays)
    {
        range = default;

        if (!TryParseTimestamp(from, out var start) || !TryParseTimestamp(to, out var end))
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

        range = TimeRange.Create(start, end, maxRangeDays);
        error = null;
        return true;
    }

    private static bool TryParseTimestamp(string? text, out DateTime value)
    {
        value = default;

        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        if (!DateTimeOffset.TryParse(
                text,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed))
        {
            return false;
        }

        value = DateTime.SpecifyKind(parsed.UtcDateTime, DateTimeKind.Utc);
        return true;
    }

    private static bool TryBuildFilters(
        LogSearchRequest request,
        out LogQueryFilters filters,
        out string? error)
    {
        filters = new LogQueryFilters();
        error = null;

        if (request.Services is { Length: > 50 } || request.Levels is { Length: > 50 })
        {
            error = "services / levels 最多各 50 个值。";
            return false;
        }

        var attributes = new List<AttributeFilter>(request.Attributes?.Length ?? 0);

        if (request.Attributes is not null)
        {
            foreach (var item in request.Attributes)
            {
                var op = (item.Op ?? "eq").Trim().ToLowerInvariant();

                AttributeOperator parsedOperator;

                switch (op)
                {
                    case "eq":
                        parsedOperator = AttributeOperator.Eq;
                        break;
                    case "neq":
                        parsedOperator = AttributeOperator.Neq;
                        break;
                    case "contains":
                        parsedOperator = AttributeOperator.Contains;
                        break;
                    case "exists":
                        parsedOperator = AttributeOperator.Exists;
                        break;
                    default:
                        error = $"未知的属性操作符：{item.Op}（支持 eq / neq / contains / exists）。";
                        return false;
                }

                attributes.Add(new AttributeFilter(item.Key!.Trim(), parsedOperator, item.Value));
            }
        }

        filters = new LogQueryFilters
        {
            Services = NormalizeList(request.Services),
            Levels = NormalizeList(request.Levels),
            Keyword = string.IsNullOrWhiteSpace(request.Keyword) ? null : request.Keyword.Trim(),
            TraceId = string.IsNullOrWhiteSpace(request.TraceId) ? null : request.TraceId.Trim().ToLowerInvariant(),
            SpanId = string.IsNullOrWhiteSpace(request.SpanId) ? null : request.SpanId.Trim().ToLowerInvariant(),
            Attributes = attributes,
        };

        return true;
    }

    private static IReadOnlyList<string> NormalizeList(string[]? values) =>
        values is null
            ? []
            : values
                .Where(static v => !string.IsNullOrWhiteSpace(v))
                .Select(static v => v.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToArray();
}

/// <summary>
/// 查询端点的依赖集合。
/// </summary>
/// <param name="Logs">日志查询后端（DuckDB 或 SQLite，由配置决定）。</param>
/// <param name="Limits">限制。</param>
/// <param name="Gate">并发闸门与指标（与链路查询共用）。</param>
/// <param name="Authenticator">API Key 校验。</param>
/// <param name="Authorizer">管理员鉴权（浏览器令牌与 loopback）。</param>
public sealed record QueryDependencies(
    ILogQueryStore Logs,
    QueryLimits Limits,
    QueryGate Gate,
    ApiKeyAuthenticator Authenticator,
    AdminAuthorizer Authorizer);
