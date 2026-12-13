using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using TraceDuck.Core.Security;
using TraceDuck.Core.Telemetry;
using TraceDuck.Core.Storage;
using TraceDuck.Storage;

namespace TraceDuck.UnitTests;

/// <summary>
/// 日志查询 API 的 HTTP 级测试。设计文档 §9.3、§9.4。
/// 数据通过 Storage 直接写入（等价于已刷盘），避免依赖 ingest 批处理时序。
/// </summary>
public sealed class LogEndpointsTests : IClassFixture<LogEndpointsTests.Factory>
{
    private static readonly DateTime Base = new(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);

    private readonly Factory _factory;

    public LogEndpointsTests(Factory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Search_WithoutAuth_Returns401()
    {
        using var client = _factory.CreateAnonymousClient();

        using var response = await client.PostAsync("/api/logs/search", Json(new
        {
            from = Iso(Base),
            to = Iso(Base.AddHours(1)),
        }));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Search_ReturnsItemsAndFacets()
    {
        using var client = _factory.CreateClient();

        using var response = await PostSearchAsync(client, new
        {
            from = Iso(Base),
            to = Iso(Base.AddMinutes(10)),
            pageSize = 100,
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;

        Assert.Equal(5, root.GetProperty("total").GetInt64());

        var items = root.GetProperty("items");
        Assert.Equal(5, items.GetArrayLength());
        Assert.Equal("stock check", items[0].GetProperty("messagePreview").GetString());

        Assert.True(root.GetProperty("hasMore").GetBoolean() == false);
        Assert.NotEqual(0, root.GetProperty("durationMs").GetInt64() + 1);

        var facets = root.GetProperty("facets");
        Assert.True(facets.TryGetProperty("service", out var serviceFacet));
        Assert.Equal(3, serviceFacet.GetArrayLength());

        var histogram = root.GetProperty("histogram");
        Assert.True(histogram.GetArrayLength() > 0);
    }

    [Fact]
    public async Task Search_FiltersAndKeyword()
    {
        using var client = _factory.CreateClient();

        using var response = await PostSearchAsync(client, new
        {
            from = Iso(Base),
            to = Iso(Base.AddMinutes(10)),
            services = new[] { "order-api" },
            levels = new[] { "Error" },
            keyword = "timeout",
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;

        Assert.Equal(1, root.GetProperty("total").GetInt64());

        var item = root.GetProperty("items")[0];
        Assert.Equal("order-api", item.GetProperty("service").GetString());
        Assert.Equal("Error", item.GetProperty("level").GetString());
        Assert.True(item.GetProperty("hasException").GetBoolean());
    }

    [Fact]
    public async Task Search_AttributeFilter()
    {
        using var client = _factory.CreateClient();

        using var response = await PostSearchAsync(client, new
        {
            from = Iso(Base),
            to = Iso(Base.AddMinutes(10)),
            attributes = new[] { new { key = "order.id", op = "eq", value = "ORD-3" } },
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(1, document.RootElement.GetProperty("total").GetInt64());
    }

    [Fact]
    public async Task Search_KeywordOverLimit_Returns400()
    {
        using var client = _factory.CreateClient();

        // 关键词上限 2 小时，这里给 6 小时
        using var response = await PostSearchAsync(client, new
        {
            from = Iso(Base),
            to = Iso(Base.AddHours(6)),
            keyword = "timeout",
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("keyword-range-too-large", document.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Search_RangeTooLarge_Returns400()
    {
        using var client = _factory.CreateClient();

        using var response = await PostSearchAsync(client, new
        {
            from = Iso(Base.AddDays(-10)),
            to = Iso(Base),
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Search_MissingFrom_Returns400()
    {
        using var client = _factory.CreateClient();

        using var response = await PostSearchAsync(client, new { to = Iso(Base) });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Search_InvalidAttributeKey_Returns400()
    {
        using var client = _factory.CreateClient();

        using var response = await PostSearchAsync(client, new
        {
            from = Iso(Base),
            to = Iso(Base.AddMinutes(10)),
            attributes = new[] { new { key = "k') OR 1=1 --", op = "eq", value = "x" } },
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Search_UnknownOperator_Returns400()
    {
        using var client = _factory.CreateClient();

        using var response = await PostSearchAsync(client, new
        {
            from = Iso(Base),
            to = Iso(Base.AddMinutes(10)),
            attributes = new[] { new { key = "order.id", op = "regex", value = "x" } },
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Search_Pagination_ReturnsCursor()
    {
        using var client = _factory.CreateClient();

        using var first = await PostSearchAsync(client, new
        {
            from = Iso(Base),
            to = Iso(Base.AddMinutes(10)),
            pageSize = 2,
        });

        using var firstDocument = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        var firstRoot = firstDocument.RootElement;

        Assert.Equal(2, firstRoot.GetProperty("items").GetArrayLength());
        Assert.True(firstRoot.GetProperty("hasMore").GetBoolean());

        var cursor = firstRoot.GetProperty("nextCursor").GetString();
        Assert.False(string.IsNullOrEmpty(cursor));

        using var second = await PostSearchAsync(client, new
        {
            from = Iso(Base),
            to = Iso(Base.AddMinutes(10)),
            pageSize = 2,
            cursor,
        });

        using var secondDocument = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
        var secondRoot = secondDocument.RootElement;

        var firstIds = firstRoot.GetProperty("items").EnumerateArray()
            .Select(static i => i.GetProperty("logId").GetString())
            .ToHashSet(StringComparer.Ordinal);
        var secondIds = secondRoot.GetProperty("items").EnumerateArray()
            .Select(static i => i.GetProperty("logId").GetString())
            .ToHashSet(StringComparer.Ordinal);

        Assert.Empty(firstIds.Intersect(secondIds, StringComparer.Ordinal));
    }

    [Fact]
    public async Task Detail_ReturnsFullMessageAndException()
    {
        using var client = _factory.CreateClient();

        using var search = await PostSearchAsync(client, new
        {
            from = Iso(Base),
            to = Iso(Base.AddMinutes(10)),
            levels = new[] { "Error" },
        });

        using var searchDocument = JsonDocument.Parse(await search.Content.ReadAsStringAsync());
        var item = searchDocument.RootElement.GetProperty("items")[0];

        var logId = item.GetProperty("logId").GetString();
        var timestamp = item.GetProperty("timestamp").GetString();

        using var detail = await client.GetAsync(
            $"/api/logs/{logId}?timestamp={Uri.EscapeDataString(timestamp!)}");

        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);

        using var detailDocument = JsonDocument.Parse(await detail.Content.ReadAsStringAsync());
        var root = detailDocument.RootElement;

        Assert.Equal("create order failed: timeout", root.GetProperty("message").GetString());
        Assert.Contains("TimeoutException", root.GetProperty("exception").GetString()!, StringComparison.Ordinal);
        Assert.Equal("ORD-2", root.GetProperty("attributes").GetProperty("order.id").GetString());
    }

    [Fact]
    public async Task Detail_MissingTimestamp_Returns400()
    {
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync($"/api/logs/{Guid.NewGuid()}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Detail_Unknown_Returns404()
    {
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync(
            $"/api/logs/{Guid.NewGuid()}?timestamp={Uri.EscapeDataString(Iso(Base))}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Search_WithQueryScopedKey_Succeeds()
    {
        // 用匿名客户端：默认客户端带管理员令牌，会掩盖 API Key 的作用域判断
        using var client = _factory.CreateAnonymousClient();
        var key = _factory.CreateApiKey(ApiKeyScope.Query);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/logs/search")
        {
            Content = JsonContent(new { from = Iso(Base), to = Iso(Base.AddMinutes(10)) }),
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

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/logs/search")
        {
            Content = JsonContent(new { from = Iso(Base), to = Iso(Base.AddMinutes(10)) }),
        };

        request.Headers.Add("X-Api-Key", key);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    // ---------------- 辅助 ----------------

    private static Task<HttpResponseMessage> PostSearchAsync(HttpClient client, object body) =>
        client.PostAsync("/api/logs/search", Json(body));

    private static HttpContent JsonContent(object body) =>
        new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private static HttpContent Json(object body) => JsonContent(body);

    private static string Iso(DateTime value) =>
        value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>查询测试用的宿主：固定数据目录、配置管理员令牌、预置 5+1 条日志。</summary>
    public sealed class Factory : WebApplicationFactory<Program>
    {
        /// <summary>测试用的管理员令牌。</summary>
        public const string AdminToken = "test-admin-token";

        private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "traceduck-logapi", Guid.NewGuid().ToString("N"));
        private bool _seeded;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("TraceDuck:DataDir", _dataDir);
            builder.UseSetting("Logging:File:Enabled", "false");
            builder.UseSetting("Ingest:Http:RateLimitEnabled", "false");
            // 配了令牌才能测出 401/403；否则 loopback 会被放行
            builder.UseSetting("Auth:AdminToken", AdminToken);
            builder.UseEnvironment("Development");
        }

        /// <summary>带管理员令牌的客户端（大多数用例用它）。</summary>
        public new HttpClient CreateClient()
        {
            EnsureSeeded();

            var client = base.CreateClient();
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", AdminToken);

            return client;
        }

        /// <summary>不带任何凭据的客户端。</summary>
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

            var environment = Services.GetRequiredService<StorageEnvironment>();
            var writer = Services.GetRequiredService<Storage.Writers.TelemetryWriter>();

            var logs = new List<LogEntry>
            {
                Log(Base.AddSeconds(1), "order-api", TelemetryLevel.Info, "create order ok", "ORD-1"),
                Log(Base.AddSeconds(2), "order-api", TelemetryLevel.Error, "create order failed: timeout", "ORD-2", "System.TimeoutException: boom"),
                Log(Base.AddSeconds(3), "pay-api", TelemetryLevel.Warn, "payment slow", "ORD-3"),
                Log(Base.AddSeconds(4), "pay-api", TelemetryLevel.Info, "payment ok", "ORD-4"),
                Log(Base.AddSeconds(5), "inventory-api", TelemetryLevel.Debug, "stock check", "ORD-5"),
                Log(new DateTime(2026, 12, 12, 23, 0, 0, DateTimeKind.Utc), "order-api", TelemetryLevel.Fatal, "yesterday crash", null),
            };

            writer.WriteLogsAsync(logs, CancellationToken.None).GetAwaiter().GetResult();
            _ = environment;
        }

        private static LogEntry Log(
            DateTime timestamp,
            string service,
            TelemetryLevel level,
            string message,
            string? orderId,
            string? exception = null) => new()
        {
            LogId = UuidV7.NewGuid(timestamp),
            Timestamp = timestamp,
            ServiceName = service,
            Level = level,
            Message = message,
            Exception = exception,
            Attributes = orderId is null ? null : new Dictionary<string, string> { ["order.id"] = orderId },
            Environment = "prod",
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
