using System.Net;
using System.Net.Http.Headers;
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

/// <summary>元数据 HTTP 端点。设计文档 §9.7。</summary>
public sealed class MetadataEndpointsTests : IClassFixture<MetadataEndpointsTests.Factory>
{
    private static readonly DateTime Base = new(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);

    private readonly Factory _factory;

    public MetadataEndpointsTests(Factory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Services_WithoutAuth_Returns401()
    {
        using var client = _factory.CreateAnonymousClient();

        using var response = await client.GetAsync($"/api/metadata/services?from={Iso(Base)}&to={Iso(Base.AddHours(1))}");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Services_ReturnsNamesAndCounts()
    {
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync($"/api/metadata/services?from={Iso(Base)}&to={Iso(Base.AddHours(1))}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;

        var services = root.GetProperty("services").EnumerateArray().ToArray();
        var names = services.Select(static s => s.GetProperty("name").GetString()).ToArray();

        Assert.Contains("order-api", names);
        Assert.Contains("pay-api", names);

        // 级别集合是固定的六项
        Assert.Equal(6, root.GetProperty("levels").GetArrayLength());

        Assert.NotEmpty(root.GetProperty("environments").EnumerateArray());
    }

    [Fact]
    public async Task Services_WithCountsFalse_ZeroesCounts()
    {
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync(
            $"/api/metadata/services?from={Iso(Base)}&to={Iso(Base.AddHours(1))}&withCounts=false");

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.All(
            document.RootElement.GetProperty("services").EnumerateArray(),
            static s => Assert.Equal(0, s.GetProperty("count").GetInt64()));
    }

    [Fact]
    public async Task Services_MissingRange_DefaultsToLastHour()
    {
        // 下拉框不该因缺参而报错
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync("/api/metadata/services");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Services_RangeTooLarge_Returns400()
    {
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync(
            $"/api/metadata/services?from={Iso(Base.AddDays(-30))}&to={Iso(Base.AddDays(30))}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Operations_ReturnsOperationNames()
    {
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync(
            $"/api/metadata/operations?from={Iso(Base)}&to={Iso(Base.AddHours(1))}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var names = document.RootElement
            .GetProperty("operations")
            .EnumerateArray()
            .Select(static o => o.GetProperty("name").GetString())
            .ToArray();

        Assert.Contains("POST /orders", names);
    }

    [Fact]
    public async Task Operations_ScopedToService()
    {
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync(
            $"/api/metadata/operations?from={Iso(Base)}&to={Iso(Base.AddHours(1))}&service=pay-api");

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        var names = document.RootElement
            .GetProperty("operations")
            .EnumerateArray()
            .Select(static o => o.GetProperty("name").GetString())
            .ToArray();

        Assert.Contains("POST /pay", names);
        Assert.DoesNotContain("POST /orders", names);
    }

    [Fact]
    public async Task Metadata_WithQueryScopedKey_Succeeds()
    {
        using var client = _factory.CreateAnonymousClient();
        var key = _factory.CreateApiKey(ApiKeyScope.Query);

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/metadata/services?from={Iso(Base)}&to={Iso(Base.AddHours(1))}");

        request.Headers.Add("X-Api-Key", key);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Metadata_WithIngestOnlyKey_Returns403()
    {
        using var client = _factory.CreateAnonymousClient();
        var key = _factory.CreateApiKey(ApiKeyScope.Ingest);

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/metadata/services?from={Iso(Base)}&to={Iso(Base.AddHours(1))}");

        request.Headers.Add("X-Api-Key", key);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Stats_IncludesQuerySection()
    {
        // 先跑一次查询，让指标有数据
        using var client = _factory.CreateClient();

        using (await client.PostAsync(
                   "/api/logs/search",
                   new StringContent(
                       JsonSerializer.Serialize(new { from = Iso(Base), to = Iso(Base.AddHours(1)) }),
                       System.Text.Encoding.UTF8,
                       "application/json")))
        {
            // 只走一次查询，不关心结果
        }

        using var response = await client.GetAsync("/api/stats");

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var query = document.RootElement.GetProperty("query");

        Assert.True(query.GetProperty("total").GetInt64() >= 1);
        Assert.Equal(0, query.GetProperty("active").GetInt64());
        Assert.True(query.TryGetProperty("concurrencyLimit", out var limit));
        Assert.Equal(20, limit.GetInt32());
        Assert.True(query.TryGetProperty("timeouts", out _));
        Assert.True(query.TryGetProperty("rejected", out _));
    }

    private static string Iso(DateTime value) =>
        value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>固定数据目录 + 预置日志与 Span。</summary>
    public sealed class Factory : WebApplicationFactory<Program>
    {
        public const string AdminToken = "meta-admin-token";

        private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "traceduck-metaapi", Guid.NewGuid().ToString("N"));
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

            var logs = new List<LogEntry>
            {
                Log(Base.AddSeconds(1), "order-api", "prod"),
                Log(Base.AddSeconds(2), "order-api", "staging"),
                Log(Base.AddSeconds(3), "pay-api", "prod"),
            };

            var spans = new List<SpanEntry>
            {
                Span("t1", "s1", "order-api", "POST /orders"),
                Span("t2", "s2", "pay-api", "POST /pay"),
            };

            writer.WriteLogsAsync(logs, CancellationToken.None).GetAwaiter().GetResult();
            writer.WriteSpansAsync(spans, CancellationToken.None).GetAwaiter().GetResult();
        }

        private static LogEntry Log(DateTime timestamp, string service, string environment) => new()
        {
            LogId = UuidV7.NewGuid(timestamp),
            Timestamp = timestamp,
            ServiceName = service,
            Environment = environment,
            Level = TelemetryLevel.Info,
            Message = "x",
        };

        private static SpanEntry Span(string traceId, string spanId, string service, string operation) => new()
        {
            TraceId = traceId.PadRight(32, '0'),
            SpanId = spanId.PadRight(16, '0'),
            ServiceName = service,
            OperationName = operation,
            Kind = SpanKind.Server,
            StartTime = Base,
            EndTime = Base.AddMilliseconds(10),
            DurationUs = 10_000,
            Status = SpanStatus.Ok,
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
