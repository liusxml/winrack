using System.Globalization;
using System.Text;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using Microsoft.Extensions.Logging;

namespace ChonkyBird.WinRack.Core.Foundation.Diagnostics;

/// <summary>
/// Writes size-rolled, redacted log files partitioned strictly by <see cref="ProcessRole"/>.
/// </summary>
public sealed class PerRoleRollingFileLoggerProvider : ILoggerProvider
{
    /// <summary>
    /// Default maximum size per rolling log file (10 MB).
    /// </summary>
    public const long DefaultMaxFileSizeBytes = 10L * 1024 * 1024;

    /// <summary>
    /// Default log retention duration in days (7 days).
    /// </summary>
    public const int DefaultRetentionDays = 7;

    private static readonly UTF8Encoding s_utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly Lock _roleSync;
    private readonly IWinRackPathProvider _pathProvider;
    private readonly ProcessRole _role;
    private readonly string _roleToken;
    private readonly TimeProvider _timeProvider;
    private readonly LogLevel _minLevel;
    private readonly long _maxFileSizeBytes;
    private readonly int _retentionDays;

    private DateOnly? _lastPruneDate;
    private string? _lastWrittenPath;
    private bool _disposed;

    /// <summary>
    /// Initializes a new <see cref="PerRoleRollingFileLoggerProvider"/>.
    /// </summary>
    /// <param name="pathProvider">WinRack path provider.</param>
    /// <param name="role">Process role owning this log stream.</param>
    /// <param name="timeProvider">Optional time provider; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="minLevel">Minimum enabled log level.</param>
    /// <param name="maxFileSizeBytes">Maximum file size in bytes before sequential rollover.</param>
    /// <param name="retentionDays">Number of days to retain dated log files.</param>
    public PerRoleRollingFileLoggerProvider(
        IWinRackPathProvider pathProvider,
        ProcessRole role,
        TimeProvider? timeProvider = null,
        LogLevel minLevel = LogLevel.Information,
        long maxFileSizeBytes = DefaultMaxFileSizeBytes,
        int retentionDays = DefaultRetentionDays)
    {
        ArgumentNullException.ThrowIfNull(pathProvider);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxFileSizeBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(retentionDays);

        _pathProvider = pathProvider;
        _role = role;
        _roleToken = role.ToFileToken();
        _roleSync = LogWriteCoordinator.GetRoleLock(_pathProvider.LogsDirectory, role);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _minLevel = minLevel;
        _maxFileSizeBytes = maxFileSizeBytes;
        _retentionDays = retentionDays;
    }

    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(categoryName);
        return new RoleScopedLogger(this, categoryName);
    }

    /// <summary>
    /// Returns the currently active log file path for the current UTC date.
    /// </summary>
    /// <returns>The full path to the active rolling log file.</returns>
    public string GetActiveLogFilePath()
    {
        lock (_roleSync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var nowUtc = _timeProvider.GetUtcNow();
            var date = DateOnly.FromDateTime(nowUtc.UtcDateTime);
            Directory.CreateDirectory(_pathProvider.LogsDirectory);
            EnsurePruned(date);

            var active = SelectCandidatePath(date, requiredAdditionalBytes: 0);
            _lastWrittenPath = active;
            return active;
        }
    }

    /// <summary>
    /// Flushes buffered log entries to disk.
    /// </summary>
    /// <param name="flushToDisk">Whether to flush OS file buffers immediately.</param>
    public void Flush(bool flushToDisk = false)
    {
        lock (_roleSync)
        {
            if (_disposed || !flushToDisk || string.IsNullOrEmpty(_lastWrittenPath) || !File.Exists(_lastWrittenPath))
            {
                return;
            }

            try
            {
                using var stream = LogWriteCoordinator.OpenExclusiveAppend(_lastWrittenPath);
                stream.Flush(flushToDisk: true);
            }
            catch (IOException)
            {
                // Best-effort explicit disk flush.
            }
            catch (UnauthorizedAccessException)
            {
                // Best-effort explicit disk flush.
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_roleSync)
        {
            _disposed = true;
        }
    }

    internal static string BuildDailyBasePath(string logsDirectory, ProcessRole role, DateOnly date)
    {
        var stamp = date.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        return Path.Combine(logsDirectory, $"winrack-{role.ToFileToken()}-{stamp}.log");
    }

    private void WriteEntry(LogLevel logLevel, string categoryName, EventId eventId, string message, Exception? exception)
    {
        var nowUtc = _timeProvider.GetUtcNow();
        var sanitizedMessage = SensitiveDataRedactor.Redact(message);
        var sanitizedException = exception is null ? null : SensitiveDataRedactor.Redact(exception.ToString());

        var sb = new StringBuilder();
        sb.Append(nowUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture));
        sb.Append(" [");
        sb.Append(FormatLevel(logLevel));
        sb.Append("] [");
        sb.Append(categoryName);
        if (eventId.Id != 0)
        {
            sb.Append('#');
            sb.Append(eventId.Id.ToString(CultureInfo.InvariantCulture));
        }

        sb.Append("] ");
        sb.Append(sanitizedMessage);

        if (!string.IsNullOrEmpty(sanitizedException))
        {
            sb.Append('\n');
            sb.Append(sanitizedException);
        }

        sb.Append('\n');
        var payloadBytes = s_utf8NoBom.GetBytes(sb.ToString());
        var date = DateOnly.FromDateTime(nowUtc.UtcDateTime);

        lock (_roleSync)
        {
            if (_disposed)
            {
                return;
            }

            Directory.CreateDirectory(_pathProvider.LogsDirectory);
            EnsurePruned(date);

            var sequence = 0;
            while (true)
            {
                var candidate = sequence == 0
                    ? BuildDailyBasePath(_pathProvider.LogsDirectory, _role, date)
                    : BuildSequencedPath(date, sequence);

                using var stream = LogWriteCoordinator.OpenExclusiveAppend(candidate);
                if (stream.Length > 0 && stream.Length + payloadBytes.Length > _maxFileSizeBytes)
                {
                    sequence++;
                    continue;
                }

                LogWriteCoordinator.AppendLine(stream, payloadBytes, flushToDisk: false);
                _lastWrittenPath = candidate;
                return;
            }
        }
    }

    private string SelectCandidatePath(DateOnly date, int requiredAdditionalBytes)
    {
        var sequence = 0;
        while (true)
        {
            var candidate = sequence == 0
                ? BuildDailyBasePath(_pathProvider.LogsDirectory, _role, date)
                : BuildSequencedPath(date, sequence);

            if (!File.Exists(candidate))
            {
                return candidate;
            }

            var size = new FileInfo(candidate).Length;
            if (size == 0 || size + requiredAdditionalBytes <= _maxFileSizeBytes)
            {
                return candidate;
            }

            sequence++;
        }
    }

    private string BuildSequencedPath(DateOnly date, int sequence)
    {
        var stamp = date.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var suffix = sequence.ToString("D3", CultureInfo.InvariantCulture);
        return Path.Combine(_pathProvider.LogsDirectory, $"winrack-{_roleToken}-{stamp}-{suffix}.log");
    }

    private void EnsurePruned(DateOnly currentDate)
    {
        if (_lastPruneDate == currentDate)
        {
            return;
        }

        _lastPruneDate = currentDate;
        if (!Directory.Exists(_pathProvider.LogsDirectory))
        {
            return;
        }

        var cutoff = currentDate.AddDays(-_retentionDays);
        var prefix = $"winrack-{_roleToken}-";

        foreach (var path in Directory.EnumerateFiles(_pathProvider.LogsDirectory, $"{prefix}*.log"))
        {
            var fileName = Path.GetFileNameWithoutExtension(path);
            if (fileName.Length < prefix.Length + 8)
            {
                continue;
            }

            var dateSpan = fileName.AsSpan(prefix.Length, 8);
            if (!DateOnly.TryParseExact(dateSpan, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var fileDate))
            {
                continue;
            }

            if (fileDate < cutoff)
            {
                try
                {
                    File.Delete(path);
                }
                catch (IOException)
                {
                    // Skip files locked by another reader.
                }
                catch (UnauthorizedAccessException)
                {
                    // Skip files without delete permission.
                }
            }
        }
    }

    private static string FormatLevel(LogLevel logLevel) => logLevel switch
    {
        LogLevel.Trace => "TRCE",
        LogLevel.Debug => "DBUG",
        LogLevel.Information => "INFO",
        LogLevel.Warning => "WARN",
        LogLevel.Error => "FAIL",
        LogLevel.Critical => "CRIT",
        _ => "NONE",
    };

    private sealed class RoleScopedLogger(PerRoleRollingFileLoggerProvider owner, string categoryName) : ILogger
    {
        public IDisposable BeginScope<TState>(TState state)
            where TState : notnull => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None && logLevel >= owner._minLevel;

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

            var formatted = formatter(state, exception);
            if (string.IsNullOrEmpty(formatted) && exception is null)
            {
                return;
            }

            owner.WriteEntry(logLevel, categoryName, eventId, formatted, exception);
        }
    }

    private sealed class NullScope : IDisposable
    {
        public static NullScope Instance { get; } = new();

        public void Dispose()
        {
        }
    }
}
