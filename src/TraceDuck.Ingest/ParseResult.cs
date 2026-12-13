namespace TraceDuck.Ingest;

/// <summary>
/// 单条记录被拒绝的原因，用于 <c>partialSuccess</c> 与错误列表。设计文档 §6.6。
/// </summary>
/// <param name="Index">在该请求内的序号（从 0 开始）。</param>
/// <param name="Reason">简短原因，可直接展示。</param>
public readonly record struct ParseError(int Index, string Reason);

/// <summary>
/// 解析结果：接受的条目、拒绝计数与少量样本错误。设计文档 §6.4、§6.6。
/// </summary>
/// <typeparam name="T">条目类型。</typeparam>
public sealed class ParseResult<T>
{
    /// <summary>错误样本上限，避免一个坏请求返回上万个错误。</summary>
    public const int MaxReportedErrors = 20;

    private readonly List<ParseError> _errors = [];

    /// <summary>成功解析的条目。</summary>
    public List<T> Items { get; } = [];

    /// <summary>被拒绝的条目数（包含未记录样本的）。</summary>
    public int Rejected { get; private set; }

    /// <summary>被截断的字段数（超长正文、属性等）。</summary>
    public int Truncated { get; private set; }

    /// <summary>错误样本。</summary>
    public IReadOnlyList<ParseError> Errors => _errors;

    /// <summary>记录一条拒绝。</summary>
    public void Reject(int index, string reason)
    {
        Rejected++;

        if (_errors.Count < MaxReportedErrors)
        {
            _errors.Add(new ParseError(index, reason));
        }
    }

    /// <summary>累加截断计数。</summary>
    public void AddTruncated(int count)
    {
        if (count > 0)
        {
            Truncated += count;
        }
    }

    /// <summary>是否全部成功。</summary>
    public bool IsFullSuccess => Rejected == 0;
}
