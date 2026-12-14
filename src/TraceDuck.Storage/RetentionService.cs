using Microsoft.Extensions.Logging;
using TraceDuck.Core.Storage;

namespace TraceDuck.Storage;

/// <summary>一次保留清理的结果。</summary>
/// <param name="DeletedDays">本次移入 trash 的过期日期（UTC）。</param>
/// <param name="Failures">删除失败的原因（日期 + 错误）。</param>
/// <param name="TrashDeletedFiles">从 trash 中清理掉的过期文件数。</param>
/// <param name="ReclaimedBytes">释放的字节数（按注册表大小统计，仅参考）。</param>
public sealed record RetentionRunResult(
    IReadOnlyList<DateOnly> DeletedDays,
    IReadOnlyList<string> Failures,
    int TrashDeletedFiles,
    long ReclaimedBytes)
{
    /// <summary>没有任何过期的空结果。</summary>
    public static RetentionRunResult Empty { get; } = new([], [], 0, 0);
}

/// <summary>
/// 保留策略清理。设计文档 §5.7.1。
/// <para>
/// 口径：<c>retentionDays = 7</c> 表示保留今天（UTC）+ 前 6 天，共 7 个日文件；
/// 更早的日文件整文件移入 <c>trash/</c>（调用 <see cref="IStorageCatalog.TryDeleteAsync"/>），
/// 随后清理 trash 中超过 7 天的文件。今天（以及未来日期）的日文件永远不会被删除。
/// </para>
/// <para>
/// 单个日文件删除失败只记录错误、不阻塞其它文件，下一轮（每小时）会重试。
/// </para>
/// </summary>
public sealed class RetentionService
{
    /// <summary>trash 中文件的保留天数：移入 trash 后超过这个天数的文件会被真正删除。</summary>
    public const int TrashRetentionDays = 7;

    private readonly IMetaStore _meta;
    private readonly IStorageCatalog _catalog;
    private readonly StoragePaths _paths;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<RetentionService>? _logger;

    public RetentionService(
        IMetaStore meta,
        IStorageCatalog catalog,
        StoragePaths paths,
        TimeProvider? timeProvider = null,
        ILogger<RetentionService>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(meta);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(paths);

        _meta = meta;
        _catalog = catalog;
        _paths = paths;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger;
    }

    /// <summary>
    /// 执行一次保留清理：删除过期日文件（移入 trash）并清理 trash 中过期的文件。
    /// </summary>
    /// <param name="retentionDays">保留天数（今天 + 前 N-1 天）。小于 1 时按 1 处理。</param>
    /// <param name="cancellationToken">取消标记。</param>
    public async Task<RetentionRunResult> RunAsync(int retentionDays, CancellationToken cancellationToken = default)
    {
        var effectiveRetention = Math.Max(1, retentionDays);
        var today = DateOnly.FromDateTime(_timeProvider.GetUtcNow().UtcDateTime);
        // 保留今天 + 前 (N - 1) 天；早于 keepFrom 的日期视为过期
        var keepFrom = today.AddDays(-(effectiveRetention - 1));

        var deletedDays = new List<DateOnly>();
        var failures = new List<string>();
        long reclaimedBytes = 0;

        foreach (var day in _catalog.ListDays())
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (day >= today)
            {
                // 今天（及未来）仍在写入，永远不碰
                continue;
            }

            var record = _meta.GetDayFile(day);

            // 跨天后历史日文件可能还挂着 active（进程长期运行未重启）：先封存，再按保留期决定是否删除
            if (record is { Status: DayFileStatus.Active })
            {
                try
                {
                    await _catalog.TryCloseAsync(day, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    var reason = $"{day:yyyyMMdd}：封存失败：{ex.Message}";
                    failures.Add(reason);
                    _logger?.LogWarning(ex, "保留清理封存历史日文件 {Day} 失败，将在下一轮重试。", day);
                    continue;
                }
            }

            if (day >= keepFrom)
            {
                continue;
            }

            try
            {
                var sizeBytes = EstimateDayBytes(record);
                var removed = await _catalog.TryDeleteAsync(day, cancellationToken).ConfigureAwait(false);

                if (removed)
                {
                    deletedDays.Add(day);
                    reclaimedBytes += sizeBytes;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                var reason = $"{day:yyyyMMdd}：{ex.Message}";
                failures.Add(reason);
                _logger?.LogWarning(ex, "保留清理删除过期日文件 {Day} 失败，将在下一轮重试。", day);
            }
        }

        var trashDeleted = PurgeTrash(today, failures, out var trashBytes);
        reclaimedBytes += trashBytes;

        if (deletedDays.Count > 0 || trashDeleted > 0 || failures.Count > 0)
        {
            _logger?.LogInformation(
                "保留清理完成：保留 {RetentionDays} 天（自 {KeepFrom:yyyyMMdd} 起），删除过期日文件 {DeletedDays} 个（{ReclaimedBytes} 字节），清理 trash 文件 {TrashDeleted} 个，失败 {Failures} 个。",
                effectiveRetention,
                keepFrom,
                deletedDays.Count,
                reclaimedBytes,
                trashDeleted,
                failures.Count);
        }

        return new RetentionRunResult(deletedDays, failures, trashDeleted, reclaimedBytes);
    }

    /// <summary>估算某天日文件的字节数：优先用注册表记录，缺失时按文件大小（含 .wal）统计。</summary>
    private long EstimateDayBytes(DayFileRecord? record)
    {
        if (record?.SizeBytes is { } size)
        {
            return size;
        }

        if (record is null || string.IsNullOrWhiteSpace(record.FileName))
        {
            return 0;
        }

        long total = 0;
        var path = Path.Combine(_paths.TelemetryDirectory, record.FileName);

        foreach (var file in new[] { path, Path.ChangeExtension(path, ".wal") })
        {
            try
            {
                if (File.Exists(file))
                {
                    total += new FileInfo(file).Length;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 文件刚被移动或不可读：跳过
            }
        }

        return total;
    }

    /// <summary>清理 trash 中超过 <see cref="TrashRetentionDays"/> 天的文件。</summary>
    private int PurgeTrash(DateOnly today, List<string> failures, out long deletedBytes)
    {
        deletedBytes = 0;

        if (!Directory.Exists(_paths.TrashDirectory))
        {
            return 0;
        }

        var cutoffUtc = _timeProvider.GetUtcNow().UtcDateTime.AddDays(-TrashRetentionDays);
        var deleted = 0;

        foreach (var file in Directory.EnumerateFiles(_paths.TrashDirectory))
        {
            try
            {
                var info = new FileInfo(file);

                if (info.LastWriteTimeUtc >= cutoffUtc)
                {
                    continue;
                }

                var size = info.Length;
                info.Delete();
                deleted++;
                deletedBytes += size;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failures.Add($"trash/{Path.GetFileName(file)}：{ex.Message}");
                _logger?.LogWarning(ex, "清理 trash 文件 {File} 失败。", file);
            }
        }

        return deleted;
    }
}
