using System.Collections.Concurrent;

namespace TraceDuck.Server.Auth;

/// <summary>
/// 每 Key 的令牌桶限流。设计文档 §6.1。
/// <para>
/// 默认 2000 请求/分钟：按秒补充令牌，桶容量等于每分钟额度，允许短时突发。
/// 桶的数量有上限，超过后按最久未使用淘汰，避免被大量伪造前缀撑爆内存。
/// </para>
/// </summary>
public sealed class KeyRateLimiter
{
    private readonly int _requestsPerMinute;
    private readonly int _maxBuckets;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, Bucket> _buckets = new(StringComparer.Ordinal);
    private long _operations;

    public KeyRateLimiter(int requestsPerMinute, TimeProvider? timeProvider = null, int maxBuckets = 1024)
    {
        if (requestsPerMinute < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(requestsPerMinute), requestsPerMinute, "每分钟额度必须大于 0。");
        }

        _requestsPerMinute = requestsPerMinute;
        _maxBuckets = Math.Max(8, maxBuckets);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>每分钟额度。</summary>
    public int RequestsPerMinute => _requestsPerMinute;

    /// <summary>
    /// 尝试消耗一个令牌。
    /// </summary>
    /// <param name="keyId">限流维度（Key ID；匿名时为 IP 或固定串）。</param>
    /// <param name="retryAfterSeconds">被拒绝时建议的重试间隔。</param>
    /// <returns>允许返回 <c>true</c>。</returns>
    public bool TryAcquire(string keyId, out int retryAfterSeconds)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyId);

        var now = _timeProvider.GetUtcNow();
        var bucket = _buckets.GetOrAdd(keyId, static (_, capacity) => new Bucket(capacity), _requestsPerMinute);

        // 每秒补充 capacity/60 个令牌
        var refillPerSecond = _requestsPerMinute / 60.0;
        var allowed = bucket.TryAcquire(now, _requestsPerMinute, refillPerSecond, out var available);

        if (!allowed)
        {
            var missing = 1 - available;
            retryAfterSeconds = Math.Max(1, (int)Math.Ceiling(missing / refillPerSecond));
            return false;
        }

        retryAfterSeconds = 0;
        TrimIfNeeded(now);
        return true;
    }

    private void TrimIfNeeded(DateTimeOffset now)
    {
        if (_buckets.Count <= _maxBuckets)
        {
            return;
        }

        // 每 64 次操作整理一次，避免每次请求都排序
        if (Interlocked.Increment(ref _operations) % 64 != 0)
        {
            return;
        }

        var stale = _buckets
            .OrderBy(static pair => pair.Value.LastAccess)
            .Take(_buckets.Count - _maxBuckets)
            .Select(static pair => pair.Key)
            .ToArray();

        foreach (var key in stale)
        {
            _buckets.TryRemove(key, out _);
        }
    }

    private sealed class Bucket
    {
        private readonly object _gate = new();
        private double _tokens;
        private DateTimeOffset _lastRefill;
        private DateTimeOffset _lastAccess;

        public Bucket(double capacity)
        {
            _tokens = capacity;
            _lastRefill = DateTimeOffset.MinValue;
            _lastAccess = DateTimeOffset.UtcNow;
        }

        public DateTimeOffset LastAccess
        {
            get
            {
                lock (_gate)
                {
                    return _lastAccess;
                }
            }
        }

        public bool TryAcquire(DateTimeOffset now, double capacity, double refillPerSecond, out double available)
        {
            lock (_gate)
            {
                if (_lastRefill == DateTimeOffset.MinValue)
                {
                    _lastRefill = now;
                    _tokens = capacity;
                }
                else if (now > _lastRefill)
                {
                    var elapsed = (now - _lastRefill).TotalSeconds;
                    _tokens = Math.Min(capacity, _tokens + (elapsed * refillPerSecond));
                    _lastRefill = now;
                }

                _lastAccess = now;
                available = _tokens;

                if (_tokens < 1)
                {
                    return false;
                }

                _tokens -= 1;
                available = _tokens;
                return true;
            }
        }
    }
}
