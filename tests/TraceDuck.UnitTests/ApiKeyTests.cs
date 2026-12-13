using TraceDuck.Core.Security;
using TraceDuck.Server.Auth;

namespace TraceDuck.UnitTests;

public sealed class ApiKeyFormatTests
{
    [Fact]
    public void Generate_HasExpectedShape()
    {
        var generated = ApiKeyFormat.Generate();

        Assert.StartsWith("td_", generated.Plaintext, StringComparison.Ordinal);
        Assert.Equal(3, generated.Plaintext.Split('_').Length);
        Assert.Equal("td_" + generated.Plaintext.Split('_')[1], generated.Prefix);
        Assert.Equal(48, generated.Plaintext.Split('_')[2].Length);
        Assert.Equal(64, generated.Hash.Length);
        Assert.Equal(generated.Hash, ApiKeyFormat.Hash(generated.Plaintext));
    }

    [Fact]
    public void Generate_IsRandom()
    {
        var first = ApiKeyFormat.Generate();
        var second = ApiKeyFormat.Generate();

        Assert.NotEqual(first.Plaintext, second.Plaintext);
        Assert.NotEqual(first.Prefix, second.Prefix);
    }

    [Fact]
    public void TryGetPrefixAndSecret_SplitCorrectly()
    {
        var generated = ApiKeyFormat.Generate();

        Assert.Equal(generated.Prefix, ApiKeyFormat.TryGetPrefix(generated.Plaintext));
        Assert.NotNull(ApiKeyFormat.TryGetSecret(generated.Plaintext));
        Assert.Equal(48, ApiKeyFormat.TryGetSecret(generated.Plaintext)!.Length);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("td_")]
    [InlineData("td_abc")]
    [InlineData("xx_abcdefgh_secret")]
    [InlineData("td_abcdefgh_")]
    public void TryGetPrefix_RejectsMalformed(string? value)
    {
        Assert.Null(ApiKeyFormat.TryGetPrefix(value));
        Assert.Null(ApiKeyFormat.TryGetSecret(value));
    }

    [Fact]
    public void LooksLikeApiKey_RequiresTwoSegments()
    {
        Assert.True(ApiKeyFormat.LooksLikeApiKey("td_ab12cd34_secret"));
        Assert.False(ApiKeyFormat.LooksLikeApiKey("td_ab12cd34"));
        Assert.False(ApiKeyFormat.LooksLikeApiKey("ab12cd34_secret"));
    }

    [Fact]
    public void HashEquals_ComparesFixedTime()
    {
        var hash = ApiKeyFormat.Hash("secret");

        Assert.True(ApiKeyFormat.HashEquals(hash, hash));
        Assert.False(ApiKeyFormat.HashEquals(hash, ApiKeyFormat.Hash("other")));
        Assert.False(ApiKeyFormat.HashEquals(null, hash));
        Assert.False(ApiKeyFormat.HashEquals(hash, null));
        Assert.False(ApiKeyFormat.HashEquals(hash, hash[..10]));
    }

    [Fact]
    public void Compose_AddsUnderscoreOnce()
    {
        Assert.Equal("td_abcd_secret", ApiKeyFormat.Compose("td_abcd", "secret"));
        Assert.Equal("td_abcd_secret", ApiKeyFormat.Compose("td_abcd_", "secret"));
    }
}

public sealed class ApiKeyScopesTests
{
    [Fact]
    public void Parse_RecognizesAllScopes()
    {
        Assert.Equal(ApiKeyScope.Ingest, ApiKeyScopes.Parse("ingest"));
        Assert.Equal(ApiKeyScope.Query, ApiKeyScopes.Parse("QUERY"));
        Assert.Equal(ApiKeyScope.Admin, ApiKeyScopes.Parse("admin"));
        Assert.Equal(ApiKeyScope.None, ApiKeyScopes.Parse("unknown"));
        Assert.Equal(ApiKeyScope.None, ApiKeyScopes.Parse(null));
    }

    [Fact]
    public void Admin_ImplicitlyIncludesIngestAndQuery()
    {
        var admin = ApiKeyScope.Admin;

        Assert.True(admin.HasFlag(ApiKeyScope.Ingest));
        Assert.True(admin.HasFlag(ApiKeyScope.Query));
    }

    [Fact]
    public void Combine_MergesFlags()
    {
        var combined = ApiKeyScopes.Combine(["ingest", "query"]);

        Assert.True(combined.HasFlag(ApiKeyScope.Ingest));
        Assert.True(combined.HasFlag(ApiKeyScope.Query));
        Assert.False(combined.HasFlag(ApiKeyScope.Admin));
    }

    [Fact]
    public void ToNames_ReturnsAdminAlone()
    {
        Assert.Equal(["admin"], ApiKeyScopes.ToNames(ApiKeyScope.Admin));
        Assert.Equal(["ingest"], ApiKeyScopes.ToNames(ApiKeyScope.Ingest));
        Assert.Empty(ApiKeyScopes.ToNames(ApiKeyScope.None));
    }

    [Fact]
    public void StoreValue_RoundTrips()
    {
        foreach (var scope in new[] { ApiKeyScope.Ingest, ApiKeyScope.Query, ApiKeyScope.Admin })
        {
            var stored = ApiKeyScopes.ToStoreValue(scope);
            Assert.Equal(scope, ApiKeyScopes.FromStoreValue(stored));
        }

        Assert.Equal(ApiKeyScope.None, ApiKeyScopes.FromStoreValue(""));
        Assert.Equal(ApiKeyScope.None, ApiKeyScopes.FromStoreValue(null));
    }
}

public sealed class KeyRateLimiterTests
{
    [Fact]
    public void TryAcquire_AllowsBurstThenDenies()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero));
        var limiter = new KeyRateLimiter(60, clock); // 每秒 1 个

        for (var i = 0; i < 60; i++)
        {
            Assert.True(limiter.TryAcquire("k1", out _), $"request {i} should be allowed");
        }

        Assert.False(limiter.TryAcquire("k1", out var retryAfter));
        Assert.True(retryAfter >= 1);
    }

    [Fact]
    public void TryAcquire_RefillsOverTime()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero));
        var limiter = new KeyRateLimiter(60, clock);

        for (var i = 0; i < 60; i++)
        {
            limiter.TryAcquire("k1", out _);
        }

        Assert.False(limiter.TryAcquire("k1", out _));

        clock.Now = clock.Now.AddSeconds(2);
        Assert.True(limiter.TryAcquire("k1", out _));
    }

    [Fact]
    public void TryAcquire_IsPerKey()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero));
        var limiter = new KeyRateLimiter(2, clock);

        Assert.True(limiter.TryAcquire("a", out _));
        Assert.True(limiter.TryAcquire("a", out _));
        Assert.False(limiter.TryAcquire("a", out _));

        // 另一个 Key 不受影响
        Assert.True(limiter.TryAcquire("b", out _));
    }

    [Fact]
    public void Constructor_RejectsInvalidQuota()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new KeyRateLimiter(0));
    }

    internal sealed class FakeTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
