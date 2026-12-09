using System.Collections.ObjectModel;
using ChonkyBird.WinRack.Core.Vfox.Abstractions;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ChonkyBird.WinRack.Presentation.ViewModels.Sdks;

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
    private readonly Lock _syncLock = new();
    private readonly bool _isInitializing;

    private IReadOnlyList<VfoxPluginInfo> _allPlugins = [];
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _catalogCts;
    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _detectCts;
    private long _loadVersion;
    private long _catalogVersion;
    private long _searchVersion;
    private long _detectVersion;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="SdkPluginsAndVersionsViewModel"/> class.
    /// </summary>
    /// <param name="vfoxService">Domain service for <c>vfox</c> CLI operations.</param>
    /// <param name="taskDrawer">Shared bottom task output drawer.</param>
    /// <param name="dialogService">Modal confirmation dialog service.</param>
    /// <param name="filePickerService">Native folder picker service for external SDK linking.</param>
    /// <param name="errorCodeLocalizer">Error and UI string localizer.</param>
    /// <param name="uiDispatcher">UI thread dispatcher.</param>
    public SdkPluginsAndVersionsViewModel(
        IVfoxService vfoxService,
        TaskDrawerViewModel taskDrawer,
        IDialogService dialogService,
        IFilePickerService filePickerService,
        ErrorCodeLocalizer errorCodeLocalizer,
        IUiDispatcher uiDispatcher)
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

        _isInitializing = true;
        IsLoading = false;
        IsFetchingCatalog = false;
        IsSearchingVersions = false;
        IsDetectingExternal = false;
        ErrorBanner = null;
        StatusMessage = null;
        SearchQuery = string.Empty;
        CustomPluginName = string.Empty;
        CustomPluginSourceUrl = string.Empty;
        SelectedInstalledSdk = null;
        SelectedAvailableVersion = null;
        ManualVersionInput = string.Empty;
        NewAliasName = string.Empty;
        NewAliasTargetVersion = string.Empty;
        ManualLinkVersionLabel = string.Empty;
        ManualLinkDirectoryPath = string.Empty;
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
    /// Gets or sets the filter text for available plugins.
    /// </summary>
    [ObservableProperty]
    public partial string SearchQuery { get; set; }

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
    /// Gets or sets the selected remote version returned by <c>vfox search</c>.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(InstallVersionCommand))]
    public partial string? SelectedAvailableVersion { get; set; }

    /// <summary>
    /// Gets or sets an explicit version string to install via <c>vfox install</c>.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(InstallVersionCommand))]
    public partial string ManualVersionInput { get; set; }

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
    /// Gets installed versions of <see cref="SelectedInstalledSdk"/>.
    /// </summary>
    public ObservableCollection<VfoxSdkVersionInfo> SelectedInstalledVersions { get; } = [];

    /// <summary>
    /// Gets remote versions retrieved via <c>vfox search</c>.
    /// </summary>
    public ObservableCollection<string> AvailableVersions { get; } = [];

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

    partial void OnSelectedInstalledSdkChanged(VfoxInstalledSdk? value)
    {
        if (_isInitializing)
        {
            return;
        }

        VfoxTaskExecutionHelper.ReplaceCollection(SelectedInstalledVersions, value?.Versions ?? []);
        AvailableVersions.Clear();
        SelectedAvailableVersion = null;
        DetectedCandidates.Clear();
        _ = RefreshSelectedSdkAliasesAsync(value?.SdkName);
    }

    private bool CanLoad() => !IsLoading;

    [RelayCommand(CanExecute = nameof(CanLoad))]
    private async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }

        var loadCts = VfoxTaskExecutionHelper.ReplaceCts(_syncLock, ref _loadCts, ref _disposed, cancellationToken);
        var version = Interlocked.Increment(ref _loadVersion);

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

            var previousName = SelectedInstalledSdk?.SdkName;
            var targetSdkName = previousName is not null
                ? sdks.FirstOrDefault(s => string.Equals(s.SdkName, previousName, StringComparison.OrdinalIgnoreCase))?.SdkName
                : null;
            targetSdkName ??= sdks.Count > 0 ? sdks[0].SdkName : null;
            IReadOnlyList<VfoxAliasEntry> aliases = [];
            if (!string.IsNullOrWhiteSpace(targetSdkName))
            {
                var aliasResult = await _vfoxService.ListAliasesAsync(targetSdkName, loadCts.Token).ConfigureAwait(false);
                if (aliasResult.TryGetSuccess(out var loadedAliases))
                {
                    aliases = loadedAliases;
                }
            }

            await _uiDispatcher.EnqueueAsync(() =>
            {
                if (_disposed || version != Volatile.Read(ref _loadVersion))
                {
                    return;
                }

                var previousName = SelectedInstalledSdk?.SdkName;
                VfoxTaskExecutionHelper.ReplaceCollection(InstalledSdks, sdks);

                var restored = previousName is not null
                    ? InstalledSdks.FirstOrDefault(s => string.Equals(s.SdkName, previousName, StringComparison.OrdinalIgnoreCase))
                    : null;
                SelectedInstalledSdk = restored ?? InstalledSdks.FirstOrDefault();

                VfoxTaskExecutionHelper.ReplaceCollection(
                    SelectedInstalledVersions,
                    SelectedInstalledSdk?.Versions ?? []);
                VfoxTaskExecutionHelper.ReplaceCollection(SelectedSdkAliases, aliases);
                RefreshPluginInstalledFlags();
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation triggered by superseded refresh or page unload.
        }
        finally
        {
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

        var catalogCts = VfoxTaskExecutionHelper.ReplaceCts(_syncLock, ref _catalogCts, ref _disposed, cancellationToken);
        var version = Interlocked.Increment(ref _catalogVersion);

        await _uiDispatcher.EnqueueAsync(() =>
        {
            if (!_disposed && version == Volatile.Read(ref _catalogVersion))
            {
                IsFetchingCatalog = true;
                ErrorBanner = null;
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
            : ExecuteAddPluginAsync(plugin.Name, plugin.SourceUrl, cancellationToken);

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
            "Update plugin {0}",
            target.SdkName);

        var runOutcome = await VfoxTaskExecutionHelper.RunDrawerCommandAsync(
            _taskDrawer,
            title,
            (onLine, ct) => _vfoxService.UpdatePluginAsync(target.SdkName, onLine, ct),
            () => _disposed,
            msg => ErrorBanner = msg,
            _uiDispatcher,
            _errorCodeLocalizer,
            cancellationToken).ConfigureAwait(false);

        if (!runOutcome.Succeeded || _disposed)
        {
            return;
        }

        await LoadAsync(cancellationToken).ConfigureAwait(false);
        await SetStatusAsync(
            _errorCodeLocalizer.Localization.FormatOrFallback(
                "Sdks_Status_PluginUpdated",
                "Updated plugin '{0}'.",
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
            cancellationToken).ConfigureAwait(false);

        if (!runOutcome.Succeeded || _disposed)
        {
            return;
        }

        await LoadAsync(cancellationToken).ConfigureAwait(false);
        await SetStatusAsync(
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
                "Remove plugin '{0}' and its installed versions via vfox remove --yes?",
                target.SdkName),
            cancellationToken).ConfigureAwait(false);
        if (!confirmed || _disposed)
        {
            return;
        }

        await ClearBannersAsync().ConfigureAwait(false);
        var title = _errorCodeLocalizer.Localization.FormatOrFallback(
            "Sdks_Task_RemovePlugin",
            "Remove plugin {0}",
            target.SdkName);

        var runOutcome = await VfoxTaskExecutionHelper.RunDrawerCommandAsync(
            _taskDrawer,
            title,
            (onLine, ct) => _vfoxService.RemovePluginAsync(target.SdkName, onLine, ct),
            () => _disposed,
            msg => ErrorBanner = msg,
            _uiDispatcher,
            _errorCodeLocalizer,
            cancellationToken).ConfigureAwait(false);

        if (!runOutcome.Succeeded || _disposed)
        {
            return;
        }

        await LoadAsync(cancellationToken).ConfigureAwait(false);
        await SetStatusAsync(
            _errorCodeLocalizer.Localization.FormatOrFallback(
                "Sdks_Status_PluginRemoved",
                "Removed plugin '{0}'.",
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

        var searchCts = VfoxTaskExecutionHelper.ReplaceCts(_syncLock, ref _searchCts, ref _disposed, cancellationToken);
        var version = Interlocked.Increment(ref _searchVersion);

        await _uiDispatcher.EnqueueAsync(() =>
        {
            if (!_disposed && version == Volatile.Read(ref _searchVersion))
            {
                IsSearchingVersions = true;
                ErrorBanner = null;
            }
        }).ConfigureAwait(false);

        try
        {
            var result = await _vfoxService.SearchVersionsAsync(sdk.SdkName, searchCts.Token).ConfigureAwait(false);
            await _uiDispatcher.EnqueueAsync(() =>
            {
                if (_disposed || version != Volatile.Read(ref _searchVersion))
                {
                    return;
                }

                if (!result.TryGetSuccess(out var versions))
                {
                    result.TryGetFailure(out var failure);
                    ErrorBanner = _errorCodeLocalizer.FormatFailure(failure);
                    return;
                }

                VfoxTaskExecutionHelper.ReplaceCollection(AvailableVersions, versions);
                SelectedAvailableVersion = AvailableVersions.FirstOrDefault();
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation triggered by superseded search or page unload.
        }
        finally
        {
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
           (!string.IsNullOrWhiteSpace(ManualVersionInput) || !string.IsNullOrWhiteSpace(SelectedAvailableVersion));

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
            ? SelectedAvailableVersion
            : ManualVersionInput;
        if (string.IsNullOrWhiteSpace(rawVersion))
        {
            await SetValidationErrorAsync("Sdks_Error_VersionRequired", "Specify a version to install.").ConfigureAwait(false);
            return;
        }

        var targetVersion = rawVersion.Trim();
        await ClearBannersAsync().ConfigureAwait(false);

        var title = _errorCodeLocalizer.Localization.FormatOrFallback(
            "Sdks_Task_InstallVersion",
            "Install {0}@{1}",
            sdk.SdkName,
            targetVersion);

        var runOutcome = await VfoxTaskExecutionHelper.RunDrawerCommandAsync(
            _taskDrawer,
            title,
            (onLine, ct) => _vfoxService.InstallVersionAsync(sdk.SdkName, targetVersion, reinstall: false, onLine, ct),
            () => _disposed,
            msg => ErrorBanner = msg,
            _uiDispatcher,
            _errorCodeLocalizer,
            cancellationToken).ConfigureAwait(false);

        if (!runOutcome.Succeeded || _disposed)
        {
            return;
        }

        await LoadAsync(cancellationToken).ConfigureAwait(false);
        await _uiDispatcher.EnqueueAsync(() =>
        {
            if (!_disposed)
            {
                ManualVersionInput = string.Empty;
                StatusMessage = _errorCodeLocalizer.Localization.FormatOrFallback(
                    "Sdks_Status_VersionInstalled",
                    "Installed {0}@{1}.",
                    sdk.SdkName,
                    targetVersion);
            }
        }).ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task UninstallVersionAsync(
        VfoxSdkVersionInfo? versionInfo,
        CancellationToken cancellationToken = default)
    {
        if (versionInfo is null || _disposed)
        {
            return;
        }

        var confirmed = await _dialogService.ShowConfirmationAsync(
            _errorCodeLocalizer.Localization.GetStringOrFallback("Sdks_Confirm_UninstallVersionTitle", "Uninstall SDK version"),
            _errorCodeLocalizer.Localization.FormatOrFallback(
                "Sdks_Confirm_UninstallVersionMessage",
                "Uninstall {0}@{1}?",
                versionInfo.SdkName,
                versionInfo.Version),
            cancellationToken).ConfigureAwait(false);
        if (!confirmed || _disposed)
        {
            return;
        }

        await ClearBannersAsync().ConfigureAwait(false);
        var title = _errorCodeLocalizer.Localization.FormatOrFallback(
            "Sdks_Task_UninstallVersion",
            "Uninstall {0}@{1}",
            versionInfo.SdkName,
            versionInfo.Version);

        var runOutcome = await VfoxTaskExecutionHelper.RunDrawerCommandAsync(
            _taskDrawer,
            title,
            (onLine, ct) => _vfoxService.UninstallVersionAsync(versionInfo.SdkName, versionInfo.Version, onLine, ct),
            () => _disposed,
            msg => ErrorBanner = msg,
            _uiDispatcher,
            _errorCodeLocalizer,
            cancellationToken).ConfigureAwait(false);

        if (!runOutcome.Succeeded || _disposed)
        {
            return;
        }

        await LoadAsync(cancellationToken).ConfigureAwait(false);
        await SetStatusAsync(
            _errorCodeLocalizer.Localization.FormatOrFallback(
                "Sdks_Status_VersionUninstalled",
                "Uninstalled {0}@{1}.",
                versionInfo.SdkName,
                versionInfo.Version)).ConfigureAwait(false);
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
            "Set alias {0}@{1} -> {2}",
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
            cancellationToken).ConfigureAwait(false);

        if (!runOutcome.Succeeded || _disposed)
        {
            return;
        }

        await RefreshSelectedSdkAliasesAsync(sdk.SdkName).ConfigureAwait(false);
        await _uiDispatcher.EnqueueAsync(() =>
        {
            if (!_disposed)
            {
                NewAliasName = string.Empty;
                NewAliasTargetVersion = string.Empty;
                StatusMessage = _errorCodeLocalizer.Localization.FormatOrFallback(
                    "Sdks_Status_AliasSet",
                    "Alias {0}@{1} -> {2} saved.",
                    sdk.SdkName,
                    aliasName,
                    targetVersion);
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
                "Remove alias '{0}@{1}'?",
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
            "Unset alias {0}@{1}",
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
            cancellationToken).ConfigureAwait(false);

        if (!runOutcome.Succeeded || _disposed)
        {
            return;
        }

        await RefreshSelectedSdkAliasesAsync(SelectedInstalledSdk?.SdkName).ConfigureAwait(false);
        await SetStatusAsync(
            _errorCodeLocalizer.Localization.FormatOrFallback(
                "Sdks_Status_AliasUnset",
                "Removed alias {0}@{1}.",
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

        var detectCts = VfoxTaskExecutionHelper.ReplaceCts(_syncLock, ref _detectCts, ref _disposed, cancellationToken);
        var version = Interlocked.Increment(ref _detectVersion);

        await _uiDispatcher.EnqueueAsync(() =>
        {
            if (!_disposed && version == Volatile.Read(ref _detectVersion))
            {
                IsDetectingExternal = true;
                ErrorBanner = null;
            }
        }).ConfigureAwait(false);

        try
        {
            var result = await _vfoxService.DetectExternalSdksAsync(sdk.SdkName, detectCts.Token).ConfigureAwait(false);
            await _uiDispatcher.EnqueueAsync(() =>
            {
                if (_disposed || version != Volatile.Read(ref _detectVersion))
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
        var picked = await _filePickerService.PickFolderAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(picked) || _disposed)
        {
            return;
        }

        await _uiDispatcher.EnqueueAsync(() =>
        {
            if (!_disposed)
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
            "Link {0}@{1}",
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
            cancellationToken).ConfigureAwait(false);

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
                    "Linked {0}@{1} -> {2}.",
                    sdk.SdkName,
                    versionLabel,
                    directoryPath);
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
            "Add plugin {0}",
            pluginName);

        var runOutcome = await VfoxTaskExecutionHelper.RunDrawerCommandAsync(
            _taskDrawer,
            title,
            (onLine, ct) => _vfoxService.AddPluginAsync(pluginName, sourceUrl, onLine, ct),
            () => _disposed,
            msg => ErrorBanner = msg,
            _uiDispatcher,
            _errorCodeLocalizer,
            cancellationToken).ConfigureAwait(false);

        if (!runOutcome.Succeeded || _disposed)
        {
            return false;
        }

        await LoadAsync(cancellationToken).ConfigureAwait(false);
        await SetStatusAsync(
            _errorCodeLocalizer.Localization.FormatOrFallback(
                "Sdks_Status_PluginAdded",
                "Added plugin '{0}'.",
                pluginName)).ConfigureAwait(false);
        return true;
    }

    private async Task RefreshSelectedSdkAliasesAsync(string? sdkName)
    {
        if (_disposed)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(sdkName))
        {
            await _uiDispatcher.EnqueueAsync(() =>
            {
                if (!_disposed)
                {
                    SelectedSdkAliases.Clear();
                }
            }).ConfigureAwait(false);
            return;
        }

        var aliasResult = await _vfoxService.ListAliasesAsync(sdkName, CancellationToken.None).ConfigureAwait(false);
        await _uiDispatcher.EnqueueAsync(() =>
        {
            if (_disposed || !string.Equals(SelectedInstalledSdk?.SdkName, sdkName, StringComparison.OrdinalIgnoreCase))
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
            }
        }).ConfigureAwait(false);
    }

    private void RefreshPluginInstalledFlags()
    {
        var installedNames = InstalledSdks
            .Select(static s => s.SdkName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (_allPlugins.Any(p => installedNames.Contains(p.Name) != p.IsInstalled))
        {
            _allPlugins = [.. _allPlugins.Select(p => p with { IsInstalled = installedNames.Contains(p.Name) })];
        }

        ApplyPluginFilter();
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

    private Task SetStatusAsync(string message)
        => _uiDispatcher.EnqueueAsync(() =>
        {
            if (!_disposed)
            {
                StatusMessage = message;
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
        VfoxTaskExecutionHelper.DisposeCtsSlot(_syncLock, ref _loadCts);
        VfoxTaskExecutionHelper.DisposeCtsSlot(_syncLock, ref _catalogCts);
        VfoxTaskExecutionHelper.DisposeCtsSlot(_syncLock, ref _searchCts);
        VfoxTaskExecutionHelper.DisposeCtsSlot(_syncLock, ref _detectCts);
    }
}
