using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Interop;
using CliWrap;

namespace ChonkyBird.WinRack.Core.Foundation.Execution;

/// <summary>
/// Executes child processes via <c>CliWrap</c> with bounded chunked stream decoding, Win32 Job Object
/// process-tree cleanup, closed <c>stdin</c> by default, and multiline PowerShell <c>stdin</c> fallback.
/// </summary>
public sealed class CliWrapProcessRunner : IProcessRunner
{
    private const int StreamReadBufferBytes = 4_096;
    private const int MaxStreamingLineChars = 16 * 1024;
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

        var startTimestamp = Stopwatch.GetTimestamp();
        using var timeoutCts = request.Timeout is { } timeout
            ? new CancellationTokenSource(timeout, _timeProvider)
            : null;
        using var linkedCts = timeoutCts is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token)
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        var outputSync = new Lock();
        var captureState = new OutputCaptureState(request.MaxCapturedOutputChars);
        var stdoutBuilder = new StringBuilder();
        var stderrBuilder = new StringBuilder();

        try
        {
            var (effectiveArguments, effectiveStdinText) = ResolveArgumentsAndStdin(request);
            var stdoutTarget = PipeTarget.Create((stream, ct) => ReadPipeStreamAsync(
                stream,
                request.StandardOutputEncoding ?? Utf8NoBom,
                isStandardError: false,
                stdoutBuilder,
                outputSync,
                request.OnOutputLine,
                captureState,
                ct));
            var stderrTarget = PipeTarget.Create((stream, ct) => ReadPipeStreamAsync(
                stream,
                request.StandardErrorEncoding ?? Utf8NoBom,
                isStandardError: true,
                stderrBuilder,
                outputSync,
                request.OnOutputLine,
                captureState,
                ct));

            var command = BuildCliWrapCommand(request, effectiveArguments, effectiveStdinText)
                .WithStandardOutputPipe(stdoutTarget)
                .WithStandardErrorPipe(stderrTarget);

            using var jobObject = new Win32JobObject();
            var commandTask = command.ExecuteAsync(linkedCts.Token, CancellationToken.None);
            var childProcessId = commandTask.ProcessId;
            var assignedToJob = jobObject.TryAssignProcess(childProcessId);

            using var jobTerminationRegistration = linkedCts.Token.Register(() =>
            {
                if (!jobObject.Terminate(1) || !assignedToJob)
                {
                    TryKillProcessTreeById(childProcessId);
                }
            });

            if (linkedCts.IsCancellationRequested && (!jobObject.Terminate(1) || !assignedToJob))
            {
                TryKillProcessTreeById(childProcessId);
            }

            var commandResult = await commandTask.ConfigureAwait(false);
            var exitCode = commandResult.ExitCode;

            if (cancellationToken.IsCancellationRequested)
            {
                return BuildCancelledFailure();
            }

            if (timeoutCts?.IsCancellationRequested == true)
            {
                return BuildTimeoutFailure(request.Timeout!.Value);
            }

            lock (outputSync)
            {
                return WinRackResult.Ok(new ProcessExecutionResult(
                    exitCode,
                    stdoutBuilder.ToString(),
                    stderrBuilder.ToString(),
                    Stopwatch.GetElapsedTime(startTimestamp),
                    captureState.OutputTruncated));
            }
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

    private static async Task ReadPipeStreamAsync(
        Stream stream,
        Encoding encoding,
        bool isStandardError,
        StringBuilder targetBuilder,
        Lock outputSync,
        Action<ProcessOutputLine>? onOutputLine,
        OutputCaptureState captureState,
        CancellationToken cancellationToken)
    {
        var byteBuffer = new byte[StreamReadBufferBytes];
        var decoder = encoding.GetDecoder();
        var charBuffer = new char[encoding.GetMaxCharCount(StreamReadBufferBytes) + 4];
        var partialLine = new StringBuilder();
        var lineOverflowed = false;

        while (true)
        {
            var bytesRead = await stream.ReadAsync(byteBuffer, cancellationToken).ConfigureAwait(false);
            if (bytesRead == 0)
            {
                var flushedCount = decoder.GetChars([], 0, 0, charBuffer, 0, flush: true);
                if (flushedCount > 0)
                {
                    ConsumeDecodedChars(
                        charBuffer.AsSpan(0, flushedCount),
                        partialLine,
                        ref lineOverflowed,
                        isStandardError,
                        targetBuilder,
                        outputSync,
                        onOutputLine,
                        captureState);
                }

                if (partialLine.Length > 0 && !lineOverflowed)
                {
                    EmitLine(partialLine.ToString(), isStandardError, targetBuilder, outputSync, onOutputLine, captureState);
                }

                break;
            }

            var charsRead = decoder.GetChars(byteBuffer, 0, bytesRead, charBuffer, 0, flush: false);
            if (charsRead > 0)
            {
                ConsumeDecodedChars(
                    charBuffer.AsSpan(0, charsRead),
                    partialLine,
                    ref lineOverflowed,
                    isStandardError,
                    targetBuilder,
                    outputSync,
                    onOutputLine,
                    captureState);
            }
        }
    }

    private static void ConsumeDecodedChars(
        ReadOnlySpan<char> chars,
        StringBuilder partialLine,
        ref bool lineOverflowed,
        bool isStandardError,
        StringBuilder targetBuilder,
        Lock outputSync,
        Action<ProcessOutputLine>? onOutputLine,
        OutputCaptureState captureState)
    {
        var index = 0;
        while (index < chars.Length)
        {
            if (lineOverflowed)
            {
                var nextNewline = chars[index..].IndexOf('\n');
                if (nextNewline < 0)
                {
                    captureState.MarkTruncated();
                    return;
                }

                lineOverflowed = false;
                index += nextNewline + 1;
                continue;
            }

            var remaining = chars[index..];
            var newlineOffset = remaining.IndexOf('\n');
            if (newlineOffset >= 0)
            {
                var sliceBeforeNewline = remaining[..newlineOffset];
                var appendCount = Math.Min(sliceBeforeNewline.Length, MaxStreamingLineChars - partialLine.Length);
                partialLine.Append(sliceBeforeNewline[..appendCount]);

                if (partialLine.Length > 0 && partialLine[^1] == '\r')
                {
                    partialLine.Length--;
                }

                if (appendCount < sliceBeforeNewline.Length)
                {
                    captureState.MarkTruncated();
                }

                var completedLine = partialLine.ToString();
                partialLine.Clear();
                EmitLine(completedLine, isStandardError, targetBuilder, outputSync, onOutputLine, captureState);
                index += newlineOffset + 1;
                continue;
            }

            var room = MaxStreamingLineChars - partialLine.Length;
            if (remaining.Length <= room)
            {
                partialLine.Append(remaining);
                return;
            }

            partialLine.Append(remaining[..room]);
            var overflowLine = partialLine.ToString();
            partialLine.Clear();
            lineOverflowed = true;
            captureState.MarkTruncated();
            EmitLine(overflowLine, isStandardError, targetBuilder, outputSync, onOutputLine, captureState);
            index += room;
        }
    }

    private static void EmitLine(
        string line,
        bool isStandardError,
        StringBuilder targetBuilder,
        Lock outputSync,
        Action<ProcessOutputLine>? onOutputLine,
        OutputCaptureState captureState)
    {
        lock (outputSync)
        {
            onOutputLine?.Invoke(new ProcessOutputLine(line, isStandardError));
            var remainingBudget = captureState.RemainingBudget;
            var truncated = captureState.OutputTruncated;
            AppendBoundedLine(targetBuilder, line, ref remainingBudget, ref truncated);
            captureState.RemainingBudget = remainingBudget;
            if (truncated)
            {
                captureState.MarkTruncated();
            }
        }
    }

    private static void TryKillProcessTreeById(int processId)
    {
        if (processId <= 0)
        {
            return;
        }

        try
        {
            using var process = Process.GetProcessById(processId);
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            // Process already exited before tree cleanup ran.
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
            envOverrides ??= CreateCaseInsensitiveDictionary(extra.Count);
            foreach (var entry in extra)
            {
                envOverrides[entry.Key] = entry.Value;
            }
        }

        return envOverrides is { Count: > 0 }
            ? command.WithEnvironmentVariables(envOverrides)
            : command;
    }

    private static Dictionary<string, string?> CreateCaseInsensitiveDictionary(int capacity)
        => new(capacity, StringComparer.OrdinalIgnoreCase);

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
        rewrittenArgs.Add("& ([scriptblock]::Create([System.IO.StreamReader]::new([Console]::OpenStandardInput(), [System.Text.UTF8Encoding]::new($false)).ReadToEnd()))");

        return (rewrittenArgs, script);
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

    private sealed class OutputCaptureState(int initialBudget)
    {
        private int _outputTruncated;

        public int RemainingBudget { get; set; } = initialBudget;

        public bool OutputTruncated => Volatile.Read(ref _outputTruncated) != 0;

        public void MarkTruncated() => Interlocked.Exchange(ref _outputTruncated, 1);
    }
}
