using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using DuckDB.NET.Data;
using TraceDuck.Core.Query;
using TraceDuck.Core.Time;
using TraceDuck.Query.Sql;

namespace TraceDuck.Query;

/// <summary>
/// 链路查询：列表、详情、建树、关联日志。设计文档 §8.4、§8.5。
/// <para>
/// 与日志的关键差别：列表只查 <c>traces</c> 汇总表（每天一张），不扫 Span 明细；
/// 详情先按主键定位再加时间窗读 Span/Log 分区。
/// </para>
/// </summary>
public sealed class TraceQueryService : ITraceQueryStore
{
    private const int MaxParallelDays = 4;

    private static readonly JsonDocumentOptions JsonOptions = new() { MaxDepth = 8 };

    private readonly QueryRouter _router;
    private readonly QueryLimits _limits;

    public TraceQueryService(QueryRouter router, QueryLimits limits)
    {
        ArgumentNullException.ThrowIfNull(router);
        ArgumentNullException.ThrowIfNull(limits);

        _router = router;
        _limits = limits;
    }

    // ---------------- 列表 ----------------

    /// <summary>
    /// 检索链路列表。
    /// </summary>
    /// <param name="range">时间窗。</param>
    /// <param name="filters">过滤器。</param>
    /// <param name="pageSize">每页条数。</param>
    /// <param name="cursor">游标。</param>
    /// <param name="descending">是否按开始时间倒序。</param>
    /// <param name="cancellationToken">取消标记。</param>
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

        if (Core.Query.Cursor.TryDecode(cursor, out var decodedTime, out var decodedId))
        {
            cursorTime = decodedTime;
            cursorTraceId = decodedId;
        }

        var targets = _router.Resolve(range);

        if (targets.Count == 0)
        {
            return new TraceSearchResult
            {
                Items = [],
                DurationMs = stopwatch.ElapsedMilliseconds,
            };
        }

        // Tag 过滤需要二次扫描 Span；候选集有限，超出就提示缩小范围
        var tagCandidateIds = (IReadOnlySet<string>?)null;
        var warnings = new List<string>();

        if (filters.Tag is not null)
        {
            var candidates = await FindTagCandidatesAsync(
                    range,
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
                    ScannedDays = targets.Select(static t => t.Day.ToString("yyyyMMdd", CultureInfo.InvariantCulture)).ToArray(),
                    DurationMs = stopwatch.ElapsedMilliseconds,
                };
            }

            tagCandidateIds = candidates;
        }

        using var gate = new SemaphoreSlim(MaxParallelDays);
        var partials = new TraceQueryPartial[targets.Count];
        var tasks = new List<Task>(targets.Count);

        for (var i = 0; i < targets.Count; i++)
        {
            var index = i;
            var target = targets[index];

            tasks.Add(Task.Run(async () =>
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);

                try
                {
                    partials[index] = await QueryDayAsync(
                            target,
                            range,
                            filters,
                            effectivePageSize + 1,
                            cursorTime,
                            cursorTraceId,
                            descending,
                            tagCandidateIds,
                            cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    partials[index] = TraceQueryPartial.Failed(target.Day, ex.Message);
                }
                finally
                {
                    gate.Release();
                }
            }, cancellationToken));
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);

        if (tagCandidateIds is not null)
        {
            warnings.Add($"Tag 过滤扫描了 {tagCandidateIds.Count} 条候选链路。");
        }

        stopwatch.Stop();

        var result = TraceResultMerger.Merge(
            partials,
            effectivePageSize,
            descending,
            totalIsExact: targets.Count == 1 && tagCandidateIds is null,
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

    private async Task<TraceQueryPartial> QueryDayAsync(
        QueryTarget target,
        TimeRange range,
        TraceQueryFilters filters,
        int limit,
        DateTime? cursorTime,
        string? cursorTraceId,
        bool descending,
        IReadOnlySet<string>? tagCandidates,
        CancellationToken cancellationToken)
    {
        var handle = await _router.OpenAsync(target, cancellationToken).ConfigureAwait(false);

        if (handle is null)
        {
            return TraceQueryPartial.Failed(target.Day, "日文件不存在");
        }

        var connection = handle.Acquire();

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            var args = new List<object?>();
            var where = TraceSqlBuilder.BuildWhere(filters, range.From, range.To, args, cursorTime, cursorTraceId, descending);

            if (tagCandidates is not null)
            {
                // 候选集在服务层做过一次过滤；SQL 里再收一次，避免多读
                var placeholders = string.Join(", ", Enumerable.Repeat("?", tagCandidates.Count));
                where += $"\n  AND trace_id IN ({placeholders})";
                args.AddRange(tagCandidates.Cast<object?>());
            }

            using var command = connection.CreateCommand();
            command.CommandText = TraceSqlBuilder.BuildListQuery(where, descending);

            foreach (var arg in args)
            {
                AddParameter(command, arg);
            }

            AddParameter(command, limit);

            using var reader = command.ExecuteReader();
            var rows = new List<TraceSummaryRow>();

            while (reader.Read())
            {
                rows.Add(new TraceSummaryRow(
                    reader.GetString(0),
                    reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    AsUtc(reader.GetDateTime(3)),
                    reader.IsDBNull(4) ? null : AsUtc(reader.GetDateTime(4)),
                    reader.IsDBNull(5) ? 0 : Convert.ToInt64(reader.GetValue(5), CultureInfo.InvariantCulture),
                    Convert.ToInt64(reader.GetValue(6), CultureInfo.InvariantCulture),
                    Convert.ToInt64(reader.GetValue(7), CultureInfo.InvariantCulture),
                    !reader.IsDBNull(8) && reader.GetBoolean(8),
                    !reader.IsDBNull(9) && reader.GetBoolean(9)));
            }

            return new TraceQueryPartial { Day = target.Day, Items = rows };
        }
        finally
        {
            handle.Release(connection);
        }
    }

    /// <summary>
    /// Tag 过滤：先取候选 trace，再二次扫描 Span 匹配属性。设计文档 §8.4。
    /// </summary>
    private async Task<IReadOnlySet<string>> FindTagCandidatesAsync(
        TimeRange range,
        TraceQueryFilters filters,
        DateTime? cursorTime,
        string? cursorTraceId,
        bool descending,
        CancellationToken cancellationToken)
    {
        var candidates = new HashSet<string>(StringComparer.Ordinal);
        var targets = _router.Resolve(range);

        // 第一步：在汇总表里取候选（不含 Tag）
        var plainFilters = new TraceQueryFilters
        {
            RootService = filters.RootService,
            RootOperation = filters.RootOperation,
            MinDurationUs = filters.MinDurationUs,
            OnlyError = filters.OnlyError,
        };

        foreach (var target in targets)
        {
            var handle = await _router.OpenAsync(target, cancellationToken).ConfigureAwait(false);

            if (handle is null)
            {
                continue;
            }

            var connection = handle.Acquire();

            try
            {
                var args = new List<object?>();
                var where = TraceSqlBuilder.BuildWhere(
                    plainFilters,
                    range.From,
                    range.To,
                    args,
                    cursorTime,
                    cursorTraceId,
                    descending);

                using var command = connection.CreateCommand();
                command.CommandText = TraceSqlBuilder.BuildListQuery(where, descending);

                foreach (var arg in args)
                {
                    AddParameter(command, arg);
                }

                AddParameter(command, _limits.TraceTagCandidateLimit);

                using var reader = command.ExecuteReader();

                while (reader.Read())
                {
                    candidates.Add(reader.GetString(0));

                    if (candidates.Count >= _limits.TraceTagCandidateLimit)
                    {
                        break;
                    }
                }
            }
            finally
            {
                handle.Release(connection);
            }

            if (candidates.Count >= _limits.TraceTagCandidateLimit)
            {
                break;
            }
        }

        if (candidates.Count == 0 || filters.Tag is null)
        {
            return candidates;
        }

        // 第二步：在 Span 分区里按属性过滤候选
        var tag = filters.Tag;

        if (!LogSqlBuilder.AttributeKeyPattern().IsMatch(tag.Key))
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        var path = $"$.\"{tag.Key}\"";
        var matched = new HashSet<string>(StringComparer.Ordinal);
        var candidateList = candidates.ToList();

        // 覆盖 trace 可能跨天的时间窗：从范围起点到终点都扫（候选本身已在范围内）
        foreach (var target in targets)
        {
            var handle = await _router.OpenAsync(target, cancellationToken).ConfigureAwait(false);

            if (handle is null)
            {
                continue;
            }

            var connection = handle.Acquire();

            try
            {
                using var command = connection.CreateCommand();
                command.CommandText = TraceSqlBuilder.BuildTagMatchQuery(target.PartitionIndexes, path, candidateList.Count);

                // 每个分区子查询都有 N 个 IN 占位符 + 1 个属性值占位符，必须按分区补齐
                for (var i = 0; i < target.PartitionIndexes.Count; i++)
                {
                    foreach (var candidate in candidateList)
                    {
                        AddParameter(command, candidate);
                    }

                    AddParameter(command, tag.Value ?? string.Empty);
                }

                using var reader = command.ExecuteReader();

                while (reader.Read())
                {
                    matched.Add(reader.GetString(0));
                }
            }
            finally
            {
                handle.Release(connection);
            }
        }

        return matched;
    }

    // ---------------- 详情 ----------------

    /// <summary>
    /// 读取链路详情：定位汇总 → 读 Span → 建树 → 读关联日志。
    /// </summary>
    /// <param name="traceId">链路 ID。</param>
    /// <param name="from">可选的加速提示起点。</param>
    /// <param name="to">可选的加速提示终点。</param>
    /// <param name="retentionDays">保留期（用于兜底扫描）。</param>
    /// <param name="cancellationToken">取消标记。</param>
    /// <returns>找不到返回 <see langword="null"/>。</returns>
    public async Task<TraceDetailResult?> GetDetailAsync(
        string traceId,
        DateTime? from,
        DateTime? to,
        int retentionDays,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(traceId);

        var summary = await LocateSummaryAsync(traceId, from, to, retentionDays, cancellationToken).ConfigureAwait(false);

        if (summary is null)
        {
            return null;
        }

        var start = summary.StartTime;
        var end = summary.EndTime ?? summary.StartTime.AddMicroseconds(Math.Max(1, summary.DurationUs));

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

    /// <summary>
    /// 定位汇总行：先按提示时间窗点查，仍未找到则在保留期内逐天点查。
    /// </summary>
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

            var handle = await _router.OpenAsync(new QueryTarget(day, []), cancellationToken).ConfigureAwait(false);

            if (handle is null)
            {
                continue;
            }

            var connection = handle.Acquire();

            try
            {
                using var command = connection.CreateCommand();
                command.CommandText = TraceSqlBuilder.SelectSummaryByTraceIdSql;
                AddParameter(command, traceId);

                using var reader = command.ExecuteReader();

                if (!reader.Read())
                {
                    continue;
                }

                var row = new TraceSummaryRow(
                    reader.GetString(0),
                    reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    AsUtc(reader.GetDateTime(3)),
                    reader.IsDBNull(4) ? null : AsUtc(reader.GetDateTime(4)),
                    reader.IsDBNull(5) ? 0 : Convert.ToInt64(reader.GetValue(5), CultureInfo.InvariantCulture),
                    Convert.ToInt64(reader.GetValue(6), CultureInfo.InvariantCulture),
                    Convert.ToInt64(reader.GetValue(7), CultureInfo.InvariantCulture),
                    !reader.IsDBNull(8) && reader.GetBoolean(8),
                    !reader.IsDBNull(9) && reader.GetBoolean(9));

                best = best is null ? row : TraceResultMerger.MergeSummary(best, row);

                // 提示模式下把所有命中的天合并；兜底模式找到一条即停
                if (from is null)
                {
                    return best;
                }
            }
            finally
            {
                handle.Release(connection);
            }
        }

        return best;
    }

    private async Task<List<TraceSpanRow>> ReadSpansAsync(
        string traceId,
        TimeRange range,
        CancellationToken cancellationToken)
    {
        var targets = _router.Resolve(range);
        var rows = new List<TraceSpanRow>();
        var seen = new HashSet<(string, string)>();

        foreach (var target in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var handle = await _router.OpenAsync(target, cancellationToken).ConfigureAwait(false);

            if (handle is null)
            {
                continue;
            }

            var connection = handle.Acquire();

            try
            {
                var union = TraceSqlBuilder.BuildSpanUnion(target.PartitionIndexes);

                if (union.Length == 0)
                {
                    continue;
                }

                using var command = connection.CreateCommand();
                command.CommandText = union;

                // 每个分区子查询各有一个 trace_id 参数
                for (var i = 0; i < target.PartitionIndexes.Count; i++)
                {
                    AddParameter(command, traceId);
                }

                using var reader = command.ExecuteReader();

                while (reader.Read())
                {
                    var spanId = reader.GetString(1);

                    if (!seen.Add((reader.GetString(0), spanId)))
                    {
                        continue;
                    }

                    rows.Add(new TraceSpanRow(
                        reader.GetString(0),
                        spanId,
                        reader.IsDBNull(2) ? null : reader.GetString(2),
                        reader.GetString(3),
                        reader.GetString(4),
                        reader.IsDBNull(5) ? "Unspecified" : reader.GetString(5),
                        AsUtc(reader.GetDateTime(6)),
                        AsUtc(reader.GetDateTime(7)),
                        reader.IsDBNull(8) ? 0 : Convert.ToInt64(reader.GetValue(8), CultureInfo.InvariantCulture),
                        reader.IsDBNull(9) ? "Unset" : reader.GetString(9),
                        reader.IsDBNull(10) ? null : reader.GetString(10),
                        AttributeJson.Parse(reader.IsDBNull(11) ? null : reader.GetString(11)),
                        reader.IsDBNull(12) ? null : reader.GetString(12)));
                }
            }
            finally
            {
                handle.Release(connection);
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
        var targets = _router.Resolve(range);
        var rows = new List<LogListRow>();

        foreach (var target in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var handle = await _router.OpenAsync(target, cancellationToken).ConfigureAwait(false);

            if (handle is null)
            {
                continue;
            }

            var connection = handle.Acquire();

            try
            {
                var union = TraceSqlBuilder.BuildLogUnion(target.PartitionIndexes);

                if (union.Length == 0)
                {
                    continue;
                }

                using var command = connection.CreateCommand();
                command.CommandText = $"""
                    SELECT * FROM (
                    {union}
                    ) t
                    ORDER BY timestamp ASC
                    LIMIT ?
                    """;

                for (var i = 0; i < target.PartitionIndexes.Count; i++)
                {
                    AddParameter(command, traceId);
                }

                AddParameter(command, limit);

                using var reader = command.ExecuteReader();

                while (reader.Read())
                {
                    rows.Add(new LogListRow(
                        reader.GetGuid(0),
                        AsUtc(reader.GetDateTime(1)),
                        reader.GetString(2),
                        reader.GetString(3),
                        reader.IsDBNull(4) ? null : reader.GetString(4),
                        reader.IsDBNull(5) ? null : reader.GetString(5),
                        reader.IsDBNull(6) ? null : reader.GetString(6),
                        reader.IsDBNull(7) ? 0 : Convert.ToInt32(reader.GetValue(7), CultureInfo.InvariantCulture),
                        !reader.IsDBNull(8) && reader.GetBoolean(8),
                        reader.IsDBNull(9) ? null : reader.GetString(9),
                        reader.IsDBNull(10) ? null : reader.GetString(10),
                        AttributeJson.Parse(reader.IsDBNull(11) ? null : reader.GetString(11))));
                }
            }
            finally
            {
                handle.Release(connection);
            }

            if (rows.Count >= limit)
            {
                break;
            }
        }

        return rows;
    }

    // ---------------- 辅助 ----------------

    private static void AddParameter(DuckDBCommand command, object? value)
    {
        var parameter = command.CreateParameter();
        parameter.Value = value ?? DBNull.Value;
        command.Parameters.Add(parameter);
    }

    private static DateTime AsUtc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}

/// <summary>时间跨度扩展的小工具。</summary>
internal static class DateTimeExtensions
{
    /// <summary>加微秒（<see cref="DateTime"/> 的 tick 是 100 纳秒，1 微秒 = 10 ticks）。</summary>
    public static DateTime AddMicroseconds(this DateTime value, long microseconds) =>
        value.AddTicks(microseconds * 10);
}
