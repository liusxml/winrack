using System.Collections.ObjectModel;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Launcher.Models;
using ChonkyBird.WinRack.Core.Launcher.Services;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Core.Scoop.Scanner;
using ChonkyBird.WinRack.Core.Vfox.Abstractions;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Core.Vfox.Paths;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ChonkyBird.WinRack.Presentation.ViewModels.Shell;

/// <summary>
/// Result category for items surfaced in the <c>Ctrl+K</c> global command palette.
/// </summary>
public enum GlobalSearchCategory
{
    /// <summary>
    /// Built-in navigation destination or quick shell command.
    /// </summary>
    Command = 0,

    /// <summary>
    /// Locally installed Scoop application.
    /// </summary>
    InstalledApp = 1,

    /// <summary>
    /// Offline cached Scoop catalog package.
    /// </summary>
    CatalogPackage = 2,

    /// <summary>
    /// Locally installed <c>vfox</c> SDK plugin.
    /// </summary>
    Sdk = 3,

    /// <summary>
    /// Registered Win+R launcher shortcut.
    /// </summary>
    Shortcut = 4,
}

/// <summary>
/// Single actionable search result rendered inside the <c>Ctrl+K</c> global search command palette.
/// </summary>
/// <param name="Category">Result classification.</param>
/// <param name="CategoryLabel">Localized category pill label.</param>
/// <param name="Title">Primary result title.</param>
/// <param name="Subtitle">Supporting detail or description.</param>
/// <param name="BadgeText">Compact trailing metadata badge (version, bucket, or shortcut).</param>
/// <param name="TargetPage">Destination top-level shell page.</param>
/// <param name="TargetParameter">Optional typed deep-link navigation payload.</param>
/// <param name="ToggleTaskDrawer">When <see langword="true"/>, toggles the bottom task console drawer instead of navigating.</param>
public sealed record GlobalSearchResultItem(
    GlobalSearchCategory Category,
    string CategoryLabel,
    string Title,
    string Subtitle,
    string BadgeText,
    AppPageKey TargetPage,
    object? TargetParameter,
    bool ToggleTaskDrawer = false);

/// <summary>
/// Strictly offline <c>Ctrl+K</c> command palette ViewModel searching quick actions, installed Scoop apps,
/// cached Scoop catalog entries, installed <c>vfox</c> SDKs, and Win+R shortcuts.
/// </summary>
public sealed partial class GlobalSearchViewModel : ObservableObject
{
    private const int MaxAppsPerGroup = 8;
    private const int MaxSdksPerGroup = 6;
    private const int MaxShortcutsPerGroup = 6;

    private readonly ScoopWorkspaceStore _scoopWorkspaceStore;
    private readonly IVfoxPathResolver _vfoxPathResolver;
    private readonly IVfoxService _vfoxService;
    private readonly IShortcutCatalogService _shortcutCatalogService;
    private readonly WinRackSettingsStore _settingsStore;
    private readonly INavigationService _navigationService;
    private readonly TaskDrawerViewModel _taskDrawer;
    private readonly ErrorCodeLocalizer _errorCodeLocalizer;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly bool _isInitializing;

    private IReadOnlyList<ScoopInstalledApp> _installedApps = [];
    private IReadOnlyList<VfoxInstalledSdk> _installedSdks = [];
    private IReadOnlyList<ShortcutEntry> _shortcuts = [];
    private IReadOnlyList<GlobalSearchResultItem> _quickCommands = [];

    /// <summary>
    /// Initializes a new <see cref="GlobalSearchViewModel"/>.
    /// </summary>
    public GlobalSearchViewModel(
        ScoopWorkspaceStore scoopWorkspaceStore,
        IVfoxPathResolver vfoxPathResolver,
        IVfoxService vfoxService,
        IShortcutCatalogService shortcutCatalogService,
        WinRackSettingsStore settingsStore,
        INavigationService navigationService,
        TaskDrawerViewModel taskDrawer,
        ErrorCodeLocalizer errorCodeLocalizer,
        IUiDispatcher uiDispatcher)
    {
        ArgumentNullException.ThrowIfNull(scoopWorkspaceStore);
        ArgumentNullException.ThrowIfNull(vfoxPathResolver);
        ArgumentNullException.ThrowIfNull(vfoxService);
        ArgumentNullException.ThrowIfNull(shortcutCatalogService);
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(navigationService);
        ArgumentNullException.ThrowIfNull(taskDrawer);
        ArgumentNullException.ThrowIfNull(errorCodeLocalizer);
        ArgumentNullException.ThrowIfNull(uiDispatcher);

        _scoopWorkspaceStore = scoopWorkspaceStore;
        _vfoxPathResolver = vfoxPathResolver;
        _vfoxService = vfoxService;
        _shortcutCatalogService = shortcutCatalogService;
        _settingsStore = settingsStore;
        _navigationService = navigationService;
        _taskDrawer = taskDrawer;
        _errorCodeLocalizer = errorCodeLocalizer;
        _uiDispatcher = uiDispatcher;

        _isInitializing = true;
        Query = string.Empty;
        IsLoading = false;
        SelectedResult = null;
        HasResults = false;
        _isInitializing = false;
    }

    /// <summary>
    /// Gets or sets the active search filter query.
    /// </summary>
    [ObservableProperty]
    public partial string Query { get; set; }

    /// <summary>
    /// Gets a value indicating whether local search sources are currently loading.
    /// </summary>
    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    /// <summary>
    /// Gets or sets the currently highlighted result in the command palette list.
    /// </summary>
    [ObservableProperty]
    public partial GlobalSearchResultItem? SelectedResult { get; set; }

    /// <summary>
    /// Gets a value indicating whether <see cref="Results"/> currently contains at least one entry.
    /// </summary>
    [ObservableProperty]
    public partial bool HasResults { get; set; }

    /// <summary>
    /// Gets the live-filtered command palette result list.
    /// </summary>
    public ObservableCollection<GlobalSearchResultItem> Results { get; } = [];

    /// <summary>
    /// Loads strictly local search sources (cached Scoop workspace, installed SDKs, Win+R shortcuts, and quick actions)
    /// and populates the initial result list.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task PrepareAsync(CancellationToken cancellationToken = default)
    {
        await _uiDispatcher.EnqueueAsync(() =>
        {
            IsLoading = true;
            Query = string.Empty;
        }).ConfigureAwait(false);

        try
        {
            var settingsResult = await _settingsStore.LoadAsync(cancellationToken).ConfigureAwait(false);
            var settings = settingsResult.TryGetSuccess(out var loaded) ? loaded.Settings : null;

            var scoopSnapshot = _scoopWorkspaceStore.CurrentSnapshot
                ?? await _scoopWorkspaceStore.RefreshAsync(settings, forceRefreshCatalog: false, cancellationToken: cancellationToken).ConfigureAwait(false);
            _installedApps = scoopSnapshot.InstalledApps;

            IReadOnlyList<VfoxInstalledSdk> sdks = [];
            var vfoxEnvResult = _vfoxPathResolver.ResolvePaths(settings);
            if (vfoxEnvResult.TryGetSuccess(out var vfoxEnv) && !string.IsNullOrWhiteSpace(vfoxEnv.ExecutablePath))
            {
                var sdksResult = await _vfoxService.ListInstalledSdksAsync(cancellationToken).ConfigureAwait(false);
                if (sdksResult.TryGetSuccess(out var loadedSdks))
                {
                    sdks = loadedSdks;
                }
            }

            _installedSdks = sdks;

            var shortcutsResult = await _shortcutCatalogService.LoadAsync(cancellationToken).ConfigureAwait(false);
            _shortcuts = shortcutsResult.TryGetSuccess(out var catalog)
                ? catalog.Document.Items
                : [];

            _quickCommands = BuildQuickCommands(_errorCodeLocalizer.Localization);

            await _uiDispatcher.EnqueueAsync(() =>
            {
                RebuildResults(Query);
                IsLoading = false;
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() => IsLoading = false).ConfigureAwait(false);
        }
    }

    partial void OnQueryChanged(string value)
    {
        if (!_isInitializing)
        {
            RebuildResults(value);
        }
    }

    /// <summary>
    /// Executes the specified or currently selected command palette item.
    /// </summary>
    /// <param name="item">Optional result item; falls back to <see cref="SelectedResult"/>.</param>
    [RelayCommand]
    private void ExecuteResult(GlobalSearchResultItem? item)
    {
        var target = item ?? SelectedResult;
        if (target is null)
        {
            return;
        }

        if (target.ToggleTaskDrawer)
        {
            _taskDrawer.ToggleDrawerVisibilityCommand.Execute(null);
            return;
        }

        _navigationService.NavigateTo(target.TargetPage, target.TargetParameter);
    }

    private void RebuildResults(string rawQuery)
    {
        var loc = _errorCodeLocalizer.Localization;
        var trimmed = rawQuery?.Trim() ?? string.Empty;
        var next = new List<GlobalSearchResultItem>();

        if (trimmed.Length == 0)
        {
            next.AddRange(_quickCommands);
        }
        else
        {
            AppendMatchingCommands(trimmed, next);
            var matchedInstalledNames = AppendMatchingInstalledApps(trimmed, loc, next);
            AppendMatchingSdks(trimmed, loc, next);
            AppendMatchingShortcuts(trimmed, loc, next);
            if (trimmed.Length >= 2)
            {
                AppendMatchingCatalogPackages(trimmed, matchedInstalledNames, loc, next);
            }
        }

        Results.Clear();
        foreach (var item in next)
        {
            Results.Add(item);
        }

        HasResults = Results.Count > 0;
        SelectedResult = Results.FirstOrDefault();
    }

    private void AppendMatchingCommands(string query, List<GlobalSearchResultItem> destination)
        => destination.AddRange(_quickCommands.Where(cmd =>
            cmd.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            cmd.Subtitle.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            cmd.BadgeText.Contains(query, StringComparison.OrdinalIgnoreCase)));

    private HashSet<string> AppendMatchingInstalledApps(
        string query,
        ILocalizationService loc,
        List<GlobalSearchResultItem> destination)
    {
        var matchedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var categoryLabel = loc.GetStringOrFallback("GlobalSearch_Category_InstalledApp", "App");
        var added = 0;

        foreach (var app in _installedApps)
        {
            if (added >= MaxAppsPerGroup)
            {
                break;
            }

            if (!app.Name.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                (app.Description is null || !app.Description.Contains(query, StringComparison.OrdinalIgnoreCase)) &&
                (app.Bucket is null || !app.Bucket.Contains(query, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            matchedNames.Add(app.Name);
            destination.Add(new GlobalSearchResultItem(
                GlobalSearchCategory.InstalledApp,
                categoryLabel,
                app.Name,
                app.Description ?? app.Bucket ?? string.Empty,
                app.Version ?? string.Empty,
                AppPageKey.Apps,
                new AppsNavigationRequest(AppsSubTab.Installed, SelectedPackageName: app.Name)));
            added++;
        }

        return matchedNames;
    }

    private void AppendMatchingSdks(
        string query,
        ILocalizationService loc,
        List<GlobalSearchResultItem> destination)
    {
        var categoryLabel = loc.GetStringOrFallback("GlobalSearch_Category_Sdk", "SDK");
        var added = 0;

        foreach (var sdk in _installedSdks)
        {
            if (added >= MaxSdksPerGroup)
            {
                break;
            }

            var versionMatch = sdk.Versions.Any(v => v.Version.Contains(query, StringComparison.OrdinalIgnoreCase));
            if (!sdk.SdkName.Contains(query, StringComparison.OrdinalIgnoreCase) && !versionMatch)
            {
                continue;
            }

            var subtitle = string.IsNullOrWhiteSpace(sdk.ActiveGlobalVersion)
                ? loc.FormatOrFallback("GlobalSearch_Sdk_VersionsCount", $"{sdk.Versions.Count} version(s) installed", sdk.Versions.Count)
                : loc.FormatOrFallback("GlobalSearch_Sdk_ActiveVersion", $"Active global: {sdk.ActiveGlobalVersion}", sdk.ActiveGlobalVersion);
            destination.Add(new GlobalSearchResultItem(
                GlobalSearchCategory.Sdk,
                categoryLabel,
                sdk.SdkName,
                subtitle,
                sdk.ActiveGlobalVersion ?? string.Empty,
                AppPageKey.Sdks,
                new SdksNavigationRequest(SdksSubTab.Workbench, SelectedSdkName: sdk.SdkName)));
            added++;
        }
    }

    private void AppendMatchingShortcuts(
        string query,
        ILocalizationService loc,
        List<GlobalSearchResultItem> destination)
    {
        var categoryLabel = loc.GetStringOrFallback("GlobalSearch_Category_Shortcut", "Win+R");
        var added = 0;

        foreach (var entry in _shortcuts)
        {
            if (added >= MaxShortcutsPerGroup)
            {
                break;
            }

            if (!entry.Alias.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !entry.TargetPath.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            destination.Add(new GlobalSearchResultItem(
                GlobalSearchCategory.Shortcut,
                categoryLabel,
                entry.Alias,
                entry.TargetPath,
                entry.Kind.ToString(),
                AppPageKey.Run,
                new RunNavigationRequest(SelectedAliasId: entry.AliasId)));
            added++;
        }
    }

    private void AppendMatchingCatalogPackages(
        string query,
        HashSet<string> excludeNames,
        ILocalizationService loc,
        List<GlobalSearchResultItem> destination)
    {
        var categoryLabel = loc.GetStringOrFallback("GlobalSearch_Category_Catalog", "Explore");
        var catalogMatches = _scoopWorkspaceStore.SearchCatalog(query, limit: MaxAppsPerGroup);
        foreach (var entry in catalogMatches)
        {
            if (excludeNames.Contains(entry.PackageName))
            {
                continue;
            }

            destination.Add(new GlobalSearchResultItem(
                GlobalSearchCategory.CatalogPackage,
                categoryLabel,
                entry.PackageName,
                entry.Description,
                $"{entry.BucketName} · {entry.Version}",
                AppPageKey.Apps,
                new AppsNavigationRequest(AppsSubTab.Explore, SearchQuery: entry.PackageName, SelectedPackageName: entry.PackageName)));
        }
    }

    private static List<GlobalSearchResultItem> BuildQuickCommands(ILocalizationService loc)
    {
        var cmdLabel = loc.GetStringOrFallback("GlobalSearch_Category_Command", "Navigate");
        return
        [
            new GlobalSearchResultItem(
                GlobalSearchCategory.Command,
                cmdLabel,
                loc.GetStringOrFallback("GlobalSearch_Cmd_Overview", "Overview Dashboard"),
                loc.GetStringOrFallback("GlobalSearch_Cmd_Overview_Desc", "Workstation health, updates, SDKs, and proxy summary"),
                "Overview",
                AppPageKey.Overview,
                null),
            new GlobalSearchResultItem(
                GlobalSearchCategory.Command,
                cmdLabel,
                loc.GetStringOrFallback("GlobalSearch_Cmd_Terminal", "Terminal Tools & PowerShell $PROFILE"),
                loc.GetStringOrFallback("GlobalSearch_Cmd_Terminal_Desc", "Windows Terminal, PowerShell 7, modern kit, and managed $PROFILE block"),
                "Terminal",
                AppPageKey.Terminal,
                new TerminalNavigationRequest()),
            new GlobalSearchResultItem(
                GlobalSearchCategory.Command,
                cmdLabel,
                loc.GetStringOrFallback("GlobalSearch_Cmd_AppsInstalled", "Installed Scoop Apps"),
                loc.GetStringOrFallback("GlobalSearch_Cmd_AppsInstalled_Desc", "Manage, update, hold, or uninstall Scoop packages"),
                "Apps",
                AppPageKey.Apps,
                new AppsNavigationRequest(AppsSubTab.Installed)),
            new GlobalSearchResultItem(
                GlobalSearchCategory.Command,
                cmdLabel,
                loc.GetStringOrFallback("GlobalSearch_Cmd_AppsExplore", "Explore Scoop Catalog"),
                loc.GetStringOrFallback("GlobalSearch_Cmd_AppsExplore_Desc", "Search offline local bucket index and install software"),
                "Explore",
                AppPageKey.Apps,
                new AppsNavigationRequest(AppsSubTab.Explore)),
            new GlobalSearchResultItem(
                GlobalSearchCategory.Command,
                cmdLabel,
                loc.GetStringOrFallback("GlobalSearch_Cmd_AppsBuckets", "Manage Scoop Buckets"),
                loc.GetStringOrFallback("GlobalSearch_Cmd_AppsBuckets_Desc", "Add known or custom Scoop buckets"),
                "Buckets",
                AppPageKey.Apps,
                new AppsNavigationRequest(AppsSubTab.Buckets)),
            new GlobalSearchResultItem(
                GlobalSearchCategory.Command,
                cmdLabel,
                loc.GetStringOrFallback("GlobalSearch_Cmd_AppsMaintenance", "Scoop Maintenance & Checkup"),
                loc.GetStringOrFallback("GlobalSearch_Cmd_AppsMaintenance_Desc", "Clean cache/old versions and run CheckupEngine"),
                "Checkup",
                AppPageKey.Apps,
                new AppsNavigationRequest(AppsSubTab.Maintenance)),
            new GlobalSearchResultItem(
                GlobalSearchCategory.Command,
                cmdLabel,
                loc.GetStringOrFallback("GlobalSearch_Cmd_Sdks", "SDK Runtime Workbench (vfox)"),
                loc.GetStringOrFallback("GlobalSearch_Cmd_Sdks_Desc", "Install versions, manage plugins, aliases, and external links"),
                "SDKs",
                AppPageKey.Sdks,
                new SdksNavigationRequest(SdksSubTab.Workbench)),
            new GlobalSearchResultItem(
                GlobalSearchCategory.Command,
                cmdLabel,
                loc.GetStringOrFallback("GlobalSearch_Cmd_SdksDiagnostics", "SDK Doctor & PATH Conflicts"),
                loc.GetStringOrFallback("GlobalSearch_Cmd_SdksDiagnostics_Desc", "Inspect vfox doctor findings and PATH executable shadowing"),
                "Doctor",
                AppPageKey.Sdks,
                new SdksNavigationRequest(SdksSubTab.Diagnostics)),
            new GlobalSearchResultItem(
                GlobalSearchCategory.Command,
                cmdLabel,
                loc.GetStringOrFallback("GlobalSearch_Cmd_Run", "Win+R Launcher Shortcuts"),
                loc.GetStringOrFallback("GlobalSearch_Cmd_Run_Desc", "Curate run/ aliases, reconcile health, and bind Scoop apps"),
                "Run",
                AppPageKey.Run,
                new RunNavigationRequest()),
            new GlobalSearchResultItem(
                GlobalSearchCategory.Command,
                cmdLabel,
                loc.GetStringOrFallback("GlobalSearch_Cmd_AiCli", "AI & CLI Reference / Audit Log"),
                loc.GetStringOrFallback("GlobalSearch_Cmd_AiCli_Desc", "Inspect CLI tiers, SKILL.md, support bundles, and audit log"),
                "CLI",
                AppPageKey.AiCli,
                new AiCliNavigationRequest(AiCliSubTab.Reference)),
            new GlobalSearchResultItem(
                GlobalSearchCategory.Command,
                cmdLabel,
                loc.GetStringOrFallback("GlobalSearch_Cmd_UnifiedProxy", "Unified Network Proxy Settings"),
                loc.GetStringOrFallback("GlobalSearch_Cmd_UnifiedProxy_Desc", "Configure Scoop and vfox proxy settings together"),
                "Proxy",
                AppPageKey.Settings,
                new SettingsNavigationRequest("proxy")),
            new GlobalSearchResultItem(
                GlobalSearchCategory.Command,
                cmdLabel,
                loc.GetStringOrFallback("GlobalSearch_Cmd_Onboarding", "Run 4-Step Environment Setup Wizard"),
                loc.GetStringOrFallback("GlobalSearch_Cmd_Onboarding_Desc", "Configure Terminal tools, Scoop, vfox, Win+R launcher, and $PROFILE step by step"),
                "Setup",
                AppPageKey.Onboarding,
                new OnboardingNavigationRequest(IsFullScreenColdStart: false)),
            new GlobalSearchResultItem(
                GlobalSearchCategory.Command,
                cmdLabel,
                loc.GetStringOrFallback("GlobalSearch_Cmd_Settings", "Settings & Rollback Snapshots"),
                loc.GetStringOrFallback("GlobalSearch_Cmd_Settings_Desc", "Theme, language, Scoop root, and ChangeJournal rollbacks"),
                "Settings",
                AppPageKey.Settings,
                null),
            new GlobalSearchResultItem(
                GlobalSearchCategory.Command,
                cmdLabel,
                loc.GetStringOrFallback("GlobalSearch_Cmd_ToggleConsole", "Toggle Task Output Console"),
                loc.GetStringOrFallback("GlobalSearch_Cmd_ToggleConsole_Desc", "Show or hide the live command output and recent task history"),
                "Ctrl+`",
                AppPageKey.Overview,
                null,
                ToggleTaskDrawer: true),
        ];
    }
}
