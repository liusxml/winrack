using System.Buffers;
using System.Collections.Frozen;
using System.Globalization;
using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Core.Vfox.Paths;
using Microsoft.Extensions.Logging;

namespace ChonkyBird.WinRack.Core.Vfox.Runner;

/// <summary>
/// Executes validated <c>vfox</c> CLI invocations with closed <c>stdin</c>, ANSI scrubbing, Developer Mode
/// failure detection, cross-process <see cref="LockDomain.Vfox"/> coordination, and redacted audit logging.
/// </summary>
public sealed partial class VfoxCommandRunner
{
    private static readonly SearchValues<char> ForbiddenTokenChars = SearchValues.Create("\"\'\r\n\0");

    private readonly IVfoxPathResolver _pathResolver;
    private readonly IProcessRunner _processRunner;
    private readonly ICrossProcessLockManager _lockManager;
    private readonly WinRackSettingsStore? _settingsStore;
    private readonly IAuditLogWriter? _auditLogWriter;
    private readonly TimeProvider _timeProvider;
    private readonly bool _useFreshEnvironment;
    private readonly ILogger<VfoxCommandRunner>? _logger;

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
    /// <param name="logger">Optional diagnostic logger.</param>
    public VfoxCommandRunner(
        IVfoxPathResolver pathResolver,
        IProcessRunner processRunner,
        ICrossProcessLockManager lockManager,
        WinRackSettingsStore? settingsStore = null,
        IAuditLogWriter? auditLogWriter = null,
        TimeProvider? timeProvider = null,
        bool useFreshEnvironment = true,
        ILogger<VfoxCommandRunner>? logger = null)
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
        _logger = logger;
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
    /// <param name="allowNonZeroExit">
    /// When <see langword="true"/>, returns <see cref="VfoxCommandResult"/> even on nonzero exit codes so callers
    /// such as <c>vfox doctor --json</c> can inspect structured output.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>ANSI-cleaned command result or structured error.</returns>
    public async ValueTask<WinRackResult<VfoxCommandResult>> RunReadAsync(
        IReadOnlyList<string> arguments,
        TimeSpan? timeout = null,
        Action<ProcessOutputLine>? onOutputLine = null,
        bool allowNonZeroExit = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        var settingsResult = await LoadSettingsAsync(cancellationToken).ConfigureAwait(false);
        if (!settingsResult.TryGetSuccess(out var settings))
        {
            settingsResult.TryGetFailure(out var settingsFailure);
            return WinRackResult.Fail<VfoxCommandResult>(
                settingsFailure.Code,
                settingsFailure.Detail,
                settingsFailure.Parameters);
        }

        return await ExecuteWithSettingsAsync(
            settings,
            arguments,
            timeout ?? ProcessExecutionRequest.DefaultShortProbeTimeout,
            onOutputLine,
            allowNonZeroExit,
            beforeRunAsync: null,
            afterSuccessAsync: null,
            validateResult: null,
            additionalEnvironmentVariables: null,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Executes a read-only <c>vfox</c> command using an explicit <paramref name="settings"/> snapshot without
    /// invoking <see cref="WinRackSettingsStore.LoadAsync"/> or triggering corruption recovery on disk.
    /// </summary>
    /// <param name="settings">Pre-loaded read-only WinRack settings snapshot, or <see langword="null"/> for defaults.</param>
    /// <param name="arguments">Discrete command-line argument tokens.</param>
    /// <param name="timeout">Optional execution timeout; defaults to <see cref="ProcessExecutionRequest.DefaultShortProbeTimeout"/>.</param>
    /// <param name="onOutputLine">Optional output stream callback.</param>
    /// <param name="allowNonZeroExit">Whether nonzero exit codes still return <see cref="VfoxCommandResult"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>ANSI-cleaned command result or structured error.</returns>
    public ValueTask<WinRackResult<VfoxCommandResult>> RunReadWithSettingsAsync(
        WinRackSettings? settings,
        IReadOnlyList<string> arguments,
        TimeSpan? timeout = null,
        Action<ProcessOutputLine>? onOutputLine = null,
        bool allowNonZeroExit = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        return ExecuteWithSettingsAsync(
            settings,
            arguments,
            timeout ?? ProcessExecutionRequest.DefaultShortProbeTimeout,
            onOutputLine,
            allowNonZeroExit,
            beforeRunAsync: null,
            afterSuccessAsync: null,
            validateResult: null,
            additionalEnvironmentVariables: null,
            cancellationToken);
    }

    /// <summary>
    /// Executes a mutating <c>vfox</c> command under <see cref="LockDomain.Vfox"/>, loading settings prior to
    /// acquiring the lease, finalizing optional under-lock callbacks before lease disposal, and running
    /// <paramref name="postLockAction"/> strictly after the domain lock lease has been released.
    /// </summary>
    /// <param name="lockOperation">Operation identifier recorded on the lock lease and audit log.</param>
    /// <param name="arguments">Discrete command-line argument tokens.</param>
    /// <param name="timeout">
    /// Optional explicit execution timeout; when non-null, honored directly without requiring
    /// <paramref name="hasExplicitTimeout"/>. Pass <see langword="null"/> with <paramref name="hasExplicitTimeout"/> =
    /// <see langword="true"/> for unbounded install/add/update invocations.
    /// </param>
    /// <param name="hasExplicitTimeout">
    /// Disambiguates <paramref name="timeout"/> == <see langword="null"/> between unbounded (<see langword="true"/>)
    /// and default short probe timeout (<see langword="false"/>).
    /// </param>
    /// <param name="onOutputLine">Optional streaming output handler.</param>
    /// <param name="postLockAction">Optional action (for example <c>WM_SETTINGCHANGE</c> broadcast) executed only after success and lock release.</param>
    /// <param name="beforeWriteUnderLock">Optional under-lock hook executed after resolving verified paths and before launching <c>vfox</c>.</param>
    /// <param name="afterWriteSuccessUnderLock">Optional under-lock hook executed after <c>vfox</c> succeeds and strictly before releasing <see cref="LockDomain.Vfox"/>.</param>
    /// <param name="validateCommandResult">Optional validator that may promote a logical CLI error printed on exit code 0 into a <see cref="WinRackFailure"/>.</param>
    /// <param name="additionalEnvironmentVariables">Optional extra environment variables injected into the child <c>vfox</c> process alongside <c>VFOX_HOME</c>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Command result including broadcast outcome, or structured failure.</returns>
    public async ValueTask<WinRackResult<VfoxCommandResult>> RunWriteAsync(
        string lockOperation,
        IReadOnlyList<string> arguments,
        TimeSpan? timeout = null,
        bool hasExplicitTimeout = false,
        Action<ProcessOutputLine>? onOutputLine = null,
        Func<bool>? postLockAction = null,
        Func<VfoxEnvironmentInfo, CancellationToken, ValueTask<WinRackResult>>? beforeWriteUnderLock = null,
        Func<VfoxEnvironmentInfo, CancellationToken, ValueTask<WinRackResult>>? afterWriteSuccessUnderLock = null,
        Func<VfoxCommandResult, WinRackFailure?>? validateCommandResult = null,
        IReadOnlyDictionary<string, string?>? additionalEnvironmentVariables = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(lockOperation);
        ArgumentNullException.ThrowIfNull(arguments);

        // Load settings BEFORE acquiring LockDomain.Vfox so corrupt-settings recovery obeys Settings -> Vfox lock order.
        var settingsResult = await LoadSettingsAsync(cancellationToken).ConfigureAwait(false);
        if (!settingsResult.TryGetSuccess(out var settings))
        {
            settingsResult.TryGetFailure(out var settingsFailure);
            await WriteAuditBestEffortAsync(
                lockOperation,
                arguments,
                AuditOutcome.Failed,
                settingsFailure.Code,
                settingsFailure.Detail).ConfigureAwait(false);
            return WinRackResult.Fail<VfoxCommandResult>(
                settingsFailure.Code,
                settingsFailure.Detail,
                settingsFailure.Parameters);
        }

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
        var effectiveTimeout = timeout ?? (hasExplicitTimeout
            ? null
            : ProcessExecutionRequest.DefaultShortProbeTimeout);

        await using (lease.ConfigureAwait(false))
        {
            execResult = await ExecuteWithSettingsAsync(
                settings,
                arguments,
                effectiveTimeout,
                onOutputLine,
                allowNonZeroExit: false,
                beforeWriteUnderLock,
                afterWriteSuccessUnderLock,
                validateCommandResult,
                additionalEnvironmentVariables,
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
            try
            {
                broadcastOk = postLockAction();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Post-lock notification failure must not discard completed CLI state or audit logging.
                broadcastOk = false;
            }
        }

        var auditCode = WinRackErrorCode.None;
        string? auditDetail = null;
        if (!commandResult.SnapshotFinalized)
        {
            auditCode = WinRackErrorCode.SnapshotConflict;
            auditDetail = commandResult.PendingSnapshotId is not null
                ? $"CLI write committed on disk; snapshot finalization failed for pending snapshot '{commandResult.PendingSnapshotId}'."
                : "CLI write committed on disk; snapshot finalization failed.";
        }

        await WriteAuditBestEffortAsync(
            lockOperation,
            arguments,
            AuditOutcome.Success,
            auditCode,
            auditDetail).ConfigureAwait(false);

        return WinRackResult.Ok(commandResult with { EnvironmentBroadcastSucceeded = broadcastOk });
    }

    internal static WinRackFailure MapNonZeroExitFailure(int exitCode, string cleanedOut, string cleanedErr)
    {
        var combined = string.IsNullOrWhiteSpace(cleanedErr) ? cleanedOut : $"{cleanedErr}\n{cleanedOut}";
        WinRackErrorCode errorCode;
        if (LooksLikeDeveloperModeError(combined))
        {
            errorCode = WinRackErrorCode.DeveloperModeDisabled;
        }
        else if (LooksLikeNetworkError(combined))
        {
            errorCode = WinRackErrorCode.NetworkError;
        }
        else
        {
            errorCode = WinRackErrorCode.GeneralError;
        }

        var detail = SanitizeFailureDetail(exitCode, combined);
        var redactedDetail = SensitiveDataRedactor.Redact(detail);

        return new WinRackFailure(errorCode, redactedDetail);
    }

    private static string GetRedactedVerb(IReadOnlyList<string> arguments)
        => arguments.Count > 0 ? SensitiveDataRedactor.Redact(arguments[0]) : "<empty>";

    [LoggerMessage(
        EventId = 2001,
        Level = LogLevel.Warning,
        Message = "vfox command '{Verb}' process execution failed with error code {ErrorCode}.")]
    private static partial void LogVfoxProcessFailure(ILogger logger, string verb, WinRackErrorCode errorCode);

    [LoggerMessage(
        EventId = 2002,
        Level = LogLevel.Warning,
        Message = "vfox command '{Verb}' exited with code {ExitCode} mapped to {ErrorCode}.")]
    private static partial void LogVfoxNonZeroExit(ILogger logger, string verb, int exitCode, WinRackErrorCode errorCode);

    private async ValueTask<WinRackResult<WinRackSettings?>> LoadSettingsAsync(CancellationToken cancellationToken)
    {
        if (_settingsStore is null)
        {
            return WinRackResult.Ok<WinRackSettings?>(null);
        }

        var settingsResult = await _settingsStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (!settingsResult.TryGetSuccess(out var loaded))
        {
            settingsResult.TryGetFailure(out var failure);
            return WinRackResult.Fail<WinRackSettings?>(failure.Code, failure.Detail, failure.Parameters);
        }

        return WinRackResult.Ok<WinRackSettings?>(loaded.Settings);
    }

    private async ValueTask<WinRackResult<VfoxCommandResult>> ExecuteWithSettingsAsync(
        WinRackSettings? settings,
        IReadOnlyList<string> arguments,
        TimeSpan? timeout,
        Action<ProcessOutputLine>? onOutputLine,
        bool allowNonZeroExit,
        Func<VfoxEnvironmentInfo, CancellationToken, ValueTask<WinRackResult>>? beforeRunAsync,
        Func<VfoxEnvironmentInfo, CancellationToken, ValueTask<WinRackResult>>? afterSuccessAsync,
        Func<VfoxCommandResult, WinRackFailure?>? validateResult,
        IReadOnlyDictionary<string, string?>? additionalEnvironmentVariables,
        CancellationToken cancellationToken)
    {
        var envResult = await _pathResolver.ResolveVerifiedAsync(settings, cancellationToken).ConfigureAwait(false);
        if (!envResult.TryGetSuccess(out var env))
        {
            envResult.TryGetFailure(out var envFailure);
            return WinRackResult.Fail<VfoxCommandResult>(
                envFailure.Code,
                envFailure.Detail,
                envFailure.Parameters);
        }

        if (beforeRunAsync is not null)
        {
            var preResult = await beforeRunAsync(env, cancellationToken).ConfigureAwait(false);
            if (!preResult.IsSuccess)
            {
                preResult.TryGetFailure(out var preFailure);
                return WinRackResult.Fail<VfoxCommandResult>(
                    preFailure.Code,
                    preFailure.Detail,
                    preFailure.Parameters);
            }
        }

        var additionalEnv = BuildAdditionalEnvironment(env.VfoxHome, additionalEnvironmentVariables);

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
            if (_logger is not null && processFailure.Code != WinRackErrorCode.Cancelled)
            {
                LogVfoxProcessFailure(_logger, GetRedactedVerb(arguments), processFailure.Code);
            }

            return WinRackResult.Fail<VfoxCommandResult>(
                processFailure.Code,
                processFailure.Detail,
                processFailure.Parameters);
        }

        var cleanedOut = AnsiLogParser.StripAnsi(execOutput.StandardOutput);
        var cleanedErr = AnsiLogParser.StripAnsi(execOutput.StandardError);
        if (execOutput.ExitCode != 0 && !allowNonZeroExit)
        {
            var failure = MapNonZeroExitFailure(execOutput.ExitCode, cleanedOut, cleanedErr);
            if (_logger is not null)
            {
                LogVfoxNonZeroExit(_logger, GetRedactedVerb(arguments), execOutput.ExitCode, failure.Code);
            }

            return WinRackResult.Fail<VfoxCommandResult>(failure.Code, failure.Detail, failure.Parameters);
        }

        var commandResult = new VfoxCommandResult(execOutput.ExitCode, cleanedOut, cleanedErr);
        if (validateResult is not null && validateResult(commandResult) is { } validationFailure)
        {
            return WinRackResult.Fail<VfoxCommandResult>(
                validationFailure.Code,
                validationFailure.Detail,
                validationFailure.Parameters);
        }

        if (afterSuccessAsync is not null)
        {
            WinRackResult postResult;
            try
            {
                postResult = await afterSuccessAsync(env, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or OperationCanceledException)
            {
                postResult = WinRackResult.Fail(
                    ex is OperationCanceledException ? WinRackErrorCode.Cancelled : WinRackErrorCode.GeneralError,
                    ex.Message);
            }

            if (!postResult.IsSuccess)
            {
                postResult.TryGetFailure(out var postFailure);
                string? pendingId = null;
                if (postFailure.Parameters is not null)
                {
                    postFailure.Parameters.TryGetValue("snapshotId", out pendingId);
                }

                // Distinguish a committed write whose snapshot finalization failed from a pre-write failure.
                return WinRackResult.Ok(commandResult with
                {
                    SnapshotFinalized = false,
                    PendingSnapshotId = pendingId,
                });
            }
        }

        return WinRackResult.Ok(commandResult);
    }

    private static FrozenDictionary<string, string?>? BuildAdditionalEnvironment(
        string? vfoxHome,
        IReadOnlyDictionary<string, string?>? extraEnvironmentVariables)
    {
        var hasHome = !string.IsNullOrWhiteSpace(vfoxHome);
        if (!hasHome && extraEnvironmentVariables is not { Count: > 0 })
        {
            return null;
        }

        List<KeyValuePair<string, string?>> entries = [];
        if (extraEnvironmentVariables is not null)
        {
            entries.AddRange(extraEnvironmentVariables.Where(
                entry => !hasHome || !string.Equals(entry.Key, "VFOX_HOME", StringComparison.OrdinalIgnoreCase)));
        }

        if (hasHome)
        {
            entries.Add(new KeyValuePair<string, string?>("VFOX_HOME", vfoxHome));
        }

        return entries.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    private static bool LooksLikeDeveloperModeError(string output)
        => !string.IsNullOrWhiteSpace(output) &&
           (output.Contains("privilege is not held", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("developer mode", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("0x80070522", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("symlink", StringComparison.OrdinalIgnoreCase) &&
            output.Contains("denied", StringComparison.OrdinalIgnoreCase));

    private static bool LooksLikeNetworkError(string output)
        => !string.IsNullOrWhiteSpace(output) &&
           (output.Contains("TLS handshake timeout", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("unexpected EOF", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("connection timed out", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("i/o timeout", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("no such host", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("connection refused", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("connection reset by peer", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("dial tcp", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("proxyconnect", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("net/http:", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("context deadline exceeded", StringComparison.OrdinalIgnoreCase));

    private static string SanitizeFailureDetail(int exitCode, string combined)
    {
        if (string.IsNullOrWhiteSpace(combined))
        {
            return string.Create(CultureInfo.InvariantCulture, $"vfox exited with code {exitCode}.");
        }

        var trimmed = combined.Trim();
        var tracebackIdx = trimmed.IndexOf("\nstack traceback:", StringComparison.OrdinalIgnoreCase);
        if (tracebackIdx < 0)
        {
            tracebackIdx = trimmed.IndexOf("\r\nstack traceback:", StringComparison.OrdinalIgnoreCase);
        }

        if (tracebackIdx > 0)
        {
            trimmed = trimmed[..tracebackIdx].TrimEnd();
        }

        return CollapseDuplicatePluginErrorPrefix(trimmed);
    }

    private static string CollapseDuplicatePluginErrorPrefix(string text)
    {
        const string openPrefix = "plugin [";
        const string markerSuffix = "] method error:";

        if (!text.StartsWith(openPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return text;
        }

        var markerIndex = text.IndexOf(markerSuffix, openPrefix.Length, StringComparison.OrdinalIgnoreCase);
        if (markerIndex < 0)
        {
            return text;
        }

        var prefixLength = markerIndex + markerSuffix.Length;
        var prefix = text[..prefixLength];
        var remainder = text[prefixLength..].TrimStart();

        while (remainder.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            remainder = remainder[prefixLength..].TrimStart();
        }

        return remainder.Length == 0 ? prefix : $"{prefix} {remainder}";
    }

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
