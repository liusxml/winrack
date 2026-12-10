using System.Collections.Frozen;
using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Core.Scoop.Paths;
using ChonkyBird.WinRack.Core.Scoop.Scanner;

namespace ChonkyBird.WinRack.Core.Scoop.Execution;

/// <summary>
/// Options controlling a Scoop CLI invocation through <see cref="IScoopCommandExecutor"/>.
/// </summary>
public sealed record ScoopCommandExecutionOptions
{
    /// <summary>
    /// Gets a value indicating whether the command mutates Scoop state and therefore acquires
    /// <see cref="LockDomain.Scoop"/>, activates write self-suppression, and records an audit entry.
    /// </summary>
    public bool IsWriteOperation { get; init; } = true;

    /// <summary>
    /// Gets an optional process execution timeout override. Defaults to <see langword="null"/> for mutating installs/updates
    /// and <see cref="ProcessExecutionRequest.DefaultShortProbeTimeout"/> (<c>15,000 ms</c>) for read-only probes.
    /// </summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>
    /// Gets an optional streaming callback receiving each stdout/stderr line cleanly.
    /// </summary>
    public Action<ProcessOutputLine>? OnOutputLine { get; init; }

    /// <summary>
    /// Gets optional WinRack settings providing <c>customScoopRoot</c>.
    /// </summary>
    public WinRackSettings? Settings { get; init; }

    /// <summary>
    /// Gets optional per-invocation environment variable overrides passed into the fresh environment block.
    /// </summary>
    public IReadOnlyDictionary<string, string?>? AdditionalEnvironmentVariables { get; init; }
}

/// <summary>
/// Captures the completed execution metrics and output of a Scoop CLI invocation.
/// </summary>
/// <param name="ExitCode">Process exit code.</param>
/// <param name="StandardOutput">Captured standard output.</param>
/// <param name="StandardError">Captured standard error.</param>
/// <param name="Duration">Elapsed execution duration.</param>
/// <param name="OutputTruncated">Whether output exceeded buffer limits.</param>
public sealed record ScoopCommandExecutionResult(
    int ExitCode,
    string StandardOutput,
    string StandardError,
    TimeSpan Duration,
    bool OutputTruncated = false);

/// <summary>
/// Executes Scoop subcommands cleanly with cross-process domain locking, watcher self-suppression,
/// closed <c>stdin</c>, fresh environment propagation, and self-update safety guards.
/// </summary>
public interface IScoopCommandExecutor
{
    /// <summary>
    /// Executes the specified discrete <paramref name="scoopArguments"/> against the resolved Scoop installation.
    /// </summary>
    /// <param name="scoopArguments">Discrete Scoop arguments (e.g., <c>["install", "main/ripgrep"]</c>).</param>
    /// <param name="options">Optional execution flags and callbacks.</param>
    /// <param name="cancellationToken">Caller cancellation token.</param>
    /// <returns>The execution result or structured error.</returns>
    ValueTask<WinRackResult<ScoopCommandExecutionResult>> ExecuteAsync(
        IReadOnlyList<string> scoopArguments,
        ScoopCommandExecutionOptions? options = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Default PowerShell adapter executing <c>scoop.ps1</c> via <see cref="IProcessRunner"/> with
/// <see cref="LockDomain.Scoop"/> coordination, <see cref="ScoopFileWatcher.EnterWriteSuppression"/>, and closed <c>stdin</c>.
/// </summary>
public sealed class ScoopPowerShellAdapter : IScoopCommandExecutor
{
    private static readonly TimeSpan WatcherPostWriteDrainDelay = TimeSpan.FromMilliseconds(75);
    private static readonly FrozenSet<string> ReadOnlyTopLevelVerbs = FrozenSet.ToFrozenSet(
        [
            "checkup",
            "status",
            "list",
            "which",
            "cat",
            "info",
            "search",
            "help",
            "-v",
            "--version",
            "-h",
            "--help",
        ],
        StringComparer.OrdinalIgnoreCase);

    private readonly IScoopPathResolver _pathResolver;
    private readonly IProcessRunner _processRunner;
    private readonly ICrossProcessLockManager _lockManager;
    private readonly ScoopFileWatcher? _fileWatcher;
    private readonly IAuditLogWriter? _auditLogWriter;
    private readonly TimeProvider _timeProvider;
    private readonly Func<string, string?> _environmentReader;
    private readonly string? _currentExecutablePath;

    /// <summary>
    /// Initializes a new <see cref="ScoopPowerShellAdapter"/>.
    /// </summary>
    /// <param name="pathResolver">Scoop root resolver.</param>
    /// <param name="processRunner">Supervised process runner.</param>
    /// <param name="lockManager">Cross-process lock manager guarding <see cref="LockDomain.Scoop"/>.</param>
    /// <param name="fileWatcher">Optional interactive file watcher to suppress during writes.</param>
    /// <param name="auditLogWriter">Optional JSONL audit log writer.</param>
    /// <param name="timeProvider">Optional time provider; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="environmentReader">Optional environment reader for testing.</param>
    /// <param name="currentExecutablePath">Optional executable path override for testing self-update self-lock guard.</param>
    public ScoopPowerShellAdapter(
        IScoopPathResolver pathResolver,
        IProcessRunner processRunner,
        ICrossProcessLockManager lockManager,
        ScoopFileWatcher? fileWatcher = null,
        IAuditLogWriter? auditLogWriter = null,
        TimeProvider? timeProvider = null,
        Func<string, string?>? environmentReader = null,
        string? currentExecutablePath = null)
    {
        ArgumentNullException.ThrowIfNull(pathResolver);
        ArgumentNullException.ThrowIfNull(processRunner);
        ArgumentNullException.ThrowIfNull(lockManager);

        _pathResolver = pathResolver;
        _processRunner = processRunner;
        _lockManager = lockManager;
        _fileWatcher = fileWatcher;
        _auditLogWriter = auditLogWriter;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _environmentReader = environmentReader ?? Environment.GetEnvironmentVariable;
        _currentExecutablePath = currentExecutablePath ?? Environment.ProcessPath;
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<ScoopCommandExecutionResult>> ExecuteAsync(
        IReadOnlyList<string> scoopArguments,
        ScoopCommandExecutionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scoopArguments);
        cancellationToken.ThrowIfCancellationRequested();

        if (scoopArguments.Count == 0)
        {
            return WinRackResult.Fail<ScoopCommandExecutionResult>(
                WinRackErrorCode.ValidationFailed,
                "At least one Scoop argument token is required.");
        }

        string[] argsSnapshot = [.. scoopArguments];
        var effectiveOptions = options ?? new ScoopCommandExecutionOptions();
        var isWriteOperation = effectiveOptions.IsWriteOperation || !IsKnownReadOnlyCommand(argsSnapshot);

        var rootResult = _pathResolver.Resolve(effectiveOptions.Settings);
        if (!rootResult.TryGetSuccess(out var roots))
        {
            rootResult.TryGetFailure(out var rootFailure);
            return WinRackResult.Fail<ScoopCommandExecutionResult>(
                rootFailure.Code,
                rootFailure.Detail,
                rootFailure.Parameters);
        }

        var env = BuildChildEnvironment(roots, _pathResolver.GetScoopConfigFilePath(), effectiveOptions.AdditionalEnvironmentVariables);
        if (IsSelfUpdateBlocked(argsSnapshot, roots, env, _currentExecutablePath))
        {
            return WinRackResult.Fail<ScoopCommandExecutionResult>(
                WinRackErrorCode.SelfUpdateRequiresExternalShell,
                "Cannot self-update WinRack while running inside Scoop's WinRack directory; close WinRack and run 'scoop update winrack' from an external shell.");
        }

        var scriptPath = ScoopCommandBuilder.ResolveScoopScriptPath(roots);
        if (scriptPath is null)
        {
            return WinRackResult.Fail<ScoopCommandExecutionResult>(
                WinRackErrorCode.ValidationFailed,
                "Unable to locate local scoop.ps1 entrypoint beneath resolved Scoop root.");
        }

        var powerShellExe = ScoopCommandBuilder.ResolvePowerShellExecutable(_environmentReader);
        if (isWriteOperation &&
            ScoopCommandBuilder.IsScoopManagedPwshTarget(argsSnapshot, roots, powerShellExe))
        {
            powerShellExe = ScoopCommandBuilder.ResolveWindowsPowerShellExecutable() ?? powerShellExe;
        }

        if (powerShellExe is null)
        {
            return WinRackResult.Fail<ScoopCommandExecutionResult>(
                WinRackErrorCode.ValidationFailed,
                "Unable to locate a local PowerShell executable (pwsh.exe or powershell.exe).");
        }

        var psArgsResult = ScoopCommandBuilder.BuildPowerShellFileArguments(scriptPath, argsSnapshot);
        if (!psArgsResult.TryGetSuccess(out var psArgs))
        {
            psArgsResult.TryGetFailure(out var argsFailure);
            return WinRackResult.Fail<ScoopCommandExecutionResult>(
                argsFailure.Code,
                argsFailure.Detail,
                argsFailure.Parameters);
        }

        ICrossProcessLockLease? lease = null;
        if (isWriteOperation)
        {
            var lockResult = await _lockManager.AcquireAsync(
                LockDomain.Scoop,
                $"scoop.{argsSnapshot[0]}",
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!lockResult.TryGetSuccess(out lease))
            {
                lockResult.TryGetFailure(out var lockFailure);
                return WinRackResult.Fail<ScoopCommandExecutionResult>(
                    lockFailure.Code,
                    lockFailure.Detail,
                    lockFailure.Parameters);
            }
        }

        await using var leaseScope = lease;
        using var suppressionScope = isWriteOperation
            ? _fileWatcher?.EnterWriteSuppression()
            : null;

        var effectiveTimeout = effectiveOptions.Timeout ??
            (isWriteOperation ? null : ProcessExecutionRequest.DefaultShortProbeTimeout);

        var runResult = await _processRunner.RunAsync(
            new ProcessExecutionRequest
            {
                FilePath = powerShellExe,
                Arguments = psArgs,
                WorkingDirectory = roots.UserRoot,
                Timeout = effectiveTimeout,
                UseFreshEnvironment = true,
                AdditionalEnvironmentVariables = env,
                StandardInputText = null,
                OnOutputLine = effectiveOptions.OnOutputLine,
            },
            cancellationToken).ConfigureAwait(false);

        if (!runResult.TryGetSuccess(out var processResult))
        {
            runResult.TryGetFailure(out var runFailure);
            await RecordAuditBestEffortAsync(isWriteOperation, argsSnapshot, AuditOutcome.Failed, runFailure.Code, runFailure.Detail)
                .ConfigureAwait(false);
            await DrainWatcherNotificationsIfActiveAsync(suppressionScope).ConfigureAwait(false);
            return WinRackResult.Fail<ScoopCommandExecutionResult>(
                runFailure.Code,
                runFailure.Detail,
                runFailure.Parameters);
        }

        var commandResult = new ScoopCommandExecutionResult(
            processResult.ExitCode,
            processResult.StandardOutput,
            processResult.StandardError,
            processResult.Duration,
            processResult.OutputTruncated);

        await RecordAuditBestEffortAsync(
            isWriteOperation,
            argsSnapshot,
            commandResult.ExitCode == 0 ? AuditOutcome.Success : AuditOutcome.Failed,
            commandResult.ExitCode == 0 ? WinRackErrorCode.None : WinRackErrorCode.GeneralError,
            commandResult.ExitCode == 0 ? null : $"ExitCode={commandResult.ExitCode}").ConfigureAwait(false);

        await DrainWatcherNotificationsIfActiveAsync(suppressionScope).ConfigureAwait(false);
        return WinRackResult.Ok(commandResult);
    }

    private async Task DrainWatcherNotificationsIfActiveAsync(IDisposable? suppressionScope)
    {
        if (suppressionScope is not null && _fileWatcher is { IsWatching: true })
        {
            // Drain late OS ReadDirectoryChangesW completions unconditionally so caller cancellation
            // never turns a completed or structured-cancelled result into an unexpected exception.
            await Task.Delay(WatcherPostWriteDrainDelay).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Installs <paramref name="packageSpec"/> via <c>scoop install</c>.
    /// </summary>
    public Task<WinRackResult<ScoopCommandExecutionResult>> InstallAsync(
        string packageSpec,
        bool global = false,
        bool skipHashCheck = false,
        string? architecture = null,
        ScoopCommandExecutionOptions? options = null,
        CancellationToken cancellationToken = default)
        => ExecuteValidatedCommandAsync(
            ScoopCommandBuilder.BuildInstallArgs(packageSpec, global, skipHashCheck, architecture),
            options is null ? new ScoopCommandExecutionOptions { IsWriteOperation = true } : options with { IsWriteOperation = true },
            cancellationToken);

    /// <summary>
    /// Uninstalls <paramref name="appName"/> via <c>scoop uninstall</c>.
    /// </summary>
    public Task<WinRackResult<ScoopCommandExecutionResult>> UninstallAsync(
        string appName,
        bool global = false,
        bool purge = false,
        ScoopCommandExecutionOptions? options = null,
        CancellationToken cancellationToken = default)
        => ExecuteValidatedCommandAsync(
            ScoopCommandBuilder.BuildUninstallArgs(appName, global, purge),
            options is null ? new ScoopCommandExecutionOptions { IsWriteOperation = true } : options with { IsWriteOperation = true },
            cancellationToken);

    /// <summary>
    /// Updates one package, all packages (<paramref name="updateAll"/>), or Scoop itself via <c>scoop update</c>.
    /// </summary>
    public Task<WinRackResult<ScoopCommandExecutionResult>> UpdateAsync(
        string? packageSpec = null,
        bool global = false,
        bool updateAll = false,
        ScoopCommandExecutionOptions? options = null,
        CancellationToken cancellationToken = default)
        => ExecuteValidatedCommandAsync(
            ScoopCommandBuilder.BuildUpdateArgs(packageSpec, global, updateAll),
            options is null ? new ScoopCommandExecutionOptions { IsWriteOperation = true } : options with { IsWriteOperation = true },
            cancellationToken);

    /// <summary>
    /// Holds or unholds updates for <paramref name="appName"/> via <c>scoop hold</c> / <c>unhold</c>.
    /// </summary>
    public Task<WinRackResult<ScoopCommandExecutionResult>> SetHoldAsync(
        string appName,
        bool hold,
        bool global = false,
        ScoopCommandExecutionOptions? options = null,
        CancellationToken cancellationToken = default)
        => ExecuteValidatedCommandAsync(
            ScoopCommandBuilder.BuildHoldArgs(appName, hold, global),
            options is null ? new ScoopCommandExecutionOptions { IsWriteOperation = true } : options with { IsWriteOperation = true },
            cancellationToken);

    /// <summary>
    /// Cleans up superseded app versions and optional cache via <c>scoop cleanup</c>.
    /// </summary>
    public Task<WinRackResult<ScoopCommandExecutionResult>> CleanupAsync(
        string? appName = null,
        bool global = false,
        bool clearCache = false,
        ScoopCommandExecutionOptions? options = null,
        CancellationToken cancellationToken = default)
        => ExecuteValidatedCommandAsync(
            ScoopCommandBuilder.BuildCleanupArgs(appName, global, clearCache),
            options is null ? new ScoopCommandExecutionOptions { IsWriteOperation = true } : options with { IsWriteOperation = true },
            cancellationToken);

    /// <summary>
    /// Registers a Scoop bucket via <c>scoop bucket add</c>.
    /// </summary>
    public Task<WinRackResult<ScoopCommandExecutionResult>> AddBucketAsync(
        string bucketName,
        string? remoteUrl = null,
        ScoopCommandExecutionOptions? options = null,
        CancellationToken cancellationToken = default)
        => ExecuteValidatedCommandAsync(
            ScoopCommandBuilder.BuildBucketAddArgs(bucketName, remoteUrl),
            options is null ? new ScoopCommandExecutionOptions { IsWriteOperation = true } : options with { IsWriteOperation = true },
            cancellationToken);

    /// <summary>
    /// Removes a Scoop bucket via <c>scoop bucket rm</c>.
    /// </summary>
    public Task<WinRackResult<ScoopCommandExecutionResult>> RemoveBucketAsync(
        string bucketName,
        ScoopCommandExecutionOptions? options = null,
        CancellationToken cancellationToken = default)
        => ExecuteValidatedCommandAsync(
            ScoopCommandBuilder.BuildBucketRemoveArgs(bucketName),
            options is null ? new ScoopCommandExecutionOptions { IsWriteOperation = true } : options with { IsWriteOperation = true },
            cancellationToken);

    /// <summary>
    /// Runs read-only <c>scoop checkup</c> diagnostics without acquiring write locks or suppressing watcher events.
    /// </summary>
    public ValueTask<WinRackResult<ScoopCommandExecutionResult>> RunCheckupAsync(
        ScoopCommandExecutionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var effectiveOptions = options is null
            ? new ScoopCommandExecutionOptions { IsWriteOperation = false }
            : options with { IsWriteOperation = false };
        return ExecuteAsync(ScoopCommandBuilder.BuildCheckupArgs(), effectiveOptions, cancellationToken);
    }

    private async Task<WinRackResult<ScoopCommandExecutionResult>> ExecuteValidatedCommandAsync(
        WinRackResult<IReadOnlyList<string>> argsResult,
        ScoopCommandExecutionOptions options,
        CancellationToken cancellationToken)
    {
        if (!argsResult.TryGetSuccess(out var args))
        {
            argsResult.TryGetFailure(out var argsFailure);
            return WinRackResult.Fail<ScoopCommandExecutionResult>(
                argsFailure.Code,
                argsFailure.Detail,
                argsFailure.Parameters);
        }

        var execResult = await ExecuteAsync(args, options, cancellationToken).ConfigureAwait(false);
        if (!execResult.TryGetSuccess(out var completed))
        {
            return execResult;
        }

        if (completed.ExitCode != 0)
        {
            var rawDiagnostic = string.IsNullOrWhiteSpace(completed.StandardError)
                ? completed.StandardOutput
                : completed.StandardError;
            return WinRackResult.Fail<ScoopCommandExecutionResult>(
                WinRackErrorCode.GeneralError,
                $"Scoop command '{args[0]}' failed with exit code {completed.ExitCode}: {SensitiveDataRedactor.Redact(rawDiagnostic)}");
        }

        return WinRackResult.Ok(completed);
    }

    private static bool IsKnownReadOnlyCommand(string[] scoopArguments)
    {
        if (scoopArguments.Length == 0)
        {
            return false;
        }

        var verb = scoopArguments[0];
        if (ReadOnlyTopLevelVerbs.Contains(verb))
        {
            return true;
        }

        return string.Equals(verb, "bucket", StringComparison.OrdinalIgnoreCase) &&
               scoopArguments.Length >= 2 &&
               string.Equals(scoopArguments[1], "list", StringComparison.OrdinalIgnoreCase);
    }

    private static Dictionary<string, string?> BuildChildEnvironment(
        ScoopRootResolution roots,
        string resolvedConfigFilePath,
        IReadOnlyDictionary<string, string?>? overrides)
    {
        var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        if (LocalPathGuard.TryNormalizeLocalPath(resolvedConfigFilePath, out var safeConfigPath))
        {
            // Keep child native Scoop aligned with ScoopConfigStore regardless of late registry XDG changes.
            var xdgCandidate = Path.GetDirectoryName(Path.GetDirectoryName(safeConfigPath));
            env["XDG_CONFIG_HOME"] = string.IsNullOrWhiteSpace(xdgCandidate) ? null : xdgCandidate;
        }

        if (overrides is not null)
        {
            foreach (var pair in overrides)
            {
                if (string.Equals(pair.Key, "SCOOP", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(pair.Key, "SCOOP_GLOBAL", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(pair.Key, "XDG_CONFIG_HOME", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                env[pair.Key] = pair.Value;
            }
        }

        if (!string.IsNullOrWhiteSpace(roots.UserRoot))
        {
            env["SCOOP"] = roots.UserRoot;
        }

        if (!string.IsNullOrWhiteSpace(roots.GlobalRoot))
        {
            env["SCOOP_GLOBAL"] = roots.GlobalRoot;
        }

        return env;
    }

    private static bool IsSelfUpdateBlocked(
        string[] scoopArguments,
        ScoopRootResolution roots,
        Dictionary<string, string?> effectiveEnv,
        string? currentExecutablePath)
    {
        if (!TargetsWinRackSelfUpdate(scoopArguments) ||
            !LocalPathGuard.TryNormalizeLocalPath(currentExecutablePath, out var safeCurrentExe))
        {
            return false;
        }

        effectiveEnv.TryGetValue("SCOOP", out var envScoop);
        effectiveEnv.TryGetValue("SCOOP_GLOBAL", out var envGlobal);

        return IsUnderManagedWinRackDir(safeCurrentExe, roots.UserRoot) ||
               IsUnderManagedWinRackDir(safeCurrentExe, roots.GlobalRoot) ||
               IsUnderManagedWinRackDir(safeCurrentExe, envScoop) ||
               IsUnderManagedWinRackDir(safeCurrentExe, envGlobal);
    }

    private static bool TargetsWinRackSelfUpdate(string[] scoopArguments)
    {
        if (scoopArguments.Length < 2 ||
            !string.Equals(scoopArguments[0], "update", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        for (var i = 1; i < scoopArguments.Length; i++)
        {
            var token = scoopArguments[i];
            if (string.IsNullOrWhiteSpace(token))
            {
                continue;
            }

            if (string.Equals(token, "*", StringComparison.Ordinal) ||
                string.Equals(token, "--all", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(token, "-a", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (token.StartsWith('-'))
            {
                continue;
            }

            var slashIndex = token.LastIndexOf('/');
            var appName = slashIndex >= 0 ? token[(slashIndex + 1)..] : token;
            if (string.Equals(appName, "winrack", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsUnderManagedWinRackDir(string safeCurrentExe, string? rootDirectory)
    {
        if (!LocalPathGuard.TryNormalizeLocalPath(rootDirectory, out var safeRoot))
        {
            return false;
        }

        var winrackAppDir = Path.Combine(safeRoot, "apps", "winrack") + Path.DirectorySeparatorChar;
        return safeCurrentExe.StartsWith(winrackAppDir, StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildSanitizedAuditTarget(string[] scoopArguments)
    {
        if (scoopArguments.Length <= 1)
        {
            return scoopArguments[0];
        }

        var verb = scoopArguments[0];
        if (string.Equals(verb, "bucket", StringComparison.OrdinalIgnoreCase) &&
            scoopArguments.Length >= 3 &&
            string.Equals(scoopArguments[1], "add", StringComparison.OrdinalIgnoreCase))
        {
            // Never log remote URLs (which may include signed tokens or credentials) for bucket add operations.
            return SensitiveDataRedactor.Redact($"add {scoopArguments[2]}");
        }

        var sanitizedTokens = new string[scoopArguments.Length - 1];
        for (var i = 1; i < scoopArguments.Length; i++)
        {
            var token = scoopArguments[i];
            if (Uri.TryCreate(token, UriKind.Absolute, out var uri) && !uri.IsFile)
            {
                var builder = new UriBuilder(uri)
                {
                    UserName = string.Empty,
                    Password = string.Empty,
                    Query = string.Empty,
                    Fragment = string.Empty,
                };
                token = builder.Uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);
            }

            sanitizedTokens[i - 1] = token;
        }

        return SensitiveDataRedactor.Redact(string.Join(' ', sanitizedTokens));
    }

    private async Task RecordAuditBestEffortAsync(
        bool isWriteOperation,
        string[] scoopArguments,
        AuditOutcome outcome,
        WinRackErrorCode errorCode,
        string? detail)
    {
        if (!isWriteOperation || _auditLogWriter is null)
        {
            return;
        }

        try
        {
            var verb = scoopArguments[0];
            var auditTarget = BuildSanitizedAuditTarget(scoopArguments);
            var entry = new AuditLogEntry(
                _timeProvider.GetUtcNow(),
                _lockManager.ProcessRole,
                $"scoop.{verb}",
                auditTarget,
                outcome,
                errorCode,
                detail is null ? null : SensitiveDataRedactor.Redact(detail));

            await _auditLogWriter.WriteAsync(entry).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Best-effort operational audit logging must never crash Scoop operations.
        }
    }
}
