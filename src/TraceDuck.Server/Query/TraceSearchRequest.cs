namespace TraceDuck.Server.Query;

/// <summary>
/// 链路检索请求体。设计文档 §9.5。
/// </summary>
/// <param name="From">起始时间（ISO 8601）。</param>
/// <param name="To">结束时间。</param>
/// <param name="Service">根服务。</param>
/// <param name="Operation">根操作。</param>
/// <param name="MinDurationMs">最小耗时（毫秒）。</param>
/// <param name="OnlyError">仅看有错误的链路。</param>
/// <param name="Tag">Tag 过滤。</param>
/// <param name="Sort">`startTimeDesc` / `durationDesc`。</param>
/// <param name="PageSize">每页条数。</param>
/// <param name="Cursor">游标。</param>
public sealed record TraceSearchRequest(
    string? From,
    string? To,
    string? Service,
    string? Operation,
    double? MinDurationMs,
    bool? OnlyError,
    TraceTagRequest? Tag,
    string? Sort,
    int? PageSize,
    string? Cursor);

/// <summary>Tag 过滤条件。</summary>
/// <param name="Key">属性键。</param>
/// <param name="Value">属性值。</param>
/// <param name="Op">操作符；v1 只支持 eq。</param>
public sealed record TraceTagRequest(string? Key, string? Value, string? Op);
