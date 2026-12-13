using System.Globalization;
using Microsoft.Data.Sqlite;
using TraceDuck.Core.Query;
using TraceDuck.Core.Time;
using TraceDuck.Storage.Sqlite;

namespace TraceDuck.Query.Sqlite;

/// <summary>
/// SQLite 版链路检索。设计文档 §8.4 ~ §8.6、§5.10。
/// <para>
/// 与 DuckDB 版同语义：一天一张表（<c>traces</c> / <c>spans</c> / <c>logs</c>），
/// 不做分区。跨天合并、排序、分页、游标交给 <see cref="TraceResultMerger"/>，
/// 建树与警告交给 <see cref="TraceDetailAssembler"/>，因此两个后端行为一致。
/// </para>
/// </summary>
public sealed class SqliteTraceQueryStore : ITraceQueryStore
{
    private readonly SqliteDayStore _store;
    private readonly QueryLimits _limits;

    public SqliteTraceQueryStore(SqliteDayStore store, QueryLimits limits)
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

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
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

        // 顺序查询（不像日志那样并行）：链路列表每天要扫汇总表，SQLite 单写入者下并行收益有限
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
        var connection = await _store.TryOpenForReadAsync(day, cancellationToken).ConfigureAwait(false);

        if (connection is null)
        {
            return TraceQueryPartial.Failed(day, "日文件不存在");
        }

        using (connection)
        {
            var args = new Args();
            var where = BuildWhere(filters, range, args, cursorTime, cursorTraceId, descending);

            if (tagCandidates is not null)
            {
                // 候选集在服务层做过一次过滤；SQL 里再收一次，避免多读
                where += $"\n  AND trace_id IN ({Placeholders(tagCandidates, args)})";
            }

            var rows = ReadSummaryRows(connection, where, args, limit, descending);
            return new TraceQueryPartial { Day = day, Items = rows };
        }
    }

    private static List<TraceSummaryRow> ReadSummaryRows(
        SqliteConnection connection,
        string where,
        Args args,
        int limit,
        bool descending)
    {
        var direction = descending ? "DESC" : "ASC";

        var sql = $"""
            SELECT trace_id, root_service, root_operation, start_us, end_us,
                   duration_us, span_count, error_count, has_error, is_incomplete
            FROM traces
            WHERE {where}
            ORDER BY start_us {direction}, trace_id {direction}
            LIMIT {limit.ToString(CultureInfo.InvariantCulture)}
            """;

        using var command = connection.CreateCommand();
        command.CommandText = sql;
        Bind(command, args);

        using var reader = command.ExecuteReader();
        var rows = new List<TraceSummaryRow>();

        while (reader.Read())
        {
            rows.Add(ReadSummary(reader));
        }

        return rows;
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

        // 第一步：在汇总表里取候选（不含 Tag）
        var plainFilters = new TraceQueryFilters
        {
            RootService = filters.RootService,
            RootOperation = filters.RootOperation,
            MinDurationUs = filters.MinDurationUs,
            OnlyError = filters.OnlyError,
        };

        foreach (var day in days)
        {
            if (candidates.Count >= _limits.TraceTagCandidateLimit)
            {
                break;
            }

            var connection = await _store.TryOpenForReadAsync(day, cancellationToken).ConfigureAwait(false);

            if (connection is null)
            {
                continue;
            }

            using (connection)
            {
                var args = new Args();
                var where = BuildWhere(plainFilters, range, args, cursorTime, cursorTraceId, descending);
                var rows = ReadSummaryRows(connection, where, args, _limits.TraceTagCandidateLimit, descending);

                foreach (var row in rows)
                {
                    candidates.Add(row.TraceId);

                    if (candidates.Count >= _limits.TraceTagCandidateLimit)
                    {
                        break;
                    }
                }
            }
        }

        if (candidates.Count == 0 || filters.Tag is null)
        {
            return candidates;
        }

        // 第二步：在 Span 表里按属性过滤候选
        var tag = filters.Tag;

        if (!System.Text.RegularExpressions.Regex.IsMatch(tag.Key, @"^[A-Za-z0-9._:\-/@]{1,128}$"))
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        var path = $"$.\"{tag.Key}\"";
        var matched = new HashSet<string>(StringComparer.Ordinal);

        foreach (var day in days)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var connection = await _store.TryOpenForReadAsync(day, cancellationToken).ConfigureAwait(false);

            if (connection is null)
            {
                continue;
            }

            using (connection)
            {
                var args = new Args();
                var placeholders = Placeholders(candidates, args);
                var sql = $"""
                    SELECT DISTINCT trace_id
                    FROM spans
                    WHERE trace_id IN ({placeholders})
                      AND json_extract(attributes, '{path}') = {args.P(tag.Value ?? string.Empty)}
                    """;

                using var command = connection.CreateCommand();
                command.CommandText = sql;
                Bind(command, args);

                using var reader = command.ExecuteReader();

                while (reader.Read())
                {
                    matched.Add(reader.GetString(0));
                }
            }
        }

        return matched;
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

            var connection = await _store.TryOpenForReadAsync(day, cancellationToken).ConfigureAwait(false);

            if (connection is null)
            {
                continue;
            }

            using (connection)
            {
                var args = new Args();
                var sql = $"""
                    SELECT trace_id, root_service, root_operation, start_us, end_us,
                           duration_us, span_count, error_count, has_error, is_incomplete
                    FROM traces
                    WHERE trace_id = {args.P(traceId)}
                    """;

                using var command = connection.CreateCommand();
                command.CommandText = sql;
                Bind(command, args);

                using var reader = command.ExecuteReader();

                if (!reader.Read())
                {
                    continue;
                }

                var row = ReadSummary(reader);
                best = best is null ? row : TraceResultMerger.MergeSummary(best, row);

                // 提示模式下把所有命中的天合并；兜底模式找到一条即停
                if (from is null)
                {
                    return best;
                }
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

            var connection = await _store.TryOpenForReadAsync(day, cancellationToken).ConfigureAwait(false);

            if (connection is null)
            {
                continue;
            }

            using (connection)
            {
                var args = new Args();
                var sql = $"""
                    SELECT trace_id, span_id, parent_span_id, service_name, operation_name, span_kind,
                           start_us, end_us, duration_us, status_code, status_message, attributes, events
                    FROM spans
                    WHERE trace_id = {args.P(traceId)}
                    """;

                using var command = connection.CreateCommand();
                command.CommandText = sql;
                Bind(command, args);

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
                        FromMicros(reader.GetInt64(6)),
                        FromMicros(reader.GetInt64(7)),
                        reader.IsDBNull(8) ? 0 : reader.GetInt64(8),
                        reader.IsDBNull(9) ? "Unset" : reader.GetString(9),
                        reader.IsDBNull(10) ? null : reader.GetString(10),
                        AttributeJson.Parse(reader.IsDBNull(11) ? null : reader.GetString(11)),
                        reader.IsDBNull(12) ? null : reader.GetString(12)));
                }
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

            var connection = await _store.TryOpenForReadAsync(day, cancellationToken).ConfigureAwait(false);

            if (connection is null)
            {
                continue;
            }

            using (connection)
            {
                var args = new Args();
                var sql = $"""
                    SELECT log_id, ts_us, level, service_name, environment, logger_name,
                           substr(message, 1, 2048) AS message_preview,
                           coalesce(length(message), 0) AS message_length,
                           exception IS NOT NULL AND length(exception) > 0 AS has_exception,
                           trace_id, span_id, attributes
                    FROM logs
                    WHERE trace_id = {args.P(traceId)}
                    ORDER BY ts_us ASC
                    LIMIT {limit.ToString(CultureInfo.InvariantCulture)}
                    """;

                using var command = connection.CreateCommand();
                command.CommandText = sql;
                Bind(command, args);

                using var reader = command.ExecuteReader();

                while (reader.Read())
                {
                    rows.Add(new LogListRow(
                        Guid.Parse(reader.GetString(0)),
                        FromMicros(reader.GetInt64(1)),
                        reader.GetString(2),
                        reader.GetString(3),
                        reader.IsDBNull(4) ? null : reader.GetString(4),
                        reader.IsDBNull(5) ? null : reader.GetString(5),
                        reader.IsDBNull(6) ? null : reader.GetString(6),
                        reader.IsDBNull(7) ? 0 : (int)reader.GetInt64(7),
                        !reader.IsDBNull(8) && reader.GetInt64(8) != 0,
                        reader.IsDBNull(9) ? null : reader.GetString(9),
                        reader.IsDBNull(10) ? null : reader.GetString(10),
                        AttributeJson.Parse(reader.IsDBNull(11) ? null : reader.GetString(11))));
                }
            }

            if (rows.Count >= limit)
            {
                break;
            }
        }

        return rows;
    }

    // ---------------- 辅助 ----------------

    /// <summary>
    /// 命中该时间窗的日文件（升序）。SQLite 一天一个文件，不需要分区裁剪。
    /// </summary>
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

    private static string BuildWhere(
        TraceQueryFilters filters,
        TimeRange range,
        Args args,
        DateTime? cursorStartTime,
        string? cursorTraceId,
        bool descending)
    {
        // 链路可能跨越窗口边界：用 end_us 兜底，避免"开始早于窗口但结束在窗口内"的链路漏掉
        var conditions = new List<string>
        {
            $"(start_us < {args.P(ToMicros(range.To))}"
            + $" AND (end_us IS NULL OR end_us >= {args.P(ToMicros(range.From))}))",
        };

        if (!string.IsNullOrWhiteSpace(filters.RootService))
        {
            conditions.Add($"root_service = {args.P(filters.RootService)}");
        }

        if (!string.IsNullOrWhiteSpace(filters.RootOperation))
        {
            conditions.Add($"root_operation = {args.P(filters.RootOperation)}");
        }

        if (filters.MinDurationUs is > 0)
        {
            conditions.Add($"duration_us >= {args.P(filters.MinDurationUs.Value)}");
        }

        if (filters.OnlyError)
        {
            conditions.Add("has_error = 1");
        }

        if (cursorStartTime is not null && !string.IsNullOrWhiteSpace(cursorTraceId))
        {
            var comparison = descending ? '<' : '>';
            var cursorMicros = ToMicros(cursorStartTime.Value);

            conditions.Add(
                $"(start_us {comparison} {args.P(cursorMicros)}"
                + $" OR (start_us = {args.P(cursorMicros)} AND trace_id {comparison} {args.P(cursorTraceId)}))");
        }

        return string.Join("\n  AND ", conditions);
    }

    private static string Placeholders(IReadOnlyCollection<string> values, Args args)
    {
        var builder = new System.Text.StringBuilder(values.Count * 8);
        var first = true;

        foreach (var value in values)
        {
            if (!first)
            {
                builder.Append(", ");
            }

            first = false;
            builder.Append(args.P(value));
        }

        return builder.ToString();
    }

    private static TraceSummaryRow ReadSummary(SqliteDataReader reader) => new(
        reader.GetString(0),
        reader.IsDBNull(1) ? null : reader.GetString(1),
        reader.IsDBNull(2) ? null : reader.GetString(2),
        FromMicros(reader.GetInt64(3)),
        reader.IsDBNull(4) ? null : FromMicros(reader.GetInt64(4)),
        reader.IsDBNull(5) ? 0 : reader.GetInt64(5),
        reader.GetInt64(6),
        reader.GetInt64(7),
        !reader.IsDBNull(8) && reader.GetInt64(8) != 0,
        !reader.IsDBNull(9) && reader.GetInt64(9) != 0);

    private static void Bind(SqliteCommand command, Args args)
    {
        var values = args.ToArray();

        for (var i = 0; i < values.Length; i++)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = "$p" + i.ToString(CultureInfo.InvariantCulture);
            parameter.Value = values[i] ?? DBNull.Value;
            command.Parameters.Add(parameter);
        }
    }

    private static long ToMicros(DateTime value) => (Partitions.ToUtc(value) - DateTime.UnixEpoch).Ticks / 10;

    private static DateTime FromMicros(long micros) => DateTime.UnixEpoch.AddTicks(micros * 10);

    /// <summary>参数收集器：`$p0`、`$p1`…，与其余 SQLite 实现同一套约定。</summary>
    private sealed class Args
    {
        private readonly List<object?> _values = [];

        public string P(object? value)
        {
            _values.Add(value);
            return "$p" + (_values.Count - 1).ToString(CultureInfo.InvariantCulture);
        }

        public object?[] ToArray() => [.. _values];
    }
}
