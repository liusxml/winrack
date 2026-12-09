using System.ComponentModel;
using System.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Launcher.Models;
using ChonkyBird.WinRack.Core.Launcher.Services;

namespace ChonkyBird.WinRack.Core.Orchestration.Launching;

/// <summary>
/// Captures the launch outcome of a managed WinRack shortcut alias.
/// </summary>
/// <param name="AliasId">Unique shortcut catalog identifier.</param>
/// <param name="Alias">Launched command alias.</param>
/// <param name="Kind">Target kind (<c>Executable</c>, <c>Directory</c>, or <c>Url</c>).</param>
/// <param name="TargetPath">Validated target executable, directory, or HTTP(S) URL.</param>
/// <param name="ProcessId">Spawned child process identifier when available.</param>
/// <param name="UsedFreshEnvironment">
/// <see langword="true"/> when launched directly with a rebuilt <see cref="IFreshEnvironmentProvider"/> environment block;
/// <see langword="false"/> when delegated to Windows <c>ShellExecuteExW</c> for directories or URLs.
/// </param>
/// <param name="Note">Optional explanatory note documenting shell launch environment behavior.</param>
public sealed record ShortcutLaunchResult(
    string AliasId,
    string Alias,
    ShortcutTargetKind Kind,
    string TargetPath,
    int? ProcessId,
    bool UsedFreshEnvironment,
    string? Note = null);

/// <summary>
/// Launches registered WinRack shortcut aliases by <c>aliasId</c>, injecting a freshly rebuilt Registry
/// environment block for executables and delegating directories/URLs to Windows Shell execution.
/// </summary>
public interface IFreshEnvironmentLauncher
{
    /// <summary>
    /// Looks up <paramref name="aliasId"/> in <c>shortcuts.json</c> and launches its target safely.
    /// </summary>
    /// <param name="aliasId">Unique shortcut catalog identifier.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Launch metadata or structured validation/execution failure.</returns>
    ValueTask<WinRackResult<ShortcutLaunchResult>> LaunchByAliasIdAsync(
        string aliasId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Default implementation of <see cref="IFreshEnvironmentLauncher"/>.
/// </summary>
public sealed class FreshEnvironmentLauncher : IFreshEnvironmentLauncher
{
    private readonly IShortcutCatalogService _catalogService;
    private readonly IFreshEnvironmentProvider _freshEnvironmentProvider;
    private readonly IAuditLogWriter? _auditLogWriter;
    private readonly TimeProvider _timeProvider;
    private readonly ProcessRole _processRole;
    private readonly Func<ProcessStartInfo, WinRackResult<int?>> _executableStarter;
    private readonly Func<ProcessStartInfo, WinRackResult<int?>> _shellStarter;

    /// <summary>
    /// Initializes a new instance of <see cref="FreshEnvironmentLauncher"/>.
    /// </summary>
    /// <param name="catalogService">Managed shortcut catalog store.</param>
    /// <param name="freshEnvironmentProvider">Provider rebuilding fresh Windows Registry environment blocks.</param>
    /// <param name="auditLogWriter">Optional operational audit writer.</param>
    /// <param name="timeProvider">Optional injectable clock; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="processRole">Current executing process role used for audit entries.</param>
    /// <param name="executableStarter">Optional direct executable process starter seam for testing.</param>
    /// <param name="shellStarter">Optional Windows shell starter seam for testing directory/URL launches without UI side effects.</param>
    public FreshEnvironmentLauncher(
        IShortcutCatalogService catalogService,
        IFreshEnvironmentProvider freshEnvironmentProvider,
        IAuditLogWriter? auditLogWriter = null,
        TimeProvider? timeProvider = null,
        ProcessRole processRole = ProcessRole.Cli,
        Func<ProcessStartInfo, WinRackResult<int?>>? executableStarter = null,
        Func<ProcessStartInfo, WinRackResult<int?>>? shellStarter = null)
    {
        ArgumentNullException.ThrowIfNull(catalogService);
        ArgumentNullException.ThrowIfNull(freshEnvironmentProvider);

        _catalogService = catalogService;
        _freshEnvironmentProvider = freshEnvironmentProvider;
        _auditLogWriter = auditLogWriter;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _processRole = processRole;
        _executableStarter = executableStarter ?? DefaultStartProcess;
        _shellStarter = shellStarter ?? DefaultStartProcess;
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<ShortcutLaunchResult>> LaunchByAliasIdAsync(
        string aliasId,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return WinRackResult.Fail<ShortcutLaunchResult>(
                WinRackErrorCode.Cancelled,
                "Shortcut launch was cancelled.");
        }

        if (string.IsNullOrWhiteSpace(aliasId))
        {
            return WinRackResult.Fail<ShortcutLaunchResult>(
                WinRackErrorCode.InvalidArguments,
                "Shortcut alias ID is required.");
        }

        var trimmedId = aliasId.Trim();
        WinRackResult<ShortcutCatalogLoadResult> loadResult;
        try
        {
            loadResult = await _catalogService.LoadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return WinRackResult.Fail<ShortcutLaunchResult>(
                WinRackErrorCode.Cancelled,
                "Shortcut launch was cancelled.");
        }

        if (!loadResult.TryGetSuccess(out var catalogLoad))
        {
            loadResult.TryGetFailure(out var loadFailure);
            return WinRackResult.Fail<ShortcutLaunchResult>(
                loadFailure.Code,
                loadFailure.Detail,
                loadFailure.Parameters);
        }

        var entry = catalogLoad.Document.Items.FirstOrDefault(item =>
            string.Equals(item.AliasId, trimmedId, StringComparison.OrdinalIgnoreCase));

        if (entry is null)
        {
            return WinRackResult.Fail<ShortcutLaunchResult>(
                WinRackErrorCode.ValidationFailed,
                $"Shortcut entry '{trimmedId}' was not found in shortcuts.json.");
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return WinRackResult.Fail<ShortcutLaunchResult>(
                WinRackErrorCode.Cancelled,
                "Shortcut launch was cancelled.");
        }

        var outcome = entry.Kind switch
        {
            ShortcutTargetKind.Executable => LaunchExecutable(entry),
            ShortcutTargetKind.Directory => LaunchDirectory(entry),
            ShortcutTargetKind.Url => LaunchUrl(entry),
            _ => WinRackResult.Fail<ShortcutLaunchResult>(
                WinRackErrorCode.UnsupportedShortcutTarget,
                $"Unsupported shortcut target kind '{entry.Kind}'."),
        };

        if (outcome.TryGetSuccess(out var launched))
        {
            await RecordAuditBestEffortAsync(entry.AliasId, AuditOutcome.Success, WinRackErrorCode.None, launched.Kind.ToString())
                .ConfigureAwait(false);
            return WinRackResult.Ok(launched);
        }

        outcome.TryGetFailure(out var launchFailure);
        await RecordAuditBestEffortAsync(entry.AliasId, AuditOutcome.Failed, launchFailure.Code, launchFailure.Detail)
            .ConfigureAwait(false);
        return WinRackResult.Fail<ShortcutLaunchResult>(
            launchFailure.Code,
            launchFailure.Detail,
            launchFailure.Parameters);
    }

    private WinRackResult<ShortcutLaunchResult> LaunchExecutable(ShortcutEntry entry)
    {
        if (!LocalPathGuard.TryNormalizeLocalPath(entry.TargetPath, out var safeExecutablePath) ||
            !File.Exists(safeExecutablePath))
        {
            return WinRackResult.Fail<ShortcutLaunchResult>(
                WinRackErrorCode.ValidationFailed,
                $"Shortcut target executable '{entry.TargetPath}' does not exist on a local drive.");
        }

        var workingDirectory = ResolveWorkingDirectory(entry.WorkingDirectory, safeExecutablePath);
        if (workingDirectory is null)
        {
            return WinRackResult.Fail<ShortcutLaunchResult>(
                WinRackErrorCode.ValidationFailed,
                $"Configured working directory '{entry.WorkingDirectory}' does not exist on a local drive.");
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = safeExecutablePath,
            Arguments = entry.Arguments ?? string.Empty,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
        };

        startInfo.Environment.Clear();
        foreach (var pair in _freshEnvironmentProvider.GetFreshEnvironment())
        {
            startInfo.Environment[pair.Key] = pair.Value;
        }

        var started = _executableStarter(startInfo);
        if (!started.TryGetSuccess(out var pid))
        {
            started.TryGetFailure(out var failure);
            return WinRackResult.Fail<ShortcutLaunchResult>(failure.Code, failure.Detail, failure.Parameters);
        }

        return WinRackResult.Ok(new ShortcutLaunchResult(
            entry.AliasId,
            entry.Alias,
            ShortcutTargetKind.Executable,
            safeExecutablePath,
            pid,
            UsedFreshEnvironment: true));
    }

    private WinRackResult<ShortcutLaunchResult> LaunchDirectory(ShortcutEntry entry)
    {
        if (!LocalPathGuard.TryNormalizeLocalPath(entry.TargetPath, out var safeDir) ||
            !LocalPathGuard.IsSafeLocalDirectoryTarget(safeDir) ||
            !Directory.Exists(safeDir))
        {
            return WinRackResult.Fail<ShortcutLaunchResult>(
                WinRackErrorCode.ValidationFailed,
                $"Shortcut target directory '{entry.TargetPath}' is invalid or missing on a local drive.");
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = safeDir,
            Verb = "open",
            UseShellExecute = true,
        };

        var started = _shellStarter(startInfo);
        if (!started.TryGetSuccess(out var pid))
        {
            started.TryGetFailure(out var failure);
            return WinRackResult.Fail<ShortcutLaunchResult>(failure.Code, failure.Detail, failure.Parameters);
        }

        return WinRackResult.Ok(new ShortcutLaunchResult(
            entry.AliasId,
            entry.Alias,
            ShortcutTargetKind.Directory,
            safeDir,
            pid,
            UsedFreshEnvironment: false,
            Note: "Opened directory via Windows ShellExecuteExW; OS shell launches do not inject custom environment blocks."));
    }

    private WinRackResult<ShortcutLaunchResult> LaunchUrl(ShortcutEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.TargetPath) ||
            !Uri.TryCreate(entry.TargetPath.Trim(), UriKind.Absolute, out var uri) ||
            (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            return WinRackResult.Fail<ShortcutLaunchResult>(
                WinRackErrorCode.UnsupportedShortcutTarget,
                "URL shortcuts must use an http or https URI.");
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = uri.AbsoluteUri,
            Verb = "open",
            UseShellExecute = true,
        };

        var started = _shellStarter(startInfo);
        if (!started.TryGetSuccess(out var pid))
        {
            started.TryGetFailure(out var failure);
            return WinRackResult.Fail<ShortcutLaunchResult>(failure.Code, failure.Detail, failure.Parameters);
        }

        return WinRackResult.Ok(new ShortcutLaunchResult(
            entry.AliasId,
            entry.Alias,
            ShortcutTargetKind.Url,
            uri.AbsoluteUri,
            pid,
            UsedFreshEnvironment: false,
            Note: "Opened URL via Windows ShellExecuteExW; OS shell launches do not inject custom environment blocks."));
    }

    private static string? ResolveWorkingDirectory(string? configuredWorkingDir, string safeExecutablePath)
    {
        if (!string.IsNullOrWhiteSpace(configuredWorkingDir))
        {
            return LocalPathGuard.TryNormalizeLocalPath(configuredWorkingDir, out var safeWorkDir) &&
                   Directory.Exists(safeWorkDir)
                ? safeWorkDir
                : null;
        }

        return Path.GetDirectoryName(safeExecutablePath) ?? AppContext.BaseDirectory;
    }

    private static WinRackResult<int?> DefaultStartProcess(ProcessStartInfo startInfo)
    {
        try
        {
            using var process = Process.Start(startInfo);
            return WinRackResult.Ok(process?.Id);
        }
        catch (Win32Exception ex)
        {
            return WinRackResult.Fail<int?>(
                WinRackErrorCode.GeneralError,
                SensitiveDataRedactor.Redact(ex.Message));
        }
        catch (InvalidOperationException ex)
        {
            return WinRackResult.Fail<int?>(
                WinRackErrorCode.GeneralError,
                SensitiveDataRedactor.Redact(ex.Message));
        }
    }

    private async Task RecordAuditBestEffortAsync(
        string aliasId,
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
            var entry = new AuditLogEntry(
                _timeProvider.GetUtcNow(),
                _processRole,
                "launcher.launch",
                aliasId,
                outcome,
                errorCode,
                detail is null ? null : SensitiveDataRedactor.Redact(detail));

            await _auditLogWriter.WriteAsync(entry).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Best-effort audit logging must not fail shortcut launches.
        }
    }
}
