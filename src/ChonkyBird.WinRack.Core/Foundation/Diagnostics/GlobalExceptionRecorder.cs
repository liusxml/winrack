using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ChonkyBird.WinRack.Core.Foundation.Paths;

namespace ChonkyBird.WinRack.Core.Foundation.Diagnostics;

/// <summary>
/// Records unhandled exceptions safely with secret redaction, forced disk flush, and temporary/stderr fallbacks.
/// </summary>
public sealed class GlobalExceptionRecorder
{
    private static readonly UTF8Encoding s_utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly IWinRackPathProvider _pathProvider;
    private readonly ProcessRole _role;
    private readonly Lock _roleSync;
    private readonly TimeProvider _timeProvider;
    private readonly string _fallbackTempDirectory;
    private readonly TextWriter? _fallbackErrorWriter;

    /// <summary>
    /// Initializes a new <see cref="GlobalExceptionRecorder"/>.
    /// </summary>
    /// <param name="pathProvider">WinRack path provider.</param>
    /// <param name="role">Process role generating crash records.</param>
    /// <param name="timeProvider">Optional time provider; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="fallbackTempDirectory">Optional temporary directory used if the primary logs directory is unwritable.</param>
    /// <param name="fallbackErrorWriter">Optional fallback text writer (such as <c>stderr</c>) used when file fallbacks fail.</param>
    public GlobalExceptionRecorder(
        IWinRackPathProvider pathProvider,
        ProcessRole role,
        TimeProvider? timeProvider = null,
        string? fallbackTempDirectory = null,
        TextWriter? fallbackErrorWriter = null)
    {
        ArgumentNullException.ThrowIfNull(pathProvider);

        _pathProvider = pathProvider;
        _role = role;
        _roleSync = LogWriteCoordinator.GetRoleLock(_pathProvider.LogsDirectory, role);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _fallbackTempDirectory = string.IsNullOrWhiteSpace(fallbackTempDirectory)
            ? Path.GetTempPath()
            : Path.GetFullPath(fallbackTempDirectory);
        _fallbackErrorWriter = fallbackErrorWriter;
    }

    /// <summary>
    /// Records an unhandled exception without throwing secondary exceptions.
    /// </summary>
    /// <param name="exception">The exception to record.</param>
    /// <param name="context">Short identifier describing the crash boundary (for example, <c>AppDomain.UnhandledException</c>).</param>
    /// <returns>The written log file path, or <see langword="null"/> if only the fallback writer succeeded or all sinks failed.</returns>
    public string? RecordException(Exception exception, string context)
    {
        ArgumentNullException.ThrowIfNull(exception);
        ArgumentException.ThrowIfNullOrWhiteSpace(context);

        var nowUtc = _timeProvider.GetUtcNow();
        var payload = BuildSafeRedactedPayload(nowUtc, exception, context);
        var payloadBytes = s_utf8NoBom.GetBytes(payload + "\n");

        var primaryPath = PerRoleRollingFileLoggerProvider.BuildDailyBasePath(
            _pathProvider.LogsDirectory,
            _role,
            DateOnly.FromDateTime(nowUtc.UtcDateTime));

        if (TryAppendPrimary(primaryPath, payloadBytes))
        {
            return primaryPath;
        }

        var stamp = nowUtc.ToString("yyyyMMddTHHmmssfffZ", CultureInfo.InvariantCulture);
        var fallbackFile = Path.Combine(_fallbackTempDirectory, $"winrack-crash-{_role.ToFileToken()}-{stamp}.log");

        if (TryAppendToFile(_fallbackTempDirectory, fallbackFile, payloadBytes))
        {
            return fallbackFile;
        }

        if (_fallbackErrorWriter is not null)
        {
            try
            {
                _fallbackErrorWriter.WriteLine(payload);
                _fallbackErrorWriter.Flush();
            }
            catch (IOException)
            {
                // Never propagate secondary exceptions from crash recorder.
            }
            catch (ObjectDisposedException)
            {
                // Never propagate secondary exceptions from crash recorder.
            }
        }

        return null;
    }

    private string BuildSafeRedactedPayload(DateTimeOffset nowUtc, Exception exception, string context)
    {
        var exceptionType = exception.GetType().FullName ?? nameof(Exception);
        string formattedException;
        try
        {
            formattedException = exception.ToString();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not AccessViolationException)
        {
            string? messageFallback = null;
            try
            {
                messageFallback = exception.Message;
            }
            catch (Exception innerEx) when (innerEx is not OutOfMemoryException and not AccessViolationException)
            {
                messageFallback = null;
            }

            formattedException = string.IsNullOrWhiteSpace(messageFallback)
                ? string.Create(CultureInfo.InvariantCulture, $"{exceptionType}: <exception formatting failed: {ex.GetType().Name}>")
                : string.Create(CultureInfo.InvariantCulture, $"{exceptionType}: {messageFallback}");
        }

        var raw = string.Create(
            CultureInfo.InvariantCulture,
            $"{nowUtc:yyyy-MM-ddTHH:mm:ss.fffZ} [CRIT] [{context}] [Role={_role}] [PID={Environment.ProcessId}] {formattedException}");

        try
        {
            return SensitiveDataRedactor.Redact(raw);
        }
        catch (RegexMatchTimeoutException)
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"{nowUtc:yyyy-MM-ddTHH:mm:ss.fffZ} [CRIT] [{context}] [Role={_role}] [PID={Environment.ProcessId}] {exceptionType}: <redaction timed out>");
        }
    }

    private bool TryAppendPrimary(string filePath, byte[] payloadBytes)
    {
        lock (_roleSync)
        {
            return TryAppendToFile(_pathProvider.LogsDirectory, filePath, payloadBytes);
        }
    }

    private static bool TryAppendToFile(string directory, string filePath, byte[] payloadBytes)
    {
        try
        {
            Directory.CreateDirectory(directory);
            using var stream = LogWriteCoordinator.OpenExclusiveAppend(filePath);
            LogWriteCoordinator.AppendLine(stream, payloadBytes, flushToDisk: true);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }
}
