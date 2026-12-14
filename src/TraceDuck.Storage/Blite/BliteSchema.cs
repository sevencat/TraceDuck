using System.Globalization;

namespace TraceDuck.Storage.Blite;

/// <summary>
/// BLite 日文件的结构定义：文件名与版本。设计文档 §5.10。
/// <para>
/// 一天一个文件 <c>data_yyyyMMdd.blite</c>，内含 <c>logs</c> / <c>spans</c> / <c>traces</c>
/// 三个类型化集合。与 SQLite 后端的差别只在于引擎是文档型 BSON，没有 SQL。
/// </para>
/// </summary>
internal static class BliteSchema
{
    /// <summary>当前日文件结构版本。</summary>
    public const int SchemaVersion = 1;

    /// <summary>某天的日文件名，如 <c>data_20261213.blite</c>。</summary>
    public static string DayFileName(DateOnly day) => $"data_{day:yyyyMMdd}.blite";

    /// <summary>从文件名解析日期；不匹配返回 <see langword="null"/>。</summary>
    public static DateOnly? ParseDayFileName(string fileName)
    {
        var name = Path.GetFileNameWithoutExtension(fileName);

        if (name.Length != "data_yyyyMMdd".Length || !name.StartsWith("data_", StringComparison.Ordinal))
        {
            return null;
        }

        return DateOnly.TryParseExact(
            name[5..],
            "yyyyMMdd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var day)
            ? day
            : null;
    }
}
