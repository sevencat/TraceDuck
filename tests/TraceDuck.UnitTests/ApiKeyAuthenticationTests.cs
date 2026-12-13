using System.Text;
using Microsoft.AspNetCore.Http;
using TraceDuck.Core.Security;
using TraceDuck.Core.Storage;
using TraceDuck.Server.Auth;
using TraceDuck.Server.Ingest;
using TraceDuck.Storage;

namespace TraceDuck.UnitTests;

/// <summary>API Key 存储、校验与请求体处理。设计文档 §6.1、§6.5、§11.1。</summary>
public sealed class ApiKeyAuthenticationTests : IDisposable
{
    private readonly string _root;
    private readonly StorageEnvironment _environment;
    private readonly ApiKeyAuthenticator _authenticator;

    public ApiKeyAuthenticationTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "traceduck-auth", Guid.NewGuid().ToString("N"));
        _environment = StorageEnvironment.Open(new StorageOptions { DataDir = _root }, AppContext.BaseDirectory);
        _authenticator = new ApiKeyAuthenticator(_environment.Meta);
    }

    [Fact]
    public void UpsertAndList_RoundTripsWithoutPlaintext()
    {
        var generated = ApiKeyFormat.Generate();

        _environment.Meta.UpsertApiKey(new ApiKeyRecord
        {
            KeyId = "k_test0001",
            Name = "prod-otel",
            Prefix = generated.Prefix,
            Hash = generated.Hash,
            Scopes = ApiKeyScope.Admin,
            CreatedAt = DateTime.UtcNow,
        });

        var listed = Assert.Single(_environment.Meta.ListApiKeys());

        Assert.Equal("k_test0001", listed.KeyId);
        Assert.Equal(generated.Prefix, listed.Prefix);
        Assert.Equal(ApiKeyScope.Admin, listed.Scopes);
        Assert.True(listed.IsActive);
        // 明文不入库：任何字段都不应等于明文
        Assert.DoesNotContain(generated.Plaintext, listed.Hash, StringComparison.Ordinal);
    }

    [Fact]
    public void Authenticate_AcceptsValidKey()
    {
        var (plaintext, _) = CreateKey("k_valid", ApiKeyScope.Ingest);

        var result = _authenticator.Authenticate(Request(("X-Api-Key", plaintext)));

        Assert.True(result.IsAuthenticated);
        Assert.Equal("k_valid", result.KeyId);
        Assert.True(result.HasScope(ApiKeyScope.Ingest));
        Assert.False(result.HasScope(ApiKeyScope.Query));
    }

    [Fact]
    public void Authenticate_AcceptsBearerHeader()
    {
        var (plaintext, _) = CreateKey("k_bearer", ApiKeyScope.Ingest);

        var result = _authenticator.Authenticate(Request(("Authorization", "Bearer " + plaintext)));

        Assert.True(result.IsAuthenticated);
    }

    [Fact]
    public void Authenticate_PrefersBearerOverApiKeyHeader()
    {
        var (valid, _) = CreateKey("k_prefer", ApiKeyScope.Ingest);

        var request = Request(("Authorization", "Bearer " + valid), ("X-Api-Key", "td_garbage_garbage"));

        Assert.True(_authenticator.Authenticate(request).IsAuthenticated);
    }

    [Fact]
    public void Authenticate_RejectsMissingHeader()
    {
        var result = _authenticator.Authenticate(Request());

        Assert.False(result.IsAuthenticated);
        Assert.Contains("missing", result.Reason!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Authenticate_RejectsMalformedKey()
    {
        var result = _authenticator.Authenticate(Request(("X-Api-Key", "not-a-key")));

        Assert.False(result.IsAuthenticated);
        Assert.Contains("malformed", result.Reason!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Authenticate_RejectsWrongSecret()
    {
        var (plaintext, prefix) = CreateKey("k_wrong", ApiKeyScope.Ingest);
        var tampered = prefix + "_" + new string('x', 48);

        var result = _authenticator.Authenticate(Request(("X-Api-Key", tampered)));

        Assert.False(result.IsAuthenticated);
        Assert.NotEqual(plaintext, tampered);
    }

    [Fact]
    public void Authenticate_RejectsInactiveKey()
    {
        var (plaintext, _) = CreateKey("k_inactive", ApiKeyScope.Ingest);
        _environment.Meta.SetApiKeyActive("k_inactive", false);
        _authenticator.InvalidateCache();

        var result = _authenticator.Authenticate(Request(("X-Api-Key", plaintext)));

        Assert.False(result.IsAuthenticated);
    }

    [Fact]
    public void Authenticate_RejectsUnknownPrefix()
    {
        var result = _authenticator.Authenticate(Request(("X-Api-Key", "td_zzzzzzzz_0123456789")));

        Assert.False(result.IsAuthenticated);
    }

    [Fact]
    public void Authenticate_UpdatesLastUsedAt()
    {
        var (plaintext, _) = CreateKey("k_touch", ApiKeyScope.Ingest);

        _authenticator.Authenticate(Request(("X-Api-Key", plaintext)));

        var record = _environment.Meta.GetApiKey("k_touch");
        Assert.NotNull(record);
        Assert.NotNull(record!.LastUsedAt);
    }

    [Fact]
    public void DeleteKey_StopsWorking_AfterCacheInvalidation()
    {
        var (plaintext, _) = CreateKey("k_delete", ApiKeyScope.Ingest);

        Assert.True(_authenticator.Authenticate(Request(("X-Api-Key", plaintext))).IsAuthenticated);

        _environment.Meta.DeleteApiKey("k_delete");
        _authenticator.InvalidateCache();

        Assert.False(_authenticator.Authenticate(Request(("X-Api-Key", plaintext))).IsAuthenticated);
    }

    [Fact]
    public void ExtractKey_ReadsBothHeaders()
    {
        Assert.Equal("abc", ApiKeyAuthenticator.ExtractKey(Request(("X-Api-Key", "abc"))));
        Assert.Equal("xyz", ApiKeyAuthenticator.ExtractKey(Request(("Authorization", "Bearer xyz"))));
        Assert.Null(ApiKeyAuthenticator.ExtractKey(Request()));
    }

    public void Dispose()
    {
        _environment.Dispose();

        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // 清理失败不影响结论
        }
    }

    private (string Plaintext, string Prefix) CreateKey(string keyId, ApiKeyScope scopes)
    {
        var generated = ApiKeyFormat.Generate();

        _environment.Meta.UpsertApiKey(new ApiKeyRecord
        {
            KeyId = keyId,
            Name = keyId,
            Prefix = generated.Prefix,
            Hash = generated.Hash,
            Scopes = scopes,
            CreatedAt = DateTime.UtcNow,
        });

        _authenticator.InvalidateCache();
        return (generated.Plaintext, generated.Prefix);
    }

    private static HttpRequest Request(params (string Name, string Value)[] headers)
    {
        var context = new DefaultHttpContext();

        foreach (var (name, value) in headers)
        {
            context.Request.Headers[name] = value;
        }

        return context.Request;
    }
}

public sealed class RequestBodyReaderTests
{
    [Fact]
    public async Task ReadAsync_PlainBody_IsReturnedAsIs()
    {
        var payload = Encoding.UTF8.GetBytes("hello");

        var result = await RequestBodyReader.ReadAsync(Request(payload), 1024, CancellationToken.None);

        Assert.Equal(payload, result);
    }

    [Fact]
    public async Task ReadAsync_RejectsOversizedBody()
    {
        var payload = new byte[2048];

        var ex = await Assert.ThrowsAsync<RequestBodyTooLargeException>(
            () => RequestBodyReader.ReadAsync(Request(payload), 1024, CancellationToken.None));

        Assert.Equal(1024, ex.MaxBytes);
    }

    [Fact]
    public void Decompress_Gzip_RoundTrips()
    {
        var original = Encoding.UTF8.GetBytes(new string('a', 5000));
        var compressed = Compress(original);

        var result = RequestBodyReader.Decompress(compressed, 100_000, "gzip");

        Assert.Equal(original, result);
    }

    [Fact]
    public void Decompress_RejectsBombOverLimit()
    {
        var compressed = Compress(Encoding.UTF8.GetBytes(new string('a', 100_000)));

        Assert.Throws<RequestBodyTooLargeException>(
            () => RequestBodyReader.Decompress(compressed, 1024, "gzip"));
    }

    [Fact]
    public void Decompress_IdentityIsPassThrough()
    {
        var payload = Encoding.UTF8.GetBytes("plain");

        Assert.Equal(payload, RequestBodyReader.Decompress(payload, 1024, "identity"));
        Assert.Equal(payload, RequestBodyReader.Decompress(payload, 1024, string.Empty));
    }

    [Fact]
    public void Decompress_RejectsUnknownEncoding()
    {
        Assert.Throws<RequestBodyUnsupportedEncodingException>(
            () => RequestBodyReader.Decompress([1, 2, 3], 1024, "br"));
    }

    private static HttpRequest Request(byte[] body, params (string Name, string Value)[] headers)
    {
        var context = new DefaultHttpContext();
        context.Request.Body = new MemoryStream(body);

        foreach (var (name, value) in headers)
        {
            context.Request.Headers[name] = value;
        }

        return context.Request;
    }

    private static byte[] Compress(byte[] data)
    {
        using var output = new MemoryStream();

        using (var gzip = new System.IO.Compression.GZipStream(output, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
        {
            gzip.Write(data, 0, data.Length);
        }

        return output.ToArray();
    }
}
