using TraceDuck.Core.Storage;
using TraceDuck.Core.Time;

namespace TraceDuck.Query.Sql;

/// <summary>
/// 链路查询 SQL 的构建。设计文档 §8.4、§8.5。
/// <para>
/// 与日志不同：<c>traces</c> 每天只有一张表（不分 15 分钟），因此只需按天裁剪。
/// </para>
/// </summary>
public static partial class TraceSqlBuilder
{
    /// <summary>汇总表列清单（显式列出，避免 Schema 演进时 `*` 错位）。</summary>
    private const string SummaryColumns = """
        trace_id, root_service, root_operation, start_time, end_time,
        duration_us, span_count, error_count, has_error, is_incomplete
        """;

    /// <summary>
    /// 生成列表查询。
    /// </summary>
    /// <param name="where">过滤条件（含时间窗与游标）。</param>
    /// <param name="descending">是否按开始时间倒序。</param>
    public static string BuildListQuery(string where, bool descending)
    {
        var direction = descending ? "DESC" : "ASC";

        return $"""
            SELECT {SummaryColumns}
            FROM traces
            WHERE {where}
            ORDER BY start_time {direction}, trace_id {direction}
            LIMIT ?
            """;
    }

    /// <summary>
    /// 生成列表过滤条件（不含 <c>WHERE</c>），参数依次加入 <paramref name="args"/>。
    /// </summary>
    /// <param name="filters">过滤器。</param>
    /// <param name="from">起点（含）。</param>
    /// <param name="to">终点（不含）。</param>
    /// <param name="args">参数收集器。</param>
    /// <param name="cursorStartTime">游标时间。</param>
    /// <param name="cursorTraceId">游标 trace_id。</param>
    /// <param name="descending">排序方向。</param>
    public static string BuildWhere(
        Core.Query.TraceQueryFilters filters,
        DateTime from,
        DateTime to,
        List<object?> args,
        DateTime? cursorStartTime = null,
        string? cursorTraceId = null,
        bool descending = true)
    {
        ArgumentNullException.ThrowIfNull(filters);
        ArgumentNullException.ThrowIfNull(args);

        // 链路可能跨越窗口边界：用 end_time 兜底，避免"开始早于窗口但结束在窗口内"的链路漏掉
        var conditions = new List<string>
        {
            "(start_time < ? AND (end_time IS NULL OR end_time >= ?))",
        };

        args.Add(to);
        args.Add(from);

        if (!string.IsNullOrWhiteSpace(filters.RootService))
        {
            conditions.Add("root_service = ?");
            args.Add(filters.RootService);
        }

        if (!string.IsNullOrWhiteSpace(filters.RootOperation))
        {
            conditions.Add("root_operation = ?");
            args.Add(filters.RootOperation);
        }

        if (filters.MinDurationUs is > 0)
        {
            conditions.Add("duration_us >= ?");
            args.Add(filters.MinDurationUs.Value);
        }

        if (filters.OnlyError)
        {
            conditions.Add("has_error = TRUE");
        }

        if (cursorStartTime is not null && !string.IsNullOrWhiteSpace(cursorTraceId))
        {
            var comparison = descending ? '<' : '>';

            conditions.Add($"(start_time {comparison} ? OR (start_time = ? AND trace_id {comparison} ?))");
            args.Add(cursorStartTime.Value);
            args.Add(cursorStartTime.Value);
            args.Add(cursorTraceId);
        }

        return string.Join("\n  AND ", conditions);
    }

    /// <summary>生成按主键点查汇总的 SQL。</summary>
    public const string SelectSummaryByTraceIdSql = $"""
        SELECT {SummaryColumns}
        FROM traces
        WHERE trace_id = ?
        """;

    /// <summary>
    /// 生成读取某 trace 全部 Span 的分区 <c>UNION ALL</c>。
    /// </summary>
    /// <param name="partitionIndexes">分区索引。</param>
    public static string BuildSpanUnion(IEnumerable<int> partitionIndexes)
    {
        var tables = new List<string>();

        foreach (var index in partitionIndexes)
        {
            tables.Add($"""
                SELECT trace_id, span_id, parent_span_id, service_name, operation_name, span_kind,
                       start_time, end_time, duration_us, status_code, status_message, attributes, events
                FROM spans_{index * Partitions.Minutes / 60:D2}{index * Partitions.Minutes % 60:D2}
                WHERE trace_id = ?
                """);
        }

        return tables.Count == 0 ? string.Empty : string.Join("\nUNION ALL\n", tables);
    }

    /// <summary>
    /// 生成读取某 trace 关联日志的分区 <c>UNION ALL</c>。
    /// </summary>
    /// <param name="partitionIndexes">分区索引。</param>
    public static string BuildLogUnion(IEnumerable<int> partitionIndexes)
    {
        var tables = new List<string>();

        foreach (var index in partitionIndexes)
        {
            tables.Add($"""
                SELECT log_id, timestamp, level, service_name, environment, logger_name,
                       CASE WHEN message IS NULL THEN NULL ELSE substring(message, 1, 2048) END AS message_preview,
                       CASE WHEN message IS NULL THEN 0 ELSE length(message) END AS message_length,
                       exception IS NOT NULL AND length(exception) > 0 AS has_exception,
                       trace_id, span_id, attributes
                FROM logs_{index * Partitions.Minutes / 60:D2}{index * Partitions.Minutes % 60:D2}
                WHERE trace_id = ?
                """);
        }

        return tables.Count == 0 ? string.Empty : string.Join("\nUNION ALL\n", tables);
    }

    /// <summary>
    /// 生成"按 trace_id 集合筛 Span 属性"的 SQL（Tag 过滤用）。设计文档 §8.4。
    /// </summary>
    /// <param name="partitionIndexes">分区索引。</param>
    /// <param name="attributePath">已加引号的 JSON 路径，如 <c>$."order.id"</c>。</param>
    /// <param name="candidateCount">候选 trace 数（用于生成 <c>IN (?,?,…)</c>）。</param>
    public static string BuildTagMatchQuery(
        IEnumerable<int> partitionIndexes,
        string attributePath,
        int candidateCount)
    {
        if (candidateCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(candidateCount), candidateCount, "候选数必须大于 0。");
        }

        var placeholders = string.Join(", ", Enumerable.Repeat("?", candidateCount));
        var tables = new List<string>();

        foreach (var index in partitionIndexes)
        {
            tables.Add($"""
                SELECT DISTINCT trace_id
                FROM spans_{index * Partitions.Minutes / 60:D2}{index * Partitions.Minutes % 60:D2}
                WHERE trace_id IN ({placeholders})
                  AND json_extract_string(attributes, '{attributePath}') = ?
                """);
        }

        return $"""
            SELECT DISTINCT trace_id FROM (
            {string.Join("\nUNION ALL\n", tables)}
            ) t
            """;
    }

    /// <summary>分区索引 → Span 表名。供测试与诊断使用。</summary>
    public static string SpanTable(int index)
    {
        if (index < 0 || index >= DayFileLayout.PartitionTables)
        {
            throw new ArgumentOutOfRangeException(nameof(index), index, "分区索引必须在 0~95 之间。");
        }

        return $"spans_{index * Partitions.Minutes / 60:D2}{index * Partitions.Minutes % 60:D2}";
    }

    /// <summary>分区索引 → 日志表名。</summary>
    public static string LogTable(int index)
    {
        if (index < 0 || index >= DayFileLayout.PartitionTables)
        {
            throw new ArgumentOutOfRangeException(nameof(index), index, "分区索引必须在 0~95 之间。");
        }

        return $"logs_{index * Partitions.Minutes / 60:D2}{index * Partitions.Minutes % 60:D2}";
    }
}
