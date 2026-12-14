using System.Diagnostics;
using System.Globalization;
using BLite.Core.Query;
using TraceDuck.Core.Query;
using TraceDuck.Core.Time;
using TraceDuck.Storage.Blite;

namespace TraceDuck.Query.Blite;

/// <summary>
/// BLite 版日志检索。设计文档 §8.3、§9.3、§9.4、§5.10。
/// <para>
/// BLite 是文档型 BSON 引擎、没有 SQL：按时间范围把当天的候选文档取回后，
/// 在内存里完成过滤、排序、分页与聚合。语义与 SQLite / DuckDB 版一致
/// （跨天归并、直方图补空桶、facet 合并仍交给 <see cref="LogResultMerger"/>），
/// 代价是宽时间窗、大数据量时的性能明显低于前两者——选型结论见 §5.10。
/// </para>
/// </summary>
public sealed class BliteLogQueryStore : ILogQueryStore
{
    private const int PreviewLength = 2048;

    private readonly BliteDayStore _store;
    private readonly QueryLimits _limits;

    public BliteLogQueryStore(BliteDayStore store, QueryLimits limits)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(limits);

        _store = store;
        _limits = limits;
    }

    /// <inheritdoc />
    public async Task<LogSearchResult> SearchAsync(
        TimeRange range,
        LogQueryFilters filters,
        int pageSize,
        string? cursor,
        bool descending,
        int bucketCount,
        IReadOnlyList<string> facetDimensions,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filters);
        ArgumentNullException.ThrowIfNull(facetDimensions);

        var stopwatch = Stopwatch.StartNew();
        var effectivePageSize = Math.Clamp(pageSize, 1, _limits.MaxPageSize);

        var cursorTimestamp = default(DateTime?);
        var cursorLogId = default(Guid?);

        if (Cursor.TryDecode(cursor, out var cursorTime, out var cursorId)
            && Guid.TryParse(cursorId, out var parsedId))
        {
            cursorTimestamp = cursorTime;
            cursorLogId = parsedId;
        }

        var isFirstPage = cursorTimestamp is null;
        var days = ResolveDays(range);

        if (days.Count == 0)
        {
            return new LogSearchResult
            {
                Items = [],
                Total = 0,
                DurationMs = stopwatch.ElapsedMilliseconds,
            };
        }

        // 第一页才统计总数、直方图与 facet：翻页时重复扫全量没有意义
        var needTotal = isFirstPage;
        var needHistogram = isFirstPage && bucketCount > 0;
        var needFacets = isFirstPage && facetDimensions.Count > 0;
        var bucketMicroseconds = needHistogram ? LogResultMerger.ChooseBucketMicroseconds(range, bucketCount) : 0;

        var partials = new List<LogQueryPartial>(days.Count);

        foreach (var day in days)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                partials.Add(await QueryDayAsync(
                        day,
                        range,
                        filters,
                        effectivePageSize,
                        cursorTimestamp,
                        cursorLogId,
                        descending,
                        needTotal,
                        needHistogram,
                        bucketMicroseconds,
                        needFacets,
                        facetDimensions,
                        cancellationToken)
                    .ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                partials.Add(LogQueryPartial.Failed(day, ex.Message));
            }
        }

        stopwatch.Stop();

        return LogResultMerger.Merge(
            partials,
            range,
            effectivePageSize,
            descending,
            bucketMicroseconds,
            needFacets ? facetDimensions : [],
            days.Count,
            stopwatch.ElapsedMilliseconds);
    }

    /// <inheritdoc />
    public async Task<LogDetailRow?> GetDetailAsync(
        Guid logId,
        DateTime timestamp,
        CancellationToken cancellationToken)
    {
        var day = Partitions.DayOf(timestamp);

        using var lease = await _store.TryOpenForReadAsync(day, cancellationToken).ConfigureAwait(false);

        if (lease is null)
        {
            return null;
        }

        var doc = await lease.Db.Logs.FindByIdAsync(logId.ToString("D", CultureInfo.InvariantCulture), cancellationToken)
            .ConfigureAwait(false);

        return doc is null ? null : BliteRowMapper.ToLogDetailRow(doc);
    }

    // ---------------- 单日查询 ----------------

    private async Task<LogQueryPartial> QueryDayAsync(
        DateOnly day,
        TimeRange range,
        LogQueryFilters filters,
        int pageSize,
        DateTime? cursorTimestamp,
        Guid? cursorLogId,
        bool descending,
        bool needTotal,
        bool needHistogram,
        long bucketMicroseconds,
        bool needFacets,
        IReadOnlyList<string> facetDimensions,
        CancellationToken cancellationToken)
    {
        // 与 SQLite 版一致：非法属性键在取数前就拒绝（异常由 SearchAsync 捕获成该天的警告）
        ValidateAttributeKeys(filters);

        using var lease = await _store.TryOpenForReadAsync(day, cancellationToken).ConfigureAwait(false);

        if (lease is null)
        {
            return LogQueryPartial.Failed(day, "日文件不存在");
        }

        var db = lease.Db;
        var fromUs = BliteRowMapper.ToMicros(range.From);
        var toUs = BliteRowMapper.ToMicros(range.To);

        // 先用时间范围把候选文档取回来，其余过滤在内存里做
        var docs = await db.Logs
            .AsQueryable()
            .Where(l => l.TsUs >= fromUs && l.TsUs < toUs)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (docs.Count == 0)
        {
            return new LogQueryPartial { Day = day };
        }

        var filtered = new List<BliteLogDoc>(docs.Count);

        foreach (var doc in docs)
        {
            if (Matches(doc, filters))
            {
                filtered.Add(doc);
            }
        }

        // 列表：过游标、排序、多取一条判断 hasMore
        var pageCandidates = new List<BliteLogDoc>(filtered.Count);

        foreach (var doc in filtered)
        {
            if (MatchesCursor(doc, cursorTimestamp, cursorLogId, descending))
            {
                pageCandidates.Add(doc);
            }
        }

        pageCandidates.Sort(descending
            ? static (left, right) => CompareRows(right, left)
            : static (left, right) => CompareRows(left, right));

        var items = new List<LogListRow>(Math.Min(pageSize + 1, pageCandidates.Count));

        foreach (var doc in pageCandidates.Take(pageSize + 1))
        {
            items.Add(BliteRowMapper.ToLogListRow(doc));
        }

        long total = needTotal ? filtered.Count : 0;

        IReadOnlyList<HistogramCount> histogram = [];

        if (needHistogram)
        {
            var counts = new SortedDictionary<long, (long Total, long Errors)>();

            foreach (var doc in filtered)
            {
                var bucket = doc.TsUs / bucketMicroseconds;
                var current = counts.TryGetValue(bucket, out var existing) ? existing : (0L, 0L);
                var isError = doc.Level is "Error" or "Fatal";

                counts[bucket] = (current.Item1 + 1, current.Item2 + (isError ? 1 : 0));
            }

            histogram = counts
                .Select(static pair => new HistogramCount(pair.Key, pair.Value.Total, pair.Value.Errors))
                .ToList();
        }

        var facets = new Dictionary<string, IReadOnlyList<FacetValue>>(StringComparer.Ordinal);

        if (needFacets)
        {
            foreach (var dimension in facetDimensions)
            {
                if (dimension is not ("service" or "level"))
                {
                    continue;
                }

                // facet 计数排除该维度自身的筛选：这样"切到某个值会有多少条"才准确
                var facetFilters = filters.WithoutFacetDimension(dimension);
                var counts = new Dictionary<string, long>(StringComparer.Ordinal);

                foreach (var doc in docs)
                {
                    if (!Matches(doc, facetFilters))
                    {
                        continue;
                    }

                    var value = dimension == "service" ? doc.ServiceName : doc.Level;
                    var key = value ?? string.Empty;

                    counts[key] = counts.TryGetValue(key, out var current) ? current + 1 : 1;
                }

                facets[dimension] = counts
                    .OrderByDescending(static pair => pair.Value)
                    .ThenBy(static pair => pair.Key, StringComparer.Ordinal)
                    .Take(_limits.MaxFacetValues)
                    .Select(static pair => new FacetValue(pair.Key, pair.Value))
                    .ToList();
            }
        }

        return new LogQueryPartial
        {
            Day = day,
            Items = items,
            Total = total,
            Histogram = histogram,
            Facets = facets,
        };
    }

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

    // ---------------- 过滤 / 排序 ----------------

    private static void ValidateAttributeKeys(LogQueryFilters filters)
    {
        foreach (var attribute in filters.Attributes)
        {
            if (!AttributeKeys.IsValid(attribute.Key))
            {
                throw new ArgumentException($"属性键不合法：{attribute.Key}", nameof(attribute));
            }
        }
    }

    private static bool Matches(BliteLogDoc doc, LogQueryFilters filters)
    {
        if (filters.Services.Count > 0 && !ContainsOrdinal(filters.Services, doc.ServiceName))
        {
            return false;
        }

        if (filters.Levels.Count > 0 && !ContainsOrdinal(filters.Levels, doc.Level))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(filters.TraceId)
            && !string.Equals(doc.TraceId, filters.TraceId, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(filters.SpanId)
            && !string.Equals(doc.SpanId, filters.SpanId, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(filters.Keyword))
        {
            var keyword = filters.Keyword;
            var hit = (doc.Message is not null && doc.Message.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                      || (doc.Exception is not null && doc.Exception.Contains(keyword, StringComparison.OrdinalIgnoreCase));

            if (!hit)
            {
                return false;
            }
        }

        if (filters.Attributes.Count > 0)
        {
            var map = AttributeJson.Parse(doc.Attributes);

            foreach (var attribute in filters.Attributes)
            {
                if (!MatchesAttribute(map, attribute))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool MatchesAttribute(IReadOnlyDictionary<string, string>? map, AttributeFilter filter)
    {
        var expected = filter.Value ?? string.Empty;

        switch (filter.Operator)
        {
            case AttributeOperator.Exists:
                return map is not null && map.ContainsKey(filter.Key);

            case AttributeOperator.Eq:
                return map is not null
                       && map.TryGetValue(filter.Key, out var eq)
                       && string.Equals(eq, expected, StringComparison.Ordinal);

            case AttributeOperator.Neq:
                return map is null
                       || !map.TryGetValue(filter.Key, out var neq)
                       || !string.Equals(neq, expected, StringComparison.Ordinal);

            case AttributeOperator.Contains:
                return map is not null
                       && map.TryGetValue(filter.Key, out var contains)
                       && contains.Contains(expected, StringComparison.OrdinalIgnoreCase);

            default:
                throw new ArgumentOutOfRangeException(nameof(filter), filter.Operator, "未知的属性操作符。");
        }
    }

    private static bool ContainsOrdinal(IReadOnlyList<string> values, string value)
    {
        for (var i = 0; i < values.Count; i++)
        {
            if (string.Equals(values[i], value, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesCursor(BliteLogDoc doc, DateTime? cursorTimestamp, Guid? cursorLogId, bool descending)
    {
        if (cursorTimestamp is null || cursorLogId is null)
        {
            return true;
        }

        var cursorUs = BliteRowMapper.ToMicros(cursorTimestamp.Value);

        if (doc.TsUs != cursorUs)
        {
            return descending ? doc.TsUs < cursorUs : doc.TsUs > cursorUs;
        }

        var compare = string.CompareOrdinal(doc.Id, cursorLogId.Value.ToString("D", CultureInfo.InvariantCulture));
        return descending ? compare < 0 : compare > 0;
    }

    private static int CompareRows(BliteLogDoc left, BliteLogDoc right)
    {
        var byTime = left.TsUs.CompareTo(right.TsUs);
        return byTime != 0 ? byTime : string.CompareOrdinal(left.Id, right.Id);
    }
}
