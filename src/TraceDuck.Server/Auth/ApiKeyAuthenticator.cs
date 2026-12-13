using System.Collections.Concurrent;
using TraceDuck.Core.Security;
using TraceDuck.Core.Storage;

namespace TraceDuck.Server.Auth;

/// <summary>
/// 鉴权结果。设计文档 §11.1。
/// </summary>
/// <param name="IsAuthenticated">是否通过。</param>
/// <param name="KeyId">命中的 Key ID（缺失时为空）。</param>
/// <param name="Scopes">该 Key 的作用域。</param>
/// <param name="Reason">失败原因（仅用于内部日志，不回传客户端）。</param>
public readonly record struct ApiKeyAuthResult(
    bool IsAuthenticated,
    string? KeyId,
    ApiKeyScope Scopes,
    string? Reason)
{
    /// <summary>失败结果。</summary>
    public static ApiKeyAuthResult Fail(string reason) => new(false, null, ApiKeyScope.None, reason);

    /// <summary>成功结果。</summary>
    public static ApiKeyAuthResult Success(string keyId, ApiKeyScope scopes) => new(true, keyId, scopes, null);

    /// <summary>是否具备某作用域（要求全部命中）。</summary>
    public bool HasScope(ApiKeyScope scope) => IsAuthenticated && (Scopes & scope) == scope;

    /// <summary>是否具备任一作用域。`admin` 已包含 ingest/query 位，因此查任一位即可。</summary>
    public bool HasAnyScope(ApiKeyScope scope) => IsAuthenticated && (Scopes & scope) != 0;
}

/// <summary>
/// API Key 校验。设计文档 §6.1、§11.1。
/// <para>
/// 从 <c>X-Api-Key</c> 或 <c>Authorization: Bearer</c> 取值（同时存在时以后者为准——与设计文档
/// “以 X-Api-Key 为准”的旧描述不同，这里按 HTTP 语义让显式 Authorization 优先，避免代理注入的头被误用）。
/// </para>
/// <para>
/// 每次请求都要查库太浪费，因此按前缀缓存 5 秒；<c>last_used_at</c> 每个 Key 每分钟最多写一次。
/// </para>
/// </summary>
public sealed class ApiKeyAuthenticator
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan TouchInterval = TimeSpan.FromMinutes(1);

    private readonly IMetaStore _meta;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, CacheEntry> _byPrefix = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTime> _lastTouch = new(StringComparer.Ordinal);

    public ApiKeyAuthenticator(IMetaStore meta, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(meta);

        _meta = meta;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// 从请求头取 Key 并校验。
    /// </summary>
    public ApiKeyAuthResult Authenticate(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Authenticate(ExtractKey(request));
    }

    /// <summary>
    /// 直接校验一个令牌字符串（不经过请求头）。
    /// <para>
    /// 用于令牌在请求体里的场景（<c>/api/auth/verify</c>），复用同一套前缀缓存与哈希比较。
    /// </para>
    /// </summary>
    public ApiKeyAuthResult Authenticate(string? presented)
    {
        if (string.IsNullOrWhiteSpace(presented))
        {
            return ApiKeyAuthResult.Fail("missing API key");
        }

        var prefix = ApiKeyFormat.TryGetPrefix(presented);
        if (prefix is null)
        {
            return ApiKeyAuthResult.Fail("malformed API key");
        }

        var record = Resolve(prefix, presented);
        if (record is null)
        {
            return ApiKeyAuthResult.Fail("unknown or inactive key");
        }

        TouchIfDue(record.KeyId);
        return ApiKeyAuthResult.Success(record.KeyId, record.Scopes);
    }

    /// <summary>
    /// 从请求头取值：优先 <c>Authorization: Bearer</c>，其次 <c>X-Api-Key</c>。
    /// </summary>
    public static string? ExtractKey(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var authorization = request.Headers.Authorization.ToString();

        if (!string.IsNullOrWhiteSpace(authorization))
        {
            const string bearer = "Bearer ";

            if (authorization.StartsWith(bearer, StringComparison.OrdinalIgnoreCase))
            {
                var token = authorization[bearer.Length..].Trim();
                if (token.Length > 0)
                {
                    return token;
                }
            }
        }

        var apiKey = request.Headers["X-Api-Key"].ToString();
        return string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();
    }

    /// <summary>清空缓存（创建/删除/禁用 Key 后调用）。</summary>
    public void InvalidateCache()
    {
        _byPrefix.Clear();
    }

    private ApiKeyRecord? Resolve(string prefix, string presented)
    {
        var now = _timeProvider.GetUtcNow();

        if (_byPrefix.TryGetValue(prefix, out var cached) && cached.ExpiresAt > now)
        {
            return Match(cached.Records, presented);
        }

        var records = _meta.FindApiKeysByPrefix(prefix);
        _byPrefix[prefix] = new CacheEntry(records, now.Add(CacheTtl));

        return Match(records, presented);
    }

    private static ApiKeyRecord? Match(IReadOnlyList<ApiKeyRecord> records, string presented)
    {
        var hash = ApiKeyFormat.Hash(presented);

        foreach (var record in records)
        {
            if (!record.IsActive)
            {
                continue;
            }

            if (ApiKeyFormat.HashEquals(record.Hash, hash))
            {
                return record;
            }
        }

        return null;
    }

    private void TouchIfDue(string keyId)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;

        if (_lastTouch.TryGetValue(keyId, out var last) && now - last < TouchInterval)
        {
            return;
        }

        if (!_lastTouch.TryAdd(keyId, now) && _lastTouch.TryGetValue(keyId, out var existing) && now - existing < TouchInterval)
        {
            return;
        }

        _lastTouch[keyId] = now;

        try
        {
            _meta.TouchApiKey(keyId, now);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            // 时间戳更新失败不影响请求本身
        }
    }

    private sealed record CacheEntry(IReadOnlyList<ApiKeyRecord> Records, DateTimeOffset ExpiresAt);
}
