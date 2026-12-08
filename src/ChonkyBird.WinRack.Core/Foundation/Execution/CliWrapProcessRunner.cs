using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Interop;
using CliWrap;
using CliWrap.EventStream;

namespace ChonkyBird.WinRack.Core.Foundation.Execution;

/// <summary>
/// Executes child processes via <c>CliWrap</c> with Win32 Job Object process-tree cleanup,
/// closed <c>stdin</c> by default, bounded output capture, and long PowerShell <c>stdin</c> fallback.
/// </summary>
public sealed class CliWrapProcessRunner : IProcessRunner
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly IFreshEnvironmentProvider _freshEnvironmentProvider;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new <see cref="CliWrapProcessRunner"/>.
    /// </summary>
    /// <param name="freshEnvironmentProvider">Provider rebuilding clean environment blocks.</param>
    /// <param name="timeProvider">Optional time provider; defaults to <see cref="TimeProvider.System"/>.</param>
    public CliWrapProcessRunner(
        IFreshEnvironmentProvider freshEnvironmentProvider,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(freshEnvironmentProvider);

        _freshEnvironmentProvider = freshEnvironmentProvider;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<ProcessExecutionResult>> RunAsync(
        ProcessExecutionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var validationFailure = ValidateRequest(request);
        if (validationFailure is not null)
        {
            return WinRackResult.Fail<ProcessExecutionResult>(validationFailure.Value.Code, validationFailure.Value.Detail);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return WinRackResult.Fail<ProcessExecutionResult>(
                WinRackErrorCode.Cancelled,
                "Process execution was cancelled before launch.");
        }

        var (effectiveArguments, effectiveStdinText) = ResolveArgumentsAndStdin(request);
        var command = BuildCliWrapCommand(request, effectiveArguments, effectiveStdinText);

        var stdoutEncoding = request.StandardOutputEncoding ?? Utf8NoBom;
        var stderrEncoding = request.StandardErrorEncoding ?? Utf8NoBom;

        var startTimestamp = Stopwatch.GetTimestamp();
        using var jobObject = new Win32JobObject();
        using var timeoutCts = request.Timeout is { } timeout
            ? new CancellationTokenSource(timeout, _timeProvider)
            : null;
        using var linkedCts = timeoutCts is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token)
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        using var jobTerminationRegistration = linkedCts.Token.Register(() => jobObject.Terminate(1));

        var stdoutBuilder = new StringBuilder();
        var stderrBuilder = new StringBuilder();
        var remainingBudget = request.MaxCapturedOutputChars;
        var outputTruncated = false;

        try
        {
            var exitCode = 0;

            await foreach (var cmdEvent in command
                .ListenAsync(stdoutEncoding, stderrEncoding, linkedCts.Token, CancellationToken.None)
                .ConfigureAwait(false))
            {
                switch (cmdEvent)
                {
                    case StartedCommandEvent started:
                        jobObject.TryAssignProcess(started.ProcessId);
                        if (linkedCts.IsCancellationRequested)
                        {
                            jobObject.Terminate(1);
                        }

                        break;

                    case StandardOutputCommandEvent stdOut:
                        request.OnOutputLine?.Invoke(new ProcessOutputLine(stdOut.Text, IsStandardError: false));
                        AppendBoundedLine(stdoutBuilder, stdOut.Text, ref remainingBudget, ref outputTruncated);
                        break;

                    case StandardErrorCommandEvent stdErr:
                        request.OnOutputLine?.Invoke(new ProcessOutputLine(stdErr.Text, IsStandardError: true));
                        AppendBoundedLine(stderrBuilder, stdErr.Text, ref remainingBudget, ref outputTruncated);
                        break;

                    case ExitedCommandEvent exited:
                        exitCode = exited.ExitCode;
                        break;
                }
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return BuildCancelledFailure();
            }

            if (timeoutCts?.IsCancellationRequested == true)
            {
                return BuildTimeoutFailure(request.Timeout!.Value);
            }

            return WinRackResult.Ok(new ProcessExecutionResult(
                exitCode,
                stdoutBuilder.ToString(),
                stderrBuilder.ToString(),
                Stopwatch.GetElapsedTime(startTimestamp),
                outputTruncated));
        }
        catch (OperationCanceledException)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return BuildCancelledFailure();
            }

            if (timeoutCts?.IsCancellationRequested == true && request.Timeout is { } requestedTimeout)
            {
                return BuildTimeoutFailure(requestedTimeout);
            }

            return BuildCancelledFailure();
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            return WinRackResult.Fail<ProcessExecutionResult>(
                WinRackErrorCode.GeneralError,
                SensitiveDataRedactor.Redact(ex.Message));
        }
    }

    private Command BuildCliWrapCommand(
        ProcessExecutionRequest request,
        IReadOnlyList<string> effectiveArguments,
        string? effectiveStdinText)
    {
        var command = Cli.Wrap(request.FilePath)
            .WithArguments(effectiveArguments)
            .WithValidation(CommandResultValidation.None)
            .WithStandardInputPipe(effectiveStdinText is null
                ? PipeSource.Null
                : PipeSource.FromString(effectiveStdinText, Utf8NoBom));

        if (!string.IsNullOrWhiteSpace(request.WorkingDirectory))
        {
            command = command.WithWorkingDirectory(request.WorkingDirectory);
        }

        Dictionary<string, string?>? envOverrides = null;
        if (request.UseFreshEnvironment)
        {
            envOverrides = new Dictionary<string, string?>(
                _freshEnvironmentProvider.BuildChildEnvironmentOverrides(),
                StringComparer.OrdinalIgnoreCase);
        }

        if (request.AdditionalEnvironmentVariables is { Count: > 0 } extra)
        {
            envOverrides ??= new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in extra)
            {
                envOverrides[entry.Key] = entry.Value;
            }
        }

        return envOverrides is { Count: > 0 }
            ? command.WithEnvironmentVariables(envOverrides)
            : command;
    }

    private static (IReadOnlyList<string> Arguments, string? StdinText) ResolveArgumentsAndStdin(ProcessExecutionRequest request)
    {
        if (!request.EnableLongCommandStdinFallback || request.StandardInputText is not null)
        {
            return (request.Arguments, request.StandardInputText);
        }

        var exeName = Path.GetFileName(request.FilePath.Trim());
        var isPowerShell =
            string.Equals(exeName, "pwsh.exe", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(exeName, "pwsh", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(exeName, "powershell.exe", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(exeName, "powershell", StringComparison.OrdinalIgnoreCase);

        if (!isPowerShell || request.Arguments.Count < 2)
        {
            return (request.Arguments, null);
        }

        var estimatedLength = request.FilePath.Length;
        foreach (var arg in request.Arguments)
        {
            estimatedLength += 1 + (arg?.Length ?? 0);
        }

        if (estimatedLength <= request.LongCommandThresholdChars)
        {
            return (request.Arguments, null);
        }

        var commandIndex = -1;
        for (var i = 0; i < request.Arguments.Count - 1; i++)
        {
            var token = request.Arguments[i];
            if (string.Equals(token, "-Command", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(token, "-c", StringComparison.OrdinalIgnoreCase))
            {
                commandIndex = i;
                break;
            }
        }

        if (commandIndex < 0 || commandIndex != request.Arguments.Count - 2)
        {
            return (request.Arguments, null);
        }

        var script = request.Arguments[commandIndex + 1];
        if (string.IsNullOrEmpty(script) || string.Equals(script, "-", StringComparison.Ordinal))
        {
            return (request.Arguments, null);
        }

        var rewrittenArgs = new List<string>(request.Arguments.Count + 2);
        var hasNoProfile = false;
        var hasNonInteractive = false;

        for (var i = 0; i < request.Arguments.Count; i++)
        {
            if (i == commandIndex || i == commandIndex + 1)
            {
                continue;
            }

            var arg = request.Arguments[i];
            if (string.Equals(arg, "-NoProfile", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(arg, "-NoP", StringComparison.OrdinalIgnoreCase))
            {
                hasNoProfile = true;
            }
            else if (string.Equals(arg, "-NonInteractive", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(arg, "-NonI", StringComparison.OrdinalIgnoreCase))
            {
                hasNonInteractive = true;
            }

            rewrittenArgs.Add(arg);
        }

        if (!hasNoProfile)
        {
            rewrittenArgs.Add("-NoProfile");
        }

        if (!hasNonInteractive)
        {
            rewrittenArgs.Add("-NonInteractive");
        }

        rewrittenArgs.Add("-Command");
        rewrittenArgs.Add("-");

        return (rewrittenArgs, $"{script}\r\n");
    }

    private static WinRackFailure? ValidateRequest(ProcessExecutionRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.FilePath))
        {
            return new WinRackFailure(WinRackErrorCode.ValidationFailed, "Target executable path cannot be empty.");
        }

        if (request.Timeout is { } timeout && timeout <= TimeSpan.Zero)
        {
            return new WinRackFailure(WinRackErrorCode.ValidationFailed, "Process timeout must be positive when specified.");
        }

        if (request.LongCommandThresholdChars <= 0)
        {
            return new WinRackFailure(WinRackErrorCode.ValidationFailed, "LongCommandThresholdChars must be positive.");
        }

        if (request.MaxCapturedOutputChars <= 0)
        {
            return new WinRackFailure(WinRackErrorCode.ValidationFailed, "MaxCapturedOutputChars must be positive.");
        }

        return null;
    }

    private static void AppendBoundedLine(
        StringBuilder builder,
        string line,
        ref int remainingBudget,
        ref bool outputTruncated)
    {
        if (remainingBudget <= 0)
        {
            outputTruncated = true;
            return;
        }

        if (builder.Length > 0)
        {
            if (remainingBudget <= 1)
            {
                remainingBudget = 0;
                outputTruncated = true;
                return;
            }

            builder.Append('\n');
            remainingBudget--;
        }

        if (line.Length <= remainingBudget)
        {
            builder.Append(line);
            remainingBudget -= line.Length;
            return;
        }

        builder.Append(line.AsSpan(0, remainingBudget));
        remainingBudget = 0;
        outputTruncated = true;
    }

    private static WinRackResult<ProcessExecutionResult> BuildTimeoutFailure(TimeSpan timeout)
        => WinRackResult.Fail<ProcessExecutionResult>(
            WinRackErrorCode.ProcessTimeout,
            $"Process exceeded the {timeout.TotalMilliseconds:F0} ms timeout and was terminated.");

    private static WinRackResult<ProcessExecutionResult> BuildCancelledFailure()
        => WinRackResult.Fail<ProcessExecutionResult>(
            WinRackErrorCode.Cancelled,
            "Process execution was cancelled.");
}
