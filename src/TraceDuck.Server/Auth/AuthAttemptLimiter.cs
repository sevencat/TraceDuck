using System.Collections.Concurrent;
using System.Net;

namespace TraceDuck.Server.Auth;

/// <summary>
/// 按客户端 IP 限制鉴权失败次数。设计文档 §11.1、§9.10。
/// <para>
/// 规则：同一 IP 在 <see cref="AuthOptions.FailureWindowSeconds"/> 秒内失败达到
/// <see cref="AuthOptions.MaxFailedAttemptsPerMinute"/> 次后，封禁
/// <see cref="AuthOptions.LockoutSeconds"/> 秒；期间返回 <c>429</c> 而不是 <c>401</c>。
/// </para>
/// <para>
/// 成功的鉴权会清零该 IP 的失败计数，避免正常用户被自己偶尔的输入错误拖累。
/// 记录表有容量上限，按最久未使用淘汰，防止被大量伪造 IP 撑爆内存。
/// </para>
/// </summary>
public sealed class AuthAttemptLimiter
{
    private readonly ConcurrentDictionary<string, Attempt> _attempts = new(StringComparer.Ordinal);
    private readonly AuthOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly int _maxEntries;
    private long _operations;

    public AuthAttemptLimiter(AuthOptions options, TimeProvider? timeProvider = null, int maxEntries = 2048)
    {
        ArgumentNullException.ThrowIfNull(options);

        _options = options;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _maxEntries = Math.Max(16, maxEntries);
    }

    /// <summary>当前被跟踪的客户端数量（诊断用）。</summary>
    public int TrackedClients => _attempts.Count;

    /// <summary>
    /// 检查客户端是否处于封禁期。
    /// </summary>
    /// <param name="context">HTTP 上下文（用于取客户端地址）。</param>
    /// <param name="retryAfterSeconds">需要等待的秒数。</param>
    /// <returns>被封禁返回 <see langword="true"/>。</returns>
    public bool IsBlocked(HttpContext context, out int retryAfterSeconds)
    {
        ArgumentNullException.ThrowIfNull(context);

        return IsBlocked(ResolveClientId(context), out retryAfterSeconds);
    }

    /// <summary>检查指定客户端是否处于封禁期。</summary>
    public bool IsBlocked(string clientId, out int retryAfterSeconds)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);

        retryAfterSeconds = 0;

        if (!_attempts.TryGetValue(clientId, out var attempt))
        {
            return false;
        }

        return attempt.TryGetLockout(_timeProvider.GetUtcNow(), out retryAfterSeconds);
    }

    /// <summary>记录一次失败；达到上限后开始封禁。</summary>
    public void RecordFailure(string clientId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);

        var now = _timeProvider.GetUtcNow();
        var window = TimeSpan.FromSeconds(_options.FailureWindowSeconds);
        var lockout = TimeSpan.FromSeconds(_options.LockoutSeconds);

        _attempts.AddOrUpdate(
            clientId,
            _ => Attempt.FirstFailure(now, lockout, _options.MaxFailedAttemptsPerMinute),
            (_, existing) => existing.Next(now, window, lockout, _options.MaxFailedAttemptsPerMinute));

        TrimIfNeeded();    }

    /// <summary>记录一次失败（从 HTTP 上下文取客户端地址）。</summary>
    public void RecordFailure(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        RecordFailure(ResolveClientId(context));
    }

    /// <summary>鉴权成功：清零该客户端的失败计数。</summary>
    public void Reset(string clientId)
    {
        if (string.IsNullOrWhiteSpace(clientId))
        {
            return;
        }

        _attempts.TryRemove(clientId, out _);
    }

    /// <summary>鉴权成功（从 HTTP 上下文取客户端地址）。</summary>
    public void Reset(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        Reset(ResolveClientId(context));
    }

    /// <summary>
    /// 取客户端标识：默认用 <c>RemoteIpAddress</c>；开启 <see cref="AuthOptions.TrustForwardedFor"/>
    /// 且存在 <c>X-Forwarded-For</c> 时用其中的第一个地址。
    /// </summary>
    public string ResolveClientId(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (_options.TrustForwardedFor)
        {
            var forwarded = context.Request.Headers["X-Forwarded-For"].ToString();

            if (!string.IsNullOrWhiteSpace(forwarded))
            {
                // 代理常见写法 "client, proxy1, proxy2"：取第一个
                var first = forwarded.Split(',', 2)[0].Trim();

                if (IPAddress.TryParse(first, out var forwardedAddress))
                {
                    return Normalize(forwardedAddress);
                }
            }
        }

        var remote = context.Connection.RemoteIpAddress;

        // 没有远端地址：进程内测试宿主或 Unix socket；统一记为 loopback，
        // 避免所有这类请求共用一个"未知"桶把正常本机访问也封掉。
        return remote is null ? "loopback" : Normalize(remote);
    }

    private static string Normalize(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        return address.ToString();
    }

    private void TrimIfNeeded()
    {
        if (_attempts.Count <= _maxEntries)
        {
            return;
        }

        // 每 64 次操作整理一次，避免每次失败都排序
        if (Interlocked.Increment(ref _operations) % 64 != 0)
        {
            return;
        }

        var stale = _attempts
            .OrderBy(static pair => pair.Value.LastSeen)
            .Take(_attempts.Count - _maxEntries)
            .Select(static pair => pair.Key)
            .ToArray();

        foreach (var key in stale)
        {
            _attempts.TryRemove(key, out _);
        }
    }

    /// <summary>单个客户端的失败状态。</summary>
    private sealed class Attempt
    {
        private readonly object _gate = new();

        private int _failures;
        private DateTimeOffset _windowStart;
        private DateTimeOffset _lockedUntil;
        private DateTimeOffset _lastSeen;

        private Attempt(DateTimeOffset now, DateTimeOffset lockedUntil, int failures)
        {
            _windowStart = now;
            _lockedUntil = lockedUntil;
            _failures = failures;
            _lastSeen = now;
        }

        public DateTimeOffset LastSeen
        {
            get
            {
                lock (_gate)
                {
                    return _lastSeen;
                }
            }
        }

        public static Attempt FirstFailure(DateTimeOffset now, TimeSpan lockout, int maxFailures) =>
            maxFailures <= 1
                ? new Attempt(now, now.Add(lockout), 1)
                : new Attempt(now, DateTimeOffset.MinValue, 1);

        public Attempt Next(DateTimeOffset now, TimeSpan window, TimeSpan lockout, int maxFailures)
        {
            lock (_gate)
            {
                _lastSeen = now;

                if (now - _windowStart > window)
                {
                    // 新窗口：重新计数
                    _windowStart = now;
                    _failures = 1;

                    return this;
                }

                _failures++;

                if (_failures >= maxFailures)
                {
                    _lockedUntil = now.Add(lockout);
                    _failures = 0;
                    _windowStart = now;
                }

                return this;
            }
        }

        public bool TryGetLockout(DateTimeOffset now, out int retryAfterSeconds)
        {
            lock (_gate)
            {
                if (_lockedUntil <= now)
                {
                    retryAfterSeconds = 0;
                    return false;
                }

                retryAfterSeconds = (int)Math.Ceiling((_lockedUntil - now).TotalSeconds);
                return true;
            }
        }
    }
}
