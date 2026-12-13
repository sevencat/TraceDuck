using TraceDuck.Core.Telemetry;

namespace TraceDuck.Core.Ingest;

/// <summary>
/// 把一批 Span 按 <c>trace_id</c> 聚合成汇总行。设计文档 §7.4。
/// <para>
/// 规则：
/// <list type="bullet">
/// <item>批内按 <c>(trace_id, span_id)</c> 去重——同一请求被重试上报时避免计数虚高；</item>
/// <item><c>span_count</c> / <c>error_count</c> 累加，<c>has_error</c> 取或；</item>
/// <item>根 Span 取 <c>parent_span_id is null</c> 中开始时间最早的一个；</item>
/// <item>本批没有任何根 Span 时 <c>is_incomplete = true</c>，由写入方与已有记录做 AND 合并。</item>
/// </list>
/// </para>
/// </summary>
public static class TraceAggregator
{
    /// <summary>聚合结果，按 <c>trace_id</c> 升序，便于写入与测试断言。</summary>
    public static List<TraceAggregate> Aggregate(IReadOnlyList<SpanEntry> spans)
    {
        ArgumentNullException.ThrowIfNull(spans);

        if (spans.Count == 0)
        {
            return [];
        }

        var builders = new Dictionary<string, Builder>(StringComparer.Ordinal);
        var seenSpans = new HashSet<(string TraceId, string SpanId)>();

        foreach (var span in spans)
        {
            if (!seenSpans.Add((span.TraceId, span.SpanId)))
            {
                continue;
            }

            if (!builders.TryGetValue(span.TraceId, out var builder))
            {
                builder = new Builder(span.TraceId);
                builders.Add(span.TraceId, builder);
            }

            builder.Add(span);
        }

        var result = new List<TraceAggregate>(builders.Count);

        foreach (var builder in builders.Values)
        {
            result.Add(builder.Build());
        }

        result.Sort(static (left, right) => string.CompareOrdinal(left.TraceId, right.TraceId));
        return result;
    }

    private sealed class Builder(string traceId)
    {
        private DateTime _start = DateTime.MaxValue;
        private DateTime _end = DateTime.MinValue;
        private long _spanCount;
        private long _errorCount;
        private bool _hasError;
        private DateTime? _rootStart;
        private string? _rootSpanId;
        private string? _rootService;
        private string? _rootOperation;

        public void Add(SpanEntry span)
        {
            _spanCount++;

            if (span.StartTime < _start)
            {
                _start = span.StartTime;
            }

            if (span.EndTime > _end)
            {
                _end = span.EndTime;
            }

            if (span.HasError)
            {
                _errorCount++;
                _hasError = true;
            }

            if (!span.IsRoot)
            {
                return;
            }

            // 根 Span 取开始时间最早的一个；同一时刻则保持先到者
            if (_rootStart is not null && span.StartTime >= _rootStart.Value)
            {
                return;
            }

            _rootStart = span.StartTime;
            _rootSpanId = span.SpanId;
            _rootService = span.ServiceName;
            _rootOperation = span.OperationName;
        }

        public TraceAggregate Build()
        {
            // 只有错误状态没有耗时数据时也要有合法区间
            if (_start == DateTime.MaxValue)
            {
                _start = DateTime.UnixEpoch;
            }

            if (_end < _start)
            {
                _end = _start;
            }

            return new TraceAggregate(
                traceId,
                _rootSpanId,
                _rootService,
                _rootOperation,
                _start,
                _end,
                _spanCount,
                _errorCount,
                _hasError,
                _rootSpanId is null);
        }
    }
}
