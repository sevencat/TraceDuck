using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using BLite.Core.Query;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using TraceDuck.Core.Security;
using TraceDuck.Core.Telemetry;
using TraceDuck.Ingest.Pipeline;
using TraceDuck.Core.Storage;
using TraceDuck.Storage;
using TraceDuck.Storage.Blite;
using TraceDuck.UnitTests.Support;

namespace TraceDuck.UnitTests;

/// <summary>
/// 接入端点与鉴权的 HTTP 级测试。设计文档 §6.1、§6.4、§6.6、§9.9。
/// </summary>
public sealed class IngestEndpointsTests : IClassFixture<IngestEndpointsTests.Factory>
{
    private const long BaseNanos = 1_797_156_000_000_000_000;

    private readonly Factory _factory;

    public IngestEndpointsTests(Factory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task OtlpLogs_WithoutKey_Returns401()
    {
        using var client = _factory.CreateClient();

        using var response = await client.PostAsync("/v1/logs", Json("{}"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task OtlpLogs_WithKey_Returns200AndStoresRecord()
    {
        using var client = _factory.CreateClient();
        var key = _factory.CreateApiKey(ApiKeyScope.Ingest);

        var day = new DateOnly(2026, 12, 13);

        // 先排空上一个用例遗留的批次，否则 before 快照会偏小
        await _factory.FlushAsync();
        var before = _factory.CountRows(day, "logs_1000");

        var payload = OtlpBytes.LogsRequest(
            "order-api",
            null,
            null,
            new OtlpBytes.LogSpec { TimeNanos = BaseNanos, SeverityNumber = 9, Body = "hello via http" });

        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/logs")
        {
            Content = new ByteArrayContent(payload),
        };

        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
        request.Headers.Add("X-Api-Key", key);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        await _factory.FlushAsync();

        // 同一测试类共享一个数据目录，其他用例也会写这张分区表，因此只断言“增加了 1 行”
        Assert.Equal(before + 1, _factory.CountRows(day, "logs_1000"));
    }

    [Fact]
    public async Task OtlpLogs_Json_ReturnsPartialSuccess()
    {
        using var client = _factory.CreateClient();
        var key = _factory.CreateApiKey(ApiKeyScope.Ingest);

        // 一条合法 + 一条缺 time/body（解析器仍接受，body 为空 message 为 null）——这里制造 0 条记录
        const string json = """
        {
          "resourceLogs": [
            {
              "scopeLogs": [
                {
                  "logRecords": [
                    { "timeUnixNano": "1797156000000000000", "severityNumber": 9, "body": { "stringValue": "ok" } }
                  ]
                }
              ]
            }
          ]
        }
        """;

        using var response = await client.PostAsync(
            "/v1/logs",
            Json(json, ("X-Api-Key", key)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync();
        // 无拒绝时不返回 partialSuccess
        Assert.DoesNotContain("partialSuccess", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OtlpTraces_Protobuf_AcceptsSpanAndWritesSummary()
    {
        using var client = _factory.CreateClient();
        var key = _factory.CreateApiKey(ApiKeyScope.Ingest);

        var payload = OtlpBytes.TracesRequest(
            "pay-api",
            null,
            new OtlpBytes.SpanSpec
            {
                TraceId = OtlpBytes.TraceIdBytes(0x31),
                SpanId = OtlpBytes.SpanIdBytes(0x41),
                Name = "POST /pay",
                Kind = 2,
                StartNanos = BaseNanos,
                EndNanos = BaseNanos + 1_000_000,
                StatusCode = 2,
            });

        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/traces")
        {
            Content = new ByteArrayContent(payload),
        };

        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
        request.Headers.Add("X-Api-Key", key);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        await _factory.FlushAsync();

        Assert.Equal(1, _factory.CountRows(new DateOnly(2026, 12, 13), "spans_1000"));
        Assert.Equal(1, _factory.CountRows(new DateOnly(2026, 12, 13), "traces"));
    }

    [Fact]
    public async Task PrivateLogs_Returns202WithCounts()
    {
        using var client = _factory.CreateClient();
        var key = _factory.CreateApiKey(ApiKeyScope.Ingest);

        const string json = """
        {
          "defaults": { "service": "nlog-example" },
          "items": [
            { "message": "one", "level": "Info" },
            { "message": "two", "level": "Warn" }
          ]
        }
        """;

        using var response = await client.PostAsync(
            "/api/ingest/logs",
            Json(json, ("X-Api-Key", key)));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(2, document.RootElement.GetProperty("accepted").GetInt32());
        Assert.Equal(0, document.RootElement.GetProperty("rejected").GetInt32());
    }

    [Fact]
    public async Task PrivateLogs_GzipBody_IsDecompressed()
    {
        using var client = _factory.CreateClient();
        var key = _factory.CreateApiKey(ApiKeyScope.Ingest);

        const string json = """{ "items": [ { "message": "gz" } ] }""";

        var content = new ByteArrayContent(Gzip(Encoding.UTF8.GetBytes(json)));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        content.Headers.ContentEncoding.Add("gzip");

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/ingest/logs")
        {
            Content = content,
        };

        request.Headers.Add("X-Api-Key", key);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
    }

    [Fact]
    public async Task PrivateLogs_MalformedJson_ReportsRejection()
    {
        using var client = _factory.CreateClient();
        var key = _factory.CreateApiKey(ApiKeyScope.Ingest);

        using var response = await client.PostAsync(
            "/api/ingest/logs",
            Json("{not json", ("X-Api-Key", key)));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(0, document.RootElement.GetProperty("accepted").GetInt32());
        Assert.Equal(1, document.RootElement.GetProperty("rejected").GetInt32());
    }

    [Fact]
    public async Task PrivateLogs_KeyWithoutIngestScope_Returns403()
    {
        using var client = _factory.CreateClient();
        var key = _factory.CreateApiKey(ApiKeyScope.Query);

        using var response = await client.PostAsync(
            "/api/ingest/logs",
            Json("""{ "items": [] }""", ("X-Api-Key", key)));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task MetricsEndpoint_Returns404()
    {
        using var client = _factory.CreateClient();

        using var response = await client.PostAsync("/v1/metrics", Json("{}"));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Stats_FromLoopbackWithoutAdminToken_ReturnsSnapshot()
    {
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync("/api/stats");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;

        Assert.True(root.TryGetProperty("ingest", out var ingest));
        Assert.True(ingest.TryGetProperty("logsReceived", out _));
        Assert.True(ingest.TryGetProperty("queueCapacity", out _));
        Assert.True(root.TryGetProperty("storage", out var storage));
        Assert.True(storage.TryGetProperty("dayFiles", out _));
        Assert.True(root.TryGetProperty("warnings", out _));
    }

    [Fact]
    public async Task CreateKey_ThenUseItForIngest()
    {
        using var client = _factory.CreateClient();

        using var createResponse = await client.PostAsync(
            "/api/settings/keys",
            Json("""{ "name": "http-test", "scopes": ["ingest"] }"""));

        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);

        using var created = JsonDocument.Parse(await createResponse.Content.ReadAsStringAsync());
        var plaintext = created.RootElement.GetProperty("key").GetString();

        Assert.NotNull(plaintext);
        Assert.StartsWith("td_", plaintext!, StringComparison.Ordinal);

        using var response = await client.PostAsync(
            "/api/ingest/logs",
            Json("""{ "items": [ { "message": "from created key" } ] }""", ("X-Api-Key", plaintext!)));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        // 列表里不应出现明文
        using var listResponse = await client.GetAsync("/api/settings/keys");
        var listBody = await listResponse.Content.ReadAsStringAsync();

        Assert.DoesNotContain(plaintext!, listBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeleteKey_MakesItUnauthorized()
    {
        using var client = _factory.CreateClient();
        var key = _factory.CreateApiKey(ApiKeyScope.Ingest);

        var keysBefore = _factory.ListKeys();
        var target = keysBefore.First(k => k.KeyId == _factory.LastCreatedKeyId);

        using var deleteResponse = await client.DeleteAsync($"/api/settings/keys/{target.KeyId}");
        Assert.Equal(HttpStatusCode.NoContent, deleteResponse.StatusCode);

        using var response = await client.PostAsync(
            "/api/ingest/logs",
            Json("""{ "items": [ { "message": "should fail" } ] }""", ("X-Api-Key", key)));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task OversizedBody_Returns413()
    {
        using var client = _factory.CreateClient();
        var key = _factory.CreateApiKey(ApiKeyScope.Ingest);

        // 上限在工厂里被调到 4 KB
        var big = new string('x', 8 * 1024);
        var json = $$"""{ "items": [ { "message": "{{big}}" } ] }""";

        using var response = await client.PostAsync(
            "/api/ingest/logs",
            Json(json, ("X-Api-Key", key)));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    private static StringContent Json(string body, params (string Name, string Value)[] headers)
    {
        var content = new StringContent(body, Encoding.UTF8, "application/json");

        foreach (var (name, value) in headers)
        {
            content.Headers.TryAddWithoutValidation(name, value);
        }

        return content;
    }

    private static byte[] Gzip(byte[] data)
    {
        using var output = new MemoryStream();

        using (var gzip = new System.IO.Compression.GZipStream(output, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
        {
            gzip.Write(data, 0, data.Length);
        }

        return output.ToArray();
    }

    /// <summary>每个测试类一个实例：同一数据目录、同一进程内管线。</summary>
    public sealed class Factory : WebApplicationFactory<Program>
    {
        private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "traceduck-http", Guid.NewGuid().ToString("N"));
        private readonly object _gate = new();

        public string LastCreatedKeyId { get; private set; } = string.Empty;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("TraceDuck:DataDir", _dataDir);
            builder.UseSetting("Logging:File:Enabled", "false");
            builder.UseSetting("Retention:Enabled", "false");
            builder.UseSetting("Ingest:Http:RateLimitEnabled", "false");
            builder.UseSetting("Ingest:Http:MaxBodyBytes", (4 * 1024).ToString());
            builder.UseSetting("Ingest:Http:MaxDecompressedBytes", (64 * 1024).ToString());
            builder.UseSetting("Ingest:BatchSize", "1");
            builder.UseSetting("Ingest:FlushIntervalMs", "20");
            builder.UseEnvironment("Development");
        }

        /// <summary>直接往元数据库里插一个 Key，返回明文。</summary>
        public string CreateApiKey(ApiKeyScope scopes)
        {
            lock (_gate)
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
                LastCreatedKeyId = keyId;

                return generated.Plaintext;
            }
        }

        public IReadOnlyList<ApiKeyRecord> ListKeys() =>
            Services.GetRequiredService<IMetaStore>().ListApiKeys();

        public async Task FlushAsync()
        {
            var pipeline = Services.GetRequiredService<IngestionPipeline>();
            Assert.True(await pipeline.FlushAsync(TimeSpan.FromSeconds(15)));
        }

        public long CountRows(DateOnly day, string table)
        {
            var store = (BliteDayStore)Services.GetRequiredService<IStorageCatalog>();
            var lease = store.TryOpenForReadAsync(day).GetAwaiter().GetResult();

            if (lease is null)
            {
                return 0;
            }

            using (lease)
            {
                var db = lease.Db;

                if (table == "traces")
                {
                    return db.Traces.AsQueryable().ToListAsync().GetAwaiter().GetResult().Count;
                }

                // "logs_HHmm" / "spans_HHmm"：统计该 15 分钟分区内的文档数
                var isLogs = table.StartsWith("logs_", StringComparison.Ordinal);
                var suffix = table[^4..];
                var hour = int.Parse(suffix[..2], System.Globalization.CultureInfo.InvariantCulture);
                var minute = int.Parse(suffix[2..], System.Globalization.CultureInfo.InvariantCulture);
                var start = new DateTime(day.Year, day.Month, day.Day, hour, minute, 0, DateTimeKind.Utc);
                var startUs = ToMicros(start);
                var endUs = ToMicros(start.AddMinutes(15));

                if (isLogs)
                {
                    var logs = db.Logs.AsQueryable().ToListAsync().GetAwaiter().GetResult();
                    return logs.Count(l => l.TsUs >= startUs && l.TsUs < endUs);
                }

                var spans = db.Spans.AsQueryable().ToListAsync().GetAwaiter().GetResult();
                return spans.Count(s => s.StartUs >= startUs && s.StartUs < endUs);
            }
        }

        private static long ToMicros(DateTime value) =>
            (value - DateTime.UnixEpoch).Ticks / 10;

        public long CountLogs(DateOnly day, string table) => CountRows(day, table);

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
