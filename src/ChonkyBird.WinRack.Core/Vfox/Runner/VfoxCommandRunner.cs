using System.Buffers;
using System.Globalization;
using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Core.Vfox.Paths;

namespace ChonkyBird.WinRack.Core.Vfox.Runner;

/// <summary>
/// Executes validated <c>vfox</c> CLI invocations with closed <c>stdin</c>, ANSI scrubbing, Developer Mode
/// failure detection, cross-process <see cref="LockDomain.Vfox"/> coordination, and redacted audit logging.
/// </summary>
public sealed class VfoxCommandRunner
{
    private static readonly SearchValues<char> ForbiddenTokenChars = SearchValues.Create("\"\'\r\n\0");

    private readonly IVfoxPathResolver _pathResolver;
    private readonly IProcessRunner _processRunner;
    private readonly ICrossProcessLockManager _lockManager;
    private readonly WinRackSettingsStore? _settingsStore;
    private readonly IAuditLogWriter? _auditLogWriter;
    private readonly TimeProvider _timeProvider;
    private readonly bool _useFreshEnvironment;

    /// <summary>
    /// Initializes a new instance of <see cref="VfoxCommandRunner"/>.
    /// </summary>
    /// <param name="pathResolver">Resolved <c>vfox</c> executable and home provider.</param>
    /// <param name="processRunner">Child process runner enforcing closed <c>stdin</c> and Job Object tracking.</param>
    /// <param name="lockManager">Cross-process lock manager guarding <see cref="LockDomain.Vfox"/>.</param>
    /// <param name="settingsStore">Optional settings store supplying <c>customVfoxHome</c>.</param>
    /// <param name="auditLogWriter">Optional operational audit writer.</param>
    /// <param name="timeProvider">Optional injectable time provider; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="useFreshEnvironment">Whether child processes rebuild a fresh Windows environment block.</param>
    public VfoxCommandRunner(
        IVfoxPathResolver pathResolver,
        IProcessRunner processRunner,
        ICrossProcessLockManager lockManager,
        WinRackSettingsStore? settingsStore = null,
        IAuditLogWriter? auditLogWriter = null,
        TimeProvider? timeProvider = null,
        bool useFreshEnvironment = true)
    {
        ArgumentNullException.ThrowIfNull(pathResolver);
        ArgumentNullException.ThrowIfNull(processRunner);
        ArgumentNullException.ThrowIfNull(lockManager);

        _pathResolver = pathResolver;
        _processRunner = processRunner;
        _lockManager = lockManager;
        _settingsStore = settingsStore;
        _auditLogWriter = auditLogWriter;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _useFreshEnvironment = useFreshEnvironment;
    }

    /// <summary>
    /// Validates an SDK or plugin identifier passed as a CLI argument token.
    /// </summary>
    /// <param name="name">Raw SDK or plugin identifier.</param>
    /// <param name="normalized">Trimmed token when valid.</param>
    /// <returns><see langword="true"/> when safe; otherwise <see langword="false"/>.</returns>
    public static bool TryValidateIdentifier(string? name, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        var trimmed = name.Trim();
        if (trimmed.StartsWith('-') ||
            trimmed.AsSpan().ContainsAny(ForbiddenTokenChars) ||
            trimmed.IndexOfAny([' ', '\t']) >= 0)
        {
            return false;
        }

        normalized = trimmed;
        return true;
    }

    /// <summary>
    /// Validates an SDK version, alias target, or URL token passed to <c>vfox</c>.
    /// </summary>
    /// <param name="value">Raw version or URL value.</param>
    /// <param name="normalized">Trimmed value when valid.</param>
    /// <returns><see langword="true"/> when non-empty and free of quotes/control characters.</returns>
    public static bool TryValidateToken(string? value, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        if (trimmed.AsSpan().ContainsAny(ForbiddenTokenChars) ||
            trimmed.Any(static ch => char.IsControl(ch)))
        {
            return false;
        }

        normalized = trimmed;
        return true;
    }

    /// <summary>
    /// Executes a read-only <c>vfox</c> command without acquiring <see cref="LockDomain.Vfox"/>.
    /// </summary>
    /// <param name="arguments">Discrete command-line argument tokens.</param>
    /// <param name="timeout">Optional execution timeout; defaults to <see cref="ProcessExecutionRequest.DefaultShortProbeTimeout"/>.</param>
    /// <param name="onOutputLine">Optional output stream callback.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>ANSI-cleaned command result or structured error.</returns>
    public async ValueTask<WinRackResult<VfoxCommandResult>> RunReadAsync(
        IReadOnlyList<string> arguments,
        TimeSpan? timeout = null,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        return await ExecuteCoreAsync(
            arguments,
            timeout ?? ProcessExecutionRequest.DefaultShortProbeTimeout,
            onOutputLine,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Executes a mutating <c>vfox</c> command under <see cref="LockDomain.Vfox"/>, running
    /// <paramref name="postLockAction"/> strictly after the domain lock lease has been released.
    /// </summary>
    /// <param name="lockOperation">Operation identifier recorded on the lock lease and audit log.</param>
    /// <param name="arguments">Discrete command-line argument tokens.</param>
    /// <param name="timeout">Optional timeout (<see langword="null"/> disables fixed timeout for long downloads/installs).</param>
    /// <param name="hasExplicitTimeout">
    /// When <see langword="false"/> and <paramref name="timeout"/> is <see langword="null"/>, uses
    /// <see cref="ProcessExecutionRequest.DefaultShortProbeTimeout"/>. Pass <see langword="true"/> with
    /// <see langword="null"/> for unbounded install/add/update invocations.
    /// </param>
    /// <param name="onOutputLine">Optional streaming output handler.</param>
    /// <param name="postLockAction">Optional action (for example <c>WM_SETTINGCHANGE</c> broadcast) executed only after success and lock release.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Command result including broadcast outcome, or structured failure.</returns>
    public async ValueTask<WinRackResult<VfoxCommandResult>> RunWriteAsync(
        string lockOperation,
        IReadOnlyList<string> arguments,
        TimeSpan? timeout = null,
        bool hasExplicitTimeout = false,
        Action<ProcessOutputLine>? onOutputLine = null,
        Func<bool>? postLockAction = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(lockOperation);
        ArgumentNullException.ThrowIfNull(arguments);

        var lockResult = await _lockManager.AcquireAsync(
            LockDomain.Vfox,
            lockOperation,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!lockResult.TryGetSuccess(out var lease))
        {
            lockResult.TryGetFailure(out var lockFailure);
            return WinRackResult.Fail<VfoxCommandResult>(
                lockFailure.Code,
                lockFailure.Detail,
                lockFailure.Parameters);
        }

        WinRackResult<VfoxCommandResult> execResult;
        var effectiveTimeout = hasExplicitTimeout
            ? timeout
            : ProcessExecutionRequest.DefaultShortProbeTimeout;

        await using (lease.ConfigureAwait(false))
        {
            execResult = await ExecuteCoreAsync(
                arguments,
                effectiveTimeout,
                onOutputLine,
                cancellationToken).ConfigureAwait(false);
        }

        if (!execResult.TryGetSuccess(out var commandResult))
        {
            execResult.TryGetFailure(out var execFailure);
            await WriteAuditBestEffortAsync(
                lockOperation,
                arguments,
                AuditOutcome.Failed,
                execFailure.Code,
                execFailure.Detail).ConfigureAwait(false);
            return execResult;
        }

        var broadcastOk = false;
        if (postLockAction is not null)
        {
            broadcastOk = postLockAction();
        }

        await WriteAuditBestEffortAsync(
            lockOperation,
            arguments,
            AuditOutcome.Success,
            WinRackErrorCode.None,
            detail: null).ConfigureAwait(false);

        return WinRackResult.Ok(commandResult with { EnvironmentBroadcastSucceeded = broadcastOk });
    }

    private async ValueTask<WinRackResult<VfoxCommandResult>> ExecuteCoreAsync(
        IReadOnlyList<string> arguments,
        TimeSpan? timeout,
        Action<ProcessOutputLine>? onOutputLine,
        CancellationToken cancellationToken)
    {
        WinRackSettings? settings = null;
        if (_settingsStore is not null)
        {
            var settingsResult = await _settingsStore.LoadAsync(cancellationToken).ConfigureAwait(false);
            if (settingsResult.TryGetSuccess(out var loaded))
            {
                settings = loaded.Settings;
            }
        }

        var envResult = await _pathResolver.ResolveVerifiedAsync(settings, cancellationToken).ConfigureAwait(false);
        if (!envResult.TryGetSuccess(out var env))
        {
            envResult.TryGetFailure(out var envFailure);
            return WinRackResult.Fail<VfoxCommandResult>(
                envFailure.Code,
                envFailure.Detail,
                envFailure.Parameters);
        }

        var additionalEnv = !string.IsNullOrWhiteSpace(env.VfoxHome)
            ? new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["VFOX_HOME"] = env.VfoxHome,
            }
            : null;

        var request = new ProcessExecutionRequest
        {
            FilePath = env.ExecutablePath!,
            Arguments = arguments,
            Timeout = timeout,
            UseFreshEnvironment = _useFreshEnvironment,
            AdditionalEnvironmentVariables = additionalEnv,
            StandardInputText = null,
            OnOutputLine = onOutputLine,
        };

        var processResult = await _processRunner.RunAsync(request, cancellationToken).ConfigureAwait(false);
        if (!processResult.TryGetSuccess(out var execOutput))
        {
            processResult.TryGetFailure(out var processFailure);
            return WinRackResult.Fail<VfoxCommandResult>(
                processFailure.Code,
                processFailure.Detail,
                processFailure.Parameters);
        }

        var cleanedOut = AnsiLogParser.StripAnsi(execOutput.StandardOutput);
        var cleanedErr = AnsiLogParser.StripAnsi(execOutput.StandardError);
        if (execOutput.ExitCode != 0)
        {
            var combined = string.IsNullOrWhiteSpace(cleanedErr) ? cleanedOut : $"{cleanedErr}\n{cleanedOut}";
            var errorCode = LooksLikeDeveloperModeError(combined)
                ? WinRackErrorCode.DeveloperModeDisabled
                : WinRackErrorCode.GeneralError;
            var redactedDetail = SensitiveDataRedactor.Redact(
                string.IsNullOrWhiteSpace(combined)
                    ? string.Create(CultureInfo.InvariantCulture, $"vfox exited with code {execOutput.ExitCode}.")
                    : combined.Trim());

            return WinRackResult.Fail<VfoxCommandResult>(errorCode, redactedDetail);
        }

        return WinRackResult.Ok(new VfoxCommandResult(execOutput.ExitCode, cleanedOut, cleanedErr));
    }

    private static bool LooksLikeDeveloperModeError(string output)
        => !string.IsNullOrWhiteSpace(output) &&
           (output.Contains("privilege is not held", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("developer mode", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("0x80070522", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("symlink", StringComparison.OrdinalIgnoreCase) &&
            output.Contains("denied", StringComparison.OrdinalIgnoreCase));

    private async ValueTask WriteAuditBestEffortAsync(
        string operation,
        IReadOnlyList<string> arguments,
        AuditOutcome outcome,
        WinRackErrorCode errorCode,
        string? detail)
    {
        if (_auditLogWriter is null)
        {
            return;
        }

        try
        {
            var target = SensitiveDataRedactor.Redact(string.Join(' ', arguments));
            var safeDetail = detail is null ? null : SensitiveDataRedactor.Redact(detail);
            await _auditLogWriter.WriteAsync(
                new AuditLogEntry(
                    _timeProvider.GetUtcNow().ToUniversalTime(),
                    _lockManager.ProcessRole,
                    operation,
                    target,
                    outcome,
                    errorCode,
                    safeDetail),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Operational audit failure must not mask the completed vfox operation outcome.
        }
    }
}
