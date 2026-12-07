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

    private readonly Lock _sync = new();
    private readonly IWinRackPathProvider _pathProvider;
    private readonly ProcessRole _role;
    private readonly string _roleToken;
    private readonly TimeProvider _timeProvider;
    private readonly LogLevel _minLevel;
    private readonly long _maxFileSizeBytes;
    private readonly int _retentionDays;

    private DateOnly _activeDate;
    private string? _activeFilePath;
    private FileStream? _stream;
    private StreamWriter? _writer;
    private long _currentFileBytes;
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
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            EnsureWriterForTimestamp(_timeProvider.GetUtcNow(), additionalBytes: 0);
            return _activeFilePath!;
        }
    }

    /// <summary>
    /// Flushes buffered log entries to disk.
    /// </summary>
    /// <param name="flushToDisk">Whether to flush OS file buffers immediately.</param>
    public void Flush(bool flushToDisk = false)
    {
        lock (_sync)
        {
            if (_disposed || _writer is null || _stream is null)
            {
                return;
            }

            _writer.Flush();
            _stream.Flush(flushToDisk);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CloseCurrentWriter(flushToDisk: true);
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
            sb.AppendLine();
            sb.Append(sanitizedException);
        }

        var line = sb.ToString();
        var lineBytes = s_utf8NoBom.GetByteCount(line) + s_utf8NoBom.GetByteCount(Environment.NewLine);

        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            EnsureWriterForTimestamp(nowUtc, lineBytes);
            _writer!.WriteLine(line);
            _writer.Flush();
            _currentFileBytes += lineBytes;
        }
    }

    private void EnsureWriterForTimestamp(DateTimeOffset nowUtc, int additionalBytes)
    {
        var date = DateOnly.FromDateTime(nowUtc.UtcDateTime);

        if (_writer is not null && date == _activeDate)
        {
            if (additionalBytes <= 0 || _currentFileBytes == 0 || _currentFileBytes + additionalBytes <= _maxFileSizeBytes)
            {
                return;
            }

            var nextSequence = FindNextAvailableSequence(date, startIndex: 1, additionalBytes);
            OpenLogFile(BuildSequencedPath(date, nextSequence));
            return;
        }

        CloseCurrentWriter(flushToDisk: false);
        Directory.CreateDirectory(_pathProvider.LogsDirectory);
        _activeDate = date;
        PruneExpiredLogs(date);

        var selectedPath = SelectPathForDate(date, additionalBytes);
        OpenLogFile(selectedPath);
    }

    private string SelectPathForDate(DateOnly date, int additionalBytes)
    {
        var basePath = BuildDailyBasePath(_pathProvider.LogsDirectory, _role, date);
        if (!File.Exists(basePath))
        {
            return basePath;
        }

        var baseSize = new FileInfo(basePath).Length;
        if (baseSize == 0 || baseSize + additionalBytes <= _maxFileSizeBytes)
        {
            return basePath;
        }

        var nextSequence = FindNextAvailableSequence(date, startIndex: 1, additionalBytes);
        return BuildSequencedPath(date, nextSequence);
    }

    private int FindNextAvailableSequence(DateOnly date, int startIndex, int additionalBytes)
    {
        var index = startIndex;
        while (true)
        {
            var candidate = BuildSequencedPath(date, index);
            if (!File.Exists(candidate))
            {
                return index;
            }

            var size = new FileInfo(candidate).Length;
            if (size == 0 || size + additionalBytes <= _maxFileSizeBytes)
            {
                return index;
            }

            index++;
        }
    }

    private string BuildSequencedPath(DateOnly date, int sequence)
    {
        var stamp = date.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var suffix = sequence.ToString("D3", CultureInfo.InvariantCulture);
        return Path.Combine(_pathProvider.LogsDirectory, $"winrack-{_roleToken}-{stamp}-{suffix}.log");
    }

    private void OpenLogFile(string filePath)
    {
        CloseCurrentWriter(flushToDisk: false);

        _stream = new FileStream(filePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        _writer = new StreamWriter(_stream, s_utf8NoBom, bufferSize: 4096, leaveOpen: true)
        {
            NewLine = "\n",
        };
        _activeFilePath = filePath;
        _currentFileBytes = _stream.Length;
    }

    private void CloseCurrentWriter(bool flushToDisk)
    {
        if (_writer is not null)
        {
            try
            {
                _writer.Flush();
                _writer.Dispose();
            }
            catch (IOException)
            {
                // Best-effort cleanup on close.
            }

            _writer = null;
        }

        if (_stream is not null)
        {
            try
            {
                if (flushToDisk)
                {
                    _stream.Flush(flushToDisk: true);
                }

                _stream.Dispose();
            }
            catch (IOException)
            {
                // Best-effort cleanup on close.
            }

            _stream = null;
        }

        _currentFileBytes = 0;
    }

    private void PruneExpiredLogs(DateOnly currentDate)
    {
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
