using System.Collections.ObjectModel;
using System.Globalization;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Launcher.Models;
using ChonkyBird.WinRack.Core.Launcher.Registry;
using ChonkyBird.WinRack.Core.Launcher.Services;
using ChonkyBird.WinRack.Core.Orchestration.Diagnostics;
using ChonkyBird.WinRack.Core.Orchestration.Proxy;
using ChonkyBird.WinRack.Core.Orchestration.Terminal;
using ChonkyBird.WinRack.Core.Orchestration.Updates;
using ChonkyBird.WinRack.Core.Scoop.Checkup;
using ChonkyBird.WinRack.Core.Scoop.Execution;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Core.Scoop.Scanner;
using ChonkyBird.WinRack.Core.Vfox.Abstractions;
using ChonkyBird.WinRack.Core.Vfox.Config;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Core.Vfox.Paths;
using ChonkyBird.WinRack.Core.Vfox.ProjectExport;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.ViewModels.Apps;
using ChonkyBird.WinRack.Presentation.ViewModels.Sdks;
using ChonkyBird.WinRack.Presentation.ViewModels.Settings;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;
using ChonkyBird.WinRack.Presentation.ViewModels.Terminal;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ChonkyBird.WinRack.Presentation.ViewModels.Overview;

/// <summary>
/// Severity classification for actionable workstation notices displayed on the Overview page.
/// </summary>
public enum OverviewAttentionSeverity
{
    /// <summary>
    /// Informational suggestion or available update.
    /// </summary>
    Info = 0,

    /// <summary>
    /// Warning condition requiring attention (for example proxy mismatch or Checkup warning).
    /// </summary>
    Warning = 1,

    /// <summary>
    /// Error condition (for example broken shortcuts or Checkup failure).
    /// </summary>
    Error = 2,
}

/// <summary>
/// Represents an actionable attention item on the Overview dashboard linking directly to its remediation page.
/// </summary>
/// <param name="Title">Concise issue or update headline.</param>
/// <param name="Subtitle">Supporting diagnostic detail.</param>
/// <param name="Severity">Visual severity classification.</param>
/// <param name="TargetPage">Destination shell page key.</param>
/// <param name="TargetParameter">Optional typed deep-link navigation payload.</param>
/// <param name="ActionLabel">Localized call-to-action button label.</param>
/// <param name="RequiresElevation"><see langword="true"/> when fixing this item requires Administrator elevation (UAC).</param>
public sealed record OverviewAttentionItem(
    string Title,
    string Subtitle,
    OverviewAttentionSeverity Severity,
    AppPageKey TargetPage,
    object? TargetParameter,
    string ActionLabel,
    bool RequiresElevation = false);

/// <summary>
/// Represents an installed <c>vfox</c> runtime chip surfaced on the Overview dashboard.
/// </summary>
/// <param name="SdkName">SDK identifier (for example <c>nodejs</c> or <c>java</c>).</param>
/// <param name="ActiveVersion">Active global version or installed indicator.</param>
/// <param name="InstalledCount">Total locally installed versions for this SDK.</param>
public sealed record OverviewRuntimeChip(
    string SdkName,
    string ActiveVersion,
    int InstalledCount);

/// <summary>
/// Represents a selectable version choice in an Overview global SDK quick-switcher combo box.
/// </summary>
/// <param name="VersionValue">Concrete version identifier, or <see langword="null"/> to unset the global version (<c>vfox unuse -g</c>).</param>
/// <param name="DisplayLabel">Human-readable label rendered in the drop-down list.</param>
public sealed record OverviewSdkVersionOption(
    string? VersionValue,
    string DisplayLabel);

/// <summary>
/// Represents a single installed SDK tile in the Overview global quick-switcher grid (<c>vfox use -g</c>).
/// </summary>
public sealed partial class OverviewSdkQuickSwitchItem : ObservableObject
{
    /// <summary>
    /// Initializes a new <see cref="OverviewSdkQuickSwitchItem"/>.
    /// </summary>
    /// <param name="sdkName">SDK plugin identifier (for example <c>nodejs</c> or <c>python</c>).</param>
    /// <param name="activeGlobalVersion">Currently active global version, or <see langword="null"/> when unset.</param>
    /// <param name="activeBadgeText">Compact badge label shown on the tile header (for example <c>v20.11.0</c> or localized unset text).</param>
    /// <param name="versionOptions">Selectable options including unset and all locally installed versions.</param>
    /// <param name="selectedOption">Initial option matching <paramref name="activeGlobalVersion"/>.</param>
    /// <param name="comboAccessibleName">Localized UI Automation name for the version selector.</param>
    /// <param name="isInteractionEnabled"><see langword="true"/> when switching versions is currently allowed.</param>
    public OverviewSdkQuickSwitchItem(
        string sdkName,
        string? activeGlobalVersion,
        string activeBadgeText,
        IReadOnlyList<OverviewSdkVersionOption> versionOptions,
        OverviewSdkVersionOption selectedOption,
        string comboAccessibleName,
        bool isInteractionEnabled = true)
    {
        SdkName = sdkName;
        ActiveGlobalVersion = activeGlobalVersion;
        ActiveBadgeText = activeBadgeText;
        VersionOptions = versionOptions;
        SelectedOption = selectedOption;
        ComboAccessibleName = comboAccessibleName;
        IsInteractionEnabled = isInteractionEnabled;
    }

    /// <summary>
    /// Gets the SDK plugin identifier.
    /// </summary>
    public string SdkName { get; }

    /// <summary>
    /// Gets the currently active global version, or <see langword="null"/> when unset.
    /// </summary>
    public string? ActiveGlobalVersion { get; }

    /// <summary>
    /// Gets the compact badge label shown on the tile header.
    /// </summary>
    public string ActiveBadgeText { get; }

    /// <summary>
    /// Gets selectable options including unset and all locally installed versions.
    /// </summary>
    public IReadOnlyList<OverviewSdkVersionOption> VersionOptions { get; }

    /// <summary>
    /// Gets the authoritative option matching <see cref="ActiveGlobalVersion"/>.
    /// </summary>
    public OverviewSdkVersionOption SelectedOption { get; }

    /// <summary>
    /// Gets the localized UI Automation name for the version selector.
    /// </summary>
    public string ComboAccessibleName { get; }

    /// <summary>
    /// Gets or sets a value indicating whether the tile's version selector is currently interactive.
    /// </summary>
    [ObservableProperty]
    public partial bool IsInteractionEnabled { get; set; }

    /// <summary>
    /// Gets a value indicating whether a global version is currently active for this SDK.
    /// </summary>
    public bool HasActiveGlobal => !string.IsNullOrWhiteSpace(ActiveGlobalVersion);
}

/// <summary>
/// Command payload requesting a global <c>vfox</c> SDK version switch or unset from the Overview dashboard.
/// </summary>
/// <param name="SdkName">Target SDK plugin identifier.</param>
/// <param name="TargetVersion">Desired global version, or <see langword="null"/> to run <c>vfox unuse -g</c>.</param>
public sealed record OverviewSdkSwitchRequest(
    string SdkName,
    string? TargetVersion);

/// <summary>
/// Strictly offline-first workstation Overview cockpit ViewModel aggregating local Scoop apps, <c>vfox</c> SDKs,
/// Win+R quick launch shortcuts, Checkup/PATH health, and terminal readiness with zero startup network calls.
/// Explicit user actions can sync Scoop buckets, update apps with P1 occupancy coordination, switch global SDK
/// versions (<c>vfox use -g</c>), export <c>.vfox.toml</c>, or launch WinRack P2 detached self-update.
/// </summary>
public sealed partial class OverviewViewModel : ObservableObject, IDisposable
{
    private readonly ScoopWorkspaceStore _scoopWorkspaceStore;
    private readonly IVfoxPathResolver _vfoxPathResolver;
    private readonly IVfoxService _vfoxService;
    private readonly IShortcutCatalogService _shortcutCatalogService;
    private readonly ICheckupEngine _checkupEngine;
    private readonly IPathConflictAnalyzer _pathConflictAnalyzer;
    private readonly IUnifiedProxyService _unifiedProxyService;
    private readonly WinRackSettingsStore _settingsStore;
    private readonly INavigationService _navigationService;
    private readonly ErrorCodeLocalizer _errorCodeLocalizer;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly ITerminalInfraInspector? _terminalInfraInspector;
    private readonly IDetachedSelfUpdateLauncher? _selfUpdateLauncher;
    private readonly IDialogService? _dialogService;
    private readonly TaskDrawerViewModel? _taskDrawer;
    private readonly IAppLifetimeService? _appLifetimeService;
    private readonly IScoopCommandExecutor? _scoopCommandExecutor;
    private readonly IAppUpdateCoordinator? _updateCoordinator;
    private readonly IUserPathRegistrar? _userPathRegistrar;
    private readonly VfoxConfigStore? _vfoxConfigStore;
    private readonly IVfoxTomlGenerator? _tomlGenerator;
    private readonly IFilePickerService? _filePickerService;
    private readonly IClipboardService? _clipboardService;
    private readonly Func<bool> _isProcessElevated;
    private readonly Lock _loadSync = new();
    private readonly bool _isInitializing;

    private IReadOnlyList<VfoxInstalledSdk> _cachedSdks = [];
    private IReadOnlyList<VfoxAliasEntry> _cachedAliases = [];
    private IReadOnlyList<ScoopInstalledApp> _cachedAllInstalledApps = [];
    private DetachedSelfUpdateEligibility? _selfUpdateEligibility;
    private string? _selfUpdateCurrentVersion;
    private string? _selfUpdateLatestVersion;
    private CancellationTokenSource? _loadCts;
    private long _loadGeneration;
    private bool _disposed;

    /// <summary>
    /// Initializes a new <see cref="OverviewViewModel"/>.
    /// </summary>
    public OverviewViewModel(
        ScoopWorkspaceStore scoopWorkspaceStore,
        IVfoxPathResolver vfoxPathResolver,
        IVfoxService vfoxService,
        IShortcutCatalogService shortcutCatalogService,
        ICheckupEngine checkupEngine,
        IPathConflictAnalyzer pathConflictAnalyzer,
        IUnifiedProxyService unifiedProxyService,
        WinRackSettingsStore settingsStore,
        INavigationService navigationService,
        ErrorCodeLocalizer errorCodeLocalizer,
        IUiDispatcher uiDispatcher,
        ITerminalInfraInspector? terminalInfraInspector = null,
        IDetachedSelfUpdateLauncher? selfUpdateLauncher = null,
        IDialogService? dialogService = null,
        TaskDrawerViewModel? taskDrawer = null,
        IAppLifetimeService? appLifetimeService = null,
        IScoopCommandExecutor? scoopCommandExecutor = null,
        IAppUpdateCoordinator? updateCoordinator = null,
        IUserPathRegistrar? userPathRegistrar = null,
        VfoxConfigStore? vfoxConfigStore = null,
        IVfoxTomlGenerator? tomlGenerator = null,
        IFilePickerService? filePickerService = null,
        IClipboardService? clipboardService = null,
        Func<bool>? isProcessElevated = null)
    {
        ArgumentNullException.ThrowIfNull(scoopWorkspaceStore);
        ArgumentNullException.ThrowIfNull(vfoxPathResolver);
        ArgumentNullException.ThrowIfNull(vfoxService);
        ArgumentNullException.ThrowIfNull(shortcutCatalogService);
        ArgumentNullException.ThrowIfNull(checkupEngine);
        ArgumentNullException.ThrowIfNull(pathConflictAnalyzer);
        ArgumentNullException.ThrowIfNull(unifiedProxyService);
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(navigationService);
        ArgumentNullException.ThrowIfNull(errorCodeLocalizer);
        ArgumentNullException.ThrowIfNull(uiDispatcher);

        _scoopWorkspaceStore = scoopWorkspaceStore;
        _vfoxPathResolver = vfoxPathResolver;
        _vfoxService = vfoxService;
        _shortcutCatalogService = shortcutCatalogService;
        _checkupEngine = checkupEngine;
        _pathConflictAnalyzer = pathConflictAnalyzer;
        _unifiedProxyService = unifiedProxyService;
        _settingsStore = settingsStore;
        _navigationService = navigationService;
        _errorCodeLocalizer = errorCodeLocalizer;
        _uiDispatcher = uiDispatcher;
        _terminalInfraInspector = terminalInfraInspector;
        _selfUpdateLauncher = selfUpdateLauncher;
        _dialogService = dialogService;
        _taskDrawer = taskDrawer;
        _appLifetimeService = appLifetimeService;
        _scoopCommandExecutor = scoopCommandExecutor;
        _updateCoordinator = updateCoordinator;
        _userPathRegistrar = userPathRegistrar;
        _vfoxConfigStore = vfoxConfigStore;
        _tomlGenerator = tomlGenerator;
        _filePickerService = filePickerService;
        _clipboardService = clipboardService;
        _isProcessElevated = isProcessElevated ?? (static () => Environment.IsPrivilegedProcess);

        _isInitializing = true;
        IsLoading = false;
        IsBusy = false;
        ErrorBanner = null;
        StatusMessage = null;
        ScoopDetected = false;
        ScoopRootDisplay = string.Empty;
        InstalledAppsCount = 0;
        UpdatableAppsCount = 0;
        NormalUpdatableAppsCount = 0;
        HeldAppsCount = 0;
        BucketsCount = 0;
        StorageSummaryDisplay = string.Empty;
        VfoxDetected = false;
        VfoxVersionDisplay = string.Empty;
        VfoxPathModeDisplay = string.Empty;
        InstalledSdksCount = 0;
        ActiveGlobalSdksCount = 0;
        InstalledSdkVersionsCount = 0;
        ShortcutsCount = 0;
        HealthyShortcutsCount = 0;
        BrokenShortcutsCount = 0;
        IsRunPathRegistered = false;
        CheckupPassedCount = 0;
        CheckupTotalCount = 0;
        PendingCheckupIssuesCount = 0;
        PathConflictsCount = 0;
        HealthIssuesCount = 0;
        IsHealthy = true;
        IsProxyEnabled = false;
        IsProxyAligned = true;
        ProxyStatusSummary = string.Empty;
        ProxyEndpointDisplay = null;
        HasTerminalStatus = false;
        IsTerminalReady = true;
        TerminalStatusSummary = string.Empty;
        WtPillText = string.Empty;
        WtPillReady = false;
        PwshPillText = string.Empty;
        PwshPillReady = false;
        ScoopPillText = string.Empty;
        ScoopPillReady = false;
        VfoxPillText = string.Empty;
        VfoxPillReady = false;
        HasSelfUpdateAvailable = false;
        HasManualWinRackUpdateAvailable = false;
        SelfUpdateSummary = string.Empty;
        HasAttentionItems = false;
        HasActiveRuntimes = false;
        HasNormalUpdatableApps = false;
        _isInitializing = false;
    }

    /// <summary>
    /// Gets a value indicating whether an offline workstation refresh is currently in progress.
    /// </summary>
    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    /// <summary>
    /// Gets a value indicating whether a user-initiated write operation (sync, update, or SDK switch) is executing.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SyncBucketsCommand))]
    [NotifyCanExecuteChangedFor(nameof(UpdateSingleAppCommand))]
    [NotifyCanExecuteChangedFor(nameof(UpdateAllAppsCommand))]
    [NotifyCanExecuteChangedFor(nameof(SwitchGlobalSdkVersionCommand))]
    public partial bool IsBusy { get; set; }

    /// <summary>
    /// Gets an optional error banner message if loading or an action failed.
    /// </summary>
    [ObservableProperty]
    public partial string? ErrorBanner { get; set; }

    /// <summary>
    /// Gets a value indicating whether <see cref="ErrorBanner"/> is non-empty.
    /// </summary>
    public bool HasErrorBanner => !string.IsNullOrWhiteSpace(ErrorBanner);

    /// <summary>
    /// Gets an optional status confirmation message after a user action completes.
    /// </summary>
    [ObservableProperty]
    public partial string? StatusMessage { get; set; }

    /// <summary>
    /// Gets a value indicating whether <see cref="StatusMessage"/> is non-empty.
    /// </summary>
    public bool HasStatusMessage => !string.IsNullOrWhiteSpace(StatusMessage);

    /// <summary>
    /// Gets a value indicating whether a local Scoop installation was detected.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SyncBucketsCommand))]
    public partial bool ScoopDetected { get; set; }

    /// <summary>
    /// Gets the resolved Scoop user root path display string.
    /// </summary>
    [ObservableProperty]
    public partial string ScoopRootDisplay { get; set; }

    /// <summary>
    /// Gets the total number of installed Scoop applications (User and Global).
    /// </summary>
    [ObservableProperty]
    public partial int InstalledAppsCount { get; set; }

    /// <summary>
    /// Gets the count of unheld Scoop applications with newer local catalog versions (including WinRack itself).
    /// </summary>
    [ObservableProperty]
    public partial int UpdatableAppsCount { get; set; }

    /// <summary>
    /// Gets the count of regular unheld updatable Scoop applications (excluding WinRack itself).
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UpdateAllAppsCommand))]
    public partial int NormalUpdatableAppsCount { get; set; }

    /// <summary>
    /// Gets the count of Scoop applications currently pinned via <c>scoop hold</c>.
    /// </summary>
    [ObservableProperty]
    public partial int HeldAppsCount { get; set; }

    /// <summary>
    /// Gets the count of local Scoop buckets.
    /// </summary>
    [ObservableProperty]
    public partial int BucketsCount { get; set; }

    /// <summary>
    /// Gets a concise localized summary of reclaimable Scoop cache and old-version directories.
    /// </summary>
    [ObservableProperty]
    public partial string StorageSummaryDisplay { get; set; }

    /// <summary>
    /// Gets a value indicating whether a local <c>vfox</c> installation was detected.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SwitchGlobalSdkVersionCommand))]
    public partial bool VfoxDetected { get; set; }

    /// <summary>
    /// Gets the resolved <c>vfox</c> status or version label.
    /// </summary>
    [ObservableProperty]
    public partial string VfoxVersionDisplay { get; set; }

    /// <summary>
    /// Gets the configured <c>vfox</c> <c>path.mode</c> badge label (for example <c>path.mode: baseline</c>).
    /// </summary>
    [ObservableProperty]
    public partial string VfoxPathModeDisplay { get; set; }

    /// <summary>
    /// Gets the count of installed <c>vfox</c> SDK plugins.
    /// </summary>
    [ObservableProperty]
    public partial int InstalledSdksCount { get; set; }

    /// <summary>
    /// Gets the count of installed SDK plugins that currently have an active global version.
    /// </summary>
    [ObservableProperty]
    public partial int ActiveGlobalSdksCount { get; set; }

    /// <summary>
    /// Gets the total count of installed SDK versions across all plugins.
    /// </summary>
    [ObservableProperty]
    public partial int InstalledSdkVersionsCount { get; set; }

    /// <summary>
    /// Gets the total count of registered Win+R launcher shortcuts.
    /// </summary>
    [ObservableProperty]
    public partial int ShortcutsCount { get; set; }

    /// <summary>
    /// Gets the count of healthy Win+R shortcuts.
    /// </summary>
    [ObservableProperty]
    public partial int HealthyShortcutsCount { get; set; }

    /// <summary>
    /// Gets the count of broken or out-of-sync Win+R shortcuts.
    /// </summary>
    [ObservableProperty]
    public partial int BrokenShortcutsCount { get; set; }

    /// <summary>
    /// Gets a value indicating whether WinRack's <c>run/</c> directory is currently registered on user <c>PATH</c>.
    /// </summary>
    [ObservableProperty]
    public partial bool IsRunPathRegistered { get; set; }

    /// <summary>
    /// Gets the count of passing CheckupEngine rules.
    /// </summary>
    [ObservableProperty]
    public partial int CheckupPassedCount { get; set; }

    /// <summary>
    /// Gets the total count of active CheckupEngine rules evaluated.
    /// </summary>
    [ObservableProperty]
    public partial int CheckupTotalCount { get; set; }

    /// <summary>
    /// Gets the count of non-dismissed CheckupEngine warnings and errors.
    /// </summary>
    [ObservableProperty]
    public partial int PendingCheckupIssuesCount { get; set; }

    /// <summary>
    /// Gets the count of non-ignored executable <c>PATH</c> shadow conflicts.
    /// </summary>
    [ObservableProperty]
    public partial int PathConflictsCount { get; set; }

    /// <summary>
    /// Gets the combined count of active health issues (Checkup warnings/errors plus PATH conflicts).
    /// </summary>
    [ObservableProperty]
    public partial int HealthIssuesCount { get; set; }

    /// <summary>
    /// Gets a value indicating whether no active health issues were detected.
    /// </summary>
    [ObservableProperty]
    public partial bool IsHealthy { get; set; }

    /// <summary>
    /// Gets a value indicating whether either Scoop or <c>vfox</c> currently has proxy enabled.
    /// </summary>
    [ObservableProperty]
    public partial bool IsProxyEnabled { get; set; }

    /// <summary>
    /// Gets a value indicating whether Scoop and <c>vfox</c> proxy settings are aligned.
    /// </summary>
    [ObservableProperty]
    public partial bool IsProxyAligned { get; set; }

    /// <summary>
    /// Gets a localized summary of the current Scoop + <c>vfox</c> unified proxy state.
    /// </summary>
    [ObservableProperty]
    public partial string ProxyStatusSummary { get; set; }

    /// <summary>
    /// Gets the secret-redacted active or saved proxy endpoint display text, if configured.
    /// </summary>
    [ObservableProperty]
    public partial string? ProxyEndpointDisplay { get; set; }

    /// <summary>
    /// Gets a value indicating whether terminal infrastructure inspection data is available.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WtPillMissing))]
    [NotifyPropertyChangedFor(nameof(WtPillUnavailable))]
    [NotifyPropertyChangedFor(nameof(PwshPillMissing))]
    [NotifyPropertyChangedFor(nameof(PwshPillUnavailable))]
    public partial bool HasTerminalStatus { get; set; }

    /// <summary>
    /// Gets a value indicating whether both Windows Terminal and PowerShell 7 are detected locally.
    /// </summary>
    [ObservableProperty]
    public partial bool IsTerminalReady { get; set; }

    /// <summary>
    /// Gets a localized summary of Windows Terminal, PowerShell 7, and terminal kit readiness.
    /// </summary>
    [ObservableProperty]
    public partial string TerminalStatusSummary { get; set; }

    /// <summary>
    /// Gets the compact Windows Terminal status badge displayed in the top readiness strip.
    /// </summary>
    [ObservableProperty]
    public partial string WtPillText { get; set; }

    /// <summary>
    /// Gets a value indicating whether Windows Terminal is installed locally.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WtPillMissing))]
    public partial bool WtPillReady { get; set; }

    /// <summary>
    /// Gets a value indicating whether terminal probing succeeded and confirmed Windows Terminal is not installed.
    /// </summary>
    public bool WtPillMissing => HasTerminalStatus && !WtPillReady;

    /// <summary>
    /// Gets a value indicating whether terminal probing failed or is unavailable.
    /// </summary>
    public bool WtPillUnavailable => !HasTerminalStatus;

    /// <summary>
    /// Gets the compact PowerShell 7 status badge displayed in the top readiness strip.
    /// </summary>
    [ObservableProperty]
    public partial string PwshPillText { get; set; }

    /// <summary>
    /// Gets a value indicating whether PowerShell 7 is installed locally.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PwshPillMissing))]
    public partial bool PwshPillReady { get; set; }

    /// <summary>
    /// Gets a value indicating whether terminal probing succeeded and confirmed PowerShell 7 is not installed.
    /// </summary>
    public bool PwshPillMissing => HasTerminalStatus && !PwshPillReady;

    /// <summary>
    /// Gets a value indicating whether PowerShell 7 probing failed or is unavailable.
    /// </summary>
    public bool PwshPillUnavailable => !HasTerminalStatus;

    /// <summary>
    /// Gets the compact Scoop root status badge displayed in the top readiness strip.
    /// </summary>
    [ObservableProperty]
    public partial string ScoopPillText { get; set; }

    /// <summary>
    /// Gets a value indicating whether Scoop is detected locally.
    /// </summary>
    [ObservableProperty]
    public partial bool ScoopPillReady { get; set; }

    /// <summary>
    /// Gets the compact <c>vfox</c> status badge displayed in the top readiness strip.
    /// </summary>
    [ObservableProperty]
    public partial string VfoxPillText { get; set; }

    /// <summary>
    /// Gets a value indicating whether <c>vfox</c> is detected locally.
    /// </summary>
    [ObservableProperty]
    public partial bool VfoxPillReady { get; set; }

    /// <summary>
    /// Gets a value indicating whether Scoop detected an update for WinRack itself and detached self-update is eligible.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAnyWinRackUpdateAvailable))]
    public partial bool HasSelfUpdateAvailable { get; set; }

    /// <summary>
    /// Gets a value indicating whether Scoop detected an update for WinRack itself but detached self-update is unavailable,
    /// requiring a manual external terminal update.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAnyWinRackUpdateAvailable))]
    public partial bool HasManualWinRackUpdateAvailable { get; set; }

    /// <summary>
    /// Gets a value indicating whether a WinRack self-update is available via either detached or manual update flow.
    /// </summary>
    public bool HasAnyWinRackUpdateAvailable => HasSelfUpdateAvailable || HasManualWinRackUpdateAvailable;

    /// <summary>
    /// Gets a localized summary describing the available WinRack detached self-update transition.
    /// </summary>
    [ObservableProperty]
    public partial string SelfUpdateSummary { get; set; }

    /// <summary>
    /// Gets a value indicating whether <see cref="AttentionItems"/> contains at least one item.
    /// </summary>
    [ObservableProperty]
    public partial bool HasAttentionItems { get; set; }

    /// <summary>
    /// Gets a value indicating whether <see cref="ActiveRuntimes"/> contains at least one SDK chip.
    /// </summary>
    [ObservableProperty]
    public partial bool HasActiveRuntimes { get; set; }

    /// <summary>
    /// Gets a value indicating whether <see cref="NormalUpdatableApps"/> contains at least one regular updatable app.
    /// </summary>
    [ObservableProperty]
    public partial bool HasNormalUpdatableApps { get; set; }

    /// <summary>
    /// Gets a value indicating whether the <c>.vfox.toml</c> export workflow is available on this ViewModel.
    /// </summary>
    public bool CanExportVfoxToml => _tomlGenerator is not null && _filePickerService is not null && _taskDrawer is not null;

    /// <summary>
    /// Gets a value indicating whether the read-only Windows Terminal snippet dialog can be opened.
    /// </summary>
    public bool CanOpenWtSnippet => _dialogService is not null && _clipboardService is not null;

    /// <summary>
    /// Gets installed <c>vfox</c> SDK runtime chips displayed on the Overview dashboard.
    /// </summary>
    public ObservableCollection<OverviewRuntimeChip> ActiveRuntimes { get; } = [];

    /// <summary>
    /// Gets installed SDK quick-switcher cards bound to the 4-column <c>vfox use -g</c> section.
    /// </summary>
    public ObservableCollection<OverviewSdkQuickSwitchItem> SdkQuickSwitchers { get; } = [];

    /// <summary>
    /// Gets regular unheld updatable Scoop applications (excluding WinRack itself) displayed in the left feed.
    /// </summary>
    public ObservableCollection<ScoopInstalledApp> NormalUpdatableApps { get; } = [];

    /// <summary>
    /// Gets actionable workstation attention items linking directly to target pages.
    /// </summary>
    public ObservableCollection<OverviewAttentionItem> AttentionItems { get; } = [];

    /// <summary>
    /// Creates an initialized <see cref="ExportVfoxTomlViewModel"/> seeded with current installed SDKs and aliases.
    /// </summary>
    /// <returns>Configured export dialog ViewModel, or <see langword="null"/> when export services are not wired.</returns>
    public ExportVfoxTomlViewModel? CreateExportTomlDialogViewModel()
    {
        if (_tomlGenerator is null || _filePickerService is null || _taskDrawer is null)
        {
            return null;
        }

        return new ExportVfoxTomlViewModel(
            _cachedSdks,
            _cachedAliases,
            _tomlGenerator,
            _filePickerService,
            _errorCodeLocalizer,
            _uiDispatcher,
            _taskDrawer);
    }

    /// <summary>
    /// Records a localized completion banner after a successful <c>.vfox.toml</c> export.
    /// </summary>
    /// <param name="result">Persisted TOML generation outcome.</param>
    public void ReportExportSuccess(VfoxTomlGenerationResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        ErrorBanner = null;
        StatusMessage = _errorCodeLocalizer.Localization.FormatOrFallback(
            "Sdks_Status_TomlExported",
            $"Exported {result.ResolvedTools.Count} exact SDK versions to {result.TargetFilePath}.",
            result.ResolvedTools.Count,
            result.TargetFilePath);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_loadSync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Interlocked.Increment(ref _loadGeneration);
            if (_loadCts is { } activeCts)
            {
                _loadCts = null;
                activeCts.Cancel();
            }
        }
    }

    partial void OnIsBusyChanged(bool value)
    {
        if (!_isInitializing)
        {
            UpdateSdkQuickSwitcherInteractionState();
        }
    }

    partial void OnVfoxDetectedChanged(bool value)
    {
        if (!_isInitializing)
        {
            UpdateSdkQuickSwitcherInteractionState();
        }
    }

    partial void OnErrorBannerChanged(string? value)
    {
        if (!_isInitializing)
        {
            OnPropertyChanged(nameof(HasErrorBanner));
        }
    }

    partial void OnStatusMessageChanged(string? value)
    {
        if (!_isInitializing)
        {
            OnPropertyChanged(nameof(HasStatusMessage));
        }
    }

    private void UpdateSdkQuickSwitcherInteractionState()
    {
        var enabled = !IsBusy && VfoxDetected;
        foreach (var tile in SdkQuickSwitchers)
        {
            tile.IsInteractionEnabled = enabled;
        }
    }

    /// <summary>
    /// Loads the Overview dashboard using strictly local offline scans (reusing cached Scoop workspace if available).
    /// </summary>
    [RelayCommand]
    private Task LoadAsync(CancellationToken cancellationToken = default)
        => LoadCoreAsync(forceRefresh: false, cancellationToken);

    /// <summary>
    /// Forces a fresh offline scan across Scoop, <c>vfox</c>, Win+R shortcuts, CheckupEngine, PATH conflicts, and terminal readiness.
    /// </summary>
    [RelayCommand]
    private Task RefreshAsync(CancellationToken cancellationToken = default)
        => LoadCoreAsync(forceRefresh: true, cancellationToken);

    private bool CanSyncBuckets() => !IsBusy && ScoopDetected && _scoopCommandExecutor is not null && _taskDrawer is not null;

    [RelayCommand(CanExecute = nameof(CanSyncBuckets))]
    private async Task SyncBucketsAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || _scoopCommandExecutor is null || _taskDrawer is null)
        {
            return;
        }

        await SetBusyAsync(true, clearMessages: true).ConfigureAwait(false);
        try
        {
            var title = _errorCodeLocalizer.Localization.GetStringOrFallback(
                "Task_SyncBucketsTitle",
                "Syncing Scoop buckets");
            var argsResult = ScoopCommandBuilder.BuildUpdateArgs();
            var catalogRefreshed = false;
            string? runnerError = null;
            var ok = await ScoopCommandTaskRunner.ExecuteWriteAndRefreshAsync(
                _taskDrawer,
                _scoopCommandExecutor,
                _scoopWorkspaceStore,
                _settingsStore,
                _uiDispatcher,
                _errorCodeLocalizer,
                title,
                argsResult,
                refreshAfterSuccess: true,
                forceRefreshCatalog: true,
                () => _disposed,
                error =>
                {
                    runnerError = error;
                    ErrorBanner = error;
                },
                _ => catalogRefreshed = true,
                cancellationToken).ConfigureAwait(false);

            if (ok && !_disposed)
            {
                if (catalogRefreshed && string.IsNullOrWhiteSpace(runnerError))
                {
                    await LoadCoreAsync(forceRefresh: false, cancellationToken).ConfigureAwait(false);
                    await _uiDispatcher.EnqueueAsync(() =>
                    {
                        if (!_disposed && string.IsNullOrWhiteSpace(ErrorBanner))
                        {
                            StatusMessage = _errorCodeLocalizer.Localization.GetStringOrFallback(
                                "Overview_Status_BucketsSynced",
                                "Synced local Scoop bucket catalogs.");
                        }
                    }).ConfigureAwait(false);
                }
                else
                {
                    var detail = string.IsNullOrWhiteSpace(runnerError)
                        ? _errorCodeLocalizer.FormatFailure(new WinRackFailure(WinRackErrorCode.GeneralError))
                        : runnerError;
                    var staleNotice = _errorCodeLocalizer.Localization.FormatOrFallback(
                        "Overview_Error_BucketsSyncedStaleCatalog",
                        $"Scoop buckets synced, but reloading the local catalog failed (displayed apps may be stale): {detail}",
                        detail);
                    await _uiDispatcher.EnqueueAsync(() =>
                    {
                        if (!_disposed)
                        {
                            StatusMessage = null;
                            ErrorBanner = staleNotice;
                        }
                    }).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation triggered on page unload or window close.
        }
        finally
        {
            await SetBusyAsync(false, clearMessages: false).ConfigureAwait(false);
        }
    }

    private bool CanUpdateSingleApp(ScoopInstalledApp? app)
        => !IsBusy && app is not null && !app.IsBroken && !app.IsHeld && app.HasUpdate &&
           (_updateCoordinator is not null || _scoopCommandExecutor is not null) &&
           _taskDrawer is not null;

    [RelayCommand(CanExecute = nameof(CanUpdateSingleApp))]
    private async Task UpdateSingleAppAsync(ScoopInstalledApp? app, CancellationToken cancellationToken = default)
    {
        if (_disposed || app is null || _taskDrawer is null)
        {
            return;
        }

        if (app.Scope == ScoopScope.Global && !_isProcessElevated())
        {
            var deniedMessage = _errorCodeLocalizer.Localization.GetStringOrFallback(
                "Apps_GlobalUpdateRequiresElevation",
                "Updating global Scoop packages requires running WinRack or an external terminal as Administrator.");
            await _uiDispatcher.EnqueueAsync(() => ErrorBanner = deniedMessage).ConfigureAwait(false);
            return;
        }

        await SetBusyAsync(true, clearMessages: true).ConfigureAwait(false);
        try
        {
            var outcome = await ExecuteCoordinatedUpdatesAsync([app], cancellationToken).ConfigureAwait(false);
            if (outcome.UpdatedAny && !_disposed)
            {
                await LoadCoreAsync(forceRefresh: !outcome.WorkspaceAlreadyRefreshed, cancellationToken).ConfigureAwait(false);
            }

            if (!_disposed)
            {
                await _uiDispatcher.EnqueueAsync(() =>
                {
                    if (_disposed)
                    {
                        return;
                    }

                    if (outcome.HadFailures)
                    {
                        StatusMessage = null;
                        if (!string.IsNullOrWhiteSpace(outcome.ErrorMessage))
                        {
                            ErrorBanner = outcome.ErrorMessage;
                        }
                    }
                    else if (outcome.UpdatedAny && string.IsNullOrWhiteSpace(ErrorBanner))
                    {
                        StatusMessage = _errorCodeLocalizer.Localization.FormatOrFallback(
                            "Overview_Status_AppUpdated",
                            $"Updated {app.Name}.",
                            app.Name);
                    }
                }).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation triggered on page unload or window close.
        }
        finally
        {
            await SetBusyAsync(false, clearMessages: false).ConfigureAwait(false);
        }
    }

    private bool CanUpdateAllApps()
        => !IsBusy && NormalUpdatableAppsCount > 0 &&
           (_updateCoordinator is not null || _scoopCommandExecutor is not null) &&
           _taskDrawer is not null;

    [RelayCommand(CanExecute = nameof(CanUpdateAllApps))]
    private async Task UpdateAllAppsAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || _taskDrawer is null)
        {
            return;
        }

        var snapshotApps = NormalUpdatableApps.ToList();
        if (snapshotApps.Count == 0)
        {
            return;
        }

        var candidates = await SelectBulkUpdateCandidatesAsync(snapshotApps, cancellationToken).ConfigureAwait(false);
        if (candidates is null || candidates.Count == 0)
        {
            return;
        }

        await SetBusyAsync(true, clearMessages: true).ConfigureAwait(false);
        try
        {
            var outcome = await ExecuteCoordinatedUpdatesAsync(candidates, cancellationToken).ConfigureAwait(false);
            if (outcome.UpdatedAny && !_disposed)
            {
                await LoadCoreAsync(forceRefresh: !outcome.WorkspaceAlreadyRefreshed, cancellationToken).ConfigureAwait(false);
            }

            if (!_disposed)
            {
                await _uiDispatcher.EnqueueAsync(() =>
                {
                    if (_disposed)
                    {
                        return;
                    }

                    if (outcome.HadFailures)
                    {
                        StatusMessage = null;
                        if (!string.IsNullOrWhiteSpace(outcome.ErrorMessage))
                        {
                            ErrorBanner = outcome.ErrorMessage;
                        }
                    }
                    else if (outcome.UpdatedAny && string.IsNullOrWhiteSpace(ErrorBanner))
                    {
                        StatusMessage = _errorCodeLocalizer.Localization.GetStringOrFallback(
                            "Overview_Status_AppsUpdated",
                            "Completed Scoop application updates.");
                    }
                }).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation triggered on page unload or window close.
        }
        finally
        {
            await SetBusyAsync(false, clearMessages: false).ConfigureAwait(false);
        }
    }

    private bool CanSwitchGlobalSdkVersion(OverviewSdkSwitchRequest? request)
        => !IsBusy && VfoxDetected && request is not null && !string.IsNullOrWhiteSpace(request.SdkName);

    [RelayCommand(CanExecute = nameof(CanSwitchGlobalSdkVersion))]
    private async Task SwitchGlobalSdkVersionAsync(OverviewSdkSwitchRequest? request, CancellationToken cancellationToken = default)
    {
        if (_disposed || request is null || string.IsNullOrWhiteSpace(request.SdkName))
        {
            return;
        }

        var sdkName = request.SdkName.Trim();
        var targetVersion = string.IsNullOrWhiteSpace(request.TargetVersion) ? null : request.TargetVersion.Trim();

        await SetBusyAsync(true, clearMessages: true).ConfigureAwait(false);
        try
        {
            var title = targetVersion is null
                ? _errorCodeLocalizer.Localization.FormatOrFallback(
                    "Sdks_Task_UnuseGlobal",
                    $"Unset global {sdkName}",
                    sdkName)
                : _errorCodeLocalizer.Localization.FormatOrFallback(
                    "Sdks_Task_UseGlobal",
                    $"Set global {sdkName}@{targetVersion}",
                    sdkName,
                    targetVersion);
            var commandLine = targetVersion is null
                ? $"vfox unuse -g {sdkName}"
                : $"vfox use -g {sdkName}@{targetVersion}";

            WinRackResult<VfoxCommandResult> commandOutcome;
            string? switchError = null;
            if (_taskDrawer is not null)
            {
                var drawerOutcome = await VfoxTaskExecutionHelper.RunDrawerCommandAsync(
                    _taskDrawer,
                    title,
                    (onLine, ct) => targetVersion is null
                        ? _vfoxService.UnuseGlobalVersionAsync(sdkName, onLine, ct)
                        : _vfoxService.UseGlobalVersionAsync(sdkName, targetVersion, onLine, ct),
                    () => _disposed,
                    error =>
                    {
                        switchError = error;
                        ErrorBanner = error;
                    },
                    _uiDispatcher,
                    _errorCodeLocalizer,
                    cancellationToken,
                    commandLine).ConfigureAwait(false);
                commandOutcome = drawerOutcome.Succeeded && drawerOutcome.CommandResult is not null
                    ? WinRackResult.Ok(drawerOutcome.CommandResult)
                    : WinRackResult.Fail<VfoxCommandResult>(WinRackErrorCode.GeneralError);
            }
            else
            {
                commandOutcome = targetVersion is null
                    ? await _vfoxService.UnuseGlobalVersionAsync(sdkName, cancellationToken: cancellationToken).ConfigureAwait(false)
                    : await _vfoxService.UseGlobalVersionAsync(sdkName, targetVersion, cancellationToken: cancellationToken).ConfigureAwait(false);
                if (commandOutcome.TryGetFailure(out var directFailure))
                {
                    switchError = _errorCodeLocalizer.FormatFailure(directFailure);
                    await _uiDispatcher.EnqueueAsync(() =>
                    {
                        if (!_disposed)
                        {
                            ErrorBanner = switchError;
                        }
                    }).ConfigureAwait(false);
                }
            }

            // Always reload so the combo box reflects actual on-disk state even if the command failed.
            if (!_disposed)
            {
                await LoadCoreAsync(forceRefresh: false, cancellationToken).ConfigureAwait(false);
            }

            if (!_disposed)
            {
                if (commandOutcome.TryGetSuccess(out var cmdResult))
                {
                    var message = FormatGlobalSwitchStatus(sdkName, targetVersion, cmdResult.EnvironmentBroadcastSucceeded, _errorCodeLocalizer.Localization);
                    await _uiDispatcher.EnqueueAsync(() =>
                    {
                        if (!_disposed)
                        {
                            StatusMessage = message;
                        }
                    }).ConfigureAwait(false);
                }
                else
                {
                    var preservedError = string.IsNullOrWhiteSpace(switchError)
                        ? _errorCodeLocalizer.FormatFailure(new WinRackFailure(WinRackErrorCode.GeneralError))
                        : switchError;
                    await _uiDispatcher.EnqueueAsync(() =>
                    {
                        if (!_disposed)
                        {
                            StatusMessage = null;
                            ErrorBanner = preservedError;
                        }
                    }).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation triggered on page unload or window close.
        }
        finally
        {
            await SetBusyAsync(false, clearMessages: false).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private void OpenApps()
        => _navigationService.NavigateTo(AppPageKey.Apps, new AppsNavigationRequest(AppsSubTab.Installed));

    [RelayCommand]
    private void OpenAppsUpdates()
        => _navigationService.NavigateTo(AppPageKey.Apps, new AppsNavigationRequest(AppsSubTab.Installed, FilterUpdatesOnly: true));

    [RelayCommand]
    private void OpenSmartApps()
        => _navigationService.NavigateTo(
            AppPageKey.Apps,
            new AppsNavigationRequest(AppsSubTab.Installed, FilterUpdatesOnly: UpdatableAppsCount > 0));

    [RelayCommand]
    private void OpenAppsExplore()
        => _navigationService.NavigateTo(AppPageKey.Apps, new AppsNavigationRequest(AppsSubTab.Explore));

    [RelayCommand]
    private void OpenAppsMaintenance()
        => _navigationService.NavigateTo(AppPageKey.Apps, new AppsNavigationRequest(AppsSubTab.Maintenance));

    [RelayCommand]
    private void OpenSmartHealth()
    {
        if (PathConflictsCount > 0)
        {
            _navigationService.NavigateTo(AppPageKey.Sdks, new SdksNavigationRequest(SdksSubTab.Diagnostics));
            return;
        }

        _navigationService.NavigateTo(AppPageKey.Apps, new AppsNavigationRequest(AppsSubTab.Maintenance));
    }

    [RelayCommand]
    private void OpenSdks()
        => _navigationService.NavigateTo(AppPageKey.Sdks, new SdksNavigationRequest(SdksSubTab.Workbench));

    [RelayCommand]
    private void OpenSdksDiagnostics()
        => _navigationService.NavigateTo(AppPageKey.Sdks, new SdksNavigationRequest(SdksSubTab.Diagnostics));

    [RelayCommand]
    private void OpenRun()
        => _navigationService.NavigateTo(AppPageKey.Run, new RunNavigationRequest());

    [RelayCommand]
    private void OpenAiCli()
        => _navigationService.NavigateTo(AppPageKey.AiCli, new AiCliNavigationRequest(AiCliSubTab.Reference));

    [RelayCommand]
    private void OpenProxySettings()
        => _navigationService.NavigateTo(AppPageKey.Settings, new SettingsNavigationRequest("proxy"));

    [RelayCommand]
    private void OpenTerminalTools()
        => _navigationService.NavigateTo(AppPageKey.Terminal, new TerminalNavigationRequest());

    [RelayCommand]
    private async Task OpenWtSnippetDialogAsync(CancellationToken cancellationToken = default)
    {
        if (_dialogService is null || _clipboardService is null || _disposed)
        {
            return;
        }

        var snippetVm = new WtSettingsSnippetDialogViewModel(_clipboardService, _errorCodeLocalizer.Localization);
        _ = await _dialogService.ShowCustomDialogAsync<bool>(snippetVm, cancellationToken).ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task OpenSelfUpdateDialogAsync(CancellationToken cancellationToken = default)
    {
        if (_selfUpdateLauncher is null || _dialogService is null)
        {
            return;
        }

        _ = await SelfUpdateDialogRunner.TryPromptAndLaunchAsync(
            _selfUpdateLauncher,
            _dialogService,
            _taskDrawer,
            _appLifetimeService,
            _errorCodeLocalizer,
            _uiDispatcher,
            error => ErrorBanner = error,
            currentVersion: _selfUpdateCurrentVersion,
            latestVersion: _selfUpdateLatestVersion,
            cachedEligibility: _selfUpdateEligibility,
            currentExecutablePath: null,
            cancellationToken).ConfigureAwait(false);
    }

    [RelayCommand]
    private void OpenRuntimeChip(OverviewRuntimeChip? chip)
    {
        if (chip is null)
        {
            return;
        }

        _navigationService.NavigateTo(AppPageKey.Sdks, new SdksNavigationRequest(SdksSubTab.Workbench, chip.SdkName));
    }

    [RelayCommand]
    private void OpenSdkByName(string? sdkName)
    {
        if (string.IsNullOrWhiteSpace(sdkName))
        {
            return;
        }

        _navigationService.NavigateTo(AppPageKey.Sdks, new SdksNavigationRequest(SdksSubTab.Workbench, sdkName));
    }

    [RelayCommand]
    private void InvokeAttentionItem(OverviewAttentionItem? item)
    {
        if (item is null)
        {
            return;
        }

        _navigationService.NavigateTo(item.TargetPage, item.TargetParameter);
    }

    private async Task SetBusyAsync(bool busy, bool clearMessages)
        => await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() =>
        {
            if (_disposed)
            {
                return;
            }

            IsBusy = busy;
            if (clearMessages)
            {
                ErrorBanner = null;
                StatusMessage = null;
            }
        }).ConfigureAwait(false);

    private async Task<List<ScoopInstalledApp>?> SelectBulkUpdateCandidatesAsync(
        List<ScoopInstalledApp> updatableApps,
        CancellationToken cancellationToken)
    {
        var userApps = updatableApps.Where(static a => a.Scope == ScoopScope.User).ToList();
        var globalApps = updatableApps.Where(static a => a.Scope == ScoopScope.Global).ToList();
        if (globalApps.Count == 0 || _isProcessElevated())
        {
            return updatableApps;
        }

        if (userApps.Count == 0)
        {
            var deniedMessage = _errorCodeLocalizer.Localization.GetStringOrFallback(
                "Apps_GlobalUpdateRequiresElevation",
                "Updating global Scoop packages requires running WinRack or an external terminal as Administrator.");
            await _uiDispatcher.EnqueueAsync(() => ErrorBanner = deniedMessage).ConfigureAwait(false);
            return null;
        }

        if (_dialogService is not null)
        {
            var title = _errorCodeLocalizer.Localization.GetStringOrFallback(
                "Dialog_UpdateAllUserOnly_Title",
                "Global Scoop updates require Administrator");
            var message = _errorCodeLocalizer.Localization.GetStringOrFallback(
                "Dialog_UpdateAllUserOnly_Message",
                "Global Scoop packages cannot be updated without Administrator privileges. Update user-scoped Scoop apps only?");
            var confirmed = await _dialogService.ShowConfirmationAsync(title, message, cancellationToken)
                .ConfigureAwait(false);
            if (!confirmed)
            {
                return null;
            }
        }

        return userApps;
    }

    private sealed record CoordinatedUpdateOutcome(
        bool UpdatedAny,
        bool HadFailures,
        string? ErrorMessage,
        bool WorkspaceAlreadyRefreshed);

    private async Task<CoordinatedUpdateOutcome> ExecuteCoordinatedUpdatesAsync(
        List<ScoopInstalledApp> candidates,
        CancellationToken cancellationToken)
    {
        if (_taskDrawer is null)
        {
            return new CoordinatedUpdateOutcome(false, false, null, false);
        }

        if (_updateCoordinator is not null)
        {
            return await ExecuteWithUpdateCoordinatorAsync(candidates, cancellationToken).ConfigureAwait(false);
        }

        if (_scoopCommandExecutor is null)
        {
            return new CoordinatedUpdateOutcome(false, false, null, false);
        }

        var commands = new List<IReadOnlyList<string>>(candidates.Count);
        foreach (var app in candidates)
        {
            var argsRes = ScoopCommandBuilder.BuildUpdateArgs(app.Name, global: app.Scope == ScoopScope.Global);
            if (!argsRes.TryGetSuccess(out var args))
            {
                argsRes.TryGetFailure(out var argsFailure);
                var errorText = _errorCodeLocalizer.FormatFailure(argsFailure);
                await _uiDispatcher.EnqueueAsync(() => ErrorBanner = errorText).ConfigureAwait(false);
                return new CoordinatedUpdateOutcome(false, true, errorText, false);
            }

            commands.Add(args);
        }

        var title = candidates.Count == 1
            ? _errorCodeLocalizer.Localization.FormatOrFallback("Task_UpdateAppTitle", $"Updating {candidates[0].Name}", candidates[0].Name)
            : _errorCodeLocalizer.Localization.FormatOrFallback("Task_UpdateIdleBatchTitle", $"Updating {candidates.Count} Scoop app(s)", candidates.Count);

        var refreshedWorkspace = false;
        string? batchError = null;
        var ok = await ScoopCommandTaskRunner.ExecuteWriteSequenceAndRefreshAsync(
            _taskDrawer,
            _scoopCommandExecutor,
            _scoopWorkspaceStore,
            _settingsStore,
            _uiDispatcher,
            _errorCodeLocalizer,
            title,
            commands,
            refreshAfterSuccess: true,
            forceRefreshCatalog: true,
            () => _disposed,
            error =>
            {
                batchError = error;
                ErrorBanner = error;
            },
            _ => refreshedWorkspace = true,
            cancellationToken).ConfigureAwait(false);

        return new CoordinatedUpdateOutcome(
            UpdatedAny: ok || refreshedWorkspace,
            HadFailures: !ok || !string.IsNullOrWhiteSpace(batchError),
            ErrorMessage: batchError,
            WorkspaceAlreadyRefreshed: refreshedWorkspace);
    }

    private async Task<CoordinatedUpdateOutcome> ExecuteWithUpdateCoordinatorAsync(
        List<ScoopInstalledApp> candidates,
        CancellationToken cancellationToken)
    {
        var candidateNames = candidates
            .Select(static a => a.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var analyzeResult = await _updateCoordinator!
            .AnalyzeUpdateBatchAsync(candidateNames, cancellationToken)
            .ConfigureAwait(false);
        if (!analyzeResult.TryGetSuccess(out var plan))
        {
            analyzeResult.TryGetFailure(out var failure);
            var errorText = _errorCodeLocalizer.FormatFailure(failure);
            await _uiDispatcher.EnqueueAsync(() => ErrorBanner = errorText).ConfigureAwait(false);
            return new CoordinatedUpdateOutcome(false, true, errorText, false);
        }

        var scopedPlan = CoordinatedAppUpdateRunner.PartitionScopedPlan(candidates, plan);
        var idleOutcome = await CoordinatedAppUpdateRunner.ExecuteIdleBatchUpdatesAsync(
            _updateCoordinator,
            _scoopCommandExecutor,
            _settingsStore,
            _taskDrawer!,
            _uiDispatcher,
            _errorCodeLocalizer,
            scopedPlan.IdleCandidates,
            error => ErrorBanner = error,
            cancellationToken).ConfigureAwait(false);

        var occupiedUpdated = false;
        if (scopedPlan.ScopedOccupied.Count > 0 && _dialogService is not null)
        {
            var catalog = _cachedAllInstalledApps.Count > 0 ? _cachedAllInstalledApps : candidates;
            occupiedUpdated = await CoordinatedAppUpdateRunner.PresentOccupiedAppsDialogAsync(
                _updateCoordinator,
                _dialogService,
                _uiDispatcher,
                _errorCodeLocalizer,
                catalog,
                idleOutcome.SucceededApps,
                scopedPlan.ScopedOccupied,
                plan.ContainsWinRackSelf,
                cancellationToken).ConfigureAwait(false);
        }

        return new CoordinatedUpdateOutcome(
            UpdatedAny: idleOutcome.SucceededApps.Count > 0 || occupiedUpdated,
            HadFailures: idleOutcome.HasFailures,
            ErrorMessage: idleOutcome.ErrorMessage,
            WorkspaceAlreadyRefreshed: false);
    }

    private async Task LoadCoreAsync(bool forceRefresh, CancellationToken externalCancellationToken)
    {
        CancellationTokenSource cts;
        CancellationToken token;
        long generation;
        lock (_loadSync)
        {
            if (_disposed)
            {
                return;
            }

            if (_loadCts is { } previousCts)
            {
                _loadCts = null;
                previousCts.Cancel();
            }

            cts = CancellationTokenSource.CreateLinkedTokenSource(externalCancellationToken);
            token = cts.Token;
            _loadCts = cts;
            generation = Interlocked.Increment(ref _loadGeneration);
        }

        try
        {
            await _uiDispatcher.EnqueueAsync(() =>
            {
                if (!_disposed && generation == Volatile.Read(ref _loadGeneration))
                {
                    IsLoading = true;
                    ErrorBanner = null;
                }
            }).ConfigureAwait(false);
            var settingsResult = await _settingsStore.LoadAsync(token).ConfigureAwait(false);
            var settings = settingsResult.TryGetSuccess(out var loadedSettings) ? loadedSettings.Settings : null;

            ScoopWorkspaceSnapshot? scoopSnapshot;
            if (!forceRefresh && _scoopWorkspaceStore.CurrentSnapshot is { } cachedSnapshot)
            {
                scoopSnapshot = cachedSnapshot;
            }
            else
            {
                scoopSnapshot = await _scoopWorkspaceStore
                    .RefreshAsync(settings, forceRefreshCatalog: forceRefresh, cancellationToken: token)
                    .ConfigureAwait(false);
            }

            var vfoxEnvResult = _vfoxPathResolver.ResolvePaths(settings);
            var vfoxEnv = vfoxEnvResult.TryGetSuccess(out var resolvedVfoxEnv) ? resolvedVfoxEnv : null;

            IReadOnlyList<VfoxInstalledSdk> installedSdks = [];
            IReadOnlyList<VfoxAliasEntry> installedAliases = [];
            VfoxPathMode? vfoxPathMode = null;
            if (vfoxEnv is not null && !string.IsNullOrWhiteSpace(vfoxEnv.ExecutablePath))
            {
                var sdksResult = await _vfoxService.ListInstalledSdksAsync(token).ConfigureAwait(false);
                if (sdksResult.TryGetSuccess(out var sdks))
                {
                    installedSdks = sdks;
                }

                var aliasesResult = await _vfoxService.ListAliasesAsync(cancellationToken: token).ConfigureAwait(false);
                if (aliasesResult.TryGetSuccess(out var aliases))
                {
                    installedAliases = aliases;
                }

                if (_vfoxConfigStore is not null)
                {
                    var cfgResult = await _vfoxConfigStore.LoadAsync(token).ConfigureAwait(false);
                    if (cfgResult.TryGetSuccess(out var vfoxCfg))
                    {
                        vfoxPathMode = vfoxCfg.PathMode;
                    }
                }
            }

            var shortcutHealthResult = await _shortcutCatalogService.InspectHealthAsync(token).ConfigureAwait(false);
            IReadOnlyList<ShortcutDiagnosticItem> shortcutItems = shortcutHealthResult.TryGetSuccess(out var diagnostics)
                ? diagnostics
                : [];

            var runPathRegistered = false;
            if (_userPathRegistrar is not null)
            {
                var runPathResult = await _userPathRegistrar.IsRunDirectoryRegisteredAsync(token).ConfigureAwait(false);
                if (runPathResult.TryGetSuccess(out var isRegistered))
                {
                    runPathRegistered = isRegistered;
                }
            }

            var checkupResult = settings is not null
                ? await _checkupEngine.RunWithSettingsAsync(settings, includeExternalScoopCheckup: false, token).ConfigureAwait(false)
                : await _checkupEngine.RunAsync(includeExternalScoopCheckup: false, token).ConfigureAwait(false);
            var checkupReport = checkupResult.TryGetSuccess(out var report) ? report : null;

            var pathResult = await _pathConflictAnalyzer
                .AnalyzeWithSettingsAsync(settings, additionalCommands: null, token)
                .ConfigureAwait(false);
            var pathReport = pathResult.TryGetSuccess(out var conflictsReport) ? conflictsReport : null;

            var proxyResult = await _unifiedProxyService.ReadStateAsync(token).ConfigureAwait(false);
            var proxySnapshot = proxyResult.TryGetSuccess(out var proxyState) ? proxyState : null;

            TerminalInfraSnapshot? terminalSnapshot = null;
            if (_terminalInfraInspector is not null)
            {
                var terminalResult = await _terminalInfraInspector.InspectAsync(token).ConfigureAwait(false);
                if (terminalResult.TryGetSuccess(out var loadedTerminal))
                {
                    terminalSnapshot = loadedTerminal;
                }
            }

            var winRackUpdatableApp = scoopSnapshot?.InstalledApps.FirstOrDefault(
                static a => a.HasUpdate && string.Equals(a.Name, "winrack", StringComparison.OrdinalIgnoreCase));
            DetachedSelfUpdateEligibility? selfUpdateEligibility = null;
            if (winRackUpdatableApp is not null && _selfUpdateLauncher is not null)
            {
                var eligResult = await _selfUpdateLauncher
                    .CheckEligibilityAsync(cancellationToken: token)
                    .ConfigureAwait(false);
                if (eligResult.TryGetSuccess(out var elig) && elig.IsEligible)
                {
                    selfUpdateEligibility = elig;
                }
            }

            var projection = BuildProjection(
                scoopSnapshot,
                vfoxEnv,
                vfoxPathMode,
                installedSdks,
                installedAliases,
                shortcutItems,
                runPathRegistered,
                checkupReport,
                pathReport,
                proxySnapshot,
                terminalSnapshot,
                winRackUpdatableApp,
                selfUpdateEligibility);

            await _uiDispatcher.EnqueueAsync(() =>
            {
                if (_disposed || generation != Volatile.Read(ref _loadGeneration))
                {
                    return;
                }

                ApplyProjection(projection);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation triggered by superseded refresh or page unload.
        }
        finally
        {
            lock (_loadSync)
            {
                if (ReferenceEquals(_loadCts, cts))
                {
                    _loadCts = null;
                }

                cts.Dispose();
            }

            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() =>
            {
                if (!_disposed && generation == Volatile.Read(ref _loadGeneration))
                {
                    IsLoading = false;
                }
            }).ConfigureAwait(false);
        }
    }

    private OverviewProjection BuildProjection(
        ScoopWorkspaceSnapshot? scoopSnapshot,
        VfoxEnvironmentInfo? vfoxEnv,
        VfoxPathMode? vfoxPathMode,
        IReadOnlyList<VfoxInstalledSdk> installedSdks,
        IReadOnlyList<VfoxAliasEntry> installedAliases,
        IReadOnlyList<ShortcutDiagnosticItem> shortcutItems,
        bool runPathRegistered,
        CheckupReport? checkupReport,
        PathConflictAnalysisReport? pathReport,
        UnifiedProxySnapshot? proxySnapshot,
        TerminalInfraSnapshot? terminalSnapshot,
        ScoopInstalledApp? winRackUpdatableApp,
        DetachedSelfUpdateEligibility? selfUpdateEligibility)
    {
        var loc = _errorCodeLocalizer.Localization;
        var scoopDetected = scoopSnapshot?.Roots?.UserRootExists == true || scoopSnapshot?.Roots?.GlobalRootExists == true;
        var scoopRootDisplay = scoopSnapshot?.Roots?.UserRoot
            ?? loc.GetStringOrFallback("Overview_NotDetected", "Not detected");

        var installedApps = scoopSnapshot?.InstalledApps ?? [];
        var installedCount = installedApps.Count;
        var updatableCount = installedApps.Count(static a => a.HasUpdate);
        var normalUpdatableApps = installedApps
            .Where(static a => a.HasUpdate && !a.IsHeld && !a.IsBroken &&
                               !string.Equals(a.Name, "winrack", StringComparison.OrdinalIgnoreCase))
            .OrderBy(static a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var heldCount = installedApps.Count(static a => a.IsHeld);
        var bucketsCount = scoopSnapshot?.Catalog.Buckets.Count ?? 0;
        var storageSummary = FormatStorageSummary(scoopSnapshot?.StorageMetrics, loc);

        var vfoxDetected = vfoxEnv is not null && !string.IsNullOrWhiteSpace(vfoxEnv.ExecutablePath);
        var scoopVfoxVersion = ResolveMatchingScoopVfoxVersion(vfoxEnv, scoopSnapshot?.Roots, installedApps);
        var vfoxVersionDisplay = ResolveVfoxStatusLabel(vfoxEnv, vfoxDetected, scoopVfoxVersion, loc);
        var vfoxPathModeDisplay = FormatVfoxPathModeBadge(vfoxPathMode);
        var installedSdksCount = installedSdks.Count;
        var activeGlobalSdksCount = installedSdks.Count(static s => !string.IsNullOrWhiteSpace(s.ActiveGlobalVersion));
        var installedSdkVersionsCount = installedSdks.Sum(static s => s.Versions.Count);

        var runtimeChips = installedSdks
            .Select(s => new OverviewRuntimeChip(
                s.SdkName,
                string.IsNullOrWhiteSpace(s.ActiveGlobalVersion)
                    ? loc.GetStringOrFallback("Overview_Runtime_NoGlobal", "Not pinned")
                    : s.ActiveGlobalVersion,
                s.Versions.Count))
            .ToList();

        var quickSwitchers = BuildSdkQuickSwitchItems(installedSdks, loc);

        var shortcutsCount = shortcutItems.Count;
        var healthyShortcuts = shortcutItems.Count(static s => s.Status == ShortcutHealthStatus.Healthy);
        var brokenShortcuts = shortcutsCount - healthyShortcuts;

        var checkupPassed = checkupReport?.PassCount ?? 0;
        var pendingCheckupIssues = checkupReport?.Items.Count(IsActionableCheckupIssue) ?? 0;
        var checkupTotal = checkupReport is null
            ? 0
            : checkupReport.Items.Count(static i => !i.IsDismissed);

        var activeConflictsList = pathReport?.Conflicts
            .Where(static c => !c.IsIgnoredByVfox)
            .ToList() ?? [];
        var activeConflicts = activeConflictsList.Count;
        var healthIssues = pendingCheckupIssues + activeConflicts;

        var proxyEnabled = proxySnapshot is not null &&
                           (proxySnapshot.ScoopProxyEnabled || proxySnapshot.VfoxProxyEnabled);
        var proxyAligned = proxySnapshot?.IsAligned ?? true;
        var proxySummary = FormatProxySummary(proxySnapshot, proxyEnabled, proxyAligned, loc);

        var hasTerminalStatus = terminalSnapshot is not null;
        var isTerminalReady = terminalSnapshot is null ||
                              (terminalSnapshot.WindowsTerminalInstalled && terminalSnapshot.PowerShell7Installed);
        var terminalSummary = FormatTerminalSummary(terminalSnapshot, loc);
        var (wtPillText, wtPillReady) = FormatWtPill(terminalSnapshot, loc);
        var (pwshPillText, pwshPillReady) = FormatPwshPill(terminalSnapshot, loc);
        var scoopPillText = scoopDetected
            ? $"Scoop · {scoopRootDisplay}"
            : loc.GetStringOrFallback("Overview_Strip_ScoopMissing", "Scoop · Not detected");
        var vfoxPillText = FormatVfoxPill(vfoxEnv, vfoxDetected, vfoxVersionDisplay, loc);

        var hasSelfUpdate = winRackUpdatableApp is not null && selfUpdateEligibility?.IsEligible == true;
        var hasManualWinRackUpdate = winRackUpdatableApp is not null && !hasSelfUpdate;
        var selfUpdateCurrent = winRackUpdatableApp?.Version;
        var selfUpdateLatest = winRackUpdatableApp?.LatestVersion;
        string selfUpdateSummary;
        if (hasSelfUpdate)
        {
            selfUpdateSummary = loc.FormatOrFallback(
                "Overview_SelfUpdate_Summary",
                $"WinRack v{selfUpdateCurrent} → v{selfUpdateLatest} is available via Scoop detached self-update.",
                selfUpdateCurrent ?? string.Empty,
                selfUpdateLatest ?? string.Empty);
        }
        else if (hasManualWinRackUpdate)
        {
            selfUpdateSummary = loc.FormatOrFallback(
                "Overview_SelfUpdate_ManualSummary",
                $"WinRack v{selfUpdateCurrent} → v{selfUpdateLatest} is available in Scoop. Close WinRack and run 'scoop update winrack' from an external terminal to update.",
                selfUpdateCurrent ?? string.Empty,
                selfUpdateLatest ?? string.Empty);
        }
        else
        {
            selfUpdateSummary = string.Empty;
        }

        var attentionItems = BuildAttentionItems(
            activeConflictsList,
            checkupReport,
            brokenShortcuts,
            proxyAligned,
            scoopSnapshot?.StorageMetrics,
            terminalSnapshot,
            _errorCodeLocalizer);

        return new OverviewProjection(
            scoopDetected,
            scoopRootDisplay,
            installedApps,
            installedCount,
            updatableCount,
            normalUpdatableApps,
            heldCount,
            bucketsCount,
            storageSummary,
            vfoxDetected,
            vfoxVersionDisplay,
            vfoxPathModeDisplay,
            installedSdks,
            installedAliases,
            installedSdksCount,
            activeGlobalSdksCount,
            installedSdkVersionsCount,
            shortcutsCount,
            healthyShortcuts,
            brokenShortcuts,
            runPathRegistered,
            checkupPassed,
            checkupTotal,
            pendingCheckupIssues,
            activeConflicts,
            healthIssues,
            proxyEnabled,
            proxyAligned,
            proxySummary,
            proxySnapshot?.EffectiveEndpointDisplay,
            hasTerminalStatus,
            isTerminalReady,
            terminalSummary,
            wtPillText,
            wtPillReady,
            pwshPillText,
            pwshPillReady,
            scoopPillText,
            scoopDetected,
            vfoxPillText,
            vfoxDetected,
            hasSelfUpdate,
            hasManualWinRackUpdate,
            selfUpdateSummary,
            selfUpdateCurrent,
            selfUpdateLatest,
            selfUpdateEligibility,
            runtimeChips,
            quickSwitchers,
            attentionItems);
    }

    private void ApplyProjection(OverviewProjection p)
    {
        _cachedAllInstalledApps = p.AllInstalledApps;
        _cachedSdks = p.InstalledSdks;
        _cachedAliases = p.InstalledAliases;

        ScoopDetected = p.ScoopDetected;
        ScoopRootDisplay = p.ScoopRootDisplay;
        InstalledAppsCount = p.InstalledAppsCount;
        UpdatableAppsCount = p.UpdatableAppsCount;
        NormalUpdatableAppsCount = p.NormalUpdatableApps.Count;
        HeldAppsCount = p.HeldAppsCount;
        BucketsCount = p.BucketsCount;
        StorageSummaryDisplay = p.StorageSummaryDisplay;
        VfoxDetected = p.VfoxDetected;
        VfoxVersionDisplay = p.VfoxVersionDisplay;
        VfoxPathModeDisplay = p.VfoxPathModeDisplay;
        InstalledSdksCount = p.InstalledSdksCount;
        ActiveGlobalSdksCount = p.ActiveGlobalSdksCount;
        InstalledSdkVersionsCount = p.InstalledSdkVersionsCount;
        ShortcutsCount = p.ShortcutsCount;
        HealthyShortcutsCount = p.HealthyShortcutsCount;
        BrokenShortcutsCount = p.BrokenShortcutsCount;
        IsRunPathRegistered = p.IsRunPathRegistered;
        CheckupPassedCount = p.CheckupPassedCount;
        CheckupTotalCount = p.CheckupTotalCount;
        PendingCheckupIssuesCount = p.PendingCheckupIssuesCount;
        PathConflictsCount = p.PathConflictsCount;
        HealthIssuesCount = p.HealthIssuesCount;
        IsHealthy = p.HealthIssuesCount == 0 && p.BrokenShortcutsCount == 0 && p.IsProxyAligned;
        IsProxyEnabled = p.IsProxyEnabled;
        IsProxyAligned = p.IsProxyAligned;
        ProxyStatusSummary = p.ProxyStatusSummary;
        ProxyEndpointDisplay = p.ProxyEndpointDisplay;
        HasTerminalStatus = p.HasTerminalStatus;
        IsTerminalReady = p.IsTerminalReady;
        TerminalStatusSummary = p.TerminalStatusSummary;
        WtPillText = p.WtPillText;
        WtPillReady = p.WtPillReady;
        PwshPillText = p.PwshPillText;
        PwshPillReady = p.PwshPillReady;
        ScoopPillText = p.ScoopPillText;
        ScoopPillReady = p.ScoopPillReady;
        VfoxPillText = p.VfoxPillText;
        VfoxPillReady = p.VfoxPillReady;
        HasSelfUpdateAvailable = p.HasSelfUpdateAvailable;
        HasManualWinRackUpdateAvailable = p.HasManualWinRackUpdateAvailable;
        SelfUpdateSummary = p.SelfUpdateSummary;
        _selfUpdateCurrentVersion = p.SelfUpdateCurrentVersion;
        _selfUpdateLatestVersion = p.SelfUpdateLatestVersion;
        _selfUpdateEligibility = p.SelfUpdateEligibility;

        SyncCollection(ActiveRuntimes, p.RuntimeChips);
        HasActiveRuntimes = ActiveRuntimes.Count > 0;

        SyncQuickSwitchers(SdkQuickSwitchers, p.QuickSwitchers);
        UpdateSdkQuickSwitcherInteractionState();

        SyncCollection(NormalUpdatableApps, p.NormalUpdatableApps);
        HasNormalUpdatableApps = NormalUpdatableApps.Count > 0;

        SyncCollection(AttentionItems, p.AttentionItems);
        HasAttentionItems = AttentionItems.Count > 0;
    }

    private static void SyncQuickSwitchers(
        ObservableCollection<OverviewSdkQuickSwitchItem> target,
        List<OverviewSdkQuickSwitchItem> next)
    {
        var overlap = Math.Min(target.Count, next.Count);
        for (var i = 0; i < overlap; i++)
        {
            if (!AreQuickSwitchItemsEquivalent(target[i], next[i]))
            {
                target[i] = next[i];
            }
        }

        for (var i = target.Count - 1; i >= next.Count; i--)
        {
            target.RemoveAt(i);
        }

        for (var i = overlap; i < next.Count; i++)
        {
            target.Add(next[i]);
        }
    }

    private static bool AreQuickSwitchItemsEquivalent(
        OverviewSdkQuickSwitchItem left,
        OverviewSdkQuickSwitchItem right)
        => string.Equals(left.SdkName, right.SdkName, StringComparison.Ordinal) &&
           string.Equals(left.ActiveGlobalVersion, right.ActiveGlobalVersion, StringComparison.Ordinal) &&
           string.Equals(left.ActiveBadgeText, right.ActiveBadgeText, StringComparison.Ordinal) &&
           left.VersionOptions.SequenceEqual(right.VersionOptions);

    private static void SyncCollection<T>(ObservableCollection<T> target, IReadOnlyList<T> next)
    {
        var overlap = Math.Min(target.Count, next.Count);
        for (var i = 0; i < overlap; i++)
        {
            if (!EqualityComparer<T>.Default.Equals(target[i], next[i]))
            {
                target[i] = next[i];
            }
        }

        for (var i = target.Count - 1; i >= next.Count; i--)
        {
            target.RemoveAt(i);
        }

        for (var i = overlap; i < next.Count; i++)
        {
            target.Add(next[i]);
        }
    }

    private static List<OverviewSdkQuickSwitchItem> BuildSdkQuickSwitchItems(
        IReadOnlyList<VfoxInstalledSdk> installedSdks,
        ILocalizationService loc)
    {
        var unsetLabel = loc.GetStringOrFallback("Overview_SdkSwitch_UnsetOption", "-- Unset global (unuse -g) --");
        var inactiveBadge = loc.GetStringOrFallback("Overview_SdkSwitch_InactiveBadge", "Inactive");
        var linkedSuffix = loc.GetStringOrFallback("Overview_SdkSwitch_LinkedSuffix", "(linked)");
        var list = new List<OverviewSdkQuickSwitchItem>(installedSdks.Count);

        foreach (var sdk in installedSdks)
        {
            var unsetOption = new OverviewSdkVersionOption(null, unsetLabel);
            var options = new List<OverviewSdkVersionOption>(sdk.Versions.Count + 1) { unsetOption };
            var selectedOption = unsetOption;

            foreach (var version in sdk.Versions)
            {
                var label = version.IsLinkedExternal ? $"{version.Version} {linkedSuffix}" : version.Version;
                var option = new OverviewSdkVersionOption(version.Version, label);
                options.Add(option);
                if (!string.IsNullOrWhiteSpace(sdk.ActiveGlobalVersion) &&
                    string.Equals(version.Version, sdk.ActiveGlobalVersion, StringComparison.OrdinalIgnoreCase))
                {
                    selectedOption = option;
                }
            }

            var activeBadge = string.IsNullOrWhiteSpace(sdk.ActiveGlobalVersion)
                ? inactiveBadge
                : $"v{sdk.ActiveGlobalVersion}";
            var accessibleName = loc.FormatOrFallback(
                "Overview_SdkSwitch_ComboAccessibleName",
                $"Select global version for {sdk.SdkName}",
                sdk.SdkName);

            list.Add(new OverviewSdkQuickSwitchItem(
                sdk.SdkName,
                string.IsNullOrWhiteSpace(sdk.ActiveGlobalVersion) ? null : sdk.ActiveGlobalVersion,
                activeBadge,
                options,
                selectedOption,
                accessibleName));
        }

        return list;
    }

    private static string FormatGlobalSwitchStatus(
        string sdkName,
        string? targetVersion,
        bool broadcastSucceeded,
        ILocalizationService loc)
    {
        if (targetVersion is null)
        {
            return loc.FormatOrFallback(
                "Overview_Status_SdkUnset",
                $"Unset global {sdkName} version.",
                sdkName);
        }

        return broadcastSucceeded
            ? loc.FormatOrFallback(
                "Overview_Status_SdkSwitchedBroadcast",
                $"Switched global {sdkName} to {targetVersion} (environment update broadcasted).",
                sdkName,
                targetVersion)
            : loc.FormatOrFallback(
                "Overview_Status_SdkSwitched",
                $"Switched global {sdkName} to {targetVersion}.",
                sdkName,
                targetVersion);
    }

    private static string FormatVfoxPathModeBadge(VfoxPathMode? mode) => mode switch
    {
        VfoxPathMode.Baseline => "path.mode: baseline",
        VfoxPathMode.Aggressive => "path.mode: aggressive",
        VfoxPathMode.Legacy => "path.mode: legacy",
        _ => string.Empty,
    };

    private static (string Text, bool Ready) FormatWtPill(TerminalInfraSnapshot? snapshot, ILocalizationService loc)
    {
        if (snapshot is null)
        {
            return (loc.GetStringOrFallback("Overview_Strip_WtUnavailable", "WT · Unavailable"), false);
        }

        if (!snapshot.WindowsTerminalInstalled)
        {
            return (loc.GetStringOrFallback("Overview_Strip_WtMissing", "WT · Not installed"), false);
        }

        return snapshot.IsDefaultTerminalConfigured
            ? (loc.GetStringOrFallback("Overview_Strip_WtDefault", "WT · Default terminal"), true)
            : (loc.GetStringOrFallback("Overview_Strip_WtInstalled", "WT · Installed"), true);
    }

    private static (string Text, bool Ready) FormatPwshPill(TerminalInfraSnapshot? snapshot, ILocalizationService loc)
    {
        if (snapshot is null)
        {
            return (loc.GetStringOrFallback("Overview_Strip_PwshUnavailable", "PowerShell 7 · Unavailable"), false);
        }

        if (!snapshot.PowerShell7Installed)
        {
            return (loc.GetStringOrFallback("Overview_Strip_PwshMissing", "PowerShell 5.1 only"), false);
        }

        var ver = string.IsNullOrWhiteSpace(snapshot.PowerShell7Version) ? "7+" : $"v{snapshot.PowerShell7Version}";
        var text = snapshot.IsPowerShell7ScoopManaged
            ? $"PowerShell {ver} (Scoop)"
            : $"PowerShell {ver}";
        return (text, true);
    }

    private static string FormatVfoxPill(
        VfoxEnvironmentInfo? vfoxEnv,
        bool vfoxDetected,
        string vfoxVersionDisplay,
        ILocalizationService loc)
    {
        if (!vfoxDetected || vfoxEnv is null)
        {
            return loc.GetStringOrFallback("Overview_Strip_VfoxMissing", "vfox · Not detected");
        }

        return $"vfox {vfoxVersionDisplay}";
    }

    private static string? ResolveMatchingScoopVfoxVersion(
        VfoxEnvironmentInfo? vfoxEnv,
        ScoopRootResolution? scoopRoots,
        IReadOnlyList<ScoopInstalledApp> installedApps)
    {
        if (vfoxEnv is not { IsScoopManaged: true } || string.IsNullOrWhiteSpace(vfoxEnv.ExecutablePath))
        {
            return null;
        }

        var vfoxApps = installedApps
            .Where(static a => string.Equals(a.Name, "vfox", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (vfoxApps.Count == 0)
        {
            return null;
        }

        var exePath = vfoxEnv.ExecutablePath;
        if (scoopRoots?.GlobalRoot is { } globalRoot &&
            IsPathUnderRoot(exePath, globalRoot))
        {
            return vfoxApps.FirstOrDefault(static a => a.Scope == ScoopScope.Global)?.Version;
        }

        if (scoopRoots?.UserRoot is { } userRoot &&
            IsPathUnderRoot(exePath, userRoot))
        {
            return vfoxApps.FirstOrDefault(static a => a.Scope == ScoopScope.User)?.Version;
        }

        return vfoxApps.Count == 1 ? vfoxApps[0].Version : null;
    }

    private static bool IsPathUnderRoot(string candidatePath, string rootPath)
    {
        var normalizedRoot = rootPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return candidatePath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolveVfoxStatusLabel(
        VfoxEnvironmentInfo? vfoxEnv,
        bool detected,
        string? scoopInstalledVersion,
        ILocalizationService loc)
    {
        if (!detected || vfoxEnv is null)
        {
            return loc.GetStringOrFallback("Overview_NotDetected", "Not detected");
        }

        if (vfoxEnv.Version is not null)
        {
            return $"v{vfoxEnv.Version}";
        }

        if (!string.IsNullOrWhiteSpace(scoopInstalledVersion))
        {
            var trimmed = scoopInstalledVersion.Trim();
            return trimmed.StartsWith('v') || trimmed.StartsWith('V')
                ? $"v{trimmed[1..]}"
                : $"v{trimmed}";
        }

        return loc.GetStringOrFallback("Overview_Detected", "Installed");
    }

    private static string FormatStorageSummary(ScoopStorageMetrics? metrics, ILocalizationService loc)
    {
        if (metrics is null || (metrics.CacheBytes == 0 && metrics.OldVersionDirectoryCount == 0))
        {
            return loc.GetStringOrFallback("Overview_Storage_Clean", "Cache and old versions clean");
        }

        var sizeText = FormatByteSize(metrics.CacheBytes);
        return loc.FormatOrFallback(
            "Overview_Storage_SummaryFormat",
            $"{sizeText} cache · {metrics.OldVersionDirectoryCount} old versions",
            sizeText,
            metrics.OldVersionDirectoryCount);
    }

    private static string FormatProxySummary(
        UnifiedProxySnapshot? snapshot,
        bool enabled,
        bool aligned,
        ILocalizationService loc)
    {
        if (snapshot is null || !enabled)
        {
            return loc.GetStringOrFallback("Overview_Proxy_Disabled", "Direct connection (proxy off)");
        }

        if (!aligned)
        {
            return loc.GetStringOrFallback("Overview_Proxy_OutOfSync", "Scoop & vfox proxy out of sync");
        }

        return loc.GetStringOrFallback("Overview_Proxy_Aligned", "Unified proxy active & aligned");
    }

    private static string FormatTerminalSummary(TerminalInfraSnapshot? snapshot, ILocalizationService loc)
    {
        if (snapshot is null)
        {
            return string.Empty;
        }

        var installedKitCount = snapshot.KitComponents.Count(static c => c.IsInstalled);
        var totalKitCount = snapshot.KitComponents.Count;
        var wtLabel = snapshot.WindowsTerminalInstalled
            ? loc.GetStringOrFallback("Overview_Terminal_WtReady", "Windows Terminal ready")
            : loc.GetStringOrFallback("Overview_Terminal_WtMissing", "Windows Terminal missing");
        string pwshLabel;
        if (!snapshot.PowerShell7Installed)
        {
            pwshLabel = loc.GetStringOrFallback("Overview_Terminal_PwshMissing", "PowerShell 7 missing");
        }
        else if (string.IsNullOrWhiteSpace(snapshot.PowerShell7Version))
        {
            pwshLabel = loc.GetStringOrFallback("Overview_Terminal_PwshReady", "PowerShell 7 ready");
        }
        else
        {
            pwshLabel = loc.FormatOrFallback(
                "Overview_Terminal_PwshVersionFormat",
                $"PowerShell 7 v{snapshot.PowerShell7Version}",
                snapshot.PowerShell7Version);
        }

        return loc.FormatOrFallback(
            "Overview_Terminal_SummaryFormat",
            $"{wtLabel} · {pwshLabel} · {installedKitCount}/{totalKitCount} enhancements",
            wtLabel,
            pwshLabel,
            installedKitCount,
            totalKitCount);
    }

    private static bool IsActionableCheckupIssue(CheckupItemResult item)
        => !item.IsDismissed && item.Severity is CheckupSeverity.Warning or CheckupSeverity.Error;

    private static List<OverviewAttentionItem> BuildAttentionItems(
        List<PathShadowConflict> activeConflicts,
        CheckupReport? checkupReport,
        int brokenShortcuts,
        bool proxyAligned,
        ScoopStorageMetrics? storageMetrics,
        TerminalInfraSnapshot? terminalSnapshot,
        ErrorCodeLocalizer localizer)
    {
        var loc = localizer.Localization;
        var items = new List<OverviewAttentionItem>();

        foreach (var conflict in activeConflicts)
        {
            var title = loc.FormatOrFallback(
                "Overview_Todo_PathConflict_Title",
                $"Command '{conflict.CommandName}' shadowed on PATH",
                conflict.CommandName);
            var winningPath = conflict.WinningEntry.FilePath;
            var subtitle = loc.FormatOrFallback(
                "Overview_Todo_PathConflict_Subtitle",
                $"{winningPath} takes precedence over managed version.",
                winningPath);
            items.Add(new OverviewAttentionItem(
                title,
                subtitle,
                OverviewAttentionSeverity.Warning,
                AppPageKey.Sdks,
                new SdksNavigationRequest(SdksSubTab.Diagnostics),
                loc.GetStringOrFallback("Overview_Alert_Action_Inspect", "Inspect")));
        }

        if (checkupReport is not null)
        {
            foreach (var rule in checkupReport.Items)
            {
                if (!IsActionableCheckupIssue(rule))
                {
                    continue;
                }

                var severity = rule.Severity == CheckupSeverity.Error
                    ? OverviewAttentionSeverity.Error
                    : OverviewAttentionSeverity.Warning;
                items.Add(new OverviewAttentionItem(
                    localizer.GetCheckupRuleTitle(rule.RuleId, rule.Title),
                    localizer.GetCheckupRuleSummary(rule.RuleId, rule.Severity, rule.Summary),
                    severity,
                    AppPageKey.Apps,
                    new AppsNavigationRequest(AppsSubTab.Maintenance),
                    loc.GetStringOrFallback("Overview_Todo_Action_Fix", "Go fix"),
                    rule.RequiresElevation));
            }
        }

        if (brokenShortcuts > 0)
        {
            items.Add(new OverviewAttentionItem(
                loc.FormatOrFallback("Overview_Alert_BrokenShortcuts_Title", $"{brokenShortcuts} broken Quick Launch shortcut(s)", brokenShortcuts),
                loc.GetStringOrFallback("Overview_Alert_BrokenShortcuts_Subtitle", "One or more managed shortcuts point to missing targets or need cleanup."),
                OverviewAttentionSeverity.Error,
                AppPageKey.Run,
                new RunNavigationRequest(FilterBrokenOnly: true),
                loc.GetStringOrFallback("Overview_Alert_Action_Repair", "Clean up")));
        }

        if (!proxyAligned)
        {
            items.Add(new OverviewAttentionItem(
                loc.GetStringOrFallback("Overview_Alert_ProxyMismatch_Title", "Proxy configuration mismatch"),
                loc.GetStringOrFallback("Overview_Alert_ProxyMismatch_Subtitle", "Scoop and vfox currently use different proxy settings. Align them in Settings."),
                OverviewAttentionSeverity.Warning,
                AppPageKey.Settings,
                new SettingsNavigationRequest("proxy"),
                loc.GetStringOrFallback("Overview_Alert_Action_Configure", "Configure")));
        }

        if (terminalSnapshot is not null && (!terminalSnapshot.WindowsTerminalInstalled || !terminalSnapshot.PowerShell7Installed))
        {
            items.Add(new OverviewAttentionItem(
                loc.GetStringOrFallback("Overview_Alert_TerminalInfra_Title", "Recommended terminal tools available"),
                loc.GetStringOrFallback("Overview_Alert_TerminalInfra_Subtitle", "Install Windows Terminal or PowerShell 7 via official Microsoft Store / WinGet in Terminal Tools."),
                OverviewAttentionSeverity.Info,
                AppPageKey.Terminal,
                new TerminalNavigationRequest("infra"),
                loc.GetStringOrFallback("Overview_Alert_Action_Configure", "Configure")));
        }

        if (storageMetrics is not null && (storageMetrics.CacheBytes >= 100L * 1024 * 1024 || storageMetrics.OldVersionDirectoryCount >= 5))
        {
            var sizeText = FormatByteSize(storageMetrics.CacheBytes);
            items.Add(new OverviewAttentionItem(
                loc.GetStringOrFallback("Overview_Alert_Storage_Title", "Reclaimable Scoop disk space"),
                loc.FormatOrFallback("Overview_Alert_Storage_Subtitle", $"{sizeText} cached downloads and {storageMetrics.OldVersionDirectoryCount} old version directories can be cleaned.", sizeText, storageMetrics.OldVersionDirectoryCount),
                OverviewAttentionSeverity.Info,
                AppPageKey.Apps,
                new AppsNavigationRequest(AppsSubTab.Maintenance),
                loc.GetStringOrFallback("Overview_Alert_Action_Clean", "Clean up")));
        }

        return items;
    }

    /// <summary>
    /// Formats a byte count into a human-readable size string (B, KB, MB, or GB).
    /// </summary>
    /// <param name="bytes">Byte count to format.</param>
    /// <returns>Formatted size text using invariant numeric formatting.</returns>
    public static string FormatByteSize(long bytes)
    {
        if (bytes < 1024)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");
        }

        var kb = bytes / 1024.0;
        if (kb < 1024.0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{kb:0.0} KB");
        }

        var mb = kb / 1024.0;
        if (mb < 1024.0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{mb:0.0} MB");
        }

        var gb = mb / 1024.0;
        return string.Create(CultureInfo.InvariantCulture, $"{gb:0.00} GB");
    }

    private sealed record OverviewProjection(
        bool ScoopDetected,
        string ScoopRootDisplay,
        IReadOnlyList<ScoopInstalledApp> AllInstalledApps,
        int InstalledAppsCount,
        int UpdatableAppsCount,
        List<ScoopInstalledApp> NormalUpdatableApps,
        int HeldAppsCount,
        int BucketsCount,
        string StorageSummaryDisplay,
        bool VfoxDetected,
        string VfoxVersionDisplay,
        string VfoxPathModeDisplay,
        IReadOnlyList<VfoxInstalledSdk> InstalledSdks,
        IReadOnlyList<VfoxAliasEntry> InstalledAliases,
        int InstalledSdksCount,
        int ActiveGlobalSdksCount,
        int InstalledSdkVersionsCount,
        int ShortcutsCount,
        int HealthyShortcutsCount,
        int BrokenShortcutsCount,
        bool IsRunPathRegistered,
        int CheckupPassedCount,
        int CheckupTotalCount,
        int PendingCheckupIssuesCount,
        int PathConflictsCount,
        int HealthIssuesCount,
        bool IsProxyEnabled,
        bool IsProxyAligned,
        string ProxyStatusSummary,
        string? ProxyEndpointDisplay,
        bool HasTerminalStatus,
        bool IsTerminalReady,
        string TerminalStatusSummary,
        string WtPillText,
        bool WtPillReady,
        string PwshPillText,
        bool PwshPillReady,
        string ScoopPillText,
        bool ScoopPillReady,
        string VfoxPillText,
        bool VfoxPillReady,
        bool HasSelfUpdateAvailable,
        bool HasManualWinRackUpdateAvailable,
        string SelfUpdateSummary,
        string? SelfUpdateCurrentVersion,
        string? SelfUpdateLatestVersion,
        DetachedSelfUpdateEligibility? SelfUpdateEligibility,
        List<OverviewRuntimeChip> RuntimeChips,
        List<OverviewSdkQuickSwitchItem> QuickSwitchers,
        List<OverviewAttentionItem> AttentionItems);
}
