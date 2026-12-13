using Microsoft.Extensions.Logging;

namespace TraceDuck.Storage.Logging;

/// <summary>
/// 把 <see cref="ILogger"/> 写入按天滚动的文件。设计文档 §12。
/// <para>
/// 只负责写文件；控制台输出仍由 ASP.NET Core 默认的控制台 Provider 承担，
/// 因此 <c>appsettings.json</c> 里的 <c>Logging:LogLevel</c> 过滤器对两者同时生效。
/// </para>
/// </summary>
/// <remarks>
/// 创建一次、全进程共享；不要每个请求新建。
/// </remarks>
[ProviderAlias("TraceDuckFile")]
public sealed class FileLoggerProvider : ILoggerProvider, ISupportExternalScope
{
    private readonly FileLoggerOptions _options;
    private readonly DailyRollingFileWriter _writer;
    private IExternalScopeProvider? _scopeProvider;

    public FileLoggerProvider(FileLoggerOptions options)
        : this(options, TimeProvider.System)
    {
    }

    public FileLoggerProvider(FileLoggerOptions options, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _options = options;
        _writer = new DailyRollingFileWriter(options, timeProvider);
    }

    /// <summary>当前日志文件路径；未写入过时为 <see langword="null"/>。</summary>
    public string? CurrentFilePath => _writer.CurrentFilePath;

    /// <summary>清理过期文件，返回删除数量。</summary>
    public int PurgeExpiredFiles() => _writer.PurgeExpiredFiles();

    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    /// <inheritdoc />
    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopeProvider = scopeProvider;

    /// <inheritdoc />
    public void Dispose() => _writer.Dispose();

    internal bool IsEnabled(LogLevel level) => level != LogLevel.None && level >= _options.MinLevel;

    internal void Write(LogLevel level, string category, string message, Exception? exception, IReadOnlyList<object?> scopes)
    {
        var timestamp = _writer.UtcNow.UtcDateTime
            .ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);

        var builder = new System.Text.StringBuilder(256);
        builder.Append(timestamp)
            .Append(" [")
            .Append(level)
            .Append("] ")
            .Append(category)
            .Append(": ")
            .Append(message);

        if (scopes.Count > 0)
        {
            builder.Append(" | scopes=").Append(string.Join(">", scopes));
        }

        if (exception is not null)
        {
            builder.AppendLine().Append(exception);
        }

        _writer.WriteLine(builder.ToString());
    }

    internal IExternalScopeProvider? ScopeProvider => _scopeProvider;

    private sealed class FileLogger : ILogger
    {
        private readonly FileLoggerProvider _provider;
        private readonly string _category;

        public FileLogger(FileLoggerProvider provider, string category)
        {
            _provider = provider;
            _category = category;
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => _provider.ScopeProvider?.Push(state);

        public bool IsEnabled(LogLevel logLevel) => _provider.IsEnabled(logLevel);

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);

            if (!IsEnabled(logLevel))
            {
                return;
            }

            var scopes = new List<object?>(2);
            _provider.ScopeProvider?.ForEachScope(static (scope, list) => list.Add(scope), scopes);

            _provider.Write(logLevel, _category, formatter(state, exception), exception, scopes);
        }
    }
}
