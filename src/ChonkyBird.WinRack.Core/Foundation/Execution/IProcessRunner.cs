using System.Text;
using ChonkyBird.WinRack.Core.Foundation.Errors;

namespace ChonkyBird.WinRack.Core.Foundation.Execution;

/// <summary>
/// Represents a single captured output line emitted during child-process execution.
/// </summary>
/// <param name="Text">Line text received from standard output or standard error.</param>
/// <param name="IsStandardError"><see langword="true"/> if read from standard error; otherwise standard output.</param>
public sealed record ProcessOutputLine(string Text, bool IsStandardError);

/// <summary>
/// Configures how <see cref="IProcessRunner"/> launches and supervises an external child process.
/// </summary>
public sealed record ProcessExecutionRequest
{
    /// <summary>
    /// Default timeout applied to short read-only diagnostic and probe commands (15,000 ms).
    /// </summary>
    public static readonly TimeSpan DefaultShortProbeTimeout = TimeSpan.FromMilliseconds(15_000);

    /// <summary>
    /// Default maximum combined characters buffered across <c>stdout</c> and <c>stderr</c> (2M characters).
    /// </summary>
    public const int DefaultMaxCapturedOutputChars = 2 * 1024 * 1024;

    /// <summary>
    /// Gets the executable path or command name to invoke.
    /// </summary>
    public required string FilePath { get; init; }

    /// <summary>
    /// Gets the command-line arguments passed safely as discrete tokens without shell interpolation.
    /// </summary>
    public IReadOnlyList<string> Arguments { get; init; } = [];

    /// <summary>
    /// Gets the optional working directory for the child process.
    /// </summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>
    /// Gets the execution timeout. Defaults to <see cref="DefaultShortProbeTimeout"/> (<c>15,000 ms</c>);
    /// pass <see langword="null"/> for long-running user-cancellable installations.
    /// </summary>
    public TimeSpan? Timeout { get; init; } = DefaultShortProbeTimeout;

    /// <summary>
    /// Gets a value indicating whether to rebuild the child environment block cleanly from Registry
    /// before overlaying whitelisted process variables. Defaults to <see langword="true"/>.
    /// </summary>
    public bool UseFreshEnvironment { get; init; } = true;

    /// <summary>
    /// Gets optional per-invocation environment variable additions or explicit removals (<see langword="null"/> value).
    /// </summary>
    public IReadOnlyDictionary<string, string?>? AdditionalEnvironmentVariables { get; init; }

    /// <summary>
    /// Gets optional text written to the child process <c>stdin</c>. When <see langword="null"/>, <c>stdin</c> is closed immediately.
    /// </summary>
    public string? StandardInputText { get; init; }

    /// <summary>
    /// Gets a value indicating whether oversized PowerShell <c>-Command</c> invocations automatically fall back to piping via <c>stdin</c>.
    /// </summary>
    public bool EnableLongCommandStdinFallback { get; init; }

    /// <summary>
    /// Gets the estimated command-line character threshold triggering the long PowerShell <c>stdin</c> fallback.
    /// </summary>
    public int LongCommandThresholdChars { get; init; } = 8_000;

    /// <summary>
    /// Gets the optional encoding used to decode standard output. Defaults to UTF-8 without BOM.
    /// </summary>
    public Encoding? StandardOutputEncoding { get; init; }

    /// <summary>
    /// Gets the optional encoding used to decode standard error. Defaults to UTF-8 without BOM.
    /// </summary>
    public Encoding? StandardErrorEncoding { get; init; }

    /// <summary>
    /// Gets the maximum combined character count retained across <c>stdout</c> and <c>stderr</c>.
    /// </summary>
    public int MaxCapturedOutputChars { get; init; } = DefaultMaxCapturedOutputChars;

    /// <summary>
    /// Gets an optional streaming callback invoked synchronously as output lines arrive.
    /// </summary>
    public Action<ProcessOutputLine>? OnOutputLine { get; init; }
}

/// <summary>
/// Summarizes the completed execution of a child process.
/// </summary>
/// <param name="ExitCode">Process exit code.</param>
/// <param name="StandardOutput">Captured standard output lines joined with newlines.</param>
/// <param name="StandardError">Captured standard error lines joined with newlines.</param>
/// <param name="Duration">Measured wall-clock execution duration.</param>
/// <param name="OutputTruncated">Whether combined captured output exceeded the retention limit.</param>
public sealed record ProcessExecutionResult(
    int ExitCode,
    string StandardOutput,
    string StandardError,
    TimeSpan Duration,
    bool OutputTruncated = false);

/// <summary>
/// Executes child processes with Win32 Job Object supervision, closed <c>stdin</c>, and fresh environment support.
/// </summary>
public interface IProcessRunner
{
    /// <summary>
    /// Executes the process described by <paramref name="request"/> and returns captured output or structured failure.
    /// </summary>
    /// <param name="request">Process execution configuration.</param>
    /// <param name="cancellationToken">Caller cancellation token.</param>
    /// <returns>The execution result or a structured failure (<see cref="WinRackErrorCode.ProcessTimeout"/> / <see cref="WinRackErrorCode.Cancelled"/>).</returns>
    ValueTask<WinRackResult<ProcessExecutionResult>> RunAsync(
        ProcessExecutionRequest request,
        CancellationToken cancellationToken = default);
}
