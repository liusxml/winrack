using System.Collections.Frozen;
using System.Collections.ObjectModel;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Localization;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Orchestration.Terminal;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Core.Vfox.Paths;
using ChonkyBird.WinRack.Core.Vfox.ShellHooks;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ChonkyBird.WinRack.Presentation.ViewModels.Terminal;

/// <summary>
/// Display projection representing a single component in WinRack's optional 5-item modern terminal kit.
/// </summary>
/// <param name="PackageName">Canonical Scoop package name.</param>
/// <param name="Bucket">Canonical Scoop bucket name.</param>
/// <param name="DisplayName">Human-readable component label.</param>
/// <param name="Description">Localized concise component description.</param>
/// <param name="IsInstalled">Whether the component is currently detected locally.</param>
/// <param name="InstalledVersion">Detected Scoop package version, if available.</param>
/// <param name="StatusBadgeText">Localized status pill text (version or not installed).</param>
public sealed record TerminalKitItemViewModel(
    string PackageName,
    string Bucket,
    string DisplayName,
    string Description,
    bool IsInstalled,
    string? InstalledVersion,
    string StatusBadgeText);

/// <summary>
/// ViewModel backing the first-level Terminal Tools page: Windows Terminal and PowerShell 7 inspection,
/// official Microsoft Store and 2-ID WinGet bootstrap, per-user PowerShell environment toggles,
/// optional 5-item terminal productivity kit, Starship presets, and fenced PowerShell <c>$PROFILE</c> management.
/// </summary>
public sealed partial class TerminalToolsViewModel : ObservableObject, IDisposable
{
    /// <summary>
    /// Official Microsoft Store product identifier for Windows Terminal.
    /// </summary>
    public const string WindowsTerminalStoreProductId = "9N0DX20HK701";

    /// <summary>
    /// Official Microsoft Store product identifier for PowerShell 7.
    /// </summary>
    public const string PowerShell7StoreProductId = "9MZ1SNWT0N5D";

    /// <summary>
    /// Gets the official Microsoft Store web entry URL for Windows Terminal.
    /// </summary>
    public static string WindowsTerminalStoreUrl { get; } = BuildMicrosoftStoreUrl(WindowsTerminalStoreProductId);

    /// <summary>
    /// Gets the official Microsoft Store web entry URL for PowerShell 7.
    /// </summary>
    public static string PowerShell7StoreUrl { get; } = BuildMicrosoftStoreUrl(PowerShell7StoreProductId);

    /// <summary>
    /// Official WinGet CLI command for installing Windows Terminal.
    /// </summary>
    public const string WinGetWindowsTerminalCommand =
        "winget install --id Microsoft.WindowsTerminal -e --source winget";

    /// <summary>
    /// Official WinGet CLI command for installing PowerShell 7.
    /// </summary>
    public const string WinGetPowerShellCommand =
        "winget install --id Microsoft.PowerShell -e --source winget";

    private static readonly IReadOnlyList<string> OfficialStarshipPresets =
    [
        "nerd-font-symbols",
        "pastel-powerline",
        "tokyo-night",
        "bracketed-segments",
        "plain-text-symbols",
    ];

    private static readonly FrozenDictionary<string, (string ResourceKey, string Fallback)> KitDescriptionResources =
        FrozenDictionary.ToFrozenDictionary(
        [
            KeyValuePair.Create("starship", ("Terminal_Kit_Desc_Starship", "Cross-shell prompt displaying Git status and active runtime versions.")),
            KeyValuePair.Create("zoxide", ("Terminal_Kit_Desc_Zoxide", "Smart directory jumper tracking frequently visited paths.")),
            KeyValuePair.Create("fzf", ("Terminal_Kit_Desc_Fzf", "Interactive command-line fuzzy finder for files and history.")),
            KeyValuePair.Create("bat", ("Terminal_Kit_Desc_Bat", "Syntax-highlighted file viewer integrated with Scoop cat_style.")),
            KeyValuePair.Create("JetBrainsMono-NF", ("Terminal_Kit_Desc_JetBrainsMonoNf", "Monospace coding font patched with Nerd Font terminal glyphs.")),
        ],
        StringComparer.OrdinalIgnoreCase);

    private readonly ITerminalInfraInspector _infraInspector;
    private readonly IManagedProfileWriter _profileWriter;
    private readonly IStarshipPresetApplier _starshipPresetApplier;
    private readonly ShellHookSnippetProvider _shellHookSnippetProvider;
    private readonly TaskDrawerViewModel _taskDrawer;
    private readonly IDialogService _dialogService;
    private readonly IClipboardService _clipboardService;
    private readonly IShellLauncher _shellLauncher;
    private readonly ErrorCodeLocalizer _errorCodeLocalizer;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly Lock _loadSync = new();
    private readonly bool _isInitializing;

    private IReadOnlyList<ShellHookSnippet> _shellSnippets = [];
    private IReadOnlyList<string> _detectedExternalComponents = [];
    private bool _hasManagedVfox;
    private CancellationTokenSource? _loadCts;
    private long _loadGeneration;
    private bool _hasInitializedProfileSelection;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="TerminalToolsViewModel"/> class.
    /// </summary>
    public TerminalToolsViewModel(
        ITerminalInfraInspector infraInspector,
        IManagedProfileWriter profileWriter,
        IStarshipPresetApplier starshipPresetApplier,
        ShellHookSnippetProvider shellHookSnippetProvider,
        TaskDrawerViewModel taskDrawer,
        IDialogService dialogService,
        IClipboardService clipboardService,
        IShellLauncher shellLauncher,
        ErrorCodeLocalizer errorCodeLocalizer,
        IUiDispatcher uiDispatcher,
        IVfoxPathResolver? vfoxPathResolver = null,
        WinRackSettingsStore? settingsStore = null)
    {
        ArgumentNullException.ThrowIfNull(infraInspector);
        ArgumentNullException.ThrowIfNull(profileWriter);
        ArgumentNullException.ThrowIfNull(starshipPresetApplier);
        ArgumentNullException.ThrowIfNull(shellHookSnippetProvider);
        ArgumentNullException.ThrowIfNull(taskDrawer);
        ArgumentNullException.ThrowIfNull(dialogService);
        ArgumentNullException.ThrowIfNull(clipboardService);
        ArgumentNullException.ThrowIfNull(shellLauncher);
        ArgumentNullException.ThrowIfNull(errorCodeLocalizer);
        ArgumentNullException.ThrowIfNull(uiDispatcher);

        _infraInspector = infraInspector;
        _profileWriter = profileWriter;
        _starshipPresetApplier = starshipPresetApplier;
        _shellHookSnippetProvider = shellHookSnippetProvider;
        _taskDrawer = taskDrawer;
        _dialogService = dialogService;
        _clipboardService = clipboardService;
        _shellLauncher = shellLauncher;
        _errorCodeLocalizer = errorCodeLocalizer;
        _uiDispatcher = uiDispatcher;
        _ = vfoxPathResolver;
        _ = settingsStore;

        _isInitializing = true;
        IsLoading = false;
        IsBusy = false;
        ErrorBanner = null;
        StatusMessage = null;
        WindowsTerminalInstalled = false;
        WindowsTerminalPath = null;
        IsDefaultTerminalConfigured = false;
        WindowsTerminalStatusBadge = string.Empty;
        WindowsTerminalDescription = string.Empty;
        PowerShell7Installed = false;
        PowerShell7Path = null;
        PowerShell7Version = null;
        IsPowerShell7ScoopManaged = false;
        PowerShell7StatusBadge = string.Empty;
        PowerShell7Description = string.Empty;
        WinGetAvailable = false;
        TelemetryOptOutEnabled = false;
        UpdateCheckLtsEnabled = false;
        MissingKitCount = 0;
        StarshipInstalled = false;
        SelectedStarshipPreset = OfficialStarshipPresets[0];
        StarshipConfigPathDisplay = ResolveStarshipConfigPathDisplay();
        SelectedShellTab = ShellHookKind.PowerShell;
        ProfilePathResolved = false;
        ProfilePathDisplay = string.Empty;
        ProfileFileExists = false;
        HasManagedBlock = false;
        ExecutionPolicyStatus = PowerShellExecutionPolicyStatus.Unknown;
        ExecutionPolicyBadgeText = string.Empty;
        ManagedBlockBadgeText = string.Empty;
        IncludePsReadLine = true;
        IncludeStarship = false;
        IncludeVfox = false;
        IncludeZoxide = false;
        ActiveSnippetPreview = string.Empty;
        ActiveShellNotes = string.Empty;
        _isInitializing = false;

        RefreshSnippetPreview();
    }

    /// <summary>
    /// Gets official Starship preset identifiers available in the preset selector.
    /// </summary>
    public IReadOnlyList<string> AvailableStarshipPresets { get; } = OfficialStarshipPresets;

    /// <summary>
    /// Gets the 5 optional modern terminal productivity kit components and their detected local states.
    /// </summary>
    public ObservableCollection<TerminalKitItemViewModel> KitItems { get; } = [];

    /// <summary>
    /// Gets a value indicating whether initial or refresh inspection is executing.
    /// </summary>
    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    /// <summary>
    /// Gets a value indicating whether a write or installation operation is running.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanWriteManagedProfile))]
    [NotifyPropertyChangedFor(nameof(CanRemoveManagedProfile))]
    [NotifyPropertyChangedFor(nameof(CanApplyStarshipPreset))]
    [NotifyPropertyChangedFor(nameof(CanBootstrapWithWinGet))]
    [NotifyCanExecuteChangedFor(nameof(BootstrapWindowsTerminalCommand))]
    [NotifyCanExecuteChangedFor(nameof(BootstrapPowerShell7Command))]
    [NotifyCanExecuteChangedFor(nameof(SavePowerShellEnvSettingsCommand))]
    [NotifyCanExecuteChangedFor(nameof(InstallKitItemCommand))]
    [NotifyCanExecuteChangedFor(nameof(InstallMissingKitCommand))]
    [NotifyCanExecuteChangedFor(nameof(ApplyStarshipPresetCommand))]
    [NotifyCanExecuteChangedFor(nameof(WriteManagedProfileCommand))]
    [NotifyCanExecuteChangedFor(nameof(RemoveManagedProfileCommand))]
    public partial bool IsBusy { get; set; }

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
    /// Gets a value indicating whether Windows Terminal (<c>wt.exe</c>) is installed locally.
    /// </summary>
    [ObservableProperty]
    public partial bool WindowsTerminalInstalled { get; set; }

    /// <summary>
    /// Gets the detected local path to <c>wt.exe</c>, if present.
    /// </summary>
    [ObservableProperty]
    public partial string? WindowsTerminalPath { get; set; }

    /// <summary>
    /// Gets a value indicating whether Windows Terminal is configured as the default terminal host.
    /// </summary>
    [ObservableProperty]
    public partial bool IsDefaultTerminalConfigured { get; set; }

    /// <summary>
    /// Gets the localized status badge text for Windows Terminal.
    /// </summary>
    [ObservableProperty]
    public partial string WindowsTerminalStatusBadge { get; set; }

    /// <summary>
    /// Gets the localized descriptive guidance text for Windows Terminal.
    /// </summary>
    [ObservableProperty]
    public partial string WindowsTerminalDescription { get; set; }

    /// <summary>
    /// Gets a value indicating whether PowerShell 7 (<c>pwsh.exe</c>) is installed locally.
    /// </summary>
    [ObservableProperty]
    public partial bool PowerShell7Installed { get; set; }

    /// <summary>
    /// Gets the detected local path to <c>pwsh.exe</c>, if present.
    /// </summary>
    [ObservableProperty]
    public partial string? PowerShell7Path { get; set; }

    /// <summary>
    /// Gets the detected PowerShell 7 semantic version string, if available.
    /// </summary>
    [ObservableProperty]
    public partial string? PowerShell7Version { get; set; }

    /// <summary>
    /// Gets a value indicating whether the detected <c>pwsh.exe</c> is installed under Scoop.
    /// </summary>
    [ObservableProperty]
    public partial bool IsPowerShell7ScoopManaged { get; set; }

    /// <summary>
    /// Gets the localized status badge text for PowerShell 7.
    /// </summary>
    [ObservableProperty]
    public partial string PowerShell7StatusBadge { get; set; }

    /// <summary>
    /// Gets the localized descriptive guidance text for PowerShell 7.
    /// </summary>
    [ObservableProperty]
    public partial string PowerShell7Description { get; set; }

    /// <summary>
    /// Gets a value indicating whether <c>winget.exe</c> is available locally.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanBootstrapWithWinGet))]
    [NotifyCanExecuteChangedFor(nameof(BootstrapWindowsTerminalCommand))]
    [NotifyCanExecuteChangedFor(nameof(BootstrapPowerShell7Command))]
    public partial bool WinGetAvailable { get; set; }

    /// <summary>
    /// Gets or sets whether <c>POWERSHELL_TELEMETRY_OPTOUT=1</c> is configured under <c>HKCU\Environment</c>.
    /// </summary>
    [ObservableProperty]
    public partial bool TelemetryOptOutEnabled { get; set; }

    /// <summary>
    /// Gets or sets whether <c>POWERSHELL_UPDATECHECK=LTS</c> is configured under <c>HKCU\Environment</c>.
    /// </summary>
    [ObservableProperty]
    public partial bool UpdateCheckLtsEnabled { get; set; }

    /// <summary>
    /// Gets the number of optional terminal kit packages not yet installed.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMissingKit))]
    [NotifyCanExecuteChangedFor(nameof(InstallMissingKitCommand))]
    public partial int MissingKitCount { get; set; }

    /// <summary>
    /// Gets a value indicating whether <c>starship</c> is installed locally.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanApplyStarshipPreset))]
    [NotifyCanExecuteChangedFor(nameof(ApplyStarshipPresetCommand))]
    public partial bool StarshipInstalled { get; set; }

    /// <summary>
    /// Gets or sets the selected official Starship preset identifier.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanApplyStarshipPreset))]
    [NotifyCanExecuteChangedFor(nameof(ApplyStarshipPresetCommand))]
    public partial string SelectedStarshipPreset { get; set; }

    /// <summary>
    /// Gets the target <c>starship.toml</c> path displayed in the preset panel.
    /// </summary>
    [ObservableProperty]
    public partial string StarshipConfigPathDisplay { get; set; }

    /// <summary>
    /// Gets or sets the currently selected target shell tab in the startup configuration panel.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPowerShellTabSelected))]
    [NotifyPropertyChangedFor(nameof(CanWriteManagedProfile))]
    [NotifyPropertyChangedFor(nameof(CanRemoveManagedProfile))]
    [NotifyCanExecuteChangedFor(nameof(WriteManagedProfileCommand))]
    [NotifyCanExecuteChangedFor(nameof(RemoveManagedProfileCommand))]
    public partial ShellHookKind SelectedShellTab { get; set; }

    /// <summary>
    /// Gets a value indicating whether a valid local PowerShell <c>$PROFILE</c> path was resolved.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanWriteManagedProfile))]
    [NotifyPropertyChangedFor(nameof(CanRemoveManagedProfile))]
    [NotifyCanExecuteChangedFor(nameof(WriteManagedProfileCommand))]
    [NotifyCanExecuteChangedFor(nameof(RemoveManagedProfileCommand))]
    public partial bool ProfilePathResolved { get; set; }

    /// <summary>
    /// Gets the resolved PowerShell <c>$PROFILE</c> path display text.
    /// </summary>
    [ObservableProperty]
    public partial string ProfilePathDisplay { get; set; }

    /// <summary>
    /// Gets a value indicating whether the target <c>$PROFILE</c> file currently exists on disk.
    /// </summary>
    [ObservableProperty]
    public partial bool ProfileFileExists { get; set; }

    /// <summary>
    /// Gets a value indicating whether WinRack's fenced managed block is currently present in <c>$PROFILE</c>.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRemoveManagedProfile))]
    [NotifyCanExecuteChangedFor(nameof(RemoveManagedProfileCommand))]
    public partial bool HasManagedBlock { get; set; }

    /// <summary>
    /// Gets the inspected PowerShell execution policy readiness status.
    /// </summary>
    [ObservableProperty]
    public partial PowerShellExecutionPolicyStatus ExecutionPolicyStatus { get; set; }

    /// <summary>
    /// Gets the localized badge text describing PowerShell execution policy readiness.
    /// </summary>
    [ObservableProperty]
    public partial string ExecutionPolicyBadgeText { get; set; }

    /// <summary>
    /// Gets the localized badge text describing whether WinRack's fenced block is present.
    /// </summary>
    [ObservableProperty]
    public partial string ManagedBlockBadgeText { get; set; }

    /// <summary>
    /// Gets or sets whether <c>PSReadLine</c> setup is included in the generated PowerShell <c>$PROFILE</c> block.
    /// </summary>
    [ObservableProperty]
    public partial bool IncludePsReadLine { get; set; }

    /// <summary>
    /// Gets or sets whether <c>Starship</c> initialization is included in the generated PowerShell <c>$PROFILE</c> block.
    /// </summary>
    [ObservableProperty]
    public partial bool IncludeStarship { get; set; }

    /// <summary>
    /// Gets or sets whether <c>vfox activate pwsh</c> is included in the generated PowerShell <c>$PROFILE</c> block.
    /// </summary>
    [ObservableProperty]
    public partial bool IncludeVfox { get; set; }

    /// <summary>
    /// Gets or sets whether <c>zoxide init powershell</c> (always placed last) is included in the generated block.
    /// </summary>
    [ObservableProperty]
    public partial bool IncludeZoxide { get; set; }

    /// <summary>
    /// Gets the live code preview for the currently selected target shell tab.
    /// </summary>
    [ObservableProperty]
    public partial string ActiveSnippetPreview { get; set; }

    /// <summary>
    /// Gets the localized explanatory notes for the currently selected shell tab.
    /// </summary>
    [ObservableProperty]
    public partial string ActiveShellNotes { get; set; }

    /// <summary>
    /// Gets a value indicating whether <see cref="ErrorBanner"/> is populated.
    /// </summary>
    public bool HasErrorBanner => !string.IsNullOrWhiteSpace(ErrorBanner);

    /// <summary>
    /// Gets a value indicating whether <see cref="StatusMessage"/> is populated.
    /// </summary>
    public bool HasStatusMessage => !string.IsNullOrWhiteSpace(StatusMessage);

    /// <summary>
    /// Gets a value indicating whether one or more optional terminal kit items remain uninstalled.
    /// </summary>
    public bool HasMissingKit => MissingKitCount > 0;

    /// <summary>
    /// Gets a value indicating whether the PowerShell <c>$PROFILE</c> tab is currently active.
    /// </summary>
    public bool IsPowerShellTabSelected => SelectedShellTab == ShellHookKind.PowerShell;

    /// <summary>
    /// Gets a value indicating whether at least one terminal PowerShell <c>$PROFILE</c> component checkbox is selected.
    /// </summary>
    public bool HasAnyProfileComponentSelected
        => IncludePsReadLine || IncludeStarship || IncludeZoxide;

    /// <summary>
    /// Gets a value indicating whether WinRack can currently write the managed <c>$PROFILE</c> block.
    /// </summary>
    public bool CanWriteManagedProfile
        => !IsBusy && IsPowerShellTabSelected && ProfilePathResolved && HasAnyProfileComponentSelected;

    /// <summary>
    /// Gets a value indicating whether WinRack can currently remove its terminal-managed hooks from <c>$PROFILE</c>.
    /// </summary>
    public bool CanRemoveManagedProfile
        => !IsBusy && IsPowerShellTabSelected && ProfilePathResolved && HasManagedBlock;

    /// <summary>
    /// Gets a value indicating whether official Starship presets can currently be applied.
    /// </summary>
    public bool CanApplyStarshipPreset
        => !IsBusy && StarshipInstalled && !string.IsNullOrWhiteSpace(SelectedStarshipPreset);

    /// <summary>
    /// Gets a value indicating whether WinGet allowlisted bootstrap commands are currently actionable.
    /// </summary>
    public bool CanBootstrapWithWinGet => !IsBusy && WinGetAvailable;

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

    partial void OnSelectedShellTabChanged(ShellHookKind value)
    {
        if (!_isInitializing)
        {
            RefreshSnippetPreview();
        }
    }

    partial void OnIncludePsReadLineChanged(bool value)
        => HandleProfileComponentSelectionChanged(CompositeProfileSnippetGenerator.ComponentPsReadLine, value);

    partial void OnIncludeStarshipChanged(bool value)
        => HandleProfileComponentSelectionChanged(CompositeProfileSnippetGenerator.ComponentStarship, value);

    partial void OnIncludeVfoxChanged(bool value)
        => HandleProfileComponentSelectionChanged(CompositeProfileSnippetGenerator.ComponentVfox, value);

    partial void OnIncludeZoxideChanged(bool value)
        => HandleProfileComponentSelectionChanged(CompositeProfileSnippetGenerator.ComponentZoxide, value);

    private void HandleProfileComponentSelectionChanged(string componentToken, bool isIncluded)
    {
        _ = componentToken;
        _ = isIncluded;
        if (_isInitializing)
        {
            return;
        }

        RefreshSnippetPreview();
        OnPropertyChanged(nameof(HasAnyProfileComponentSelected));
        OnPropertyChanged(nameof(CanWriteManagedProfile));
        WriteManagedProfileCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private Task LoadAsync(CancellationToken cancellationToken = default)
        => RefreshCoreAsync(cancellationToken);

    [RelayCommand]
    private Task RefreshAsync(CancellationToken cancellationToken = default)
        => RefreshCoreAsync(cancellationToken);

    [RelayCommand(CanExecute = nameof(CanBootstrapWithWinGet))]
    private Task BootstrapWindowsTerminalAsync(CancellationToken cancellationToken = default)
        => BootstrapTargetAsync(
            TerminalWinGetBootstrapTarget.WindowsTerminal,
            "Terminal_Task_InstallWt",
            "Install Windows Terminal via WinGet",
            "Terminal_Status_WtInstalled",
            "Windows Terminal installation completed.",
            cancellationToken);

    [RelayCommand(CanExecute = nameof(CanBootstrapWithWinGet))]
    private Task BootstrapPowerShell7Async(CancellationToken cancellationToken = default)
        => BootstrapTargetAsync(
            TerminalWinGetBootstrapTarget.PowerShell7,
            "Terminal_Task_InstallPwsh",
            "Install PowerShell 7 via WinGet",
            "Terminal_Status_PwshInstalled",
            "PowerShell 7 installation completed.",
            cancellationToken);

    [RelayCommand]
    private void OpenWindowsTerminalStore()
        => _shellLauncher.TryOpenExternalHttpUri(WindowsTerminalStoreUrl);

    [RelayCommand]
    private void OpenPowerShell7Store()
        => _shellLauncher.TryOpenExternalHttpUri(PowerShell7StoreUrl);

    [RelayCommand]
    private void CopyWinGetWindowsTerminal()
    {
        _clipboardService.SetText(WinGetWindowsTerminalCommand);
        ErrorBanner = null;
        StatusMessage = _errorCodeLocalizer.Localization.GetStringOrFallback(
            "Terminal_Status_CopiedWtCommand",
            "Copied Windows Terminal WinGet install command to clipboard.");
    }

    [RelayCommand]
    private void CopyWinGetPowerShell()
    {
        _clipboardService.SetText(WinGetPowerShellCommand);
        ErrorBanner = null;
        StatusMessage = _errorCodeLocalizer.Localization.GetStringOrFallback(
            "Terminal_Status_CopiedPwshCommand",
            "Copied PowerShell 7 WinGet install command to clipboard.");
    }

    [RelayCommand]
    private void CopyWindowsTerminalPath()
    {
        if (string.IsNullOrWhiteSpace(WindowsTerminalPath))
        {
            return;
        }

        _clipboardService.SetText(WindowsTerminalPath);
        ErrorBanner = null;
        StatusMessage = _errorCodeLocalizer.Localization.FormatOrFallback(
            "Terminal_Status_CopiedWtPath",
            $"Copied Windows Terminal path: {WindowsTerminalPath}",
            WindowsTerminalPath);
    }

    [RelayCommand]
    private void CopyPowerShell7Path()
    {
        if (string.IsNullOrWhiteSpace(PowerShell7Path))
        {
            return;
        }

        _clipboardService.SetText(PowerShell7Path);
        ErrorBanner = null;
        StatusMessage = _errorCodeLocalizer.Localization.FormatOrFallback(
            "Terminal_Status_CopiedPwshPath",
            $"Copied PowerShell 7 path: {PowerShell7Path}",
            PowerShell7Path);
    }

    [RelayCommand]
    private async Task OpenWtSnippetDialogAsync(CancellationToken cancellationToken = default)
    {
        var dialogVm = new WtSettingsSnippetDialogViewModel(_clipboardService, _errorCodeLocalizer.Localization);
        _ = await _dialogService.ShowCustomDialogAsync<bool>(dialogVm, cancellationToken).ConfigureAwait(false);
    }

    [RelayCommand(CanExecute = nameof(CanRunWriteAction))]
    private async Task SavePowerShellEnvSettingsAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }

        var desired = new PowerShellEnvironmentSettings(TelemetryOptOutEnabled, UpdateCheckLtsEnabled);
        await _uiDispatcher.EnqueueAsync(() =>
        {
            IsBusy = true;
            ErrorBanner = null;
            StatusMessage = null;
        }).ConfigureAwait(false);

        try
        {
            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var writeScope = _taskDrawer.TrackWriteOperation(writeCts);

            var result = await _infraInspector
                .SetPowerShellEnvironmentSettingsAsync(desired, writeCts.Token)
                .ConfigureAwait(false);

            await _uiDispatcher.EnqueueAsync(() =>
            {
                if (_disposed)
                {
                    return;
                }

                if (!result.TryGetSuccess(out var saved))
                {
                    result.TryGetFailure(out var failure);
                    ErrorBanner = _errorCodeLocalizer.FormatFailure(failure);
                    return;
                }

                TelemetryOptOutEnabled = saved.TelemetryOptOutEnabled;
                UpdateCheckLtsEnabled = saved.UpdateCheckLtsEnabled;
                StatusMessage = _errorCodeLocalizer.Localization.GetStringOrFallback(
                    "Terminal_Status_EnvSaved",
                    "Saved PowerShell user environment variables with a ChangeJournal snapshot.");
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation triggered cleanly on window shutdown or navigation unload.
        }
        finally
        {
            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() =>
            {
                if (!_disposed)
                {
                    IsBusy = false;
                }
            }).ConfigureAwait(false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunWriteAction))]
    private Task InstallKitItemAsync(TerminalKitItemViewModel? item, CancellationToken cancellationToken = default)
    {
        if (item is null || item.IsInstalled)
        {
            return Task.CompletedTask;
        }

        return InstallKitPackagesCoreAsync([item.PackageName], cancellationToken);
    }

    [RelayCommand(CanExecute = nameof(CanInstallMissingKit))]
    private Task InstallMissingKitAsync(CancellationToken cancellationToken = default)
    {
        var missing = KitItems
            .Where(static item => !item.IsInstalled)
            .Select(static item => item.PackageName)
            .ToArray();

        return missing.Length == 0
            ? Task.CompletedTask
            : InstallKitPackagesCoreAsync(missing, cancellationToken);
    }

    [RelayCommand(CanExecute = nameof(CanApplyStarshipPreset))]
    private async Task ApplyStarshipPresetAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(SelectedStarshipPreset))
        {
            return;
        }

        var presetName = SelectedStarshipPreset.Trim();
        var confirmTitle = _errorCodeLocalizer.Localization.GetStringOrFallback(
            "Terminal_StarshipPreset_ConfirmTitle",
            "Apply official Starship preset");
        var confirmMessage = _errorCodeLocalizer.Localization.FormatOrFallback(
            "Terminal_StarshipPreset_ConfirmMessage",
            $"Overwrite {StarshipConfigPathDisplay} with the official Starship '{presetName}' preset? WinRack saves a rollback snapshot before writing.",
            StarshipConfigPathDisplay,
            presetName);
        var confirmAction = _errorCodeLocalizer.Localization.GetStringOrFallback(
            "Terminal_StarshipPreset_ConfirmPrimaryAction",
            "Apply preset");

        await ExecuteConfirmedWriteAsync(
            confirmTitle,
            confirmMessage,
            confirmAction,
            async writeToken =>
            {
                var applyResult = await _starshipPresetApplier
                    .ApplyPresetAsync(presetName, writeToken)
                    .ConfigureAwait(false);

                await _uiDispatcher.EnqueueAsync(() =>
                {
                    if (_disposed)
                    {
                        return;
                    }

                    if (!applyResult.TryGetSuccess(out var applied))
                    {
                        applyResult.TryGetFailure(out var failure);
                        ErrorBanner = _errorCodeLocalizer.FormatFailure(failure);
                        return;
                    }

                    StarshipConfigPathDisplay = applied.ConfigPath;
                    StatusMessage = _errorCodeLocalizer.Localization.FormatOrFallback(
                        "Terminal_Status_StarshipPresetApplied",
                        $"Applied Starship preset '{applied.PresetName}' to {applied.ConfigPath}.",
                        applied.PresetName,
                        applied.ConfigPath);
                }).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }

    [RelayCommand]
    private void SelectShellTab(ShellHookKind shellKind)
        => SelectedShellTab = shellKind;

    [RelayCommand(CanExecute = nameof(CanWriteManagedProfile))]
    private async Task WriteManagedProfileAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || !ProfilePathResolved || !HasAnyProfileComponentSelected)
        {
            return;
        }

        var patch = new ProfileSnippetPatch(
            IncludePsReadLine: IncludePsReadLine,
            IncludeStarship: IncludeStarship,
            IncludeZoxide: IncludeZoxide);
        var mergedSelection = new ProfileSnippetSelection(
            IncludePsReadLine: IncludePsReadLine,
            IncludeStarship: IncludeStarship,
            IncludeVfox: _hasManagedVfox,
            IncludeZoxide: IncludeZoxide);
        var previewBlock = CompositeProfileSnippetGenerator.GenerateManagedBlock(mergedSelection);
        if (string.IsNullOrWhiteSpace(previewBlock))
        {
            return;
        }

        var confirmVm = new ProfileWriteConfirmDialogViewModel(
            ProfilePathDisplay,
            mergedSelection,
            previewBlock,
            DescribeSelectedComponents(mergedSelection),
            _detectedExternalComponents,
            ExecutionPolicyStatus,
            HasManagedBlock);

        var confirmed = await _dialogService.ShowCustomDialogAsync<bool>(confirmVm, cancellationToken)
            .ConfigureAwait(false);
        if (!confirmed || _disposed)
        {
            return;
        }

        await _uiDispatcher.EnqueueAsync(() =>
        {
            IsBusy = true;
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

            await RefreshCoreAsync(cancellationToken).ConfigureAwait(false);

            await _uiDispatcher.EnqueueAsync(() =>
            {
                if (_disposed)
                {
                    return;
                }

                StatusMessage = BuildProfileWriteSuccessMessage(outcome);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation triggered on window close or page unload.
        }
        finally
        {
            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() =>
            {
                if (!_disposed)
                {
                    IsBusy = false;
                }
            }).ConfigureAwait(false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanRemoveManagedProfile))]
    private async Task RemoveManagedProfileAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || !ProfilePathResolved || !HasManagedBlock)
        {
            return;
        }

        var confirmTitle = _errorCodeLocalizer.Localization.GetStringOrFallback(
            "Terminal_Profile_RemoveConfirmTitle",
            "Remove terminal startup hooks");
        var confirmMessage = _errorCodeLocalizer.Localization.FormatOrFallback(
            "Terminal_Profile_RemoveConfirmMessage",
            $"Remove WinRack's terminal startup hooks from {ProfilePathDisplay}? Your own profile lines (and any vfox SDK activation) remain intact, and a rollback snapshot is saved first.",
            ProfilePathDisplay);
        var confirmAction = _errorCodeLocalizer.Localization.GetStringOrFallback(
            "Terminal_Profile_RemoveConfirmPrimaryAction",
            "Remove startup hooks");

        await ExecuteConfirmedWriteAsync(
            confirmTitle,
            confirmMessage,
            confirmAction,
            async writeToken =>
            {
                var patchResult = await _profileWriter.UpdateManagedComponentsAsync(
                    new ProfileSnippetPatch(IncludePsReadLine: false, IncludeStarship: false, IncludeZoxide: false),
                    ensureExecutionPolicy: false,
                    writeToken).ConfigureAwait(false);
                if (!patchResult.TryGetSuccess(out var patched))
                {
                    patchResult.TryGetFailure(out var patchFailure);
                    await _uiDispatcher.EnqueueAsync(() =>
                    {
                        if (!_disposed)
                        {
                            ErrorBanner = _errorCodeLocalizer.FormatFailure(patchFailure);
                        }
                    }).ConfigureAwait(false);
                    return;
                }

                await RefreshCoreAsync(writeToken).ConfigureAwait(false);

                await _uiDispatcher.EnqueueAsync(() =>
                {
                    if (_disposed)
                    {
                        return;
                    }

                    if (patched.BlockRemoved)
                    {
                        StatusMessage = _errorCodeLocalizer.Localization.GetStringOrFallback(
                            "Terminal_Status_ProfileRemoved",
                            "Removed WinRack's managed block from PowerShell $PROFILE.");
                    }
                    else if (patched.BlockUpdated)
                    {
                        StatusMessage = _errorCodeLocalizer.Localization.GetStringOrFallback(
                            "Terminal_Status_ProfileTerminalHooksRemoved",
                            "Removed terminal tool hooks from PowerShell $PROFILE (other WinRack hooks preserved).");
                    }
                    else
                    {
                        StatusMessage = _errorCodeLocalizer.Localization.GetStringOrFallback(
                            "Terminal_Status_ProfileBlockNotFound",
                            "No WinRack managed block was present in PowerShell $PROFILE.");
                    }
                }).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task ExecuteConfirmedWriteAsync(
        string confirmTitle,
        string confirmMessage,
        string confirmAction,
        Func<CancellationToken, Task> writeAction,
        CancellationToken cancellationToken)
    {
        var confirmed = await _dialogService.ShowConfirmationAsync(
                confirmTitle,
                confirmMessage,
                confirmAction,
                closeActionText: null,
                cancellationToken)
            .ConfigureAwait(false);
        if (!confirmed || _disposed)
        {
            return;
        }

        await _uiDispatcher.EnqueueAsync(() =>
        {
            IsBusy = true;
            ErrorBanner = null;
            StatusMessage = null;
        }).ConfigureAwait(false);

        try
        {
            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var writeScope = _taskDrawer.TrackWriteOperation(writeCts);
            await writeAction(writeCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation triggered on window close or page unload.
        }
        finally
        {
            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() =>
            {
                if (!_disposed)
                {
                    IsBusy = false;
                }
            }).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private void CopyActiveSnippet()
    {
        if (string.IsNullOrWhiteSpace(ActiveSnippetPreview))
        {
            return;
        }

        _clipboardService.SetText(ActiveSnippetPreview);
        ErrorBanner = null;
        StatusMessage = _errorCodeLocalizer.Localization.GetStringOrFallback(
            "Terminal_Status_SnippetCopied",
            "Copied terminal startup snippet to clipboard.");
    }

    [RelayCommand]
    private void RevealProfileFile()
    {
        if (!ProfilePathResolved || !LocalPathGuard.TryNormalizeLocalPath(ProfilePathDisplay, out var safeProfilePath))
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

    private bool CanRunWriteAction() => !IsBusy;

    private bool CanInstallMissingKit() => !IsBusy && HasMissingKit;

    private async Task RefreshCoreAsync(CancellationToken externalCancellationToken)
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
            var infraResult = await _infraInspector.InspectAsync(token).ConfigureAwait(false);
            var profileResult = await _profileWriter.InspectAsync(token).ConfigureAwait(false);
            var culture = _errorCodeLocalizer.Localization.CurrentLanguage.ResolveCulture();
            var snippets = _shellHookSnippetProvider.GetSnippets(culture);

            await _uiDispatcher.EnqueueAsync(() =>
            {
                if (_disposed || generation != Volatile.Read(ref _loadGeneration))
                {
                    return;
                }

                _shellSnippets = snippets;
                StarshipConfigPathDisplay = ResolveStarshipConfigPathDisplay();

                TerminalInfraSnapshot? infra = null;
                if (infraResult.TryGetSuccess(out var loadedInfra))
                {
                    infra = loadedInfra;
                    ApplyInfraSnapshot(loadedInfra);
                }
                else if (infraResult.TryGetFailure(out var infraFailure))
                {
                    ErrorBanner = _errorCodeLocalizer.FormatFailure(infraFailure);
                }

                if (profileResult.TryGetSuccess(out var profileStatus))
                {
                    ApplyProfileStatus(profileStatus);
                }
                else if (profileResult.TryGetFailure(out var profileFailure))
                {
                    ErrorBanner ??= _errorCodeLocalizer.FormatFailure(profileFailure);
                }

                if (!_hasInitializedProfileSelection)
                {
                    _hasInitializedProfileSelection = true;
                    IncludePsReadLine = true;
                    IncludeStarship = infra?.KitComponents.Any(static c =>
                        c.PackageName.Equals("starship", StringComparison.OrdinalIgnoreCase) && c.IsInstalled) == true;
                    IncludeVfox = false;
                    IncludeZoxide = infra?.KitComponents.Any(static c =>
                        c.PackageName.Equals("zoxide", StringComparison.OrdinalIgnoreCase) && c.IsInstalled) == true;
                }

                RefreshSnippetPreview();
                NotifyActionStates();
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

    private async Task BootstrapTargetAsync(
        TerminalWinGetBootstrapTarget target,
        string taskTitleKey,
        string taskTitleFallback,
        string successKey,
        string successFallback,
        CancellationToken cancellationToken)
    {
        if (_disposed)
        {
            return;
        }

        var loc = _errorCodeLocalizer.Localization;
        var taskTitle = loc.GetStringOrFallback(taskTitleKey, taskTitleFallback);
        var commandDisplay = target == TerminalWinGetBootstrapTarget.WindowsTerminal
            ? WinGetWindowsTerminalCommand
            : WinGetPowerShellCommand;

        await _uiDispatcher.EnqueueAsync(() =>
        {
            IsBusy = true;
            ErrorBanner = null;
            StatusMessage = null;
        }).ConfigureAwait(false);

        try
        {
            var runResult = await _taskDrawer.RunTaskAsync(
                taskTitle,
                commandDisplay,
                async (onLine, ct) =>
                {
                    var result = await _infraInspector
                        .BootstrapWithWinGetAsync(target, onLine, ct)
                        .ConfigureAwait(false);
                    if (!result.TryGetSuccess(out _))
                    {
                        result.TryGetFailure(out var fail);
                        return WinRackResult.Fail(fail.Code, fail.Detail, fail.Parameters);
                    }

                    return WinRackResult.Ok();
                },
                cancellationToken).ConfigureAwait(false);

            if (runResult.TryGetFailure(out var failure))
            {
                await _uiDispatcher.EnqueueAsync(() =>
                {
                    if (!_disposed)
                    {
                        ErrorBanner = _errorCodeLocalizer.FormatFailure(failure);
                    }
                }).ConfigureAwait(false);
                return;
            }

            await RefreshCoreAsync(cancellationToken).ConfigureAwait(false);
            await _uiDispatcher.EnqueueAsync(() =>
            {
                if (!_disposed)
                {
                    StatusMessage = loc.GetStringOrFallback(successKey, successFallback);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() =>
            {
                if (!_disposed)
                {
                    IsBusy = false;
                }
            }).ConfigureAwait(false);
        }
    }

    private async Task InstallKitPackagesCoreAsync(
        string[] packageNames,
        CancellationToken cancellationToken)
    {
        if (_disposed || packageNames.Length == 0)
        {
            return;
        }

        var loc = _errorCodeLocalizer.Localization;
        var joinedNames = string.Join(", ", packageNames);
        var taskTitle = loc.FormatOrFallback(
            "Terminal_Task_InstallKit",
            $"Install terminal kit ({joinedNames})",
            joinedNames);

        await _uiDispatcher.EnqueueAsync(() =>
        {
            IsBusy = true;
            ErrorBanner = null;
            StatusMessage = null;
        }).ConfigureAwait(false);

        try
        {
            var outcome = await _taskDrawer.RunTaskAsync(
                taskTitle,
                $"scoop install {string.Join(' ', packageNames)}",
                (onLine, ct) => _infraInspector.InstallKitPackagesAsync(packageNames, onLine, ct).AsTask(),
                cancellationToken).ConfigureAwait(false);

            if (outcome.TryGetFailure(out var failure))
            {
                await _uiDispatcher.EnqueueAsync(() =>
                {
                    if (!_disposed)
                    {
                        ErrorBanner = _errorCodeLocalizer.FormatFailure(failure);
                    }
                }).ConfigureAwait(false);
                return;
            }

            await RefreshCoreAsync(cancellationToken).ConfigureAwait(false);
            await _uiDispatcher.EnqueueAsync(() =>
            {
                if (!_disposed)
                {
                    StatusMessage = loc.FormatOrFallback(
                        "Terminal_Status_KitInstalled",
                        $"Installed terminal kit component(s): {joinedNames}.",
                        joinedNames);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() =>
            {
                if (!_disposed)
                {
                    IsBusy = false;
                }
            }).ConfigureAwait(false);
        }
    }

    private void ApplyInfraSnapshot(TerminalInfraSnapshot snapshot)
    {
        var loc = _errorCodeLocalizer.Localization;

        WindowsTerminalInstalled = snapshot.WindowsTerminalInstalled;
        WindowsTerminalPath = snapshot.WindowsTerminalPath;
        IsDefaultTerminalConfigured = snapshot.IsDefaultTerminalConfigured;
        WindowsTerminalStatusBadge = ResolveWtBadge(snapshot, loc);
        WindowsTerminalDescription = snapshot.WindowsTerminalInstalled
            ? loc.GetStringOrFallback(
                "Terminal_Wt_InstalledDesc",
                "Installed via Windows official channel. WinRack never overwrites Windows Terminal settings.json automatically.")
            : loc.GetStringOrFallback(
                "Terminal_Wt_MissingDesc",
                "Recommended via Microsoft Store or official WinGet for native default terminal hosting and automatic updates.");

        PowerShell7Installed = snapshot.PowerShell7Installed;
        PowerShell7Path = snapshot.PowerShell7Path;
        PowerShell7Version = snapshot.PowerShell7Version;
        IsPowerShell7ScoopManaged = snapshot.IsPowerShell7ScoopManaged;
        PowerShell7StatusBadge = ResolvePwshBadge(snapshot, loc);
        PowerShell7Description = snapshot.PowerShell7Installed
            ? loc.GetStringOrFallback(
                "Terminal_Pwsh_InstalledDesc",
                "Modern cross-platform PowerShell runtime with native UTF-8 support. Updating Scoop-managed pwsh automatically routes via Windows PowerShell 5.1 to prevent file locking.")
            : loc.GetStringOrFallback(
                "Terminal_Pwsh_MissingDesc",
                "Recommended via Microsoft Store or official WinGet MSIX for native UTF-8 and modern completion features.");

        WinGetAvailable = snapshot.WinGetAvailable;
        TelemetryOptOutEnabled = snapshot.EnvironmentSettings.TelemetryOptOutEnabled;
        UpdateCheckLtsEnabled = snapshot.EnvironmentSettings.UpdateCheckLtsEnabled;

        KitItems.Clear();
        var missing = 0;
        var starshipInstalled = false;
        foreach (var comp in snapshot.KitComponents)
        {
            if (!comp.IsInstalled)
            {
                missing++;
            }

            if (comp.PackageName.Equals("starship", StringComparison.OrdinalIgnoreCase))
            {
                starshipInstalled = comp.IsInstalled;
            }

            var description = ResolveKitDescription(comp.PackageName, loc);
            var statusText = ResolveKitStatusText(comp, loc);
            KitItems.Add(new TerminalKitItemViewModel(
                comp.PackageName,
                comp.Bucket,
                comp.DisplayName,
                description,
                comp.IsInstalled,
                comp.InstalledVersion,
                statusText));
        }

        MissingKitCount = missing;
        StarshipInstalled = starshipInstalled;
    }

    private void ApplyProfileStatus(ManagedProfileStatus status)
    {
        var loc = _errorCodeLocalizer.Localization;
        ProfilePathResolved = status.ProfilePathResolved;
        ProfilePathDisplay = status.ProfilePath ?? loc.GetStringOrFallback("Terminal_Profile_PathUnavailable", "Unable to resolve local PowerShell $PROFILE path");
        ProfileFileExists = status.FileExists;
        _hasManagedVfox = status.ManagedComponents?.Contains(CompositeProfileSnippetGenerator.ComponentVfox, StringComparer.OrdinalIgnoreCase) == true;
        var hasTerminalHooks = status.ManagedComponents is not null
            ? status.ManagedComponents.Any(static c =>
                c.Equals(CompositeProfileSnippetGenerator.ComponentPsReadLine, StringComparison.OrdinalIgnoreCase) ||
                c.Equals(CompositeProfileSnippetGenerator.ComponentStarship, StringComparison.OrdinalIgnoreCase) ||
                c.Equals(CompositeProfileSnippetGenerator.ComponentZoxide, StringComparison.OrdinalIgnoreCase))
            : status.HasManagedBlock;
        HasManagedBlock = hasTerminalHooks;
        _detectedExternalComponents = status.DetectedExternalComponents;
        ExecutionPolicyStatus = status.ExecutionPolicyStatus;

        ManagedBlockBadgeText = hasTerminalHooks
            ? loc.GetStringOrFallback("Terminal_Profile_BlockPresent", "WinRack managed block active")
            : loc.GetStringOrFallback("Terminal_Profile_BlockAbsent", "Managed block not written");

        ExecutionPolicyBadgeText = status.ExecutionPolicyStatus switch
        {
            PowerShellExecutionPolicyStatus.AlreadyReady => loc.GetStringOrFallback("Terminal_ExecPolicy_Ready", "Execution policy: Ready"),
            PowerShellExecutionPolicyStatus.UpdatedCurrentUser => loc.GetStringOrFallback("Terminal_ExecPolicy_Updated", "Execution policy: RemoteSigned (CurrentUser)"),
            PowerShellExecutionPolicyStatus.LockedByGroupPolicy => loc.GetStringOrFallback("Terminal_ExecPolicy_GpoLocked", "Execution policy: Restricted by Group Policy"),
            _ => loc.GetStringOrFallback("Terminal_ExecPolicy_Pending", "Execution policy: RemoteSigned (CurrentUser, no admin required)"),
        };
    }

    private void RefreshSnippetPreview()
    {
        var loc = _errorCodeLocalizer.Localization;
        if (SelectedShellTab == ShellHookKind.PowerShell)
        {
            var selection = BuildProfileSelection();
            ActiveSnippetPreview = CompositeProfileSnippetGenerator.GenerateManagedBlock(selection);
            ActiveShellNotes = loc.GetStringOrFallback(
                "Terminal_Profile_PwshNotes",
                "Only writes inside the # >>> WinRack managed block >>> fence and preserves existing lines. Headless CLI, CMD AutoRun, and PATHEXT remain strictly unchanged.");
            return;
        }

        var match = _shellSnippets.FirstOrDefault(s => s.Kind == SelectedShellTab);
        ActiveSnippetPreview = match?.SnippetCommand ?? string.Empty;
        ActiveShellNotes = match?.Notes ?? loc.GetStringOrFallback(
            "Terminal_Profile_OtherShellNotes",
            "Read-only snippet for manual copy. WinRack never modifies Git Bash, Nushell, or CMD profile files automatically.");
    }

    private ProfileSnippetSelection BuildProfileSelection()
        => new(
            IncludePsReadLine: IncludePsReadLine,
            IncludeStarship: IncludeStarship,
            IncludeVfox: false,
            IncludeZoxide: IncludeZoxide);

    private string BuildProfileWriteSuccessMessage(ManagedProfileWriteResult outcome)
    {
        var loc = _errorCodeLocalizer.Localization;
        var baseMessage = outcome.BlockUpdated
            ? loc.GetStringOrFallback("Terminal_Status_ProfileUpdated", "Updated WinRack's managed block in PowerShell $PROFILE (snapshot saved).")
            : loc.GetStringOrFallback("Terminal_Status_ProfileWritten", "Wrote WinRack's managed block to PowerShell $PROFILE (snapshot saved).");

        if (outcome.SkippedDuplicateComponents.Count > 0)
        {
            var skipped = string.Join(", ", outcome.SkippedDuplicateComponents);
            var skippedNote = loc.FormatOrFallback(
                "Terminal_Status_ProfileSkippedDuplicates",
                $"Skipped components already configured outside the fence: {skipped}.",
                skipped);
            baseMessage = $"{baseMessage} {skippedNote}";
        }

        if (!string.IsNullOrWhiteSpace(outcome.WarningMessage))
        {
            baseMessage = $"{baseMessage} {outcome.WarningMessage}";
        }

        return baseMessage;
    }

    private void NotifyActionStates()
    {
        OnPropertyChanged(nameof(HasAnyProfileComponentSelected));
        OnPropertyChanged(nameof(CanWriteManagedProfile));
        OnPropertyChanged(nameof(CanRemoveManagedProfile));
        OnPropertyChanged(nameof(CanApplyStarshipPreset));
        OnPropertyChanged(nameof(CanBootstrapWithWinGet));
        BootstrapWindowsTerminalCommand.NotifyCanExecuteChanged();
        BootstrapPowerShell7Command.NotifyCanExecuteChanged();
        SavePowerShellEnvSettingsCommand.NotifyCanExecuteChanged();
        InstallKitItemCommand.NotifyCanExecuteChanged();
        InstallMissingKitCommand.NotifyCanExecuteChanged();
        ApplyStarshipPresetCommand.NotifyCanExecuteChanged();
        WriteManagedProfileCommand.NotifyCanExecuteChanged();
        RemoveManagedProfileCommand.NotifyCanExecuteChanged();
    }

    private static string ResolveWtBadge(TerminalInfraSnapshot snapshot, ILocalizationService loc)
    {
        if (!snapshot.WindowsTerminalInstalled)
        {
            return loc.GetStringOrFallback("Terminal_Badge_WtMissing", "wt.exe not detected");
        }

        return snapshot.IsDefaultTerminalConfigured
            ? loc.GetStringOrFallback("Terminal_Badge_WtDefault", "Installed · Default terminal")
            : loc.GetStringOrFallback("Terminal_Badge_WtInstalled", "Installed");
    }

    private static string ResolvePwshBadge(TerminalInfraSnapshot snapshot, ILocalizationService loc)
    {
        if (!snapshot.PowerShell7Installed)
        {
            return loc.GetStringOrFallback("Terminal_Badge_PwshMissing", "PowerShell 5.1 only");
        }

        var versionPart = string.IsNullOrWhiteSpace(snapshot.PowerShell7Version)
            ? "7+"
            : $"v{snapshot.PowerShell7Version}";
        if (snapshot.IsPowerShell7ScoopManaged)
        {
            return $"{versionPart} · Scoop";
        }

        return versionPart;
    }

    private static string ResolveKitDescription(string packageName, ILocalizationService loc)
        => KitDescriptionResources.TryGetValue(packageName, out var entry)
            ? loc.GetStringOrFallback(entry.ResourceKey, entry.Fallback)
            : packageName;

    private static string ResolveKitStatusText(TerminalKitComponentStatus comp, ILocalizationService loc)
    {
        if (!comp.IsInstalled)
        {
            return loc.GetStringOrFallback("Terminal_Kit_NotInstalled", "Not installed");
        }

        return string.IsNullOrWhiteSpace(comp.InstalledVersion)
            ? loc.GetStringOrFallback("Terminal_Kit_Installed", "Installed")
            : $"v{comp.InstalledVersion}";
    }

    private static string DescribeSelectedComponents(ProfileSnippetSelection selection)
    {
        var names = new List<string>(4);
        if (selection.IncludePsReadLine)
        {
            names.Add("PSReadLine");
        }

        if (selection.IncludeStarship)
        {
            names.Add("Starship");
        }

        if (selection.IncludeVfox)
        {
            names.Add("vfox");
        }

        if (selection.IncludeZoxide)
        {
            names.Add("zoxide");
        }

        return string.Join(" → ", names);
    }

    private static string BuildMicrosoftStoreUrl(string productId)
        => new UriBuilder(Uri.UriSchemeHttps, "apps.microsoft.com", -1, $"/detail/{productId}").Uri.AbsoluteUri;

    private string ResolveStarshipConfigPathDisplay()
    {
        if (_starshipPresetApplier is StarshipPresetApplier concrete &&
            concrete.TryResolveConfigPath(out var resolvedPath))
        {
            return resolvedPath;
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrWhiteSpace(userProfile)
            ? "~/.config/starship.toml"
            : Path.Combine(userProfile, ".config", "starship.toml");
    }
}
