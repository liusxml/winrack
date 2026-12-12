using System.Collections.Frozen;
using System.Collections.ObjectModel;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Vfox.Abstractions;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ChonkyBird.WinRack.Presentation.ViewModels.Sdks;

/// <summary>
/// Presentation row model pairing an installed <c>vfox</c> SDK version with its bound short aliases.
/// </summary>
/// <param name="VersionInfo">Underlying installed SDK version record.</param>
/// <param name="AliasesDisplay">Short alias names mapped to this version joined by <c>" · "</c>, or empty when none.</param>
public sealed record SdkInstalledVersionRowItem(
    VfoxSdkVersionInfo VersionInfo,
    string AliasesDisplay)
{
    /// <summary>
    /// Gets the normalized SDK identifier.
    /// </summary>
    public string SdkName => VersionInfo.SdkName;

    /// <summary>
    /// Gets the installed version identifier or link label.
    /// </summary>
    public string Version => VersionInfo.Version;

    /// <summary>
    /// Gets a value indicating whether this version is currently active globally.
    /// </summary>
    public bool IsCurrentGlobal => VersionInfo.IsCurrentGlobal;

    /// <summary>
    /// Gets a value indicating whether this version is an externally linked local directory.
    /// </summary>
    public bool IsLinkedExternal => VersionInfo.IsLinkedExternal;

    /// <summary>
    /// Gets the raw label reported by <c>vfox list</c>, if any.
    /// </summary>
    public string? RawLabel => VersionInfo.RawLabel;

    /// <summary>
    /// Gets a value indicating whether at least one short alias points to this version.
    /// </summary>
    public bool HasAliases => !string.IsNullOrWhiteSpace(AliasesDisplay);
}

/// <summary>
/// ViewModel driving the Plugins, Versions, Aliases, and External Link Discovery tab on <c>SdksPage</c>.
/// Local inventory reads avoid network access; remote plugin and version queries run strictly on explicit user command.
/// </summary>
public sealed partial class SdkPluginsAndVersionsViewModel : ObservableObject, IDisposable
{
    private readonly IVfoxService _vfoxService;
    private readonly TaskDrawerViewModel _taskDrawer;
    private readonly IDialogService _dialogService;
    private readonly IFilePickerService _filePickerService;
    private readonly ErrorCodeLocalizer _errorCodeLocalizer;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly IClipboardService? _clipboardService;
    private readonly Lock _syncLock = new();
    private readonly bool _isInitializing;

    private IReadOnlyList<VfoxPluginInfo> _allPlugins = [];
    private string? _pendingSdkSelection;
    private string? _selectedSdkName;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _catalogCts;
    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _detectCts;
    private CancellationTokenSource? _aliasesCts;
    private long _loadVersion;
    private long _catalogVersion;
    private long _searchVersion;
    private long _detectVersion;
    private long _aliasesVersion;
    private bool _disposed;

    /// <summary>
    /// Occurs on the UI dispatcher when an operation modifies installed plugins, versions, aliases, or external links.
    /// </summary>
    public event EventHandler? InventoryChanged;

    /// <summary>
    /// Initializes a new instance of the <see cref="SdkPluginsAndVersionsViewModel"/> class.
    /// </summary>
    /// <param name="vfoxService">Domain service for <c>vfox</c> CLI operations.</param>
    /// <param name="taskDrawer">Shared bottom task output drawer.</param>
    /// <param name="dialogService">Modal confirmation dialog service.</param>
    /// <param name="filePickerService">Native folder picker service for external SDK linking.</param>
    /// <param name="errorCodeLocalizer">Error and UI string localizer.</param>
    /// <param name="uiDispatcher">UI thread dispatcher.</param>
    /// <param name="clipboardService">Optional clipboard service for copying single-version installation paths.</param>
    public SdkPluginsAndVersionsViewModel(
        IVfoxService vfoxService,
        TaskDrawerViewModel taskDrawer,
        IDialogService dialogService,
        IFilePickerService filePickerService,
        ErrorCodeLocalizer errorCodeLocalizer,
        IUiDispatcher uiDispatcher,
        IClipboardService? clipboardService = null)
    {
        ArgumentNullException.ThrowIfNull(vfoxService);
        ArgumentNullException.ThrowIfNull(taskDrawer);
        ArgumentNullException.ThrowIfNull(dialogService);
        ArgumentNullException.ThrowIfNull(filePickerService);
        ArgumentNullException.ThrowIfNull(errorCodeLocalizer);
        ArgumentNullException.ThrowIfNull(uiDispatcher);

        _vfoxService = vfoxService;
        _taskDrawer = taskDrawer;
        _dialogService = dialogService;
        _filePickerService = filePickerService;
        _errorCodeLocalizer = errorCodeLocalizer;
        _uiDispatcher = uiDispatcher;
        _clipboardService = clipboardService;

        _isInitializing = true;
        IsLoading = false;
        IsFetchingCatalog = false;
        IsSearchingVersions = false;
        IsDetectingExternal = false;
        ErrorBanner = null;
        StatusMessage = null;
        SearchQuery = string.Empty;
        InstalledSdkSearchQuery = string.Empty;
        VersionSearchQuery = string.Empty;
        CustomPluginName = string.Empty;
        CustomPluginSourceUrl = string.Empty;
        SelectedInstalledSdk = null;
        SelectedSdkSummaryText = string.Empty;
        SelectedAvailableVersion = null;
        ShowLtsOnly = false;
        HasAvailableVersions = false;
        HasLtsAvailableVersions = false;
        AvailableVersionsSummaryText = string.Empty;
        ManualVersionInput = string.Empty;
        InstallAndUseGlobal = false;
        InstallAliasName = string.Empty;
        NewAliasName = string.Empty;
        NewAliasTargetVersion = string.Empty;
        ManualLinkVersionLabel = string.Empty;
        ManualLinkDirectoryPath = string.Empty;
        IsEmptyInstalledSdks = true;
        _isInitializing = false;
    }

    /// <summary>
    /// Gets a value indicating whether local SDKs/aliases are refreshing.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LoadCommand))]
    public partial bool IsLoading { get; set; }

    /// <summary>
    /// Gets a value indicating whether <c>vfox available</c> is querying the upstream plugin catalog.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(FetchAvailablePluginsCommand))]
    public partial bool IsFetchingCatalog { get; set; }

    /// <summary>
    /// Gets a value indicating whether <c>vfox search</c> is querying remote SDK versions.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SearchVersionsCommand))]
    public partial bool IsSearchingVersions { get; set; }

    /// <summary>
    /// Gets a value indicating whether <c>vfox link --detect</c> is scanning for unmanaged local SDK directories.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DetectExternalSdksCommand))]
    public partial bool IsDetectingExternal { get; set; }

    /// <summary>
    /// Gets the latest error banner text.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasErrorBanner))]
    public partial string? ErrorBanner { get; set; }

    /// <summary>
    /// Gets the latest status completion text.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatusMessage))]
    public partial string? StatusMessage { get; set; }

    /// <summary>
    /// Gets or sets the filter text for available plugins in the Add Plugin dialog.
    /// </summary>
    [ObservableProperty]
    public partial string SearchQuery { get; set; }

    /// <summary>
    /// Gets or sets the filter text for locally installed SDKs in the left workbench rail.
    /// </summary>
    [ObservableProperty]
    public partial string InstalledSdkSearchQuery { get; set; }

    /// <summary>
    /// Gets or sets the filter text for remote versions returned by <c>vfox search</c>.
    /// </summary>
    [ObservableProperty]
    public partial string VersionSearchQuery { get; set; }

    /// <summary>
    /// Gets a value indicating whether the filtered installed SDK rail is currently empty.
    /// </summary>
    [ObservableProperty]
    public partial bool IsEmptyInstalledSdks { get; set; }

    /// <summary>
    /// Gets or sets the custom plugin name for <c>vfox add -s</c>.
    /// </summary>
    [ObservableProperty]
    public partial string CustomPluginName { get; set; }

    /// <summary>
    /// Gets or sets the custom repository source URL for <c>vfox add -s</c>.
    /// </summary>
    [ObservableProperty]
    public partial string CustomPluginSourceUrl { get; set; }

    /// <summary>
    /// Gets or sets the currently selected installed SDK plugin.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SearchVersionsCommand))]
    [NotifyCanExecuteChangedFor(nameof(DetectExternalSdksCommand))]
    [NotifyCanExecuteChangedFor(nameof(InstallVersionCommand))]
    [NotifyCanExecuteChangedFor(nameof(SetAliasCommand))]
    [NotifyCanExecuteChangedFor(nameof(LinkExternalSdkCommand))]
    public partial VfoxInstalledSdk? SelectedInstalledSdk { get; set; }

    /// <summary>
    /// Gets a localized summary of installed version and alias counts for <see cref="SelectedInstalledSdk"/>.
    /// </summary>
    [ObservableProperty]
    public partial string SelectedSdkSummaryText { get; set; }

    /// <summary>
    /// Gets or sets the selected remote version returned by <c>vfox search</c>.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(InstallVersionCommand))]
    public partial VfoxRemoteVersionInfo? SelectedAvailableVersion { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether remote version results are filtered to long-term support (<c>LTS</c>) releases only.
    /// </summary>
    [ObservableProperty]
    public partial bool ShowLtsOnly { get; set; }

    /// <summary>
    /// Gets a value indicating whether at least one remote version has been loaded for the selected SDK.
    /// </summary>
    [ObservableProperty]
    public partial bool HasAvailableVersions { get; set; }

    /// <summary>
    /// Gets a value indicating whether any loaded remote version carries an <c>LTS</c> release tag.
    /// </summary>
    [ObservableProperty]
    public partial bool HasLtsAvailableVersions { get; set; }

    /// <summary>
    /// Gets a concise localized summary of loaded and filtered remote version counts.
    /// </summary>
    [ObservableProperty]
    public partial string AvailableVersionsSummaryText { get; set; }

    /// <summary>
    /// Gets or sets an explicit version string to install via <c>vfox install</c>.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(InstallVersionCommand))]
    public partial string ManualVersionInput { get; set; }

    /// <summary>
    /// Gets or sets whether newly installed versions should be activated as the global default via <c>vfox use -g</c>.
    /// </summary>
    [ObservableProperty]
    public partial bool InstallAndUseGlobal { get; set; }

    /// <summary>
    /// Gets or sets an optional custom copy name passed via <c>--as</c> during <c>vfox install</c>.
    /// </summary>
    [ObservableProperty]
    public partial string InstallAliasName { get; set; }

    /// <summary>
    /// Gets or sets the alias name for <c>vfox alias set</c>.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SetAliasCommand))]
    public partial string NewAliasName { get; set; }

    /// <summary>
    /// Gets or sets the target version for <c>vfox alias set</c>.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SetAliasCommand))]
    public partial string NewAliasTargetVersion { get; set; }

    /// <summary>
    /// Gets or sets the version label for <c>vfox link</c>.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LinkExternalSdkCommand))]
    public partial string ManualLinkVersionLabel { get; set; }

    /// <summary>
    /// Gets or sets the local folder path for <c>vfox link</c>.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LinkExternalSdkCommand))]
    public partial string ManualLinkDirectoryPath { get; set; }

    /// <summary>
    /// Gets a value indicating whether <see cref="ErrorBanner"/> is populated.
    /// </summary>
    public bool HasErrorBanner => !string.IsNullOrWhiteSpace(ErrorBanner);

    /// <summary>
    /// Gets a value indicating whether <see cref="StatusMessage"/> is populated.
    /// </summary>
    public bool HasStatusMessage => !string.IsNullOrWhiteSpace(StatusMessage);

    /// <summary>
    /// Gets the filtered list of discoverable plugins from <c>vfox available</c>.
    /// </summary>
    public ObservableCollection<VfoxPluginInfo> FilteredPlugins { get; } = [];

    /// <summary>
    /// Gets all locally installed SDK plugins.
    /// </summary>
    public ObservableCollection<VfoxInstalledSdk> InstalledSdks { get; } = [];

    /// <summary>
    /// Gets the filtered view of <see cref="InstalledSdks"/> displayed in the left SDK rail.
    /// </summary>
    public ObservableCollection<VfoxInstalledSdk> FilteredInstalledSdks { get; } = [];

    /// <summary>
    /// Gets installed versions of <see cref="SelectedInstalledSdk"/>.
    /// </summary>
    public ObservableCollection<VfoxSdkVersionInfo> SelectedInstalledVersions { get; } = [];

    /// <summary>
    /// Gets installed version rows enriched with bound short aliases for <see cref="SelectedInstalledSdk"/>.
    /// </summary>
    public ObservableCollection<SdkInstalledVersionRowItem> SelectedInstalledVersionRows { get; } = [];

    /// <summary>
    /// Gets remote versions retrieved via <c>vfox search</c>.
    /// </summary>
    public ObservableCollection<VfoxRemoteVersionInfo> AvailableVersions { get; } = [];

    /// <summary>
    /// Gets the filtered view of <see cref="AvailableVersions"/> matching <see cref="VersionSearchQuery"/> and <see cref="ShowLtsOnly"/>.
    /// </summary>
    public ObservableCollection<VfoxRemoteVersionInfo> FilteredAvailableVersions { get; } = [];

    /// <summary>
    /// Pre-selects an installed SDK by name immediately or after the next <see cref="LoadCommand"/> finishes.
    /// </summary>
    /// <param name="sdkName">Target SDK plugin identifier.</param>
    public void SelectSdkByName(string? sdkName)
    {
        if (string.IsNullOrWhiteSpace(sdkName))
        {
            return;
        }

        _pendingSdkSelection = sdkName.Trim();
        ApplyInstalledSdkFilter();
    }

    /// <summary>
    /// Gets aliases defined for <see cref="SelectedInstalledSdk"/>.
    /// </summary>
    public ObservableCollection<VfoxAliasEntry> SelectedSdkAliases { get; } = [];

    /// <summary>
    /// Gets unmanaged external SDK directories detected by <c>vfox link --detect</c>.
    /// </summary>
    public ObservableCollection<VfoxLinkCandidate> DetectedCandidates { get; } = [];

    partial void OnSearchQueryChanged(string value)
    {
        if (_isInitializing)
        {
            return;
        }

        ApplyPluginFilter();
    }

    partial void OnInstalledSdkSearchQueryChanged(string value)
    {
        if (_isInitializing)
        {
            return;
        }

        ApplyInstalledSdkFilter();
    }

    partial void OnVersionSearchQueryChanged(string value)
    {
        if (_isInitializing)
        {
            return;
        }

        ApplyVersionFilter();
    }

    partial void OnShowLtsOnlyChanged(bool value)
    {
        if (_isInitializing)
        {
            return;
        }

        ApplyVersionFilter();
    }

    partial void OnSelectedInstalledSdkChanged(VfoxInstalledSdk? value)
    {
        if (_isInitializing)
        {
            return;
        }

        var sameSdk = !string.IsNullOrWhiteSpace(_selectedSdkName) &&
                      value is not null &&
                      string.Equals(_selectedSdkName, value.SdkName, StringComparison.OrdinalIgnoreCase);
        _selectedSdkName = value?.SdkName;

        VfoxTaskExecutionHelper.ReplaceCollection(SelectedInstalledVersions, value?.Versions ?? []);
        if (sameSdk)
        {
            RebuildInstalledVersionRows();
            SyncRemoteVersionInstalledFlags(value);
            return;
        }

        VfoxTaskExecutionHelper.CancelOperation(_syncLock, ref _searchCts, ref _searchVersion);
        VfoxTaskExecutionHelper.CancelOperation(_syncLock, ref _detectCts, ref _detectVersion);
        VfoxTaskExecutionHelper.CancelOperation(_syncLock, ref _aliasesCts, ref _aliasesVersion);
        IsSearchingVersions = false;
        IsDetectingExternal = false;

        AvailableVersions.Clear();
        FilteredAvailableVersions.Clear();
        VersionSearchQuery = string.Empty;
        ShowLtsOnly = false;
        HasAvailableVersions = false;
        HasLtsAvailableVersions = false;
        AvailableVersionsSummaryText = string.Empty;
        SelectedAvailableVersion = null;
        DetectedCandidates.Clear();
        SelectedSdkAliases.Clear();
        RebuildInstalledVersionRows();
        ManualLinkVersionLabel = string.Empty;
        ManualLinkDirectoryPath = string.Empty;
        _ = RefreshSelectedSdkAliasesAsync(value?.SdkName, CancellationToken.None);
    }

    private bool CanLoad() => !IsLoading;

    [RelayCommand(CanExecute = nameof(CanLoad))]
    private async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }

        var (loadCts, version) = VfoxTaskExecutionHelper.BeginOperation(
            _syncLock,
            ref _loadCts,
            ref _loadVersion,
            ref _disposed,
            cancellationToken);

        await _uiDispatcher.EnqueueAsync(() =>
        {
            if (!_disposed && version == Volatile.Read(ref _loadVersion))
            {
                IsLoading = true;
                ErrorBanner = null;
            }
        }).ConfigureAwait(false);

        try
        {
            var listResult = await _vfoxService.ListInstalledSdksAsync(loadCts.Token).ConfigureAwait(false);
            if (!listResult.TryGetSuccess(out var sdks))
            {
                listResult.TryGetFailure(out var failure);
                await _uiDispatcher.EnqueueAsync(() =>
                {
                    if (!_disposed && version == Volatile.Read(ref _loadVersion))
                    {
                        ErrorBanner = _errorCodeLocalizer.FormatFailure(failure);
                    }
                }).ConfigureAwait(false);
                return;
            }

            string? finalSelectedSdkName = null;
            var selectionStale = false;
            await _uiDispatcher.EnqueueAsync(() =>
            {
                if (_disposed || version != Volatile.Read(ref _loadVersion))
                {
                    selectionStale = true;
                    return;
                }

                VfoxTaskExecutionHelper.ReplaceCollection(InstalledSdks, sdks);
                ApplyInstalledSdkFilter();

                VfoxTaskExecutionHelper.ReplaceCollection(
                    SelectedInstalledVersions,
                    SelectedInstalledSdk?.Versions ?? []);
                RebuildInstalledVersionRows();
                RefreshPluginInstalledFlags();
                finalSelectedSdkName = SelectedInstalledSdk?.SdkName;
            }).ConfigureAwait(false);

            if (!selectionStale && !_disposed && !loadCts.Token.IsCancellationRequested)
            {
                await RefreshSelectedSdkAliasesAsync(finalSelectedSdkName, loadCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation triggered by superseded refresh or page unload.
        }
        finally
        {
            VfoxTaskExecutionHelper.CompleteOperation(_syncLock, ref _loadCts, loadCts);
            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() =>
            {
                if (!_disposed && version == Volatile.Read(ref _loadVersion))
                {
                    IsLoading = false;
                }
            }).ConfigureAwait(false);
        }
    }

    private bool CanFetchCatalog() => !IsFetchingCatalog;

    [RelayCommand(CanExecute = nameof(CanFetchCatalog))]
    private async Task FetchAvailablePluginsAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }

        var (catalogCts, version) = VfoxTaskExecutionHelper.BeginOperation(
            _syncLock,
            ref _catalogCts,
            ref _catalogVersion,
            ref _disposed,
            cancellationToken);

        await _uiDispatcher.EnqueueAsync(() =>
        {
            if (!_disposed && version == Volatile.Read(ref _catalogVersion))
            {
                IsFetchingCatalog = true;
                ErrorBanner = null;
                StatusMessage = null;
            }
        }).ConfigureAwait(false);

        try
        {
            var availResult = await _vfoxService.ListAvailablePluginsAsync(catalogCts.Token).ConfigureAwait(false);
            await _uiDispatcher.EnqueueAsync(() =>
            {
                if (_disposed || version != Volatile.Read(ref _catalogVersion))
                {
                    return;
                }

                if (!availResult.TryGetSuccess(out var plugins))
                {
                    availResult.TryGetFailure(out var failure);
                    ErrorBanner = _errorCodeLocalizer.FormatFailure(failure);
                    return;
                }

                _allPlugins = plugins;
                RefreshPluginInstalledFlags();
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation triggered by user or unload.
        }
        finally
        {
            VfoxTaskExecutionHelper.CompleteOperation(_syncLock, ref _catalogCts, catalogCts);
            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() =>
            {
                if (!_disposed && version == Volatile.Read(ref _catalogVersion))
                {
                    IsFetchingCatalog = false;
                }
            }).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private Task AddPluginAsync(VfoxPluginInfo? plugin, CancellationToken cancellationToken = default)
        => plugin is null
            ? Task.CompletedTask
            : ExecuteAddPluginAsync(plugin.Name, sourceUrl: null, cancellationToken);

    [RelayCommand]
    private async Task AddCustomPluginAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(CustomPluginName))
        {
            await SetValidationErrorAsync(
                "Sdks_Error_PluginNameRequired",
                "Enter a plugin identifier to add.").ConfigureAwait(false);
            return;
        }

        var name = CustomPluginName.Trim();
        var url = string.IsNullOrWhiteSpace(CustomPluginSourceUrl) ? null : CustomPluginSourceUrl.Trim();
        var added = await ExecuteAddPluginAsync(name, url, cancellationToken).ConfigureAwait(false);
        if (added && !_disposed)
        {
            await _uiDispatcher.EnqueueAsync(() =>
            {
                if (!_disposed)
                {
                    CustomPluginName = string.Empty;
                    CustomPluginSourceUrl = string.Empty;
                }
            }).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private async Task UpdatePluginAsync(VfoxInstalledSdk? sdk, CancellationToken cancellationToken = default)
    {
        var target = sdk ?? SelectedInstalledSdk;
        if (target is null || _disposed)
        {
            return;
        }

        await ClearBannersAsync().ConfigureAwait(false);
        var title = _errorCodeLocalizer.Localization.FormatOrFallback(
            "Sdks_Task_UpdatePlugin",
            $"Update plugin {target.SdkName}",
            target.SdkName);

        var runOutcome = await VfoxTaskExecutionHelper.RunDrawerCommandAsync(
            _taskDrawer,
            title,
            (onLine, ct) => _vfoxService.UpdatePluginAsync(target.SdkName, onLine, ct),
            () => _disposed,
            msg => ErrorBanner = msg,
            _uiDispatcher,
            _errorCodeLocalizer,
            cancellationToken,
            $"vfox update {target.SdkName}").ConfigureAwait(false);

        if (!runOutcome.Succeeded || _disposed)
        {
            return;
        }

        await LoadAsync(cancellationToken).ConfigureAwait(false);
        await SetMutationSuccessAsync(
            _errorCodeLocalizer.Localization.FormatOrFallback(
                "Sdks_Status_PluginUpdated",
                $"Updated plugin '{target.SdkName}'.",
                target.SdkName)).ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task UpdateAllPluginsAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }

        await ClearBannersAsync().ConfigureAwait(false);
        var title = _errorCodeLocalizer.Localization.GetStringOrFallback(
            "Sdks_Task_UpdateAllPlugins",
            "Update all vfox plugins");

        var runOutcome = await VfoxTaskExecutionHelper.RunDrawerCommandAsync(
            _taskDrawer,
            title,
            (onLine, ct) => _vfoxService.UpdateAllPluginsAsync(onLine, ct),
            () => _disposed,
            msg => ErrorBanner = msg,
            _uiDispatcher,
            _errorCodeLocalizer,
            cancellationToken,
            "vfox update --all").ConfigureAwait(false);

        if (!runOutcome.Succeeded || _disposed)
        {
            return;
        }

        await LoadAsync(cancellationToken).ConfigureAwait(false);
        await SetMutationSuccessAsync(
            _errorCodeLocalizer.Localization.GetStringOrFallback(
                "Sdks_Status_AllPluginsUpdated",
                "Updated all installed plugins.")).ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task RemovePluginAsync(VfoxInstalledSdk? sdk, CancellationToken cancellationToken = default)
    {
        var target = sdk ?? SelectedInstalledSdk;
        if (target is null || _disposed)
        {
            return;
        }

        var confirmed = await _dialogService.ShowConfirmationAsync(
            _errorCodeLocalizer.Localization.GetStringOrFallback("Sdks_Confirm_RemovePluginTitle", "Remove SDK plugin"),
            _errorCodeLocalizer.Localization.FormatOrFallback(
                "Sdks_Confirm_RemovePluginMessage",
                $"Remove plugin '{target.SdkName}' and its installed versions via vfox remove --yes?",
                target.SdkName),
            cancellationToken).ConfigureAwait(false);
        if (!confirmed || _disposed)
        {
            return;
        }

        await ClearBannersAsync().ConfigureAwait(false);
        var title = _errorCodeLocalizer.Localization.FormatOrFallback(
            "Sdks_Task_RemovePlugin",
            $"Remove plugin {target.SdkName}",
            target.SdkName);

        var runOutcome = await VfoxTaskExecutionHelper.RunDrawerCommandAsync(
            _taskDrawer,
            title,
            (onLine, ct) => _vfoxService.RemovePluginAsync(target.SdkName, onLine, ct),
            () => _disposed,
            msg => ErrorBanner = msg,
            _uiDispatcher,
            _errorCodeLocalizer,
            cancellationToken,
            $"vfox remove --yes {target.SdkName}").ConfigureAwait(false);

        if (!runOutcome.Succeeded || _disposed)
        {
            return;
        }

        await LoadAsync(cancellationToken).ConfigureAwait(false);
        await SetMutationSuccessAsync(
            _errorCodeLocalizer.Localization.FormatOrFallback(
                "Sdks_Status_PluginRemoved",
                $"Removed plugin '{target.SdkName}'.",
                target.SdkName)).ConfigureAwait(false);
    }

    private bool CanSearchVersions() => SelectedInstalledSdk is not null && !IsSearchingVersions;

    [RelayCommand(CanExecute = nameof(CanSearchVersions))]
    private async Task SearchVersionsAsync(CancellationToken cancellationToken = default)
    {
        if (SelectedInstalledSdk is not { } sdk || _disposed)
        {
            return;
        }

        var (searchCts, version) = VfoxTaskExecutionHelper.BeginOperation(
            _syncLock,
            ref _searchCts,
            ref _searchVersion,
            ref _disposed,
            cancellationToken);

        await _uiDispatcher.EnqueueAsync(() =>
        {
            if (!_disposed && version == Volatile.Read(ref _searchVersion))
            {
                IsSearchingVersions = true;
                ErrorBanner = null;
                StatusMessage = null;
            }
        }).ConfigureAwait(false);

        try
        {
            var result = await _vfoxService.SearchVersionsAsync(sdk.SdkName, searchCts.Token).ConfigureAwait(false);
            await _uiDispatcher.EnqueueAsync(() =>
            {
                if (_disposed ||
                    version != Volatile.Read(ref _searchVersion) ||
                    !string.Equals(SelectedInstalledSdk?.SdkName, sdk.SdkName, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                if (!result.TryGetSuccess(out var versions))
                {
                    result.TryGetFailure(out var failure);
                    ErrorBanner = _errorCodeLocalizer.FormatFailure(failure);
                    return;
                }

                var installedSet = (SelectedInstalledSdk?.Versions ?? [])
                    .Select(static v => NormalizeVersionKey(v.Version))
                    .ToFrozenSet(StringComparer.OrdinalIgnoreCase);
                var enriched = versions.Select(v => v.IsInstalled || !installedSet.Contains(NormalizeVersionKey(v.Version))
                    ? v
                    : v with { IsInstalled = true });

                VfoxTaskExecutionHelper.ReplaceCollection(AvailableVersions, enriched);
                if (ShowLtsOnly && !AvailableVersions.Any(static v => v.IsLts))
                {
                    ShowLtsOnly = false;
                }

                ApplyVersionFilter();
                SelectedAvailableVersion = FilteredAvailableVersions.FirstOrDefault() ?? AvailableVersions.FirstOrDefault();
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation triggered by superseded search or page unload.
        }
        finally
        {
            VfoxTaskExecutionHelper.CompleteOperation(_syncLock, ref _searchCts, searchCts);
            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() =>
            {
                if (!_disposed && version == Volatile.Read(ref _searchVersion))
                {
                    IsSearchingVersions = false;
                }
            }).ConfigureAwait(false);
        }
    }

    private bool CanInstallVersion()
        => SelectedInstalledSdk is not null &&
           (!string.IsNullOrWhiteSpace(ManualVersionInput) || SelectedAvailableVersion is not null);

    [RelayCommand(CanExecute = nameof(CanInstallVersion))]
    private async Task InstallVersionAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }

        if (SelectedInstalledSdk is not { } sdk)
        {
            await SetValidationErrorAsync("Sdks_Error_SelectSdkFirst", "Select an installed SDK plugin first.").ConfigureAwait(false);
            return;
        }

        var rawVersion = string.IsNullOrWhiteSpace(ManualVersionInput)
            ? SelectedAvailableVersion?.Version
            : ManualVersionInput;
        if (string.IsNullOrWhiteSpace(rawVersion))
        {
            await SetValidationErrorAsync("Sdks_Error_VersionRequired", "Specify a version to install.").ConfigureAwait(false);
            return;
        }

        var targetVersion = rawVersion.Trim();
        await ExecuteInstallVersionCoreAsync(sdk, targetVersion, useManualOptions: true, cancellationToken).ConfigureAwait(false);
    }

    [RelayCommand]
    private Task InstallSpecificVersionAsync(string? version, CancellationToken cancellationToken = default)
    {
        if (_disposed || SelectedInstalledSdk is not { } sdk || string.IsNullOrWhiteSpace(version))
        {
            return Task.CompletedTask;
        }

        return ExecuteInstallVersionCoreAsync(sdk, version.Trim(), useManualOptions: false, cancellationToken);
    }

    private async Task ExecuteInstallVersionCoreAsync(
        VfoxInstalledSdk sdk,
        string targetVersion,
        bool useManualOptions,
        CancellationToken cancellationToken)
    {
        await ClearBannersAsync().ConfigureAwait(false);

        var setGlobalAfterInstall = InstallAndUseGlobal;
        var aliasName = useManualOptions && !string.IsNullOrWhiteSpace(InstallAliasName)
            ? InstallAliasName.Trim()
            : null;
        var beforeInstalledKeys = sdk.Versions
            .Select(static v => NormalizeVersionKey(v.Version))
            .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

        var title = _errorCodeLocalizer.Localization.FormatOrFallback(
            "Sdks_Task_InstallVersion",
            $"Install {sdk.SdkName}@{targetVersion}",
            sdk.SdkName,
            targetVersion);

        var installPreview = BuildInstallCommandPreview(sdk.SdkName, targetVersion, aliasName);
        var commandPreview = setGlobalAfterInstall
            ? $"{installPreview} && vfox use -g {sdk.SdkName}@{aliasName ?? targetVersion}"
            : installPreview;

        var installSucceeded = false;
        var globalTargetVersion = aliasName ?? targetVersion;
        bool? globalBroadcastSucceeded = null;
        string? globalActivationError = null;

        var drawerResult = await _taskDrawer.RunTaskAsync(
            title,
            commandPreview,
            async (onLine, ct) =>
            {
                var installResult = aliasName is not null
                    ? await _vfoxService.InstallVersionAsync(sdk.SdkName, targetVersion, reinstall: false, useAfterInstall: false, aliasName, onLine, ct).ConfigureAwait(false)
                    : await _vfoxService.InstallVersionAsync(sdk.SdkName, targetVersion, reinstall: false, onLine, ct).ConfigureAwait(false);
                if (!installResult.TryGetSuccess(out var installCmd))
                {
                    installResult.TryGetFailure(out var installFailure);
                    return WinRackResult.Fail(installFailure.Code, installFailure.Detail, installFailure.Parameters);
                }

                installSucceeded = true;
                if (!setGlobalAfterInstall)
                {
                    return WinRackResult.Ok();
                }

                if (aliasName is null && targetVersion.Equals("latest", StringComparison.OrdinalIgnoreCase))
                {
                    globalTargetVersion = await ResolveConcreteInstalledVersionAsync(
                        sdk.SdkName,
                        beforeInstalledKeys,
                        installCmd,
                        targetVersion,
                        ct).ConfigureAwait(false);
                }

                onLine(new ProcessOutputLine($"> vfox use -g {sdk.SdkName}@{globalTargetVersion}", IsStandardError: false));
                var useResult = await _vfoxService
                    .UseGlobalVersionAsync(sdk.SdkName, globalTargetVersion, onLine, ct)
                    .ConfigureAwait(false);
                if (useResult.TryGetSuccess(out var useCmd))
                {
                    globalBroadcastSucceeded = useCmd.EnvironmentBroadcastSucceeded;
                    return WinRackResult.Ok();
                }

                useResult.TryGetFailure(out var useFailure);
                globalActivationError = _errorCodeLocalizer.FormatFailure(useFailure);
                return WinRackResult.Fail(useFailure.Code, useFailure.Detail, useFailure.Parameters);
            },
            cancellationToken).ConfigureAwait(false);

        if (_disposed)
        {
            return;
        }

        if (!installSucceeded)
        {
            if (drawerResult.TryGetFailure(out var installFailure))
            {
                await _uiDispatcher.EnqueueAsync(() =>
                {
                    if (!_disposed)
                    {
                        ErrorBanner = _errorCodeLocalizer.FormatFailure(installFailure);
                    }
                }).ConfigureAwait(false);
            }

            return;
        }

        await LoadAsync(cancellationToken).ConfigureAwait(false);
        await _uiDispatcher.EnqueueAsync(() =>
        {
            if (_disposed)
            {
                return;
            }

            if (useManualOptions)
            {
                ManualVersionInput = string.Empty;
                InstallAliasName = string.Empty;
            }

            if (!string.IsNullOrWhiteSpace(globalActivationError))
            {
                ErrorBanner = _errorCodeLocalizer.Localization.FormatOrFallback(
                    "Sdks_Status_VersionInstalledGlobalFailed",
                    $"Installed {sdk.SdkName}@{globalTargetVersion}, but setting global default failed: {globalActivationError}",
                    sdk.SdkName,
                    globalTargetVersion,
                    globalActivationError);
                StatusMessage = null;
            }
            else if (globalBroadcastSucceeded.HasValue)
            {
                var messageKey = globalBroadcastSucceeded.Value
                    ? "Sdks_Status_VersionInstalledAndGlobal"
                    : "Sdks_Status_VersionInstalledAndGlobalRestartNotice";
                var fallback = globalBroadcastSucceeded.Value
                    ? $"Installed {sdk.SdkName}@{globalTargetVersion} and set as global default; new terminals will use it automatically."
                    : $"Installed {sdk.SdkName}@{globalTargetVersion} and set as global default; restart existing terminals to apply the updated environment.";
                StatusMessage = _errorCodeLocalizer.Localization.FormatOrFallback(
                    messageKey,
                    fallback,
                    sdk.SdkName,
                    globalTargetVersion);
            }
            else
            {
                StatusMessage = _errorCodeLocalizer.Localization.FormatOrFallback(
                    "Sdks_Status_VersionInstalled",
                    $"Installed {sdk.SdkName}@{targetVersion}.",
                    sdk.SdkName,
                    targetVersion);
            }

            InventoryChanged?.Invoke(this, EventArgs.Empty);
        }).ConfigureAwait(false);
    }

    private async ValueTask<string> ResolveConcreteInstalledVersionAsync(
        string sdkName,
        FrozenSet<string> beforeInstalledKeys,
        VfoxCommandResult installCmd,
        string fallbackVersion,
        CancellationToken cancellationToken)
    {
        var listResult = await _vfoxService.ListInstalledSdksAsync(cancellationToken).ConfigureAwait(false);
        if (listResult.TryGetSuccess(out var sdks))
        {
            var sdkEntry = sdks.FirstOrDefault(
                s => string.Equals(s.SdkName, sdkName, StringComparison.OrdinalIgnoreCase));
            if (sdkEntry is not null)
            {
                var newlyInstalled = sdkEntry.Versions
                    .Where(v => !beforeInstalledKeys.Contains(NormalizeVersionKey(v.Version)))
                    .ToList();
                if (newlyInstalled.Count == 1)
                {
                    return newlyInstalled[0].Version;
                }
            }
        }

        return TryExtractInstalledVersionFromOutput(sdkName, installCmd) ?? fallbackVersion;
    }

    private static string? TryExtractInstalledVersionFromOutput(string sdkName, VfoxCommandResult installCmd)
    {
        var combined = string.IsNullOrWhiteSpace(installCmd.StandardError)
            ? installCmd.StandardOutput
            : $"{installCmd.StandardOutput}\n{installCmd.StandardError}";
        if (string.IsNullOrWhiteSpace(combined))
        {
            return null;
        }

        var prefix = $"{sdkName}@";
        var searchStart = 0;
        while (searchStart < combined.Length)
        {
            var idx = combined.IndexOf(prefix, searchStart, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                break;
            }

            var tokenStart = idx + prefix.Length;
            var tokenEnd = tokenStart;
            while (tokenEnd < combined.Length &&
                   !char.IsWhiteSpace(combined[tokenEnd]) &&
                   combined[tokenEnd] is not (',' or ';' or ')' or ']' or '\'' or '"' or '!'))
            {
                tokenEnd++;
            }

            var candidate = combined[tokenStart..tokenEnd].TrimEnd('.');
            if (!string.IsNullOrWhiteSpace(candidate) &&
                !candidate.Equals("latest", StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }

            searchStart = tokenEnd;
        }

        return null;
    }

    private static string BuildInstallCommandPreview(
        string sdkName,
        string targetVersion,
        string? aliasName)
    {
        var command = $"vfox install {sdkName}@{targetVersion}";
        if (!string.IsNullOrWhiteSpace(aliasName))
        {
            command += $" --as {aliasName}";
        }

        return command;
    }

    [RelayCommand]
    private async Task CopyVersionPathAsync(
        VfoxSdkVersionInfo? versionInfo,
        CancellationToken cancellationToken = default)
    {
        if (versionInfo is null || _disposed)
        {
            return;
        }

        await ClearBannersAsync().ConfigureAwait(false);

        var pathResult = await _vfoxService
            .GetVersionHomePathAsync(versionInfo.SdkName, versionInfo.Version, cancellationToken)
            .ConfigureAwait(false);

        await _uiDispatcher.EnqueueAsync(() =>
        {
            if (_disposed)
            {
                return;
            }

            if (!pathResult.TryGetSuccess(out var homePath))
            {
                pathResult.TryGetFailure(out var failure);
                ErrorBanner = _errorCodeLocalizer.FormatFailure(failure);
                return;
            }

            _clipboardService?.SetText(homePath);
            StatusMessage = _errorCodeLocalizer.Localization.FormatOrFallback(
                "Sdks_Status_VersionPathCopied",
                $"Copied installation path for {versionInfo.SdkName}@{versionInfo.Version}: {homePath}",
                versionInfo.SdkName,
                versionInfo.Version,
                homePath);
        }).ConfigureAwait(false);
    }

    [RelayCommand]
    private Task ReinstallVersionAsync(
        VfoxSdkVersionInfo? versionInfo,
        CancellationToken cancellationToken = default)
    {
        if (versionInfo is null || versionInfo.IsLinkedExternal || _disposed)
        {
            return Task.CompletedTask;
        }

        return ExecuteConfirmedVersionMutationAsync(
            versionInfo,
            "Sdks_Confirm_ReinstallVersionTitle",
            "Reinstall SDK version",
            "Sdks_Confirm_ReinstallVersionMessage",
            $"Reinstall {versionInfo.SdkName}@{versionInfo.Version} with a fresh copy via vfox install --reinstall?",
            "Sdks_Task_ReinstallDrift",
            $"Reinstall {versionInfo.SdkName}@{versionInfo.Version}",
            $"vfox install --reinstall {versionInfo.SdkName}@{versionInfo.Version}",
            (onLine, ct) => _vfoxService.InstallVersionAsync(versionInfo.SdkName, versionInfo.Version, reinstall: true, onLine, ct),
            "Sdks_Status_DriftReinstalled",
            $"Reinstalled {versionInfo.SdkName}@{versionInfo.Version}.",
            cancellationToken);
    }

    [RelayCommand]
    private Task UninstallVersionAsync(
        VfoxSdkVersionInfo? versionInfo,
        CancellationToken cancellationToken = default)
    {
        if (versionInfo is null || _disposed)
        {
            return Task.CompletedTask;
        }

        return ExecuteConfirmedVersionMutationAsync(
            versionInfo,
            "Sdks_Confirm_UninstallVersionTitle",
            "Uninstall SDK version",
            "Sdks_Confirm_UninstallVersionMessage",
            $"Uninstall {versionInfo.SdkName}@{versionInfo.Version}?",
            "Sdks_Task_UninstallVersion",
            $"Uninstall {versionInfo.SdkName}@{versionInfo.Version}",
            $"vfox uninstall {versionInfo.SdkName}@{versionInfo.Version}",
            (onLine, ct) => _vfoxService.UninstallVersionAsync(versionInfo.SdkName, versionInfo.Version, onLine, ct),
            "Sdks_Status_VersionUninstalled",
            $"Uninstalled {versionInfo.SdkName}@{versionInfo.Version}.",
            cancellationToken);
    }

    private async Task ExecuteConfirmedVersionMutationAsync(
        VfoxSdkVersionInfo versionInfo,
        string confirmTitleKey,
        string confirmTitleFallback,
        string confirmMessageKey,
        string confirmMessageFallback,
        string taskTitleKey,
        string taskTitleFallback,
        string commandLine,
        Func<Action<ProcessOutputLine>, CancellationToken, ValueTask<WinRackResult<VfoxCommandResult>>> operation,
        string statusMessageKey,
        string statusMessageFallback,
        CancellationToken cancellationToken)
    {
        var loc = _errorCodeLocalizer.Localization;
        var confirmed = await _dialogService.ShowConfirmationAsync(
            loc.GetStringOrFallback(confirmTitleKey, confirmTitleFallback),
            loc.FormatOrFallback(confirmMessageKey, confirmMessageFallback, versionInfo.SdkName, versionInfo.Version),
            cancellationToken).ConfigureAwait(false);
        if (!confirmed || _disposed)
        {
            return;
        }

        await ClearBannersAsync().ConfigureAwait(false);
        var title = loc.FormatOrFallback(taskTitleKey, taskTitleFallback, versionInfo.SdkName, versionInfo.Version);

        var runOutcome = await VfoxTaskExecutionHelper.RunDrawerCommandAsync(
            _taskDrawer,
            title,
            operation,
            () => _disposed,
            msg => ErrorBanner = msg,
            _uiDispatcher,
            _errorCodeLocalizer,
            cancellationToken,
            commandLine).ConfigureAwait(false);

        if (!runOutcome.Succeeded || _disposed)
        {
            return;
        }

        await LoadAsync(cancellationToken).ConfigureAwait(false);
        await SetMutationSuccessAsync(
            loc.FormatOrFallback(statusMessageKey, statusMessageFallback, versionInfo.SdkName, versionInfo.Version)).ConfigureAwait(false);
    }

    private bool CanSetAlias()
        => SelectedInstalledSdk is not null &&
           !string.IsNullOrWhiteSpace(NewAliasName) &&
           !string.IsNullOrWhiteSpace(NewAliasTargetVersion);

    [RelayCommand(CanExecute = nameof(CanSetAlias))]
    private async Task SetAliasAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }

        if (SelectedInstalledSdk is not { } sdk)
        {
            await SetValidationErrorAsync("Sdks_Error_SelectSdkFirst", "Select an installed SDK plugin first.").ConfigureAwait(false);
            return;
        }

        if (string.IsNullOrWhiteSpace(NewAliasName) || string.IsNullOrWhiteSpace(NewAliasTargetVersion))
        {
            await SetValidationErrorAsync("Sdks_Error_AliasFieldsRequired", "Specify both alias name and target version.").ConfigureAwait(false);
            return;
        }

        var aliasName = NewAliasName.Trim();
        var targetVersion = NewAliasTargetVersion.Trim();
        await ClearBannersAsync().ConfigureAwait(false);

        var title = _errorCodeLocalizer.Localization.FormatOrFallback(
            "Sdks_Task_SetAlias",
            $"Set alias {sdk.SdkName}@{aliasName} -> {targetVersion}",
            sdk.SdkName,
            aliasName,
            targetVersion);

        var runOutcome = await VfoxTaskExecutionHelper.RunDrawerCommandAsync(
            _taskDrawer,
            title,
            (onLine, ct) => _vfoxService.SetAliasAsync(sdk.SdkName, aliasName, targetVersion, onLine, ct),
            () => _disposed,
            msg => ErrorBanner = msg,
            _uiDispatcher,
            _errorCodeLocalizer,
            cancellationToken,
            $"vfox alias set {sdk.SdkName} {aliasName} {targetVersion}").ConfigureAwait(false);

        if (!runOutcome.Succeeded || _disposed)
        {
            return;
        }

        await RefreshSelectedSdkAliasesAsync(sdk.SdkName, cancellationToken).ConfigureAwait(false);
        await _uiDispatcher.EnqueueAsync(() =>
        {
            if (!_disposed)
            {
                NewAliasName = string.Empty;
                NewAliasTargetVersion = string.Empty;
                StatusMessage = _errorCodeLocalizer.Localization.FormatOrFallback(
                    "Sdks_Status_AliasSet",
                    $"Alias {sdk.SdkName}@{aliasName} -> {targetVersion} saved.",
                    sdk.SdkName,
                    aliasName,
                    targetVersion);
                InventoryChanged?.Invoke(this, EventArgs.Empty);
            }
        }).ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task UnsetAliasAsync(VfoxAliasEntry? aliasEntry, CancellationToken cancellationToken = default)
    {
        if (aliasEntry is null || _disposed)
        {
            return;
        }

        var confirmed = await _dialogService.ShowConfirmationAsync(
            _errorCodeLocalizer.Localization.GetStringOrFallback("Sdks_Confirm_UnsetAliasTitle", "Remove SDK alias"),
            _errorCodeLocalizer.Localization.FormatOrFallback(
                "Sdks_Confirm_UnsetAliasMessage",
                $"Remove alias '{aliasEntry.SdkName}@{aliasEntry.AliasName}'?",
                aliasEntry.SdkName,
                aliasEntry.AliasName),
            cancellationToken).ConfigureAwait(false);
        if (!confirmed || _disposed)
        {
            return;
        }

        await ClearBannersAsync().ConfigureAwait(false);
        var title = _errorCodeLocalizer.Localization.FormatOrFallback(
            "Sdks_Task_UnsetAlias",
            $"Unset alias {aliasEntry.SdkName}@{aliasEntry.AliasName}",
            aliasEntry.SdkName,
            aliasEntry.AliasName);

        var runOutcome = await VfoxTaskExecutionHelper.RunDrawerCommandAsync(
            _taskDrawer,
            title,
            (onLine, ct) => _vfoxService.UnsetAliasAsync(aliasEntry.SdkName, aliasEntry.AliasName, onLine, ct),
            () => _disposed,
            msg => ErrorBanner = msg,
            _uiDispatcher,
            _errorCodeLocalizer,
            cancellationToken,
            $"vfox alias unset {aliasEntry.SdkName} {aliasEntry.AliasName}").ConfigureAwait(false);

        if (!runOutcome.Succeeded || _disposed)
        {
            return;
        }

        await RefreshSelectedSdkAliasesAsync(SelectedInstalledSdk?.SdkName, cancellationToken).ConfigureAwait(false);
        await SetMutationSuccessAsync(
            _errorCodeLocalizer.Localization.FormatOrFallback(
                "Sdks_Status_AliasUnset",
                $"Removed alias {aliasEntry.SdkName}@{aliasEntry.AliasName}.",
                aliasEntry.SdkName,
                aliasEntry.AliasName)).ConfigureAwait(false);
    }

    private bool CanDetectExternalSdks() => SelectedInstalledSdk is not null && !IsDetectingExternal;

    [RelayCommand(CanExecute = nameof(CanDetectExternalSdks))]
    private async Task DetectExternalSdksAsync(CancellationToken cancellationToken = default)
    {
        if (SelectedInstalledSdk is not { } sdk || _disposed)
        {
            return;
        }

        var (detectCts, version) = VfoxTaskExecutionHelper.BeginOperation(
            _syncLock,
            ref _detectCts,
            ref _detectVersion,
            ref _disposed,
            cancellationToken);

        await _uiDispatcher.EnqueueAsync(() =>
        {
            if (!_disposed && version == Volatile.Read(ref _detectVersion))
            {
                IsDetectingExternal = true;
                ErrorBanner = null;
                StatusMessage = null;
            }
        }).ConfigureAwait(false);

        try
        {
            var result = await _vfoxService.DetectExternalSdksAsync(sdk.SdkName, detectCts.Token).ConfigureAwait(false);
            await _uiDispatcher.EnqueueAsync(() =>
            {
                if (_disposed ||
                    version != Volatile.Read(ref _detectVersion) ||
                    !string.Equals(SelectedInstalledSdk?.SdkName, sdk.SdkName, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                if (!result.TryGetSuccess(out var candidates))
                {
                    result.TryGetFailure(out var failure);
                    ErrorBanner = _errorCodeLocalizer.FormatFailure(failure);
                    return;
                }

                VfoxTaskExecutionHelper.ReplaceCollection(DetectedCandidates, candidates);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation triggered by superseded detection or page unload.
        }
        finally
        {
            VfoxTaskExecutionHelper.CompleteOperation(_syncLock, ref _detectCts, detectCts);
            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() =>
            {
                if (!_disposed && version == Volatile.Read(ref _detectVersion))
                {
                    IsDetectingExternal = false;
                }
            }).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private void SelectDetectedCandidate(VfoxLinkCandidate? candidate)
    {
        if (candidate is null)
        {
            return;
        }

        ManualLinkDirectoryPath = candidate.DirectoryPath;
        ManualLinkVersionLabel = candidate.DetectedVersion ?? string.Empty;
    }

    [RelayCommand]
    private async Task BrowseLinkDirectoryAsync(CancellationToken cancellationToken = default)
    {
        var expectedSdkName = SelectedInstalledSdk?.SdkName;
        var picked = await _filePickerService.PickFolderAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(picked) || _disposed)
        {
            return;
        }

        await _uiDispatcher.EnqueueAsync(() =>
        {
            if (!_disposed &&
                (expectedSdkName is null || string.Equals(SelectedInstalledSdk?.SdkName, expectedSdkName, StringComparison.OrdinalIgnoreCase)))
            {
                ManualLinkDirectoryPath = picked;
                ErrorBanner = null;
            }
        }).ConfigureAwait(false);
    }

    private bool CanLinkExternalSdk()
        => SelectedInstalledSdk is not null &&
           !string.IsNullOrWhiteSpace(ManualLinkVersionLabel) &&
           !string.IsNullOrWhiteSpace(ManualLinkDirectoryPath);

    [RelayCommand(CanExecute = nameof(CanLinkExternalSdk))]
    private async Task LinkExternalSdkAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }

        if (SelectedInstalledSdk is not { } sdk)
        {
            await SetValidationErrorAsync("Sdks_Error_SelectSdkFirst", "Select an installed SDK plugin first.").ConfigureAwait(false);
            return;
        }

        if (string.IsNullOrWhiteSpace(ManualLinkVersionLabel) || string.IsNullOrWhiteSpace(ManualLinkDirectoryPath))
        {
            await SetValidationErrorAsync(
                "Sdks_Error_LinkFieldsRequired",
                "Specify both a version label and local directory to link.").ConfigureAwait(false);
            return;
        }

        var versionLabel = ManualLinkVersionLabel.Trim();
        var directoryPath = ManualLinkDirectoryPath.Trim();
        await ClearBannersAsync().ConfigureAwait(false);

        var title = _errorCodeLocalizer.Localization.FormatOrFallback(
            "Sdks_Task_LinkExternal",
            $"Link {sdk.SdkName}@{versionLabel}",
            sdk.SdkName,
            versionLabel);

        var runOutcome = await VfoxTaskExecutionHelper.RunDrawerCommandAsync(
            _taskDrawer,
            title,
            (onLine, ct) => _vfoxService.LinkExternalSdkAsync(sdk.SdkName, versionLabel, directoryPath, onLine, ct),
            () => _disposed,
            msg => ErrorBanner = msg,
            _uiDispatcher,
            _errorCodeLocalizer,
            cancellationToken,
            $"vfox link {sdk.SdkName}@{versionLabel} \"{directoryPath}\"").ConfigureAwait(false);

        if (!runOutcome.Succeeded || _disposed)
        {
            return;
        }

        await LoadAsync(cancellationToken).ConfigureAwait(false);
        await _uiDispatcher.EnqueueAsync(() =>
        {
            if (!_disposed)
            {
                ManualLinkVersionLabel = string.Empty;
                ManualLinkDirectoryPath = string.Empty;
                StatusMessage = _errorCodeLocalizer.Localization.FormatOrFallback(
                    "Sdks_Status_ExternalLinked",
                    $"Linked {sdk.SdkName}@{versionLabel} -> {directoryPath}.",
                    sdk.SdkName,
                    versionLabel,
                    directoryPath);
                InventoryChanged?.Invoke(this, EventArgs.Empty);
            }
        }).ConfigureAwait(false);
    }

    private async Task<bool> ExecuteAddPluginAsync(
        string pluginName,
        string? sourceUrl,
        CancellationToken cancellationToken)
    {
        if (_disposed)
        {
            return false;
        }

        await ClearBannersAsync().ConfigureAwait(false);
        var title = _errorCodeLocalizer.Localization.FormatOrFallback(
            "Sdks_Task_AddPlugin",
            $"Add plugin {pluginName}",
            pluginName);

        var commandLine = string.IsNullOrWhiteSpace(sourceUrl)
            ? $"vfox add {pluginName}"
            : $"vfox add -s {sourceUrl} {pluginName}";

        var runOutcome = await VfoxTaskExecutionHelper.RunDrawerCommandAsync(
            _taskDrawer,
            title,
            (onLine, ct) => _vfoxService.AddPluginAsync(pluginName, sourceUrl, onLine, ct),
            () => _disposed,
            msg => ErrorBanner = msg,
            _uiDispatcher,
            _errorCodeLocalizer,
            cancellationToken,
            commandLine).ConfigureAwait(false);

        if (!runOutcome.Succeeded || _disposed)
        {
            return false;
        }

        await LoadAsync(cancellationToken).ConfigureAwait(false);
        await SetMutationSuccessAsync(
            _errorCodeLocalizer.Localization.FormatOrFallback(
                "Sdks_Status_PluginAdded",
                $"Added plugin '{pluginName}'.",
                pluginName)).ConfigureAwait(false);
        return true;
    }

    private async Task RefreshSelectedSdkAliasesAsync(string? sdkName, CancellationToken cancellationToken)
    {
        if (_disposed)
        {
            return;
        }

        var (aliasCts, version) = await _uiDispatcher.EnqueueAsync<(CancellationTokenSource? Cts, long Version)>(() =>
        {
            if (_disposed || !string.Equals(SelectedInstalledSdk?.SdkName, sdkName, StringComparison.OrdinalIgnoreCase))
            {
                return (null, 0);
            }

            if (string.IsNullOrWhiteSpace(sdkName))
            {
                SelectedSdkAliases.Clear();
                return (null, 0);
            }

            var started = VfoxTaskExecutionHelper.BeginOperation(
                _syncLock,
                ref _aliasesCts,
                ref _aliasesVersion,
                ref _disposed,
                cancellationToken);
            return (started.Cts, started.Generation);
        }).ConfigureAwait(false);

        if (aliasCts is null)
        {
            return;
        }

        try
        {
            var aliasResult = await _vfoxService.ListAliasesAsync(sdkName!, aliasCts.Token).ConfigureAwait(false);
            await _uiDispatcher.EnqueueAsync(() =>
            {
                if (_disposed ||
                    version != Volatile.Read(ref _aliasesVersion) ||
                    !string.Equals(SelectedInstalledSdk?.SdkName, sdkName, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                if (aliasResult.TryGetSuccess(out var aliases))
                {
                    VfoxTaskExecutionHelper.ReplaceCollection(SelectedSdkAliases, aliases);
                }
                else
                {
                    SelectedSdkAliases.Clear();
                    if (aliasResult.TryGetFailure(out var aliasFailure))
                    {
                        ErrorBanner = _errorCodeLocalizer.FormatFailure(aliasFailure);
                    }
                }

                RebuildInstalledVersionRows();
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation triggered by selection change or caller cancel.
        }
        finally
        {
            VfoxTaskExecutionHelper.CompleteOperation(_syncLock, ref _aliasesCts, aliasCts);
        }
    }

    private void RefreshPluginInstalledFlags()
    {
        var installedNames = InstalledSdks
            .Select(static s => s.SdkName)
            .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

        if (_allPlugins.Any(p => installedNames.Contains(p.Name) != p.IsInstalled))
        {
            _allPlugins = [.. _allPlugins.Select(p => p with { IsInstalled = installedNames.Contains(p.Name) })];
        }

        ApplyPluginFilter();
    }

    private void ApplyInstalledSdkFilter()
    {
        var previousName = SelectedInstalledSdk?.SdkName;
        var pendingName = _pendingSdkSelection;
        var query = InstalledSdkSearchQuery.Trim();

        IEnumerable<VfoxInstalledSdk> filtered = string.IsNullOrEmpty(query)
            ? InstalledSdks
            : InstalledSdks.Where(s =>
                s.SdkName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                s.Versions.Any(v => v.Version.Contains(query, StringComparison.OrdinalIgnoreCase)));

        VfoxTaskExecutionHelper.ReplaceCollection(FilteredInstalledSdks, filtered);
        IsEmptyInstalledSdks = FilteredInstalledSdks.Count == 0;

        var pendingMatch = pendingName is not null
            ? FilteredInstalledSdks.FirstOrDefault(s => string.Equals(s.SdkName, pendingName, StringComparison.OrdinalIgnoreCase))
            : null;
        if (pendingMatch is not null)
        {
            _pendingSdkSelection = null;
            SelectedInstalledSdk = pendingMatch;
            return;
        }

        var restored = previousName is not null
            ? FilteredInstalledSdks.FirstOrDefault(s => string.Equals(s.SdkName, previousName, StringComparison.OrdinalIgnoreCase))
            : null;
        SelectedInstalledSdk = restored ?? FilteredInstalledSdks.FirstOrDefault();
    }

    private void RebuildInstalledVersionRows()
    {
        if (SelectedInstalledSdk is null)
        {
            SelectedInstalledVersionRows.Clear();
            SelectedSdkSummaryText = string.Empty;
            return;
        }

        var aliasLookup = SelectedSdkAliases
            .GroupBy(static a => a.ResolvedVersion, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                static g => g.Key,
                static g => string.Join(" · ", g.Select(static a => a.AliasName)),
                StringComparer.OrdinalIgnoreCase);

        var rows = SelectedInstalledVersions
            .Select(v => new SdkInstalledVersionRowItem(
                v,
                aliasLookup.TryGetValue(v.Version, out var aliases) ? aliases : string.Empty));

        VfoxTaskExecutionHelper.ReplaceCollection(SelectedInstalledVersionRows, rows);
        SelectedSdkSummaryText = _errorCodeLocalizer.Localization.FormatOrFallback(
            "Sdks_Workbench_SdkSummaryFormat",
            $"{SelectedInstalledVersions.Count} versions · {SelectedSdkAliases.Count} aliases",
            SelectedInstalledVersions.Count,
            SelectedSdkAliases.Count);
    }

    private void SyncRemoteVersionInstalledFlags(VfoxInstalledSdk? sdk)
    {
        if (AvailableVersions.Count == 0)
        {
            return;
        }

        var installedVersions = (sdk?.Versions ?? [])
            .Select(static v => NormalizeVersionKey(v.Version))
            .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

        if (!AvailableVersions.Any(v => v.IsInstalled != installedVersions.Contains(NormalizeVersionKey(v.Version))))
        {
            return;
        }

        var updated = AvailableVersions
            .Select(v => v with { IsInstalled = installedVersions.Contains(NormalizeVersionKey(v.Version)) })
            .ToList();
        VfoxTaskExecutionHelper.ReplaceCollection(AvailableVersions, updated);
        ApplyVersionFilter();
    }

    private static string NormalizeVersionKey(string version)
    {
        var trimmed = version.Trim();
        if ((trimmed.StartsWith('v') || trimmed.StartsWith('V')) &&
            trimmed.Length > 1 &&
            char.IsAsciiDigit(trimmed[1]))
        {
            return trimmed[1..];
        }

        return trimmed;
    }

    private void ApplyVersionFilter()
    {
        var query = VersionSearchQuery.Trim();
        var ltsOnly = ShowLtsOnly;

        IEnumerable<VfoxRemoteVersionInfo> filtered = AvailableVersions;
        if (ltsOnly)
        {
            filtered = filtered.Where(static v => v.IsLts);
        }

        if (!string.IsNullOrEmpty(query))
        {
            filtered = filtered.Where(v => v.MatchesQuery(query));
        }

        VfoxTaskExecutionHelper.ReplaceCollection(FilteredAvailableVersions, filtered);
        HasAvailableVersions = AvailableVersions.Count > 0;
        HasLtsAvailableVersions = AvailableVersions.Any(static v => v.IsLts);
        if (!HasAvailableVersions)
        {
            AvailableVersionsSummaryText = string.Empty;
        }
        else if (FilteredAvailableVersions.Count == AvailableVersions.Count)
        {
            AvailableVersionsSummaryText = _errorCodeLocalizer.Localization.FormatOrFallback(
                "Sdks_RemoteVersions_TotalFormat",
                $"{AvailableVersions.Count} versions",
                AvailableVersions.Count);
        }
        else
        {
            AvailableVersionsSummaryText = _errorCodeLocalizer.Localization.FormatOrFallback(
                "Sdks_RemoteVersions_FilteredFormat",
                $"{FilteredAvailableVersions.Count} / {AvailableVersions.Count} versions",
                FilteredAvailableVersions.Count,
                AvailableVersions.Count);
        }
    }

    private void ApplyPluginFilter()
    {
        var query = SearchQuery.Trim();
        IEnumerable<VfoxPluginInfo> filtered = string.IsNullOrEmpty(query)
            ? _allPlugins
            : _allPlugins.Where(p =>
                p.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(p.Category) && p.Category.Contains(query, StringComparison.OrdinalIgnoreCase)));

        VfoxTaskExecutionHelper.ReplaceCollection(FilteredPlugins, filtered);
    }

    private Task ClearBannersAsync()
        => _uiDispatcher.EnqueueAsync(() =>
        {
            if (!_disposed)
            {
                ErrorBanner = null;
                StatusMessage = null;
            }
        });

    private Task SetMutationSuccessAsync(string message)
        => _uiDispatcher.EnqueueAsync(() =>
        {
            if (!_disposed)
            {
                StatusMessage = message;
                InventoryChanged?.Invoke(this, EventArgs.Empty);
            }
        });

    private Task SetValidationErrorAsync(string key, string fallback)
        => _uiDispatcher.EnqueueAsync(() =>
        {
            if (!_disposed)
            {
                ErrorBanner = _errorCodeLocalizer.Localization.GetStringOrFallback(key, fallback);
            }
        });

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        VfoxTaskExecutionHelper.CancelSlot(_syncLock, ref _loadCts);
        VfoxTaskExecutionHelper.CancelSlot(_syncLock, ref _catalogCts);
        VfoxTaskExecutionHelper.CancelSlot(_syncLock, ref _searchCts);
        VfoxTaskExecutionHelper.CancelSlot(_syncLock, ref _detectCts);
        VfoxTaskExecutionHelper.CancelSlot(_syncLock, ref _aliasesCts);
    }
}
