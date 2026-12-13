namespace TraceDuck.Core.Configuration;

/// <summary>
/// 数据目录解析。设计文档 §5.1、§14。
/// <para>
/// 规则（与进程当前工作目录无关）：
/// 未配置 → <c>&lt;exe目录&gt;/data</c>；相对路径 → 相对 exe 目录解析；绝对路径 → 原样规范化。
/// </para>
/// </summary>
public static class DataDirectoryResolver
{
    /// <summary>未配置时使用的默认子目录名。</summary>
    public const string DefaultFolderName = "data";

    /// <summary>
    /// 解析数据根目录的绝对路径。不会创建目录。
    /// </summary>
    /// <param name="configured">配置值；空或空白表示使用默认值。</param>
    /// <param name="baseDirectory">exe 所在目录，通常为 <see cref="AppContext.BaseDirectory"/>。</param>
    public static string Resolve(string? configured, string baseDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDirectory);

        var root = string.IsNullOrWhiteSpace(configured) ? DefaultFolderName : configured.Trim();

        return Path.IsPathRooted(root)
            ? Path.GetFullPath(root)
            : Path.GetFullPath(Path.Combine(baseDirectory, root));
    }
}
