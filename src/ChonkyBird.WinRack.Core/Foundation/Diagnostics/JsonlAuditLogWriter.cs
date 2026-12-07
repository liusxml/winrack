using System.Globalization;
using System.Text;
using System.Text.Json;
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

    private readonly SemaphoreSlim _writeGate = new(1, 1);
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
    public async Task WriteAsync(AuditLogEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var redactedEntry = entry with
        {
            Role = _role,
            Operation = SensitiveDataRedactor.Redact(entry.Operation),
            Target = SensitiveDataRedactor.Redact(entry.Target),
            Detail = SensitiveDataRedactor.Redact(entry.Detail),
        };

        var jsonLine = JsonSerializer.Serialize(redactedEntry, FoundationJsonContext.Default.AuditLogEntry);
        var nowUtc = _timeProvider.GetUtcNow();
        var shardMonth = redactedEntry.TimestampUtc == default ? nowUtc : redactedEntry.TimestampUtc;
        var monthStamp = shardMonth.ToString("yyyyMM", CultureInfo.InvariantCulture);
        var fileName = $"audit-{_roleToken}-{monthStamp}.jsonl";
        var filePath = Path.Combine(_pathProvider.AuditDirectory, fileName);

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Directory.CreateDirectory(_pathProvider.AuditDirectory);
            PruneExpiredShards(nowUtc);

            await using var stream = new FileStream(filePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            await using var writer = new StreamWriter(stream, s_utf8NoBom, bufferSize: 4096, leaveOpen: true)
            {
                NewLine = "\n",
            };

            await writer.WriteLineAsync(jsonLine.AsMemory(), cancellationToken).ConfigureAwait(false);
            await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            stream.Flush(flushToDisk: true);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<AuditLogEntry>> ReadMergedAsync(int? limit = null, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!Directory.Exists(_pathProvider.AuditDirectory))
        {
            return [];
        }

        var entries = new List<AuditLogEntry>();
        foreach (var filePath in Directory.EnumerateFiles(_pathProvider.AuditDirectory, "audit-*.jsonl"))
        {
            cancellationToken.ThrowIfCancellationRequested();

            await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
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

        entries.Sort(static (left, right) => right.TimestampUtc.CompareTo(left.TimestampUtc));

        if (limit is > 0 && entries.Count > limit.Value)
        {
            return entries.Slice(0, limit.Value);
        }

        return entries;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _writeGate.Dispose();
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
            if (stem.Length != prefix.Length + 6)
            {
                continue;
            }

            if (!int.TryParse(stem.AsSpan(prefix.Length, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var year)
                || !int.TryParse(stem.AsSpan(prefix.Length + 4, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var month)
                || month is < 1 or > 12)
            {
                continue;
            }

            var shardTotalMonths = (year * 12) + month;
            if (currentTotalMonths - shardTotalMonths >= _retentionMonths)
            {
                try
                {
                    File.Delete(path);
                }
                catch (IOException)
                {
                    // Skip files in use by another reader.
                }
                catch (UnauthorizedAccessException)
                {
                    // Skip files without delete permission.
                }
            }
        }
    }
}
