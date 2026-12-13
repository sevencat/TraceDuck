namespace TraceDuck.Core.Query;

/// <summary>属性过滤的操作符。设计文档 §8.1。</summary>
public enum AttributeOperator
{
    /// <summary>等于。</summary>
    Eq,

    /// <summary>不等于（含键不存在）。</summary>
    Neq,

    /// <summary>子串匹配。</summary>
    Contains,

    /// <summary>键存在。</summary>
    Exists,
}

/// <summary>一条属性过滤条件。</summary>
/// <param name="Key">属性键（不含 <c>$.</c> 前缀，由 SQL 构建时加引号）。</param>
/// <param name="Operator">操作符。</param>
/// <param name="Value">比较值；<see cref="AttributeOperator.Exists"/> 时忽略。</param>
public sealed record AttributeFilter(string Key, AttributeOperator Operator, string? Value);

/// <summary>
/// 日志检索的过滤器。设计文档 §8.1、§8.3。
/// </summary>
public sealed class LogQueryFilters
{
    /// <summary>服务名（OR 关系）。</summary>
    public IReadOnlyList<string> Services { get; init; } = [];

    /// <summary>级别（OR 关系）。</summary>
    public IReadOnlyList<string> Levels { get; init; } = [];

    /// <summary>关键词：对 message 与 exception 做 ILIKE。</summary>
    public string? Keyword { get; init; }

    /// <summary>精确匹配 trace_id。</summary>
    public string? TraceId { get; init; }

    /// <summary>精确匹配 span_id。</summary>
    public string? SpanId { get; init; }

    /// <summary>属性过滤（AND 关系）。</summary>
    public IReadOnlyList<AttributeFilter> Attributes { get; init; } = [];

    /// <summary>是否有任何过滤条件。</summary>
    public bool IsEmpty =>
        Services.Count == 0
        && Levels.Count == 0
        && string.IsNullOrWhiteSpace(Keyword)
        && string.IsNullOrWhiteSpace(TraceId)
        && string.IsNullOrWhiteSpace(SpanId)
        && Attributes.Count == 0;

    /// <summary>
    /// 生成"除某一维度外"的过滤器副本，用于 facet 计数（该维度的计数不应受自身筛选影响）。
    /// </summary>
    /// <param name="dimension">`service` 或 `level`。</param>
    public LogQueryFilters WithoutFacetDimension(string dimension) => dimension switch
    {
        "service" => new LogQueryFilters
        {
            Services = [],
            Levels = Levels,
            Keyword = Keyword,
            TraceId = TraceId,
            SpanId = SpanId,
            Attributes = Attributes,
        },
        "level" => new LogQueryFilters
        {
            Services = Services,
            Levels = [],
            Keyword = Keyword,
            TraceId = TraceId,
            SpanId = SpanId,
            Attributes = Attributes,
        },
        _ => this,
    };
}
