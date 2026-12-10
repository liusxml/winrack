using System.Collections.Frozen;
using System.Security;
using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Interop;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Scoop.Checkup.Rules;
using ChonkyBird.WinRack.Core.Scoop.Execution;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Core.Scoop.Paths;
using ChonkyBird.WinRack.Core.Scoop.Scanner;
using Microsoft.Win32;

namespace ChonkyBird.WinRack.Core.Orchestration.Terminal;

/// <summary>
/// Default GUI-only implementation of <see cref="ITerminalInfraInspector"/>.
/// Performs read-only probing of Windows Terminal, PowerShell 7, WinGet, and the 5-item optional terminal kit,
/// plus snapshot-backed <c>HKCU\Environment</c> PowerShell variable updates and closed 2-ID WinGet bootstrap.
/// </summary>
public sealed class TerminalInfraInspector : ITerminalInfraInspector
{
    /// <summary>
    /// Default HKCU subkey storing user environment variables.
    /// </summary>
    public const string DefaultEnvironmentSubKey = "Environment";

    /// <summary>
    /// Official WinGet package identifier for Windows Terminal.
    /// </summary>
    public const string WindowsTerminalWinGetId = "Microsoft.WindowsTerminal";

    /// <summary>
    /// Official WinGet package identifier for PowerShell 7.
    /// </summary>
    public const string PowerShellWinGetId = "Microsoft.PowerShell";

    private const string TelemetryOptOutVariableName = "POWERSHELL_TELEMETRY_OPTOUT";
    private const string UpdateCheckVariableName = "POWERSHELL_UPDATECHECK";
    private const string NerdFontsBucketName = "nerd-fonts";
    private const string JetBrainsMonoPackageName = "JetBrainsMono-NF";

    private static readonly KitComponentDescriptor[] KitCatalog =
    [
        new("starship", "main", "Starship", "starship.exe"),
        new("zoxide", "main", "zoxide", "zoxide.exe"),
        new("fzf", "main", "fzf", "fzf.exe"),
        new("bat", "main", "bat", "bat.exe"),
        new(JetBrainsMonoPackageName, NerdFontsBucketName, "JetBrainsMono Nerd Font", ExecutableFileName: null),
    ];

    private static readonly FrozenDictionary<string, KitComponentDescriptor> KitLookup = BuildKitLookup();

    private readonly IScoopPathResolver _scoopPathResolver;
    private readonly IScoopScanner _scoopScanner;
    private readonly IScoopCommandExecutor _scoopCommandExecutor;
    private readonly IProcessRunner _processRunner;
    private readonly WinRackSettingsStore? _settingsStore;
    private readonly IChangeJournal? _changeJournal;
    private readonly IAuditLogWriter? _auditLogWriter;
    private readonly TimeProvider _timeProvider;
    private readonly Func<string, string?> _environmentReader;
    private readonly string? _localAppDataDirectory;
    private readonly string _environmentSubKey;
    private readonly bool _broadcastEnvironmentChange;
    private readonly Func<bool>? _isDefaultTerminalProbe;

    /// <summary>
    /// Initializes a new <see cref="TerminalInfraInspector"/>.
    /// </summary>
    /// <param name="scoopPathResolver">Scoop installation path resolver.</param>
    /// <param name="scoopScanner">Scoop installed app scanner.</param>
    /// <param name="scoopCommandExecutor">Scoop command executor for installing optional terminal kit packages.</param>
    /// <param name="processRunner">Process runner executing version probes and allowlisted WinGet bootstrap.</param>
    /// <param name="settingsStore">Optional settings store supplying custom Scoop root overrides.</param>
    /// <param name="changeJournal">Optional change journal recording <see cref="ChangeTrigger.TerminalConfig"/> snapshots.</param>
    /// <param name="auditLogWriter">Optional operational audit log writer.</param>
    /// <param name="timeProvider">Optional injectable clock; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="environmentReader">Optional environment reader for testing.</param>
    /// <param name="localAppDataDirectory">Optional <c>LOCALAPPDATA</c> override for testing.</param>
    /// <param name="environmentSubKey">HKCU registry subkey for PowerShell environment variables (overridable for isolated tests).</param>
    /// <param name="broadcastEnvironmentChange">Whether to broadcast <c>WM_SETTINGCHANGE</c> after HKCU updates.</param>
    /// <param name="isDefaultTerminalProbe">Optional default terminal registry probe override for testing.</param>
    public TerminalInfraInspector(
        IScoopPathResolver scoopPathResolver,
        IScoopScanner scoopScanner,
        IScoopCommandExecutor scoopCommandExecutor,
        IProcessRunner processRunner,
        WinRackSettingsStore? settingsStore = null,
        IChangeJournal? changeJournal = null,
        IAuditLogWriter? auditLogWriter = null,
        TimeProvider? timeProvider = null,
        Func<string, string?>? environmentReader = null,
        string? localAppDataDirectory = null,
        string environmentSubKey = DefaultEnvironmentSubKey,
        bool broadcastEnvironmentChange = true,
        Func<bool>? isDefaultTerminalProbe = null)
    {
        ArgumentNullException.ThrowIfNull(scoopPathResolver);
        ArgumentNullException.ThrowIfNull(scoopScanner);
        ArgumentNullException.ThrowIfNull(scoopCommandExecutor);
        ArgumentNullException.ThrowIfNull(processRunner);
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentSubKey);

        _scoopPathResolver = scoopPathResolver;
        _scoopScanner = scoopScanner;
        _scoopCommandExecutor = scoopCommandExecutor;
        _processRunner = processRunner;
        _settingsStore = settingsStore;
        _changeJournal = changeJournal;
        _auditLogWriter = auditLogWriter;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _environmentReader = environmentReader ?? Environment.GetEnvironmentVariable;
        _localAppDataDirectory = localAppDataDirectory;
        _environmentSubKey = environmentSubKey.Replace('/', '\\').Trim('\\');
        _broadcastEnvironmentChange = broadcastEnvironmentChange;
        _isDefaultTerminalProbe = isDefaultTerminalProbe;
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<TerminalInfraSnapshot>> InspectAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var settings = await TryLoadSettingsReadOnlyAsync(cancellationToken).ConfigureAwait(false);
        ScoopRootResolution? scoopRoots = null;
        if (_scoopPathResolver.Resolve(settings).TryGetSuccess(out var resolvedRoots))
        {
            scoopRoots = resolvedRoots;
        }

        var wtRule = new WindowsTerminalRule(_environmentReader, _localAppDataDirectory, _isDefaultTerminalProbe);
        var wtPath = wtRule.ResolveWindowsTerminalExecutable();
        var isDefaultTerminal = wtPath is not null && (_isDefaultTerminalProbe?.Invoke() ?? ReadDefaultTerminalState());

        var pwshPath = ResolvePwshExecutable();
        string? pwshVersion = null;
        var isPwshScoopManaged = false;
        if (pwshPath is not null)
        {
            pwshVersion = await ProbePwshVersionAsync(pwshPath, cancellationToken).ConfigureAwait(false);
            if (scoopRoots is not null)
            {
                isPwshScoopManaged = IsPathUnderScoopRoots(pwshPath, scoopRoots);
            }
        }

        var wingetPath = ResolveLocalExecutable("winget.exe", checkWindowsAppsFirst: true);
        var kitComponents = InspectKitComponents(scoopRoots);
        var envSettings = ReadPowerShellEnvironmentSettings();

        return WinRackResult.Ok(new TerminalInfraSnapshot(
            WindowsTerminalInstalled: wtPath is not null,
            WindowsTerminalPath: wtPath,
            IsDefaultTerminalConfigured: isDefaultTerminal,
            PowerShell7Installed: pwshPath is not null,
            PowerShell7Path: pwshPath,
            PowerShell7Version: pwshVersion,
            IsPowerShell7ScoopManaged: isPwshScoopManaged,
            WinGetAvailable: wingetPath is not null,
            WinGetPath: wingetPath,
            KitComponents: kitComponents,
            EnvironmentSettings: envSettings));
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<PowerShellEnvironmentSettings>> SetPowerShellEnvironmentSettingsAsync(
        PowerShellEnvironmentSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        cancellationToken.ThrowIfCancellationRequested();

        var scopeToken = HkcuRegistryLock.ResolveScopeToken(_environmentSubKey);
        var lockResult = await HkcuRegistryLock
            .TryAcquireAsync(scopeToken, TimeSpan.FromSeconds(10), cancellationToken)
            .ConfigureAwait(false);
        if (!lockResult.TryGetSuccess(out var hkcuLease))
        {
            lockResult.TryGetFailure(out var lockFailure);
            return WinRackResult.Fail<PowerShellEnvironmentSettings>(
                lockFailure.Code,
                lockFailure.Detail,
                lockFailure.Parameters);
        }

        var registryKeyDisplay = $@"HKCU\{_environmentSubKey}";
        await using (hkcuLease.ConfigureAwait(false))
        {
            try
            {
                var desiredTelemetry = settings.TelemetryOptOutEnabled ? "1" : null;
                var desiredUpdateCheck = settings.UpdateCheckLtsEnabled ? "LTS" : null;

                var existingTelemetry = ReadHkcuEnvironmentValue(TelemetryOptOutVariableName);
                var existingUpdateCheck = ReadHkcuEnvironmentValue(UpdateCheckVariableName);

                var entries = new List<ChangeSnapshotEntry>(2);
                if (!string.Equals(existingTelemetry.RawValue, desiredTelemetry, StringComparison.Ordinal))
                {
                    entries.Add(BuildRegistrySnapshotEntry(
                        registryKeyDisplay,
                        TelemetryOptOutVariableName,
                        existingTelemetry,
                        desiredTelemetry));
                }

                if (!string.Equals(existingUpdateCheck.RawValue, desiredUpdateCheck, StringComparison.Ordinal))
                {
                    entries.Add(BuildRegistrySnapshotEntry(
                        registryKeyDisplay,
                        UpdateCheckVariableName,
                        existingUpdateCheck,
                        desiredUpdateCheck));
                }

                if (entries.Count == 0)
                {
                    return WinRackResult.Ok(settings);
                }

                if (_changeJournal is not null)
                {
                    var snapResult = await _changeJournal.RecordSnapshotAsync(
                        ChangeTrigger.TerminalConfig,
                        "Update PowerShell user environment settings",
                        entries,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    if (snapResult.TryGetFailure(out var snapFailure))
                    {
                        return WinRackResult.Fail<PowerShellEnvironmentSettings>(
                            snapFailure.Code,
                            snapFailure.Detail,
                            snapFailure.Parameters);
                    }
                }

                using var key = Registry.CurrentUser.CreateSubKey(_environmentSubKey, writable: true);
                if (key is null)
                {
                    return WinRackResult.Fail<PowerShellEnvironmentSettings>(
                        WinRackErrorCode.GeneralError,
                        $"Unable to open registry key '{registryKeyDisplay}' for writing.");
                }

                ApplyHkcuStringValue(key, TelemetryOptOutVariableName, desiredTelemetry);
                ApplyHkcuStringValue(key, UpdateCheckVariableName, desiredUpdateCheck);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                return WinRackResult.Fail<PowerShellEnvironmentSettings>(WinRackErrorCode.GeneralError, ex.Message);
            }
        }

        if (_broadcastEnvironmentChange &&
            string.Equals(_environmentSubKey, DefaultEnvironmentSubKey, StringComparison.OrdinalIgnoreCase))
        {
            _ = Win32EnvironmentInterop.BroadcastEnvironmentChange();
        }

        await WriteAuditBestEffortAsync(
            "terminal.env.update",
            $"telemetryOptOut={settings.TelemetryOptOutEnabled};updateCheckLts={settings.UpdateCheckLtsEnabled}",
            AuditOutcome.Success,
            WinRackErrorCode.None).ConfigureAwait(false);

        return WinRackResult.Ok(settings);
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<ProcessExecutionResult>> BootstrapWithWinGetAsync(
        TerminalWinGetBootstrapTarget target,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var allowlistedPackageId = ResolveAllowlistedWinGetPackageId(target);
        if (allowlistedPackageId is null)
        {
            return WinRackResult.Fail<ProcessExecutionResult>(
                WinRackErrorCode.ValidationFailed,
                $"Unsupported WinGet bootstrap target '{target}'. Only Microsoft.WindowsTerminal and Microsoft.PowerShell are allowed.");
        }

        var wingetExe = ResolveLocalExecutable("winget.exe", checkWindowsAppsFirst: true);
        if (wingetExe is null)
        {
            return WinRackResult.Fail<ProcessExecutionResult>(
                WinRackErrorCode.ValidationFailed,
                "winget.exe was not found in WindowsApps or local PATH.");
        }

        var result = await _processRunner.RunAsync(
            new ProcessExecutionRequest
            {
                FilePath = wingetExe,
                Arguments =
                [
                    "install",
                    "--id",
                    allowlistedPackageId,
                    "--source",
                    "winget",
                    "--accept-package-agreements",
                    "--accept-source-agreements",
                ],
                UseFreshEnvironment = true,
                OnOutputLine = onOutputLine,
            },
            cancellationToken).ConfigureAwait(false);

        if (!result.TryGetSuccess(out var execution))
        {
            result.TryGetFailure(out var failure);
            await WriteAuditBestEffortAsync(
                "terminal.winget.bootstrap",
                allowlistedPackageId,
                AuditOutcome.Failed,
                failure.Code).ConfigureAwait(false);
            return result;
        }

        if (execution.ExitCode == 0)
        {
            await WriteAuditBestEffortAsync(
                "terminal.winget.bootstrap",
                allowlistedPackageId,
                AuditOutcome.Success,
                WinRackErrorCode.None).ConfigureAwait(false);
            return result;
        }

        await WriteAuditBestEffortAsync(
            "terminal.winget.bootstrap",
            allowlistedPackageId,
            AuditOutcome.Failed,
            WinRackErrorCode.GeneralError).ConfigureAwait(false);

        return WinRackResult.Fail<ProcessExecutionResult>(
            WinRackErrorCode.GeneralError,
            $"winget install '{allowlistedPackageId}' exited with code {execution.ExitCode}.");
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult> InstallKitPackagesAsync(
        IReadOnlyList<string> packageNames,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(packageNames);
        cancellationToken.ThrowIfCancellationRequested();

        if (packageNames.Count == 0)
        {
            return WinRackResult.Ok();
        }

        var resolvedDescriptors = new List<KitComponentDescriptor>(packageNames.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawName in packageNames)
        {
            if (string.IsNullOrWhiteSpace(rawName) || !KitLookup.TryGetValue(rawName.Trim(), out var descriptor))
            {
                return WinRackResult.Fail(
                    WinRackErrorCode.ValidationFailed,
                    $"Package '{rawName}' is not part of WinRack's 5-item optional terminal kit.");
            }

            if (seen.Add(descriptor.PackageName))
            {
                resolvedDescriptors.Add(descriptor);
            }
        }

        var settings = await TryLoadSettingsReadOnlyAsync(cancellationToken).ConfigureAwait(false);
        var needsNerdFontsBucket = resolvedDescriptors.Any(static d =>
            string.Equals(d.Bucket, NerdFontsBucketName, StringComparison.OrdinalIgnoreCase));

        if (needsNerdFontsBucket)
        {
            var hasNerdFonts = false;
            if (_scoopPathResolver.Resolve(settings).TryGetSuccess(out var resolvedRoots))
            {
                var buckets = _scoopScanner.ScanBuckets(resolvedRoots);
                hasNerdFonts = buckets.Any(static b =>
                    string.Equals(b.Name, NerdFontsBucketName, StringComparison.OrdinalIgnoreCase));
            }

            if (!hasNerdFonts)
            {
                var bucketArgsRes = ScoopCommandBuilder.BuildBucketAddArgs(NerdFontsBucketName);
                if (!bucketArgsRes.TryGetSuccess(out var bucketArgs))
                {
                    bucketArgsRes.TryGetFailure(out var bucketArgFail);
                    return WinRackResult.Fail(bucketArgFail.Code, bucketArgFail.Detail, bucketArgFail.Parameters);
                }

                var bucketRun = await _scoopCommandExecutor.ExecuteAsync(
                    bucketArgs,
                    new ScoopCommandExecutionOptions
                    {
                        IsWriteOperation = true,
                        OnOutputLine = onOutputLine,
                        Settings = settings,
                    },
                    cancellationToken).ConfigureAwait(false);
                if (!bucketRun.TryGetSuccess(out var bucketExec))
                {
                    bucketRun.TryGetFailure(out var bucketFail);
                    return WinRackResult.Fail(bucketFail.Code, bucketFail.Detail, bucketFail.Parameters);
                }

                if (bucketExec.ExitCode != 0)
                {
                    return WinRackResult.Fail(
                        WinRackErrorCode.GeneralError,
                        $"Failed to add Scoop '{NerdFontsBucketName}' bucket (exit code {bucketExec.ExitCode}).");
                }
            }
        }

        foreach (var descriptor in resolvedDescriptors)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var spec = $"{descriptor.Bucket}/{descriptor.PackageName}";
            var installArgsRes = ScoopCommandBuilder.BuildInstallArgs(spec);
            if (!installArgsRes.TryGetSuccess(out var installArgs))
            {
                installArgsRes.TryGetFailure(out var argFail);
                return WinRackResult.Fail(argFail.Code, argFail.Detail, argFail.Parameters);
            }

            var execRes = await _scoopCommandExecutor.ExecuteAsync(
                installArgs,
                new ScoopCommandExecutionOptions
                {
                    IsWriteOperation = true,
                    OnOutputLine = onOutputLine,
                    Settings = settings,
                },
                cancellationToken).ConfigureAwait(false);
            if (!execRes.TryGetSuccess(out var exec))
            {
                execRes.TryGetFailure(out var execFail);
                return WinRackResult.Fail(execFail.Code, execFail.Detail, execFail.Parameters);
            }

            if (exec.ExitCode != 0)
            {
                return WinRackResult.Fail(
                    WinRackErrorCode.GeneralError,
                    $"Installing terminal kit package '{spec}' failed with exit code {exec.ExitCode}.");
            }
        }

        return WinRackResult.Ok();
    }

    /// <summary>
    /// Resolves a closed allowlisted WinGet package identifier for <paramref name="target"/>.
    /// </summary>
    /// <param name="target">Bootstrap target enum value.</param>
    /// <returns>Exact official WinGet ID, or <see langword="null"/> if outside the 2-ID allowlist.</returns>
    public static string? ResolveAllowlistedWinGetPackageId(TerminalWinGetBootstrapTarget target)
        => target switch
        {
            TerminalWinGetBootstrapTarget.WindowsTerminal => WindowsTerminalWinGetId,
            TerminalWinGetBootstrapTarget.PowerShell7 => PowerShellWinGetId,
            _ => null,
        };

    private List<TerminalKitComponentStatus> InspectKitComponents(ScoopRootResolution? scoopRoots)
    {
        var installedByName = new Dictionary<string, ScoopInstalledApp>(StringComparer.OrdinalIgnoreCase);
        if (scoopRoots is not null)
        {
            foreach (var app in _scoopScanner.ScanInstalledApps(scoopRoots))
            {
                installedByName.TryAdd(app.Name, app);
            }
        }

        var results = new List<TerminalKitComponentStatus>(KitCatalog.Length);
        foreach (var item in KitCatalog)
        {
            installedByName.TryGetValue(item.PackageName, out var scoopApp);
            var exePath = item.ExecutableFileName is not null
                ? ResolveLocalExecutable(item.ExecutableFileName, checkWindowsAppsFirst: false)
                : null;
            var isInstalled = scoopApp is not null || exePath is not null;

            results.Add(new TerminalKitComponentStatus(
                item.PackageName,
                item.Bucket,
                item.DisplayName,
                isInstalled,
                scoopApp?.Version,
                exePath));
        }

        return results;
    }

    private string? ResolvePwshExecutable()
    {
        var exe = ScoopCommandBuilder.ResolvePowerShellExecutable(_environmentReader);
        return exe is not null && string.Equals(Path.GetFileName(exe), "pwsh.exe", StringComparison.OrdinalIgnoreCase)
            ? exe
            : null;
    }

    private async ValueTask<string?> ProbePwshVersionAsync(string pwshPath, CancellationToken cancellationToken)
    {
        var runRes = await _processRunner.RunAsync(
            new ProcessExecutionRequest
            {
                FilePath = pwshPath,
                Arguments = ["--version"],
                Timeout = ProcessExecutionRequest.DefaultShortProbeTimeout,
                UseFreshEnvironment = true,
            },
            cancellationToken).ConfigureAwait(false);

        if (!runRes.TryGetSuccess(out var exec) || exec.ExitCode != 0)
        {
            return null;
        }

        var parsed = PowerShellVersionRule.TryParseVersion(exec.StandardOutput);
        return parsed?.ToString();
    }

    private string? ResolveLocalExecutable(string executableFileName, bool checkWindowsAppsFirst)
    {
        if (checkWindowsAppsFirst)
        {
            var localAppData = _localAppDataDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData) &&
                LocalPathGuard.TryNormalizeLocalPath(localAppData, out var safeLocalAppData))
            {
                var windowsAppsCandidate = Path.Combine(safeLocalAppData, "Microsoft", "WindowsApps", executableFileName);
                if (LocalPathGuard.IsSafeLocalPath(windowsAppsCandidate) && File.Exists(windowsAppsCandidate))
                {
                    return windowsAppsCandidate;
                }
            }
        }

        var pathValue = _environmentReader("PATH");
        if (string.IsNullOrWhiteSpace(pathValue))
        {
            return null;
        }

        foreach (var segment in pathValue.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!LocalPathGuard.TryNormalizeLocalPath(segment, out var safeDir))
            {
                continue;
            }

            var candidate = Path.Combine(safeDir, executableFileName);
            if (LocalPathGuard.IsSafeLocalPath(candidate) && File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private PowerShellEnvironmentSettings ReadPowerShellEnvironmentSettings()
    {
        var telemetry = ReadHkcuEnvironmentValue(TelemetryOptOutVariableName).RawValue;
        var updateCheck = ReadHkcuEnvironmentValue(UpdateCheckVariableName).RawValue;

        var telemetryEnabled = string.Equals(telemetry?.Trim(), "1", StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(telemetry?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
        var updateCheckLts = string.Equals(updateCheck?.Trim(), "LTS", StringComparison.OrdinalIgnoreCase);

        return new PowerShellEnvironmentSettings(telemetryEnabled, updateCheckLts);
    }

    private ExistingRegistryValue ReadHkcuEnvironmentValue(string valueName)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(_environmentSubKey, writable: false);
            if (key is null)
            {
                return new ExistingRegistryValue(false, null, RegistryValueKind.String);
            }

            var raw = key.GetValue(valueName, defaultValue: null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (raw is null)
            {
                return new ExistingRegistryValue(false, null, RegistryValueKind.String);
            }

            var kind = key.GetValueKind(valueName);
            return new ExistingRegistryValue(true, raw.ToString(), kind);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return new ExistingRegistryValue(false, null, RegistryValueKind.String);
        }
    }

    private static ChangeSnapshotEntry BuildRegistrySnapshotEntry(
        string registryKeyDisplay,
        string valueName,
        ExistingRegistryValue existing,
        string? desiredValue)
    {
        var previousHash = existing.Existed
            ? FileChangeJournal.ComputeRegistryValueHash(existing.Kind, existing.RawValue ?? string.Empty)
            : null;
        var postChangeHash = desiredValue is null
            ? string.Empty
            : FileChangeJournal.ComputeRegistryValueHash(RegistryValueKind.String, desiredValue);

        return new ChangeSnapshotEntry(
            SnapshotTargetKind.RegistryValue,
            TargetPath: null,
            RegistryKey: registryKeyDisplay,
            ValueName: valueName,
            ValueKind: existing.Existed ? existing.Kind.ToString() : null,
            ExistedBefore: existing.Existed,
            PreviousContent: existing.Existed ? existing.RawValue ?? string.Empty : null,
            PreviousHash: previousHash,
            PostChangeHash: postChangeHash);
    }

    private static void ApplyHkcuStringValue(RegistryKey key, string valueName, string? desiredValue)
    {
        if (desiredValue is null)
        {
            key.DeleteValue(valueName, throwOnMissingValue: false);
            return;
        }

        key.SetValue(valueName, desiredValue, RegistryValueKind.String);
    }

    private static bool ReadDefaultTerminalState()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Console\%%Startup", writable: false);
            if (key is null)
            {
                return false;
            }

            var consoleGuid = key.GetValue("DelegationConsole", defaultValue: null) as string;
            var terminalGuid = key.GetValue("DelegationTerminal", defaultValue: null) as string;
            return WindowsTerminalRule.IsModernDefaultTerminalGuid(consoleGuid) &&
                   WindowsTerminalRule.IsModernDefaultTerminalGuid(terminalGuid);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    private static bool IsPathUnderScoopRoots(string exePath, ScoopRootResolution roots)
    {
        if (!LocalPathGuard.TryNormalizeLocalPath(exePath, out var normalizedExe))
        {
            return false;
        }

        return IsUnderRoot(normalizedExe, roots.UserRoot) || IsUnderRoot(normalizedExe, roots.GlobalRoot);
    }

    private static bool IsUnderRoot(string normalizedFilePath, string? rawRoot)
    {
        if (string.IsNullOrWhiteSpace(rawRoot) || !LocalPathGuard.TryNormalizeLocalPath(rawRoot, out var safeRoot))
        {
            return false;
        }

        var prefix = safeRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return normalizedFilePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private async ValueTask<WinRackSettings?> TryLoadSettingsReadOnlyAsync(CancellationToken cancellationToken)
    {
        if (_settingsStore is null)
        {
            return null;
        }

        var loaded = await _settingsStore.LoadReadOnlyNoRepairAsync(cancellationToken).ConfigureAwait(false);
        return loaded.TryGetSuccess(out var state) ? state.Settings : null;
    }

    private async ValueTask WriteAuditBestEffortAsync(
        string operation,
        string target,
        AuditOutcome outcome,
        WinRackErrorCode errorCode)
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
                    operation,
                    SensitiveDataRedactor.Redact(target),
                    outcome,
                    errorCode,
                    Detail: null),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Best-effort audit logging must not abort completed terminal operations.
        }
    }

    private static FrozenDictionary<string, KitComponentDescriptor> BuildKitLookup()
    {
        var map = new Dictionary<string, KitComponentDescriptor>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in KitCatalog)
        {
            map[item.PackageName] = item;
            map[$"{item.Bucket}/{item.PackageName}"] = item;
        }

        var fontDescriptor = KitCatalog[^1];
        map["jetbrains-mono-nerd-font"] = fontDescriptor;
        map["nerd-fonts/jetbrains-mono-nerd-font"] = fontDescriptor;
        return map.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    private sealed record KitComponentDescriptor(
        string PackageName,
        string Bucket,
        string DisplayName,
        string? ExecutableFileName);

    private readonly record struct ExistingRegistryValue(
        bool Existed,
        string? RawValue,
        RegistryValueKind Kind);
}
