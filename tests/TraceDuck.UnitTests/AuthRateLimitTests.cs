using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using TraceDuck.Server.Auth;
using TraceDuck.Storage;

namespace TraceDuck.UnitTests;

/// <summary>
/// 鉴权失败限流的 HTTP 行为。设计文档 §11.1、§9.10。
/// <para>
/// 注意：TestServer 下 <c>RemoteIpAddress</c> 为 null，会被归为 "loopback"。
/// 因此这里用一个"未配置 AdminToken + 强制要求令牌"的配置无法复现 401/429——
/// 改用「配置了 AdminToken，但每次请求都带错误令牌」来触发失败计数。
/// </para>
/// </summary>
public sealed class AuthRateLimitTests : IClassFixture<AuthRateLimitTests.Factory>
{
    private readonly Factory _factory;

    public AuthRateLimitTests(Factory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task WrongTokens_EventuallyReturn429()
    {
        // 每个测试类共享同一进程与 IP 桶，因此先确认能触发 429（阈值在工厂里调到 3）
        using var client = _factory.CreateAnonymousClient();

        HttpStatusCode? lastStatus = null;

        for (var i = 0; i < 5; i++)
        {
            var status = await VerifyAsync(client, $"wrong-token-{i}");
            lastStatus = status;

            if (status == HttpStatusCode.TooManyRequests)
            {
                break;
            }
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, lastStatus);

        // 封禁期内即使提交正确令牌也不放行（连"对不对"都不告诉对方）
        var correct = await VerifyAsync(client, Factory.AdminToken);
        Assert.Equal(HttpStatusCode.TooManyRequests, correct);
    }

    [Fact]
    public async Task BlockedResponse_CarriesRetryAfter()
    {
        using var client = _factory.CreateAnonymousClient();

        HttpStatusCode status = HttpStatusCode.OK;
        HttpResponseMessage? blocked = null;

        for (var i = 0; i < 6; i++)
        {
            blocked?.Dispose();

            var response = await PostVerifyAsync(client, $"bad-{Guid.NewGuid():N}");
            status = response.StatusCode;

            if (status == HttpStatusCode.TooManyRequests)
            {
                blocked = response;
                break;
            }

            response.Dispose();
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, status);
        Assert.NotNull(blocked);

        try
        {
            Assert.True(blocked!.Headers.RetryAfter is not null);
            Assert.True(blocked.Headers.RetryAfter!.Delta!.Value.TotalSeconds > 0);
        }
        finally
        {
            blocked!.Dispose();
        }
    }

    [Fact]
    public async Task AdminEndpoint_Returns429_WhenBlocked()
    {
        using var client = _factory.CreateAnonymousClient();

        // 先把该 IP 打进封禁期
        for (var i = 0; i < 6; i++)
        {
            using var response = await PostVerifyAsync(client, $"bad2-{Guid.NewGuid():N}");

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                break;
            }
        }

        // 管理接口本身也应被同一限流器拦住
        using var admin = await client.GetAsync("/api/settings");
        Assert.Equal(HttpStatusCode.TooManyRequests, admin.StatusCode);
    }

    private static async Task<HttpStatusCode> VerifyAsync(HttpClient client, string token)
    {
        using var response = await PostVerifyAsync(client, token);
        return response.StatusCode;
    }

    private static Task<HttpResponseMessage> PostVerifyAsync(HttpClient client, string token) =>
        client.PostAsync(
            "/api/auth/verify",
            new StringContent(
                JsonSerializer.Serialize(new { token }),
                Encoding.UTF8,
                "application/json"));

    /// <summary>配置了 AdminToken，阈值调到 3 次、封禁 120 秒，便于稳定触发。</summary>
    public sealed class Factory : WebApplicationFactory<Program>
    {
        public const string AdminToken = "rate-limit-admin-token";

        private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "traceduck-authlimit", Guid.NewGuid().ToString("N"));

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("TraceDuck:DataDir", _dataDir);
            builder.UseSetting("Logging:File:Enabled", "false");
            builder.UseSetting("Retention:Enabled", "false");
            builder.UseSetting("Ingest:Http:RateLimitEnabled", "false");
            builder.UseSetting("Auth:AdminToken", AdminToken);
            builder.UseSetting("Auth:MaxFailedAttemptsPerMinute", "3");
            builder.UseSetting("Auth:FailureWindowSeconds", "120");
            builder.UseSetting("Auth:LockoutSeconds", "120");
            builder.UseEnvironment("Development");
        }

        /// <summary>不带凭据的客户端。</summary>
        public HttpClient CreateAnonymousClient() => base.CreateClient();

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

/// <summary>限流器在真实默认配置下的行为。</summary>
public sealed class AuthRateLimitDefaultsTests
{
    [Fact]
    public void Defaults_AreFivePerMinute()
    {
        var options = new AuthOptions();

        Assert.Equal(5, options.MaxFailedAttemptsPerMinute);
        Assert.Equal(60, options.FailureWindowSeconds);
        Assert.Equal(60, options.LockoutSeconds);
        Assert.False(options.TrustForwardedFor);
    }

    [Fact]
    public void DefaultOption_BlocksOnFifthFailure()
    {
        // 5 次失败后必须被封，而不是 6 次、7 次才封
        var limiter = new AuthAttemptLimiter(new AuthOptions(), new TimeProviderStub());

        for (var i = 0; i < 5; i++)
        {
            limiter.RecordFailure("10.1.1.1");
        }

        Assert.True(limiter.IsBlocked("10.1.1.1", out _));
    }

    private sealed class TimeProviderStub : TimeProvider
    {
        private readonly DateTimeOffset _now = new(2026, 12, 13, 10, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;
    }
}
