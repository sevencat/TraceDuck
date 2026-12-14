using System.Diagnostics;
using System.Globalization;
using BLite.Core.Query;
using TraceDuck.Core.Query;
using TraceDuck.Core.Time;
using TraceDuck.Storage.Blite;

namespace TraceDuck.Query.Blite;

/// <summary>
/// BLite 版元数据聚合：服务名、环境、操作名。设计文档 §9.7、§5.10。
/// <para>
/// 数据来源：日志与 Span 集合都参与（只上报 Traces 的服务也要能出现在服务下拉里）。
/// 结果按 10 秒缓存，键为"时间窗 + 选项"，避免前端反复拉同一份列表。
/// </para>
/// </summary>
public sealed class BliteMetadataQueryStore : IMetadataQueryStore
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(10);

    private readonly BliteDayStore _store;
    private readonly TimeProvider _timeProvider;
    private readonly object _cacheGate = new();
    private readonly Dictionary<string, CacheEntry> _cache = new(StringComparer.Ordinal);

    public BliteMetadataQueryStore(BliteDayStore store, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(store);

        _store = store;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public async Task<MetadataResult> QueryAsync(
        TimeRange range,
        bool withOperations,
        string? service,
        int limit,
        CancellationToken cancellationToken)
    {
        var cacheKey = string.Create(
            CultureInfo.InvariantCulture,
            $"{range.From.Ticks}|{range.To.Ticks}|{withOperations}|{service}|{limit}");

        if (TryGetCached(cacheKey, out var cached))
        {
            return cached!;
        }

        var stopwatch = Stopwatch.StartNew();
        var days = ResolveDays(range);

        var services = new Dictionary<string, long>(StringComparer.Ordinal);
        var environments = new Dictionary<string, long>(StringComparer.Ordinal);
        var operations = new Dictionary<string, long>(StringComparer.Ordinal);
        var warnings = new List<string>();

        var fromUs = BliteRowMapper.ToMicros(range.From);
        var toUs = BliteRowMapper.ToMicros(range.To);

        foreach (var day in days)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                using var lease = await _store.TryOpenForReadAsync(day, cancellationToken).ConfigureAwait(false);

                if (lease is null)
                {
                    continue;
                }

                var db = lease.Db;

                // 日志侧：服务名 + 环境（环境只有日志带）
                var logs = await db.Logs
                    .AsQueryable()
                    .Where(l => l.TsUs >= fromUs && l.TsUs < toUs)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);

                foreach (var log in logs)
                {
                    if (string.IsNullOrWhiteSpace(log.ServiceName))
                    {
                        continue;
                    }

                    Add(services, log.ServiceName, 1);

                    if (!string.IsNullOrWhiteSpace(log.Environment))
                    {
                        Add(environments, log.Environment, 1);
                    }
                }

                // Span 侧：服务名（只上报 Traces 的服务也要出现）与操作名
                var spans = await db.Spans
                    .AsQueryable()
                    .Where(s => s.StartUs >= fromUs && s.StartUs < toUs)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);

                foreach (var span in spans)
                {
                    if (string.IsNullOrWhiteSpace(span.ServiceName))
                    {
                        continue;
                    }

                    Add(services, span.ServiceName, 1);

                    if (!withOperations || string.IsNullOrWhiteSpace(span.OperationName))
                    {
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(service)
                        && !string.Equals(span.ServiceName, service, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    Add(operations, span.OperationName, 1);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                warnings.Add($"{day:yyyyMMdd}：{ex.Message}");
            }
        }

        stopwatch.Stop();

        var result = new MetadataResult
        {
            Services = Top(services, limit),
            Environments = Top(environments, limit),
            Operations = Top(operations, limit),
            ScannedDays = days.Select(static d => d.ToString("yyyyMMdd", CultureInfo.InvariantCulture)).ToArray(),
            DurationMs = stopwatch.ElapsedMilliseconds,
            Warnings = warnings,
        };

        Store(cacheKey, result);
        return result;
    }

    /// <summary>清空缓存。</summary>
    public void Invalidate()
    {
        lock (_cacheGate)
        {
            _cache.Clear();
        }
    }

    // ---------------- 内部 ----------------

    private IReadOnlyList<DateOnly> ResolveDays(TimeRange range)
    {
        var existing = _store.ListDays();
        var days = new List<DateOnly>(existing.Count);

        foreach (var day in range.Days())
        {
            if (existing.Contains(day))
            {
                days.Add(day);
            }
        }

        return days;
    }

    private static void Add(Dictionary<string, long> map, string key, long value) =>
        map[key] = map.TryGetValue(key, out var current) ? current + value : value;

    private static IReadOnlyList<MetadataValue> Top(Dictionary<string, long> values, int limit) =>
        values
            .OrderByDescending(static pair => pair.Value)
            .ThenBy(static pair => pair.Key, StringComparer.Ordinal)
            .Take(Math.Max(1, limit))
            .Select(static pair => new MetadataValue(pair.Key, pair.Value))
            .ToArray();

    private bool TryGetCached(string key, out MetadataResult? result)
    {
        lock (_cacheGate)
        {
            if (_cache.TryGetValue(key, out var entry) && entry.ExpiresAt > _timeProvider.GetUtcNow())
            {
                result = entry.Result;
                return true;
            }

            _cache.Remove(key);
        }

        result = null;
        return false;
    }

    private void Store(string key, MetadataResult result)
    {
        lock (_cacheGate)
        {
            // 缓存项很少（时间窗有限），超过 64 条时整体清空即可
            if (_cache.Count > 64)
            {
                _cache.Clear();
            }

            _cache[key] = new CacheEntry(result, _timeProvider.GetUtcNow().Add(CacheTtl));
        }
    }

    private sealed record CacheEntry(MetadataResult Result, DateTimeOffset ExpiresAt);
}
