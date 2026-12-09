using System.Collections.ObjectModel;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Localization;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Scoop.Config;
using ChonkyBird.WinRack.Core.Vfox.Config;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Core.Vfox.Paths;
using ChonkyBird.WinRack.Core.Vfox.ShellHooks;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;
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
    private readonly Lock _syncLock = new();

    private string? _loadedProxyUrl;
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
        IUiDispatcher uiDispatcher)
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

        IsLoading = false;
        IsSaving = false;
        ErrorBanner = null;
        StatusMessage = null;
        CustomVfoxHome = null;
        ResolvedVfoxHomeDisplay = string.Empty;
        ConfigFilePathDisplay = string.Empty;
        ConfigFileExists = false;
        StorageSdkPath = string.Empty;
        PathMode = VfoxPathMode.Baseline;
        PathPreserveText = string.Empty;
        LegacyVersionFileEnable = true;
        LegacyVersionFileStrategy = VfoxLegacyVersionStrategy.LatestInstalled;
        RegistryAddress = string.Empty;
        DiagnosticsIgnoreText = string.Empty;
        ProxyEnable = false;
        ProxyUrlInput = string.Empty;
        CurrentProxyDisplay = _errorCodeLocalizer.Localization.GetStringOrFallback("Sdks_Settings_ProxyNone", "Not configured");
    }

    /// <summary>
    /// Gets a value indicating whether configuration loading is running.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LoadCommand))]
    public partial bool IsLoading { get; set; }

    /// <summary>
    /// Gets a value indicating whether a configuration write operation is running.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(BrowseCustomVfoxHomeCommand))]
    [NotifyCanExecuteChangedFor(nameof(ClearCustomVfoxHomeCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveStorageSdkPathCommand))]
    [NotifyCanExecuteChangedFor(nameof(SavePathSettingsCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveLegacyVersionFileCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveRegistryAndDiagnosticsCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveProxyCommand))]
    [NotifyCanExecuteChangedFor(nameof(ClearProxyCommand))]
    [NotifyCanExecuteChangedFor(nameof(SyncProxyFromScoopCommand))]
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
    /// Gets a value indicating whether <see cref="ErrorBanner"/> is populated.
    /// </summary>
    public bool HasErrorBanner => !string.IsNullOrWhiteSpace(ErrorBanner);

    /// <summary>
    /// Gets a value indicating whether <see cref="StatusMessage"/> is populated.
    /// </summary>
    public bool HasStatusMessage => !string.IsNullOrWhiteSpace(StatusMessage);

    /// <summary>
    /// Gets the strictly read-only shell hook activation entries.
    /// </summary>
    public ObservableCollection<ShellHookSnippet> ShellHooks { get; } = [];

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
            var settingsResult = await _settingsStore.LoadAsync(loadCts.Token).ConfigureAwait(false);
            var settings = settingsResult.TryGetSuccess(out var loadedSettings)
                ? loadedSettings.Settings
                : null;
            var pathResult = _vfoxPathResolver.ResolvePaths(settings);
            var configResult = await _vfoxConfigStore.LoadAsync(loadCts.Token).ConfigureAwait(false);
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

                if (pathResult.TryGetSuccess(out var env))
                {
                    ResolvedVfoxHomeDisplay = env.VfoxHome ?? _errorCodeLocalizer.Localization.GetStringOrFallback("Sdks_Home_Unset", "Not configured");
                    ConfigFilePathDisplay = env.ConfigFilePath ?? string.Empty;
                }
                else if (pathResult.TryGetFailure(out var pathFailure))
                {
                    ErrorBanner = _errorCodeLocalizer.FormatFailure(pathFailure);
                }

                if (configResult.TryGetSuccess(out var doc))
                {
                    ApplyDocument(doc);
                }
                else if (configResult.TryGetFailure(out var configFailure))
                {
                    ErrorBanner = _errorCodeLocalizer.FormatFailure(configFailure);
                }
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

    private bool CanEdit() => !IsSaving;

    [RelayCommand(CanExecute = nameof(CanEdit))]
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

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private Task ClearCustomVfoxHomeAsync(CancellationToken cancellationToken = default)
        => SaveCustomVfoxHomeAsync(
            null,
            "Sdks_Settings_CustomHomeCleared",
            "Cleared custom vfox home override.",
            cancellationToken);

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

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private Task SaveStorageSdkPathAsync(CancellationToken cancellationToken = default)
        => SaveSingleConfigKeyAsync(
            "storage.sdkPath",
            StorageSdkPath,
            "Sdks_Settings_StorageSaved",
            "Saved storage.sdkPath configuration.",
            cancellationToken);

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private async Task SavePathSettingsAsync(CancellationToken cancellationToken = default)
    {
        var modeToken = PathMode switch
        {
            VfoxPathMode.Legacy => "legacy",
            VfoxPathMode.Aggressive => "aggressive",
            _ => "baseline",
        };

        var pairs = new List<(string Key, string? Value)>
        {
            ("path.mode", modeToken),
        };

        var normalizedPreserve = NormalizeCommaSeparatedTokens(PathPreserveText);
        if (!string.IsNullOrWhiteSpace(normalizedPreserve))
        {
            pairs.Add(("path.preserve", normalizedPreserve));
        }

        await SaveConfigKeyBatchAsync(
            pairs,
            "Sdks_Settings_PathSaved",
            "Saved PATH strategy settings.",
            cancellationToken).ConfigureAwait(false);
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private Task SaveLegacyVersionFileAsync(CancellationToken cancellationToken = default)
    {
        var enableToken = LegacyVersionFileEnable ? "true" : "false";
        var strategyToken = LegacyVersionFileStrategy switch
        {
            VfoxLegacyVersionStrategy.LatestAvailable => "latest_available",
            VfoxLegacyVersionStrategy.Specified => "specified",
            _ => "latest_installed",
        };

        return SaveConfigKeyBatchAsync(
            [
                ("legacyVersionFile.enable", enableToken),
                ("legacyVersionFile.strategy", strategyToken),
            ],
            "Sdks_Settings_LegacySaved",
            "Saved legacy version file settings.",
            cancellationToken);
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private async Task SaveRegistryAndDiagnosticsAsync(CancellationToken cancellationToken = default)
    {
        var pairs = new List<(string Key, string? Value)>();
        if (!string.IsNullOrWhiteSpace(RegistryAddress))
        {
            pairs.Add(("registry.address", RegistryAddress.Trim()));
        }

        var normalizedIgnore = NormalizeCommaSeparatedTokens(DiagnosticsIgnoreText);
        if (!string.IsNullOrWhiteSpace(normalizedIgnore))
        {
            pairs.Add(("diagnostics.ignore", normalizedIgnore));
        }

        if (pairs.Count == 0)
        {
            await _uiDispatcher.EnqueueAsync(() =>
            {
                if (!_disposed)
                {
                    ErrorBanner = _errorCodeLocalizer.Localization.GetStringOrFallback(
                        "Sdks_Settings_RegistryOrIgnoreRequired",
                        "Enter a registry mirror address or at least one diagnostic ignore code.");
                }
            }).ConfigureAwait(false);
            return;
        }

        await SaveConfigKeyBatchAsync(
            pairs,
            "Sdks_Settings_RegistryAndDiagnosticsSaved",
            "Saved registry mirror and diagnostics ignore rules.",
            cancellationToken).ConfigureAwait(false);
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private async Task SaveProxyAsync(CancellationToken cancellationToken = default)
    {
        var effectiveUrl = string.IsNullOrWhiteSpace(ProxyUrlInput)
            ? _loadedProxyUrl
            : ProxyUrlInput.Trim();

        if (ProxyEnable && string.IsNullOrWhiteSpace(effectiveUrl))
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

        await ExecuteProxySyncAsync(
            ProxyEnable,
            effectiveUrl,
            "Sdks_Settings_ProxySaved",
            "Saved vfox proxy configuration without exposing credentials in CLI arguments.",
            cancellationToken).ConfigureAwait(false);
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private Task ClearProxyAsync(CancellationToken cancellationToken = default)
        => ExecuteProxySyncAsync(
            enable: false,
            proxyUrl: null,
            "Sdks_Settings_ProxyCleared",
            "Cleared vfox proxy configuration.",
            cancellationToken);

    [RelayCommand(CanExecute = nameof(CanEdit))]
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
            "Copied {0} activation command to clipboard.",
            snippet.ShellDisplayName);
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

            var loadResult = await _settingsStore.LoadAsync(writeCts.Token).ConfigureAwait(false);
            if (!loadResult.TryGetSuccess(out var loaded))
            {
                loadResult.TryGetFailure(out var loadFailure);
                await _uiDispatcher.EnqueueAsync(() =>
                {
                    if (!_disposed)
                    {
                        ErrorBanner = _errorCodeLocalizer.FormatFailure(loadFailure);
                    }
                }).ConfigureAwait(false);
                return;
            }

            var updatedSettings = loaded.Settings with { CustomVfoxHome = customVfoxHome };
            var saveResult = await _settingsStore.SaveAsync(
                updatedSettings,
                recordSnapshot: true,
                sourceSummary: customVfoxHome is null
                    ? "Clear custom vfox home path"
                    : "Update custom vfox home path",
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

    private Task SaveSingleConfigKeyAsync(
        string key,
        string? value,
        string successKey,
        string successFallback,
        CancellationToken cancellationToken)
        => SaveConfigKeyBatchAsync([(key, value)], successKey, successFallback, cancellationToken);

    private async Task SaveConfigKeyBatchAsync(
        IReadOnlyList<(string Key, string? Value)> pairs,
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

            VfoxConfigMutationResult? lastMutation = null;
            foreach (var (key, value) in pairs)
            {
                var setResult = await _vfoxConfigStore.SetValueAsync(key, value, writeCts.Token).ConfigureAwait(false);
                if (!setResult.TryGetSuccess(out var mutation))
                {
                    setResult.TryGetFailure(out var failure);
                    await _uiDispatcher.EnqueueAsync(() =>
                    {
                        if (!_disposed)
                        {
                            ErrorBanner = _errorCodeLocalizer.FormatFailure(failure);
                        }
                    }).ConfigureAwait(false);
                    return;
                }

                lastMutation = mutation;
            }

            if (lastMutation is not null)
            {
                await _uiDispatcher.EnqueueAsync(() =>
                {
                    if (!_disposed)
                    {
                        ApplyMutationResult(lastMutation, successKey, successFallback);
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
                ApplyMutationResult(mutation, successKey, successFallback);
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
        string successKey,
        string successFallback)
    {
        if (mutation.Document is { } doc)
        {
            ApplyDocument(doc);
        }

        if (mutation.ReloadFailure is { } reloadFailure)
        {
            var reloadMessage = _errorCodeLocalizer.FormatFailure(reloadFailure);
            StatusMessage = _errorCodeLocalizer.Localization.FormatOrFallback(
                "Sdks_Settings_CommitReloadWarning",
                "Configuration updated on disk, but reloading failed: {0}",
                reloadMessage);
        }
        else
        {
            StatusMessage = _errorCodeLocalizer.Localization.GetStringOrFallback(successKey, successFallback);
        }

        if (!mutation.SnapshotFinalized && !string.IsNullOrWhiteSpace(mutation.PendingSnapshotId))
        {
            ErrorBanner = _errorCodeLocalizer.Localization.FormatOrFallback(
                "Sdks_Settings_CommitPendingSnapshot",
                "Saved on disk; snapshot '{0}' could not be finalized.",
                mutation.PendingSnapshotId);
        }
    }

    private void ApplyDocument(VfoxConfigDocument doc)
    {
        ConfigFilePathDisplay = doc.ConfigFilePath ?? string.Empty;
        ConfigFileExists = doc.ConfigFileExists;
        StorageSdkPath = doc.StorageSdkPath ?? string.Empty;
        PathMode = doc.PathMode;
        PathPreserveText = string.Join(", ", doc.PathPreserve);
        LegacyVersionFileEnable = doc.LegacyVersionFileEnable;
        LegacyVersionFileStrategy = doc.LegacyVersionFileStrategy;
        RegistryAddress = doc.RegistryAddress ?? string.Empty;
        DiagnosticsIgnoreText = string.Join(", ", doc.DiagnosticsIgnore);
        ProxyEnable = doc.ProxyEnable;

        // Keep raw URL only in private field so credential-bearing URLs never appear in ProxyUrlInput.
        _loadedProxyUrl = doc.ProxyUrl;
        ProxyUrlInput = string.Empty;
        CurrentProxyDisplay = string.IsNullOrWhiteSpace(doc.RedactedProxyUrl)
            ? _errorCodeLocalizer.Localization.GetStringOrFallback("Sdks_Settings_ProxyNone", "Not configured")
            : doc.RedactedProxyUrl;
    }

    private static string NormalizeCommaSeparatedTokens(string rawText)
        => string.Join(
            ",",
            rawText.Split(TokenListSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        VfoxTaskExecutionHelper.DisposeCtsSlot(_syncLock, ref _loadCts);
    }
}
