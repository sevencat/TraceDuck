using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using TraceDuck.Core.Security;
using TraceDuck.Core.Telemetry;
using TraceDuck.Core.Ingest;
using TraceDuck.Core.Storage;
using TraceDuck.Storage;

namespace TraceDuck.UnitTests;

/// <summary>
/// 链路查询 API 的 HTTP 级测试。设计文档 §9.5、§9.6。
/// </summary>
public sealed class TraceEndpointsTests : IClassFixture<TraceEndpointsTests.Factory>
{
    private static readonly DateTime Base = new(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);

    private readonly Factory _factory;

    public TraceEndpointsTests(Factory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Search_WithoutAuth_Returns401()
    {
        using var client = _factory.CreateAnonymousClient();

        using var response = await client.PostAsync("/api/traces/search", Json(new
        {
            from = Iso(Base),
            to = Iso(Base.AddHours(1)),
        }));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Search_ReturnsTraces()
    {
        using var client = _factory.CreateClient();

        using var response = await client.PostAsync("/api/traces/search", Json(new
        {
            from = Iso(Base.AddMinutes(-1)),
            to = Iso(Base.AddMinutes(10)),
            pageSize = 50,
        }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;

        Assert.Equal(2, root.GetProperty("total").GetInt64());

        var items = root.GetProperty("items");
        Assert.Equal(2, items.GetArrayLength());

        var normal = items.EnumerateArray().Single(static i => i.GetProperty("spanCount").GetInt64() == 3);

        Assert.Equal(3, normal.GetProperty("spanCount").GetInt64());
        Assert.Equal(0, normal.GetProperty("errorCount").GetInt64());
        Assert.False(normal.GetProperty("hasError").GetBoolean());
    }

    [Fact]
    public async Task Search_OnlyError()
    {
        using var client = _factory.CreateClient();

        using var response = await client.PostAsync("/api/traces/search", Json(new
        {
            from = Iso(Base.AddMinutes(-1)),
            to = Iso(Base.AddMinutes(10)),
            onlyError = true,
        }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var items = document.RootElement.GetProperty("items");

        Assert.Equal(1, items.GetArrayLength());
        Assert.True(items[0].GetProperty("hasError").GetBoolean());
    }

    [Fact]
    public async Task Search_MinDurationMs_IsConvertedToMicroseconds()
    {
        using var client = _factory.CreateClient();

        using var response = await client.PostAsync("/api/traces/search", Json(new
        {
            from = Iso(Base.AddMinutes(-1)),
            to = Iso(Base.AddMinutes(10)),
            minDurationMs = 150,
        }));

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var items = document.RootElement.GetProperty("items");

        // 只有 200ms 的错误链路满足 >= 150ms
        Assert.Equal(1, items.GetArrayLength());
        Assert.True(items[0].GetProperty("durationUs").GetInt64() >= 150_000);
    }

    [Fact]
    public async Task Search_ByTag()
    {
        using var client = _factory.CreateClient();

        using var response = await client.PostAsync("/api/traces/search", Json(new
        {
            from = Iso(Base.AddMinutes(-1)),
            to = Iso(Base.AddMinutes(10)),
            tag = new { key = "order.id", value = "ORD-9" },
        }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(1, document.RootElement.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task Search_InvalidTagKey_Returns400()
    {
        using var client = _factory.CreateClient();

        using var response = await client.PostAsync("/api/traces/search", Json(new
        {
            from = Iso(Base),
            to = Iso(Base.AddMinutes(10)),
            tag = new { key = "k') OR 1=1 --", value = "x" },
        }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Search_NonEqTagOperator_Returns400()
    {
        using var client = _factory.CreateClient();

        using var response = await client.PostAsync("/api/traces/search", Json(new
        {
            from = Iso(Base),
            to = Iso(Base.AddMinutes(10)),
            tag = new { key = "order.id", value = "x", op = "contains" },
        }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Search_MissingRange_Returns400()
    {
        using var client = _factory.CreateClient();

        using var response = await client.PostAsync("/api/traces/search", Json(new { }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Detail_ReturnsTreeAndLogs()
    {
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync(
            $"/api/traces/{Factory.NormalTraceId}?from={Uri.EscapeDataString(Iso(Base.AddMinutes(-1)))}&to={Uri.EscapeDataString(Iso(Base.AddMinutes(5)))}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;

        Assert.Equal(Factory.NormalTraceId, root.GetProperty("traceId").GetString());
        Assert.Equal(3, root.GetProperty("spanCount").GetInt64());
        Assert.Equal(3, root.GetProperty("spans").GetArrayLength());

        var spans = root.GetProperty("spans");
        Assert.Equal(0, spans[0].GetProperty("depth").GetInt32());
        Assert.Equal(1, spans[1].GetProperty("depth").GetInt32());
        Assert.True(spans[0].GetProperty("hasChildren").GetBoolean());

        Assert.True(root.GetProperty("logs").GetArrayLength() > 0);
        Assert.False(root.GetProperty("logsTruncated").GetBoolean());
    }

    [Fact]
    public async Task Detail_UnknownTrace_Returns404()
    {
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync($"/api/traces/{new string('f', 32)}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Detail_InvalidTraceId_Returns400()
    {
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync("/api/traces/not-a-trace-id");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Detail_InvertedRange_Returns400()
    {
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync(
            $"/api/traces/{Factory.NormalTraceId}?from={Uri.EscapeDataString(Iso(Base.AddHours(1)))}&to={Uri.EscapeDataString(Iso(Base))}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Search_WithQueryScopedKey_Succeeds()
    {
        using var client = _factory.CreateAnonymousClient();
        var key = _factory.CreateApiKey(ApiKeyScope.Query);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/traces/search")
        {
            Content = JsonContent(new { from = Iso(Base.AddMinutes(-1)), to = Iso(Base.AddMinutes(10)) }),
        };

        request.Headers.Add("X-Api-Key", key);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Search_WithIngestOnlyKey_Returns403()
    {
        using var client = _factory.CreateAnonymousClient();
        var key = _factory.CreateApiKey(ApiKeyScope.Ingest);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/traces/search")
        {
            Content = JsonContent(new { from = Iso(Base.AddMinutes(-1)), to = Iso(Base.AddMinutes(10)) }),
        };

        request.Headers.Add("X-Api-Key", key);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    private static HttpContent Json(object body) => JsonContent(body);

    private static HttpContent JsonContent(object body) =>
        new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private static string Iso(DateTime value) =>
        value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>固定数据目录 + 预置两组链路。</summary>
    public sealed class Factory : WebApplicationFactory<Program>
    {
        /// <summary>正常链路（3 个 Span）。</summary>
        public const string NormalTraceId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

        /// <summary>错误链路。</summary>
        public const string ErrorTraceId = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

        public const string AdminToken = "trace-admin-token";

        private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "traceduck-traceapi", Guid.NewGuid().ToString("N"));
        private bool _seeded;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("TraceDuck:DataDir", _dataDir);
            builder.UseSetting("Logging:File:Enabled", "false");
            builder.UseSetting("Retention:Enabled", "false");
            builder.UseSetting("Ingest:Http:RateLimitEnabled", "false");
            builder.UseSetting("Auth:AdminToken", AdminToken);
            builder.UseEnvironment("Development");
        }

        /// <summary>带管理员令牌的客户端。</summary>
        public new HttpClient CreateClient()
        {
            EnsureSeeded();

            var client = base.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", AdminToken);

            return client;
        }

        /// <summary>不带凭据的客户端。</summary>
        public HttpClient CreateAnonymousClient()
        {
            EnsureSeeded();
            return base.CreateClient();
        }

        private void EnsureSeeded()
        {
            if (_seeded)
            {
                return;
            }

            _seeded = true;

            var writer = Services.GetRequiredService<ITelemetrySink>();

            var spans = new List<SpanEntry>
            {
                Span(NormalTraceId, "n-root", null, 0, 100, "order-api", "POST /orders", SpanStatus.Ok),
                Span(NormalTraceId, "n-db", "n-root", 10, 30, "db", "SELECT orders", SpanStatus.Ok),
                Span(NormalTraceId, "n-pay", "n-root", 50, 50, "pay-api", "HTTP pay", SpanStatus.Ok, "ORD-9"),
                Span(ErrorTraceId, "e-root", null, 200, 200, "order-api", "POST /orders", SpanStatus.Error),
            };

            var logs = new List<LogEntry>
            {
                Log(Base.AddMilliseconds(15), "order-api", TelemetryLevel.Info, "query executed", NormalTraceId, "n-db"),
                Log(Base.AddMilliseconds(215), "order-api", TelemetryLevel.Error, "boom", ErrorTraceId, "e-root"),
            };

            writer.WriteLogsAsync(logs, CancellationToken.None).GetAwaiter().GetResult();
            writer.WriteSpansAsync(spans, CancellationToken.None).GetAwaiter().GetResult();
        }

        private static SpanEntry Span(
            string traceId,
            string spanId,
            string? parentSpanId,
            int startOffsetMs,
            int durationMs,
            string service,
            string operation,
            SpanStatus status,
            string? orderId = null) => new()
        {
            TraceId = traceId,
            SpanId = spanId,
            ParentSpanId = parentSpanId,
            ServiceName = service,
            OperationName = operation,
            Kind = parentSpanId is null ? SpanKind.Server : SpanKind.Internal,
            StartTime = Base.AddMilliseconds(startOffsetMs),
            EndTime = Base.AddMilliseconds(startOffsetMs + durationMs),
            DurationUs = durationMs * 1000L,
            Status = status,
            Attributes = orderId is null ? null : new Dictionary<string, string> { ["order.id"] = orderId },
        };

        private static LogEntry Log(
            DateTime timestamp,
            string service,
            TelemetryLevel level,
            string message,
            string? traceId,
            string? spanId) => new()
        {
            LogId = UuidV7.NewGuid(timestamp),
            Timestamp = timestamp,
            ServiceName = service,
            Level = level,
            Message = message,
            TraceId = traceId,
            SpanId = spanId,
        };

        /// <summary>直接往元数据库插一个 Key，返回明文。</summary>
        public string CreateApiKey(ApiKeyScope scopes)
        {
            var generated = ApiKeyFormat.Generate();
            var keyId = "k_" + Guid.NewGuid().ToString("N")[..12];

            Services.GetRequiredService<IMetaStore>().UpsertApiKey(new ApiKeyRecord
            {
                KeyId = keyId,
                Name = "test",
                Prefix = generated.Prefix,
                Hash = generated.Hash,
                Scopes = scopes,
                CreatedAt = DateTime.UtcNow,
            });

            Services.GetRequiredService<Server.Auth.ApiKeyAuthenticator>().InvalidateCache();

            return generated.Plaintext;
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);

            if (!disposing)
            {
                return;
            }

            try
            {
                if (Directory.Exists(_dataDir))
                {
                    Directory.Delete(_dataDir, recursive: true);
                }
            }
            catch (IOException)
            {
                // 清理失败不影响结论
            }
        }
    }
}
