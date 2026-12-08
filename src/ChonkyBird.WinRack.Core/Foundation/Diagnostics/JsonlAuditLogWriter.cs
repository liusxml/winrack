using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;

namespace ChonkyBird.WinRack.Core.Foundation.Diagnostics;

/// <summary>
/// Persists redacted audit logs into monthly per-role JSONL files (<c>audit-&lt;role&gt;-yyyyMM.jsonl</c>).
/// </summary>
public sealed class JsonlAuditLogWriter : IAuditLogWriter, IDisposable
{
    /// <summary>
    /// Default audit retention period in months (12 months).
    /// </summary>
    public const int DefaultRetentionMonths = 12;

    private static readonly UTF8Encoding s_utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> s_fileGates = new(StringComparer.OrdinalIgnoreCase);

    private readonly IWinRackPathProvider _pathProvider;
    private readonly ProcessRole _role;
    private readonly string _roleToken;
    private readonly TimeProvider _timeProvider;
    private readonly int _retentionMonths;
    private bool _disposed;

    /// <summary>
    /// Initializes a new <see cref="JsonlAuditLogWriter"/>.
    /// </summary>
    /// <param name="pathProvider">WinRack path provider.</param>
    /// <param name="role">Process role owning writes performed by this instance.</param>
    /// <param name="timeProvider">Optional time provider; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="retentionMonths">Number of monthly shards to retain per role.</param>
    public JsonlAuditLogWriter(
        IWinRackPathProvider pathProvider,
        ProcessRole role,
        TimeProvider? timeProvider = null,
        int retentionMonths = DefaultRetentionMonths)
    {
        ArgumentNullException.ThrowIfNull(pathProvider);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(retentionMonths);

        _pathProvider = pathProvider;
        _role = role;
        _roleToken = role.ToFileToken();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _retentionMonths = retentionMonths;
    }

    /// <inheritdoc />
    public async Task<WinRackResult> WriteAsync(AuditLogEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var nowUtc = _timeProvider.GetUtcNow();
        var shardMonth = entry.TimestampUtc == default ? nowUtc : entry.TimestampUtc;
        var currentTotalMonths = (nowUtc.UtcDateTime.Year * 12) + nowUtc.UtcDateTime.Month;
        var shardTotalMonths = (shardMonth.UtcDateTime.Year * 12) + shardMonth.UtcDateTime.Month;
        if (currentTotalMonths - shardTotalMonths >= _retentionMonths)
        {
            return WinRackResult.Fail(
                WinRackErrorCode.ValidationFailed,
                "Audit entry timestamp precedes the configured retention window.");
        }

        var redactedEntry = entry with
        {
            TimestampUtc = shardMonth,
            Role = _role,
            Operation = SensitiveDataRedactor.Redact(entry.Operation),
            Target = SensitiveDataRedactor.Redact(entry.Target),
            Detail = SensitiveDataRedactor.Redact(entry.Detail),
        };

        var jsonLine = JsonSerializer.Serialize(redactedEntry, FoundationJsonContext.Default.AuditLogEntry);
        var lineBytes = s_utf8NoBom.GetBytes(jsonLine + "\n");
        var monthStamp = shardMonth.ToString("yyyyMM", CultureInfo.InvariantCulture);
        var filePath = Path.GetFullPath(Path.Combine(_pathProvider.AuditDirectory, $"audit-{_roleToken}-{monthStamp}.jsonl"));
        var fileGate = s_fileGates.GetOrAdd(filePath, static _ => new SemaphoreSlim(1, 1));

        try
        {
            await fileGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return WinRackResult.Fail(WinRackErrorCode.Cancelled, "Audit write was cancelled.");
        }

        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Directory.CreateDirectory(_pathProvider.AuditDirectory);
            PruneExpiredShards(nowUtc);

            await using var stream = await OpenExclusiveAppendAsync(filePath, cancellationToken).ConfigureAwait(false);
            await AppendWithNewlineBoundaryAsync(stream, lineBytes, cancellationToken).ConfigureAwait(false);
            return WinRackResult.Ok();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return WinRackResult.Fail(WinRackErrorCode.Cancelled, "Audit write was cancelled.");
        }
        catch (IOException ex)
        {
            return WinRackResult.Fail(WinRackErrorCode.GeneralError, ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return WinRackResult.Fail(WinRackErrorCode.GeneralError, ex.Message);
        }
        catch (NotSupportedException ex)
        {
            return WinRackResult.Fail(WinRackErrorCode.GeneralError, ex.Message);
        }
        finally
        {
            fileGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<WinRackResult<IReadOnlyList<AuditLogEntry>>> ReadMergedAsync(
        int? limit = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        try
        {
            if (!Directory.Exists(_pathProvider.AuditDirectory))
            {
                return WinRackResult.Ok<IReadOnlyList<AuditLogEntry>>([]);
            }

            var nowUtc = _timeProvider.GetUtcNow();
            var currentTotalMonths = (nowUtc.UtcDateTime.Year * 12) + nowUtc.UtcDateTime.Month;
            var entries = new List<AuditLogEntry>();
            foreach (var filePath in Directory.EnumerateFiles(_pathProvider.AuditDirectory, "audit-*.jsonl"))
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (TryParseShardTotalMonths(filePath, out var shardTotalMonths)
                    && currentTotalMonths - shardTotalMonths >= _retentionMonths)
                {
                    continue;
                }

                try
                {
                    await using var stream = new FileStream(
                        filePath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(stream, s_utf8NoBom);

                    while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
                    {
                        if (string.IsNullOrWhiteSpace(line))
                        {
                            continue;
                        }

                        try
                        {
                            var parsed = JsonSerializer.Deserialize(line, FoundationJsonContext.Default.AuditLogEntry);
                            if (parsed is not null)
                            {
                                entries.Add(parsed);
                            }
                        }
                        catch (JsonException)
                        {
                            // Tolerate partially flushed lines during concurrent readers.
                        }
                    }
                }
                catch (FileNotFoundException)
                {
                    // Skip shards deleted/pruned between enumeration and open.
                }
                catch (DirectoryNotFoundException)
                {
                    // Skip if directory disappeared between enumeration and open.
                }
            }

            entries.Sort(static (left, right) => right.TimestampUtc.CompareTo(left.TimestampUtc));

            IReadOnlyList<AuditLogEntry> result = limit is > 0 && entries.Count > limit.Value
                ? entries.Slice(0, limit.Value)
                : entries;

            return WinRackResult.Ok(result);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return WinRackResult.Fail<IReadOnlyList<AuditLogEntry>>(WinRackErrorCode.Cancelled, "Audit read was cancelled.");
        }
        catch (IOException ex)
        {
            return WinRackResult.Fail<IReadOnlyList<AuditLogEntry>>(WinRackErrorCode.GeneralError, ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return WinRackResult.Fail<IReadOnlyList<AuditLogEntry>>(WinRackErrorCode.GeneralError, ex.Message);
        }
        catch (NotSupportedException ex)
        {
            return WinRackResult.Fail<IReadOnlyList<AuditLogEntry>>(WinRackErrorCode.GeneralError, ex.Message);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _disposed = true;
    }

    private async Task<FileStream> OpenExclusiveAppendAsync(string filePath, CancellationToken cancellationToken)
    {
        const int maxAttempts = 25;
        for (var attempt = 1; attempt < maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return LogWriteCoordinator.CreateExclusiveAppendStream(filePath);
            }
            catch (IOException)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(10), _timeProvider, cancellationToken).ConfigureAwait(false);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return LogWriteCoordinator.CreateExclusiveAppendStream(filePath);
    }

    private static async Task AppendWithNewlineBoundaryAsync(
        FileStream stream,
        byte[] lineBytes,
        CancellationToken cancellationToken)
    {
        if (stream.Length > 0)
        {
            stream.Seek(-1, SeekOrigin.End);
            var lastByte = stream.ReadByte();
            stream.Seek(0, SeekOrigin.End);
            if (lastByte != '\n')
            {
                stream.WriteByte((byte)'\n');
            }
        }
        else
        {
            stream.Seek(0, SeekOrigin.End);
        }

        await stream.WriteAsync(lineBytes, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        stream.Flush(flushToDisk: true);
    }

    private void PruneExpiredShards(DateTimeOffset nowUtc)
    {
        if (!Directory.Exists(_pathProvider.AuditDirectory))
        {
            return;
        }

        var prefix = $"audit-{_roleToken}-";
        var currentTotalMonths = (nowUtc.UtcDateTime.Year * 12) + nowUtc.UtcDateTime.Month;

        foreach (var path in Directory.EnumerateFiles(_pathProvider.AuditDirectory, $"{prefix}*.jsonl"))
        {
            var stem = Path.GetFileNameWithoutExtension(path);
            if (stem.Length != prefix.Length + 6 || !TryParseShardTotalMonths(path, out var shardTotalMonths))
            {
                continue;
            }

            if (currentTotalMonths - shardTotalMonths >= _retentionMonths)
            {
                var fullPath = Path.GetFullPath(path);
                var gate = s_fileGates.GetOrAdd(fullPath, static _ => new SemaphoreSlim(1, 1));
                if (!gate.Wait(0))
                {
                    continue;
                }

                try
                {
                    File.Delete(fullPath);
                }
                catch (IOException)
                {
                    // Skip files in use by another reader or writer.
                }
                catch (UnauthorizedAccessException)
                {
                    // Skip files without delete permission.
                }
                finally
                {
                    gate.Release();
                }
            }
        }
    }

    private static bool TryParseShardTotalMonths(string filePath, out int shardTotalMonths)
    {
        shardTotalMonths = 0;
        var stem = Path.GetFileNameWithoutExtension(filePath);
        var lastDash = stem.LastIndexOf('-');
        if (lastDash < 0 || stem.Length - lastDash - 1 != 6)
        {
            return false;
        }

        var monthSpan = stem.AsSpan(lastDash + 1, 6);
        if (!int.TryParse(monthSpan[..4], NumberStyles.None, CultureInfo.InvariantCulture, out var year)
            || !int.TryParse(monthSpan[4..6], NumberStyles.None, CultureInfo.InvariantCulture, out var month)
            || month is < 1 or > 12)
        {
            return false;
        }

        shardTotalMonths = (year * 12) + month;
        return true;
    }
}
