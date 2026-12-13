using System.Net;
using Microsoft.AspNetCore.Http;
using TraceDuck.Server.Auth;

namespace TraceDuck.UnitTests;

/// <summary>按 IP 的鉴权失败限流。设计文档 §11.1、§9.10。</summary>
public sealed class AuthAttemptLimiterTests
{
    private static AuthOptions Options(int maxFailures = 5, int windowSeconds = 60, int lockoutSeconds = 60) => new()
    {
        MaxFailedAttemptsPerMinute = maxFailures,
        FailureWindowSeconds = windowSeconds,
        LockoutSeconds = lockoutSeconds,
    };

    [Fact]
    public void NotBlocked_BeforeAnyFailure()
    {
        var limiter = new AuthAttemptLimiter(Options(), new FakeTimeProvider(Base()));

        Assert.False(limiter.IsBlocked("1.2.3.4", out var retryAfter));
        Assert.Equal(0, retryAfter);
    }

    [Fact]
    public void Blocks_AfterThresholdFailures()
    {
        var clock = new FakeTimeProvider(Base());
        var limiter = new AuthAttemptLimiter(Options(maxFailures: 5), clock);

        for (var i = 0; i < 4; i++)
        {
            limiter.RecordFailure("1.2.3.4");
        }

        Assert.False(limiter.IsBlocked("1.2.3.4", out _));

        limiter.RecordFailure("1.2.3.4");

        Assert.True(limiter.IsBlocked("1.2.3.4", out var retryAfter));
        Assert.Equal(60, retryAfter);
    }

    [Fact]
    public void Block_ExpiresAfterLockout()
    {
        var clock = new FakeTimeProvider(Base());
        var limiter = new AuthAttemptLimiter(Options(maxFailures: 1, lockoutSeconds: 30), clock);

        limiter.RecordFailure("1.2.3.4");
        Assert.True(limiter.IsBlocked("1.2.3.4", out var retryAfter));
        Assert.Equal(30, retryAfter);

        clock.Now = clock.Now.AddSeconds(31);
        Assert.False(limiter.IsBlocked("1.2.3.4", out _));
    }

    [Fact]
    public void FailuresOutsideWindow_DoNotAccumulate()
    {
        var clock = new FakeTimeProvider(Base());
        var limiter = new AuthAttemptLimiter(Options(maxFailures: 3, windowSeconds: 60), clock);

        limiter.RecordFailure("1.2.3.4");
        limiter.RecordFailure("1.2.3.4");

        // 窗口过期后重新计数
        clock.Now = clock.Now.AddSeconds(61);
        limiter.RecordFailure("1.2.3.4");

        Assert.False(limiter.IsBlocked("1.2.3.4", out _));
    }

    [Fact]
    public void Success_ResetsCounter()
    {
        var clock = new FakeTimeProvider(Base());
        var limiter = new AuthAttemptLimiter(Options(maxFailures: 2), clock);

        limiter.RecordFailure("1.2.3.4");
        limiter.Reset("1.2.3.4");
        limiter.RecordFailure("1.2.3.4");

        Assert.False(limiter.IsBlocked("1.2.3.4", out _));
    }

    [Fact]
    public void DifferentClients_AreIsolated()
    {
        var clock = new FakeTimeProvider(Base());
        var limiter = new AuthAttemptLimiter(Options(maxFailures: 1), clock);

        limiter.RecordFailure("1.2.3.4");

        Assert.True(limiter.IsBlocked("1.2.3.4", out _));
        Assert.False(limiter.IsBlocked("5.6.7.8", out _));
    }

    [Fact]
    public void ResolveClientId_UsesRemoteAddress_ByDefault()
    {
        var limiter = new AuthAttemptLimiter(Options(), new FakeTimeProvider(Base()));
        var context = Context(IPAddress.Parse("10.0.0.7"), ("X-Forwarded-For", "1.1.1.1"));

        Assert.Equal("10.0.0.7", limiter.ResolveClientId(context));
    }

    [Fact]
    public void ResolveClientId_UsesForwardedFor_WhenTrusted()
    {
        var options = Options();
        options.TrustForwardedFor = true;

        var limiter = new AuthAttemptLimiter(options, new FakeTimeProvider(Base()));
        var context = Context(IPAddress.Parse("10.0.0.7"), ("X-Forwarded-For", "1.1.1.1, 2.2.2.2"));

        Assert.Equal("1.1.1.1", limiter.ResolveClientId(context));
    }

    [Fact]
    public void ResolveClientId_FallsBackToRemote_WhenForwardedForMalformed()
    {
        var options = Options();
        options.TrustForwardedFor = true;

        var limiter = new AuthAttemptLimiter(options, new FakeTimeProvider(Base()));
        var context = Context(IPAddress.Parse("10.0.0.7"), ("X-Forwarded-For", "not-an-ip"));

        Assert.Equal("10.0.0.7", limiter.ResolveClientId(context));
    }

    [Fact]
    public void ResolveClientId_NullRemote_IsLoopback()
    {
        var limiter = new AuthAttemptLimiter(Options(), new FakeTimeProvider(Base()));
        var context = new DefaultHttpContext();

        Assert.Equal("loopback", limiter.ResolveClientId(context));
    }

    [Fact]
    public void ResolveClientId_MapsIpv4MappedToIpv4()
    {
        var limiter = new AuthAttemptLimiter(Options(), new FakeTimeProvider(Base()));
        var context = Context(IPAddress.Parse("::ffff:10.0.0.7"));

        Assert.Equal("10.0.0.7", limiter.ResolveClientId(context));
    }

    [Fact]
    public void MaxFailuresOne_BlocksImmediately()
    {
        var limiter = new AuthAttemptLimiter(Options(maxFailures: 1), new FakeTimeProvider(Base()));

        limiter.RecordFailure("1.2.3.4");

        Assert.True(limiter.IsBlocked("1.2.3.4", out _));
    }

    [Fact]
    public void Options_Validation_RejectsInvalidValues()
    {
        Assert.NotNull(new AuthOptions { MaxFailedAttemptsPerMinute = 0 }.Validate());
        Assert.NotNull(new AuthOptions { FailureWindowSeconds = 0 }.Validate());
        Assert.NotNull(new AuthOptions { LockoutSeconds = 0 }.Validate());
        Assert.Null(new AuthOptions().Validate());
    }

    private static DateTimeOffset Base() => new(2026, 12, 13, 10, 0, 0, TimeSpan.Zero);

    private static HttpContext Context(IPAddress? remote, params (string Name, string Value)[] headers)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = remote;

        foreach (var (name, value) in headers)
        {
            context.Request.Headers[name] = value;
        }

        return context;
    }

    private sealed class FakeTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
