using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using TraceDuck.Core.Security;
using TraceDuck.Core.Telemetry;
using TraceDuck.Ingest;
using TraceDuck.Ingest.Json;
using TraceDuck.Ingest.Otlp;
using TraceDuck.Ingest.Pipeline;
using TraceDuck.Server.Auth;

namespace TraceDuck.Server.Ingest;

/// <summary>
/// 接入端点。设计文档 §6.1、§6.4、§6.6。
/// <para>
/// 三个入口：OTLP Logs、OTLP Traces（Protobuf + JSON + gzip）、私有 JSON 批量。
/// 全部要求具备 <c>ingest</c> 作用域的 API Key。
/// </para>
/// </summary>
public static class IngestEndpoints
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>注册全部接入路由。</summary>
    public static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost(
            "/v1/logs",
            (HttpContext context, IngestDependencies deps) => HandleOtlpLogsAsync(context, deps));

        endpoints.MapPost(
            "/v1/traces",
            (HttpContext context, IngestDependencies deps) => HandleOtlpTracesAsync(context, deps));

        endpoints.MapPost(
            "/api/ingest/logs",
            (HttpContext context, IngestDependencies deps) => HandlePrivateLogsAsync(context, deps));

        // 明确不支持 metrics：返回 404，避免客户端误以为可以上报
        endpoints.MapMethods(
            "/v1/metrics",
            ["GET", "POST"],
            () => Results.NotFound(new { error = "metrics are not supported by TraceDuck v1" }));
    }

    private static async Task<IResult> HandleOtlpLogsAsync(HttpContext context, IngestDependencies deps)
    {
        var failure = Authorize(context, deps);
        if (failure is not null)
        {
            return failure;
        }

        var body = await ReadBodyAsync(context, deps).ConfigureAwait(false);
        if (body.Result is not null)
        {
            return body.Result;
        }

        var format = DetectFormat(context.Request);
        var parsed = format == PayloadFormat.Json
            ? OtlpJsonParser.ParseLogs(body.Bytes, deps.Limits)
            : OtlpLogsParser.ParseProtobuf(body.Bytes, deps.Limits);

        var queueFull = 0;

        foreach (var entry in parsed.Items)
        {
            if (!deps.Pipeline.TryEnqueueLog(entry))
            {
                queueFull++;
            }
        }

        var rejected = parsed.Rejected + queueFull;
        var errorMessage = BuildErrorMessage(queueFull, parsed, "log record");

        NoteResult(context, deps, format, rejected, queueFull, "logs");

        return format == PayloadFormat.Json
            ? OtlpJsonResponse("rejectedLogRecords", rejected, errorMessage)
            : OtlpProtobufResponse(
                OtlpResponseEncoder.EncodeLogsResponse(rejected, errorMessage),
                queueFull);
    }

    private static async Task<IResult> HandleOtlpTracesAsync(HttpContext context, IngestDependencies deps)
    {
        var failure = Authorize(context, deps);
        if (failure is not null)
        {
            return failure;
        }

        var body = await ReadBodyAsync(context, deps).ConfigureAwait(false);
        if (body.Result is not null)
        {
            return body.Result;
        }

        var format = DetectFormat(context.Request);
        var parsed = format == PayloadFormat.Json
            ? OtlpJsonParser.ParseTraces(body.Bytes, deps.Limits)
            : OtlpTracesParser.ParseProtobuf(body.Bytes, deps.Limits);

        var queueFull = 0;

        foreach (var entry in parsed.Items)
        {
            if (!deps.Pipeline.TryEnqueueSpan(entry))
            {
                queueFull++;
            }
        }

        var rejected = parsed.Rejected + queueFull;
        var errorMessage = BuildErrorMessage(queueFull, parsed, "span");

        NoteResult(context, deps, format, rejected, queueFull, "traces");

        return format == PayloadFormat.Json
            ? OtlpJsonResponse("rejectedSpans", rejected, errorMessage)
            : OtlpProtobufResponse(
                OtlpResponseEncoder.EncodeTracesResponse(rejected, errorMessage),
                queueFull);
    }

    private static async Task<IResult> HandlePrivateLogsAsync(HttpContext context, IngestDependencies deps)
    {
        var failure = Authorize(context, deps);
        if (failure is not null)
        {
            return failure;
        }

        var body = await ReadBodyAsync(context, deps).ConfigureAwait(false);
        if (body.Result is not null)
        {
            return body.Result;
        }

        var parsed = PrivateLogsParser.Parse(body.Bytes, deps.Limits);
        var queueFull = 0;

        foreach (var entry in parsed.Items)
        {
            if (!deps.Pipeline.TryEnqueueLog(entry))
            {
                queueFull++;
            }
        }

        var total = parsed.Items.Count + parsed.Rejected;

        // 全部因为队列满被拒绝：直接 429，让客户端整体退避
        if (total > 0 && queueFull == total)
        {
            context.Response.Headers.RetryAfter = "5";

            return Results.Json(
                new
                {
                    accepted = 0,
                    rejected = total,
                    errors = new[] { new { index = 0, reason = "queue full, retry later" } },
                },
                statusCode: StatusCodes.Status429TooManyRequests);
        }

        deps.Logger.LogDebug(
            "私有 JSON 接入：接受 {Accepted}，拒绝 {Rejected}，其中队列满 {QueueFull}",
            parsed.Items.Count - queueFull,
            parsed.Rejected + queueFull,
            queueFull);

        return Results.Json(
            new
            {
                accepted = parsed.Items.Count - queueFull,
                rejected = parsed.Rejected + queueFull,
                errors = parsed.Errors.Select(static e => new { index = e.Index, reason = e.Reason }),
            },
            statusCode: StatusCodes.Status202Accepted);
    }

    private static string? BuildErrorMessage<T>(int queueFull, ParseResult<T> parsed, string unit)
    {
        if (queueFull > 0)
        {
            return $"queue near capacity; {queueFull} {unit}(s) rejected, retry later";
        }

        if (parsed.Rejected == 0)
        {
            return null;
        }

        return $"{parsed.Rejected} {unit}(s) rejected: {Describe(parsed)}";
    }

    private static void NoteResult(
        HttpContext context,
        IngestDependencies deps,
        PayloadFormat format,
        long rejected,
        int queueFull,
        string signal)
    {
        if (queueFull > 0)
        {
            context.Response.Headers.RetryAfter = "5";
        }

        deps.Logger.LogDebug(
            "OTLP {Signal} 接入（{Format}）：拒绝 {Rejected}，其中队列满 {QueueFull}",
            signal,
            format,
            rejected,
            queueFull);
    }

    private static IResult? Authorize(HttpContext context, IngestDependencies deps)
    {
        var auth = deps.Authenticator.Authenticate(context.Request);

        if (!auth.IsAuthenticated)
        {
            return Results.Json(
                new { error = "unauthorized" },
                statusCode: StatusCodes.Status401Unauthorized);
        }

        if (!auth.HasScope(ApiKeyScope.Ingest))
        {
            return Results.Json(
                new { error = "forbidden", detail = "API key lacks the ingest scope" },
                statusCode: StatusCodes.Status403Forbidden);
        }

        if (!deps.HttpOptions.RateLimitEnabled)
        {
            return null;
        }

        if (deps.RateLimiter.TryAcquire(auth.KeyId ?? "anonymous", out var retryAfter))
        {
            return null;
        }

        context.Response.Headers.RetryAfter = retryAfter.ToString(CultureInfo.InvariantCulture);

        return Results.Json(
            new { error = "rate limited", retryAfterSeconds = retryAfter },
            statusCode: StatusCodes.Status429TooManyRequests);
    }

    private static async Task<(byte[] Bytes, IResult? Result)> ReadBodyAsync(
        HttpContext context,
        IngestDependencies deps)
    {
        try
        {
            var compressed = await RequestBodyReader
                .ReadAsync(context.Request, deps.HttpOptions.MaxBodyBytes, context.RequestAborted)
                .ConfigureAwait(false);

            var bytes = RequestBodyReader.Decompress(
                compressed,
                deps.HttpOptions.MaxDecompressedBytes,
                context.Request.Headers.ContentEncoding.ToString());

            return (bytes, null);
        }
        catch (RequestBodyTooLargeException ex)
        {
            return ([], Results.Json(
                new { error = "payload too large", limitBytes = ex.MaxBytes },
                statusCode: StatusCodes.Status413PayloadTooLarge));
        }
        catch (RequestBodyUnsupportedEncodingException ex)
        {
            return ([], Results.Json(
                new { error = "unsupported content-encoding", detail = ex.Message },
                statusCode: StatusCodes.Status415UnsupportedMediaType));
        }
        catch (InvalidDataException)
        {
            return ([], Results.Json(
                new { error = "malformed gzip body" },
                statusCode: StatusCodes.Status400BadRequest));
        }
    }

    private static PayloadFormat DetectFormat(HttpRequest request)
    {
        var contentType = request.ContentType;

        if (string.IsNullOrWhiteSpace(contentType))
        {
            return PayloadFormat.Protobuf;
        }

        return contentType.Contains("json", StringComparison.OrdinalIgnoreCase)
            ? PayloadFormat.Json
            : PayloadFormat.Protobuf;
    }

    private static IResult OtlpProtobufResponse(byte[] body, int queueFull)
    {
        // 部分拒绝仍返回 200：OTLP 规范要求用 partialSuccess 表达
        return Results.Bytes(body, "application/x-protobuf");
    }

    private static IResult OtlpJsonResponse(string rejectedPropertyName, long rejected, string? errorMessage)
    {
        if (rejected <= 0 && string.IsNullOrEmpty(errorMessage))
        {
            return Results.Json(new { }, JsonOptions);
        }

        // OTLP JSON 的 int64 按规范用字符串表示
        var partial = new Dictionary<string, object>
        {
            [rejectedPropertyName] = rejected.ToString(CultureInfo.InvariantCulture),
        };

        if (!string.IsNullOrEmpty(errorMessage))
        {
            partial["errorMessage"] = errorMessage;
        }

        return Results.Json(new Dictionary<string, object> { ["partialSuccess"] = partial }, JsonOptions);
    }

    private static string Describe<T>(ParseResult<T> parsed) =>
        parsed.Errors.Count == 0
            ? "no detail"
            : string.Join("; ", parsed.Errors.Take(3).Select(static e => $"#{e.Index} {e.Reason}"));

    private enum PayloadFormat
    {
        Protobuf,
        Json,
    }
}

/// <summary>
/// 接入端点的依赖集合（避免每个 handler 都注入 6 个参数）。
/// </summary>
/// <param name="Pipeline">写入管线。</param>
/// <param name="Authenticator">API Key 校验。</param>
/// <param name="RateLimiter">每 Key 限流。</param>
/// <param name="HttpOptions">请求体限制与开关。</param>
/// <param name="Limits">字段长度限制。</param>
/// <param name="Logger">日志。</param>
public sealed record IngestDependencies(
    IngestionPipeline Pipeline,
    ApiKeyAuthenticator Authenticator,
    KeyRateLimiter RateLimiter,
    IngestHttpOptions HttpOptions,
    TelemetryLimits Limits,
    ILogger<IngestDependencies> Logger);
