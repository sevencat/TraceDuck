namespace TraceDuck.Core.Query;

/// <summary>
/// 把 Span 列表建成带层级的有序扁平行。设计文档 §8.5.2。
/// <para>
/// 放在 Core 而不是 Query：这是纯算法，不依赖 DuckDB，可以独立单测。
/// 前端只按 <c>depth</c> 缩进，不再自己建树。
/// </para>
/// </summary>
public static class TraceTreeBuilder
{
    /// <summary>允许的最大深度；超出后标记截断，防止病态数据把递归撑爆。</summary>
    public const int MaxDepth = 256;

    /// <summary>
    /// 建树。
    /// </summary>
    /// <param name="spans">该 trace 的全部 Span（可跨天、可重复）。</param>
    /// <param name="maxSpans">最多返回多少行；超出置 <c>truncated</c>。</param>
    public static TraceTreeResult Build(IReadOnlyList<TraceSpanRow> spans, int maxSpans = int.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(spans);

        var result = new TraceTreeResult();

        if (spans.Count == 0)
        {
            return result;
        }

        // 1) 按 span_id 去重（保留第一条）
        var byId = new Dictionary<string, TraceSpanRow>(StringComparer.Ordinal);
        var duplicates = 0;

        foreach (var span in spans)
        {
            if (string.IsNullOrWhiteSpace(span.SpanId))
            {
                continue;
            }

            if (!byId.TryAdd(span.SpanId, span))
            {
                duplicates++;
            }
        }

        if (byId.Count == 0)
        {
            return result;
        }

        // 2) 计算链路时间窗
        var start = byId.Values.Min(static s => s.StartTime);
        var end = byId.Values.Max(static s => s.EndTime);

        if (end < start)
        {
            end = start;
        }

        var totalUs = (long)Math.Max(1, (end - start).TotalMicroseconds);

        // 3) 建立父子关系
        var children = new Dictionary<string, List<TraceSpanRow>>(StringComparer.Ordinal);
        var roots = new List<TraceSpanRow>();
        var orphans = 0;

        foreach (var span in byId.Values)
        {
            if (string.IsNullOrWhiteSpace(span.ParentSpanId))
            {
                roots.Add(span);
                continue;
            }

            if (!byId.ContainsKey(span.ParentSpanId))
            {
                // 父节点缺失：仍然作为根展示，但标记为孤儿，避免整条链路"消失"
                orphans++;
                roots.Add(span);
                continue;
            }

            if (!children.TryGetValue(span.ParentSpanId, out var list))
            {
                list = [];
                children.Add(span.ParentSpanId, list);
            }

            list.Add(span);
        }

        roots.Sort(static (left, right) => left.StartTime.CompareTo(right.StartTime));

        // 4) DFS 生成扁平列表
        var rows = new List<TraceTreeRow>(byId.Count);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var cycles = 0;
        var truncated = false;
        var maxDepthReached = 0;

        var stack = new Stack<(TraceSpanRow Span, int Depth, string Path, bool IsOrphan)>();

        // 逆序压栈，保证按开始时间升序出栈
        for (var i = roots.Count - 1; i >= 0; i--)
        {
            var root = roots[i]!;
            var isOrphan = !string.IsNullOrWhiteSpace(root.ParentSpanId);
            stack.Push((root, 0, root.SpanId, isOrphan));
        }

        while (stack.Count > 0)
        {
            var (span, depth, path, isOrphan) = stack.Pop();

            if (!visited.Add(span.SpanId))
            {
                // 环：已经访问过，跳过
                cycles++;
                continue;
            }

            if (rows.Count >= maxSpans)
            {
                truncated = true;
                break;
            }

            if (depth > MaxDepth)
            {
                truncated = true;
                continue;
            }

            maxDepthReached = Math.Max(maxDepthReached, depth);

            var startOffset = span.StartTime < start
                ? 0
                : (long)(span.StartTime - start).TotalMicroseconds;

            var childrenOfSpan = children.TryGetValue(span.SpanId, out var list) ? list : [];
            var hasChildren = childrenOfSpan.Count > 0;

            rows.Add(new TraceTreeRow(
                span.SpanId,
                span.ParentSpanId,
                depth,
                path,
                span.Service,
                span.Operation,
                span.Kind,
                span.StartTime,
                Math.Max(0, startOffset),
                Math.Max(0, span.DurationUs),
                span.Status,
                span.StatusMessage,
                string.Equals(span.Status, "Error", StringComparison.Ordinal),
                isOrphan,
                hasChildren,
                span.Attributes,
                span.Events));

            if (!hasChildren)
            {
                continue;
            }

            // 子节点按开始时间升序 → 逆序压栈
            childrenOfSpan.Sort(static (left, right) => left.StartTime.CompareTo(right.StartTime));

            for (var i = childrenOfSpan.Count - 1; i >= 0; i--)
            {
                var child = childrenOfSpan[i]!;
                stack.Push((child, depth + 1, path + "/" + child.SpanId, false));
            }
        }

        // 4b) 兜底：环会导致"既没有根、也没被任何根遍历到"的节点。
        // 这些节点如果直接丢弃，整条链路会显示成空白瀑布图——比显示错层级更糟。
        // 这里把它们补成孤儿根，逐个再走一遍（visited 保证不会重复）。
        if (visited.Count < byId.Count)
        {
            var remaining = byId.Values
                .Where(s => !visited.Contains(s.SpanId))
                .OrderBy(static s => s.StartTime)
                .ToArray();

            cycles += remaining.Length;

            foreach (var span in remaining)
            {
                if (visited.Contains(span.SpanId) || rows.Count >= maxSpans)
                {
                    continue;
                }

                stack.Push((span, 0, span.SpanId, true));
            }

            while (stack.Count > 0 && rows.Count < maxSpans)
            {
                var (span, depth, path, isOrphan) = stack.Pop();

                if (!visited.Add(span.SpanId))
                {
                    continue;
                }

                var startOffset = span.StartTime < start
                    ? 0
                    : (long)(span.StartTime - start).TotalMicroseconds;

                var childrenOfSpan = children.TryGetValue(span.SpanId, out var list) ? list : [];
                var hasChildren = childrenOfSpan.Count > 0;

                rows.Add(new TraceTreeRow(
                    span.SpanId,
                    span.ParentSpanId,
                    depth,
                    path,
                    span.Service,
                    span.Operation,
                    span.Kind,
                    span.StartTime,
                    Math.Max(0, startOffset),
                    Math.Max(0, span.DurationUs),
                    span.Status,
                    span.StatusMessage,
                    string.Equals(span.Status, "Error", StringComparison.Ordinal),
                    isOrphan,
                    hasChildren,
                    span.Attributes,
                    span.Events));

                if (!hasChildren)
                {
                    continue;
                }

                childrenOfSpan.Sort(static (left, right) => left.StartTime.CompareTo(right.StartTime));

                for (var i = childrenOfSpan.Count - 1; i >= 0; i--)
                {
                    var child = childrenOfSpan[i]!;

                    if (!visited.Contains(child.SpanId))
                    {
                        stack.Push((child, depth + 1, path + "/" + child.SpanId, false));
                    }
                }
            }
        }

        result.Spans = rows;
        result.StartTime = start;
        result.EndTime = end;
        result.TotalDurationUs = totalUs;
        result.Services = byId.Values
            .Select(static s => s.Service)
            .Where(static s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static s => s, StringComparer.Ordinal)
            .ToArray();
        result.ErrorCount = rows.LongCount(static r => r.HasError);
        result.OrphanCount = orphans;
        result.CycleCount = cycles;
        result.DuplicateCount = duplicates;
        result.Truncated = truncated || rows.Count < visited.Count;
        result.HasRoot = roots.Count > 0 && orphans < roots.Count;
        result.MaxDepthReached = maxDepthReached;

        return result;
    }

    /// <summary>
    /// 找出根 Span（用于展示 rootService / rootOperation）。
    /// </summary>
    public static TraceSpanRow? FindRoot(IReadOnlyList<TraceSpanRow> spans)
    {
        ArgumentNullException.ThrowIfNull(spans);

        TraceSpanRow? best = null;

        foreach (var span in spans)
        {
            if (!string.IsNullOrWhiteSpace(span.ParentSpanId))
            {
                continue;
            }

            if (best is null || span.StartTime < best.StartTime)
            {
                best = span;
            }
        }

        return best;
    }
}

/// <summary>建树结果。</summary>
public sealed class TraceTreeResult
{
    /// <summary>扁平行（已带 depth）。</summary>
    public IReadOnlyList<TraceTreeRow> Spans { get; internal set; } = [];

    /// <summary>链路起点。</summary>
    public DateTime StartTime { get; internal set; }

    /// <summary>链路终点。</summary>
    public DateTime EndTime { get; internal set; }

    /// <summary>总跨度（微秒）。</summary>
    public long TotalDurationUs { get; internal set; }

    /// <summary>涉及的服务（去重升序）。</summary>
    public IReadOnlyList<string> Services { get; internal set; } = [];

    /// <summary>错误 Span 数。</summary>
    public long ErrorCount { get; internal set; }

    /// <summary>孤儿 Span 数。</summary>
    public int OrphanCount { get; internal set; }

    /// <summary>检测到的环数。</summary>
    public int CycleCount { get; internal set; }

    /// <summary>重复的 span_id 数。</summary>
    public int DuplicateCount { get; internal set; }

    /// <summary>是否被截断。</summary>
    public bool Truncated { get; internal set; }

    /// <summary>是否存在真正的根 Span（全部是孤儿时为 false）。</summary>
    public bool HasRoot { get; internal set; }

    /// <summary>实际达到的最大深度。</summary>
    public int MaxDepthReached { get; internal set; }
}
