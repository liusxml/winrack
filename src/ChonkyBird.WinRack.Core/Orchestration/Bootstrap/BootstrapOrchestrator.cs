using System.Collections.Frozen;
using System.Net;
using System.Net.Http;
using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Launcher.Registry;
using ChonkyBird.WinRack.Core.Orchestration.Diagnostics;
using ChonkyBird.WinRack.Core.Orchestration.Proxy;
using ChonkyBird.WinRack.Core.Orchestration.Terminal;
using ChonkyBird.WinRack.Core.Scoop.Checkup;
using ChonkyBird.WinRack.Core.Scoop.Checkup.Rules;
using ChonkyBird.WinRack.Core.Scoop.Execution;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Core.Scoop.Paths;
using ChonkyBird.WinRack.Core.Vfox.Config;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Core.Vfox.Paths;

namespace ChonkyBird.WinRack.Core.Orchestration.Bootstrap;

/// <summary>
/// Identifies the four sequential phases of WinRack cold-start onboarding orchestration.
/// </summary>
public enum BootstrapStepKind
{
    /// <summary>
    /// Step 1: Optional transient proxy validation and secure environment propagation.
    /// </summary>
    ProxySetup = 0,

    /// <summary>
    /// Step 2: Automated Scoop detection and single-invocation <c>get.scoop.sh</c> installation.
    /// </summary>
    InstallScoop = 1,

    /// <summary>
    /// Step 3: Elevated Windows prerequisites (<c>LongPaths</c> / <c>DeveloperMode</c>) and <c>vfox &gt;= 1.1.0</c> readiness.
    /// </summary>
    PrerequisitesAndVfox = 2,

    /// <summary>
    /// Step 4: Application of selected Scoop optimization baselines and onboarding completion persistence.
    /// </summary>
    ApplyBaselines = 3,
}

/// <summary>
/// Execution status reported for an individual <see cref="BootstrapStepKind"/>.
/// </summary>
public enum BootstrapStepStatus
{
    /// <summary>
    /// Step completed without degradation.
    /// </summary>
    Succeeded = 0,

    /// <summary>
    /// Step was already satisfied or skipped by user selection.
    /// </summary>
    Skipped = 1,

    /// <summary>
    /// Step completed with non-fatal degradations (for example UAC declined or <c>vfox &lt; 1.1.0</c>).
    /// </summary>
    Degraded = 2,

    /// <summary>
    /// Blocking step failed and halted downstream onboarding completion.
    /// </summary>
    Failed = 3,
}

/// <summary>
/// Live progress update emitted as <see cref="IBootstrapOrchestrator"/> advances across steps.
/// </summary>
/// <param name="Step">Active bootstrap step.</param>
/// <param name="Message">Sanitized status message.</param>
public sealed record BootstrapStepProgress(BootstrapStepKind Step, string Message);

/// <summary>
/// Non-fatal degradation warning surfaced during cold-start onboarding.
/// </summary>
/// <param name="Step">Bootstrap step that emitted the warning.</param>
/// <param name="ErrorCode">Canonical WinRack error code classifying the warning.</param>
/// <param name="Message">Sanitized human-readable warning detail.</param>
/// <param name="RemediationHint">Optional manual recovery command or hint.</param>
public sealed record BootstrapWarning(
    BootstrapStepKind Step,
    WinRackErrorCode ErrorCode,
    string Message,
    string? RemediationHint = null);

/// <summary>
/// Summary outcome for one step of <see cref="BootstrapReport"/>.
/// </summary>
/// <param name="Step">Executed bootstrap step.</param>
/// <param name="Status">Result status.</param>
/// <param name="Summary">Sanitized step summary.</param>
/// <param name="ErrorCode">Associated error code if degraded or failed.</param>
public sealed record BootstrapStepResult(
    BootstrapStepKind Step,
    BootstrapStepStatus Status,
    string Summary,
    WinRackErrorCode ErrorCode = WinRackErrorCode.None);

/// <summary>
/// User-selectable configuration options controlling <see cref="IBootstrapOrchestrator.ExecuteAsync"/>.
/// </summary>
public sealed record BootstrapOptions
{
    /// <summary>
    /// Gets an optional transient HTTP/HTTPS/SOCKS proxy URI passed solely via process environment variables
    /// (<c>HTTP_PROXY</c> / <c>HTTPS_PROXY</c>) during bootstrap downloads without appearing in CLI args or logs.
    /// </summary>
    public string? TransientProxyUrl { get; init; }

    /// <summary>
    /// Gets a value indicating whether missing Scoop should be installed automatically via <c>get.scoop.sh</c>.
    /// </summary>
    public bool InstallScoopIfMissing { get; init; } = true;

    /// <summary>
    /// Gets a value indicating whether <c>baseline.long-paths</c> should be enabled via UAC during Step 3.
    /// </summary>
    public bool EnableLongPaths { get; init; } = true;

    /// <summary>
    /// Gets a value indicating whether <c>baseline.developer-mode</c> should be enabled via UAC during Step 3.
    /// </summary>
    public bool EnableDeveloperMode { get; init; } = true;

    /// <summary>
    /// Gets a value indicating whether missing <c>vfox</c> should be installed idempotently via Scoop.
    /// </summary>
    public bool InstallVfoxIfMissing { get; init; } = true;

    /// <summary>
    /// Gets a value indicating whether an outdated Scoop-managed <c>vfox (&lt; 1.1.0)</c> should be upgraded automatically.
    /// </summary>
    public bool UpgradeOutdatedVfox { get; init; }

    /// <summary>
    /// Gets the baseline rule identifiers to apply in Step 4; when <see langword="null"/>, applies
    /// <c>baseline.aria2</c>, <c>baseline.extract-tools</c>, and <c>baseline.extras-bucket</c>.
    /// </summary>
    public IReadOnlyList<string>? SelectedBaselineRuleIds { get; init; }

    /// <summary>
    /// Gets a value indicating whether Step 3 installs <c>main/git</c> via Scoop when <c>git</c> is missing.
    /// Defaults to <see langword="true"/>.
    /// </summary>
    public bool InstallGitIfMissing { get; init; } = true;

    /// <summary>
    /// Gets an optional custom Scoop user directory passed discretely via <c>-ScoopDir</c> to <c>get.scoop.sh</c>.
    /// Empty or <see langword="null"/> uses the official Scoop default (<c>%USERPROFILE%\scoop</c>).
    /// </summary>
    public string? CustomScoopDir { get; init; }

    /// <summary>
    /// Gets an optional custom Scoop global directory passed discretely via <c>-ScoopGlobalDir</c> to <c>get.scoop.sh</c>.
    /// Empty or <see langword="null"/> uses the official Scoop default (<c>C:\ProgramData\scoop</c>).
    /// </summary>
    public string? CustomScoopGlobalDir { get; init; }

    /// <summary>
    /// Gets an optional custom <c>vfox</c> SDK storage directory applied to <c>storage.sdkPath</c> after <c>vfox</c> is ready.
    /// Empty or <see langword="null"/> uses the official <c>vfox</c> default (<c>%USERPROFILE%\.vfox\sdks</c>).
    /// </summary>
    public string? CustomVfoxSdkPath { get; init; }

    /// <summary>
    /// Gets a value indicating whether <c>vfox</c> setup is enabled during onboarding.
    /// When <see langword="false"/>, <c>vfox</c> installation, upgrades, and configuration are skipped without warnings.
    /// </summary>
    public bool EnableVfox { get; init; } = true;

    /// <summary>
    /// Gets a value indicating whether <c>legacyVersionFile.enable</c> should be set to <c>false</c> when initializing <c>vfox</c>.
    /// </summary>
    public bool DisableVfoxLegacyVersionFile { get; init; } = true;

    /// <summary>
    /// Gets a value indicating whether <c>diagnostics.onUse</c> should be enabled when initializing <c>vfox</c>.
    /// </summary>
    public bool EnableVfoxDiagnosticsOnUse { get; init; } = true;

    /// <summary>
    /// Gets a value indicating whether WinRack's <c>run/</c> directory should be added to user <c>PATH</c> during Step 4.
    /// </summary>
    public bool RegisterRunPath { get; init; }

    /// <summary>
    /// Gets a value indicating whether the single-select classic Explorer context menu (<c>AddToWinRack</c>) should be registered.
    /// </summary>
    public bool RegisterClassicContextMenu { get; init; }

    /// <summary>
    /// Gets an optional explicit <c>WinRack.App.exe</c> path used when <see cref="RegisterClassicContextMenu"/> is <see langword="true"/>.
    /// </summary>
    public string? AppExecutablePath { get; init; }

    /// <summary>
    /// Gets an optional localized menu label used when registering the classic Explorer context menu.
    /// </summary>
    public string? ContextMenuLabel { get; init; }

    /// <summary>
    /// Gets optional Scoop package identifiers selected from WinRack's 5-item terminal productivity kit.
    /// </summary>
    public IReadOnlyList<string>? OptionalTerminalKitPackages { get; init; }

    /// <summary>
    /// Gets a value indicating whether a non-empty <see cref="TransientProxyUrl"/> should also be saved via DPAPI
    /// as WinRack's unified proxy and synchronized to Scoop and <c>vfox</c>.
    /// </summary>
    public bool SaveProxyAsUnified { get; init; }

    /// <summary>
    /// Gets a value indicating whether WinRack should write its fenced managed block to PowerShell <c>$PROFILE</c>
    /// (with non-admin <c>CurrentUser</c> <c>RemoteSigned</c>) for enabled components when running in GUI mode.
    /// </summary>
    public bool AutoWriteManagedProfile { get; init; }

    /// <summary>
    /// Gets an optional override controlling whether <c>vfox activate pwsh</c> is included in the managed
    /// PowerShell <c>$PROFILE</c> block when <see cref="EnableVfox"/> is enabled and <c>vfox</c> is ready.
    /// When <see langword="null"/>, inherits <see cref="AutoWriteManagedProfile"/>.
    /// </summary>
    public bool? AutoWriteVfoxProfile { get; init; }

    /// <summary>
    /// Gets an optional override controlling whether terminal-domain components (<c>PSReadLine</c>, plus any
    /// installed <c>starship</c> or <c>zoxide</c>) are included in the managed PowerShell <c>$PROFILE</c> block.
    /// When <see langword="null"/>, inherits <see cref="AutoWriteManagedProfile"/> when at least one hookable
    /// component is ready.
    /// </summary>
    public bool? AutoWriteTerminalProfile { get; init; }

    /// <summary>
    /// Gets a value indicating whether <c>hasCompletedOnboarding = true</c> is persisted after Step 4 completes.
    /// </summary>
    public bool MarkOnboardingCompleted { get; init; } = true;

    /// <summary>
    /// Gets an optional live step progress callback.
    /// </summary>
    public Action<BootstrapStepProgress>? OnProgress { get; init; }

    /// <summary>
    /// Gets an optional streaming process output callback.
    /// </summary>
    public Action<ProcessOutputLine>? OnOutputLine { get; init; }
}

/// <summary>
/// Optional cross-domain collaborators and offline test seams injected into <see cref="BootstrapOrchestrator"/>.
/// </summary>
/// <param name="VfoxConfigStore">Optional <c>vfox</c> configuration store for initial <c>config.yaml</c> setup.</param>
/// <param name="UnifiedProxyService">Optional DPAPI-backed unified proxy service for persistent Scoop + <c>vfox</c> sync.</param>
/// <param name="UserPathRegistrar">Optional user <c>PATH</c> registrar for WinRack's <c>run/</c> directory.</param>
/// <param name="ContextMenuRegistrar">Optional single-select classic Explorer context menu registrar.</param>
/// <param name="TerminalInfraInspector">Optional GUI-only terminal infrastructure inspector installing the 5-item kit.</param>
/// <param name="ManagedProfileWriter">Optional GUI-only PowerShell <c>$PROFILE</c> fenced-block writer.</param>
/// <param name="ScoopScriptDownloader">Optional override downloading the Scoop install script to a local temp <c>.ps1</c> path.</param>
/// <param name="DriveInspector">Optional volume probe returning <c>(IsFixed, DriveFormat)</c> for a drive root.</param>
/// <param name="TempDirectoryOverride">Optional controlled temp directory override for storing the ephemeral Scoop install script.</param>
public sealed record BootstrapOrchestratorDependencies(
    VfoxConfigStore? VfoxConfigStore = null,
    IUnifiedProxyService? UnifiedProxyService = null,
    IUserPathRegistrar? UserPathRegistrar = null,
    IContextMenuRegistrar? ContextMenuRegistrar = null,
    ITerminalInfraInspector? TerminalInfraInspector = null,
    IManagedProfileWriter? ManagedProfileWriter = null,
    Func<string, IReadOnlyDictionary<string, string?>?, CancellationToken, ValueTask<WinRackResult>>? ScoopScriptDownloader = null,
    Func<string, (bool IsFixed, string? DriveFormat)>? DriveInspector = null,
    string? TempDirectoryOverride = null);

/// <summary>
/// Per-field validation outcomes for custom onboarding directories.
/// </summary>
/// <param name="ScoopDirError">Validation failure message for <c>CustomScoopDir</c>, if any.</param>
/// <param name="ScoopGlobalDirError">Validation failure message for <c>CustomScoopGlobalDir</c>, if any.</param>
/// <param name="VfoxSdkPathError">Validation failure message for <c>CustomVfoxSdkPath</c>, if any.</param>
/// <param name="NormalizedScoopDir">Validated normalized Scoop user directory, if supplied.</param>
/// <param name="NormalizedScoopGlobalDir">Validated normalized Scoop global directory, if supplied.</param>
/// <param name="NormalizedVfoxSdkPath">Validated normalized <c>vfox</c> SDK directory, if supplied.</param>
public sealed record BootstrapDirectoryValidationResult(
    string? ScoopDirError,
    string? ScoopGlobalDirError,
    string? VfoxSdkPathError,
    string? NormalizedScoopDir,
    string? NormalizedScoopGlobalDir,
    string? NormalizedVfoxSdkPath)
{
    /// <summary>
    /// Gets a value indicating whether all supplied custom onboarding directories are valid.
    /// </summary>
    public bool IsValid =>
        string.IsNullOrEmpty(ScoopDirError) &&
        string.IsNullOrEmpty(ScoopGlobalDirError) &&
        string.IsNullOrEmpty(VfoxSdkPathError);

    /// <summary>
    /// Gets the first non-empty validation error message, if any.
    /// </summary>
    public string? FirstError => ScoopDirError ?? ScoopGlobalDirError ?? VfoxSdkPathError;
}

/// <summary>
/// Consolidated outcome returned by <see cref="IBootstrapOrchestrator.ExecuteAsync"/>.
/// </summary>
/// <param name="Succeeded"><see langword="true"/> when onboarding completed (possibly with graceful degradations).</param>
/// <param name="CompletedWithDegradations"><see langword="true"/> when one or more non-fatal warnings occurred.</param>
/// <param name="ScoopReady"><see langword="true"/> when Scoop user root exists after bootstrap.</param>
/// <param name="VfoxReady"><see langword="true"/> when <c>vfox &gt;= 1.1.0</c> is present after bootstrap.</param>
/// <param name="VfoxDegraded"><see langword="true"/> when <c>vfox</c> is absent or below <c>v1.1.0</c>.</param>
/// <param name="UacDenied"><see langword="true"/> when the user declined or cancelled a UAC elevation prompt.</param>
/// <param name="Steps">Ordered step execution outcomes.</param>
/// <param name="Warnings">All non-fatal warnings and remediation guidance collected during bootstrap.</param>
/// <param name="ManagedProfileWritten"><see langword="true"/> when WinRack wrote its fenced managed block to PowerShell <c>$PROFILE</c>.</param>
/// <param name="UnifiedProxySynced"><see langword="true"/> when unified proxy persistence and sync succeeded.</param>
public sealed record BootstrapReport(
    bool Succeeded,
    bool CompletedWithDegradations,
    bool ScoopReady,
    bool VfoxReady,
    bool VfoxDegraded,
    bool UacDenied,
    IReadOnlyList<BootstrapStepResult> Steps,
    IReadOnlyList<BootstrapWarning> Warnings,
    bool ManagedProfileWritten = false,
    bool UnifiedProxySynced = false);

/// <summary>
/// Orchestrates WinRack's 4-step cold-start onboarding pipeline cleanly and idempotently with graceful degradation
/// on UAC decline (<see cref="WinRackErrorCode.ElevationDenied"/>) and legacy <c>vfox</c> versions.
/// </summary>
public interface IBootstrapOrchestrator
{
    /// <summary>
    /// Executes the 4-step cold-start bootstrap flow according to <paramref name="options"/>.
    /// </summary>
    /// <param name="options">Optional bootstrap customization and progress callbacks.</param>
    /// <param name="cancellationToken">Caller cancellation token.</param>
    /// <returns>Detailed step and warning report or structured failure.</returns>
    ValueTask<WinRackResult<BootstrapReport>> ExecuteAsync(
        BootstrapOptions? options = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Default implementation of <see cref="IBootstrapOrchestrator"/>.
/// </summary>
public sealed class BootstrapOrchestrator : IBootstrapOrchestrator
{
    /// <summary>
    /// Default timeout applied to each <c>get.scoop.sh</c> bootstrap invocation attempt (30 seconds).
    /// </summary>
    public static readonly TimeSpan DefaultScoopInstallAttemptTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Default maximum number of <c>get.scoop.sh</c> bootstrap attempts on timeout or transient error.
    /// </summary>
    public const int DefaultMaxScoopInstallAttempts = 3;

    /// <summary>
    /// Official Scoop installation script endpoint downloaded to a controlled ephemeral <c>.ps1</c> file.
    /// </summary>
    public static readonly Uri OfficialScoopInstallerUri = new("https://get.scoop.sh");

    /// <summary>
    /// Official <c>versionfox</c> fallback Scoop bucket repository URI surfaced when <c>main/vfox</c> is unavailable.
    /// </summary>
    public static readonly Uri VersionFoxFallbackBucketUri = new("https://github.com/version-fox/scoop-bucket.git");

    private const int MaxScoopInstallerScriptBytes = 512 * 1024;

    private static readonly string[] DefaultBaselineRuleIds =
    [
        BaselineAria2Rule.CanonicalRuleId,
        BaselineExtractToolsRule.CanonicalRuleId,
        BaselineExtrasBucketRule.CanonicalRuleId,
    ];

    private static readonly FrozenSet<string> SupportedProxySchemes = FrozenSet.ToFrozenSet(
        ["http", "https", "socks4", "socks4a", "socks5", "socks5h"],
        StringComparer.OrdinalIgnoreCase);

    private readonly IScoopPathResolver _scoopPathResolver;
    private readonly IScoopCommandExecutor _scoopCommandExecutor;
    private readonly ICheckupEngine _checkupEngine;
    private readonly IVfoxPathResolver _vfoxPathResolver;
    private readonly IProcessRunner _processRunner;
    private readonly WinRackSettingsStore _settingsStore;
    private readonly TimeProvider _timeProvider;
    private readonly Func<string?> _powerShellResolver;
    private readonly TimeSpan _scoopInstallAttemptTimeout;
    private readonly int _maxScoopInstallAttempts;
    private readonly TimeSpan _retryDelay;
    private readonly ICrossProcessLockManager? _lockManager;
    private readonly Func<string, string?> _environmentReader;
    private readonly VfoxConfigStore? _vfoxConfigStore;
    private readonly IUnifiedProxyService? _unifiedProxyService;
    private readonly IUserPathRegistrar? _userPathRegistrar;
    private readonly IContextMenuRegistrar? _contextMenuRegistrar;
    private readonly ITerminalInfraInspector? _terminalInfraInspector;
    private readonly IManagedProfileWriter? _managedProfileWriter;
    private readonly Func<string, IReadOnlyDictionary<string, string?>?, CancellationToken, ValueTask<WinRackResult>> _scoopScriptDownloader;
    private readonly Func<string, (bool IsFixed, string? DriveFormat)> _driveInspector;
    private readonly string _tempDirectory;

    /// <summary>
    /// Initializes a new instance of <see cref="BootstrapOrchestrator"/>.
    /// </summary>
    /// <param name="scoopPathResolver">Scoop user/global root resolver.</param>
    /// <param name="scoopCommandExecutor">Scoop command executor.</param>
    /// <param name="checkupEngine">Checkup engine applying prerequisite UAC and baseline fixes.</param>
    /// <param name="vfoxPathResolver"><c>vfox</c> path and version resolver.</param>
    /// <param name="processRunner">Supervised child process runner executing <c>get.scoop.sh</c>.</param>
    /// <param name="settingsStore">Settings store persisting onboarding completion cleanly under lock.</param>
    /// <param name="timeProvider">Optional injectable clock; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="powerShellResolver">Optional PowerShell executable resolver seam for testing.</param>
    /// <param name="scoopInstallAttemptTimeout">Optional per-attempt <c>get.scoop.sh</c> timeout; defaults to 30 seconds.</param>
    /// <param name="maxScoopInstallAttempts">Optional attempt cap for <c>get.scoop.sh</c>; defaults to 3.</param>
    /// <param name="retryDelay">Optional delay between failed Scoop bootstrap attempts; defaults to 1 second.</param>
    /// <param name="lockManager">Optional cross-process lock manager guarding Scoop installation mutations.</param>
    /// <param name="environmentReader">Optional environment variable reader seam for testing PATH probing.</param>
    /// <param name="dependencies">Optional extended onboarding collaborators and offline test seams.</param>
    public BootstrapOrchestrator(
        IScoopPathResolver scoopPathResolver,
        IScoopCommandExecutor scoopCommandExecutor,
        ICheckupEngine checkupEngine,
        IVfoxPathResolver vfoxPathResolver,
        IProcessRunner processRunner,
        WinRackSettingsStore settingsStore,
        TimeProvider? timeProvider = null,
        Func<string?>? powerShellResolver = null,
        TimeSpan? scoopInstallAttemptTimeout = null,
        int maxScoopInstallAttempts = DefaultMaxScoopInstallAttempts,
        TimeSpan? retryDelay = null,
        ICrossProcessLockManager? lockManager = null,
        Func<string, string?>? environmentReader = null,
        BootstrapOrchestratorDependencies? dependencies = null)
    {
        ArgumentNullException.ThrowIfNull(scoopPathResolver);
        ArgumentNullException.ThrowIfNull(scoopCommandExecutor);
        ArgumentNullException.ThrowIfNull(checkupEngine);
        ArgumentNullException.ThrowIfNull(vfoxPathResolver);
        ArgumentNullException.ThrowIfNull(processRunner);
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxScoopInstallAttempts);

        _scoopPathResolver = scoopPathResolver;
        _scoopCommandExecutor = scoopCommandExecutor;
        _checkupEngine = checkupEngine;
        _vfoxPathResolver = vfoxPathResolver;
        _processRunner = processRunner;
        _settingsStore = settingsStore;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _powerShellResolver = powerShellResolver ?? (() => ScoopCommandBuilder.ResolvePowerShellExecutable());
        _scoopInstallAttemptTimeout = scoopInstallAttemptTimeout ?? DefaultScoopInstallAttemptTimeout;
        _maxScoopInstallAttempts = maxScoopInstallAttempts;
        _retryDelay = retryDelay ?? TimeSpan.FromSeconds(1);
        _lockManager = lockManager;
        _environmentReader = environmentReader ?? Environment.GetEnvironmentVariable;

        _vfoxConfigStore = dependencies?.VfoxConfigStore;
        _unifiedProxyService = dependencies?.UnifiedProxyService;
        _userPathRegistrar = dependencies?.UserPathRegistrar;
        _contextMenuRegistrar = dependencies?.ContextMenuRegistrar;
        _terminalInfraInspector = dependencies?.TerminalInfraInspector;
        _managedProfileWriter = dependencies?.ManagedProfileWriter;
        _scoopScriptDownloader = dependencies?.ScoopScriptDownloader ?? DownloadScoopInstallerScriptAsync;
        _driveInspector = dependencies?.DriveInspector ?? InspectLocalDrive;
        _tempDirectory = string.IsNullOrWhiteSpace(dependencies?.TempDirectoryOverride)
            ? Path.GetTempPath()
            : dependencies.TempDirectoryOverride;
    }

    /// <summary>
    /// Validates optional custom Scoop user, Scoop global, and <c>vfox</c> SDK directories against local-drive,
    /// NTFS filesystem, and non-nesting constraints.
    /// </summary>
    /// <param name="customScoopDir">Optional custom Scoop user directory.</param>
    /// <param name="customScoopGlobalDir">Optional custom Scoop global directory.</param>
    /// <param name="customVfoxSdkPath">Optional custom <c>vfox</c> SDK directory.</param>
    /// <param name="enableVfox">Whether <c>vfox</c> initialization is enabled.</param>
    /// <param name="driveInspector">Optional drive format inspector seam for deterministic testing.</param>
    /// <returns>Per-field validation outcomes and normalized paths.</returns>
    public static BootstrapDirectoryValidationResult ValidateDirectorySelections(
        string? customScoopDir,
        string? customScoopGlobalDir,
        string? customVfoxSdkPath,
        bool enableVfox = true,
        Func<string, (bool IsFixed, string? DriveFormat)>? driveInspector = null)
    {
        var inspectDrive = driveInspector ?? InspectLocalDrive;

        var scoopDirError = ValidateLocalNtfsDirectory(customScoopDir, "Scoop directory", inspectDrive, out var normalizedScoopDir);
        var scoopGlobalDirError = ValidateLocalNtfsDirectory(customScoopGlobalDir, "Scoop global directory", inspectDrive, out var normalizedScoopGlobalDir);
        string? vfoxSdkPathError = null;
        string? normalizedVfoxSdkPath = null;

        if (enableVfox)
        {
            vfoxSdkPathError = ValidateLocalNtfsDirectory(customVfoxSdkPath, "vfox SDK directory", inspectDrive, out normalizedVfoxSdkPath);
        }

        if (scoopDirError is null &&
            scoopGlobalDirError is null &&
            normalizedScoopDir is not null &&
            normalizedScoopGlobalDir is not null &&
            ArePathsNestedOrEqual(normalizedScoopDir, normalizedScoopGlobalDir))
        {
            scoopGlobalDirError = "Scoop global directory must not equal or nest inside the Scoop user directory.";
        }

        if (enableVfox &&
            vfoxSdkPathError is null &&
            normalizedVfoxSdkPath is not null)
        {
            if (normalizedScoopDir is not null && ArePathsNestedOrEqual(normalizedScoopDir, normalizedVfoxSdkPath))
            {
                vfoxSdkPathError = "vfox SDK directory must not equal or nest inside the Scoop user directory.";
            }
            else if (normalizedScoopGlobalDir is not null && ArePathsNestedOrEqual(normalizedScoopGlobalDir, normalizedVfoxSdkPath))
            {
                vfoxSdkPathError = "vfox SDK directory must not equal or nest inside the Scoop global directory.";
            }
        }

        return new BootstrapDirectoryValidationResult(
            scoopDirError,
            scoopGlobalDirError,
            vfoxSdkPathError,
            normalizedScoopDir,
            normalizedScoopGlobalDir,
            normalizedVfoxSdkPath);
    }

    /// <summary>
    /// Determines whether two normalized local paths refer to the same directory or one is nested inside the other.
    /// </summary>
    /// <param name="firstPath">First normalized local directory path.</param>
    /// <param name="secondPath">Second normalized local directory path.</param>
    /// <returns><see langword="true"/> when equal or nested; otherwise <see langword="false"/>.</returns>
    public static bool ArePathsNestedOrEqual(string firstPath, string secondPath)
    {
        if (string.IsNullOrWhiteSpace(firstPath) || string.IsNullOrWhiteSpace(secondPath))
        {
            return false;
        }

        var a = EnsureTrailingSeparator(Path.GetFullPath(firstPath));
        var b = EnsureTrailingSeparator(Path.GetFullPath(secondPath));
        return a.StartsWith(b, StringComparison.OrdinalIgnoreCase) ||
               b.StartsWith(a, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Probes whether the drive hosting <paramref name="directoryPath"/> is a fixed local NTFS volume.
    /// </summary>
    /// <param name="directoryPath">Drive root or full local path.</param>
    /// <returns><see langword="true"/> when the volume is fixed and formatted as NTFS; otherwise <see langword="false"/>.</returns>
    public static bool IsFixedNtfsDrive(string directoryPath)
    {
        var (isFixed, format) = InspectLocalDrive(directoryPath);
        return isFixed && string.Equals(format, "NTFS", StringComparison.OrdinalIgnoreCase);
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<BootstrapReport>> ExecuteAsync(
        BootstrapOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return WinRackResult.Fail<BootstrapReport>(
                WinRackErrorCode.Cancelled,
                "Cold-start onboarding was cancelled.");
        }

        var effectiveOptions = options ?? new BootstrapOptions();
        var steps = new List<BootstrapStepResult>(4);
        var warnings = new List<BootstrapWarning>();

        // Step 1: Proxy and custom directory validation before mutating disk or invoking installers.
        if (!TryBuildProxyEnvironment(effectiveOptions.TransientProxyUrl, out var proxyEnv, out var safeProxyDisplay, out var proxyError))
        {
            return WinRackResult.Fail<BootstrapReport>(WinRackErrorCode.ValidationFailed, proxyError);
        }

        var dirValidation = ValidateDirectorySelections(
            effectiveOptions.CustomScoopDir,
            effectiveOptions.CustomScoopGlobalDir,
            effectiveOptions.CustomVfoxSdkPath,
            effectiveOptions.EnableVfox,
            _driveInspector);
        if (!dirValidation.IsValid)
        {
            return WinRackResult.Fail<BootstrapReport>(
                WinRackErrorCode.ValidationFailed,
                dirValidation.FirstError ?? "Invalid onboarding directory configuration.");
        }

        var proxyStep = proxyEnv is null
            ? new BootstrapStepResult(BootstrapStepKind.ProxySetup, BootstrapStepStatus.Skipped, "No transient bootstrap proxy configured.")
            : new BootstrapStepResult(BootstrapStepKind.ProxySetup, BootstrapStepStatus.Succeeded, $"Configured transient environment proxy ({safeProxyDisplay}).");
        steps.Add(proxyStep);
        ReportProgress(effectiveOptions.OnProgress, BootstrapStepKind.ProxySetup, proxyStep.Summary);

        var settingsLoadResult = await LoadCurrentSettingsAsync(cancellationToken).ConfigureAwait(false);
        if (!settingsLoadResult.TryGetSuccess(out var currentSettings))
        {
            settingsLoadResult.TryGetFailure(out var settingsFailure);
            return WinRackResult.Fail<BootstrapReport>(
                settingsFailure.Code,
                settingsFailure.Detail,
                settingsFailure.Parameters);
        }

        // Step 2: Automated Scoop probe / controlled ephemeral script installation.
        var (scoopStep, scoopReady, effectiveSettings, cancelledByCaller) = await ExecuteScoopInstallStepAsync(
            effectiveOptions,
            currentSettings,
            dirValidation,
            proxyEnv,
            warnings,
            cancellationToken).ConfigureAwait(false);
        if (cancelledByCaller)
        {
            return WinRackResult.Fail<BootstrapReport>(WinRackErrorCode.Cancelled, "Cold-start onboarding was cancelled.");
        }

        steps.Add(scoopStep);
        ReportProgress(effectiveOptions.OnProgress, BootstrapStepKind.InstallScoop, scoopStep.Summary);

        if (scoopStep.Status == BootstrapStepStatus.Failed)
        {
            return WinRackResult.Ok(new BootstrapReport(
                Succeeded: false,
                CompletedWithDegradations: warnings.Count > 0,
                ScoopReady: scoopReady,
                VfoxReady: false,
                VfoxDegraded: false,
                UacDenied: false,
                Steps: steps,
                Warnings: warnings));
        }

        // Step 3: Elevated Windows prerequisites (LongPaths / DeveloperMode) -> Git & optional vfox readiness + config.
        var step3 = await ExecutePrerequisitesAndVfoxStepAsync(
            effectiveOptions,
            effectiveSettings,
            dirValidation.NormalizedVfoxSdkPath,
            scoopReady,
            proxyEnv,
            warnings,
            cancellationToken).ConfigureAwait(false);
        if (step3.Cancelled)
        {
            return WinRackResult.Fail<BootstrapReport>(WinRackErrorCode.Cancelled, "Cold-start onboarding was cancelled.");
        }

        steps.Add(step3.Result);
        ReportProgress(effectiveOptions.OnProgress, BootstrapStepKind.PrerequisitesAndVfox, step3.Result.Summary);

        // Step 4: Apply selected non-elevated baseline rules, optional unified proxy/launcher/kit/$PROFILE, and persist completion.
        var step4 = await ExecuteApplyBaselinesStepAsync(
            effectiveOptions,
            scoopReady,
            step3.VfoxReady,
            proxyEnv,
            warnings,
            cancellationToken).ConfigureAwait(false);
        if (step4.Cancelled)
        {
            return WinRackResult.Fail<BootstrapReport>(WinRackErrorCode.Cancelled, "Cold-start onboarding was cancelled.");
        }

        steps.Add(step4.Result);
        ReportProgress(effectiveOptions.OnProgress, BootstrapStepKind.ApplyBaselines, step4.Result.Summary);

        if (effectiveOptions.MarkOnboardingCompleted)
        {
            var persistResult = await _settingsStore.SetOnboardingCompletedAsync(true, cancellationToken).ConfigureAwait(false);
            if (persistResult.TryGetFailure(out var persistFailure))
            {
                return WinRackResult.Fail<BootstrapReport>(
                    persistFailure.Code,
                    persistFailure.Detail,
                    persistFailure.Parameters);
            }
        }

        var completedWithDegradations = warnings.Count > 0 || step3.UacDenied || step3.VfoxDegraded;
        return WinRackResult.Ok(new BootstrapReport(
            Succeeded: true,
            CompletedWithDegradations: completedWithDegradations,
            ScoopReady: scoopReady,
            VfoxReady: step3.VfoxReady,
            VfoxDegraded: step3.VfoxDegraded,
            UacDenied: step3.UacDenied,
            Steps: steps,
            Warnings: warnings,
            ManagedProfileWritten: step4.ManagedProfileWritten,
            UnifiedProxySynced: step4.UnifiedProxySynced));
    }

    private async ValueTask<WinRackResult<WinRackSettings>> LoadCurrentSettingsAsync(CancellationToken cancellationToken)
    {
        var loaded = await _settingsStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (loaded.TryGetSuccess(out var result))
        {
            return WinRackResult.Ok(result.Settings);
        }

        if (loaded.TryGetFailure(out var failure))
        {
            return WinRackResult.Fail<WinRackSettings>(failure.Code, failure.Detail, failure.Parameters);
        }

        return WinRackResult.Fail<WinRackSettings>(WinRackErrorCode.GeneralError, "Unable to load settings.");
    }

    private static bool IsScoopReady(ScoopRootResolution roots)
        => roots.UserRootExists && ScoopCommandBuilder.ResolveScoopScriptPath(roots) is not null;

    private async ValueTask<(BootstrapStepResult Step, bool ScoopReady, WinRackSettings EffectiveSettings, bool Cancelled)> ExecuteScoopInstallStepAsync(
        BootstrapOptions options,
        WinRackSettings currentSettings,
        BootstrapDirectoryValidationResult dirValidation,
        IReadOnlyDictionary<string, string?>? proxyEnv,
        List<BootstrapWarning> warnings,
        CancellationToken cancellationToken)
    {
        var initialResolve = _scoopPathResolver.Resolve(currentSettings);
        if (!initialResolve.TryGetSuccess(out var initialRoots))
        {
            initialResolve.TryGetFailure(out var rootFailure);
            return (
                new BootstrapStepResult(
                    BootstrapStepKind.InstallScoop,
                    BootstrapStepStatus.Failed,
                    SanitizeMessage(rootFailure.Detail) ?? "Invalid Scoop root configuration.",
                    rootFailure.Code),
                false,
                currentSettings,
                false);
        }

        if (IsScoopReady(initialRoots))
        {
            return (
                new BootstrapStepResult(
                    BootstrapStepKind.InstallScoop,
                    BootstrapStepStatus.Skipped,
                    "Scoop installation already detected."),
                true,
                currentSettings,
                false);
        }

        if (!options.InstallScoopIfMissing)
        {
            return (
                new BootstrapStepResult(
                    BootstrapStepKind.InstallScoop,
                    BootstrapStepStatus.Skipped,
                    "Scoop installation skipped by configuration."),
                false,
                currentSettings,
                false);
        }

        var powerShellExe = _powerShellResolver();
        if (string.IsNullOrWhiteSpace(powerShellExe))
        {
            return (
                new BootstrapStepResult(
                    BootstrapStepKind.InstallScoop,
                    BootstrapStepStatus.Failed,
                    "Unable to locate pwsh.exe or powershell.exe for Scoop bootstrap.",
                    WinRackErrorCode.ValidationFailed),
                false,
                currentSettings,
                false);
        }

        var (step, scoopReady, installedCustomDir, cancelled) = await AcquireLockAndInstallScoopAsync(
            powerShellExe,
            currentSettings,
            dirValidation,
            proxyEnv,
            options,
            cancellationToken).ConfigureAwait(false);
        if (cancelled)
        {
            return (step, false, currentSettings, true);
        }

        if (scoopReady && !string.IsNullOrWhiteSpace(installedCustomDir))
        {
            var effectiveSettings = currentSettings with { CustomScoopRoot = installedCustomDir };
            if (string.IsNullOrWhiteSpace(currentSettings.CustomScoopRoot))
            {
                // Persist after LockDomain.Scoop is released so lock order Settings -> Scoop is strictly respected.
                var saveCustomRoot = await _settingsStore.UpdatePreferencesAsync(
                    currentSettings.Theme,
                    currentSettings.Language,
                    installedCustomDir,
                    "Record custom Scoop directory from onboarding",
                    cancellationToken).ConfigureAwait(false);
                if (saveCustomRoot.TryGetSuccess(out var savedSettings))
                {
                    effectiveSettings = savedSettings;
                }
                else if (saveCustomRoot.TryGetFailure(out var saveFailure))
                {
                    warnings.Add(new BootstrapWarning(
                        BootstrapStepKind.InstallScoop,
                        saveFailure.Code,
                        $"Scoop installed to '{installedCustomDir}', but saving custom Scoop root failed: {SanitizeMessage(saveFailure.Detail)}"));
                }
            }

            return (step, true, effectiveSettings, false);
        }

        return (step, scoopReady, currentSettings, false);
    }

    private async ValueTask<(BootstrapStepResult Step, bool ScoopReady, string? InstalledCustomDir, bool Cancelled)> AcquireLockAndInstallScoopAsync(
        string powerShellExe,
        WinRackSettings currentSettings,
        BootstrapDirectoryValidationResult dirValidation,
        IReadOnlyDictionary<string, string?>? proxyEnv,
        BootstrapOptions options,
        CancellationToken cancellationToken)
    {
        ICrossProcessLockLease? scoopLease = null;
        if (_lockManager is not null)
        {
            var lockResult = await _lockManager.AcquireAsync(
                LockDomain.Scoop,
                "bootstrap-scoop-install",
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!lockResult.TryGetSuccess(out scoopLease))
            {
                lockResult.TryGetFailure(out var lockFailure);
                if (lockFailure.Code == WinRackErrorCode.Cancelled && cancellationToken.IsCancellationRequested)
                {
                    return (
                        new BootstrapStepResult(BootstrapStepKind.InstallScoop, BootstrapStepStatus.Failed, "Cancelled.", WinRackErrorCode.Cancelled),
                        false,
                        null,
                        true);
                }

                return (
                    new BootstrapStepResult(
                        BootstrapStepKind.InstallScoop,
                        BootstrapStepStatus.Failed,
                        SanitizeMessage(lockFailure.Detail) ?? "Unable to acquire Scoop domain lock.",
                        lockFailure.Code),
                    false,
                    null,
                    false);
            }
        }

        try
        {
            var recheckResolve = _scoopPathResolver.Resolve(currentSettings);
            if (recheckResolve.TryGetSuccess(out var recheckRoots) && IsScoopReady(recheckRoots))
            {
                return (
                    new BootstrapStepResult(
                        BootstrapStepKind.InstallScoop,
                        BootstrapStepStatus.Skipped,
                        "Scoop installation already detected."),
                    true,
                    null,
                    false);
            }

            var (lastCode, lastError) = await RunScoopInstallRetryLoopAsync(
                powerShellExe,
                dirValidation.NormalizedScoopDir,
                dirValidation.NormalizedScoopGlobalDir,
                proxyEnv,
                options,
                cancellationToken).ConfigureAwait(false);

            if (lastCode == WinRackErrorCode.Cancelled && cancellationToken.IsCancellationRequested)
            {
                return (
                    new BootstrapStepResult(BootstrapStepKind.InstallScoop, BootstrapStepStatus.Failed, "Cancelled.", WinRackErrorCode.Cancelled),
                    false,
                    null,
                    true);
            }

            if (lastCode == WinRackErrorCode.None)
            {
                var postResolve = _scoopPathResolver.Resolve(currentSettings);
                if (postResolve.TryGetSuccess(out var postRoots) && IsScoopReady(postRoots))
                {
                    return (
                        new BootstrapStepResult(
                            BootstrapStepKind.InstallScoop,
                            BootstrapStepStatus.Succeeded,
                            "Scoop installed successfully."),
                        true,
                        null,
                        false);
                }

                if (!string.IsNullOrWhiteSpace(dirValidation.NormalizedScoopDir))
                {
                    var customCandidateSettings = currentSettings with { CustomScoopRoot = dirValidation.NormalizedScoopDir };
                    var customResolve = _scoopPathResolver.Resolve(customCandidateSettings);
                    if (customResolve.TryGetSuccess(out var customRoots) && IsScoopReady(customRoots))
                    {
                        return (
                            new BootstrapStepResult(
                                BootstrapStepKind.InstallScoop,
                                BootstrapStepStatus.Succeeded,
                                $"Scoop installed successfully to {dirValidation.NormalizedScoopDir}."),
                            true,
                            dirValidation.NormalizedScoopDir,
                            false);
                    }
                }
            }

            var effectiveCode = lastCode == WinRackErrorCode.ProcessTimeout
                ? WinRackErrorCode.ProcessTimeout
                : WinRackErrorCode.NetworkError;
            var summary = lastError ?? "Scoop installation did not produce a valid apps\\scoop\\current\\bin\\scoop.ps1 installation.";

            return (
                new BootstrapStepResult(
                    BootstrapStepKind.InstallScoop,
                    BootstrapStepStatus.Failed,
                    SanitizeMessage(summary)!,
                    effectiveCode),
                false,
                null,
                false);
        }
        finally
        {
            if (scoopLease is not null)
            {
                await scoopLease.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async ValueTask<(WinRackErrorCode LastCode, string? LastError)> RunScoopInstallRetryLoopAsync(
        string powerShellExe,
        string? normalizedScoopDir,
        string? normalizedScoopGlobalDir,
        IReadOnlyDictionary<string, string?>? proxyEnv,
        BootstrapOptions options,
        CancellationToken cancellationToken)
    {
        var lastCode = WinRackErrorCode.NetworkError;
        string? lastError = null;

        Directory.CreateDirectory(_tempDirectory);
        var tempScriptPath = Path.Combine(_tempDirectory, $"winrack-get.scoop.sh-{Guid.NewGuid():N}.ps1");

        try
        {
            for (var attempt = 1; attempt <= _maxScoopInstallAttempts; attempt++)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return (WinRackErrorCode.Cancelled, "Cancelled.");
                }

                ReportProgress(
                    options.OnProgress,
                    BootstrapStepKind.InstallScoop,
                    $"Installing Scoop (attempt {attempt}/{_maxScoopInstallAttempts})...");

                if (!File.Exists(tempScriptPath))
                {
                    var downloadResult = await _scoopScriptDownloader(tempScriptPath, proxyEnv, cancellationToken)
                        .ConfigureAwait(false);
                    if (downloadResult.TryGetFailure(out var downloadFailure))
                    {
                        if (downloadFailure.Code == WinRackErrorCode.Cancelled && cancellationToken.IsCancellationRequested)
                        {
                            return (WinRackErrorCode.Cancelled, downloadFailure.Detail);
                        }

                        lastCode = downloadFailure.Code;
                        lastError = downloadFailure.Detail ?? downloadFailure.Code.ToCodeString();

                        if (await WaitRetryDelayAsync(attempt, cancellationToken).ConfigureAwait(false))
                        {
                            return (WinRackErrorCode.Cancelled, "Cancelled.");
                        }

                        continue;
                    }
                }

                var args = BuildScoopInstallArguments(tempScriptPath, normalizedScoopDir, normalizedScoopGlobalDir);
                var runResult = await _processRunner.RunAsync(
                    new ProcessExecutionRequest
                    {
                        FilePath = powerShellExe,
                        Arguments = args,
                        Timeout = _scoopInstallAttemptTimeout,
                        UseFreshEnvironment = true,
                        AdditionalEnvironmentVariables = proxyEnv,
                        StandardInputText = null,
                        OnOutputLine = options.OnOutputLine,
                    },
                    cancellationToken).ConfigureAwait(false);

                if (runResult.TryGetSuccess(out var execution))
                {
                    if (execution.ExitCode == 0)
                    {
                        return (WinRackErrorCode.None, null);
                    }

                    lastCode = WinRackErrorCode.NetworkError;
                    lastError = string.IsNullOrWhiteSpace(execution.StandardError)
                        ? $"get.scoop.sh exited with code {execution.ExitCode}."
                        : execution.StandardError;
                }
                else if (runResult.TryGetFailure(out var failure))
                {
                    if (failure.Code == WinRackErrorCode.Cancelled && cancellationToken.IsCancellationRequested)
                    {
                        return (WinRackErrorCode.Cancelled, failure.Detail);
                    }

                    lastCode = failure.Code;
                    lastError = failure.Detail ?? failure.Code.ToCodeString();
                }

                if (await WaitRetryDelayAsync(attempt, cancellationToken).ConfigureAwait(false))
                {
                    return (WinRackErrorCode.Cancelled, "Cancelled.");
                }
            }

            return (lastCode, lastError);
        }
        finally
        {
            TryDeleteTempScript(tempScriptPath);
        }
    }

    private async ValueTask<bool> WaitRetryDelayAsync(int attempt, CancellationToken cancellationToken)
    {
        if (attempt >= _maxScoopInstallAttempts || _retryDelay <= TimeSpan.Zero)
        {
            return false;
        }

        try
        {
            await Task.Delay(_retryDelay, _timeProvider, cancellationToken).ConfigureAwait(false);
            return false;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return true;
        }
    }

    private static string[] BuildScoopInstallArguments(
        string tempScriptPath,
        string? normalizedScoopDir,
        string? normalizedScoopGlobalDir)
    {
        var args = new List<string>(10)
        {
            "-NoProfile",
            "-NonInteractive",
            "-ExecutionPolicy",
            "Bypass",
            "-File",
            tempScriptPath,
        };

        if (!string.IsNullOrWhiteSpace(normalizedScoopDir))
        {
            args.Add("-ScoopDir");
            args.Add(normalizedScoopDir);
        }

        if (!string.IsNullOrWhiteSpace(normalizedScoopGlobalDir))
        {
            args.Add("-ScoopGlobalDir");
            args.Add(normalizedScoopGlobalDir);
        }

        return [.. args];
    }

    private async ValueTask<WinRackResult> DownloadScoopInstallerScriptAsync(
        string destinationPath,
        IReadOnlyDictionary<string, string?>? proxyEnv,
        CancellationToken cancellationToken)
    {
        var webProxy = BuildWebProxy(proxyEnv);
        using var handler = new SocketsHttpHandler
        {
            UseProxy = webProxy is not null,
            Proxy = webProxy,
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        };

        return await DownloadScoopInstallerScriptWithHandlerAsync(
            handler,
            OfficialScoopInstallerUri,
            destinationPath,
            _scoopInstallAttemptTimeout,
            cancellationToken).ConfigureAwait(false);
    }

    internal static async ValueTask<WinRackResult> DownloadScoopInstallerScriptWithHandlerAsync(
        HttpMessageHandler handler,
        Uri installerUri,
        string destinationPath,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        attemptCts.CancelAfter(timeout);

        try
        {
            using var httpClient = new HttpClient(handler, disposeHandler: false);
            using var response = await httpClient.GetAsync(
                installerUri,
                HttpCompletionOption.ResponseHeadersRead,
                attemptCts.Token).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return WinRackResult.Fail(
                    WinRackErrorCode.NetworkError,
                    $"Failed to download official Scoop installer script (HTTP {(int)response.StatusCode}).");
            }

            await using var contentStream = await response.Content.ReadAsStreamAsync(attemptCts.Token).ConfigureAwait(false);
            using var memory = new MemoryStream();
            var buffer = new byte[8192];

            while (memory.Length <= MaxScoopInstallerScriptBytes)
            {
                var remaining = (int)Math.Min(buffer.Length, (MaxScoopInstallerScriptBytes + 1) - memory.Length);
                var read = await contentStream.ReadAsync(buffer.AsMemory(0, remaining), attemptCts.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                await memory.WriteAsync(buffer.AsMemory(0, read), attemptCts.Token).ConfigureAwait(false);
            }

            if (memory.Length == 0)
            {
                return WinRackResult.Fail(
                    WinRackErrorCode.NetworkError,
                    "Downloaded Scoop installer script was empty.");
            }

            if (memory.Length > MaxScoopInstallerScriptBytes)
            {
                return WinRackResult.Fail(
                    WinRackErrorCode.ValidationFailed,
                    $"Downloaded Scoop installer script exceeded the {MaxScoopInstallerScriptBytes} byte safety limit.");
            }

            await AtomicFileWriter.Default.WriteAllBytesAsync(destinationPath, memory.ToArray(), attemptCts.Token)
                .ConfigureAwait(false);
            return WinRackResult.Ok();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return WinRackResult.Fail(WinRackErrorCode.Cancelled, "Scoop installer download was cancelled.");
        }
        catch (OperationCanceledException)
        {
            return WinRackResult.Fail(WinRackErrorCode.ProcessTimeout, "Timed out downloading official Scoop installer script.");
        }
        catch (HttpRequestException ex)
        {
            return WinRackResult.Fail(WinRackErrorCode.NetworkError, SanitizeMessage(ex.Message) ?? "Failed to download Scoop installer script.");
        }
        catch (IOException ex)
        {
            return WinRackResult.Fail(WinRackErrorCode.GeneralError, SanitizeMessage(ex.Message) ?? "Failed to save temporary Scoop installer script.");
        }
    }

    internal static WebProxy? BuildWebProxy(IReadOnlyDictionary<string, string?>? proxyEnv)
    {
        if (proxyEnv is null)
        {
            return null;
        }

        if (!proxyEnv.TryGetValue("HTTPS_PROXY", out var rawProxy) || string.IsNullOrWhiteSpace(rawProxy))
        {
            proxyEnv.TryGetValue("HTTP_PROXY", out rawProxy);
        }

        if (string.IsNullOrWhiteSpace(rawProxy) || !Uri.TryCreate(rawProxy.Trim(), UriKind.Absolute, out var uri))
        {
            return null;
        }

        var serverUri = uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
        var proxy = new WebProxy(serverUri);
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            var sep = uri.UserInfo.IndexOf(':');
            if (sep >= 0)
            {
                var user = Uri.UnescapeDataString(uri.UserInfo[..sep]);
                var password = Uri.UnescapeDataString(uri.UserInfo[(sep + 1)..]);
                proxy.Credentials = new NetworkCredential(user, password);
            }
            else
            {
                proxy.Credentials = new NetworkCredential(Uri.UnescapeDataString(uri.UserInfo), string.Empty);
            }
        }

        return proxy;
    }

    private static void TryDeleteTempScript(string tempScriptPath)
    {
        try
        {
            if (File.Exists(tempScriptPath))
            {
                File.Delete(tempScriptPath);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of ephemeral installer script.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup of ephemeral installer script.
        }
    }

    private async ValueTask<PrerequisitesOutcome> ExecutePrerequisitesAndVfoxStepAsync(
        BootstrapOptions options,
        WinRackSettings currentSettings,
        string? normalizedVfoxSdkPath,
        bool scoopReady,
        IReadOnlyDictionary<string, string?>? proxyEnv,
        List<BootstrapWarning> warnings,
        CancellationToken cancellationToken)
    {
        var warningsBeforeStep3 = warnings.Count;
        var uacDenied = false;
        WinRackResult<CheckupReport> checkupResult;
        try
        {
            checkupResult = await _checkupEngine.RunWithSettingsAsync(
                    currentSettings,
                    includeExternalScoopCheckup: false,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return PrerequisitesOutcome.CancelledOutcome;
        }
        if (checkupResult.TryGetSuccess(out var report))
        {
            if (options.EnableLongPaths)
            {
                var denied = await ApplyElevatedRuleWithDegradationAsync(
                    report,
                    BaselineLongPathsRule.CanonicalRuleId,
                    warnings,
                    cancellationToken).ConfigureAwait(false);
                if (denied == ElevatedAttemptOutcome.Cancelled)
                {
                    return PrerequisitesOutcome.CancelledOutcome;
                }

                uacDenied |= denied == ElevatedAttemptOutcome.ElevationDenied;
            }

            if (options.EnableDeveloperMode)
            {
                var denied = await ApplyElevatedRuleWithDegradationAsync(
                    report,
                    BaselineDeveloperModeRule.CanonicalRuleId,
                    warnings,
                    cancellationToken).ConfigureAwait(false);
                if (denied == ElevatedAttemptOutcome.Cancelled)
                {
                    return PrerequisitesOutcome.CancelledOutcome;
                }

                uacDenied |= denied == ElevatedAttemptOutcome.ElevationDenied;
            }
        }
        else if (checkupResult.TryGetFailure(out var checkupFailure))
        {
            if (checkupFailure.Code == WinRackErrorCode.Cancelled && cancellationToken.IsCancellationRequested)
            {
                return PrerequisitesOutcome.CancelledOutcome;
            }

            warnings.Add(new BootstrapWarning(
                BootstrapStepKind.PrerequisitesAndVfox,
                checkupFailure.Code,
                SanitizeMessage(checkupFailure.Detail) ?? "Checkup preflight failed."));
        }

        var gitCancelled = await EnsureGitReadinessAsync(
            options,
            currentSettings,
            scoopReady,
            proxyEnv,
            warnings,
            cancellationToken).ConfigureAwait(false);
        if (gitCancelled)
        {
            return PrerequisitesOutcome.CancelledOutcome;
        }

        var vfoxReady = false;
        var vfoxDegraded = false;
        if (options.EnableVfox)
        {
            bool vfoxCancelled;
            (vfoxReady, vfoxDegraded, vfoxCancelled) = await EnsureVfoxReadinessAsync(
                options,
                currentSettings,
                scoopReady,
                proxyEnv,
                warnings,
                cancellationToken).ConfigureAwait(false);
            if (vfoxCancelled)
            {
                return PrerequisitesOutcome.CancelledOutcome;
            }

            if (vfoxReady && _vfoxConfigStore is not null)
            {
                var configCancelled = await ApplyInitialVfoxConfigurationAsync(
                    options,
                    normalizedVfoxSdkPath,
                    warnings,
                    cancellationToken).ConfigureAwait(false);
                if (configCancelled)
                {
                    return PrerequisitesOutcome.CancelledOutcome;
                }
            }
        }

        var hasStepWarnings = warnings.Count > warningsBeforeStep3;
        var hasDegradation = uacDenied || vfoxDegraded || hasStepWarnings;
        string summary;
        if (hasDegradation)
        {
            summary = "Prerequisites and vfox setup completed with non-fatal degradations.";
        }
        else if (!options.EnableVfox)
        {
            summary = "Prerequisites verified ready (vfox skipped by user selection).";
        }
        else
        {
            summary = "Prerequisites and vfox >= 1.1.0 verified ready.";
        }

        return new PrerequisitesOutcome(
            Cancelled: false,
            UacDenied: uacDenied,
            VfoxReady: vfoxReady,
            VfoxDegraded: vfoxDegraded,
            Result: new BootstrapStepResult(
                BootstrapStepKind.PrerequisitesAndVfox,
                hasDegradation ? BootstrapStepStatus.Degraded : BootstrapStepStatus.Succeeded,
                summary,
                uacDenied ? WinRackErrorCode.ElevationDenied : WinRackErrorCode.None));
    }

    private async ValueTask<bool> ApplyInitialVfoxConfigurationAsync(
        BootstrapOptions options,
        string? normalizedVfoxSdkPath,
        List<BootstrapWarning> warnings,
        CancellationToken cancellationToken)
    {
        if (_vfoxConfigStore is null)
        {
            return false;
        }

        ReportProgress(options.OnProgress, BootstrapStepKind.PrerequisitesAndVfox, "Applying recommended vfox configuration...");
        var pairs = new List<(string Key, string Value)>(5);
        if (!string.IsNullOrWhiteSpace(normalizedVfoxSdkPath))
        {
            pairs.Add(("storage.sdkPath", normalizedVfoxSdkPath));
        }

        pairs.Add(("path.mode", "baseline"));
        pairs.Add(("cache.availableHookDuration", "24h"));
        pairs.Add(("legacyVersionFile.enable", options.DisableVfoxLegacyVersionFile ? "false" : "true"));
        pairs.Add(("diagnostics.onUse", options.EnableVfoxDiagnosticsOnUse ? "true" : "false"));

        foreach (var (key, value) in pairs)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return true;
            }

            var setResult = await _vfoxConfigStore.SetValueAsync(key, value, cancellationToken).ConfigureAwait(false);
            if (setResult.TryGetFailure(out var failure))
            {
                if (failure.Code == WinRackErrorCode.Cancelled && cancellationToken.IsCancellationRequested)
                {
                    return true;
                }

                warnings.Add(new BootstrapWarning(
                    BootstrapStepKind.PrerequisitesAndVfox,
                    failure.Code,
                    $"Could not apply initial vfox setting '{key}': {SanitizeMessage(failure.Detail)}",
                    "You can adjust vfox settings anytime from SDKs -> Configuration & Migration."));
            }
        }

        return false;
    }

    private async ValueTask<bool> EnsureGitReadinessAsync(
        BootstrapOptions options,
        WinRackSettings currentSettings,
        bool scoopReady,
        IReadOnlyDictionary<string, string?>? proxyEnv,
        List<BootstrapWarning> warnings,
        CancellationToken cancellationToken)
    {
        if (HasGitExecutable(currentSettings))
        {
            return false;
        }

        if (!options.InstallGitIfMissing)
        {
            warnings.Add(new BootstrapWarning(
                BootstrapStepKind.PrerequisitesAndVfox,
                WinRackErrorCode.GeneralError,
                "Git (git.exe) was not found and automatic 'main/git' installation was disabled.",
                "Install Git via 'scoop install main/git' so Scoop buckets and updates can work."));
            return false;
        }

        if (!scoopReady)
        {
            warnings.Add(new BootstrapWarning(
                BootstrapStepKind.PrerequisitesAndVfox,
                WinRackErrorCode.GeneralError,
                "Cannot install 'main/git' automatically because Scoop is unavailable.",
                "Install Scoop or Git manually."));
            return false;
        }

        ReportProgress(options.OnProgress, BootstrapStepKind.PrerequisitesAndVfox, "Installing Git via Scoop (main/git)...");
        var (gitCancelled, installResult) = await TryExecuteScoopWriteAsync(
            ["install", "main/git"],
            currentSettings,
            proxyEnv,
            options.OnOutputLine,
            cancellationToken).ConfigureAwait(false);
        if (gitCancelled)
        {
            return true;
        }

        if (!installResult.TryGetSuccess(out var completed))
        {
            installResult.TryGetFailure(out var failure);
            warnings.Add(new BootstrapWarning(
                BootstrapStepKind.PrerequisitesAndVfox,
                failure.Code,
                $"Automatic 'scoop install main/git' failed: {SanitizeMessage(failure.Detail)}",
                "Install Git manually or re-run bootstrap with network access."));
            return false;
        }

        if (completed.ExitCode != 0)
        {
            warnings.Add(new BootstrapWarning(
                BootstrapStepKind.PrerequisitesAndVfox,
                WinRackErrorCode.NetworkError,
                $"Installing 'main/git' exited with code {completed.ExitCode}.",
                "Install Git via 'scoop install main/git' to enable Scoop bucket operations."));
        }

        return false;
    }

    private bool HasGitExecutable(WinRackSettings currentSettings)
    {
        if (_scoopPathResolver.Resolve(currentSettings).TryGetSuccess(out var roots) &&
            (ContainsGitInScoopRoot(roots.UserRoot) || ContainsGitInScoopRoot(roots.GlobalRoot)))
        {
            return true;
        }

        var pathValue = _environmentReader("PATH");
        if (string.IsNullOrWhiteSpace(pathValue))
        {
            return false;
        }

        foreach (var segment in pathValue.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!LocalPathGuard.TryNormalizeLocalPath(segment, out var safeDir))
            {
                continue;
            }

            var candidate = Path.Combine(safeDir, "git.exe");
            if (LocalPathGuard.IsSafeLocalPath(candidate) && File.Exists(candidate))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsGitInScoopRoot(string? rootPath)
    {
        if (!LocalPathGuard.TryNormalizeLocalPath(rootPath, out var safeRoot))
        {
            return false;
        }

        ReadOnlySpan<string> relativeCandidates =
        [
            Path.Combine("shims", "git.exe"),
            Path.Combine("apps", "git", "current", "cmd", "git.exe"),
            Path.Combine("apps", "git", "current", "bin", "git.exe"),
        ];

        foreach (var rel in relativeCandidates)
        {
            var fullPath = Path.Combine(safeRoot, rel);
            if (LocalPathGuard.IsSafeLocalPath(fullPath) && File.Exists(fullPath))
            {
                return true;
            }
        }

        return false;
    }

    private async ValueTask<ElevatedAttemptOutcome> ApplyElevatedRuleWithDegradationAsync(
        CheckupReport report,
        string ruleId,
        List<BootstrapWarning> warnings,
        CancellationToken cancellationToken)
    {
        var item = report.Items.FirstOrDefault(r => string.Equals(r.RuleId, ruleId, StringComparison.OrdinalIgnoreCase));
        if (item is null ||
            item.Severity is CheckupSeverity.Pass or CheckupSeverity.PolicyLocked or CheckupSeverity.Dismissed ||
            !item.CanAutoFix)
        {
            return ElevatedAttemptOutcome.NotNeededOrSucceeded;
        }

        WinRackResult fixResult;
        try
        {
            fixResult = await _checkupEngine.ApplyFixAsync(ruleId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return ElevatedAttemptOutcome.Cancelled;
        }

        if (fixResult.IsSuccess)
        {
            return ElevatedAttemptOutcome.NotNeededOrSucceeded;
        }

        fixResult.TryGetFailure(out var failure);
        if (failure.Code == WinRackErrorCode.Cancelled && cancellationToken.IsCancellationRequested)
        {
            return ElevatedAttemptOutcome.Cancelled;
        }

        if (failure.Code == WinRackErrorCode.ElevationDenied)
        {
            warnings.Add(new BootstrapWarning(
                BootstrapStepKind.PrerequisitesAndVfox,
                WinRackErrorCode.ElevationDenied,
                $"UAC elevation was declined for '{ruleId}'; continuing onboarding in degraded mode.",
                "You can re-apply this baseline anytime from the Apps Maintenance tab."));
            return ElevatedAttemptOutcome.ElevationDenied;
        }

        warnings.Add(new BootstrapWarning(
            BootstrapStepKind.PrerequisitesAndVfox,
            failure.Code,
            SanitizeMessage(failure.Detail) ?? $"Baseline rule '{ruleId}' failed.",
            item.RemediationHint));
        return ElevatedAttemptOutcome.OtherWarning;
    }

    private async ValueTask<(bool VfoxReady, bool VfoxDegraded, bool Cancelled)> EnsureVfoxReadinessAsync(
        BootstrapOptions options,
        WinRackSettings currentSettings,
        bool scoopReady,
        IReadOnlyDictionary<string, string?>? proxyEnv,
        List<BootstrapWarning> warnings,
        CancellationToken cancellationToken)
    {
        var probe = await _vfoxPathResolver.ProbeAsync(currentSettings, cancellationToken).ConfigureAwait(false);
        if (!probe.TryGetSuccess(out var vfoxEnv))
        {
            probe.TryGetFailure(out var probeFailure);
            if (probeFailure.Code == WinRackErrorCode.Cancelled && cancellationToken.IsCancellationRequested)
            {
                return (false, true, true);
            }

            warnings.Add(new BootstrapWarning(
                BootstrapStepKind.PrerequisitesAndVfox,
                probeFailure.Code,
                SanitizeMessage(probeFailure.Detail) ?? "Unable to probe vfox environment."));
            return (false, true, false);
        }

        if (string.IsNullOrEmpty(vfoxEnv.ExecutablePath))
        {
            if (!options.InstallVfoxIfMissing)
            {
                warnings.Add(new BootstrapWarning(
                    BootstrapStepKind.PrerequisitesAndVfox,
                    WinRackErrorCode.VfoxNotFound,
                    "vfox is not installed and automatic installation was disabled.",
                    $"Install via 'scoop install main/vfox' or add '{VersionFoxFallbackBucketUri.AbsoluteUri}'."));
                return (false, true, false);
            }

            if (!scoopReady)
            {
                warnings.Add(new BootstrapWarning(
                    BootstrapStepKind.PrerequisitesAndVfox,
                    WinRackErrorCode.VfoxNotFound,
                    "Cannot install vfox automatically because Scoop is unavailable.",
                    "Install Scoop first or install vfox manually."));
                return (false, true, false);
            }

            var (installCancelled, installResult) = await TryExecuteScoopWriteAsync(
                ["install", "main/vfox"],
                currentSettings,
                proxyEnv,
                options.OnOutputLine,
                cancellationToken).ConfigureAwait(false);
            if (installCancelled)
            {
                return (false, true, true);
            }

            if (!installResult.TryGetSuccess(out var installCompleted))
            {
                installResult.TryGetFailure(out var installFailure);
                warnings.Add(new BootstrapWarning(
                    BootstrapStepKind.PrerequisitesAndVfox,
                    WinRackErrorCode.VfoxNotFound,
                    $"Automatic 'scoop install main/vfox' failed: {SanitizeMessage(installFailure.Detail)}",
                    $"Fallback: scoop bucket add versionfox {VersionFoxFallbackBucketUri.AbsoluteUri} && scoop install versionfox/vfox"));
                return (false, true, false);
            }

            if (installCompleted.ExitCode != 0)
            {
                warnings.Add(new BootstrapWarning(
                    BootstrapStepKind.PrerequisitesAndVfox,
                    WinRackErrorCode.VfoxNotFound,
                    $"Installing 'main/vfox' exited with code {installCompleted.ExitCode}.",
                    $"If 'main/vfox' is missing from your local bucket, add '{VersionFoxFallbackBucketUri.AbsoluteUri}' via 'scoop bucket add versionfox {VersionFoxFallbackBucketUri.AbsoluteUri}' and install 'versionfox/vfox'."));
                return (false, true, false);
            }

            probe = await _vfoxPathResolver.ProbeAsync(currentSettings, cancellationToken).ConfigureAwait(false);
            if (probe.TryGetFailure(out var postInstallProbeFailure) &&
                postInstallProbeFailure.Code == WinRackErrorCode.Cancelled &&
                cancellationToken.IsCancellationRequested)
            {
                return (false, true, true);
            }

            if (!probe.TryGetSuccess(out vfoxEnv) || string.IsNullOrEmpty(vfoxEnv.ExecutablePath))
            {
                warnings.Add(new BootstrapWarning(
                    BootstrapStepKind.PrerequisitesAndVfox,
                    WinRackErrorCode.VfoxNotFound,
                    "vfox binary was still not detected after Scoop installation.",
                    $"Try adding the official versionfox bucket: {VersionFoxFallbackBucketUri.AbsoluteUri}"));
                return (false, true, false);
            }
        }

        if (!vfoxEnv.IsVersionSupported && vfoxEnv.IsScoopManaged && options.UpgradeOutdatedVfox && scoopReady)
        {
            var (upgradeCancelled, _) = await TryExecuteScoopWriteAsync(
                ["update", "vfox"],
                currentSettings,
                proxyEnv,
                options.OnOutputLine,
                cancellationToken).ConfigureAwait(false);
            if (upgradeCancelled)
            {
                return (false, true, true);
            }

            var reprobe = await _vfoxPathResolver.ProbeAsync(currentSettings, cancellationToken).ConfigureAwait(false);
            if (reprobe.TryGetFailure(out var postUpgradeProbeFailure) &&
                postUpgradeProbeFailure.Code == WinRackErrorCode.Cancelled &&
                cancellationToken.IsCancellationRequested)
            {
                return (false, true, true);
            }

            if (reprobe.TryGetSuccess(out var refreshedEnv))
            {
                vfoxEnv = refreshedEnv;
            }
        }

        if (!vfoxEnv.IsVersionSupported)
        {
            var versionLabel = vfoxEnv.Version?.ToString() ?? "unknown";
            var upgradeHint = vfoxEnv.IsScoopManaged
                ? "Run 'scoop update vfox' from WinRack SDKs page or Scoop to upgrade to >= 1.1.0."
                : "Upgrade your external vfox installation to >= 1.1.0 (note: external non-Scoop vfox is never auto-overwritten by WinRack).";

            warnings.Add(new BootstrapWarning(
                BootstrapStepKind.PrerequisitesAndVfox,
                WinRackErrorCode.VfoxVersionTooOld,
                $"Detected vfox version {versionLabel}, which is below minimum required 1.1.0; SDK features degraded.",
                upgradeHint));
            return (false, true, false);
        }

        return (true, false, false);
    }

    private async ValueTask<(bool Cancelled, WinRackResult<ScoopCommandExecutionResult> Result)> TryExecuteScoopWriteAsync(
        IReadOnlyList<string> scoopArgs,
        WinRackSettings currentSettings,
        IReadOnlyDictionary<string, string?>? proxyEnv,
        Action<ProcessOutputLine>? onOutputLine,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await _scoopCommandExecutor.ExecuteAsync(
                scoopArgs,
                new ScoopCommandExecutionOptions
                {
                    IsWriteOperation = true,
                    Settings = currentSettings,
                    AdditionalEnvironmentVariables = proxyEnv,
                    OnOutputLine = onOutputLine,
                },
                cancellationToken).ConfigureAwait(false);
            if (result.TryGetFailure(out var failure) &&
                failure.Code == WinRackErrorCode.Cancelled &&
                cancellationToken.IsCancellationRequested)
            {
                return (true, result);
            }

            return (false, result);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return (true, WinRackResult.Fail<ScoopCommandExecutionResult>(WinRackErrorCode.Cancelled, "Cancelled."));
        }
    }

    private async ValueTask<Step4Outcome> ExecuteApplyBaselinesStepAsync(
        BootstrapOptions options,
        bool scoopReady,
        bool vfoxReady,
        IReadOnlyDictionary<string, string?>? proxyEnv,
        List<BootstrapWarning> warnings,
        CancellationToken cancellationToken)
    {
        var warningsBeforeStep4 = warnings.Count;
        var appliedCount = 0;

        var requestedRules = (options.SelectedBaselineRuleIds ?? DefaultBaselineRuleIds)
            .Where(static id =>
                !string.IsNullOrWhiteSpace(id) &&
                !string.Equals(id.Trim(), BaselineLongPathsRule.CanonicalRuleId, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(id.Trim(), BaselineDeveloperModeRule.CanonicalRuleId, StringComparison.OrdinalIgnoreCase))
            .Select(static id => id.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (requestedRules.Length > 0)
        {
            var (baselineCancelled, count) = await ApplySelectedBaselinesAsync(
                requestedRules,
                options,
                proxyEnv,
                warnings,
                cancellationToken).ConfigureAwait(false);
            if (baselineCancelled)
            {
                return Step4Outcome.CancelledOutcome;
            }

            appliedCount = count;
        }

        var (proxyCancelled, unifiedProxySynced) = await ApplyUnifiedProxySyncAsync(
            options,
            scoopReady,
            vfoxReady,
            warnings,
            cancellationToken).ConfigureAwait(false);
        if (proxyCancelled)
        {
            return Step4Outcome.CancelledOutcome;
        }

        var launcherCancelled = await ApplyLauncherIntegrationsAsync(
            options,
            warnings,
            cancellationToken).ConfigureAwait(false);
        if (launcherCancelled)
        {
            return Step4Outcome.CancelledOutcome;
        }

        var (kitCancelled, installedKitPackages) = await ApplyOptionalTerminalKitAsync(
            options,
            scoopReady,
            warnings,
            cancellationToken).ConfigureAwait(false);
        if (kitCancelled)
        {
            return Step4Outcome.CancelledOutcome;
        }

        var (profileCancelled, managedProfileWritten) = await ApplyManagedProfileAsync(
            options,
            vfoxReady,
            installedKitPackages,
            warnings,
            cancellationToken).ConfigureAwait(false);
        if (profileCancelled)
        {
            return Step4Outcome.CancelledOutcome;
        }

        var hadStep4Warnings = warnings.Count > warningsBeforeStep4;
        var hasExtendedTasks =
            unifiedProxySynced ||
            managedProfileWritten ||
            options.RegisterRunPath ||
            options.RegisterClassicContextMenu ||
            (options.OptionalTerminalKitPackages is { Count: > 0 });

        if (requestedRules.Length == 0 && !hasExtendedTasks && !hadStep4Warnings)
        {
            return new Step4Outcome(
                Cancelled: false,
                ManagedProfileWritten: false,
                UnifiedProxySynced: false,
                Result: new BootstrapStepResult(
                    BootstrapStepKind.ApplyBaselines,
                    BootstrapStepStatus.Skipped,
                    "No non-elevated baseline rules selected."));
        }

        var status = hadStep4Warnings ? BootstrapStepStatus.Degraded : BootstrapStepStatus.Succeeded;
        var summary = hadStep4Warnings
            ? $"Applied {appliedCount} baseline rule(s) with non-fatal warnings."
            : $"Applied {appliedCount} baseline optimization rule(s).";

        return new Step4Outcome(
            Cancelled: false,
            ManagedProfileWritten: managedProfileWritten,
            UnifiedProxySynced: unifiedProxySynced,
            Result: new BootstrapStepResult(BootstrapStepKind.ApplyBaselines, status, summary));
    }

    private async ValueTask<(bool Cancelled, int AppliedCount)> ApplySelectedBaselinesAsync(
        string[] requestedRules,
        BootstrapOptions options,
        IReadOnlyDictionary<string, string?>? proxyEnv,
        List<BootstrapWarning> warnings,
        CancellationToken cancellationToken)
    {
        WinRackResult<CheckupReport> checkupResult;
        try
        {
            checkupResult = await _checkupEngine.RunAsync(
                    includeExternalScoopCheckup: false,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return (true, 0);
        }

        if (!checkupResult.TryGetSuccess(out var report))
        {
            checkupResult.TryGetFailure(out var failure);
            if (failure.Code == WinRackErrorCode.Cancelled && cancellationToken.IsCancellationRequested)
            {
                return (true, 0);
            }

            warnings.Add(new BootstrapWarning(
                BootstrapStepKind.ApplyBaselines,
                failure.Code,
                SanitizeMessage(failure.Detail) ?? "Baseline checkup evaluation failed."));
            return (false, 0);
        }

        var appliedCount = 0;
        foreach (var ruleId in requestedRules)
        {
            var item = report.Items.FirstOrDefault(r => string.Equals(r.RuleId, ruleId, StringComparison.OrdinalIgnoreCase));
            if (item is null ||
                item.Severity is CheckupSeverity.Pass or CheckupSeverity.Dismissed or CheckupSeverity.PolicyLocked ||
                !item.CanAutoFix)
            {
                continue;
            }

            ReportProgress(options.OnProgress, BootstrapStepKind.ApplyBaselines, $"Applying baseline '{ruleId}'...");
            WinRackResult fixResult;
            try
            {
                fixResult = await _checkupEngine.ApplyFixAsync(ruleId, proxyEnv, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return (true, appliedCount);
            }

            if (fixResult.IsSuccess)
            {
                appliedCount++;
                continue;
            }

            fixResult.TryGetFailure(out var fixFailure);
            if (fixFailure.Code == WinRackErrorCode.Cancelled && cancellationToken.IsCancellationRequested)
            {
                return (true, appliedCount);
            }

            warnings.Add(new BootstrapWarning(
                BootstrapStepKind.ApplyBaselines,
                fixFailure.Code,
                $"Baseline '{ruleId}' did not apply cleanly: {SanitizeMessage(fixFailure.Detail)}",
                item.RemediationHint));
        }

        return (false, appliedCount);
    }

    private async ValueTask<(bool Cancelled, bool Synced)> ApplyUnifiedProxySyncAsync(
        BootstrapOptions options,
        bool scoopReady,
        bool vfoxReady,
        List<BootstrapWarning> warnings,
        CancellationToken cancellationToken)
    {
        if (!options.SaveProxyAsUnified ||
            string.IsNullOrWhiteSpace(options.TransientProxyUrl) ||
            _unifiedProxyService is null)
        {
            return (false, false);
        }

        ReportProgress(options.OnProgress, BootstrapStepKind.ApplyBaselines, "Saving and syncing WinRack unified proxy...");
        var syncResult = await _unifiedProxyService.SaveAndSyncAsync(
            new UnifiedProxySaveRequest(
                WinRackProxyMode.Custom,
                options.TransientProxyUrl.Trim(),
                SyncToScoop: scoopReady,
                SyncToVfox: options.EnableVfox && vfoxReady),
            cancellationToken).ConfigureAwait(false);

        if (syncResult.TryGetFailure(out var failure))
        {
            if (failure.Code == WinRackErrorCode.Cancelled && cancellationToken.IsCancellationRequested)
            {
                return (true, false);
            }

            warnings.Add(new BootstrapWarning(
                BootstrapStepKind.ApplyBaselines,
                failure.Code,
                $"Saving unified proxy failed: {SanitizeMessage(failure.Detail)}",
                "You can configure and sync the unified proxy anytime from Settings."));
            return (false, false);
        }

        if (syncResult.TryGetSuccess(out var applied) && !applied.IsFullySucceeded)
        {
            warnings.Add(new BootstrapWarning(
                BootstrapStepKind.ApplyBaselines,
                WinRackErrorCode.GeneralError,
                "WinRack unified proxy was saved, but one or more target engines did not finish syncing.",
                "Open Settings -> Network Proxy to retry syncing Scoop and vfox."));
            return (false, false);
        }

        return (false, true);
    }

    private async ValueTask<bool> ApplyLauncherIntegrationsAsync(
        BootstrapOptions options,
        List<BootstrapWarning> warnings,
        CancellationToken cancellationToken)
    {
        if (options.RegisterRunPath && _userPathRegistrar is not null)
        {
            ReportProgress(options.OnProgress, BootstrapStepKind.ApplyBaselines, "Registering Win+R run directory on user PATH...");
            var pathResult = await _userPathRegistrar.EnsureRunDirectoryRegisteredAsync(cancellationToken).ConfigureAwait(false);
            if (pathResult.TryGetFailure(out var pathFailure))
            {
                if (pathFailure.Code == WinRackErrorCode.Cancelled && cancellationToken.IsCancellationRequested)
                {
                    return true;
                }

                warnings.Add(new BootstrapWarning(
                    BootstrapStepKind.ApplyBaselines,
                    pathFailure.Code,
                    $"Could not register WinRack run directory on user PATH: {SanitizeMessage(pathFailure.Detail)}",
                    "You can register user PATH anytime from the Run launcher page."));
            }
        }

        if (options.RegisterClassicContextMenu && _contextMenuRegistrar is not null)
        {
            var exePath = !string.IsNullOrWhiteSpace(options.AppExecutablePath)
                ? options.AppExecutablePath.Trim()
                : Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exePath))
            {
                ReportProgress(options.OnProgress, BootstrapStepKind.ApplyBaselines, "Registering single-select classic Explorer context menu...");
                var menuResult = await _contextMenuRegistrar.RegisterAsync(
                    exePath,
                    options.ContextMenuLabel,
                    cancellationToken).ConfigureAwait(false);
                if (menuResult.TryGetFailure(out var menuFailure))
                {
                    if (menuFailure.Code == WinRackErrorCode.Cancelled && cancellationToken.IsCancellationRequested)
                    {
                        return true;
                    }

                    warnings.Add(new BootstrapWarning(
                        BootstrapStepKind.ApplyBaselines,
                        menuFailure.Code,
                        $"Could not register classic Explorer context menu: {SanitizeMessage(menuFailure.Detail)}",
                        "You can toggle the classic context menu anytime from Settings."));
                }
                else
                {
                    _ = await _settingsStore.SetClassicContextMenuEnabledAsync(true, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        return false;
    }

    private async ValueTask<(bool Cancelled, HashSet<string> InstalledPackages)> ApplyOptionalTerminalKitAsync(
        BootstrapOptions options,
        bool scoopReady,
        List<BootstrapWarning> warnings,
        CancellationToken cancellationToken)
    {
        var installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (options.OptionalTerminalKitPackages is not { Count: > 0 })
        {
            return (false, installed);
        }

        var selected = options.OptionalTerminalKitPackages
            .Where(static p => !string.IsNullOrWhiteSpace(p))
            .Select(static p => p.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (selected.Length == 0)
        {
            return (false, installed);
        }

        if (!scoopReady || _terminalInfraInspector is null)
        {
            warnings.Add(new BootstrapWarning(
                BootstrapStepKind.ApplyBaselines,
                WinRackErrorCode.GeneralError,
                "Skipped optional terminal kit installation because Scoop or terminal installer is unavailable.",
                "Install optional terminal tools anytime from the Terminal Tools page."));
            return (false, installed);
        }

        ReportProgress(options.OnProgress, BootstrapStepKind.ApplyBaselines, "Installing selected optional terminal productivity kit...");
        var kitResult = await _terminalInfraInspector.InstallKitPackagesAsync(
            selected,
            options.OnOutputLine,
            cancellationToken).ConfigureAwait(false);
        if (kitResult.TryGetFailure(out var kitFailure))
        {
            if (kitFailure.Code == WinRackErrorCode.Cancelled && cancellationToken.IsCancellationRequested)
            {
                return (true, installed);
            }

            warnings.Add(new BootstrapWarning(
                BootstrapStepKind.ApplyBaselines,
                kitFailure.Code,
                $"Optional terminal kit installation reported an error: {SanitizeMessage(kitFailure.Detail)}",
                "You can retry installing missing components from the Terminal Tools page."));
            return (false, installed);
        }

        foreach (var pkg in selected)
        {
            installed.Add(pkg);
        }

        return (false, installed);
    }

    private async ValueTask<(bool Cancelled, bool Written)> ApplyManagedProfileAsync(
        BootstrapOptions options,
        bool vfoxReady,
        HashSet<string> installedKitPackages,
        List<BootstrapWarning> warnings,
        CancellationToken cancellationToken)
    {
        if (_managedProfileWriter is null)
        {
            return (false, false);
        }

        var writeVfox = options.AutoWriteVfoxProfile ?? options.AutoWriteManagedProfile;
        var writeTerminal = options.AutoWriteTerminalProfile ?? options.AutoWriteManagedProfile;
        if (!writeVfox && !writeTerminal)
        {
            return (false, false);
        }

        var includeVfox = writeVfox && options.EnableVfox && vfoxReady;
        var includeStarship = writeTerminal && installedKitPackages.Contains("starship");
        var includeZoxide = writeTerminal && installedKitPackages.Contains("zoxide");
        var includePsReadLine = options.AutoWriteTerminalProfile == true ||
            (options.AutoWriteTerminalProfile is null && writeTerminal && (includeVfox || includeStarship || includeZoxide));
        if (!includePsReadLine && !includeVfox && !includeStarship && !includeZoxide)
        {
            return (false, false);
        }

        // Apply a partial component patch so unselected domains (for example an existing managed vfox hook during a
        // terminal-only rerun, or existing terminal hooks during a vfox-only rerun) are preserved intact while fresh
        // profiles still receive only the enabled components.
        var patch = new ProfileSnippetPatch(
            IncludePsReadLine: includePsReadLine ? true : null,
            IncludeStarship: includeStarship ? true : null,
            IncludeVfox: includeVfox ? true : null,
            IncludeZoxide: includeZoxide ? true : null);

        ReportProgress(options.OnProgress, BootstrapStepKind.ApplyBaselines, "Writing WinRack managed block to PowerShell $PROFILE...");
        var writeResult = await _managedProfileWriter.UpdateManagedComponentsAsync(
            patch,
            ensureExecutionPolicy: true,
            cancellationToken).ConfigureAwait(false);
        if (writeResult.TryGetFailure(out var writeFailure))
        {
            if (writeFailure.Code == WinRackErrorCode.Cancelled && cancellationToken.IsCancellationRequested)
            {
                return (true, false);
            }

            warnings.Add(new BootstrapWarning(
                BootstrapStepKind.ApplyBaselines,
                writeFailure.Code,
                $"Could not update PowerShell $PROFILE: {SanitizeMessage(writeFailure.Detail)}",
                "You can configure PowerShell $PROFILE anytime from the Terminal Tools page."));
            return (false, false);
        }

        if (writeResult.TryGetSuccess(out var written) && !string.IsNullOrWhiteSpace(written.WarningMessage))
        {
            warnings.Add(new BootstrapWarning(
                BootstrapStepKind.ApplyBaselines,
                WinRackErrorCode.GeneralError,
                SanitizeMessage(written.WarningMessage)!,
                "Review PowerShell execution policy on the Terminal Tools page."));
        }

        return (false, true);
    }

    private static string? ValidateLocalNtfsDirectory(
        string? rawPath,
        string label,
        Func<string, (bool IsFixed, string? DriveFormat)> driveInspector,
        out string? normalizedPath)
    {
        normalizedPath = null;
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return null;
        }

        if (!LocalPathGuard.TryNormalizeLocalPath(rawPath, out var safePath))
        {
            return $"{label} must be a local drive-rooted path (UNC, device, relative, and network paths are not allowed).";
        }

        var root = Path.GetPathRoot(safePath);
        if (string.IsNullOrWhiteSpace(root))
        {
            return $"{label} must reference a valid local drive root.";
        }

        var (isFixed, driveFormat) = driveInspector(root);
        if (!isFixed || !string.Equals(driveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
        {
            return $"{label} must reside on a local fixed NTFS drive (junctions and symbolic links require NTFS).";
        }

        normalizedPath = safePath;
        return null;
    }

    private static (bool IsFixed, string? DriveFormat) InspectLocalDrive(string pathOrRoot)
    {
        try
        {
            var root = Path.GetPathRoot(pathOrRoot);
            if (string.IsNullOrWhiteSpace(root))
            {
                return (false, null);
            }

            var drive = new DriveInfo(root);
            if (!drive.IsReady || drive.DriveType != DriveType.Fixed)
            {
                return (false, null);
            }

            return (true, drive.DriveFormat);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or DriveNotFoundException)
        {
            return (false, null);
        }
    }

    private static string EnsureTrailingSeparator(string normalizedPath)
        => normalizedPath.EndsWith(Path.DirectorySeparatorChar)
            ? normalizedPath
            : normalizedPath + Path.DirectorySeparatorChar;

    private static bool TryBuildProxyEnvironment(
        string? transientProxyUrl,
        out IReadOnlyDictionary<string, string?>? proxyEnv,
        out string safeProxyDisplay,
        out string errorMessage)
    {
        proxyEnv = null;
        safeProxyDisplay = string.Empty;
        errorMessage = string.Empty;

        if (string.IsNullOrWhiteSpace(transientProxyUrl))
        {
            return true;
        }

        var trimmed = transientProxyUrl.Trim();
        if (trimmed.Any(static ch => char.IsWhiteSpace(ch) || char.IsControl(ch)) ||
            !Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            !SupportedProxySchemes.Contains(uri.Scheme))
        {
            errorMessage = "Transient proxy URL must be a clean HTTP, HTTPS, or SOCKS URI without whitespace or control characters.";
            return false;
        }

        proxyEnv = new Dictionary<string, string?>(4, StringComparer.OrdinalIgnoreCase)
        {
            ["HTTP_PROXY"] = trimmed,
            ["HTTPS_PROXY"] = trimmed,
            ["http_proxy"] = trimmed,
            ["https_proxy"] = trimmed,
        };

        var hostAndPort = uri.GetComponents(UriComponents.HostAndPort, UriFormat.UriEscaped);
        safeProxyDisplay = string.IsNullOrEmpty(uri.UserInfo)
            ? $"{uri.Scheme}://{hostAndPort}"
            : $"{uri.Scheme}://***@{hostAndPort}";
        return true;
    }

    private static string? SanitizeMessage(string? detail)
        => detail is null
            ? null
            : SupportBundleExporter.RedactCredentialsIncludingTokenUserInfo(detail);

    private static void ReportProgress(
        Action<BootstrapStepProgress>? callback,
        BootstrapStepKind step,
        string message)
        => callback?.Invoke(new BootstrapStepProgress(step, SanitizeMessage(message) ?? string.Empty));

    private enum ElevatedAttemptOutcome
    {
        NotNeededOrSucceeded = 0,
        ElevationDenied = 1,
        OtherWarning = 2,
        Cancelled = 3,
    }

    private sealed record Step4Outcome(
        bool Cancelled,
        bool ManagedProfileWritten,
        bool UnifiedProxySynced,
        BootstrapStepResult Result)
    {
        public static Step4Outcome CancelledOutcome { get; } = new(
            Cancelled: true,
            ManagedProfileWritten: false,
            UnifiedProxySynced: false,
            Result: new BootstrapStepResult(BootstrapStepKind.ApplyBaselines, BootstrapStepStatus.Failed, "Cancelled.", WinRackErrorCode.Cancelled));
    }

    private sealed record PrerequisitesOutcome(
        bool Cancelled,
        bool UacDenied,
        bool VfoxReady,
        bool VfoxDegraded,
        BootstrapStepResult Result)
    {
        public static PrerequisitesOutcome CancelledOutcome { get; } = new(
            Cancelled: true,
            UacDenied: false,
            VfoxReady: false,
            VfoxDegraded: true,
            Result: new BootstrapStepResult(BootstrapStepKind.PrerequisitesAndVfox, BootstrapStepStatus.Failed, "Cancelled.", WinRackErrorCode.Cancelled));
    }
}
