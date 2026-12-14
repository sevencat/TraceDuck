using System.Text.RegularExpressions;

namespace TraceDuck.Core.Query;

/// <summary>
/// 属性键的合法性校验。设计文档 §8.1。
/// <para>
/// 不允许引号、花括号等能破坏 JSON 路径的字符；日志/链路查询的端点与查询实现共用同一套规则。
/// </para>
/// </summary>
public static partial class AttributeKeys
{
    /// <summary>属性键是否合法（非空且匹配白名单模式）。</summary>
    public static bool IsValid(string? key) => !string.IsNullOrWhiteSpace(key) && Pattern().IsMatch(key);

    /// <summary>属性键白名单：字母数字与 <c>. _ : - / @</c>，长度 1~128。</summary>
    [GeneratedRegex(@"^[A-Za-z0-9._:\-/@]{1,128}$", RegexOptions.CultureInvariant)]
    public static partial Regex Pattern();
}
