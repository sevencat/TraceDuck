using System.Net;
using Google.Protobuf;
using Microsoft.AspNetCore.Http;
using TraceDuck.Core.Security;
using TraceDuck.Server.Auth;
using TraceDuck.Server.Ingest;
using TraceDuck.UnitTests.Support;

namespace TraceDuck.UnitTests;

public sealed class OtlpResponseEncoderTests
{
    [Fact]
    public void EncodeLogsResponse_FullSuccess_IsEmpty()
    {
        Assert.Empty(OtlpResponseEncoder.EncodeLogsResponse(0, null));
        Assert.Empty(OtlpResponseEncoder.EncodeLogsResponse(0, string.Empty));
    }

    [Fact]
    public void EncodeLogsResponse_EncodesPartialSuccess()
    {
        var bytes = OtlpResponseEncoder.EncodeLogsResponse(12, "queue near capacity");

        var (rejected, message) = DecodePartialSuccess(bytes);

        Assert.Equal(12, rejected);
        Assert.Equal("queue near capacity", message);
    }

    [Fact]
    public void EncodeTracesResponse_EncodesRejectedSpans()
    {
        var bytes = OtlpResponseEncoder.EncodeTracesResponse(3, null);

        var (rejected, message) = DecodePartialSuccess(bytes);

        Assert.Equal(3, rejected);
        Assert.Null(message);
    }

    private static (long Rejected, string? Message) DecodePartialSuccess(byte[] payload)
    {
        var root = new CodedInputStream(payload);

        Assert.Equal(10u, root.ReadTag()); // field 1, length-delimited

        var partial = new CodedInputStream(root.ReadBytes().ToByteArray());

        long rejected = 0;
        string? message = null;

        uint tag;
        while ((tag = partial.ReadTag()) != 0)
        {
            switch (tag)
            {
                case 8:
                    rejected = partial.ReadInt64();
                    break;
                case 18:
                    message = partial.ReadString();
                    break;
                default:
                    partial.SkipLastField();
                    break;
            }
        }

        return (rejected, message);
    }
}

public sealed class AdminAuthorizerTests : IDisposable
{
    private readonly string _root;
    private readonly Storage.StorageEnvironment _environment;

    public AdminAuthorizerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "traceduck-admin", Guid.NewGuid().ToString("N"));
        _environment = Storage.StorageEnvironment.Open(
            new Storage.StorageOptions { DataDir = _root },
            AppContext.BaseDirectory);
    }

    [Fact]
    public void NoAdminToken_Loopback_IsAllowed()
    {
        var authorizer = CreateAuthorizer(null);
        var context = Context(IPAddress.Loopback);

        Assert.Null(authorizer.Authorize(context, out var principal));
        Assert.Equal("loopback", principal);
    }

    [Fact]
    public void NoAdminToken_RemoteAddress_IsRejected()
    {
        var authorizer = CreateAuthorizer(null);
        var context = Context(IPAddress.Parse("192.168.1.50"));

        var result = authorizer.Authorize(context, out _);

        Assert.NotNull(result);
        Assert.Equal(StatusCodes.Status401Unauthorized, ((IStatusCodeHttpResult)result).StatusCode);
    }

    [Fact]
    public void ConfiguredToken_Match_IsAllowed()
    {
        var authorizer = CreateAuthorizer("s3cret-token");
        var context = Context(IPAddress.Parse("10.0.0.5"), ("Authorization", "Bearer s3cret-token"));

        Assert.Null(authorizer.Authorize(context, out var principal));
        Assert.Equal("admin-token", principal);
    }

    [Fact]
    public void ConfiguredToken_Wrong_IsRejected()
    {
        var authorizer = CreateAuthorizer("s3cret-token");
        var context = Context(IPAddress.Parse("10.0.0.5"), ("Authorization", "Bearer nope"));

        Assert.NotNull(authorizer.Authorize(context, out _));
    }

    [Fact]
    public void ConfiguredToken_LoopbackWithoutToken_IsRejected()
    {
        // 配了令牌后，即使来自本机也必须带令牌
        var authorizer = CreateAuthorizer("s3cret-token");
        var context = Context(IPAddress.Loopback);

        Assert.NotNull(authorizer.Authorize(context, out _));
    }

    [Fact]
    public void AdminScopedApiKey_IsAllowed()
    {
        var authorizer = CreateAuthorizer(null);
        var generated = ApiKeyFormat.Generate();

        _environment.Meta.UpsertApiKey(new Core.Storage.ApiKeyRecord
        {
            KeyId = "k_admin",
            Name = "admin-key",
            Prefix = generated.Prefix,
            Hash = generated.Hash,
            Scopes = ApiKeyScope.Admin,
            CreatedAt = DateTime.UtcNow,
        });

        var context = Context(IPAddress.Parse("10.0.0.9"), ("X-Api-Key", generated.Plaintext));

        Assert.Null(authorizer.Authorize(context, out var principal));
        Assert.Equal("k_admin", principal);
    }

    [Fact]
    public void IngestScopedApiKey_IsRejected()
    {
        var authorizer = CreateAuthorizer(null);
        var generated = ApiKeyFormat.Generate();

        _environment.Meta.UpsertApiKey(new Core.Storage.ApiKeyRecord
        {
            KeyId = "k_ingest",
            Name = "ingest-key",
            Prefix = generated.Prefix,
            Hash = generated.Hash,
            Scopes = ApiKeyScope.Ingest,
            CreatedAt = DateTime.UtcNow,
        });

        var context = Context(IPAddress.Parse("10.0.0.9"), ("X-Api-Key", generated.Plaintext));

        Assert.NotNull(authorizer.Authorize(context, out _));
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

    private AdminAuthorizer CreateAuthorizer(string? token)
    {
        var options = new AuthOptions { AdminToken = token };

        return new AdminAuthorizer(
            new ApiKeyAuthenticator(_environment.Meta),
            options,
            new AuthAttemptLimiter(options, TimeProvider.System));
    }

    private static HttpContext Context(IPAddress remote, params (string Name, string Value)[] headers)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = remote;

        foreach (var (name, value) in headers)
        {
            context.Request.Headers[name] = value;
        }

        return context;
    }
}
