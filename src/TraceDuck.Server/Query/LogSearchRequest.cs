namespace TraceDuck.Server.Query;

/// <summary>
/// 日志检索请求体。设计文档 §9.3。
/// </summary>
/// <param name="From">起始时间（ISO 8601）。</param>
/// <param name="To">结束时间（ISO 8601）。</param>
/// <param name="Services">服务名（OR）。</param>
/// <param name="Levels">级别（OR）。</param>
/// <param name="Keyword">关键词。</param>
/// <param name="TraceId">精确 trace_id。</param>
/// <param name="SpanId">精确 span_id。</param>
/// <param name="Attributes">属性过滤（AND）。</param>
/// <param name="Facets">需要计数的维度。</param>
/// <param name="Histogram">直方图参数。</param>
/// <param name="Sort">`asc` / `desc`。</param>
/// <param name="PageSize">每页条数。</param>
/// <param name="Cursor">游标。</param>
public sealed record LogSearchRequest(
    string? From,
    string? To,
    string[]? Services,
    string[]? Levels,
    string? Keyword,
    string? TraceId,
    string? SpanId,
    AttributeFilterRequest[]? Attributes,
    string[]? Facets,
    HistogramRequest? Histogram,
    string? Sort,
    int? PageSize,
    string? Cursor);

/// <summary>属性过滤条件。</summary>
/// <param name="Key">属性键。</param>
/// <param name="Op">操作符：eq / neq / contains / exists。</param>
/// <param name="Value">比较值。</param>
public sealed record AttributeFilterRequest(string? Key, string? Op, string? Value);

/// <summary>直方图参数。</summary>
/// <param name="Buckets">桶数（默认 60）。</param>
public sealed record HistogramRequest(int? Buckets);
