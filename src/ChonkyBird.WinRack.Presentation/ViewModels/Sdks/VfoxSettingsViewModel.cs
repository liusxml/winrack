using System.Collections.ObjectModel;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Localization;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Orchestration.Proxy;
using ChonkyBird.WinRack.Core.Orchestration.Terminal;
using ChonkyBird.WinRack.Core.Scoop.Config;
using ChonkyBird.WinRack.Core.Vfox.Abstractions;
using ChonkyBird.WinRack.Core.Vfox.Config;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Core.Vfox.Paths;
using ChonkyBird.WinRack.Core.Vfox.ShellHooks;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;
using ChonkyBird.WinRack.Presentation.ViewModels.Terminal;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ChonkyBird.WinRack.Presentation.ViewModels.Sdks;

/// <summary>
/// ViewModel managing <c>vfox</c> configuration (<c>config.yaml</c>), <c>customVfoxHome</c>,
/// redacted proxy synchronization from Scoop without leaking secrets, and strictly read-only shell hook snippets.
/// </summary>
public sealed partial class VfoxSettingsViewModel : ObservableObject, IDisposable
{
    private static readonly char[] TokenListSeparators = [',', ';', '\r', '\n'];

    private readonly VfoxConfigStore _vfoxConfigStore;
    private readonly IVfoxPathResolver _vfoxPathResolver;
    private readonly ShellHookSnippetProvider _shellHookSnippetProvider;
    private readonly WinRackSettingsStore _settingsStore;
    private readonly ScoopConfigStore _scoopConfigStore;
    private readonly TaskDrawerViewModel _taskDrawer;
    private readonly IFilePickerService _filePickerService;
    private readonly IClipboardService _clipboardService;
    private readonly ErrorCodeLocalizer _errorCodeLocalizer;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly IUnifiedProxyService? _unifiedProxyService;
    private readonly INavigationService? _navigationService;
    private readonly IVfoxService? _vfoxService;
    private readonly IDialogService? _dialogService;
    private readonly IManagedProfileWriter? _profileWriter;
    private readonly IShellLauncher? _shellLauncher;
    private readonly Lock _syncLock = new();
    private readonly bool _isInitializing;

    private enum SettingsSection
    {
        All = 0,
        Storage = 1,
        Path = 2,
        Legacy = 3,
        RegistryAndDiagnostics = 4,
        Proxy = 5,
        CoreConfig = 6,
        GithubMirror = 7,
    }

    private bool _hasSavedProxyUrl;
    private string? _resolvedVfoxHome;
    private string? _loadedStorageSdkPath;
    private string? _loadedGithubBaseUrl;
    private IReadOnlyList<string> _detectedExternalComponents = [];
    private ProfileSnippetSelection _existingManagedSelection = new(IncludePsReadLine: false);
    private CancellationTokenSource? _loadCts;
    private long _loadVersion;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="VfoxSettingsViewModel"/> class.
    /// </summary>
    /// <param name="vfoxConfigStore"><c>vfox</c> <c>config.yaml</c> persistence store.</param>
    /// <param name="vfoxPathResolver">Path resolver for <c>vfox</c> home and <c>config.yaml</c>.</param>
    /// <param name="shellHookSnippetProvider">Read-only shell profile activation snippet provider.</param>
    /// <param name="settingsStore">WinRack settings persistence store (<c>customVfoxHome</c>).</param>
    /// <param name="scoopConfigStore">Read-only Scoop configuration source for explicit proxy sync.</param>
    /// <param name="taskDrawer">Shared drawer tracking in-flight write locks cleanly on close.</param>
    /// <param name="filePickerService">Native folder picker abstraction.</param>
    /// <param name="clipboardService">Clipboard service for copying read-only shell snippets.</param>
    /// <param name="errorCodeLocalizer">Error and UI string localizer.</param>
    /// <param name="uiDispatcher">UI thread dispatcher.</param>
    /// <param name="unifiedProxyService">Optional unified proxy service for read-only Scoop + <c>vfox</c> proxy alignment status.</param>
    /// <param name="navigationService">Optional navigation service for deep-linking to centralized Settings proxy controls and Terminal Tools.</param>
    /// <param name="vfoxService">Optional <c>vfox</c> domain service enabling native <c>vfox migrate</c> directory migration.</param>
    /// <param name="dialogService">Optional dialog service presenting migration and <c>$PROFILE</c> write confirmations.</param>
    /// <param name="profileWriter">Optional GUI-only PowerShell <c>$PROFILE</c> fenced-block writer for <c>vfox activate pwsh</c>.</param>
    /// <param name="shellLauncher">Optional shell launcher used to reveal <c>$PROFILE</c> in File Explorer.</param>
    public VfoxSettingsViewModel(
        VfoxConfigStore vfoxConfigStore,
        IVfoxPathResolver vfoxPathResolver,
        ShellHookSnippetProvider shellHookSnippetProvider,
        WinRackSettingsStore settingsStore,
        ScoopConfigStore scoopConfigStore,
        TaskDrawerViewModel taskDrawer,
        IFilePickerService filePickerService,
        IClipboardService clipboardService,
        ErrorCodeLocalizer errorCodeLocalizer,
        IUiDispatcher uiDispatcher,
        IUnifiedProxyService? unifiedProxyService = null,
        INavigationService? navigationService = null,
        IVfoxService? vfoxService = null,
        IDialogService? dialogService = null,
        IManagedProfileWriter? profileWriter = null,
        IShellLauncher? shellLauncher = null)
    {
        ArgumentNullException.ThrowIfNull(vfoxConfigStore);
        ArgumentNullException.ThrowIfNull(vfoxPathResolver);
        ArgumentNullException.ThrowIfNull(shellHookSnippetProvider);
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(scoopConfigStore);
        ArgumentNullException.ThrowIfNull(taskDrawer);
        ArgumentNullException.ThrowIfNull(filePickerService);
        ArgumentNullException.ThrowIfNull(clipboardService);
        ArgumentNullException.ThrowIfNull(errorCodeLocalizer);
        ArgumentNullException.ThrowIfNull(uiDispatcher);

        _vfoxConfigStore = vfoxConfigStore;
        _vfoxPathResolver = vfoxPathResolver;
        _shellHookSnippetProvider = shellHookSnippetProvider;
        _settingsStore = settingsStore;
        _scoopConfigStore = scoopConfigStore;
        _taskDrawer = taskDrawer;
        _filePickerService = filePickerService;
        _clipboardService = clipboardService;
        _errorCodeLocalizer = errorCodeLocalizer;
        _uiDispatcher = uiDispatcher;
        _unifiedProxyService = unifiedProxyService;
        _navigationService = navigationService;
        _vfoxService = vfoxService;
        _dialogService = dialogService;
        _profileWriter = profileWriter;
        _shellLauncher = shellLauncher;

        _isInitializing = true;
        IsLoading = false;
        HasLoadedConfig = false;
        IsSaving = false;
        ErrorBanner = null;
        StatusMessage = null;
        CustomVfoxHome = null;
        ResolvedVfoxHomeDisplay = string.Empty;
        ConfigFilePathDisplay = string.Empty;
        ConfigFileExists = false;
        StorageSdkPath = string.Empty;
        EffectiveStorageSdkPath = string.Empty;
        HasEffectiveStorageSdkFolder = false;
        PathMode = VfoxPathMode.Baseline;
        PathPreserveText = string.Empty;
        LegacyVersionFileEnable = true;
        LegacyVersionFileStrategy = VfoxLegacyVersionStrategy.LatestInstalled;
        RegistryAddress = string.Empty;
        DiagnosticsIgnoreText = string.Empty;
        CacheAvailableHookDuration = string.Empty;
        GitignoreEnable = false;
        DiagnosticsOnUse = false;
        GithubBaseUrl = string.Empty;
        ProxyEnable = false;
        ProxyUrlInput = string.Empty;
        CurrentProxyDisplay = _errorCodeLocalizer.Localization.GetStringOrFallback("Sdks_Settings_ProxyNone", "Not configured");
        UnifiedProxyStatusSummary = _errorCodeLocalizer.Localization.GetStringOrFallback("Overview_Proxy_Disabled", "Direct connection (proxy off)");
        UnifiedProxyEndpointDisplay = null;
        IsUnifiedProxyEnabled = false;
        IsUnifiedProxyAligned = true;
        IsVfoxProxySyncedWithWinRack = true;
        SelectedShellTab = ShellHookKind.PowerShell;
        ProfilePathResolved = false;
        ProfilePathDisplay = string.Empty;
        HasVfoxManagedHook = false;
        ExecutionPolicyStatus = PowerShellExecutionPolicyStatus.Unknown;
        VfoxProfileBadgeText = _errorCodeLocalizer.Localization.GetStringOrFallback("Sdks_Profile_VfoxAbsent", "vfox hook not written");
        ExecutionPolicyBadgeText = _errorCodeLocalizer.Localization.GetStringOrFallback("Terminal_ExecPolicy_Pending", "Execution policy: RemoteSigned (CurrentUser, no admin required)");
        ActiveShellSnippetPreview = CompositeProfileSnippetGenerator.GenerateManagedBlock(
            new ProfileSnippetSelection(IncludePsReadLine: false, IncludeVfox: true));
        ActiveShellNotes = _errorCodeLocalizer.Localization.GetStringOrFallback(
            "Sdks_Profile_PwshNotes",
            "Writes only the vfox activation hook inside WinRack's fenced $PROFILE block while preserving existing terminal enhancements.");
        _isInitializing = false;
    }

    /// <summary>
    /// Gets a value indicating whether configuration loading is running.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LoadCommand))]
    public partial bool IsLoading { get; set; }

    /// <summary>
    /// Gets a value indicating whether initial configuration has loaded successfully from disk.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveStorageSdkPathCommand))]
    [NotifyCanExecuteChangedFor(nameof(SavePathSettingsCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveLegacyVersionFileCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveRegistryAndDiagnosticsCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveCoreConfigCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveGithubBaseUrlCommand))]
    [NotifyCanExecuteChangedFor(nameof(ResetRegistryAddressCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveProxyCommand))]
    [NotifyCanExecuteChangedFor(nameof(ClearProxyCommand))]
    [NotifyCanExecuteChangedFor(nameof(SyncProxyFromScoopCommand))]
    public partial bool HasLoadedConfig { get; set; }

    /// <summary>
    /// Gets a value indicating whether a configuration write operation is running.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSyncProxyFromWinRack))]
    [NotifyPropertyChangedFor(nameof(CanWriteVfoxProfile))]
    [NotifyPropertyChangedFor(nameof(CanRemoveVfoxProfile))]
    [NotifyCanExecuteChangedFor(nameof(BrowseCustomVfoxHomeCommand))]
    [NotifyCanExecuteChangedFor(nameof(ClearCustomVfoxHomeCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveStorageSdkPathCommand))]
    [NotifyCanExecuteChangedFor(nameof(SavePathSettingsCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveLegacyVersionFileCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveRegistryAndDiagnosticsCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveCoreConfigCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveGithubBaseUrlCommand))]
    [NotifyCanExecuteChangedFor(nameof(ResetRegistryAddressCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveProxyCommand))]
    [NotifyCanExecuteChangedFor(nameof(ClearProxyCommand))]
    [NotifyCanExecuteChangedFor(nameof(SyncProxyFromScoopCommand))]
    [NotifyCanExecuteChangedFor(nameof(SyncProxyFromWinRackCommand))]
    [NotifyCanExecuteChangedFor(nameof(WriteVfoxProfileCommand))]
    [NotifyCanExecuteChangedFor(nameof(RemoveVfoxProfileCommand))]
    public partial bool IsSaving { get; set; }

    /// <summary>
    /// Gets the latest error banner message, if any.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasErrorBanner))]
    public partial string? ErrorBanner { get; set; }

    /// <summary>
    /// Gets the latest status completion message, if any.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatusMessage))]
    public partial string? StatusMessage { get; set; }

    /// <summary>
    /// Gets or sets the configured <c>customVfoxHome</c> override from <c>settings.json</c>.
    /// </summary>
    [ObservableProperty]
    public partial string? CustomVfoxHome { get; set; }

    /// <summary>
    /// Gets the resolved <c>vfox</c> home path for display.
    /// </summary>
    [ObservableProperty]
    public partial string ResolvedVfoxHomeDisplay { get; set; }

    /// <summary>
    /// Gets the resolved user <c>config.yaml</c> path for display.
    /// </summary>
    [ObservableProperty]
    public partial string ConfigFilePathDisplay { get; set; }

    /// <summary>
    /// Gets a value indicating whether <c>config.yaml</c> currently exists on disk.
    /// </summary>
    [ObservableProperty]
    public partial bool ConfigFileExists { get; set; }

    /// <summary>
    /// Gets or sets <c>storage.sdkPath</c>.
    /// </summary>
    [ObservableProperty]
    public partial string StorageSdkPath { get; set; }

    /// <summary>
    /// Gets the resolved active <c>vfox</c> SDK installation directory (either configured <c>storage.sdkPath</c>
    /// or the default <c>&lt;vfoxHome&gt;\sdks</c> folder).
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CopyEffectiveStorageSdkPathCommand))]
    [NotifyCanExecuteChangedFor(nameof(OpenEffectiveStorageSdkPathCommand))]
    public partial string EffectiveStorageSdkPath { get; set; }

    /// <summary>
    /// Gets a value indicating whether <see cref="EffectiveStorageSdkPath"/> currently exists on disk.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenEffectiveStorageSdkPathCommand))]
    public partial bool HasEffectiveStorageSdkFolder { get; set; }

    /// <summary>
    /// Gets or sets <c>path.mode</c>.
    /// </summary>
    [ObservableProperty]
    public partial VfoxPathMode PathMode { get; set; }

    /// <summary>
    /// Gets or sets the comma-delimited <c>path.preserve</c> entries.
    /// </summary>
    [ObservableProperty]
    public partial string PathPreserveText { get; set; }

    /// <summary>
    /// Gets or sets <c>legacyVersionFile.enable</c>.
    /// </summary>
    [ObservableProperty]
    public partial bool LegacyVersionFileEnable { get; set; }

    /// <summary>
    /// Gets or sets <c>legacyVersionFile.strategy</c>.
    /// </summary>
    [ObservableProperty]
    public partial VfoxLegacyVersionStrategy LegacyVersionFileStrategy { get; set; }

    /// <summary>
    /// Gets or sets <c>registry.address</c>.
    /// </summary>
    [ObservableProperty]
    public partial string RegistryAddress { get; set; }

    /// <summary>
    /// Gets or sets comma-delimited <c>diagnostics.ignore</c> diagnostic codes.
    /// </summary>
    [ObservableProperty]
    public partial string DiagnosticsIgnoreText { get; set; }

    /// <summary>
    /// Gets or sets <c>cache.availableHookDuration</c> (for example <c>24h</c>, <c>0</c>, or <c>-1</c>).
    /// </summary>
    [ObservableProperty]
    public partial string CacheAvailableHookDuration { get; set; }

    /// <summary>
    /// Gets or sets <c>gitignore.enable</c> controlling automatic <c>.vfox.toml</c> gitignore handling.
    /// </summary>
    [ObservableProperty]
    public partial bool GitignoreEnable { get; set; }

    /// <summary>
    /// Gets or sets <c>diagnostics.onUse</c> controlling lightweight shadowing checks during <c>vfox use</c>.
    /// </summary>
    [ObservableProperty]
    public partial bool DiagnosticsOnUse { get; set; }

    /// <summary>
    /// Gets or sets optional <c>github.baseUrl</c> HTTPS download mirror override (empty clears override).
    /// </summary>
    [ObservableProperty]
    public partial string GithubBaseUrl { get; set; }

    /// <summary>
    /// Gets or sets whether <c>proxy.enable</c> is turned on.
    /// </summary>
    [ObservableProperty]
    public partial bool ProxyEnable { get; set; }

    /// <summary>
    /// Gets or sets the transient proxy input box (never pre-populated with stored credentials).
    /// </summary>
    [ObservableProperty]
    public partial string ProxyUrlInput { get; set; }

    /// <summary>
    /// Gets the redacted display summary of the currently saved proxy endpoint.
    /// </summary>
    [ObservableProperty]
    public partial string CurrentProxyDisplay { get; set; }

    /// <summary>
    /// Gets the read-only localized summary of the unified Scoop + <c>vfox</c> proxy state.
    /// </summary>
    [ObservableProperty]
    public partial string UnifiedProxyStatusSummary { get; set; }

    /// <summary>
    /// Gets the read-only secret-redacted endpoint shown on the unified proxy summary card.
    /// </summary>
    [ObservableProperty]
    public partial string? UnifiedProxyEndpointDisplay { get; set; }

    /// <summary>
    /// Gets a value indicating whether unified proxy is currently enabled for Scoop or <c>vfox</c>.
    /// </summary>
    [ObservableProperty]
    public partial bool IsUnifiedProxyEnabled { get; set; }

    /// <summary>
    /// Gets a value indicating whether Scoop and <c>vfox</c> proxy configurations are aligned.
    /// </summary>
    [ObservableProperty]
    public partial bool IsUnifiedProxyAligned { get; set; }

    /// <summary>
    /// Gets a value indicating whether <c>vfox</c>'s proxy currently matches WinRack's unified proxy preference.
    /// </summary>
    [ObservableProperty]
    public partial bool IsVfoxProxySyncedWithWinRack { get; set; }

    /// <summary>
    /// Gets a value indicating whether syncing <c>vfox</c> proxy from WinRack is currently actionable.
    /// </summary>
    public bool CanSyncProxyFromWinRack => _unifiedProxyService is not null && !IsSaving;

    /// <summary>
    /// Gets a value indicating whether <see cref="ErrorBanner"/> is populated.
    /// </summary>
    public bool HasErrorBanner => !string.IsNullOrWhiteSpace(ErrorBanner);

    /// <summary>
    /// Gets a value indicating whether <see cref="StatusMessage"/> is populated.
    /// </summary>
    public bool HasStatusMessage => !string.IsNullOrWhiteSpace(StatusMessage);

    /// <summary>
    /// Gets or sets the selected target shell tab in the <c>vfox</c> Shell integration card.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPowerShellTabSelected))]
    [NotifyPropertyChangedFor(nameof(CanWriteVfoxProfile))]
    [NotifyPropertyChangedFor(nameof(CanRemoveVfoxProfile))]
    [NotifyCanExecuteChangedFor(nameof(WriteVfoxProfileCommand))]
    [NotifyCanExecuteChangedFor(nameof(RemoveVfoxProfileCommand))]
    public partial ShellHookKind SelectedShellTab { get; set; }

    /// <summary>
    /// Gets a value indicating whether a valid local PowerShell <c>$PROFILE</c> path was resolved.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanWriteVfoxProfile))]
    [NotifyPropertyChangedFor(nameof(CanRemoveVfoxProfile))]
    [NotifyCanExecuteChangedFor(nameof(WriteVfoxProfileCommand))]
    [NotifyCanExecuteChangedFor(nameof(RemoveVfoxProfileCommand))]
    public partial bool ProfilePathResolved { get; set; }

    /// <summary>
    /// Gets the resolved PowerShell <c>$PROFILE</c> file path for display.
    /// </summary>
    [ObservableProperty]
    public partial string ProfilePathDisplay { get; set; }

    /// <summary>
    /// Gets a value indicating whether WinRack's fenced <c>$PROFILE</c> block currently includes <c>vfox activate pwsh</c>.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRemoveVfoxProfile))]
    [NotifyCanExecuteChangedFor(nameof(RemoveVfoxProfileCommand))]
    public partial bool HasVfoxManagedHook { get; set; }

    /// <summary>
    /// Gets the inspected PowerShell script execution policy status.
    /// </summary>
    [ObservableProperty]
    public partial PowerShellExecutionPolicyStatus ExecutionPolicyStatus { get; set; }

    /// <summary>
    /// Gets the localized status badge indicating whether <c>vfox</c> activation is written in <c>$PROFILE</c>.
    /// </summary>
    [ObservableProperty]
    public partial string VfoxProfileBadgeText { get; set; }

    /// <summary>
    /// Gets the localized badge summarizing PowerShell execution policy readiness.
    /// </summary>
    [ObservableProperty]
    public partial string ExecutionPolicyBadgeText { get; set; }

    /// <summary>
    /// Gets the live <c>vfox</c> activation snippet preview for the selected shell tab.
    /// </summary>
    [ObservableProperty]
    public partial string ActiveShellSnippetPreview { get; set; }

    /// <summary>
    /// Gets localized notes describing safe writing or read-only guidance for the selected shell tab.
    /// </summary>
    [ObservableProperty]
    public partial string ActiveShellNotes { get; set; }

    /// <summary>
    /// Gets a value indicating whether the PowerShell <c>$PROFILE</c> tab is selected.
    /// </summary>
    public bool IsPowerShellTabSelected => SelectedShellTab == ShellHookKind.PowerShell;

    /// <summary>
    /// Gets a value indicating whether writing the <c>vfox</c> hook to PowerShell <c>$PROFILE</c> is currently actionable.
    /// </summary>
    public bool CanWriteVfoxProfile
        => _profileWriter is not null && IsPowerShellTabSelected && ProfilePathResolved && !IsSaving;

    /// <summary>
    /// Gets a value indicating whether removing the <c>vfox</c> hook from PowerShell <c>$PROFILE</c> is currently actionable.
    /// </summary>
    public bool CanRemoveVfoxProfile
        => _profileWriter is not null && IsPowerShellTabSelected && ProfilePathResolved && HasVfoxManagedHook && !IsSaving;

    /// <summary>
    /// Gets the strictly read-only shell hook activation entries.
    /// </summary>
    public ObservableCollection<ShellHookSnippet> ShellHooks { get; } = [];

    partial void OnSelectedShellTabChanged(ShellHookKind value)
    {
        if (!_isInitializing)
        {
            RefreshShellSnippetPreview();
        }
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
            var settingsResult = await _settingsStore.LoadAsync(loadCts.Token).ConfigureAwait(false);
            var settings = settingsResult.TryGetSuccess(out var loadedSettings)
                ? loadedSettings.Settings
                : null;
            var pathResult = _vfoxPathResolver.ResolvePaths(settings);
            var configResult = await _vfoxConfigStore.LoadAsync(loadCts.Token).ConfigureAwait(false);
            var proxyStateResult = _unifiedProxyService is not null
                ? await _unifiedProxyService.ReadStateAsync(loadCts.Token).ConfigureAwait(false)
                : (WinRackResult<UnifiedProxySnapshot>?)null;
            var profileStatusResult = _profileWriter is not null
                ? await _profileWriter.InspectAsync(loadCts.Token).ConfigureAwait(false)
                : (WinRackResult<ManagedProfileStatus>?)null;
            var culture = _errorCodeLocalizer.Localization.CurrentLanguage.ResolveCulture();
            var snippets = _shellHookSnippetProvider.GetSnippets(culture);

            await _uiDispatcher.EnqueueAsync(() =>
            {
                if (_disposed || version != Volatile.Read(ref _loadVersion))
                {
                    return;
                }

                CustomVfoxHome = settings?.CustomVfoxHome;
                VfoxTaskExecutionHelper.ReplaceCollection(ShellHooks, snippets);

                var previousHome = _resolvedVfoxHome;
                if (pathResult.TryGetSuccess(out var env))
                {
                    _resolvedVfoxHome = string.IsNullOrWhiteSpace(env.VfoxHome) ? null : env.VfoxHome.Trim();
                    ResolvedVfoxHomeDisplay = env.VfoxHome ?? _errorCodeLocalizer.Localization.GetStringOrFallback("Sdks_Home_Unset", "Not configured");
                    ConfigFilePathDisplay = env.ConfigFilePath ?? string.Empty;
                }
                else if (pathResult.TryGetFailure(out var pathFailure))
                {
                    _resolvedVfoxHome = null;
                    ErrorBanner = _errorCodeLocalizer.FormatFailure(pathFailure);
                }

                if (!string.Equals(previousHome, _resolvedVfoxHome, StringComparison.OrdinalIgnoreCase))
                {
                    _loadedStorageSdkPath = null;
                }

                if (configResult.TryGetSuccess(out var doc))
                {
                    HasLoadedConfig = true;
                    ApplyDocument(doc, SettingsSection.All);
                }
                else if (configResult.TryGetFailure(out var configFailure))
                {
                    HasLoadedConfig = false;
                    _loadedStorageSdkPath = null;
                    EffectiveStorageSdkPath = string.Empty;
                    HasEffectiveStorageSdkFolder = false;
                    ErrorBanner = _errorCodeLocalizer.FormatFailure(configFailure);
                }

                if (proxyStateResult is { } prxOutcome && prxOutcome.TryGetSuccess(out var prxSnapshot))
                {
                    ApplyUnifiedProxySummary(prxSnapshot);
                }

                if (profileStatusResult is { } profOutcome)
                {
                    if (profOutcome.TryGetSuccess(out var profStatus))
                    {
                        ApplyProfileStatus(profStatus);
                    }
                    else if (profOutcome.TryGetFailure(out var profFailure))
                    {
                        ResetProfileStatusOnFailure(profFailure);
                    }
                }

                RefreshShellSnippetPreview();
            }).ConfigureAwait(false);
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

    private bool CanEditHome() => !IsSaving;

    private bool CanEditConfig() => HasLoadedConfig && !IsSaving;

    [RelayCommand(CanExecute = nameof(CanEditHome))]
    private async Task BrowseCustomVfoxHomeAsync(CancellationToken cancellationToken = default)
    {
        var picked = await _filePickerService.PickFolderAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(picked) || _disposed)
        {
            return;
        }

        if (!LocalPathGuard.TryNormalizeLocalPath(picked, out var normalizedHome))
        {
            await _uiDispatcher.EnqueueAsync(() =>
            {
                if (!_disposed)
                {
                    ErrorBanner = _errorCodeLocalizer.Localization.GetStringOrFallback(
                        "Sdks_Settings_CustomHomeInvalid",
                        "Custom vfox home must be a valid local drive-rooted directory.");
                }
            }).ConfigureAwait(false);
            return;
        }

        await SaveCustomVfoxHomeAsync(
            normalizedHome,
            "Sdks_Settings_CustomHomeSaved",
            "Saved custom vfox home location.",
            cancellationToken).ConfigureAwait(false);
    }

    [RelayCommand(CanExecute = nameof(CanEditHome))]
    private Task ClearCustomVfoxHomeAsync(CancellationToken cancellationToken = default)
        => SaveCustomVfoxHomeAsync(
            null,
            "Sdks_Settings_CustomHomeCleared",
            "Cleared custom vfox home override.",
            cancellationToken);

    private bool CanCopyEffectiveStorageSdkPath() => !string.IsNullOrWhiteSpace(EffectiveStorageSdkPath);

    [RelayCommand(CanExecute = nameof(CanCopyEffectiveStorageSdkPath))]
    private void CopyEffectiveStorageSdkPath()
    {
        if (string.IsNullOrWhiteSpace(EffectiveStorageSdkPath))
        {
            return;
        }

        _clipboardService.SetText(EffectiveStorageSdkPath);
        StatusMessage = _errorCodeLocalizer.Localization.FormatOrFallback(
            "Sdks_Settings_SdkPathCopied",
            $"Copied SDK directory path: {EffectiveStorageSdkPath}",
            EffectiveStorageSdkPath);
    }

    private bool CanOpenEffectiveStorageSdkPath()
        => _shellLauncher is not null && HasEffectiveStorageSdkFolder && !string.IsNullOrWhiteSpace(EffectiveStorageSdkPath);

    [RelayCommand(CanExecute = nameof(CanOpenEffectiveStorageSdkPath))]
    private void OpenEffectiveStorageSdkPath()
    {
        if (!string.IsNullOrWhiteSpace(EffectiveStorageSdkPath))
        {
            _shellLauncher?.RevealInExplorer(EffectiveStorageSdkPath);
        }
    }

    [RelayCommand]
    private async Task BrowseStorageSdkPathAsync(CancellationToken cancellationToken = default)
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
                StorageSdkPath = picked;
                ErrorBanner = null;
            }
        }).ConfigureAwait(false);
    }

    [RelayCommand(CanExecute = nameof(CanEditConfig))]
    private async Task SaveStorageSdkPathAsync(CancellationToken cancellationToken = default)
    {
        var trimmedTarget = StorageSdkPath?.Trim() ?? string.Empty;
        var hasChangedPath = !string.IsNullOrWhiteSpace(trimmedTarget) &&
                             !string.Equals(trimmedTarget, _loadedStorageSdkPath, StringComparison.OrdinalIgnoreCase);

        if (hasChangedPath && _vfoxService is not null && _dialogService is not null)
        {
            if (!LocalPathGuard.TryNormalizeLocalPath(trimmedTarget, out var normalizedTarget))
            {
                await _uiDispatcher.EnqueueAsync(() =>
                {
                    if (!_disposed)
                    {
                        ErrorBanner = _errorCodeLocalizer.Localization.GetStringOrFallback(
                            "Sdks_Settings_StoragePathInvalid",
                            "SDK storage path must be a valid local drive-rooted directory.");
                    }
                }).ConfigureAwait(false);
                return;
            }

            var sdksCount = 0;
            var sdksResult = await _vfoxService.ListInstalledSdksAsync(cancellationToken).ConfigureAwait(false);
            if (sdksResult.TryGetSuccess(out var sdks))
            {
                sdksCount = sdks.Count;
            }

            var currentSdkDir = !string.IsNullOrWhiteSpace(_loadedStorageSdkPath)
                ? _loadedStorageSdkPath
                : EffectiveStorageSdkPath;
            var migrateVm = new VfoxMigrateDialogViewModel(
                currentSdkDir,
                normalizedTarget,
                sdksCount);
            var decision = await _dialogService
                .ShowCustomDialogAsync<VfoxStorageChangeDecision>(migrateVm, cancellationToken)
                .ConfigureAwait(false);

            if (decision == VfoxStorageChangeDecision.Cancel || _disposed)
            {
                return;
            }

            if (decision == VfoxStorageChangeDecision.MigrateWithVfox)
            {
                await ExecuteMigrateStorageAsync(normalizedTarget, cancellationToken).ConfigureAwait(false);
                return;
            }

            trimmedTarget = normalizedTarget;
        }

        await SaveMutationBatchAsync(
            [
                new ConfigMutationStep(
                    ct => _vfoxConfigStore.SetValueAsync("storage.sdkPath", trimmedTarget, ct),
                    Validate: () => ValidateScalarStep("storage.sdkPath", trimmedTarget),
                    ApplyCommitted: doc =>
                    {
                        _loadedStorageSdkPath = string.IsNullOrWhiteSpace(doc.StorageSdkPath) ? null : doc.StorageSdkPath.Trim();
                        StorageSdkPath = doc.StorageSdkPath ?? string.Empty;
                        RefreshEffectiveStorageSdkPath();
                    }),
            ],
            SettingsSection.Storage,
            "Sdks_Settings_StorageSaved",
            "Saved storage.sdkPath configuration.",
            cancellationToken).ConfigureAwait(false);
    }

    private async Task ExecuteMigrateStorageAsync(string normalizedTarget, CancellationToken cancellationToken)
    {
        if (_vfoxService is null || _disposed)
        {
            return;
        }

        await _uiDispatcher.EnqueueAsync(() =>
        {
            IsSaving = true;
            ErrorBanner = null;
            StatusMessage = null;
        }).ConfigureAwait(false);

        try
        {
            var title = _errorCodeLocalizer.Localization.FormatOrFallback(
                "Sdks_Task_MigrateStorage",
                $"Migrate vfox SDK storage to {normalizedTarget}",
                normalizedTarget);

            var outcome = await VfoxTaskExecutionHelper.RunDrawerCommandAsync(
                _taskDrawer,
                title,
                (onLine, ct) => _vfoxService.MigrateStorageAsync(normalizedTarget, onLine, ct),
                () => _disposed,
                msg => ErrorBanner = msg,
                _uiDispatcher,
                _errorCodeLocalizer,
                cancellationToken,
                $"vfox migrate \"{normalizedTarget}\"").ConfigureAwait(false);

            if (!outcome.Succeeded || _disposed)
            {
                return;
            }

            await LoadAsync(cancellationToken).ConfigureAwait(false);
            await _uiDispatcher.EnqueueAsync(() =>
            {
                if (!_disposed)
                {
                    StatusMessage = _errorCodeLocalizer.Localization.FormatOrFallback(
                        "Sdks_Settings_StorageMigrated",
                        $"Migrated vfox SDK storage to '{normalizedTarget}'.",
                        normalizedTarget);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() =>
            {
                if (!_disposed)
                {
                    IsSaving = false;
                }
            }).ConfigureAwait(false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanEditConfig))]
    private Task SavePathSettingsAsync(CancellationToken cancellationToken = default)
    {
        var steps = new List<ConfigMutationStep>(2);
        AppendPathSteps(steps);

        return SaveMutationBatchAsync(
            steps,
            SettingsSection.Path,
            "Sdks_Settings_PathSaved",
            "Saved PATH strategy settings.",
            cancellationToken);
    }

    [RelayCommand(CanExecute = nameof(CanEditConfig))]
    private Task SaveLegacyVersionFileAsync(CancellationToken cancellationToken = default)
    {
        var steps = new List<ConfigMutationStep>(2);
        AppendLegacyVersionFileSteps(steps);

        return SaveMutationBatchAsync(
            steps,
            SettingsSection.Legacy,
            "Sdks_Settings_LegacySaved",
            "Saved legacy version file settings.",
            cancellationToken);
    }

    [RelayCommand(CanExecute = nameof(CanEditConfig))]
    private Task SaveRegistryAndDiagnosticsAsync(CancellationToken cancellationToken = default)
    {
        var steps = new List<ConfigMutationStep>(6);
        AppendRegistryAndDiagnosticsSteps(steps, includeGithubBaseUrl: true);

        return SaveMutationBatchAsync(
            steps,
            SettingsSection.RegistryAndDiagnostics,
            "Sdks_Settings_RegistryAndDiagnosticsSaved",
            "Saved registry mirror and diagnostics ignore rules.",
            cancellationToken);
    }

    [RelayCommand(CanExecute = nameof(CanEditConfig))]
    private Task SaveCoreConfigAsync(CancellationToken cancellationToken = default)
    {
        var steps = new List<ConfigMutationStep>(10);
        AppendPathSteps(steps);
        AppendLegacyVersionFileSteps(steps);
        AppendRegistryAndDiagnosticsSteps(steps, includeGithubBaseUrl: false);

        return SaveMutationBatchAsync(
            steps,
            SettingsSection.CoreConfig,
            "Sdks_Settings_CoreConfigSaved",
            "Saved vfox configuration and recorded a rollback snapshot.",
            cancellationToken);
    }

    /// <summary>
    /// Validates and applies a custom <c>cache.availableHookDuration</c> value entered in the editable selector,
    /// using <see cref="VfoxConfigStore.ValidateConfigValue"/> so invalid durations surface immediately.
    /// </summary>
    /// <param name="rawInput">Raw text entered by the user (for example <c>30m</c> or <c>24h</c>).</param>
    /// <returns><see langword="true"/> when the value passed validation; otherwise <see langword="false"/>.</returns>
    public bool ApplyCustomCacheDurationInput(string? rawInput)
    {
        var trimmed = rawInput?.Trim() ?? string.Empty;
        CacheAvailableHookDuration = trimmed;

        if (string.IsNullOrEmpty(trimmed))
        {
            ErrorBanner = null;
            return true;
        }

        var validation = VfoxConfigStore.ValidateConfigValue("cache.availableHookDuration", trimmed);
        if (validation.TryGetSuccess(out var normalized))
        {
            CacheAvailableHookDuration = normalized;
            ErrorBanner = null;
            return true;
        }

        validation.TryGetFailure(out var failure);
        StatusMessage = null;
        ErrorBanner = _errorCodeLocalizer.FormatFailure(failure);
        return false;
    }

    /// <summary>
    /// Re-evaluates whether the effective SDK storage directory currently exists on disk and notifies
    /// <see cref="OpenEffectiveStorageSdkPathCommand"/>.
    /// </summary>
    public void RefreshEffectiveStorageSdkFolderAvailability()
    {
        HasEffectiveStorageSdkFolder = LocalPathGuard.TryNormalizeLocalPath(EffectiveStorageSdkPath, out var safeSdkDir) &&
            Directory.Exists(safeSdkDir);
        OpenEffectiveStorageSdkPathCommand.NotifyCanExecuteChanged();
    }

    private void AppendPathSteps(List<ConfigMutationStep> steps)
    {
        var modeToken = PathMode switch
        {
            VfoxPathMode.Legacy => "legacy",
            VfoxPathMode.Aggressive => "aggressive",
            _ => "baseline",
        };
        var preserveItems = ParseTokenList(PathPreserveText);

        steps.Add(new ConfigMutationStep(
            ct => _vfoxConfigStore.SetValueAsync("path.mode", modeToken, ct),
            Validate: () => ValidateScalarStep("path.mode", modeToken),
            ApplyCommitted: doc => PathMode = doc.PathMode));
        steps.Add(new ConfigMutationStep(
            ct => _vfoxConfigStore.SetStringListAsync("path.preserve", preserveItems, ct),
            Validate: () => ValidateListStep("path.preserve", preserveItems),
            ApplyCommitted: doc => PathPreserveText = string.Join(", ", doc.PathPreserve)));
    }

    private void AppendLegacyVersionFileSteps(List<ConfigMutationStep> steps)
    {
        var enableToken = LegacyVersionFileEnable ? "true" : "false";
        var strategyToken = LegacyVersionFileStrategy switch
        {
            VfoxLegacyVersionStrategy.LatestAvailable => "latest_available",
            VfoxLegacyVersionStrategy.Specified => "specified",
            _ => "latest_installed",
        };

        steps.Add(new ConfigMutationStep(
            ct => _vfoxConfigStore.SetValueAsync("legacyVersionFile.enable", enableToken, ct),
            Validate: () => ValidateScalarStep("legacyVersionFile.enable", enableToken),
            ApplyCommitted: doc => LegacyVersionFileEnable = doc.LegacyVersionFileEnable));
        steps.Add(new ConfigMutationStep(
            ct => _vfoxConfigStore.SetValueAsync("legacyVersionFile.strategy", strategyToken, ct),
            Validate: () => ValidateScalarStep("legacyVersionFile.strategy", strategyToken),
            ApplyCommitted: doc => LegacyVersionFileStrategy = doc.LegacyVersionFileStrategy));
    }

    private void AppendRegistryAndDiagnosticsSteps(List<ConfigMutationStep> steps, bool includeGithubBaseUrl)
    {
        if (!string.IsNullOrWhiteSpace(RegistryAddress))
        {
            var mirror = RegistryAddress.Trim();
            steps.Add(new ConfigMutationStep(
                ct => _vfoxConfigStore.SetValueAsync("registry.address", mirror, ct),
                Validate: () => ValidateScalarStep("registry.address", mirror),
                ApplyCommitted: doc => RegistryAddress = doc.RegistryAddress ?? string.Empty));
        }

        if (!string.IsNullOrWhiteSpace(CacheAvailableHookDuration))
        {
            var duration = CacheAvailableHookDuration.Trim();
            steps.Add(new ConfigMutationStep(
                ct => _vfoxConfigStore.SetValueAsync("cache.availableHookDuration", duration, ct),
                Validate: () => ValidateScalarStep("cache.availableHookDuration", duration),
                ApplyCommitted: doc => CacheAvailableHookDuration = doc.CacheAvailableHookDuration ?? string.Empty));
        }

        var gitignoreToken = GitignoreEnable ? "true" : "false";
        steps.Add(new ConfigMutationStep(
            ct => _vfoxConfigStore.SetValueAsync("gitignore.enable", gitignoreToken, ct),
            Validate: () => ValidateScalarStep("gitignore.enable", gitignoreToken),
            ApplyCommitted: doc => GitignoreEnable = doc.GitignoreEnable));

        var onUseToken = DiagnosticsOnUse ? "true" : "false";
        steps.Add(new ConfigMutationStep(
            ct => _vfoxConfigStore.SetValueAsync("diagnostics.onUse", onUseToken, ct),
            Validate: () => ValidateScalarStep("diagnostics.onUse", onUseToken),
            ApplyCommitted: doc => DiagnosticsOnUse = doc.DiagnosticsOnUse));

        if (includeGithubBaseUrl)
        {
            var githubUrl = GithubBaseUrl?.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(githubUrl) || !string.IsNullOrEmpty(_loadedGithubBaseUrl))
            {
                steps.Add(new ConfigMutationStep(
                    ct => _vfoxConfigStore.SetValueAsync("github.baseUrl", githubUrl, ct),
                    Validate: () => ValidateScalarStep("github.baseUrl", githubUrl),
                    ApplyCommitted: doc =>
                    {
                        _loadedGithubBaseUrl = string.IsNullOrWhiteSpace(doc.GithubBaseUrl) ? null : doc.GithubBaseUrl.Trim();
                        GithubBaseUrl = doc.GithubBaseUrl ?? string.Empty;
                    }));
            }
        }

        var ignoreItems = ParseTokenList(DiagnosticsIgnoreText);
        steps.Add(new ConfigMutationStep(
            ct => _vfoxConfigStore.SetStringListAsync("diagnostics.ignore", ignoreItems, ct),
            Validate: () => ValidateListStep("diagnostics.ignore", ignoreItems),
            ApplyCommitted: doc => DiagnosticsIgnoreText = string.Join(", ", doc.DiagnosticsIgnore)));
    }

    private static WinRackResult ValidateScalarStep(string key, string? value)
    {
        var result = VfoxConfigStore.ValidateConfigValue(key, value);
        if (result.IsSuccess)
        {
            return WinRackResult.Ok();
        }

        result.TryGetFailure(out var failure);
        return WinRackResult.Fail(failure.Code, failure.Detail, failure.Parameters);
    }

    private static WinRackResult ValidateListStep(string key, IReadOnlyList<string> items)
    {
        var result = VfoxConfigStore.ValidateStringList(key, items);
        if (result.IsSuccess)
        {
            return WinRackResult.Ok();
        }

        result.TryGetFailure(out var failure);
        return WinRackResult.Fail(failure.Code, failure.Detail, failure.Parameters);
    }

    [RelayCommand(CanExecute = nameof(CanEditConfig))]
    private Task SaveGithubBaseUrlAsync(CancellationToken cancellationToken = default)
    {
        var githubUrl = GithubBaseUrl?.Trim() ?? string.Empty;
        var successKey = string.IsNullOrEmpty(githubUrl)
            ? "Sdks_Settings_GithubMirrorCleared"
            : "Sdks_Settings_GithubMirrorSaved";
        var successFallback = string.IsNullOrEmpty(githubUrl)
            ? "Cleared custom GitHub mirror override (restored official GitHub)."
            : "Saved custom GitHub download mirror (github.baseUrl).";

        return SaveMutationBatchAsync(
            [
                new ConfigMutationStep(
                    ct => _vfoxConfigStore.SetValueAsync("github.baseUrl", githubUrl, ct),
                    Validate: () => ValidateScalarStep("github.baseUrl", githubUrl),
                    ApplyCommitted: doc =>
                    {
                        _loadedGithubBaseUrl = string.IsNullOrWhiteSpace(doc.GithubBaseUrl) ? null : doc.GithubBaseUrl.Trim();
                        GithubBaseUrl = doc.GithubBaseUrl ?? string.Empty;
                    }),
            ],
            SettingsSection.GithubMirror,
            successKey,
            successFallback,
            cancellationToken);
    }

    [RelayCommand(CanExecute = nameof(CanEditConfig))]
    private Task ResetRegistryAddressAsync(CancellationToken cancellationToken = default)
        => SaveMutationBatchAsync(
            [
                new ConfigMutationStep(
                    ct => _vfoxConfigStore.ResetRegistryAddressAsync(ct),
                    ApplyCommitted: doc => RegistryAddress = doc.RegistryAddress ?? string.Empty),
            ],
            SettingsSection.RegistryAndDiagnostics,
            "Sdks_Settings_RegistryReset",
            "Reset registry mirror override to vfox default.",
            cancellationToken);

    [RelayCommand(CanExecute = nameof(CanEditConfig))]
    private async Task SaveProxyAsync(CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(ProxyUrlInput))
        {
            await ExecuteProxySyncAsync(
                ProxyEnable,
                ProxyUrlInput.Trim(),
                "Sdks_Settings_ProxySaved",
                "Saved vfox proxy configuration without exposing credentials in CLI arguments.",
                cancellationToken).ConfigureAwait(false);
            return;
        }

        if (ProxyEnable && !_hasSavedProxyUrl)
        {
            await _uiDispatcher.EnqueueAsync(() =>
            {
                if (!_disposed)
                {
                    ErrorBanner = _errorCodeLocalizer.Localization.GetStringOrFallback(
                        "Sdks_Settings_ProxyUrlRequired",
                        "Enter a proxy URL before enabling vfox proxy.");
                }
            }).ConfigureAwait(false);
            return;
        }

        await SaveMutationBatchAsync(
            [
                new ConfigMutationStep(
                    ct => _vfoxConfigStore.SetProxyEnabledAsync(ProxyEnable, ct),
                    ApplyCommitted: doc => ApplyDocument(doc, SettingsSection.Proxy)),
            ],
            SettingsSection.Proxy,
            "Sdks_Settings_ProxySaved",
            "Saved vfox proxy configuration without exposing credentials in CLI arguments.",
            cancellationToken).ConfigureAwait(false);
    }

    [RelayCommand(CanExecute = nameof(CanEditConfig))]
    private Task ClearProxyAsync(CancellationToken cancellationToken = default)
        => ExecuteProxySyncAsync(
            enable: false,
            proxyUrl: null,
            "Sdks_Settings_ProxyCleared",
            "Cleared vfox proxy configuration.",
            cancellationToken);

    [RelayCommand(CanExecute = nameof(CanEditConfig))]
    private async Task SyncProxyFromScoopAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }

        await _uiDispatcher.EnqueueAsync(() =>
        {
            IsSaving = true;
            ErrorBanner = null;
            StatusMessage = null;
        }).ConfigureAwait(false);

        try
        {
            var scoopResult = await Task.Run(() => _scoopConfigStore.ReadConfig(), cancellationToken).ConfigureAwait(false);
            if (!scoopResult.TryGetSuccess(out var scoopConfig))
            {
                scoopResult.TryGetFailure(out var scoopFailure);
                await _uiDispatcher.EnqueueAsync(() =>
                {
                    if (!_disposed)
                    {
                        ErrorBanner = _errorCodeLocalizer.FormatFailure(scoopFailure);
                    }
                }).ConfigureAwait(false);
                return;
            }

            var rawScoopProxy = scoopConfig.Proxy?.Trim();
            if (string.IsNullOrWhiteSpace(rawScoopProxy) ||
                rawScoopProxy.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                await _uiDispatcher.EnqueueAsync(() =>
                {
                    if (!_disposed)
                    {
                        ErrorBanner = _errorCodeLocalizer.Localization.GetStringOrFallback(
                            "Sdks_Settings_ScoopProxyNotConfigured",
                            "No explicit proxy is configured in Scoop config.json.");
                    }
                }).ConfigureAwait(false);
                return;
            }

            var isSentinel = rawScoopProxy.Equals("default", StringComparison.OrdinalIgnoreCase) ||
                             rawScoopProxy.Equals("currentuser", StringComparison.OrdinalIgnoreCase);
            var normalizedProxy = !isSentinel && !rawScoopProxy.Contains("://", StringComparison.Ordinal)
                ? $"{Uri.UriSchemeHttp}://{rawScoopProxy}"
                : rawScoopProxy;

            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var writeScope = _taskDrawer.TrackWriteOperation(writeCts);

            var syncResult = await _vfoxConfigStore.SyncProxyAsync(true, normalizedProxy, writeCts.Token)
                .ConfigureAwait(false);

            await _uiDispatcher.EnqueueAsync(() =>
            {
                if (_disposed)
                {
                    return;
                }

                if (!syncResult.TryGetSuccess(out var mutation))
                {
                    syncResult.TryGetFailure(out var syncFailure);
                    ErrorBanner = _errorCodeLocalizer.FormatFailure(syncFailure);
                    return;
                }

                ProxyUrlInput = string.Empty;
                ApplyMutationResult(
                    mutation,
                    [],
                    SettingsSection.Proxy,
                    "Sdks_Settings_ProxySyncedFromScoop",
                    "Synced Scoop proxy into vfox config.yaml securely.");
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation triggered cleanly on close or user cancel.
        }
        finally
        {
            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() =>
            {
                if (!_disposed)
                {
                    IsSaving = false;
                }
            }).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private void OpenUnifiedProxySettings()
        => _navigationService?.NavigateTo(AppPageKey.Settings, new SettingsNavigationRequest("proxy"));

    [RelayCommand]
    private void OpenTerminalTools()
        => _navigationService?.NavigateTo(AppPageKey.Terminal, new TerminalNavigationRequest("profile"));

    [RelayCommand(CanExecute = nameof(CanSyncProxyFromWinRack))]
    private async Task SyncProxyFromWinRackAsync(CancellationToken cancellationToken = default)
    {
        if (_unifiedProxyService is null || _disposed)
        {
            return;
        }

        await _uiDispatcher.EnqueueAsync(() =>
        {
            IsSaving = true;
            ErrorBanner = null;
            StatusMessage = null;
        }).ConfigureAwait(false);

        try
        {
            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var writeScope = _taskDrawer.TrackWriteOperation(writeCts);

            var syncResult = await _unifiedProxyService
                .SyncVfoxFromWinRackAsync(writeCts.Token)
                .ConfigureAwait(false);

            await _uiDispatcher.EnqueueAsync(() =>
            {
                if (_disposed)
                {
                    return;
                }

                if (!syncResult.TryGetSuccess(out var outcome))
                {
                    syncResult.TryGetFailure(out var failure);
                    ErrorBanner = _errorCodeLocalizer.FormatFailure(failure);
                    return;
                }

                ApplyUnifiedProxySummary(outcome.Snapshot);
                if (outcome.VfoxFailure is { } vfoxFailure)
                {
                    ErrorBanner = _errorCodeLocalizer.FormatFailure(vfoxFailure);
                    return;
                }

                StatusMessage = _errorCodeLocalizer.Localization.GetStringOrFallback(
                    "Sdks_Settings_ProxySyncedFromWinRack",
                    "Synced WinRack unified proxy settings into vfox config.yaml securely.");
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation triggered cleanly on close or user cancel.
        }
        finally
        {
            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() =>
            {
                if (!_disposed)
                {
                    IsSaving = false;
                }
            }).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private void CopyShellSnippet(ShellHookSnippet? snippet)
    {
        if (snippet is null || !snippet.SupportsNativeHook || string.IsNullOrWhiteSpace(snippet.SnippetCommand))
        {
            return;
        }

        _clipboardService.SetText(snippet.SnippetCommand);
        ErrorBanner = null;
        StatusMessage = _errorCodeLocalizer.Localization.FormatOrFallback(
            "Sdks_Settings_ShellSnippetCopied",
            $"Copied {snippet.ShellDisplayName} activation command to clipboard.",
            snippet.ShellDisplayName);
    }

    [RelayCommand]
    private void SelectShellTab(ShellHookKind shellKind)
        => SelectedShellTab = shellKind;

    [RelayCommand]
    private void CopyActiveShellSnippet()
    {
        if (string.IsNullOrWhiteSpace(ActiveShellSnippetPreview))
        {
            return;
        }

        _clipboardService.SetText(ActiveShellSnippetPreview);
        ErrorBanner = null;
        StatusMessage = _errorCodeLocalizer.Localization.GetStringOrFallback(
            "Sdks_Profile_SnippetCopied",
            "Copied vfox shell activation snippet to clipboard.");
    }

    [RelayCommand]
    private void RevealProfileFile()
    {
        if (_shellLauncher is null ||
            !ProfilePathResolved ||
            !LocalPathGuard.TryNormalizeLocalPath(ProfilePathDisplay, out var safeProfilePath))
        {
            return;
        }

        if (File.Exists(safeProfilePath))
        {
            _shellLauncher.RevealInExplorer(safeProfilePath);
            return;
        }

        var parentDir = Path.GetDirectoryName(safeProfilePath);
        if (!string.IsNullOrWhiteSpace(parentDir) && Directory.Exists(parentDir))
        {
            _shellLauncher.RevealInExplorer(parentDir);
        }
    }

    [RelayCommand(CanExecute = nameof(CanWriteVfoxProfile))]
    private async Task WriteVfoxProfileAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || _profileWriter is null || !ProfilePathResolved)
        {
            return;
        }

        var patch = new ProfileSnippetPatch(IncludeVfox: true);
        var mergedSelection = CompositeProfileSnippetGenerator.MergeSelection(_existingManagedSelection, patch);
        var previewBlock = CompositeProfileSnippetGenerator.GenerateManagedBlock(mergedSelection);
        if (string.IsNullOrWhiteSpace(previewBlock))
        {
            return;
        }

        if (_dialogService is not null)
        {
            var confirmVm = new ProfileWriteConfirmDialogViewModel(
                ProfilePathDisplay,
                mergedSelection,
                previewBlock,
                DescribeManagedComponents(mergedSelection),
                _detectedExternalComponents,
                ExecutionPolicyStatus,
                HasVfoxManagedHook || _existingManagedSelection is { IncludePsReadLine: true } or { IncludeStarship: true } or { IncludeZoxide: true });

            var confirmed = await _dialogService.ShowCustomDialogAsync<bool>(confirmVm, cancellationToken)
                .ConfigureAwait(false);
            if (!confirmed || _disposed)
            {
                return;
            }
        }

        VfoxTaskExecutionHelper.CancelOperation(_syncLock, ref _loadCts, ref _loadVersion);

        await _uiDispatcher.EnqueueAsync(() =>
        {
            IsSaving = true;
            ErrorBanner = null;
            StatusMessage = null;
        }).ConfigureAwait(false);

        try
        {
            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var writeScope = _taskDrawer.TrackWriteOperation(writeCts);

            var writeResult = await _profileWriter
                .UpdateManagedComponentsAsync(patch, ensureExecutionPolicy: true, writeCts.Token)
                .ConfigureAwait(false);

            if (!writeResult.TryGetSuccess(out var outcome))
            {
                writeResult.TryGetFailure(out var failure);
                await _uiDispatcher.EnqueueAsync(() =>
                {
                    if (!_disposed)
                    {
                        ErrorBanner = _errorCodeLocalizer.FormatFailure(failure);
                    }
                }).ConfigureAwait(false);
                return;
            }

            var refreshedStatus = await _profileWriter.InspectAsync(cancellationToken).ConfigureAwait(false);
            await _uiDispatcher.EnqueueAsync(() =>
            {
                if (_disposed)
                {
                    return;
                }

                if (refreshedStatus.TryGetSuccess(out var status))
                {
                    ApplyProfileStatus(status);
                }

                RefreshShellSnippetPreview();
                StatusMessage = BuildVfoxProfileWriteMessage(outcome);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation triggered cleanly on close or navigation unload.
        }
        finally
        {
            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() =>
            {
                if (!_disposed)
                {
                    IsSaving = false;
                }
            }).ConfigureAwait(false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanRemoveVfoxProfile))]
    private async Task RemoveVfoxProfileAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || _profileWriter is null || !ProfilePathResolved || !HasVfoxManagedHook)
        {
            return;
        }

        if (_dialogService is not null)
        {
            var title = _errorCodeLocalizer.Localization.GetStringOrFallback(
                "Sdks_Profile_RemoveConfirmTitle",
                "Remove vfox activation hook");
            var message = _errorCodeLocalizer.Localization.FormatOrFallback(
                "Sdks_Profile_RemoveConfirmMessage",
                $"Remove vfox activation from {ProfilePathDisplay}? Your other profile settings and terminal hooks remain intact and a rollback snapshot is saved first.",
                ProfilePathDisplay);
            var primaryAction = _errorCodeLocalizer.Localization.GetStringOrFallback(
                "Sdks_Profile_RemoveConfirmPrimaryAction",
                "Remove vfox hook");
            var confirmed = await _dialogService.ShowConfirmationAsync(title, message, primaryAction, closeActionText: null, cancellationToken)
                .ConfigureAwait(false);
            if (!confirmed || _disposed)
            {
                return;
            }
        }

        VfoxTaskExecutionHelper.CancelOperation(_syncLock, ref _loadCts, ref _loadVersion);

        await _uiDispatcher.EnqueueAsync(() =>
        {
            IsSaving = true;
            ErrorBanner = null;
            StatusMessage = null;
        }).ConfigureAwait(false);

        try
        {
            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var writeScope = _taskDrawer.TrackWriteOperation(writeCts);

            var patchResult = await _profileWriter
                .UpdateManagedComponentsAsync(new ProfileSnippetPatch(IncludeVfox: false), ensureExecutionPolicy: false, writeCts.Token)
                .ConfigureAwait(false);

            if (!patchResult.TryGetSuccess(out _))
            {
                patchResult.TryGetFailure(out var failure);
                await _uiDispatcher.EnqueueAsync(() =>
                {
                    if (!_disposed)
                    {
                        ErrorBanner = _errorCodeLocalizer.FormatFailure(failure);
                    }
                }).ConfigureAwait(false);
                return;
            }

            var refreshedStatus = await _profileWriter.InspectAsync(cancellationToken).ConfigureAwait(false);
            await _uiDispatcher.EnqueueAsync(() =>
            {
                if (_disposed)
                {
                    return;
                }

                if (refreshedStatus.TryGetSuccess(out var status))
                {
                    ApplyProfileStatus(status);
                }

                RefreshShellSnippetPreview();
                StatusMessage = _errorCodeLocalizer.Localization.GetStringOrFallback(
                    "Sdks_Profile_VfoxRemoved",
                    "Removed vfox activation from PowerShell $PROFILE (rollback snapshot saved).");
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation triggered cleanly on close or navigation unload.
        }
        finally
        {
            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() =>
            {
                if (!_disposed)
                {
                    IsSaving = false;
                }
            }).ConfigureAwait(false);
        }
    }

    private void ApplyProfileStatus(ManagedProfileStatus status)
    {
        var loc = _errorCodeLocalizer.Localization;
        ProfilePathResolved = status.ProfilePathResolved;
        ProfilePathDisplay = status.ProfilePath ?? loc.GetStringOrFallback("Terminal_Profile_PathUnavailable", "Unable to resolve local PowerShell $PROFILE path");
        _detectedExternalComponents = status.DetectedExternalComponents;
        ExecutionPolicyStatus = status.ExecutionPolicyStatus;

        var managed = status.ManagedComponents ?? [];
        _existingManagedSelection = new ProfileSnippetSelection(
            IncludePsReadLine: managed.Contains(CompositeProfileSnippetGenerator.ComponentPsReadLine, StringComparer.OrdinalIgnoreCase),
            IncludeStarship: managed.Contains(CompositeProfileSnippetGenerator.ComponentStarship, StringComparer.OrdinalIgnoreCase),
            IncludeVfox: managed.Contains(CompositeProfileSnippetGenerator.ComponentVfox, StringComparer.OrdinalIgnoreCase),
            IncludeZoxide: managed.Contains(CompositeProfileSnippetGenerator.ComponentZoxide, StringComparer.OrdinalIgnoreCase));

        HasVfoxManagedHook = _existingManagedSelection.IncludeVfox;
        var hasExternalVfox = status.DetectedExternalComponents.Contains(CompositeProfileSnippetGenerator.ComponentVfox, StringComparer.OrdinalIgnoreCase);

        if (HasVfoxManagedHook)
        {
            VfoxProfileBadgeText = loc.GetStringOrFallback("Sdks_Profile_VfoxManaged", "vfox managed hook active");
        }
        else if (hasExternalVfox)
        {
            VfoxProfileBadgeText = loc.GetStringOrFallback("Sdks_Profile_VfoxExternal", "Configured externally");
        }
        else
        {
            VfoxProfileBadgeText = loc.GetStringOrFallback("Sdks_Profile_VfoxAbsent", "vfox hook not written");
        }

        ExecutionPolicyBadgeText = status.ExecutionPolicyStatus switch
        {
            PowerShellExecutionPolicyStatus.AlreadyReady => loc.GetStringOrFallback("Terminal_ExecPolicy_Ready", "Execution policy: Ready"),
            PowerShellExecutionPolicyStatus.UpdatedCurrentUser => loc.GetStringOrFallback("Terminal_ExecPolicy_Updated", "Execution policy: RemoteSigned (CurrentUser)"),
            PowerShellExecutionPolicyStatus.LockedByGroupPolicy => loc.GetStringOrFallback("Terminal_ExecPolicy_GpoLocked", "Execution policy: Restricted by Group Policy"),
            _ => loc.GetStringOrFallback("Terminal_ExecPolicy_Pending", "Execution policy: RemoteSigned (CurrentUser, no admin required)"),
        };
    }

    private void ResetProfileStatusOnFailure(WinRackFailure failure)
    {
        var loc = _errorCodeLocalizer.Localization;
        ProfilePathResolved = false;
        ProfilePathDisplay = loc.GetStringOrFallback("Terminal_Profile_PathUnavailable", "Unable to resolve local PowerShell $PROFILE path");
        _detectedExternalComponents = [];
        _existingManagedSelection = new ProfileSnippetSelection(IncludePsReadLine: false);
        HasVfoxManagedHook = false;
        ExecutionPolicyStatus = PowerShellExecutionPolicyStatus.Unknown;
        VfoxProfileBadgeText = loc.GetStringOrFallback("Sdks_Profile_VfoxAbsent", "vfox hook not written");
        ExecutionPolicyBadgeText = loc.GetStringOrFallback("Terminal_ExecPolicy_Pending", "Execution policy: RemoteSigned (CurrentUser, no admin required)");
        ErrorBanner ??= _errorCodeLocalizer.FormatFailure(failure);
    }

    private void RefreshShellSnippetPreview()
    {
        var loc = _errorCodeLocalizer.Localization;
        if (SelectedShellTab == ShellHookKind.PowerShell)
        {
            ActiveShellSnippetPreview = CompositeProfileSnippetGenerator.GenerateManagedBlock(
                new ProfileSnippetSelection(IncludePsReadLine: false, IncludeVfox: true));
            ActiveShellNotes = loc.GetStringOrFallback(
                "Sdks_Profile_PwshNotes",
                "Writes only the vfox activation hook inside WinRack's fenced $PROFILE block while preserving existing terminal enhancements.");
            return;
        }

        var match = ShellHooks.FirstOrDefault(s => s.Kind == SelectedShellTab);
        ActiveShellSnippetPreview = match?.SnippetCommand ?? string.Empty;
        ActiveShellNotes = match?.Notes ?? loc.GetStringOrFallback(
            "Terminal_Profile_OtherShellNotes",
            "Read-only snippet for manual copy. WinRack never modifies Git Bash, Nushell, or CMD profile files automatically.");
    }

    private string BuildVfoxProfileWriteMessage(ManagedProfileWriteResult outcome)
    {
        var loc = _errorCodeLocalizer.Localization;
        var baseMessage = outcome.SkippedDuplicateComponents.Contains(CompositeProfileSnippetGenerator.ComponentVfox, StringComparer.OrdinalIgnoreCase)
            ? loc.FormatOrFallback(
                "Terminal_Status_ProfileSkippedDuplicates",
                "Skipped vfox because it is already configured outside WinRack's managed block.",
                CompositeProfileSnippetGenerator.ComponentVfox)
            : loc.GetStringOrFallback(
                "Sdks_Profile_VfoxWritten",
                "Saved vfox activation in PowerShell $PROFILE (rollback snapshot saved).");

        return string.IsNullOrWhiteSpace(outcome.WarningMessage)
            ? baseMessage
            : $"{baseMessage} {outcome.WarningMessage}";
    }

    private static string DescribeManagedComponents(ProfileSnippetSelection selection)
    {
        var labels = new List<string>(4);
        if (selection.IncludePsReadLine)
        {
            labels.Add("PSReadLine");
        }

        if (selection.IncludeStarship)
        {
            labels.Add("Starship");
        }

        if (selection.IncludeVfox)
        {
            labels.Add("vfox");
        }

        if (selection.IncludeZoxide)
        {
            labels.Add("zoxide");
        }

        return string.Join(" → ", labels);
    }

    private async Task SaveCustomVfoxHomeAsync(
        string? customVfoxHome,
        string successKey,
        string successFallback,
        CancellationToken cancellationToken)
    {
        if (_disposed)
        {
            return;
        }

        await _uiDispatcher.EnqueueAsync(() =>
        {
            IsSaving = true;
            ErrorBanner = null;
            StatusMessage = null;
        }).ConfigureAwait(false);

        try
        {
            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var writeScope = _taskDrawer.TrackWriteOperation(writeCts);

            var saveResult = await _settingsStore.UpdateCustomVfoxHomeAsync(
                customVfoxHome,
                sourceSummary: null,
                cancellationToken: writeCts.Token).ConfigureAwait(false);

            if (!saveResult.TryGetSuccess(out _))
            {
                saveResult.TryGetFailure(out var saveFailure);
                await _uiDispatcher.EnqueueAsync(() =>
                {
                    if (!_disposed)
                    {
                        ErrorBanner = _errorCodeLocalizer.FormatFailure(saveFailure);
                    }
                }).ConfigureAwait(false);
                return;
            }

            await _uiDispatcher.EnqueueAsync(() =>
            {
                if (!_disposed)
                {
                    CustomVfoxHome = customVfoxHome;
                    StatusMessage = _errorCodeLocalizer.Localization.GetStringOrFallback(successKey, successFallback);
                }
            }).ConfigureAwait(false);

            await LoadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation triggered cleanly on close or user cancel.
        }
        finally
        {
            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() =>
            {
                if (!_disposed)
                {
                    IsSaving = false;
                }
            }).ConfigureAwait(false);
        }
    }

    private sealed record ConfigMutationStep(
        Func<CancellationToken, ValueTask<WinRackResult<VfoxConfigMutationResult>>> Execute,
        Func<WinRackResult>? Validate = null,
        Action<VfoxConfigDocument>? ApplyCommitted = null);

    private async Task SaveMutationBatchAsync(
        IReadOnlyList<ConfigMutationStep> steps,
        SettingsSection section,
        string successKey,
        string successFallback,
        CancellationToken cancellationToken)
    {
        if (_disposed)
        {
            return;
        }

        // Pre-validate every step in the batch before performing the first write so validation failures
        // never commit partial state or clobber unrelated unsaved user edits.
        foreach (var step in steps.Where(static s => s.Validate is not null))
        {
            var preCheck = step.Validate!();
            if (!preCheck.IsSuccess)
            {
                preCheck.TryGetFailure(out var validationFailure);
                await _uiDispatcher.EnqueueAsync(() =>
                {
                    if (!_disposed)
                    {
                        StatusMessage = null;
                        ErrorBanner = _errorCodeLocalizer.FormatFailure(validationFailure);
                    }
                }).ConfigureAwait(false);
                return;
            }
        }

        await _uiDispatcher.EnqueueAsync(() =>
        {
            IsSaving = true;
            ErrorBanner = null;
            StatusMessage = null;
        }).ConfigureAwait(false);

        try
        {
            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var writeScope = _taskDrawer.TrackWriteOperation(writeCts);

            VfoxConfigMutationResult? lastMutation = null;
            var succeededSteps = new List<ConfigMutationStep>(steps.Count);
            var pendingSnapshotIds = new List<string>();

            foreach (var step in steps)
            {
                var stepResult = await step.Execute(writeCts.Token).ConfigureAwait(false);
                if (!stepResult.TryGetSuccess(out var mutation))
                {
                    stepResult.TryGetFailure(out var failure);
                    await _uiDispatcher.EnqueueAsync(() =>
                    {
                        if (_disposed)
                        {
                            return;
                        }

                        if (lastMutation?.Document is { } partialDoc)
                        {
                            ConfigFilePathDisplay = partialDoc.ConfigFilePath ?? string.Empty;
                            ConfigFileExists = partialDoc.ConfigFileExists;
                            foreach (var committed in succeededSteps)
                            {
                                committed.ApplyCommitted?.Invoke(partialDoc);
                            }
                        }

                        var failureMessage = _errorCodeLocalizer.FormatFailure(failure);
                        ErrorBanner = pendingSnapshotIds.Count > 0
                            ? $"{failureMessage} {FormatPendingSnapshotNotice(pendingSnapshotIds)}"
                            : failureMessage;
                    }).ConfigureAwait(false);
                    return;
                }

                lastMutation = mutation;
                succeededSteps.Add(step);
                if (!mutation.SnapshotFinalized && !string.IsNullOrWhiteSpace(mutation.PendingSnapshotId))
                {
                    pendingSnapshotIds.Add(mutation.PendingSnapshotId);
                }
            }

            if (lastMutation is not null)
            {
                await _uiDispatcher.EnqueueAsync(() =>
                {
                    if (!_disposed)
                    {
                        ApplyMutationResult(lastMutation, pendingSnapshotIds, section, successKey, successFallback);
                    }
                }).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation triggered cleanly on close or user cancel.
        }
        finally
        {
            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() =>
            {
                if (!_disposed)
                {
                    IsSaving = false;
                }
            }).ConfigureAwait(false);
        }
    }

    private async Task ExecuteProxySyncAsync(
        bool enable,
        string? proxyUrl,
        string successKey,
        string successFallback,
        CancellationToken cancellationToken)
    {
        if (_disposed)
        {
            return;
        }

        await _uiDispatcher.EnqueueAsync(() =>
        {
            IsSaving = true;
            ErrorBanner = null;
            StatusMessage = null;
        }).ConfigureAwait(false);

        try
        {
            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var writeScope = _taskDrawer.TrackWriteOperation(writeCts);

            var syncResult = await _vfoxConfigStore.SyncProxyAsync(enable, proxyUrl, writeCts.Token)
                .ConfigureAwait(false);

            await _uiDispatcher.EnqueueAsync(() =>
            {
                if (_disposed)
                {
                    return;
                }

                if (!syncResult.TryGetSuccess(out var mutation))
                {
                    syncResult.TryGetFailure(out var syncFailure);
                    ErrorBanner = _errorCodeLocalizer.FormatFailure(syncFailure);
                    return;
                }

                ProxyUrlInput = string.Empty;
                var pendingIds = !mutation.SnapshotFinalized && !string.IsNullOrWhiteSpace(mutation.PendingSnapshotId)
                    ? [mutation.PendingSnapshotId]
                    : (IReadOnlyList<string>)[];
                ApplyMutationResult(mutation, pendingIds, SettingsSection.Proxy, successKey, successFallback);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation triggered cleanly on close or user cancel.
        }
        finally
        {
            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() =>
            {
                if (!_disposed)
                {
                    IsSaving = false;
                }
            }).ConfigureAwait(false);
        }
    }

    private void ApplyMutationResult(
        VfoxConfigMutationResult mutation,
        IReadOnlyList<string> pendingSnapshotIds,
        SettingsSection section,
        string successKey,
        string successFallback)
    {
        if (mutation.Document is { } doc)
        {
            ApplyDocument(doc, section);
        }

        if (mutation.ReloadFailure is { } reloadFailure)
        {
            var reloadMessage = _errorCodeLocalizer.FormatFailure(reloadFailure);
            StatusMessage = _errorCodeLocalizer.Localization.FormatOrFallback(
                "Sdks_Settings_CommitReloadWarning",
                $"Configuration updated on disk, but reloading failed: {reloadMessage}",
                reloadMessage);
        }
        else
        {
            StatusMessage = _errorCodeLocalizer.Localization.GetStringOrFallback(successKey, successFallback);
        }

        if (pendingSnapshotIds.Count > 0)
        {
            ErrorBanner = FormatPendingSnapshotNotice(pendingSnapshotIds);
        }
    }

    private string FormatPendingSnapshotNotice(IReadOnlyList<string> pendingSnapshotIds)
    {
        var joinedIds = string.Join(", ", pendingSnapshotIds);
        return _errorCodeLocalizer.Localization.FormatOrFallback(
            "Sdks_Settings_CommitPendingSnapshot",
            $"Saved on disk; snapshot '{joinedIds}' could not be finalized.",
            joinedIds);
    }

    private void ApplyDocument(VfoxConfigDocument doc, SettingsSection section)
    {
        ConfigFilePathDisplay = doc.ConfigFilePath ?? string.Empty;
        ConfigFileExists = doc.ConfigFileExists;

        if (section is SettingsSection.All or SettingsSection.Storage)
        {
            _loadedStorageSdkPath = string.IsNullOrWhiteSpace(doc.StorageSdkPath) ? null : doc.StorageSdkPath.Trim();
            StorageSdkPath = doc.StorageSdkPath ?? string.Empty;
            RefreshEffectiveStorageSdkPath();
        }

        if (section is SettingsSection.All or SettingsSection.Path or SettingsSection.CoreConfig)
        {
            PathMode = doc.PathMode;
            PathPreserveText = string.Join(", ", doc.PathPreserve);
        }

        if (section is SettingsSection.All or SettingsSection.Legacy or SettingsSection.CoreConfig)
        {
            LegacyVersionFileEnable = doc.LegacyVersionFileEnable;
            LegacyVersionFileStrategy = doc.LegacyVersionFileStrategy;
        }

        if (section is SettingsSection.All or SettingsSection.RegistryAndDiagnostics or SettingsSection.CoreConfig)
        {
            RegistryAddress = doc.RegistryAddress ?? string.Empty;
            DiagnosticsIgnoreText = string.Join(", ", doc.DiagnosticsIgnore);
            CacheAvailableHookDuration = doc.CacheAvailableHookDuration ?? string.Empty;
            GitignoreEnable = doc.GitignoreEnable;
            DiagnosticsOnUse = doc.DiagnosticsOnUse;
        }

        if (section is SettingsSection.All or SettingsSection.RegistryAndDiagnostics or SettingsSection.GithubMirror)
        {
            _loadedGithubBaseUrl = string.IsNullOrWhiteSpace(doc.GithubBaseUrl) ? null : doc.GithubBaseUrl.Trim();
            GithubBaseUrl = doc.GithubBaseUrl ?? string.Empty;
        }

        if (section is SettingsSection.All or SettingsSection.Proxy)
        {
            ProxyEnable = doc.ProxyEnable;
            _hasSavedProxyUrl = !string.IsNullOrWhiteSpace(doc.ProxyUrl);
            ProxyUrlInput = string.Empty;
            CurrentProxyDisplay = FormatSafeProxyDisplay(doc.ProxyUrl ?? doc.RedactedProxyUrl);
            if (_unifiedProxyService is null)
            {
                IsUnifiedProxyEnabled = doc.ProxyEnable && _hasSavedProxyUrl;
                IsUnifiedProxyAligned = true;
                UnifiedProxyEndpointDisplay = IsUnifiedProxyEnabled ? CurrentProxyDisplay : null;
                UnifiedProxyStatusSummary = IsUnifiedProxyEnabled
                    ? _errorCodeLocalizer.Localization.GetStringOrFallback("Overview_Proxy_Aligned", "Unified proxy active & aligned")
                    : _errorCodeLocalizer.Localization.GetStringOrFallback("Overview_Proxy_Disabled", "Direct connection (proxy off)");
            }
        }
    }

    private void RefreshEffectiveStorageSdkPath()
    {
        string resolved;
        if (!string.IsNullOrWhiteSpace(_loadedStorageSdkPath))
        {
            resolved = _loadedStorageSdkPath;
        }
        else if (LocalPathGuard.TryNormalizeLocalPath(_resolvedVfoxHome, out var safeHome))
        {
            resolved = Path.Combine(safeHome, "sdks");
        }
        else
        {
            resolved = string.Empty;
        }

        EffectiveStorageSdkPath = resolved;
        RefreshEffectiveStorageSdkFolderAvailability();
    }

    private void ApplyUnifiedProxySummary(UnifiedProxySnapshot proxy)
    {
        var loc = _errorCodeLocalizer.Localization;
        var enabled = proxy.ScoopProxyEnabled || proxy.VfoxProxyEnabled;
        IsUnifiedProxyEnabled = enabled;
        IsUnifiedProxyAligned = proxy.IsAligned;
        IsVfoxProxySyncedWithWinRack = proxy.VfoxSyncedWithWinRack;
        UnifiedProxyEndpointDisplay = proxy.EffectiveEndpointDisplay;

        if (!enabled)
        {
            UnifiedProxyStatusSummary = loc.GetStringOrFallback("Overview_Proxy_Disabled", "Direct connection (proxy off)");
        }
        else if (!proxy.IsAligned)
        {
            UnifiedProxyStatusSummary = loc.GetStringOrFallback("Overview_Proxy_OutOfSync", "Scoop & vfox proxy out of sync");
        }
        else
        {
            UnifiedProxyStatusSummary = loc.GetStringOrFallback("Overview_Proxy_Aligned", "Unified proxy active & aligned");
        }
    }

    private string FormatSafeProxyDisplay(string? rawProxyUrl)
    {
        if (string.IsNullOrWhiteSpace(rawProxyUrl))
        {
            return _errorCodeLocalizer.Localization.GetStringOrFallback("Sdks_Settings_ProxyNone", "Not configured");
        }

        var trimmed = rawProxyUrl.Trim();
        var hasExplicitScheme = trimmed.Contains("://", StringComparison.Ordinal);
        var candidate = hasExplicitScheme ? trimmed : $"{Uri.UriSchemeHttp}://{trimmed}";

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri) || string.IsNullOrWhiteSpace(uri.Host))
        {
            return _errorCodeLocalizer.Localization.GetStringOrFallback(
                "Sdks_Settings_ProxyConfiguredHidden",
                "Configured (credentials hidden)");
        }

        var host = uri.HostNameType == UriHostNameType.IPv6
            ? $"[{uri.IdnHost}]"
            : uri.IdnHost;
        var authorityPrefix = string.IsNullOrEmpty(uri.UserInfo) ? string.Empty : "***@";
        var portSuffix = !uri.IsDefaultPort && uri.Port > 0 ? $":{uri.Port}" : string.Empty;
        return hasExplicitScheme
            ? $"{uri.Scheme}://{authorityPrefix}{host}{portSuffix}"
            : $"{authorityPrefix}{host}{portSuffix}";
    }

    private static string[] ParseTokenList(string rawText)
        => string.IsNullOrWhiteSpace(rawText)
            ? []
            : rawText.Split(TokenListSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        VfoxTaskExecutionHelper.CancelSlot(_syncLock, ref _loadCts);
    }
}
