using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Scoop.Execution;
using ChonkyBird.WinRack.Core.Scoop.Paths;

namespace ChonkyBird.WinRack.Core.Orchestration.Updates;

/// <summary>
/// Default GUI-only implementation of <see cref="IDetachedSelfUpdateLauncher"/>.
/// Never assigns the updater to <see cref="Foundation.Interop.Win32JobObject"/> and ensures the temporary
/// PowerShell script self-deletes in <c>finally</c> and exits immediately after relaunching WinRack.
/// </summary>
public sealed class DetachedSelfUpdateLauncher : IDetachedSelfUpdateLauncher
{
    private const int MinTimeoutSeconds = 3;
    private const int MaxTimeoutSeconds = 60;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private const string SingleShotUpdaterScriptContent =
        """
        param(
            [Parameter(Mandatory = $true)][int]$ParentPid,
            [Parameter(Mandatory = $true)][int]$TimeoutSeconds,
            [Parameter(Mandatory = $true)][string]$ScoopScript,
            [Parameter(Mandatory = $true)][string]$RelaunchExe,
            [switch]$GlobalScope,
            [switch]$Relaunch
        )

        $ErrorActionPreference = 'Stop'
        try {
            $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
            while ($true) {
                $proc = Get-Process -Id $ParentPid -ErrorAction SilentlyContinue
                if ($null -eq $proc) {
                    break
                }

                if ([DateTime]::UtcNow -ge $deadline) {
                    exit 1
                }

                Start-Sleep -Milliseconds 250
            }

            $scoopArgs = @('update', 'winrack')
            if ($GlobalScope.IsPresent) {
                $scoopArgs += '--global'
            }

            & $ScoopScript @scoopArgs
            if ($LASTEXITCODE -ne 0) {
                exit $LASTEXITCODE
            }

            if ($Relaunch.IsPresent -and (Test-Path -LiteralPath $RelaunchExe -PathType Leaf)) {
                Start-Process -FilePath $RelaunchExe -WorkingDirectory (Split-Path -Parent $RelaunchExe)
            }
        }
        finally {
            if ($PSCommandPath -and (Test-Path -LiteralPath $PSCommandPath -PathType Leaf)) {
                Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue
            }
        }
        """;

    private readonly IScoopPathResolver _scoopPathResolver;
    private readonly WinRackSettingsStore? _settingsStore;
    private readonly AtomicFileWriter _atomicFileWriter;
    private readonly IAuditLogWriter? _auditLogWriter;
    private readonly TimeProvider _timeProvider;
    private readonly string _tempDirectory;
    private readonly Func<string?> _windowsPowerShellResolver;
    private readonly Func<ProcessStartInfo, WinRackResult<int?>> _detachedProcessStarter;

    /// <summary>
    /// Initializes a new <see cref="DetachedSelfUpdateLauncher"/>.
    /// </summary>
    /// <param name="scoopPathResolver">Scoop installation path resolver.</param>
    /// <param name="settingsStore">Optional settings store supplying <c>customScoopRoot</c>.</param>
    /// <param name="atomicFileWriter">Optional atomic file writer; defaults to <see cref="AtomicFileWriter.Default"/>.</param>
    /// <param name="auditLogWriter">Optional operational audit log writer.</param>
    /// <param name="timeProvider">Optional injectable clock; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="tempDirectory">Optional temporary directory override for isolated tests.</param>
    /// <param name="windowsPowerShellResolver">Optional Windows PowerShell 5.1 resolver override for testing.</param>
    /// <param name="detachedProcessStarter">Optional detached process starter seam for testing.</param>
    public DetachedSelfUpdateLauncher(
        IScoopPathResolver scoopPathResolver,
        WinRackSettingsStore? settingsStore = null,
        AtomicFileWriter? atomicFileWriter = null,
        IAuditLogWriter? auditLogWriter = null,
        TimeProvider? timeProvider = null,
        string? tempDirectory = null,
        Func<string?>? windowsPowerShellResolver = null,
        Func<ProcessStartInfo, WinRackResult<int?>>? detachedProcessStarter = null)
    {
        ArgumentNullException.ThrowIfNull(scoopPathResolver);

        _scoopPathResolver = scoopPathResolver;
        _settingsStore = settingsStore;
        _atomicFileWriter = atomicFileWriter ?? AtomicFileWriter.Default;
        _auditLogWriter = auditLogWriter;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _tempDirectory = string.IsNullOrWhiteSpace(tempDirectory) ? Path.GetTempPath() : tempDirectory;
        _windowsPowerShellResolver = windowsPowerShellResolver ?? (() => ScoopCommandBuilder.ResolveWindowsPowerShellExecutable());
        _detachedProcessStarter = detachedProcessStarter ?? DefaultStartDetachedProcess;
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<DetachedSelfUpdateEligibility>> CheckEligibilityAsync(
        string? currentExecutablePath = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var candidateExe = string.IsNullOrWhiteSpace(currentExecutablePath)
            ? Environment.ProcessPath
            : currentExecutablePath.Trim();

        if (!LocalPathGuard.TryNormalizeLocalPath(candidateExe, out var safeExePath))
        {
            return WinRackResult.Ok(new DetachedSelfUpdateEligibility(
                IsEligible: false,
                IsGlobalScope: false,
                ScoopScriptPath: null,
                RelaunchExecutablePath: null,
                Reason: "Current WinRack executable path could not be resolved on a local drive."));
        }

        WinRackSettings? settings = null;
        if (_settingsStore is not null)
        {
            var loadRes = await _settingsStore.LoadReadOnlyNoRepairAsync(cancellationToken).ConfigureAwait(false);
            if (loadRes.TryGetSuccess(out var loaded))
            {
                settings = loaded.Settings;
            }
        }

        var rootsRes = _scoopPathResolver.Resolve(settings);
        if (!rootsRes.TryGetSuccess(out var roots))
        {
            return WinRackResult.Ok(new DetachedSelfUpdateEligibility(
                IsEligible: false,
                IsGlobalScope: false,
                ScoopScriptPath: null,
                RelaunchExecutablePath: null,
                Reason: "Scoop installation roots could not be resolved."));
        }

        var rawScoopScript = !string.IsNullOrWhiteSpace(roots.UserRoot)
            ? Path.Combine(roots.UserRoot, "apps", "scoop", "current", "bin", "scoop.ps1")
            : null;
        if (string.IsNullOrWhiteSpace(rawScoopScript) ||
            !LocalPathGuard.TryNormalizeLocalPath(rawScoopScript, out var safeScoopScript) ||
            !File.Exists(safeScoopScript))
        {
            return WinRackResult.Ok(new DetachedSelfUpdateEligibility(
                IsEligible: false,
                IsGlobalScope: false,
                ScoopScriptPath: null,
                RelaunchExecutablePath: null,
                Reason: "Scoop entry script (scoop.ps1) was not found."));
        }

        var isUserWinRack = IsUnderScoopWinRackDir(safeExePath, roots.UserRoot);
        var isGlobalWinRack = !isUserWinRack && IsUnderScoopWinRackDir(safeExePath, roots.GlobalRoot);
        if (!isUserWinRack && !isGlobalWinRack)
        {
            return WinRackResult.Ok(new DetachedSelfUpdateEligibility(
                IsEligible: false,
                IsGlobalScope: false,
                ScoopScriptPath: safeScoopScript,
                RelaunchExecutablePath: null,
                Reason: "This WinRack installation is not managed by Scoop; download updates from GitHub Releases or run the installer."));
        }

        var winPowerShell = _windowsPowerShellResolver();
        if (string.IsNullOrWhiteSpace(winPowerShell) || !File.Exists(winPowerShell))
        {
            return WinRackResult.Ok(new DetachedSelfUpdateEligibility(
                IsEligible: false,
                IsGlobalScope: isGlobalWinRack,
                ScoopScriptPath: safeScoopScript,
                RelaunchExecutablePath: null,
                Reason: "Windows PowerShell 5.1 host executable was not found in System32."));
        }

        var owningRoot = isGlobalWinRack ? roots.GlobalRoot : roots.UserRoot;
        if (string.IsNullOrWhiteSpace(owningRoot))
        {
            return WinRackResult.Ok(new DetachedSelfUpdateEligibility(
                IsEligible: false,
                IsGlobalScope: isGlobalWinRack,
                ScoopScriptPath: safeScoopScript,
                RelaunchExecutablePath: null,
                Reason: "Owning Scoop root directory could not be resolved."));
        }

        var relaunchPath = Path.Combine(owningRoot, "apps", "winrack", "current", "WinRack.App.exe");
        if (!LocalPathGuard.TryNormalizeLocalPath(relaunchPath, out var safeRelaunchPath))
        {
            return WinRackResult.Ok(new DetachedSelfUpdateEligibility(
                IsEligible: false,
                IsGlobalScope: isGlobalWinRack,
                ScoopScriptPath: safeScoopScript,
                RelaunchExecutablePath: null,
                Reason: "Resolved WinRack relaunch executable path is outside local drives."));
        }

        return WinRackResult.Ok(new DetachedSelfUpdateEligibility(
            IsEligible: true,
            IsGlobalScope: isGlobalWinRack,
            ScoopScriptPath: safeScoopScript,
            RelaunchExecutablePath: safeRelaunchPath));
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<DetachedSelfUpdateLaunchResult>> LaunchDetachedSelfUpdateAsync(
        DetachedSelfUpdateOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();

        if (options.ParentProcessId <= 0)
        {
            return WinRackResult.Fail<DetachedSelfUpdateLaunchResult>(
                WinRackErrorCode.ValidationFailed,
                "Parent process identifier must be positive.");
        }

        var eligibilityRes = await CheckEligibilityAsync(options.CurrentExecutablePath, cancellationToken)
            .ConfigureAwait(false);
        if (!eligibilityRes.TryGetSuccess(out var eligibility))
        {
            eligibilityRes.TryGetFailure(out var eligFailure);
            return WinRackResult.Fail<DetachedSelfUpdateLaunchResult>(eligFailure.Code, eligFailure.Detail, eligFailure.Parameters);
        }

        if (!eligibility.IsEligible ||
            string.IsNullOrWhiteSpace(eligibility.ScoopScriptPath) ||
            string.IsNullOrWhiteSpace(eligibility.RelaunchExecutablePath))
        {
            return WinRackResult.Fail<DetachedSelfUpdateLaunchResult>(
                WinRackErrorCode.ValidationFailed,
                eligibility.Reason ?? "Current WinRack installation is not eligible for detached Scoop self-update.");
        }

        if (!LocalPathGuard.TryNormalizeLocalPath(_tempDirectory, out var safeTempDir))
        {
            return WinRackResult.Fail<DetachedSelfUpdateLaunchResult>(
                WinRackErrorCode.ValidationFailed,
                "Temporary script directory is outside local drives.");
        }

        var winPowerShell = _windowsPowerShellResolver();
        if (string.IsNullOrWhiteSpace(winPowerShell))
        {
            return WinRackResult.Fail<DetachedSelfUpdateLaunchResult>(
                WinRackErrorCode.ValidationFailed,
                "Windows PowerShell 5.1 executable was not found in System32.");
        }

        var clampedTimeout = Math.Clamp(options.WaitForParentTimeoutSeconds, MinTimeoutSeconds, MaxTimeoutSeconds);
        var scriptPath = Path.Combine(safeTempDir, $"winrack-selfupdate-{Guid.NewGuid():N}.ps1");

        try
        {
            Directory.CreateDirectory(safeTempDir);
            var scriptBytes = Utf8NoBom.GetBytes(SingleShotUpdaterScriptContent.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n");
            await _atomicFileWriter.WriteAllBytesAsync(scriptPath, scriptBytes, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return WinRackResult.Fail<DetachedSelfUpdateLaunchResult>(WinRackErrorCode.GeneralError, ex.Message);
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = winPowerShell,
            WorkingDirectory = safeTempDir,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-ExecutionPolicy");
        startInfo.ArgumentList.Add("Bypass");
        startInfo.ArgumentList.Add("-File");
        startInfo.ArgumentList.Add(scriptPath);
        startInfo.ArgumentList.Add("-ParentPid");
        startInfo.ArgumentList.Add(options.ParentProcessId.ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("-TimeoutSeconds");
        startInfo.ArgumentList.Add(clampedTimeout.ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("-ScoopScript");
        startInfo.ArgumentList.Add(eligibility.ScoopScriptPath);
        startInfo.ArgumentList.Add("-RelaunchExe");
        startInfo.ArgumentList.Add(eligibility.RelaunchExecutablePath);
        if (eligibility.IsGlobalScope)
        {
            startInfo.ArgumentList.Add("-GlobalScope");
        }

        if (options.RelaunchAfterUpdate)
        {
            startInfo.ArgumentList.Add("-Relaunch");
        }

        // Explicitly launched outside Win32JobObject so the short-lived updater survives parent GUI exit.
        var startRes = _detachedProcessStarter(startInfo);
        if (!startRes.TryGetSuccess(out var updaterPid))
        {
            TryDeleteScriptQuietly(scriptPath);
            startRes.TryGetFailure(out var startFailure);
            await WriteAuditBestEffortAsync(AuditOutcome.Failed, startFailure.Code, startFailure.Detail)
                .ConfigureAwait(false);
            return WinRackResult.Fail<DetachedSelfUpdateLaunchResult>(
                startFailure.Code,
                startFailure.Detail,
                startFailure.Parameters);
        }

        await WriteAuditBestEffortAsync(
            AuditOutcome.Success,
            WinRackErrorCode.None,
            $"updaterPid={updaterPid};global={eligibility.IsGlobalScope};timeout={clampedTimeout}s").ConfigureAwait(false);

        return WinRackResult.Ok(new DetachedSelfUpdateLaunchResult(
            updaterPid,
            scriptPath,
            eligibility.RelaunchExecutablePath));
    }

    private static bool IsUnderScoopWinRackDir(string normalizedExePath, string? rawRoot)
    {
        if (string.IsNullOrWhiteSpace(rawRoot) || !LocalPathGuard.TryNormalizeLocalPath(rawRoot, out var safeRoot))
        {
            return false;
        }

        var winrackPrefix = Path.Combine(safeRoot, "apps", "winrack") + Path.DirectorySeparatorChar;
        return normalizedExePath.StartsWith(winrackPrefix, StringComparison.OrdinalIgnoreCase);
    }

    private static void TryDeleteScriptQuietly(string scriptPath)
    {
        try
        {
            if (File.Exists(scriptPath))
            {
                File.Delete(scriptPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ignore cleanup failure for transient temp script.
        }
    }

    private static WinRackResult<int?> DefaultStartDetachedProcess(ProcessStartInfo startInfo)
    {
        try
        {
            using var process = Process.Start(startInfo);
            return WinRackResult.Ok(process?.Id);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return WinRackResult.Fail<int?>(WinRackErrorCode.GeneralError, SensitiveDataRedactor.Redact(ex.Message));
        }
    }

    private async ValueTask WriteAuditBestEffortAsync(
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
            await _auditLogWriter.WriteAsync(
                new AuditLogEntry(
                    _timeProvider.GetUtcNow().ToUniversalTime(),
                    ProcessRole.Gui,
                    "app.self-update.launch",
                    "winrack",
                    outcome,
                    errorCode,
                    SensitiveDataRedactor.Redact(detail)),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Best-effort audit logging must not abort detached self-update launch.
        }
    }
}
