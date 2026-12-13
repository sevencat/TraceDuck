using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using NLog;
using NLog.Common;
using NLog.Layouts;
using NLog.Targets;

namespace TraceDuck.NLogExample;

/// <summary>
/// 把 NLog 事件批量发送到 TraceDuck 的私有 JSON 接入端点 <c>POST /api/ingest/logs</c>。
/// <para>
/// 行为对齐设计文档 §6.4：
/// 攒批（条数或时间间隔触发）→ 序列化为 <c>{ defaults, items }</c> → 可选 gzip → HTTP POST。
/// 401 只提示一次，429/503 做有限重试并退避；其它错误写 NLog 内部日志后丢弃本批。
/// </para>
/// </summary>
[Target("TraceDuck")]
public sealed class TraceDuckTarget : TargetWithContext
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    private readonly ConcurrentQueue<LogItem> _queue = new();
    private readonly SemaphoreSlim _flushSignal = new(0);
    private readonly object _sendLock = new();

    private Timer? _timer;
    private CancellationTokenSource? _cts;
    private int _pending;
    private int _unauthorizedReported;

    public TraceDuckTarget()
    {
        IncludeEventProperties = true;
        IncludeScopeProperties = true;
    }

    /// <summary>接入地址，默认指向本机 TraceDuck。</summary>
    public string Endpoint { get; set; } = "http://127.0.0.1:5080/api/ingest/logs";

    /// <summary>API Key，放在请求头 <c>X-Api-Key</c>。为空时仍然发送，服务端会返回 401。</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>默认服务名，写入请求体的 <c>defaults.service</c>。</summary>
    public string Service { get; set; } = "nlog-example";

    /// <summary>默认环境名。</summary>
    public string Environment { get; set; } = "dev";

    /// <summary>攒够多少条立即发送。</summary>
    public int BatchSize { get; set; } = 200;

    /// <summary>最长等待多少毫秒后强制发送。</summary>
    public int FlushIntervalMs { get; set; } = 1000;

    /// <summary>是否用 gzip 压缩请求体（服务端支持 <c>Content-Encoding: gzip</c>）。</summary>
    public bool Compress { get; set; } = true;

    /// <summary>只打印将要发送的 JSON，不发请求；用于核对字段与本地调试。</summary>
    public bool DryRun { get; set; }

    /// <summary>单条属性值最大长度，超出截断（对应服务端 4096 上限）。</summary>
    public int MaxAttributeLength { get; set; } = 4096;

    /// <summary>消息模板，默认只取 <c>${message}</c>；异常单独放 <c>exception</c> 字段。</summary>
    public Layout MessageLayout { get; set; } = "${message}";

    protected override void InitializeTarget()
    {
        base.InitializeTarget();

        if (string.IsNullOrWhiteSpace(Endpoint))
        {
            InternalLogger.Warn("TraceDuck: Endpoint 为空，事件不会被发送。");
            return;
        }

        InternalLogger.Info($"TraceDuck: 发送到 {Endpoint}（batchSize={BatchSize}, flushIntervalMs={FlushIntervalMs}, gzip={Compress}）");

        _cts = new CancellationTokenSource();
        _timer = new Timer(_ => Signal(), null, FlushIntervalMs, FlushIntervalMs);
        _ = Task.Run(() => LoopAsync(_cts.Token));
    }

    protected override void CloseTarget()
    {
        _cts?.Cancel();
        _timer?.Dispose();
        _timer = null;

        try
        {
            // 关闭时把剩余条目同步发完，忽略取消令牌
            FlushOnceAsync(CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            InternalLogger.Warn(ex, "TraceDuck: 关闭时刷盘失败。");
        }

        _cts?.Dispose();
        _cts = null;

        base.CloseTarget();
    }

    protected override void Write(LogEventInfo logEvent)
    {
        // traceId / spanId 直接取 Activity.Current：ASP.NET Core 入站请求与 HttpClient 出站调用会自动创建 Activity，
        // 因此业务代码不需要手工传；没有 Activity 时留空。
        var activity = Activity.Current;

        var item = new LogItem
        {
            Timestamp = logEvent.TimeStamp.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            Level = MapLevel(logEvent.Level),
            Message = RenderLogEvent(MessageLayout, logEvent) ?? string.Empty,
            Logger = logEvent.LoggerName,
            Exception = logEvent.Exception?.ToString(),
            TraceId = CleanHexId(activity?.TraceId.ToHexString(), 32),
            SpanId = CleanHexId(activity?.SpanId.ToHexString(), 16),
            Attributes = CollectAttributes(logEvent),
        };

        _queue.Enqueue(item);

        if (Interlocked.Increment(ref _pending) >= BatchSize)
        {
            Signal();
        }
    }

    protected override void FlushAsync(AsyncContinuation asyncContinuation)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await FlushOnceAsync(CancellationToken.None).ConfigureAwait(false);
                asyncContinuation(null);
            }
            catch (Exception ex)
            {
                asyncContinuation(ex);
            }
        });
    }

    private void Signal()
    {
        try
        {
            _flushSignal.Release();
        }
        catch (SemaphoreFullException)
        {
            // 已经积压了足够多的信号，忽略
        }
        catch (ObjectDisposedException)
        {
            // 正在关闭
        }
    }

    private async Task LoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await _flushSignal.WaitAsync(token).ConfigureAwait(false);
                await FlushOnceAsync(token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // 正常关闭
        }
        catch (Exception ex)
        {
            InternalLogger.Error(ex, "TraceDuck: 发送循环异常退出。");
        }
    }

    private async Task FlushOnceAsync(CancellationToken token)
    {
        if (!Monitor.TryEnter(_sendLock))
        {
            // 另一个线程正在发送，稍后由定时器补发
            return;
        }

        try
        {
            var batch = new List<LogItem>(BatchSize);
            while (batch.Count < BatchSize && _queue.TryDequeue(out var item))
            {
                Interlocked.Decrement(ref _pending);
                batch.Add(item);
            }

            if (batch.Count == 0)
            {
                return;
            }

            await PostAsync(batch, token).ConfigureAwait(false);
        }
        finally
        {
            Monitor.Exit(_sendLock);
        }

        if (Volatile.Read(ref _pending) > 0)
        {
            Signal();
        }
    }

    private async Task PostAsync(List<LogItem> batch, CancellationToken token)
    {
        var payload = new RequestDto(
            new DefaultsDto(Service, Environment, System.Environment.MachineName),
            batch.ToArray());

        byte[] body = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        var gzipped = false;

        if (DryRun)
        {
            var json = System.Text.Encoding.UTF8.GetString(body);
            Console.WriteLine($"[TraceDuck][dry-run] {batch.Count} 条 → {Truncate(json, 4000)}");
            return;
        }

        if (Compress)
        {
            body = Gzip(body);
            gzipped = true;
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (token.IsCancellationRequested)
            {
                return;
            }

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint);
                var content = new ByteArrayContent(body);
                content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
                if (gzipped)
                {
                    content.Headers.ContentEncoding.Add("gzip");
                }

                request.Content = content;
                if (!string.IsNullOrWhiteSpace(ApiKey))
                {
                    request.Headers.TryAddWithoutValidation("X-Api-Key", ApiKey);
                }

                using var response = await Http.SendAsync(request, token).ConfigureAwait(false);

                if (response.IsSuccessStatusCode)
                {
                    InternalLogger.Debug($"TraceDuck: 已发送 {batch.Count} 条（{response.StatusCode}）");
                    return;
                }

                var text = await SafeReadAsync(response, token).ConfigureAwait(false);
                var status = (int)response.StatusCode;

                if (status is (int)HttpStatusCode.Unauthorized or (int)HttpStatusCode.Forbidden)
                {
                    if (Interlocked.Exchange(ref _unauthorizedReported, 1) == 0)
                    {
                        InternalLogger.Warn(
                            $"TraceDuck: 认证失败（{status}）。请确认 X-Api-Key 正确，"
                            + "或在 TraceDuck 的“设置 → API Keys”中创建一个 ingest 权限的 Key。");
                    }

                    return;
                }

                if (status is 429 or 503)
                {
                    var delay = attempt switch { 0 => 300, 1 => 1000, _ => 3000 };
                    InternalLogger.Warn($"TraceDuck: 服务端繁忙（{status}），{delay} ms 后重试。");
                    await Task.Delay(delay, token).ConfigureAwait(false);
                    continue;
                }

                InternalLogger.Warn($"TraceDuck: 发送失败（{status}）：{Truncate(text, 512)}");
                return;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                InternalLogger.Warn(ex, $"TraceDuck: 发送异常（第 {attempt + 1} 次），Endpoint={Endpoint}");
                await Task.Delay(500 * (attempt + 1), token).ConfigureAwait(false);
            }
        }
    }

    private static async Task<string> SafeReadAsync(HttpResponseMessage response, CancellationToken token)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        }
        catch
        {
            return string.Empty;
        }
    }

    private static byte[] Gzip(byte[] data)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            gzip.Write(data, 0, data.Length);
        }

        return output.ToArray();
    }

    private Dictionary<string, string>? CollectAttributes(LogEventInfo logEvent)
    {
        var properties = GetAllProperties(logEvent);
        if (properties is null || properties.Count == 0)
        {
            return null;
        }

        var attributes = new Dictionary<string, string>(properties.Count, StringComparer.Ordinal);
        foreach (var pair in properties)
        {
            var value = Stringify(pair.Value);
            if (value is not null)
            {
                attributes[pair.Key] = value;
            }
        }

        return attributes.Count == 0 ? null : attributes;
    }

    private string? Stringify(object? value)
    {
        if (value is null)
        {
            return null;
        }

        string text;
        switch (value)
        {
            case string s:
                text = s;
                break;
            case bool b:
                text = b ? "true" : "false";
                break;
            case IFormattable formattable:
                text = formattable.ToString(null, CultureInfo.InvariantCulture) ?? string.Empty;
                break;
            default:
                try
                {
                    text = JsonSerializer.Serialize(value, JsonOptions);
                }
                catch
                {
                    text = value.ToString() ?? string.Empty;
                }

                break;
        }

        return text.Length <= MaxAttributeLength ? text : text[..MaxAttributeLength];
    }

    private static string MapLevel(LogLevel level)
    {
        if (level >= LogLevel.Fatal)
        {
            return "Fatal";
        }

        if (level >= LogLevel.Error)
        {
            return "Error";
        }

        if (level >= LogLevel.Warn)
        {
            return "Warn";
        }

        if (level >= LogLevel.Info)
        {
            return "Info";
        }

        return level >= LogLevel.Debug ? "Debug" : "Trace";
    }

    private static string? CleanHexId(string? value, int length)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        if (trimmed.Length != length)
        {
            return null;
        }

        foreach (var c in trimmed)
        {
            if (!Uri.IsHexDigit(c))
            {
                return null;
            }
        }

        return trimmed;
    }

    private static string Truncate(string? value, int max)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value.Length <= max ? value : value[..max];
    }

    private sealed record RequestDto(
        [property: JsonPropertyName("defaults")] DefaultsDto Defaults,
        [property: JsonPropertyName("items")] LogItem[] Items);

    private sealed record DefaultsDto(
        [property: JsonPropertyName("service")] string Service,
        [property: JsonPropertyName("environment")] string Environment,
        [property: JsonPropertyName("host")] string Host);

    internal sealed record LogItem
    {
        [JsonPropertyName("timestamp")]
        public string Timestamp { get; init; } = string.Empty;

        [JsonPropertyName("level")]
        public string Level { get; init; } = "Info";

        [JsonPropertyName("message")]
        public string Message { get; init; } = string.Empty;

        [JsonPropertyName("logger")]
        public string? Logger { get; init; }

        [JsonPropertyName("exception")]
        public string? Exception { get; init; }

        [JsonPropertyName("traceId")]
        public string? TraceId { get; init; }

        [JsonPropertyName("spanId")]
        public string? SpanId { get; init; }

        [JsonPropertyName("attributes")]
        public Dictionary<string, string>? Attributes { get; init; }
    }
}
