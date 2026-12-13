using Microsoft.Extensions.Logging;

namespace TraceDuck.Storage.Logging;

/// <summary>
/// 内部文件日志配置。设计文档 §12、§14（<c>Logging:RetainDays</c>）。
/// </summary>
public sealed class FileLoggerOptions
{
    /// <summary>日志目录，通常是 <c>&lt;DataDir&gt;/logs</c>。为空表示不写文件日志。</summary>
    public string Directory { get; set; } = string.Empty;

    /// <summary>保留天数，默认 7；小于 1 表示只保留当天。</summary>
    public int RetainDays { get; set; } = 7;

    /// <summary>最低写入级别，默认 <see cref="LogLevel.Information"/>。</summary>
    public LogLevel MinLevel { get; set; } = LogLevel.Information;

    /// <summary>单文件大小上限（字节），默认 32 MB；超过后写入 <c>.1</c> 备份并重开，避免单日文件无限增长。</summary>
    public long MaxFileBytes { get; set; } = 32L * 1024 * 1024;

    /// <summary>文件名前缀，最终文件名为 <c>{Prefix}-yyyyMMdd.log</c>。</summary>
    public string FileNamePrefix { get; set; } = "traceduck";
}
