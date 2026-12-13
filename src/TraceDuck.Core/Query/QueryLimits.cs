namespace TraceDuck.Core.Query;

/// <summary>
/// 查询限制。设计文档 §8.8、§1.5。
/// <para>
/// 这些是"保护服务不被打死"的硬上限，不是性能目标；超限一律返回 400 并说明原因，
/// 而不是悄悄降级。
/// </para>
/// </summary>
public sealed class QueryLimits
{
    /// <summary>单次查询最大时间跨度（天）。默认等于保留期 7 天。</summary>
    public int MaxRangeDays { get; set; } = 7;

    /// <summary>关键词检索最大时间窗（小时）。默认 2。</summary>
    public int KeywordMaxHours { get; set; } = 2;

    /// <summary>日志单页上限。</summary>
    public int MaxPageSize { get; set; } = 500;

    /// <summary>日志默认页大小。</summary>
    public int DefaultPageSize { get; set; } = 100;

    /// <summary>单次查询超时（秒）。</summary>
    public int TimeoutSeconds { get; set; } = 15;

    /// <summary>单请求属性过滤条数上限。</summary>
    public int MaxAttributeFilters { get; set; } = 10;

    /// <summary>facet 每组返回的值上限。</summary>
    public int MaxFacetValues { get; set; } = 50;

    /// <summary>服务名 / 级别列表长度上限。</summary>
    public int MaxListValues { get; set; } = 50;

    /// <summary>关键词最大长度。</summary>
    public int MaxKeywordLength { get; set; } = 256;

    /// <summary>Trace 详情最多返回的 Span 数。</summary>
    public int TraceMaxSpans { get; set; } = 20_000;

    /// <summary>Trace 详情最多返回的日志数。</summary>
    public int TraceMaxLogs { get; set; } = 1_000;

    /// <summary>Trace 列表单页上限。</summary>
    public int TraceMaxPageSize { get; set; } = 100;

    /// <summary>带 Tag 过滤时的候选 trace 上限。设计文档 §8.4。</summary>
    public int TraceTagCandidateLimit { get; set; } = 2_000;

    /// <summary>校验并返回错误信息；合法时返回 <see langword="null"/>。</summary>
    public string? Validate()
    {
        if (MaxRangeDays is < 1 or > 366)
        {
            return "Query:MaxRangeDays 必须在 1~366 之间。";
        }

        if (KeywordMaxHours is < 1 or > 24)
        {
            return "Query:KeywordMaxHours 必须在 1~24 之间。";
        }

        if (MaxPageSize < 1 || MaxPageSize > 10_000)
        {
            return "Query:MaxPageSize 必须在 1~10000 之间。";
        }

        if (DefaultPageSize < 1 || DefaultPageSize > MaxPageSize)
        {
            return "Query:DefaultPageSize 必须在 1~MaxPageSize 之间。";
        }

        if (TimeoutSeconds is < 1 or > 300)
        {
            return "Query:TimeoutSeconds 必须在 1~300 之间。";
        }

        return null;
    }
}
