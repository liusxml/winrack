using System.Collections.ObjectModel;
using ChonkyBird.WinRack.Core.Foundation.Elevation;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Orchestration.Proxy;
using ChonkyBird.WinRack.Core.Scoop.Checkup;
using ChonkyBird.WinRack.Core.Scoop.Config;
using ChonkyBird.WinRack.Core.Scoop.Execution;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Core.Scoop.Paths;
using ChonkyBird.WinRack.Core.Scoop.Scanner;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.ViewModels.Overview;
using ChonkyBird.WinRack.Presentation.ViewModels.Settings;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ChonkyBird.WinRack.Presentation.ViewModels.Apps;

/// <summary>
/// ViewModel driving Scoop environment diagnostics (<see cref="ICheckupEngine"/>),
/// Scoop core configuration (<c>aria2</c>, <c>use_lessmsi</c>, <c>use_external_7zip</c>),
/// disk/cache cleanup metrics, read-only unified proxy status, and the standalone manual Windows Defender exclusion button.
/// </summary>
public sealed partial class AppsMaintenanceViewModel : ObservableObject, IDisposable
{
    private readonly ICheckupEngine _checkupEngine;
    private readonly IScoopCommandExecutor _commandExecutor;
    private readonly WinRackSettingsStore _settingsStore;
    private readonly IScoopPathResolver _scoopPathResolver;
    private readonly IElevationHelper _elevationHelper;
    private readonly TaskDrawerViewModel _taskDrawer;
    private readonly IDialogService _dialogService;
    private readonly ErrorCodeLocalizer _errorCodeLocalizer;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly ScoopWorkspaceStore? _workspaceStore;
    private readonly ScoopConfigStore? _scoopConfigStore;
    private readonly IUnifiedProxyService? _unifiedProxyService;
    private readonly INavigationService? _navigationService;
    private readonly IClipboardService? _clipboardService;
    private readonly IShellLauncher? _shellLauncher;
    private readonly Lock _checkupSync = new();
    private CancellationTokenSource? _checkupCts;
    private long _checkupGeneration;
    private bool _disposed;

    /// <summary>
    /// Initializes a new <see cref="AppsMaintenanceViewModel"/>.
    /// </summary>
    /// <param name="checkupEngine">Unified CheckupEngine service.</param>
    /// <param name="commandExecutor">Scoop CLI executor for cleanup actions.</param>
    /// <param name="settingsStore">Settings persistence store providing <c>customScoopRoot</c>.</param>
    /// <param name="scoopPathResolver">Scoop root path resolver for live Defender exclusion targeting.</param>
    /// <param name="elevationHelper">Restricted-ACL UAC elevation service for manual Defender exclusion.</param>
    /// <param name="taskDrawer">Bottom task output drawer ViewModel.</param>
    /// <param name="dialogService">Confirmation dialog abstraction.</param>
    /// <param name="errorCodeLocalizer">Error and localized resource helper.</param>
    /// <param name="uiDispatcher">UI thread dispatcher.</param>
    /// <param name="workspaceStore">Optional Scoop workspace store providing disk/cache storage metrics.</param>
    /// <param name="scoopConfigStore">Optional Scoop <c>config.json</c> store for core download/extraction settings.</param>
    /// <param name="unifiedProxyService">Optional unified proxy service for read-only proxy status summary.</param>
    /// <param name="navigationService">Optional navigation service for jumping to unified proxy settings.</param>
    /// <param name="clipboardService">Optional clipboard service for copying resolved Scoop directories.</param>
    /// <param name="shellLauncher">Optional shell launcher for opening resolved Scoop directories in Explorer.</param>
    public AppsMaintenanceViewModel(
        ICheckupEngine checkupEngine,
        IScoopCommandExecutor commandExecutor,
        WinRackSettingsStore settingsStore,
        IScoopPathResolver scoopPathResolver,
        IElevationHelper elevationHelper,
        TaskDrawerViewModel taskDrawer,
        IDialogService dialogService,
        ErrorCodeLocalizer errorCodeLocalizer,
        IUiDispatcher uiDispatcher,
        ScoopWorkspaceStore? workspaceStore = null,
        ScoopConfigStore? scoopConfigStore = null,
        IUnifiedProxyService? unifiedProxyService = null,
        INavigationService? navigationService = null,
        IClipboardService? clipboardService = null,
        IShellLauncher? shellLauncher = null)
    {
        ArgumentNullException.ThrowIfNull(checkupEngine);
        ArgumentNullException.ThrowIfNull(commandExecutor);
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(scoopPathResolver);
        ArgumentNullException.ThrowIfNull(elevationHelper);
        ArgumentNullException.ThrowIfNull(taskDrawer);
        ArgumentNullException.ThrowIfNull(dialogService);
        ArgumentNullException.ThrowIfNull(errorCodeLocalizer);
        ArgumentNullException.ThrowIfNull(uiDispatcher);

        _checkupEngine = checkupEngine;
        _commandExecutor = commandExecutor;
        _settingsStore = settingsStore;
        _scoopPathResolver = scoopPathResolver;
        _elevationHelper = elevationHelper;
        _taskDrawer = taskDrawer;
        _dialogService = dialogService;
        _errorCodeLocalizer = errorCodeLocalizer;
        _uiDispatcher = uiDispatcher;
        _workspaceStore = workspaceStore;
        _scoopConfigStore = scoopConfigStore;
        _unifiedProxyService = unifiedProxyService;
        _navigationService = navigationService;
        _clipboardService = clipboardService;
        _shellLauncher = shellLauncher;

        IsRunningCheckup = false;
        IncludeExternalScoopCheckup = false;
        PassCount = 0;
        WarningCount = 0;
        ErrorCount = 0;
        DismissedCount = 0;
        CacheSizeDisplay = OverviewViewModel.FormatByteSize(0);
        CacheFileCount = 0;
        OldVersionDirectoryCount = 0;
        AppsWithOldVersionsCount = 0;
        if (_workspaceStore?.CurrentSnapshot?.StorageMetrics is { } initialStorage)
        {
            ApplyStorageMetrics(initialStorage);
        }
        Aria2Enabled = false;
        Aria2FallbackEnabled = true;
        Aria2SplitCount = 8;
        UseLessMsi = false;
        UseExternal7Zip = false;
        UseIsolatedPath = false;
        UseSqliteCache = false;
        ShowUpdateLog = true;
        AutostashOnConflict = false;
        UseGitHistory = true;
        CatStyleFull = false;
        GlobalPathDisplay = null;
        ScoopUserRootDisplay = null;
        ScoopGlobalRootDisplay = null;
        HasScoopUserRootFolder = false;
        HasScoopGlobalRootFolder = false;
        IsSavingScoopConfig = false;
        IsScoopProxySyncedWithWinRack = true;
        ProxyStatusSummary = _errorCodeLocalizer.Localization.GetStringOrFallback("Overview_Proxy_Disabled", "Direct connection (proxy off)");
        ProxyEndpointDisplay = null;
        StatusMessage = null;
        ErrorBanner = null;
    }

    /// <summary>
    /// Gets the supported <c>aria2-split</c> concurrency presets exposed in the Scoop configuration card.
    /// </summary>
    public IReadOnlyList<int> AvailableAria2SplitCounts { get; } = [5, 8, 16];

    /// <summary>
    /// Gets the evaluated baseline recommendation rules.
    /// </summary>
    public ObservableCollection<CheckupItemResult> BaselineItems { get; } = [];

    /// <summary>
    /// Gets the evaluated prerequisite system health rules.
    /// </summary>
    public ObservableCollection<CheckupItemResult> SystemHealthItems { get; } = [];

    /// <summary>
    /// Gets optional notices parsed from native <c>scoop checkup</c> output.
    /// </summary>
    public ObservableCollection<CheckupOutputNotice> ExternalNotices { get; } = [];

    /// <summary>
    /// Gets a value indicating whether CheckupEngine evaluation is executing.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSyncProxyFromWinRack))]
    [NotifyCanExecuteChangedFor(nameof(SyncProxyFromWinRackCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunCheckupCommand))]
    public partial bool IsRunningCheckup { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether native <c>scoop checkup</c> subprocess output should also run.
    /// </summary>
    [ObservableProperty]
    public partial bool IncludeExternalScoopCheckup { get; set; }

    /// <summary>
    /// Gets the count of passing rules in the latest Checkup report.
    /// </summary>
    [ObservableProperty]
    public partial int PassCount { get; set; }

    /// <summary>
    /// Gets the count of active warning/info/policy-locked rules in the latest Checkup report.
    /// </summary>
    [ObservableProperty]
    public partial int WarningCount { get; set; }

    /// <summary>
    /// Gets the count of active error rules in the latest Checkup report.
    /// </summary>
    [ObservableProperty]
    public partial int ErrorCount { get; set; }

    /// <summary>
    /// Gets the count of dismissed baseline rules in the latest Checkup report.
    /// </summary>
    [ObservableProperty]
    public partial int DismissedCount { get; set; }

    /// <summary>
    /// Gets the formatted total download cache size across local Scoop roots.
    /// </summary>
    [ObservableProperty]
    public partial string CacheSizeDisplay { get; set; }

    /// <summary>
    /// Gets the number of files currently stored in local Scoop cache directories.
    /// </summary>
    [ObservableProperty]
    public partial int CacheFileCount { get; set; }

    /// <summary>
    /// Gets the number of non-active old version directories across Scoop apps.
    /// </summary>
    [ObservableProperty]
    public partial int OldVersionDirectoryCount { get; set; }

    /// <summary>
    /// Gets the count of distinct installed Scoop apps retaining at least one old version directory.
    /// </summary>
    [ObservableProperty]
    public partial int AppsWithOldVersionsCount { get; set; }

    /// <summary>
    /// Gets or sets Scoop's <c>aria2-enabled</c> configuration toggle.
    /// </summary>
    [ObservableProperty]
    public partial bool Aria2Enabled { get; set; }

    /// <summary>
    /// Gets or sets Scoop's <c>aria2-fallback-enabled</c> configuration toggle (Scoop v0.6.0 default: <see langword="true"/>).
    /// </summary>
    [ObservableProperty]
    public partial bool Aria2FallbackEnabled { get; set; }

    /// <summary>
    /// Gets or sets Scoop's <c>aria2-split</c> download concurrency value (<c>5</c>, <c>8</c>, or <c>16</c>).
    /// </summary>
    [ObservableProperty]
    public partial int Aria2SplitCount { get; set; }

    /// <summary>
    /// Gets or sets Scoop's <c>use_lessmsi</c> configuration toggle.
    /// </summary>
    [ObservableProperty]
    public partial bool UseLessMsi { get; set; }

    /// <summary>
    /// Gets or sets Scoop's <c>use_external_7zip</c> configuration toggle.
    /// </summary>
    [ObservableProperty]
    public partial bool UseExternal7Zip { get; set; }

    /// <summary>
    /// Gets or sets Scoop's <c>use_isolated_path</c> configuration toggle.
    /// </summary>
    [ObservableProperty]
    public partial bool UseIsolatedPath { get; set; }

    /// <summary>
    /// Gets or sets Scoop's <c>use_sqlite_cache</c> configuration toggle.
    /// </summary>
    [ObservableProperty]
    public partial bool UseSqliteCache { get; set; }

    /// <summary>
    /// Gets or sets Scoop's <c>show_update_log</c> configuration toggle.
    /// </summary>
    [ObservableProperty]
    public partial bool ShowUpdateLog { get; set; }

    /// <summary>
    /// Gets or sets Scoop's <c>autostash_on_conflict</c> configuration toggle.
    /// </summary>
    [ObservableProperty]
    public partial bool AutostashOnConflict { get; set; }

    /// <summary>
    /// Gets or sets Scoop's <c>use_git_history</c> configuration toggle (Scoop v0.6.0 default: <see langword="true"/>).
    /// </summary>
    [ObservableProperty]
    public partial bool UseGitHistory { get; set; }

    /// <summary>
    /// Gets or sets whether Scoop's <c>cat_style</c> is configured to <c>full</c> for syntax-highlighted manifest viewing.
    /// </summary>
    [ObservableProperty]
    public partial bool CatStyleFull { get; set; }

    /// <summary>
    /// Gets the read-only configured Scoop <c>global_path</c> value, if present.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConfiguredGlobalPathOverrideDisplay))]
    [NotifyPropertyChangedFor(nameof(HasDistinctConfiguredGlobalPath))]
    [NotifyCanExecuteChangedFor(nameof(CopyConfiguredGlobalPathCommand))]
    public partial string? GlobalPathDisplay { get; set; }

    /// <summary>
    /// Gets the resolved Scoop user installation directory for read-only display and quick actions.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasScoopDirectories))]
    [NotifyCanExecuteChangedFor(nameof(CopyScoopUserRootCommand))]
    [NotifyCanExecuteChangedFor(nameof(OpenScoopUserRootCommand))]
    public partial string? ScoopUserRootDisplay { get; set; }

    /// <summary>
    /// Gets the resolved Scoop global installation directory for read-only display and quick actions.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasScoopDirectories))]
    [NotifyPropertyChangedFor(nameof(ShowScoopGlobalNotCreatedBadge))]
    [NotifyPropertyChangedFor(nameof(ConfiguredGlobalPathOverrideDisplay))]
    [NotifyPropertyChangedFor(nameof(HasDistinctConfiguredGlobalPath))]
    [NotifyCanExecuteChangedFor(nameof(CopyScoopGlobalRootCommand))]
    [NotifyCanExecuteChangedFor(nameof(OpenScoopGlobalRootCommand))]
    [NotifyCanExecuteChangedFor(nameof(CopyConfiguredGlobalPathCommand))]
    public partial string? ScoopGlobalRootDisplay { get; set; }

    /// <summary>
    /// Gets a value indicating whether the resolved Scoop user directory currently exists on disk.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenScoopUserRootCommand))]
    public partial bool HasScoopUserRootFolder { get; set; }

    /// <summary>
    /// Gets a value indicating whether the resolved Scoop global directory currently exists on disk.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowScoopGlobalNotCreatedBadge))]
    [NotifyCanExecuteChangedFor(nameof(OpenScoopGlobalRootCommand))]
    public partial bool HasScoopGlobalRootFolder { get; set; }

    /// <summary>
    /// Gets a value indicating whether at least one resolved Scoop directory is available to display.
    /// </summary>
    public bool HasScoopDirectories
        => !string.IsNullOrWhiteSpace(ScoopUserRootDisplay) || !string.IsNullOrWhiteSpace(ScoopGlobalRootDisplay);

    /// <summary>
    /// Gets a value indicating whether the Scoop global directory path is known but not yet created on disk.
    /// </summary>
    public bool ShowScoopGlobalNotCreatedBadge
        => !string.IsNullOrWhiteSpace(ScoopGlobalRootDisplay) && !HasScoopGlobalRootFolder;

    /// <summary>
    /// Gets the configured <c>config.json</c> <c>global_path</c> when it differs from <see cref="ScoopGlobalRootDisplay"/>
    /// (for example when <c>SCOOP_GLOBAL</c> overrides <c>global_path</c>).
    /// </summary>
    public string? ConfiguredGlobalPathOverrideDisplay
        => HasDistinctConfiguredGlobalPath ? GlobalPathDisplay : null;

    /// <summary>
    /// Gets a value indicating whether <c>config.json</c> specifies a <c>global_path</c> distinct from the active resolved global root.
    /// </summary>
    public bool HasDistinctConfiguredGlobalPath
        => !string.IsNullOrWhiteSpace(GlobalPathDisplay) &&
           !string.Equals(GlobalPathDisplay.Trim(), ScoopGlobalRootDisplay?.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Gets a value indicating whether Scoop <c>config.json</c> toggles are currently saving.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSyncProxyFromWinRack))]
    [NotifyCanExecuteChangedFor(nameof(SyncProxyFromWinRackCommand))]
    public partial bool IsSavingScoopConfig { get; set; }

    /// <summary>
    /// Gets a value indicating whether Scoop's current proxy matches WinRack's saved unified proxy preference.
    /// </summary>
    [ObservableProperty]
    public partial bool IsScoopProxySyncedWithWinRack { get; set; }

    /// <summary>
    /// Gets a value indicating whether Scoop proxy synchronization from WinRack is currently actionable.
    /// </summary>
    public bool CanSyncProxyFromWinRack => _unifiedProxyService is not null && !IsSavingScoopConfig && !IsRunningCheckup;

    /// <summary>
    /// Gets the read-only localized summary of the unified Scoop + <c>vfox</c> proxy state.
    /// </summary>
    [ObservableProperty]
    public partial string ProxyStatusSummary { get; set; }

    /// <summary>
    /// Gets the read-only secret-redacted proxy endpoint summary, if configured.
    /// </summary>
    [ObservableProperty]
    public partial string? ProxyEndpointDisplay { get; set; }

    /// <summary>
    /// Gets the status confirmation text from the latest maintenance action.
    /// </summary>
    [ObservableProperty]
    public partial string? StatusMessage { get; set; }

    /// <summary>
    /// Gets an error banner message if a diagnostic, fix, cleanup, or UAC action failed.
    /// </summary>
    [ObservableProperty]
    public partial string? ErrorBanner { get; set; }

    private bool CanRunCheckup() => !IsRunningCheckup;

    [RelayCommand(CanExecute = nameof(CanRunCheckup))]
    private async Task RunCheckupAsync(CancellationToken cancellationToken = default)
    {
        CancellationTokenSource runCts;
        CancellationToken token;
        long generation;
        lock (_checkupSync)
        {
            if (_disposed)
            {
                return;
            }

            if (_checkupCts is { } previousCts)
            {
                _checkupCts = null;
                previousCts.Cancel();
            }

            runCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            token = runCts.Token;
            _checkupCts = runCts;
            generation = Interlocked.Increment(ref _checkupGeneration);
        }

        await _uiDispatcher.EnqueueAsync(() =>
        {
            if (generation == Volatile.Read(ref _checkupGeneration))
            {
                IsRunningCheckup = true;
                ErrorBanner = null;
            }
        }).ConfigureAwait(false);

        var includeExternal = IncludeExternalScoopCheckup;

        try
        {
            var checkupTask = Task.Run(
                () => _checkupEngine.RunAsync(includeExternal, token).AsTask(),
                token);
            var storageTask = LoadStorageMetricsBestEffortAsync(forceRefresh: false, token);
            var scoopConfigTask = _scoopConfigStore is not null
                ? Task.Run(() => (WinRackResult<ScoopConfigSnapshot>?)_scoopConfigStore.ReadConfig(), token)
                : Task.FromResult<WinRackResult<ScoopConfigSnapshot>?>(null);
            var scoopRootsTask = Task.Run(
                () => ResolveScoopDirectoriesBestEffortAsync(token),
                token);
            var proxyStateTask = _unifiedProxyService is not null
                ? ReadProxyStateNullableAsync(_unifiedProxyService, token)
                : Task.FromResult<WinRackResult<UnifiedProxySnapshot>?>(null);

            await Task.WhenAll(checkupTask, storageTask, scoopConfigTask, scoopRootsTask, proxyStateTask).ConfigureAwait(false);

            var result = await checkupTask.ConfigureAwait(false);
            var storageMetrics = await storageTask.ConfigureAwait(false);
            var scoopConfig = await scoopConfigTask.ConfigureAwait(false);
            var scoopRoots = await scoopRootsTask.ConfigureAwait(false);
            var proxyState = await proxyStateTask.ConfigureAwait(false);

            await _uiDispatcher.EnqueueAsync(() =>
            {
                if (generation != Volatile.Read(ref _checkupGeneration))
                {
                    return;
                }

                if (result.TryGetSuccess(out var report))
                {
                    ApplyReport(report);
                }
                else if (result.TryGetFailure(out var failure))
                {
                    ErrorBanner = _errorCodeLocalizer.FormatFailure(failure);
                }

                ApplyStorageMetrics(storageMetrics);
                ScoopUserRootDisplay = scoopRoots.UserRoot;
                HasScoopUserRootFolder = scoopRoots.UserFolderExists;
                ScoopGlobalRootDisplay = scoopRoots.GlobalRoot;
                HasScoopGlobalRootFolder = scoopRoots.GlobalFolderExists;

                if (scoopConfig is { } cfgResult && cfgResult.TryGetSuccess(out var cfg))
                {
                    Aria2Enabled = cfg.Aria2Enabled == true;
                    Aria2FallbackEnabled = cfg.Aria2FallbackEnabled != false;
                    Aria2SplitCount = NormalizeAria2Split(cfg.Aria2Split);
                    UseLessMsi = cfg.UseLessMsi == true;
                    UseExternal7Zip = cfg.UseExternal7Zip == true;
                    UseIsolatedPath = cfg.UseIsolatedPath == true;
                    UseSqliteCache = cfg.UseSqliteCache == true;
                    ShowUpdateLog = cfg.ShowUpdateLog != false;
                    AutostashOnConflict = cfg.AutostashOnConflict == true;
                    UseGitHistory = cfg.UseGitHistory != false;
                    CatStyleFull = string.Equals(cfg.CatStyle?.Trim(), "full", StringComparison.OrdinalIgnoreCase);
                    GlobalPathDisplay = string.IsNullOrWhiteSpace(cfg.GlobalPath) ? null : cfg.GlobalPath;
                    if (string.IsNullOrWhiteSpace(ScoopGlobalRootDisplay) && !string.IsNullOrWhiteSpace(GlobalPathDisplay))
                    {
                        ScoopGlobalRootDisplay = GlobalPathDisplay;
                        HasScoopGlobalRootFolder = LocalPathGuard.TryNormalizeLocalPath(GlobalPathDisplay, out var safeCfgGlobal) &&
                            Directory.Exists(safeCfgGlobal);
                    }
                }

                if (proxyState is { } prxResult && prxResult.TryGetSuccess(out var prx))
                {
                    ApplyProxySummary(prx);
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore user-initiated or superseded cancellation.
        }
        finally
        {
            lock (_checkupSync)
            {
                if (ReferenceEquals(_checkupCts, runCts))
                {
                    _checkupCts = null;
                }

                runCts.Dispose();
            }

            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() =>
            {
                if (generation == Volatile.Read(ref _checkupGeneration))
                {
                    IsRunningCheckup = false;
                }
            }).ConfigureAwait(false);
        }
    }

    private static async Task<WinRackResult<UnifiedProxySnapshot>?> ReadProxyStateNullableAsync(
        IUnifiedProxyService proxyService,
        CancellationToken cancellationToken)
        => await proxyService.ReadStateAsync(cancellationToken).ConfigureAwait(false);

    [RelayCommand]
    private async Task SaveScoopConfigAsync(CancellationToken cancellationToken = default)
    {
        if (_scoopConfigStore is null)
        {
            return;
        }

        await _uiDispatcher.EnqueueAsync(() =>
        {
            IsSavingScoopConfig = true;
            ErrorBanner = null;
            StatusMessage = null;
        }).ConfigureAwait(false);

        try
        {
            var split = NormalizeAria2Split(Aria2SplitCount);
            var updates = new Dictionary<string, ScoopConfigValue>(StringComparer.Ordinal)
            {
                ["aria2-enabled"] = ScoopConfigValue.FromBoolean(Aria2Enabled),
                ["aria2-fallback-enabled"] = ScoopConfigValue.FromBoolean(Aria2FallbackEnabled),
                ["aria2-split"] = ScoopConfigValue.FromInt32(split),
                ["aria2-max-connection-per-server"] = ScoopConfigValue.FromInt32(split),
                ["use_lessmsi"] = ScoopConfigValue.FromBoolean(UseLessMsi),
                ["use_external_7zip"] = ScoopConfigValue.FromBoolean(UseExternal7Zip),
                ["use_isolated_path"] = ScoopConfigValue.FromBoolean(UseIsolatedPath),
                ["use_sqlite_cache"] = ScoopConfigValue.FromBoolean(UseSqliteCache),
                ["show_update_log"] = ScoopConfigValue.FromBoolean(ShowUpdateLog),
                ["autostash_on_conflict"] = ScoopConfigValue.FromBoolean(AutostashOnConflict),
                ["use_git_history"] = ScoopConfigValue.FromBoolean(UseGitHistory),
                ["cat_style"] = CatStyleFull ? ScoopConfigValue.FromString("full") : ScoopConfigValue.Remove,
            };

            var result = await _scoopConfigStore
                .UpdateValuesAsync(updates, "Update Scoop download and extraction settings", cancellationToken)
                .ConfigureAwait(false);

            await _uiDispatcher.EnqueueAsync(() =>
            {
                if (result.TryGetFailure(out var failure))
                {
                    ErrorBanner = _errorCodeLocalizer.FormatFailure(failure);
                    return;
                }

                StatusMessage = _errorCodeLocalizer.Localization.GetStringOrFallback(
                    "Maintenance_ScoopConfigSaved",
                    "Saved Scoop core settings to config.json.");
            }).ConfigureAwait(false);
        }
        finally
        {
            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() => IsSavingScoopConfig = false).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private void OpenProxySettings()
        => _navigationService?.NavigateTo(AppPageKey.Settings, new SettingsNavigationRequest("proxy"));

    private bool CanCopyScoopUserRoot() => _clipboardService is not null && !string.IsNullOrWhiteSpace(ScoopUserRootDisplay);

    [RelayCommand(CanExecute = nameof(CanCopyScoopUserRoot))]
    private void CopyScoopUserRoot()
        => CopyDirectoryPath(ScoopUserRootDisplay);

    private bool CanOpenScoopUserRoot() => _shellLauncher is not null && HasScoopUserRootFolder && !string.IsNullOrWhiteSpace(ScoopUserRootDisplay);

    [RelayCommand(CanExecute = nameof(CanOpenScoopUserRoot))]
    private void OpenScoopUserRoot()
    {
        if (!string.IsNullOrWhiteSpace(ScoopUserRootDisplay))
        {
            _shellLauncher?.RevealInExplorer(ScoopUserRootDisplay);
        }
    }

    private bool CanCopyScoopGlobalRoot() => _clipboardService is not null && !string.IsNullOrWhiteSpace(ScoopGlobalRootDisplay);

    [RelayCommand(CanExecute = nameof(CanCopyScoopGlobalRoot))]
    private void CopyScoopGlobalRoot()
        => CopyDirectoryPath(ScoopGlobalRootDisplay);

    private bool CanOpenScoopGlobalRoot() => _shellLauncher is not null && HasScoopGlobalRootFolder && !string.IsNullOrWhiteSpace(ScoopGlobalRootDisplay);

    [RelayCommand(CanExecute = nameof(CanOpenScoopGlobalRoot))]
    private void OpenScoopGlobalRoot()
    {
        if (!string.IsNullOrWhiteSpace(ScoopGlobalRootDisplay))
        {
            _shellLauncher?.RevealInExplorer(ScoopGlobalRootDisplay);
        }
    }

    private bool CanCopyConfiguredGlobalPath() => _clipboardService is not null && HasDistinctConfiguredGlobalPath;

    [RelayCommand(CanExecute = nameof(CanCopyConfiguredGlobalPath))]
    private void CopyConfiguredGlobalPath()
        => CopyDirectoryPath(GlobalPathDisplay);

    private void CopyDirectoryPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || _clipboardService is null)
        {
            return;
        }

        _clipboardService.SetText(path);
        StatusMessage = _errorCodeLocalizer.Localization.FormatOrFallback(
            "AppsMaintenance_PathCopied",
            $"Copied path: {path}",
            path);
    }

    private async Task<(string? UserRoot, bool UserFolderExists, string? GlobalRoot, bool GlobalFolderExists)> ResolveScoopDirectoriesBestEffortAsync(
        CancellationToken cancellationToken)
    {
        var loaded = await _settingsStore.LoadReadOnlyNoRepairAsync(cancellationToken).ConfigureAwait(false);
        var settings = loaded.TryGetSuccess(out var res) ? res.Settings : null;
        var resolved = _scoopPathResolver.Resolve(settings);
        if (!resolved.TryGetSuccess(out var roots))
        {
            return (null, false, null, false);
        }

        var userFolderExists = LocalPathGuard.TryNormalizeLocalPath(roots.UserRoot, out var safeUser) && Directory.Exists(safeUser);
        var globalFolderExists = LocalPathGuard.TryNormalizeLocalPath(roots.GlobalRoot, out var safeGlobal) && Directory.Exists(safeGlobal);
        return (roots.UserRoot, userFolderExists, roots.GlobalRoot, globalFolderExists);
    }

    [RelayCommand(CanExecute = nameof(CanSyncProxyFromWinRack))]
    private async Task SyncProxyFromWinRackAsync(CancellationToken cancellationToken = default)
    {
        if (_unifiedProxyService is null)
        {
            return;
        }

        await _uiDispatcher.EnqueueAsync(() =>
        {
            IsSavingScoopConfig = true;
            ErrorBanner = null;
            StatusMessage = null;
        }).ConfigureAwait(false);

        try
        {
            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var writeScope = _taskDrawer.TrackWriteOperation(writeCts);

            var syncResult = await _unifiedProxyService
                .SyncScoopFromWinRackAsync(writeCts.Token)
                .ConfigureAwait(false);

            await _uiDispatcher.EnqueueAsync(() =>
            {
                if (!syncResult.TryGetSuccess(out var outcome))
                {
                    syncResult.TryGetFailure(out var failure);
                    ErrorBanner = _errorCodeLocalizer.FormatFailure(failure);
                    return;
                }

                ApplyProxySummary(outcome.Snapshot);
                if (outcome.ScoopFailure is { } scoopFailure)
                {
                    ErrorBanner = _errorCodeLocalizer.FormatFailure(scoopFailure);
                    return;
                }

                StatusMessage = _errorCodeLocalizer.Localization.GetStringOrFallback(
                    "Maintenance_ProxySyncedFromWinRack",
                    "Synced WinRack unified proxy settings into Scoop config.json.");
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation triggered cleanly on window shutdown.
        }
        finally
        {
            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() => IsSavingScoopConfig = false).ConfigureAwait(false);
        }
    }

    private static int NormalizeAria2Split(int? value)
        => value is 5 or 8 or 16 ? value.Value : 8;

    [RelayCommand]
    private async Task ApplyRuleFixAsync(CheckupItemResult? item, CancellationToken cancellationToken = default)
    {
        if (item is null || !item.CanAutoFix)
        {
            return;
        }

        var localizedTitle = _errorCodeLocalizer.GetCheckupRuleTitle(item.RuleId, item.Title);
        if (item.RequiresElevation)
        {
            var confirmTitle = _errorCodeLocalizer.Localization.GetStringOrFallback("Dialog_CheckupElevation_Title", "Administrator elevation required");
            var confirmMessage = _errorCodeLocalizer.Localization.FormatOrFallback(
                "Dialog_CheckupElevation_Message",
                $"Apply \"{localizedTitle}\" using administrator UAC elevation?",
                localizedTitle);
            var confirmAction = _errorCodeLocalizer.Localization.GetStringOrFallback("Dialog_CheckupElevation_PrimaryAction", "Apply as administrator");
            var confirmed = await _dialogService.ShowConfirmationAsync(confirmTitle, confirmMessage, confirmAction, closeActionText: null, cancellationToken)
                .ConfigureAwait(false);
            if (!confirmed)
            {
                return;
            }
        }

        var taskTitle = _errorCodeLocalizer.Localization.FormatOrFallback(
            "Task_CheckupFixTitle",
            $"Applying {localizedTitle}",
            localizedTitle);

        var fixResult = await _taskDrawer.RunTaskAsync(
            taskTitle,
            async (_, ct) => await _checkupEngine.ApplyFixAsync(item.RuleId, ct).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
        if (fixResult.TryGetFailure(out var failure))
        {
            await _uiDispatcher.EnqueueAsync(() => ErrorBanner = _errorCodeLocalizer.FormatFailure(failure))
                .ConfigureAwait(false);
            return;
        }

        await _uiDispatcher.EnqueueAsync(() => StatusMessage = _errorCodeLocalizer.Localization.FormatOrFallback(
            "Maintenance_FixApplied",
            $"Applied fix for {localizedTitle}.",
            localizedTitle)).ConfigureAwait(false);

        await RunCheckupAsync(cancellationToken).ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task ToggleDismissRuleAsync(CheckupItemResult? item, CancellationToken cancellationToken = default)
    {
        if (item is null || item.Category != CheckupRuleCategory.Baseline)
        {
            return;
        }

        var targetDismissed = !item.IsDismissed;
        var result = await _checkupEngine.SetRuleDismissedAsync(item.RuleId, targetDismissed, cancellationToken)
            .ConfigureAwait(false);
        if (result.TryGetFailure(out var failure))
        {
            await _uiDispatcher.EnqueueAsync(() => ErrorBanner = _errorCodeLocalizer.FormatFailure(failure))
                .ConfigureAwait(false);
            return;
        }

        await RunCheckupAsync(cancellationToken).ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task CleanupScoopAsync(bool clearCache, CancellationToken cancellationToken = default)
    {
        var argsResult = ScoopCommandBuilder.BuildCleanupArgs(clearCache: clearCache);
        if (!argsResult.TryGetSuccess(out var args))
        {
            argsResult.TryGetFailure(out var argsFailure);
            await _uiDispatcher.EnqueueAsync(() => ErrorBanner = _errorCodeLocalizer.FormatFailure(argsFailure))
                .ConfigureAwait(false);
            return;
        }

        var title = clearCache
            ? _errorCodeLocalizer.Localization.GetStringOrFallback("Task_CleanupCacheTitle", "Cleaning up Scoop download cache")
            : _errorCodeLocalizer.Localization.GetStringOrFallback("Task_CleanupAppsTitle", "Cleaning up old Scoop app versions");

        var outcome = await ScoopCommandTaskRunner.RunWriteAsync(
            _taskDrawer,
            _commandExecutor,
            _settingsStore,
            title,
            args,
            cancellationToken).ConfigureAwait(false);

        if (outcome.TryGetFailure(out var cleanupFailure))
        {
            await _uiDispatcher.EnqueueAsync(() => ErrorBanner = _errorCodeLocalizer.FormatFailure(cleanupFailure))
                .ConfigureAwait(false);
            return;
        }

        var updatedMetrics = await LoadStorageMetricsBestEffortAsync(forceRefresh: true, cancellationToken).ConfigureAwait(false);
        await _uiDispatcher.EnqueueAsync(() => ApplyStorageMetrics(updatedMetrics)).ConfigureAwait(false);
        await RunCheckupAsync(cancellationToken).ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task AddDefenderExclusionAsync(CancellationToken cancellationToken = default)
    {
        var settingsResult = await ScoopCommandTaskRunner.LoadActiveSettingsAsync(_settingsStore, cancellationToken)
            .ConfigureAwait(false);
        if (!settingsResult.TryGetSuccess(out var settings))
        {
            settingsResult.TryGetFailure(out var settingsFailure);
            await _uiDispatcher.EnqueueAsync(() => ErrorBanner = _errorCodeLocalizer.FormatFailure(settingsFailure))
                .ConfigureAwait(false);
            return;
        }

        var rootResult = _scoopPathResolver.Resolve(settings);
        if (!rootResult.TryGetSuccess(out var roots))
        {
            rootResult.TryGetFailure(out var rootFailure);
            await _uiDispatcher.EnqueueAsync(() => ErrorBanner = _errorCodeLocalizer.FormatFailure(rootFailure))
                .ConfigureAwait(false);
            return;
        }

        if (!roots.UserRootExists || !LocalPathGuard.TryNormalizeLocalPath(roots.UserRoot, out var safeRoot))
        {
            await _uiDispatcher.EnqueueAsync(() => ErrorBanner = _errorCodeLocalizer.Localization.GetStringOrFallback(
                "Maintenance_DefenderNoScoopRoot",
                "Resolve a valid local Scoop root before requesting a Windows Defender exclusion."))
                .ConfigureAwait(false);
            return;
        }

        var title = _errorCodeLocalizer.Localization.GetStringOrFallback("Dialog_DefenderExclusion_Title", "Add Windows Defender exclusion");
        var message = _errorCodeLocalizer.Localization.FormatOrFallback(
            "Dialog_DefenderExclusion_Message",
            $"Add '{safeRoot}' to Windows Defender exclusions? Malware downloaded into this folder will not be scanned in real time.",
            safeRoot);
        var confirmAction = _errorCodeLocalizer.Localization.GetStringOrFallback("Dialog_DefenderExclusion_PrimaryAction", "Add exclusion");

        var confirmed = await _dialogService.ShowConfirmationAsync(title, message, confirmAction, closeActionText: null, cancellationToken)
            .ConfigureAwait(false);
        if (!confirmed)
        {
            return;
        }

        var elevationResult = await _elevationHelper.ExecuteAsync(
            new ElevatedActionRequest(ElevatedActionKind.AddDefenderExclusion, TargetPath: safeRoot),
            cancellationToken).ConfigureAwait(false);

        await _uiDispatcher.EnqueueAsync(() =>
        {
            if (elevationResult.TryGetFailure(out var elevationFailure))
            {
                ErrorBanner = _errorCodeLocalizer.FormatFailure(elevationFailure);
                return;
            }

            elevationResult.TryGetSuccess(out var response);
            if (response is null || !response.Success)
            {
                var failureCode = WinRackErrorCode.GeneralError;
                if (response is not null && response.ErrorCode != WinRackErrorCode.None)
                {
                    failureCode = response.ErrorCode;
                }

                var failure = new WinRackFailure(failureCode, response?.Detail);
                ErrorBanner = _errorCodeLocalizer.FormatFailure(failure);
                return;
            }

            ErrorBanner = null;
            StatusMessage = _errorCodeLocalizer.Localization.FormatOrFallback(
                "Maintenance_DefenderExcluded",
                $"Added Windows Defender exclusion for '{safeRoot}'.",
                safeRoot);
        }).ConfigureAwait(false);
    }

    private async Task<ScoopStorageMetrics?> LoadStorageMetricsBestEffortAsync(
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        if (_workspaceStore is null)
        {
            return null;
        }

        if (!forceRefresh && _workspaceStore.CurrentSnapshot?.StorageMetrics is { } cached)
        {
            return cached;
        }

        var refreshResult = await ScoopCommandTaskRunner.RefreshWorkspaceWithSettingsAsync(
            _workspaceStore,
            _settingsStore,
            forceRefreshCatalog: false,
            cancellationToken).ConfigureAwait(false);
        return refreshResult.TryGetSuccess(out var snapshot)
            ? snapshot.StorageMetrics
            : _workspaceStore.CurrentSnapshot?.StorageMetrics;
    }

    private void ApplyStorageMetrics(ScoopStorageMetrics? metrics)
    {
        var effective = metrics ?? ScoopStorageMetrics.Empty;
        CacheSizeDisplay = OverviewViewModel.FormatByteSize(effective.CacheBytes);
        CacheFileCount = effective.CacheFileCount;
        OldVersionDirectoryCount = effective.OldVersionDirectoryCount;
        AppsWithOldVersionsCount = effective.AppsWithOldVersionsCount;
    }

    private void ApplyProxySummary(UnifiedProxySnapshot proxy)
    {
        var enabled = proxy.ScoopProxyEnabled || proxy.VfoxProxyEnabled;
        IsScoopProxySyncedWithWinRack = proxy.ScoopSyncedWithWinRack;
        ProxyStatusSummary = UnifiedProxyStatusHelper.FormatSimpleProxySummary(
            enabled,
            proxy.IsAligned,
            _errorCodeLocalizer.Localization,
            "Unified proxy active and synced");
        ProxyEndpointDisplay = proxy.EffectiveEndpointDisplay;
    }

    private void ApplyReport(CheckupReport report)
    {
        var nextBaseline = new List<CheckupItemResult>(report.Items.Count);
        var nextSystemHealth = new List<CheckupItemResult>(report.Items.Count);
        var nextNotices = new List<CheckupOutputNotice>(report.ExternalCheckupNotices.Count);

        foreach (var item in report.Items)
        {
            var localizedTitle = _errorCodeLocalizer.GetCheckupRuleTitle(item.RuleId, item.Title);
            var localizedSummary = _errorCodeLocalizer.GetCheckupRuleSummary(item.RuleId, item.Severity, item.Summary);
            var localizedHint = _errorCodeLocalizer.GetCheckupRuleRemediation(item.RuleId, item.Severity, item.RemediationHint);
            var displayItem = string.Equals(localizedTitle, item.Title, StringComparison.Ordinal) &&
                              string.Equals(localizedSummary, item.Summary, StringComparison.Ordinal) &&
                              string.Equals(localizedHint, item.RemediationHint, StringComparison.Ordinal)
                ? item
                : item with { Title = localizedTitle, Summary = localizedSummary, RemediationHint = localizedHint };

            if (displayItem.Category == CheckupRuleCategory.Baseline)
            {
                nextBaseline.Add(displayItem);
            }
            else
            {
                nextSystemHealth.Add(displayItem);
            }
        }

        const string externalFailedPrefix = "External 'scoop checkup' failed ";
        foreach (var notice in report.ExternalCheckupNotices)
        {
            var displayNotice = notice.Message.StartsWith(externalFailedPrefix, StringComparison.Ordinal)
                ? notice with
                {
                    Message = _errorCodeLocalizer.Localization.FormatOrFallback(
                        "Maintenance_ExternalCheckupFailedFormat",
                        notice.Message,
                        notice.Message[externalFailedPrefix.Length..]),
                }
                : notice;
            nextNotices.Add(displayNotice);
        }

        SyncItems(BaselineItems, nextBaseline);
        SyncItems(SystemHealthItems, nextSystemHealth);
        SyncItems(ExternalNotices, nextNotices);

        PassCount = report.PassCount;
        WarningCount = report.WarningCount;
        ErrorCount = report.ErrorCount;
        DismissedCount = report.DismissedCount;
    }

    private static void SyncItems<T>(ObservableCollection<T> target, List<T> next)
    {
        var overlap = Math.Min(target.Count, next.Count);
        for (var i = 0; i < overlap; i++)
        {
            if (!EqualityComparer<T>.Default.Equals(target[i], next[i]))
            {
                target[i] = next[i];
            }
        }

        while (target.Count > next.Count)
        {
            target.RemoveAt(target.Count - 1);
        }

        for (var i = overlap; i < next.Count; i++)
        {
            target.Add(next[i]);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_checkupSync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Interlocked.Increment(ref _checkupGeneration);
            if (_checkupCts is { } activeCts)
            {
                _checkupCts = null;
                activeCts.Cancel();
            }
        }
    }
}
