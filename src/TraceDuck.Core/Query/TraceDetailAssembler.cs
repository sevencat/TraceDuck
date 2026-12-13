namespace TraceDuck.Core.Query;

/// <summary>
/// 把"汇总行 + Span + 关联日志"组装成链路详情。设计文档 §8.5.3、§9.6。
/// <para>
/// 建树、孤儿/环/重复检测、警告文案都在这里，与存储引擎无关：
/// DuckDB 与 SQLite 后端只负责把三段数据取回来。
/// </para>
/// </summary>
public static class TraceDetailAssembler
{
    /// <summary>
    /// 组装。
    /// </summary>
    /// <param name="traceId">链路 ID。</param>
    /// <param name="summary">汇总行（已跨天合并）。</param>
    /// <param name="spans">该链路的 Span（未建树）。</param>
    /// <param name="logs">关联日志（已按上限多取一条，用于判断是否截断）。</param>
    /// <param name="maxSpans">Span 数上限。</param>
    /// <param name="maxLogs">关联日志上限。</param>
    public static TraceDetailResult Assemble(
        string traceId,
        TraceSummaryRow summary,
        IReadOnlyList<TraceSpanRow> spans,
        IReadOnlyList<LogListRow> logs,
        int maxSpans,
        int maxLogs)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(traceId);
        ArgumentNullException.ThrowIfNull(summary);
        ArgumentNullException.ThrowIfNull(spans);
        ArgumentNullException.ThrowIfNull(logs);

        var warnings = new List<string>();
        var start = summary.StartTime;
        var end = summary.EndTime ?? summary.StartTime.AddTicks(Math.Max(1, summary.DurationUs) * 10);

        if (spans.Count == 0)
        {
            warnings.Add("没有读到该链路的 Span 明细，可能已过保留期。");
        }

        var tree = TraceTreeBuilder.Build(spans, maxSpans);

        if (tree.Truncated)
        {
            warnings.Add($"Span 数超过上限 {maxSpans}，仅返回前 {tree.Spans.Count} 个。");
        }

        if (tree.OrphanCount > 0)
        {
            warnings.Add($"有 {tree.OrphanCount} 个 Span 的父节点不在结果集中（断链或晚到）。");
        }

        if (tree.CycleCount > 0)
        {
            warnings.Add($"检测到 {tree.CycleCount} 个父子环，已跳过重复节点。");
        }

        if (tree.DuplicateCount > 0)
        {
            warnings.Add($"有 {tree.DuplicateCount} 个重复的 span_id，已按首条去重。");
        }

        var logsTruncated = logs.Count > maxLogs;

        if (logsTruncated)
        {
            logs = logs.Take(maxLogs).ToList();
            warnings.Add($"关联日志超过 {maxLogs} 条，已截断。");
        }

        // 汇总用建树结果校正：汇总表可能因崩溃少计
        var services = tree.Services.Count > 0
            ? tree.Services
            : summary.RootService is null ? [] : [summary.RootService];

        return new TraceDetailResult
        {
            TraceId = traceId,
            StartTime = tree.Spans.Count > 0 ? tree.StartTime : start,
            EndTime = tree.Spans.Count > 0 ? tree.EndTime : end,
            TotalDurationUs = tree.Spans.Count > 0 ? tree.TotalDurationUs : Math.Max(1, summary.DurationUs),
            RootService = summary.RootService ?? tree.Spans.FirstOrDefault(static s => s.Depth == 0)?.Service,
            RootOperation = summary.RootOperation ?? tree.Spans.FirstOrDefault(static s => s.Depth == 0)?.Operation,
            SpanCount = tree.Spans.Count > 0 ? tree.Spans.Count : summary.SpanCount,
            ErrorCount = tree.Spans.Count > 0 ? tree.ErrorCount : summary.ErrorCount,
            Services = services,
            Incomplete = summary.IsIncomplete || tree.Spans.Count == 0,
            OrphanCount = tree.OrphanCount,
            Truncated = tree.Truncated,
            Warnings = warnings,
            Spans = tree.Spans,
            Logs = logs,
            LogsTruncated = logsTruncated,
        };
    }
}
