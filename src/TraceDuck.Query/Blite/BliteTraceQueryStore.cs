using System.Diagnostics;
using System.Globalization;
using BLite.Core.Query;
using TraceDuck.Core.Query;
using TraceDuck.Core.Time;
using TraceDuck.Storage.Blite;

namespace TraceDuck.Query.Blite;

/// <summary>
/// BLite 版链路检索。设计文档 §8.4 ~ §8.6、§5.10。
/// <para>
/// 与 SQLite 版同语义：一天一个日文件（<c>traces</c> / <c>spans</c> / <c>logs</c> 三个集合），
/// 跨天合并、排序、分页、游标交给 <see cref="TraceResultMerger"/>，
/// 建树与警告交给 <see cref="TraceDetailAssembler"/>。
/// </para>
/// </summary>
public sealed class BliteTraceQueryStore : ITraceQueryStore
{
    private readonly BliteDayStore _store;
    private readonly QueryLimits _limits;

    public BliteTraceQueryStore(BliteDayStore store, QueryLimits limits)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(limits);

        _store = store;
        _limits = limits;
    }

    /// <inheritdoc />
    public async Task<TraceSearchResult> SearchAsync(
        TimeRange range,
        TraceQueryFilters filters,
        int pageSize,
        string? cursor,
        bool descending,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filters);

        var stopwatch = Stopwatch.StartNew();
        var effectivePageSize = Math.Clamp(pageSize, 1, _limits.TraceMaxPageSize);

        var cursorTime = default(DateTime?);
        var cursorTraceId = default(string);

        if (Cursor.TryDecode(cursor, out var decodedTime, out var decodedId))
        {
            cursorTime = decodedTime;
            cursorTraceId = decodedId;
        }

        var days = ResolveDays(range);

        if (days.Count == 0)
        {
            return new TraceSearchResult
            {
                Items = [],
                DurationMs = stopwatch.ElapsedMilliseconds,
            };
        }

        var warnings = new List<string>();

        // Tag 过滤需要二次扫描 Span；候选集有限，超出就提示缩小范围
        IReadOnlySet<string>? tagCandidateIds = null;

        if (filters.Tag is not null)
        {
            var candidates = await FindTagCandidatesAsync(
                    range,
                    days,
                    filters,
                    cursorTime,
                    cursorTraceId,
                    descending,
                    cancellationToken)
                .ConfigureAwait(false);

            if (candidates.Count == 0)
            {
                return new TraceSearchResult
                {
                    Items = [],
                    ScannedDays = days.Select(static d => d.ToString("yyyyMMdd", CultureInfo.InvariantCulture)).ToArray(),
                    DurationMs = stopwatch.ElapsedMilliseconds,
                };
            }

            tagCandidateIds = candidates;
        }

        var partials = new List<TraceQueryPartial>(days.Count);

        foreach (var day in days)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                partials.Add(await QueryDayAsync(
                        day,
                        range,
                        filters,
                        effectivePageSize + 1,
                        cursorTime,
                        cursorTraceId,
                        descending,
                        tagCandidateIds,
                        cancellationToken)
                    .ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                partials.Add(TraceQueryPartial.Failed(day, ex.Message));
            }
        }

        if (tagCandidateIds is not null)
        {
            warnings.Add($"Tag 过滤扫描了 {tagCandidateIds.Count} 条候选链路。");
        }

        stopwatch.Stop();

        var result = TraceResultMerger.Merge(
            partials,
            effectivePageSize,
            descending,
            totalIsExact: days.Count == 1 && tagCandidateIds is null,
            warnings);

        return new TraceSearchResult
        {
            Items = result.Items,
            Total = result.Total,
            TotalIsExact = result.TotalIsExact,
            HasMore = result.HasMore,
            NextCursor = result.NextCursor,
            ScannedDays = result.ScannedDays,
            DurationMs = stopwatch.ElapsedMilliseconds,
            Warnings = result.Warnings,
        };
    }

    /// <inheritdoc />
    public async Task<TraceDetailResult?> GetDetailAsync(
        string traceId,
        DateTime? from,
        DateTime? to,
        int retentionDays,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(traceId);

        var summary = await LocateSummaryAsync(traceId, from, to, retentionDays, cancellationToken)
            .ConfigureAwait(false);

        if (summary is null)
        {
            return null;
        }

        var start = summary.StartTime;
        var end = summary.EndTime ?? summary.StartTime.AddTicks(Math.Max(1, summary.DurationUs) * 10);

        // Span：向前后各留 5 秒，覆盖时钟偏差
        var spanRange = TimeRange.Create(
            start.AddSeconds(-5),
            end.AddSeconds(5) < start.AddSeconds(-5) ? start.AddSeconds(1) : end.AddSeconds(5),
            _limits.MaxRangeDays);

        var spans = await ReadSpansAsync(traceId, spanRange, cancellationToken).ConfigureAwait(false);

        // 日志：前后各 5 分钟，最多 1000 条
        var logRange = TimeRange.Create(
            start.AddMinutes(-5),
            end.AddMinutes(5) < start.AddMinutes(-5) ? start.AddMinutes(1) : end.AddMinutes(5),
            _limits.MaxRangeDays);

        var logs = await ReadLogsAsync(traceId, logRange, _limits.TraceMaxLogs + 1, cancellationToken)
            .ConfigureAwait(false);

        return TraceDetailAssembler.Assemble(
            traceId,
            summary,
            spans,
            logs,
            _limits.TraceMaxSpans,
            _limits.TraceMaxLogs);
    }

    // ---------------- 列表 ----------------

    private async Task<TraceQueryPartial> QueryDayAsync(
        DateOnly day,
        TimeRange range,
        TraceQueryFilters filters,
        int limit,
        DateTime? cursorTime,
        string? cursorTraceId,
        bool descending,
        IReadOnlySet<string>? tagCandidates,
        CancellationToken cancellationToken)
    {
        using var lease = await _store.TryOpenForReadAsync(day, cancellationToken).ConfigureAwait(false);

        if (lease is null)
        {
            return TraceQueryPartial.Failed(day, "日文件不存在");
        }

        var traces = await lease.Db.Traces.AsQueryable().ToListAsync(cancellationToken).ConfigureAwait(false);
        var fromUs = BliteRowMapper.ToMicros(range.From);
        var toUs = BliteRowMapper.ToMicros(range.To);

        var matched = new List<BliteTraceDoc>(traces.Count);

        foreach (var doc in traces)
        {
            if (MatchesSummary(doc, filters, fromUs, toUs, cursorTime, cursorTraceId, descending, tagCandidates))
            {
                matched.Add(doc);
            }
        }

        matched.Sort(descending
            ? static (left, right) => CompareRows(right, left)
            : static (left, right) => CompareRows(left, right));

        var rows = new List<TraceSummaryRow>(Math.Min(limit, matched.Count));

        foreach (var doc in matched.Take(limit))
        {
            rows.Add(BliteRowMapper.ToTraceSummaryRow(doc));
        }

        return new TraceQueryPartial { Day = day, Items = rows };
    }

    /// <summary>
    /// Tag 过滤：先取候选 trace，再二次扫描 Span 匹配属性。设计文档 §8.4。
    /// </summary>
    private async Task<IReadOnlySet<string>> FindTagCandidatesAsync(
        TimeRange range,
        IReadOnlyList<DateOnly> days,
        TraceQueryFilters filters,
        DateTime? cursorTime,
        string? cursorTraceId,
        bool descending,
        CancellationToken cancellationToken)
    {
        var candidates = new HashSet<string>(StringComparer.Ordinal);

        // 第一步：在汇总集合里取候选（不含 Tag）
        var plainFilters = new TraceQueryFilters
        {
            RootService = filters.RootService,
            RootOperation = filters.RootOperation,
            MinDurationUs = filters.MinDurationUs,
            OnlyError = filters.OnlyError,
        };

        var fromUs = BliteRowMapper.ToMicros(range.From);
        var toUs = BliteRowMapper.ToMicros(range.To);

        foreach (var day in days)
        {
            if (candidates.Count >= _limits.TraceTagCandidateLimit)
            {
                break;
            }

            using var lease = await _store.TryOpenForReadAsync(day, cancellationToken).ConfigureAwait(false);

            if (lease is null)
            {
                continue;
            }

            var traces = await lease.Db.Traces.AsQueryable().ToListAsync(cancellationToken).ConfigureAwait(false);
            var matched = new List<BliteTraceDoc>();

            foreach (var doc in traces)
            {
                if (MatchesSummary(doc, plainFilters, fromUs, toUs, cursorTime, cursorTraceId, descending, null))
                {
                    matched.Add(doc);
                }
            }

            matched.Sort(descending
                ? static (left, right) => CompareRows(right, left)
                : static (left, right) => CompareRows(left, right));

            foreach (var doc in matched)
            {
                candidates.Add(doc.Id);

                if (candidates.Count >= _limits.TraceTagCandidateLimit)
                {
                    break;
                }
            }
        }

        if (candidates.Count == 0 || filters.Tag is null)
        {
            return candidates;
        }

        // 第二步：在 Span 集合里按属性过滤候选
        var tag = filters.Tag;

        if (!AttributeKeys.IsValid(tag.Key))
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        var expected = tag.Value ?? string.Empty;
        var matchedTraces = new HashSet<string>(StringComparer.Ordinal);

        foreach (var day in days)
        {
            cancellationToken.ThrowIfCancellationRequested();

            using var lease = await _store.TryOpenForReadAsync(day, cancellationToken).ConfigureAwait(false);

            if (lease is null)
            {
                continue;
            }

            await foreach (var span in lease.Db.Spans.FindAllAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!candidates.Contains(span.TraceId))
                {
                    continue;
                }

                var map = AttributeJson.Parse(span.Attributes);

                if (map is not null
                    && map.TryGetValue(tag.Key, out var value)
                    && string.Equals(value, expected, StringComparison.Ordinal))
                {
                    matchedTraces.Add(span.TraceId);
                }
            }
        }

        return matchedTraces;
    }

    // ---------------- 详情 ----------------

    private async Task<TraceSummaryRow?> LocateSummaryAsync(
        string traceId,
        DateTime? from,
        DateTime? to,
        int retentionDays,
        CancellationToken cancellationToken)
    {
        var days = new List<DateOnly>();

        if (from is not null && to is not null && from < to)
        {
            var daysHint = TimeRange.Create(from.Value, to.Value, Math.Max(1, retentionDays));
            days.AddRange(daysHint.Days());
        }
        else
        {
            // 没给范围：在保留期内倒序逐天点查，找到即停
            var today = Partitions.DayOf(DateTime.UtcNow);

            for (var offset = 0; offset < Math.Max(1, retentionDays); offset++)
            {
                days.Add(today.AddDays(-offset));
            }
        }

        TraceSummaryRow? best = null;

        foreach (var day in days)
        {
            cancellationToken.ThrowIfCancellationRequested();

            using var lease = await _store.TryOpenForReadAsync(day, cancellationToken).ConfigureAwait(false);

            if (lease is null)
            {
                continue;
            }

            var doc = await lease.Db.Traces.FindByIdAsync(traceId, cancellationToken).ConfigureAwait(false);

            if (doc is null)
            {
                continue;
            }

            var row = BliteRowMapper.ToTraceSummaryRow(doc);
            best = best is null ? row : TraceResultMerger.MergeSummary(best, row);

            // 提示模式下把所有命中的天合并；兜底模式找到一条即停
            if (from is null)
            {
                return best;
            }
        }

        return best;
    }

    private async Task<List<TraceSpanRow>> ReadSpansAsync(
        string traceId,
        TimeRange range,
        CancellationToken cancellationToken)
    {
        var rows = new List<TraceSpanRow>();
        var seen = new HashSet<(string, string)>();

        foreach (var day in ResolveDays(range))
        {
            cancellationToken.ThrowIfCancellationRequested();

            using var lease = await _store.TryOpenForReadAsync(day, cancellationToken).ConfigureAwait(false);

            if (lease is null)
            {
                continue;
            }

            var spans = await lease.Db.Spans
                .AsQueryable()
                .Where(s => s.TraceId == traceId)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            foreach (var doc in spans)
            {
                if (!seen.Add((doc.TraceId, doc.SpanId)))
                {
                    continue;
                }

                rows.Add(BliteRowMapper.ToTraceSpanRow(doc));
            }
        }

        return rows;
    }

    private async Task<List<LogListRow>> ReadLogsAsync(
        string traceId,
        TimeRange range,
        int limit,
        CancellationToken cancellationToken)
    {
        var rows = new List<LogListRow>();

        foreach (var day in ResolveDays(range))
        {
            cancellationToken.ThrowIfCancellationRequested();

            using var lease = await _store.TryOpenForReadAsync(day, cancellationToken).ConfigureAwait(false);

            if (lease is null)
            {
                continue;
            }

            var logs = await lease.Db.Logs
                .AsQueryable()
                .Where(l => l.TraceId == traceId)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            logs.Sort(static (left, right) => left.TsUs.CompareTo(right.TsUs));

            foreach (var doc in logs.Take(limit))
            {
                rows.Add(BliteRowMapper.ToLogListRow(doc));
            }

            if (rows.Count >= limit)
            {
                break;
            }
        }

        return rows;
    }

    // ---------------- 辅助 ----------------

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

    private static bool MatchesSummary(
        BliteTraceDoc doc,
        TraceQueryFilters filters,
        long fromUs,
        long toUs,
        DateTime? cursorTime,
        string? cursorTraceId,
        bool descending,
        IReadOnlySet<string>? tagCandidates)
    {
        // 链路可能跨越窗口边界：用 end_us 兜底
        if (!(doc.StartUs < toUs && (doc.EndUs is null || doc.EndUs >= fromUs)))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(filters.RootService)
            && !string.Equals(doc.RootService, filters.RootService, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(filters.RootOperation)
            && !string.Equals(doc.RootOperation, filters.RootOperation, StringComparison.Ordinal))
        {
            return false;
        }

        if (filters.MinDurationUs is > 0 && doc.DurationUs < filters.MinDurationUs.Value)
        {
            return false;
        }

        if (filters.OnlyError && !doc.HasError)
        {
            return false;
        }

        if (tagCandidates is not null && !tagCandidates.Contains(doc.Id))
        {
            return false;
        }

        if (cursorTime is not null && !string.IsNullOrWhiteSpace(cursorTraceId))
        {
            var cursorUs = BliteRowMapper.ToMicros(cursorTime.Value);
            var byTime = doc.StartUs.CompareTo(cursorUs);

            if (byTime == 0)
            {
                var byId = string.CompareOrdinal(doc.Id, cursorTraceId);
                return descending ? byId < 0 : byId > 0;
            }

            return descending ? byTime < 0 : byTime > 0;
        }

        return true;
    }

    private static int CompareRows(BliteTraceDoc left, BliteTraceDoc right)
    {
        var byTime = left.StartUs.CompareTo(right.StartUs);
        return byTime != 0 ? byTime : string.CompareOrdinal(left.Id, right.Id);
    }
}
