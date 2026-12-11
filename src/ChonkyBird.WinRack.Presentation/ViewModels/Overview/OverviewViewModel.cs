using System.Collections.ObjectModel;
using System.Globalization;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Launcher.Models;
using ChonkyBird.WinRack.Core.Launcher.Services;
using ChonkyBird.WinRack.Core.Orchestration.Diagnostics;
using ChonkyBird.WinRack.Core.Orchestration.Proxy;
using ChonkyBird.WinRack.Core.Orchestration.Terminal;
using ChonkyBird.WinRack.Core.Orchestration.Updates;
using ChonkyBird.WinRack.Core.Scoop.Checkup;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Core.Scoop.Scanner;
using ChonkyBird.WinRack.Core.Vfox.Abstractions;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Core.Vfox.Paths;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.ViewModels.Settings;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;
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
public sealed record OverviewAttentionItem(
    string Title,
    string Subtitle,
    OverviewAttentionSeverity Severity,
    AppPageKey TargetPage,
    object? TargetParameter,
    string ActionLabel);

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
/// Strictly offline workstation Overview dashboard ViewModel aggregating local Scoop apps, <c>vfox</c> SDKs,
/// Win+R shortcuts, Checkup/PATH health, and unified proxy alignment with zero startup network calls.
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
    private readonly Lock _loadSync = new();
    private readonly bool _isInitializing;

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
        IAppLifetimeService? appLifetimeService = null)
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

        _isInitializing = true;
        IsLoading = false;
        ErrorBanner = null;
        ScoopDetected = false;
        ScoopRootDisplay = string.Empty;
        InstalledAppsCount = 0;
        UpdatableAppsCount = 0;
        HeldAppsCount = 0;
        BucketsCount = 0;
        StorageSummaryDisplay = string.Empty;
        VfoxDetected = false;
        VfoxVersionDisplay = string.Empty;
        InstalledSdksCount = 0;
        InstalledSdkVersionsCount = 0;
        ShortcutsCount = 0;
        HealthyShortcutsCount = 0;
        BrokenShortcutsCount = 0;
        CheckupPassedCount = 0;
        CheckupTotalCount = 0;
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
        HasSelfUpdateAvailable = false;
        SelfUpdateSummary = string.Empty;
        HasAttentionItems = false;
        HasActiveRuntimes = false;
        _isInitializing = false;
    }

    /// <summary>
    /// Gets a value indicating whether an offline workstation refresh is currently in progress.
    /// </summary>
    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    /// <summary>
    /// Gets an optional error banner message if loading failed unexpectedly.
    /// </summary>
    [ObservableProperty]
    public partial string? ErrorBanner { get; set; }

    /// <summary>
    /// Gets a value indicating whether <see cref="ErrorBanner"/> is non-empty.
    /// </summary>
    public bool HasErrorBanner => !string.IsNullOrWhiteSpace(ErrorBanner);

    /// <summary>
    /// Gets a value indicating whether a local Scoop installation was detected.
    /// </summary>
    [ObservableProperty]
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
    /// Gets the count of unheld Scoop applications with newer local catalog versions.
    /// </summary>
    [ObservableProperty]
    public partial int UpdatableAppsCount { get; set; }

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
    public partial bool VfoxDetected { get; set; }

    /// <summary>
    /// Gets the resolved <c>vfox</c> status or version label.
    /// </summary>
    [ObservableProperty]
    public partial string VfoxVersionDisplay { get; set; }

    /// <summary>
    /// Gets the count of installed <c>vfox</c> SDK plugins.
    /// </summary>
    [ObservableProperty]
    public partial int InstalledSdksCount { get; set; }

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
    /// Gets a value indicating whether Scoop detected an update for WinRack itself and detached self-update is eligible.
    /// </summary>
    [ObservableProperty]
    public partial bool HasSelfUpdateAvailable { get; set; }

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
    /// Gets installed <c>vfox</c> SDK runtime chips displayed on the Overview dashboard.
    /// </summary>
    public ObservableCollection<OverviewRuntimeChip> ActiveRuntimes { get; } = [];

    /// <summary>
    /// Gets actionable workstation attention items linking directly to target pages.
    /// </summary>
    public ObservableCollection<OverviewAttentionItem> AttentionItems { get; } = [];

    /// <inheritdoc />
    public void Dispose()
    {
        CancellationTokenSource? cts;
        lock (_loadSync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Interlocked.Increment(ref _loadGeneration);
            cts = _loadCts;
            _loadCts = null;
        }

        if (cts is not null)
        {
            cts.Cancel();
            cts.Dispose();
        }
    }

    partial void OnErrorBannerChanged(string? value)
    {
        if (!_isInitializing)
        {
            OnPropertyChanged(nameof(HasErrorBanner));
        }
    }

    /// <summary>
    /// Loads the Overview dashboard using strictly local offline scans (reusing cached Scoop workspace if available).
    /// </summary>
    [RelayCommand]
    private Task LoadAsync(CancellationToken cancellationToken = default)
        => LoadCoreAsync(forceRefresh: false, cancellationToken);

    /// <summary>
    /// Forces a fresh offline scan across Scoop, <c>vfox</c>, Win+R shortcuts, CheckupEngine, PATH conflicts, and proxy state.
    /// </summary>
    [RelayCommand]
    private Task RefreshAsync(CancellationToken cancellationToken = default)
        => LoadCoreAsync(forceRefresh: true, cancellationToken);

    [RelayCommand]
    private void OpenApps()
        => _navigationService.NavigateTo(AppPageKey.Apps, new AppsNavigationRequest(AppsSubTab.Installed));

    [RelayCommand]
    private void OpenAppsUpdates()
        => _navigationService.NavigateTo(AppPageKey.Apps, new AppsNavigationRequest(AppsSubTab.Installed, FilterUpdatesOnly: true));

    [RelayCommand]
    private void OpenAppsExplore()
        => _navigationService.NavigateTo(AppPageKey.Apps, new AppsNavigationRequest(AppsSubTab.Explore));

    [RelayCommand]
    private void OpenAppsMaintenance()
        => _navigationService.NavigateTo(AppPageKey.Apps, new AppsNavigationRequest(AppsSubTab.Maintenance));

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
    private void InvokeAttentionItem(OverviewAttentionItem? item)
    {
        if (item is null)
        {
            return;
        }

        _navigationService.NavigateTo(item.TargetPage, item.TargetParameter);
    }

    private async Task LoadCoreAsync(bool forceRefresh, CancellationToken externalCancellationToken)
    {
        CancellationTokenSource cts;
        long generation;
        lock (_loadSync)
        {
            if (_disposed)
            {
                return;
            }

            _loadCts?.Cancel();
            _loadCts?.Dispose();
            cts = CancellationTokenSource.CreateLinkedTokenSource(externalCancellationToken);
            _loadCts = cts;
            generation = Interlocked.Increment(ref _loadGeneration);
        }

        await _uiDispatcher.EnqueueAsync(() =>
        {
            if (!_disposed && generation == Volatile.Read(ref _loadGeneration))
            {
                IsLoading = true;
                ErrorBanner = null;
            }
        }).ConfigureAwait(false);

        try
        {
            var token = cts.Token;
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
            if (vfoxEnv is not null && !string.IsNullOrWhiteSpace(vfoxEnv.ExecutablePath))
            {
                var sdksResult = await _vfoxService.ListInstalledSdksAsync(token).ConfigureAwait(false);
                if (sdksResult.TryGetSuccess(out var sdks))
                {
                    installedSdks = sdks;
                }
            }

            var shortcutHealthResult = await _shortcutCatalogService.InspectHealthAsync(token).ConfigureAwait(false);
            IReadOnlyList<ShortcutDiagnosticItem> shortcutItems = shortcutHealthResult.TryGetSuccess(out var diagnostics)
                ? diagnostics
                : [];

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
                installedSdks,
                shortcutItems,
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
            }

            cts.Dispose();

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
        IReadOnlyList<VfoxInstalledSdk> installedSdks,
        IReadOnlyList<ShortcutDiagnosticItem> shortcutItems,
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
        var heldCount = installedApps.Count(static a => a.IsHeld);
        var bucketsCount = scoopSnapshot?.Catalog.Buckets.Count ?? 0;
        var storageSummary = FormatStorageSummary(scoopSnapshot?.StorageMetrics, loc);

        var vfoxDetected = vfoxEnv is not null && !string.IsNullOrWhiteSpace(vfoxEnv.ExecutablePath);
        var vfoxVersionDisplay = ResolveVfoxStatusLabel(vfoxEnv, vfoxDetected, loc);
        var installedSdksCount = installedSdks.Count;
        var installedSdkVersionsCount = installedSdks.Sum(static s => s.Versions.Count);

        var runtimeChips = installedSdks
            .Select(s => new OverviewRuntimeChip(
                s.SdkName,
                string.IsNullOrWhiteSpace(s.ActiveGlobalVersion)
                    ? loc.GetStringOrFallback("Overview_Runtime_NoGlobal", "Not pinned")
                    : s.ActiveGlobalVersion,
                s.Versions.Count))
            .ToList();

        var shortcutsCount = shortcutItems.Count;
        var healthyShortcuts = shortcutItems.Count(static s => s.Status == ShortcutHealthStatus.Healthy);
        var brokenShortcuts = shortcutsCount - healthyShortcuts;

        var checkupPassed = checkupReport?.PassCount ?? 0;
        var checkupWarnings = checkupReport?.WarningCount ?? 0;
        var checkupErrors = checkupReport?.ErrorCount ?? 0;
        var checkupTotal = checkupReport is null
            ? 0
            : checkupReport.Items.Count(static i => !i.IsDismissed);

        var activeConflicts = pathReport?.Conflicts.Count(static c => !c.IsIgnoredByVfox) ?? 0;
        var healthIssues = checkupWarnings + checkupErrors + activeConflicts;

        var proxyEnabled = proxySnapshot is not null &&
                           (proxySnapshot.ScoopProxyEnabled || proxySnapshot.VfoxProxyEnabled);
        var proxyAligned = proxySnapshot?.IsAligned ?? true;
        var proxySummary = FormatProxySummary(proxySnapshot, proxyEnabled, proxyAligned, loc);

        var hasTerminalStatus = terminalSnapshot is not null;
        var isTerminalReady = terminalSnapshot is null ||
                              (terminalSnapshot.WindowsTerminalInstalled && terminalSnapshot.PowerShell7Installed);
        var terminalSummary = FormatTerminalSummary(terminalSnapshot, loc);

        var hasSelfUpdate = winRackUpdatableApp is not null && selfUpdateEligibility?.IsEligible == true;
        var selfUpdateCurrent = winRackUpdatableApp?.Version;
        var selfUpdateLatest = winRackUpdatableApp?.LatestVersion;
        var selfUpdateSummary = hasSelfUpdate
            ? loc.FormatOrFallback(
                "Overview_SelfUpdate_Summary",
                $"WinRack v{selfUpdateCurrent} → v{selfUpdateLatest} is available via Scoop detached self-update.",
                selfUpdateCurrent ?? string.Empty,
                selfUpdateLatest ?? string.Empty)
            : string.Empty;

        var attentionItems = BuildAttentionItems(
            updatableCount,
            brokenShortcuts,
            activeConflicts,
            checkupWarnings,
            checkupErrors,
            proxyAligned,
            scoopSnapshot?.StorageMetrics,
            terminalSnapshot,
            loc);

        return new OverviewProjection(
            scoopDetected,
            scoopRootDisplay,
            installedCount,
            updatableCount,
            heldCount,
            bucketsCount,
            storageSummary,
            vfoxDetected,
            vfoxVersionDisplay,
            installedSdksCount,
            installedSdkVersionsCount,
            shortcutsCount,
            healthyShortcuts,
            brokenShortcuts,
            checkupPassed,
            checkupTotal,
            activeConflicts,
            healthIssues,
            proxyEnabled,
            proxyAligned,
            proxySummary,
            proxySnapshot?.EffectiveEndpointDisplay,
            hasTerminalStatus,
            isTerminalReady,
            terminalSummary,
            hasSelfUpdate,
            selfUpdateSummary,
            selfUpdateCurrent,
            selfUpdateLatest,
            selfUpdateEligibility,
            runtimeChips,
            attentionItems);
    }

    private void ApplyProjection(OverviewProjection p)
    {
        ScoopDetected = p.ScoopDetected;
        ScoopRootDisplay = p.ScoopRootDisplay;
        InstalledAppsCount = p.InstalledAppsCount;
        UpdatableAppsCount = p.UpdatableAppsCount;
        HeldAppsCount = p.HeldAppsCount;
        BucketsCount = p.BucketsCount;
        StorageSummaryDisplay = p.StorageSummaryDisplay;
        VfoxDetected = p.VfoxDetected;
        VfoxVersionDisplay = p.VfoxVersionDisplay;
        InstalledSdksCount = p.InstalledSdksCount;
        InstalledSdkVersionsCount = p.InstalledSdkVersionsCount;
        ShortcutsCount = p.ShortcutsCount;
        HealthyShortcutsCount = p.HealthyShortcutsCount;
        BrokenShortcutsCount = p.BrokenShortcutsCount;
        CheckupPassedCount = p.CheckupPassedCount;
        CheckupTotalCount = p.CheckupTotalCount;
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
        HasSelfUpdateAvailable = p.HasSelfUpdateAvailable;
        SelfUpdateSummary = p.SelfUpdateSummary;
        _selfUpdateCurrentVersion = p.SelfUpdateCurrentVersion;
        _selfUpdateLatestVersion = p.SelfUpdateLatestVersion;
        _selfUpdateEligibility = p.SelfUpdateEligibility;

        ActiveRuntimes.Clear();
        foreach (var chip in p.RuntimeChips)
        {
            ActiveRuntimes.Add(chip);
        }

        HasActiveRuntimes = ActiveRuntimes.Count > 0;

        AttentionItems.Clear();
        foreach (var item in p.AttentionItems)
        {
            AttentionItems.Add(item);
        }

        HasAttentionItems = AttentionItems.Count > 0;
    }

    private static string ResolveVfoxStatusLabel(
        VfoxEnvironmentInfo? vfoxEnv,
        bool detected,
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
            $"{wtLabel} · {pwshLabel} · {installedKitCount}/{totalKitCount} kit tools",
            wtLabel,
            pwshLabel,
            installedKitCount,
            totalKitCount);
    }

    private static List<OverviewAttentionItem> BuildAttentionItems(
        int updatableCount,
        int brokenShortcuts,
        int activeConflicts,
        int checkupWarnings,
        int checkupErrors,
        bool proxyAligned,
        ScoopStorageMetrics? storageMetrics,
        TerminalInfraSnapshot? terminalSnapshot,
        ILocalizationService loc)
    {
        var items = new List<OverviewAttentionItem>();

        if (terminalSnapshot is not null && (!terminalSnapshot.WindowsTerminalInstalled || !terminalSnapshot.PowerShell7Installed))
        {
            items.Add(new OverviewAttentionItem(
                loc.GetStringOrFallback("Overview_Alert_TerminalInfra_Title", "Terminal baseline tools incomplete"),
                loc.GetStringOrFallback("Overview_Alert_TerminalInfra_Subtitle", "Install Windows Terminal or PowerShell 7 via official Microsoft Store / WinGet in Terminal Tools."),
                OverviewAttentionSeverity.Info,
                AppPageKey.Terminal,
                new TerminalNavigationRequest("infra"),
                loc.GetStringOrFallback("Overview_Alert_Action_Configure", "Configure")));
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

        if (checkupErrors > 0 || checkupWarnings > 0)
        {
            var severity = checkupErrors > 0 ? OverviewAttentionSeverity.Error : OverviewAttentionSeverity.Warning;
            items.Add(new OverviewAttentionItem(
                loc.FormatOrFallback("Overview_Alert_Checkup_Title", $"{checkupErrors + checkupWarnings} environment checkup finding(s)", checkupErrors + checkupWarnings),
                loc.FormatOrFallback("Overview_Alert_Checkup_Subtitle", $"{checkupErrors} error(s), {checkupWarnings} warning(s) reported by WinRack Checkup.", checkupErrors, checkupWarnings),
                severity,
                AppPageKey.Apps,
                new AppsNavigationRequest(AppsSubTab.Maintenance),
                loc.GetStringOrFallback("Overview_Alert_Action_Review", "Review")));
        }

        if (activeConflicts > 0)
        {
            items.Add(new OverviewAttentionItem(
                loc.FormatOrFallback("Overview_Alert_PathConflicts_Title", $"{activeConflicts} PATH shadow conflict(s)", activeConflicts),
                loc.GetStringOrFallback("Overview_Alert_PathConflicts_Subtitle", "Multiple executables share a command name on effective Windows PATH."),
                OverviewAttentionSeverity.Warning,
                AppPageKey.Sdks,
                new SdksNavigationRequest(SdksSubTab.Diagnostics),
                loc.GetStringOrFallback("Overview_Alert_Action_Inspect", "Inspect")));
        }

        if (brokenShortcuts > 0)
        {
            items.Add(new OverviewAttentionItem(
                loc.FormatOrFallback("Overview_Alert_BrokenShortcuts_Title", $"{brokenShortcuts} broken Win+R shortcut(s)", brokenShortcuts),
                loc.GetStringOrFallback("Overview_Alert_BrokenShortcuts_Subtitle", "One or more managed shortcuts point to missing targets or need reconciliation."),
                OverviewAttentionSeverity.Error,
                AppPageKey.Run,
                new RunNavigationRequest(FilterBrokenOnly: true),
                loc.GetStringOrFallback("Overview_Alert_Action_Repair", "Repair")));
        }

        if (updatableCount > 0)
        {
            items.Add(new OverviewAttentionItem(
                loc.FormatOrFallback("Overview_Alert_Updates_Title", $"{updatableCount} Scoop package update(s) ready", updatableCount),
                loc.GetStringOrFallback("Overview_Alert_Updates_Subtitle", "Newer versions were found in your local Scoop bucket index."),
                OverviewAttentionSeverity.Info,
                AppPageKey.Apps,
                new AppsNavigationRequest(AppsSubTab.Installed, FilterUpdatesOnly: true),
                loc.GetStringOrFallback("Overview_Alert_Action_ViewUpdates", "View updates")));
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
        int InstalledAppsCount,
        int UpdatableAppsCount,
        int HeldAppsCount,
        int BucketsCount,
        string StorageSummaryDisplay,
        bool VfoxDetected,
        string VfoxVersionDisplay,
        int InstalledSdksCount,
        int InstalledSdkVersionsCount,
        int ShortcutsCount,
        int HealthyShortcutsCount,
        int BrokenShortcutsCount,
        int CheckupPassedCount,
        int CheckupTotalCount,
        int PathConflictsCount,
        int HealthIssuesCount,
        bool IsProxyEnabled,
        bool IsProxyAligned,
        string ProxyStatusSummary,
        string? ProxyEndpointDisplay,
        bool HasTerminalStatus,
        bool IsTerminalReady,
        string TerminalStatusSummary,
        bool HasSelfUpdateAvailable,
        string SelfUpdateSummary,
        string? SelfUpdateCurrentVersion,
        string? SelfUpdateLatestVersion,
        DetachedSelfUpdateEligibility? SelfUpdateEligibility,
        List<OverviewRuntimeChip> RuntimeChips,
        List<OverviewAttentionItem> AttentionItems);
}
