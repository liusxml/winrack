using System.Collections.Frozen;
using System.Collections.ObjectModel;
using System.Globalization;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Orchestration.Bootstrap;
using ChonkyBird.WinRack.Core.Orchestration.Terminal;
using ChonkyBird.WinRack.Core.Scoop.Checkup.Rules;
using ChonkyBird.WinRack.Core.Scoop.Paths;
using ChonkyBird.WinRack.Core.Vfox.Paths;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;
using ChonkyBird.WinRack.Presentation.ViewModels.Terminal;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ChonkyBird.WinRack.Presentation.ViewModels.Onboarding;

/// <summary>
/// ViewModel orchestrating WinRack's embedded four-step per-software initialization wizard inside <c>MainWindow</c>,
/// covering Scoop directories, baselines, and download proxy (Step 1), <c>vfox</c> runtime setup and <c>$PROFILE</c>
/// activation (Step 2), terminal tools, optional 5-item enhancements, and terminal <c>$PROFILE</c> integration (Step 3),
/// and Win+R launcher registration plus execution (Step 4).
/// </summary>
public sealed partial class OnboardingViewModel : ObservableObject, IDisposable
{
    /// <summary>
    /// Maximum number of streaming output lines retained in <see cref="OutputLines"/>.
    /// </summary>
    public const int MaxOutputLines = 500;

    private static readonly string RecommendedDriveRoot = "D:" + Path.DirectorySeparatorChar;

    /// <summary>
    /// Recommended non-C-drive Scoop user directory prefilled when local fixed NTFS <c>D:\</c> is present and Scoop is not yet installed.
    /// </summary>
    public static readonly string RecommendedDriveDScoopDir = Path.Combine(RecommendedDriveRoot, "Applications", "Scoop");

    /// <summary>
    /// Recommended non-C-drive Scoop global directory prefilled when local fixed NTFS <c>D:\</c> is present and Scoop is not yet installed.
    /// </summary>
    public static readonly string RecommendedDriveDScoopGlobalDir = Path.Combine(RecommendedDriveRoot, "Applications", "ScoopGlobal");

    /// <summary>
    /// Recommended non-C-drive <c>vfox</c> SDK directory prefilled when local fixed NTFS <c>D:\</c> is present and <c>vfox</c> is not yet installed.
    /// </summary>
    public static readonly string RecommendedDriveDVfoxSdkPath = Path.Combine(RecommendedDriveRoot, "Applications", "vfox-sdks");

    /// <summary>
    /// Official WinGet command line for installing Microsoft Windows Terminal.
    /// </summary>
    public const string WindowsTerminalWinGetCommandText =
        "winget install --id Microsoft.WindowsTerminal -e --source winget";

    /// <summary>
    /// Official WinGet command line for installing PowerShell 7.
    /// </summary>
    public const string PowerShell7WinGetCommandText =
        "winget install --id Microsoft.PowerShell -e --source winget";

    private const string WindowsTerminalStoreProductId = "9N0DX20HK701";
    private const string PowerShell7StoreProductId = "9MZ1SNWT0N5D";

    private static readonly string[] SocksPrefixes = ["socks4://", "socks4a://", "socks5://", "socks5h://"];

    private readonly IBootstrapOrchestrator _bootstrapOrchestrator;
    private readonly WinRackSettingsStore _settingsStore;
    private readonly ErrorCodeLocalizer _errorCodeLocalizer;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly TaskDrawerViewModel? _taskDrawer;
    private readonly INavigationService? _navigationService;
    private readonly IScoopPathResolver? _scoopPathResolver;
    private readonly IVfoxPathResolver? _vfoxPathResolver;
    private readonly ITerminalInfraInspector? _terminalInfraInspector;
    private readonly IManagedProfileWriter? _managedProfileWriter;
    private readonly IFilePickerService? _filePickerService;
    private readonly IClipboardService? _clipboardService;
    private readonly IShellLauncher? _shellLauncher;
    private readonly IDialogService? _dialogService;
    private readonly Func<string, (bool IsFixed, string? DriveFormat)>? _driveInspector;
    private readonly Lock _runSync = new();
    private readonly bool _isInitializing;

    private CancellationTokenSource? _activeRunCts;
    private IReadOnlyList<string> _detectedExternalProfileComponents = [];
    private PowerShellExecutionPolicyStatus _profileExecutionPolicyStatus = PowerShellExecutionPolicyStatus.Unknown;
    private ProfileSnippetSelection? _lastWrittenProfileSelection;
    private bool _hasAutoPrefilledDirectories;
    private bool _disposed;

    /// <summary>
    /// Initializes a new <see cref="OnboardingViewModel"/>.
    /// </summary>
    /// <param name="bootstrapOrchestrator">Core four-step onboarding bootstrap orchestrator.</param>
    /// <param name="settingsStore">Settings persistence store recording onboarding completion.</param>
    /// <param name="errorCodeLocalizer">Error code and UI localization helper.</param>
    /// <param name="uiDispatcher">UI thread dispatcher.</param>
    /// <param name="taskDrawer">Optional shared drawer tracker registering active setup writes for window-close protection.</param>
    /// <param name="navigationService">Optional navigation service used to return cleanly to the workbench.</param>
    /// <param name="scoopPathResolver">Optional Scoop root resolver used to detect pre-existing Scoop installations.</param>
    /// <param name="vfoxPathResolver">Optional <c>vfox</c> resolver used to detect pre-existing <c>vfox</c> installations.</param>
    /// <param name="terminalInfraInspector">Optional GUI terminal infrastructure inspector.</param>
    /// <param name="managedProfileWriter">Optional GUI PowerShell <c>$PROFILE</c> managed-block inspector and writer.</param>
    /// <param name="filePickerService">Optional desktop folder picker service.</param>
    /// <param name="clipboardService">Optional clipboard service.</param>
    /// <param name="shellLauncher">Optional desktop URL and file launcher.</param>
    /// <param name="dialogService">Optional desktop modal dialog service.</param>
    /// <param name="driveInspector">Optional drive format inspector seam for deterministic NTFS validation testing.</param>
    public OnboardingViewModel(
        IBootstrapOrchestrator bootstrapOrchestrator,
        WinRackSettingsStore settingsStore,
        ErrorCodeLocalizer errorCodeLocalizer,
        IUiDispatcher uiDispatcher,
        TaskDrawerViewModel? taskDrawer = null,
        INavigationService? navigationService = null,
        IScoopPathResolver? scoopPathResolver = null,
        IVfoxPathResolver? vfoxPathResolver = null,
        ITerminalInfraInspector? terminalInfraInspector = null,
        IManagedProfileWriter? managedProfileWriter = null,
        IFilePickerService? filePickerService = null,
        IClipboardService? clipboardService = null,
        IShellLauncher? shellLauncher = null,
        IDialogService? dialogService = null,
        Func<string, (bool IsFixed, string? DriveFormat)>? driveInspector = null)
    {
        ArgumentNullException.ThrowIfNull(bootstrapOrchestrator);
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(errorCodeLocalizer);
        ArgumentNullException.ThrowIfNull(uiDispatcher);

        _bootstrapOrchestrator = bootstrapOrchestrator;
        _settingsStore = settingsStore;
        _errorCodeLocalizer = errorCodeLocalizer;
        _uiDispatcher = uiDispatcher;
        _taskDrawer = taskDrawer;
        _navigationService = navigationService;
        _scoopPathResolver = scoopPathResolver;
        _vfoxPathResolver = vfoxPathResolver;
        _terminalInfraInspector = terminalInfraInspector;
        _managedProfileWriter = managedProfileWriter;
        _filePickerService = filePickerService;
        _clipboardService = clipboardService;
        _shellLauncher = shellLauncher;
        _dialogService = dialogService;
        _driveInspector = driveInspector;

        _isInitializing = true;
        IsFullScreenColdStart = true;
        ActiveStepIndex = 1;
        TransientProxyUrl = null;
        SaveProxyAsUnified = true;
        CustomScoopDir = null;
        CustomScoopGlobalDir = null;
        InstallScoopIfMissing = true;
        EnableLongPaths = true;
        EnableDeveloperMode = true;
        InstallGitIfMissing = true;
        ApplyAria2Baseline = true;
        ApplyExtractToolsBaseline = true;
        ApplyExtrasBucketBaseline = true;
        ApplyScoopPolishBaseline = true;
        EnableVfox = true;
        InstallVfoxIfMissing = true;
        UpgradeOutdatedVfox = true;
        CustomVfoxSdkPath = null;
        DisableVfoxLegacyVersionFile = true;
        EnableVfoxDiagnosticsOnUse = true;
        RegisterRunPath = true;
        RegisterClassicContextMenu = true;
        InstallKitStarship = false;
        InstallKitZoxide = false;
        InstallKitFzf = false;
        InstallKitBat = false;
        InstallKitNerdFont = false;
        AutoWriteVfoxProfile = true;
        AutoWriteTerminalProfile = true;
        IsRunning = false;
        IsBootstrappingTerminal = false;
        HasCompleted = false;
        Succeeded = false;
        CompletedWithDegradations = false;
        ManagedProfileWritten = false;
        UnifiedProxySynced = false;
        CurrentStep = BootstrapStepKind.ProxySetup;
        CurrentStepMessage = null;
        StatusBanner = null;
        ErrorBanner = null;
        ScoopDirError = null;
        ScoopGlobalDirError = null;
        VfoxSdkPathError = null;
        WindowsTerminalInstalled = false;
        PowerShell7Installed = false;
        PowerShell7Version = null;
        WinGetAvailable = false;
        ProfilePath = null;
        ProfileManagedBlockExists = false;
        AppliedManagedProfileBlock = null;
        _isInitializing = false;
    }

    /// <summary>
    /// Occurs when onboarding finishes or is skipped so hosts may close or transition back to the workbench.
    /// </summary>
    public event EventHandler? CloseRequested;

    /// <summary>
    /// Occurs after <see cref="IBootstrapOrchestrator.ExecuteAsync"/> finishes and yields a structured report.
    /// </summary>
    public event EventHandler<BootstrapReport>? BootstrapCompleted;

    /// <summary>
    /// Gets the ordered execution results for completed bootstrap steps.
    /// </summary>
    public ObservableCollection<BootstrapStepResult> StepResults { get; } = [];

    /// <summary>
    /// Gets non-fatal warnings and remediation guidance emitted during bootstrap.
    /// </summary>
    public ObservableCollection<BootstrapWarning> Warnings { get; } = [];

    /// <summary>
    /// Gets bounded, ANSI-stripped, secret-redacted streaming log lines from bootstrap tools.
    /// </summary>
    public ObservableCollection<string> OutputLines { get; } = [];

    /// <summary>
    /// Gets or sets whether onboarding is running in initial full-screen cold-start mode (hiding shell chrome).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRerunMode))]
    public partial bool IsFullScreenColdStart { get; set; }

    /// <summary>
    /// Gets a value indicating whether onboarding was re-opened from Settings with a return-to-workbench button.
    /// </summary>
    public bool IsRerunMode => !IsFullScreenColdStart;

    /// <summary>
    /// Gets or sets the active wizard step index (<c>1</c> to <c>4</c>).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStep1))]
    [NotifyPropertyChangedFor(nameof(IsStep2))]
    [NotifyPropertyChangedFor(nameof(IsStep3))]
    [NotifyPropertyChangedFor(nameof(IsStep4))]
    [NotifyPropertyChangedFor(nameof(IsStep1Done))]
    [NotifyPropertyChangedFor(nameof(IsStep2Done))]
    [NotifyPropertyChangedFor(nameof(IsStep3Done))]
    [NotifyPropertyChangedFor(nameof(IsStep4SetupView))]
    [NotifyPropertyChangedFor(nameof(IsStep4ExecutionView))]
    [NotifyPropertyChangedFor(nameof(CanGoNextStep))]
    [NotifyPropertyChangedFor(nameof(CanGoPreviousStep))]
    [NotifyCanExecuteChangedFor(nameof(NextStepCommand))]
    [NotifyCanExecuteChangedFor(nameof(PreviousStepCommand))]
    public partial int ActiveStepIndex { get; set; }

    /// <summary>
    /// Gets or sets whether Windows Terminal was detected on the local system.
    /// </summary>
    [ObservableProperty]
    public partial bool WindowsTerminalInstalled { get; set; }

    /// <summary>
    /// Gets or sets whether PowerShell 7 (<c>pwsh.exe</c>) was detected on the local system.
    /// </summary>
    [ObservableProperty]
    public partial bool PowerShell7Installed { get; set; }

    /// <summary>
    /// Gets or sets the detected PowerShell 7 version text, if installed.
    /// </summary>
    [ObservableProperty]
    public partial string? PowerShell7Version { get; set; }

    /// <summary>
    /// Gets or sets whether <c>winget.exe</c> is available for allowlisted terminal bootstrap.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(BootstrapWindowsTerminalWithWinGetCommand))]
    [NotifyCanExecuteChangedFor(nameof(BootstrapPowerShell7WithWinGetCommand))]
    public partial bool WinGetAvailable { get; set; }

    /// <summary>
    /// Gets or sets whether an allowlisted WinGet terminal bootstrap is currently running.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(BootstrapWindowsTerminalWithWinGetCommand))]
    [NotifyCanExecuteChangedFor(nameof(BootstrapPowerShell7WithWinGetCommand))]
    public partial bool IsBootstrappingTerminal { get; set; }

    /// <summary>
    /// Gets or sets an optional proxy URI applied to bootstrap environment variables and optionally persisted via DPAPI.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTransientProxy))]
    [NotifyPropertyChangedFor(nameof(IsSocksProxyWarningVisible))]
    public partial string? TransientProxyUrl { get; set; }

    /// <summary>
    /// Gets or sets whether a non-empty <see cref="TransientProxyUrl"/> should also be saved as WinRack's unified proxy
    /// and synchronized to Scoop and <c>vfox</c>.
    /// </summary>
    [ObservableProperty]
    public partial bool SaveProxyAsUnified { get; set; }

    /// <summary>
    /// Gets or sets an optional custom Scoop user directory (empty uses official <c>%USERPROFILE%\scoop</c>).
    /// </summary>
    [ObservableProperty]
    public partial string? CustomScoopDir { get; set; }

    /// <summary>
    /// Gets or sets an optional custom Scoop global directory (empty uses official <c>C:\ProgramData\scoop</c>).
    /// </summary>
    [ObservableProperty]
    public partial string? CustomScoopGlobalDir { get; set; }

    /// <summary>
    /// Gets or sets whether missing Scoop should be installed automatically via <c>get.scoop.sh</c>.
    /// </summary>
    [ObservableProperty]
    public partial bool InstallScoopIfMissing { get; set; }

    /// <summary>
    /// Gets or sets whether WinRack should request UAC to enable Windows Long Paths.
    /// </summary>
    [ObservableProperty]
    public partial bool EnableLongPaths { get; set; }

    /// <summary>
    /// Gets or sets whether WinRack should request UAC to enable Windows Developer Mode.
    /// </summary>
    [ObservableProperty]
    public partial bool EnableDeveloperMode { get; set; }

    /// <summary>
    /// Gets or sets whether missing <c>git</c> should be installed from <c>main/git</c> via Scoop.
    /// </summary>
    [ObservableProperty]
    public partial bool InstallGitIfMissing { get; set; }

    /// <summary>
    /// Gets or sets whether the <c>baseline.aria2</c> Scoop optimization rule is applied.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ApplyScoopDownloadBaselines))]
    public partial bool ApplyAria2Baseline { get; set; }

    /// <summary>
    /// Gets or sets whether the <c>baseline.extract-tools</c> Scoop optimization rule is applied.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ApplyScoopDownloadBaselines))]
    public partial bool ApplyExtractToolsBaseline { get; set; }

    /// <summary>
    /// Gets or sets whether the <c>baseline.extras-bucket</c> Scoop optimization rule is applied.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ApplyScoopDownloadBaselines))]
    public partial bool ApplyExtrasBucketBaseline { get; set; }

    /// <summary>
    /// Gets or sets whether the <c>baseline.scoop-polish</c> rule (<c>use_isolated_path</c>, <c>use_sqlite_cache</c>,
    /// <c>show_update_log=false</c>) is applied.
    /// </summary>
    [ObservableProperty]
    public partial bool ApplyScoopPolishBaseline { get; set; }

    /// <summary>
    /// Gets or sets the master toggle controlling whether <c>vfox</c> runtime setup runs during onboarding.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AutoWriteManagedProfile))]
    [NotifyPropertyChangedFor(nameof(ShowManagedProfileCard))]
    [NotifyPropertyChangedFor(nameof(HasHookableProfileComponents))]
    [NotifyPropertyChangedFor(nameof(ManagedProfilePreviewSnippet))]
    [NotifyPropertyChangedFor(nameof(ManualProfileFallbackSnippet))]
    [NotifyPropertyChangedFor(nameof(CompletedProfilePreviewSnippet))]
    [NotifyPropertyChangedFor(nameof(ManagedProfileComponentsSummary))]
    [NotifyPropertyChangedFor(nameof(ShowPostCompletionProfileAutoCard))]
    [NotifyPropertyChangedFor(nameof(ShowPostCompletionProfileManualCard))]
    public partial bool EnableVfox { get; set; }

    /// <summary>
    /// Gets or sets whether missing <c>vfox</c> should be installed idempotently via Scoop when <see cref="EnableVfox"/> is enabled.
    /// </summary>
    [ObservableProperty]
    public partial bool InstallVfoxIfMissing { get; set; }

    /// <summary>
    /// Gets or sets whether an outdated Scoop-managed <c>vfox (&lt; 1.1.0)</c> should be upgraded automatically.
    /// </summary>
    [ObservableProperty]
    public partial bool UpgradeOutdatedVfox { get; set; }

    /// <summary>
    /// Gets or sets an optional custom <c>vfox</c> SDK storage directory (empty uses official <c>%USERPROFILE%\.vfox\sdks</c>).
    /// </summary>
    [ObservableProperty]
    public partial string? CustomVfoxSdkPath { get; set; }

    /// <summary>
    /// Gets or sets whether <c>legacyVersionFile.enable</c> should be set to <c>false</c> for faster directory transitions.
    /// </summary>
    [ObservableProperty]
    public partial bool DisableVfoxLegacyVersionFile { get; set; }

    /// <summary>
    /// Gets or sets whether <c>diagnostics.onUse</c> lightweight PATH shadow checks should be enabled.
    /// </summary>
    [ObservableProperty]
    public partial bool EnableVfoxDiagnosticsOnUse { get; set; }

    /// <summary>
    /// Gets or sets whether WinRack's <c>run/</c> directory should be registered on user <c>PATH</c> for Win+R launching.
    /// </summary>
    [ObservableProperty]
    public partial bool RegisterRunPath { get; set; }

    /// <summary>
    /// Gets or sets whether the single-select classic Explorer context menu (<c>AddToWinRack</c>) should be registered.
    /// </summary>
    [ObservableProperty]
    public partial bool RegisterClassicContextMenu { get; set; }

    /// <summary>
    /// Gets or sets whether optional <c>starship</c> prompt is selected for installation.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedKitCount))]
    [NotifyPropertyChangedFor(nameof(AreAllKitItemsSelected))]
    [NotifyPropertyChangedFor(nameof(HasHookableProfileComponents))]
    [NotifyPropertyChangedFor(nameof(TerminalProfileComponentsSummary))]
    [NotifyPropertyChangedFor(nameof(ManagedProfilePreviewSnippet))]
    [NotifyPropertyChangedFor(nameof(ManualProfileFallbackSnippet))]
    [NotifyPropertyChangedFor(nameof(CompletedProfilePreviewSnippet))]
    [NotifyPropertyChangedFor(nameof(ManagedProfileComponentsSummary))]
    [NotifyPropertyChangedFor(nameof(ShowPostCompletionProfileAutoCard))]
    [NotifyPropertyChangedFor(nameof(ShowPostCompletionProfileManualCard))]
    public partial bool InstallKitStarship { get; set; }

    /// <summary>
    /// Gets or sets whether optional <c>zoxide</c> smart directory jumper is selected for installation.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedKitCount))]
    [NotifyPropertyChangedFor(nameof(AreAllKitItemsSelected))]
    [NotifyPropertyChangedFor(nameof(HasHookableProfileComponents))]
    [NotifyPropertyChangedFor(nameof(TerminalProfileComponentsSummary))]
    [NotifyPropertyChangedFor(nameof(ManagedProfilePreviewSnippet))]
    [NotifyPropertyChangedFor(nameof(ManualProfileFallbackSnippet))]
    [NotifyPropertyChangedFor(nameof(CompletedProfilePreviewSnippet))]
    [NotifyPropertyChangedFor(nameof(ManagedProfileComponentsSummary))]
    [NotifyPropertyChangedFor(nameof(ShowPostCompletionProfileAutoCard))]
    [NotifyPropertyChangedFor(nameof(ShowPostCompletionProfileManualCard))]
    public partial bool InstallKitZoxide { get; set; }

    /// <summary>
    /// Gets or sets whether optional <c>fzf</c> fuzzy finder is selected for installation.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedKitCount))]
    [NotifyPropertyChangedFor(nameof(AreAllKitItemsSelected))]
    public partial bool InstallKitFzf { get; set; }

    /// <summary>
    /// Gets or sets whether optional <c>bat</c> syntax-highlighted viewer is selected for installation.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedKitCount))]
    [NotifyPropertyChangedFor(nameof(AreAllKitItemsSelected))]
    public partial bool InstallKitBat { get; set; }

    /// <summary>
    /// Gets or sets whether optional <c>JetBrainsMono-NF</c> Nerd Font is selected for installation.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedKitCount))]
    [NotifyPropertyChangedFor(nameof(AreAllKitItemsSelected))]
    public partial bool InstallKitNerdFont { get; set; }

    /// <summary>
    /// Gets or sets whether Step 2 should include <c>vfox activate pwsh</c> in WinRack's managed PowerShell <c>$PROFILE</c> block
    /// when <see cref="EnableVfox"/> is enabled.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AutoWriteManagedProfile))]
    [NotifyPropertyChangedFor(nameof(ShowManagedProfileCard))]
    [NotifyPropertyChangedFor(nameof(ManagedProfilePreviewSnippet))]
    [NotifyPropertyChangedFor(nameof(CompletedProfilePreviewSnippet))]
    [NotifyPropertyChangedFor(nameof(ManagedProfileComponentsSummary))]
    [NotifyPropertyChangedFor(nameof(ShowPostCompletionProfileAutoCard))]
    public partial bool AutoWriteVfoxProfile { get; set; }

    /// <summary>
    /// Gets or sets whether Step 3 should include terminal integration (<c>PSReadLine</c>, plus selected <c>starship</c>
    /// and <c>zoxide</c>) in WinRack's managed PowerShell <c>$PROFILE</c> block.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AutoWriteManagedProfile))]
    [NotifyPropertyChangedFor(nameof(ShowManagedProfileCard))]
    [NotifyPropertyChangedFor(nameof(ManagedProfilePreviewSnippet))]
    [NotifyPropertyChangedFor(nameof(CompletedProfilePreviewSnippet))]
    [NotifyPropertyChangedFor(nameof(ManagedProfileComponentsSummary))]
    [NotifyPropertyChangedFor(nameof(ShowPostCompletionProfileAutoCard))]
    public partial bool AutoWriteTerminalProfile { get; set; }

    /// <summary>
    /// Gets or sets the resolved local PowerShell <c>$PROFILE</c> path for preview and file-open actions.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenProfileFileCommand))]
    public partial string? ProfilePath { get; set; }

    /// <summary>
    /// Gets or sets whether WinRack's managed block was already present in <c>$PROFILE</c> on inspection.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPostCompletionProfileAutoCard))]
    [NotifyPropertyChangedFor(nameof(ShowPostCompletionProfileManualCard))]
    public partial bool ProfileManagedBlockExists { get; set; }

    /// <summary>
    /// Gets or sets the exact fenced managed block currently present in <c>$PROFILE</c> after inspection or write.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CompletedProfilePreviewSnippet))]
    [NotifyPropertyChangedFor(nameof(ShowPostCompletionProfileManualCard))]
    [NotifyPropertyChangedFor(nameof(ManualProfileFallbackSnippet))]
    public partial string? AppliedManagedProfileBlock { get; set; }

    /// <summary>
    /// Gets or sets the live directory validation error for <see cref="CustomScoopDir"/>.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStep1ValidationError))]
    [NotifyPropertyChangedFor(nameof(HasDirectoryValidationError))]
    [NotifyPropertyChangedFor(nameof(CanGoNextStep))]
    [NotifyPropertyChangedFor(nameof(CanStartBootstrap))]
    [NotifyCanExecuteChangedFor(nameof(NextStepCommand))]
    [NotifyCanExecuteChangedFor(nameof(StartBootstrapCommand))]
    public partial string? ScoopDirError { get; set; }

    /// <summary>
    /// Gets or sets the live directory validation error for <see cref="CustomScoopGlobalDir"/>.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStep1ValidationError))]
    [NotifyPropertyChangedFor(nameof(HasDirectoryValidationError))]
    [NotifyPropertyChangedFor(nameof(CanGoNextStep))]
    [NotifyPropertyChangedFor(nameof(CanStartBootstrap))]
    [NotifyCanExecuteChangedFor(nameof(NextStepCommand))]
    [NotifyCanExecuteChangedFor(nameof(StartBootstrapCommand))]
    public partial string? ScoopGlobalDirError { get; set; }

    /// <summary>
    /// Gets or sets the live directory validation error for <see cref="CustomVfoxSdkPath"/>.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStep2ValidationError))]
    [NotifyPropertyChangedFor(nameof(HasDirectoryValidationError))]
    [NotifyPropertyChangedFor(nameof(CanGoNextStep))]
    [NotifyPropertyChangedFor(nameof(CanStartBootstrap))]
    [NotifyCanExecuteChangedFor(nameof(NextStepCommand))]
    [NotifyCanExecuteChangedFor(nameof(StartBootstrapCommand))]
    public partial string? VfoxSdkPathError { get; set; }

    /// <summary>
    /// Gets a value indicating whether bootstrap or settings persistence is currently running.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStep4SetupView))]
    [NotifyPropertyChangedFor(nameof(IsStep4ExecutionView))]
    public partial bool IsRunning { get; set; }

    /// <summary>
    /// Gets a value indicating whether a bootstrap execution finished and populated <see cref="StepResults"/>.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCleanSuccess))]
    [NotifyPropertyChangedFor(nameof(IsDegradedSuccess))]
    [NotifyPropertyChangedFor(nameof(IsStep4SetupView))]
    [NotifyPropertyChangedFor(nameof(IsStep4ExecutionView))]
    [NotifyPropertyChangedFor(nameof(ShowPostCompletionProfileAutoCard))]
    [NotifyPropertyChangedFor(nameof(ShowPostCompletionProfileManualCard))]
    public partial bool HasCompleted { get; set; }

    /// <summary>
    /// Gets a value indicating whether onboarding succeeded (possibly with degradations).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCleanSuccess))]
    [NotifyPropertyChangedFor(nameof(IsDegradedSuccess))]
    [NotifyPropertyChangedFor(nameof(ShowPostCompletionProfileAutoCard))]
    [NotifyPropertyChangedFor(nameof(ShowPostCompletionProfileManualCard))]
    public partial bool Succeeded { get; set; }

    /// <summary>
    /// Gets a value indicating whether onboarding completed with non-fatal degradations.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCleanSuccess))]
    [NotifyPropertyChangedFor(nameof(IsDegradedSuccess))]
    public partial bool CompletedWithDegradations { get; set; }

    /// <summary>
    /// Gets or sets whether WinRack's fenced <c>$PROFILE</c> block was written during onboarding.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPostCompletionProfileAutoCard))]
    [NotifyPropertyChangedFor(nameof(ShowPostCompletionProfileManualCard))]
    [NotifyPropertyChangedFor(nameof(ManualProfileFallbackSnippet))]
    public partial bool ManagedProfileWritten { get; set; }

    /// <summary>
    /// Gets or sets whether the unified proxy was saved and synchronized during onboarding.
    /// </summary>
    [ObservableProperty]
    public partial bool UnifiedProxySynced { get; set; }

    /// <summary>
    /// Gets the currently executing or most recently reported <see cref="BootstrapStepKind"/>.
    /// </summary>
    [ObservableProperty]
    public partial BootstrapStepKind CurrentStep { get; set; }

    /// <summary>
    /// Gets the latest sanitized live status message for the active step.
    /// </summary>
    [ObservableProperty]
    public partial string? CurrentStepMessage { get; set; }

    /// <summary>
    /// Gets the localized completion banner message when onboarding finishes cleanly or with degradations.
    /// </summary>
    [ObservableProperty]
    public partial string? StatusBanner { get; set; }

    /// <summary>
    /// Gets a localized error message when bootstrap validation, execution, cancellation, or skip fails.
    /// </summary>
    [ObservableProperty]
    public partial string? ErrorBanner { get; set; }

    /// <summary>
    /// Gets or sets the combined Step 1 download acceleration, extract-tools, and extras-bucket toggle.
    /// </summary>
    public bool ApplyScoopDownloadBaselines
    {
        get => ApplyAria2Baseline || ApplyExtractToolsBaseline || ApplyExtrasBucketBaseline;
        set
        {
            ApplyAria2Baseline = value;
            ApplyExtractToolsBaseline = value;
            ApplyExtrasBucketBaseline = value;
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// Gets or sets whether any PowerShell <c>$PROFILE</c> integration (<c>vfox</c> in Step 2 or terminal tools in Step 3)
    /// is selected for automatic fenced-block writing during onboarding.
    /// </summary>
    public bool AutoWriteManagedProfile
    {
        get => (EnableVfox && AutoWriteVfoxProfile) || AutoWriteTerminalProfile;
        set
        {
            AutoWriteVfoxProfile = value;
            AutoWriteTerminalProfile = value;
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// Gets a value indicating whether Step 1 (Scoop Apps &amp; Proxy) is currently active.
    /// </summary>
    public bool IsStep1 => ActiveStepIndex == 1;

    /// <summary>
    /// Gets a value indicating whether Step 2 (<c>vfox</c> SDK Runtime) is currently active.
    /// </summary>
    public bool IsStep2 => ActiveStepIndex == 2;

    /// <summary>
    /// Gets a value indicating whether Step 3 (Terminal Tools &amp; Optional Enhancements) is currently active.
    /// </summary>
    public bool IsStep3 => ActiveStepIndex == 3;

    /// <summary>
    /// Gets a value indicating whether Step 4 (Quick Launch &amp; Finish) is currently active.
    /// </summary>
    public bool IsStep4 => ActiveStepIndex == 4;

    /// <summary>
    /// Gets a value indicating whether Step 1 has been passed.
    /// </summary>
    public bool IsStep1Done => ActiveStepIndex > 1;

    /// <summary>
    /// Gets a value indicating whether Step 2 has been passed.
    /// </summary>
    public bool IsStep2Done => ActiveStepIndex > 2;

    /// <summary>
    /// Gets a value indicating whether Step 3 has been passed.
    /// </summary>
    public bool IsStep3Done => ActiveStepIndex > 3;

    /// <summary>
    /// Gets a value indicating whether Step 4 is showing pre-execution setup options.
    /// </summary>
    public bool IsStep4SetupView => ActiveStepIndex == 4 && !IsRunning && !HasCompleted;

    /// <summary>
    /// Gets a value indicating whether Step 4 is showing live execution progress or completion summary.
    /// </summary>
    public bool IsStep4ExecutionView => ActiveStepIndex == 4 && (IsRunning || HasCompleted);

    /// <summary>
    /// Gets a value indicating whether a non-empty proxy address is currently entered.
    /// </summary>
    public bool HasTransientProxy => !string.IsNullOrWhiteSpace(TransientProxyUrl);

    /// <summary>
    /// Gets a value indicating whether the entered proxy URI uses a SOCKS scheme that Scoop/aria2 do not natively support.
    /// </summary>
    public bool IsSocksProxyWarningVisible
    {
        get
        {
            if (string.IsNullOrWhiteSpace(TransientProxyUrl))
            {
                return false;
            }

            var trimmed = TransientProxyUrl.Trim();
            return SocksPrefixes.Any(prefix => trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>
    /// Gets the count of currently selected optional terminal productivity kit items (<c>0..5</c>).
    /// </summary>
    public int SelectedKitCount
        => (InstallKitStarship ? 1 : 0) +
           (InstallKitZoxide ? 1 : 0) +
           (InstallKitFzf ? 1 : 0) +
           (InstallKitBat ? 1 : 0) +
           (InstallKitNerdFont ? 1 : 0);

    /// <summary>
    /// Gets a value indicating whether all five optional terminal kit items are selected.
    /// </summary>
    public bool AreAllKitItemsSelected => SelectedKitCount == 5;

    /// <summary>
    /// Gets a value indicating whether at least one external tool benefiting from PowerShell <c>$PROFILE</c> activation
    /// (<c>vfox</c>, <c>starship</c>, or <c>zoxide</c>) is selected.
    /// </summary>
    public bool HasHookableProfileComponents => EnableVfox || InstallKitStarship || InstallKitZoxide;

    /// <summary>
    /// Gets a value indicating whether Step 4 should display the merged PowerShell <c>$PROFILE</c> preview
    /// because Step 2 (<c>vfox</c>) or Step 3 (terminal tools) opted into automatic <c>$PROFILE</c> integration.
    /// </summary>
    public bool ShowManagedProfileCard => AutoWriteManagedProfile;

    /// <summary>
    /// Gets a value indicating whether the post-completion auto-configured <c>$PROFILE</c> summary card should be displayed.
    /// </summary>
    public bool ShowPostCompletionProfileAutoCard
        => HasCompleted && Succeeded &&
           (ManagedProfileWritten || ((ShowManagedProfileCard || HasHookableProfileComponents) && ProfileManagedBlockExists));

    /// <summary>
    /// Gets a value indicating whether at least one selected hookable tool (<c>vfox</c>, <c>starship</c>, or <c>zoxide</c>)
    /// is not yet present in the managed or external PowerShell <c>$PROFILE</c>.
    /// </summary>
    public bool HasUnwrittenHookableProfileComponents
    {
        get
        {
            if (!HasHookableProfileComponents)
            {
                return false;
            }

            var unwritten = BuildUnwrittenManualProfileSelection();
            return unwritten.IncludeVfox || unwritten.IncludeStarship || unwritten.IncludeZoxide;
        }
    }

    /// <summary>
    /// Gets a value indicating whether the post-completion manual <c>$PROFILE</c> fallback card should be displayed.
    /// </summary>
    public bool ShowPostCompletionProfileManualCard
        => HasCompleted && Succeeded && HasUnwrittenHookableProfileComponents;

    /// <summary>
    /// Gets the live PowerShell <c>$PROFILE</c> fenced-block preview matching the components currently opted into
    /// automatic writing in Step 2 and Step 3.
    /// </summary>
    public string ManagedProfilePreviewSnippet
        => ShowManagedProfileCard
            ? CompositeProfileSnippetGenerator.GenerateManagedBlock(BuildProfileSnippetSelection())
            : string.Empty;

    /// <summary>
    /// Gets the manual fallback PowerShell <c>$PROFILE</c> fenced-block preview covering enabled hookable components
    /// that have not yet been written during setup.
    /// </summary>
    public string ManualProfileFallbackSnippet
    {
        get
        {
            if (!HasHookableProfileComponents)
            {
                return string.Empty;
            }

            var selection = HasCompleted && Succeeded
                ? BuildUnwrittenManualProfileSelection()
                : BuildManualFallbackProfileSelection();
            return HasAnySelection(selection)
                ? CompositeProfileSnippetGenerator.GenerateManagedBlock(selection)
                : string.Empty;
        }
    }

    /// <summary>
    /// Gets the post-completion PowerShell <c>$PROFILE</c> managed block text, preferring the actual block inspected
    /// or written on disk and falling back to <see cref="ManagedProfilePreviewSnippet"/> when unavailable.
    /// </summary>
    public string CompletedProfilePreviewSnippet
        => !string.IsNullOrWhiteSpace(AppliedManagedProfileBlock)
            ? AppliedManagedProfileBlock
            : ManagedProfilePreviewSnippet;

    /// <summary>
    /// Gets a concise label listing the terminal-domain components controlled by Step 3's <c>$PROFILE</c> checkbox.
    /// </summary>
    public string TerminalProfileComponentsSummary
        => FormatComponentsSummary(new ProfileSnippetSelection(
            IncludePsReadLine: true,
            IncludeStarship: InstallKitStarship,
            IncludeVfox: false,
            IncludeZoxide: InstallKitZoxide));

    /// <summary>
    /// Gets a concise label listing the selected components included in <see cref="ManagedProfilePreviewSnippet"/>.
    /// </summary>
    public string ManagedProfileComponentsSummary
        => ShowManagedProfileCard
            ? FormatComponentsSummary(BuildProfileSnippetSelection())
            : string.Empty;

    /// <summary>
    /// Gets a value indicating whether Step 1 Scoop directory fields currently contain a validation error.
    /// </summary>
    public bool HasStep1ValidationError
        => !string.IsNullOrEmpty(ScoopDirError) || !string.IsNullOrEmpty(ScoopGlobalDirError);

    /// <summary>
    /// Gets a value indicating whether Step 2 <c>vfox</c> directory fields currently contain a validation error.
    /// </summary>
    public bool HasStep2ValidationError => !string.IsNullOrEmpty(VfoxSdkPathError);

    /// <summary>
    /// Gets a value indicating whether any custom directory field contains a validation error.
    /// </summary>
    public bool HasDirectoryValidationError => HasStep1ValidationError || HasStep2ValidationError;

    /// <summary>
    /// Gets a value indicating whether onboarding configuration checkboxes and inputs are editable.
    /// </summary>
    public bool CanEditOptions => !IsRunning;

    /// <summary>
    /// Gets a value indicating whether advancing to the next step is currently permitted.
    /// </summary>
    public bool CanGoNextStep
    {
        get
        {
            if (IsRunning || ActiveStepIndex >= 4)
            {
                return false;
            }

            if (ActiveStepIndex == 1 && HasStep1ValidationError)
            {
                return false;
            }

            if (ActiveStepIndex == 2 && HasStep2ValidationError)
            {
                return false;
            }

            return true;
        }
    }

    /// <summary>
    /// Gets a value indicating whether navigating back to the previous step is currently permitted.
    /// </summary>
    public bool CanGoPreviousStep => !IsRunning && ActiveStepIndex > 1;

    /// <summary>
    /// Gets a value indicating whether setup execution may be started right now.
    /// </summary>
    public bool CanStartBootstrap => !IsRunning && !HasDirectoryValidationError;

    /// <summary>
    /// Gets a value indicating whether an active bootstrap run may be cancelled.
    /// </summary>
    public bool CanCancelBootstrap => IsRunning;

    /// <summary>
    /// Gets a value indicating whether onboarding can currently be skipped and persisted.
    /// </summary>
    public bool CanSkipOnboarding => !IsRunning;

    /// <summary>
    /// Gets a value indicating whether any non-fatal warnings were recorded.
    /// </summary>
    public bool HasWarnings => Warnings.Count > 0;

    /// <summary>
    /// Gets a value indicating whether any live output lines have been captured.
    /// </summary>
    public bool HasOutputLines => OutputLines.Count > 0;

    /// <summary>
    /// Gets a value indicating whether onboarding completed cleanly without degradations.
    /// </summary>
    public bool IsCleanSuccess => HasCompleted && Succeeded && !CompletedWithDegradations;

    /// <summary>
    /// Gets a value indicating whether onboarding completed with non-fatal degradations.
    /// </summary>
    public bool IsDegradedSuccess => HasCompleted && Succeeded && CompletedWithDegradations;

    /// <summary>
    /// Applies navigation mode metadata (cold-start full-screen vs. Settings re-run mode).
    /// </summary>
    /// <param name="request">Optional navigation payload.</param>
    public void ApplyNavigationRequest(OnboardingNavigationRequest? request)
    {
        IsFullScreenColdStart = request?.IsFullScreenColdStart ?? true;
    }

    /// <summary>
    /// Loads initial terminal infrastructure readiness, PowerShell <c>$PROFILE</c> metadata, and conditional
    /// local NTFS <c>D:\</c> directory prefills (only when Scoop or <c>vfox</c> is not yet installed).
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Asynchronous completion task.</returns>
    public async Task LoadInitialStateAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }

        TerminalInfraSnapshot? terminalSnapshot = null;
        if (_terminalInfraInspector is not null)
        {
            var inspect = await Task.Run(
                () => _terminalInfraInspector.InspectAsync(cancellationToken).AsTask(),
                cancellationToken).ConfigureAwait(false);
            if (inspect.TryGetSuccess(out var snapshot))
            {
                terminalSnapshot = snapshot;
            }
        }

        ManagedProfileStatus? profileStatus = null;
        if (_managedProfileWriter is not null)
        {
            var profileInspect = await Task.Run(
                () => _managedProfileWriter.InspectAsync(cancellationToken).AsTask(),
                cancellationToken).ConfigureAwait(false);
            if (profileInspect.TryGetSuccess(out var status))
            {
                profileStatus = status;
            }
        }

        var (shouldPrefillScoop, shouldPrefillVfox) = await Task.Run(
            () => EvaluateDirectoryPrefillEligibilityAsync(cancellationToken).AsTask(),
            cancellationToken).ConfigureAwait(false);

        if (_disposed)
        {
            return;
        }

        await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() =>
        {
            if (_disposed)
            {
                return;
            }

            if (terminalSnapshot is not null)
            {
                WindowsTerminalInstalled = terminalSnapshot.WindowsTerminalInstalled;
                PowerShell7Installed = terminalSnapshot.PowerShell7Installed;
                PowerShell7Version = terminalSnapshot.PowerShell7Version;
                WinGetAvailable = terminalSnapshot.WinGetAvailable;
            }

            if (profileStatus is not null)
            {
                ProfilePath = profileStatus.ProfilePath;
                ProfileManagedBlockExists = profileStatus.HasManagedBlock;
                AppliedManagedProfileBlock = profileStatus.ManagedBlockContent;
                _detectedExternalProfileComponents = profileStatus.DetectedExternalComponents;
                _profileExecutionPolicyStatus = profileStatus.ExecutionPolicyStatus;
            }

            if (!_hasAutoPrefilledDirectories)
            {
                _hasAutoPrefilledDirectories = true;
                if (shouldPrefillScoop &&
                    string.IsNullOrWhiteSpace(CustomScoopDir) &&
                    string.IsNullOrWhiteSpace(CustomScoopGlobalDir))
                {
                    CustomScoopDir = RecommendedDriveDScoopDir;
                    CustomScoopGlobalDir = RecommendedDriveDScoopGlobalDir;
                }

                if (shouldPrefillVfox && string.IsNullOrWhiteSpace(CustomVfoxSdkPath))
                {
                    CustomVfoxSdkPath = RecommendedDriveDVfoxSdkPath;
                }
            }

            ValidateDirectories();
        }).ConfigureAwait(false);
    }

    partial void OnIsRunningChanged(bool value)
    {
        _ = value;
        if (!_isInitializing)
        {
            NotifyActionStates();
        }
    }

    partial void OnCustomScoopDirChanged(string? value)
        => HandleDirectoryFieldChanged(nameof(CustomScoopDir), value);

    partial void OnCustomScoopGlobalDirChanged(string? value)
        => HandleDirectoryFieldChanged(nameof(CustomScoopGlobalDir), value);

    partial void OnCustomVfoxSdkPathChanged(string? value)
        => HandleDirectoryFieldChanged(nameof(CustomVfoxSdkPath), value);

    partial void OnEnableVfoxChanged(bool value)
        => HandleDirectoryFieldChanged(nameof(EnableVfox), value ? "true" : "false");

    [RelayCommand(CanExecute = nameof(CanEditOptions))]
    private void GoToStep(int step)
    {
        var clamped = Math.Clamp(step, 1, 4);
        if (clamped > 1 && HasStep1ValidationError)
        {
            return;
        }

        if (clamped > 2 && HasStep2ValidationError)
        {
            return;
        }

        ActiveStepIndex = clamped;
    }

    [RelayCommand(CanExecute = nameof(CanGoNextStep))]
    private void NextStep()
    {
        if (ActiveStepIndex < 4)
        {
            ActiveStepIndex++;
        }
    }

    [RelayCommand(CanExecute = nameof(CanGoPreviousStep))]
    private void PreviousStep()
    {
        if (ActiveStepIndex > 1)
        {
            ActiveStepIndex--;
        }
    }

    [RelayCommand(CanExecute = nameof(CanEditOptions))]
    private void BackToAdjustOptions()
    {
        HasCompleted = false;
        Succeeded = false;
        CompletedWithDegradations = false;
        StatusBanner = null;
        ErrorBanner = null;
    }

    [RelayCommand(CanExecute = nameof(CanEditOptions))]
    private void ToggleAllKitItems()
    {
        var desired = !AreAllKitItemsSelected;
        InstallKitStarship = desired;
        InstallKitZoxide = desired;
        InstallKitFzf = desired;
        InstallKitBat = desired;
        InstallKitNerdFont = desired;
    }

    [RelayCommand(CanExecute = nameof(CanEditOptions))]
    private async Task BrowseScoopDirAsync(CancellationToken cancellationToken = default)
    {
        var picked = await PickFolderCoreAsync(cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(picked))
        {
            await _uiDispatcher.EnqueueAsync(() => CustomScoopDir = picked).ConfigureAwait(false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanEditOptions))]
    private async Task BrowseScoopGlobalDirAsync(CancellationToken cancellationToken = default)
    {
        var picked = await PickFolderCoreAsync(cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(picked))
        {
            await _uiDispatcher.EnqueueAsync(() => CustomScoopGlobalDir = picked).ConfigureAwait(false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanEditOptions))]
    private async Task BrowseVfoxSdkPathAsync(CancellationToken cancellationToken = default)
    {
        var picked = await PickFolderCoreAsync(cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(picked))
        {
            await _uiDispatcher.EnqueueAsync(() => CustomVfoxSdkPath = picked).ConfigureAwait(false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanEditOptions))]
    private void ClearScoopDir() => CustomScoopDir = null;

    [RelayCommand(CanExecute = nameof(CanEditOptions))]
    private void ClearScoopGlobalDir() => CustomScoopGlobalDir = null;

    [RelayCommand(CanExecute = nameof(CanEditOptions))]
    private void ClearVfoxSdkPath() => CustomVfoxSdkPath = null;

    [RelayCommand(CanExecute = nameof(CanBootstrapTerminalWithWinGet))]
    private Task BootstrapWindowsTerminalWithWinGetAsync(CancellationToken cancellationToken = default)
        => BootstrapTerminalPackageAsync(TerminalWinGetBootstrapTarget.WindowsTerminal, cancellationToken);

    [RelayCommand(CanExecute = nameof(CanBootstrapTerminalWithWinGet))]
    private Task BootstrapPowerShell7WithWinGetAsync(CancellationToken cancellationToken = default)
        => BootstrapTerminalPackageAsync(TerminalWinGetBootstrapTarget.PowerShell7, cancellationToken);

    [RelayCommand]
    private void OpenWindowsTerminalStore()
        => _shellLauncher?.OpenUrl(BuildMicrosoftStoreUrl(WindowsTerminalStoreProductId));

    [RelayCommand]
    private void OpenPowerShell7Store()
        => _shellLauncher?.OpenUrl(BuildMicrosoftStoreUrl(PowerShell7StoreProductId));

    [RelayCommand]
    private void CopyWindowsTerminalWinGet()
        => _clipboardService?.SetText(WindowsTerminalWinGetCommandText);

    [RelayCommand]
    private void CopyPowerShell7WinGet()
        => _clipboardService?.SetText(PowerShell7WinGetCommandText);

    [RelayCommand]
    private async Task ShowWtSettingsSnippetAsync(CancellationToken cancellationToken = default)
    {
        if (_dialogService is null || _clipboardService is null)
        {
            return;
        }

        var vm = new WtSettingsSnippetDialogViewModel(
            _clipboardService,
            _errorCodeLocalizer.Localization);
        _ = await _dialogService.ShowCustomDialogAsync<bool>(vm, cancellationToken).ConfigureAwait(false);
    }

    [RelayCommand]
    private Task RefreshTerminalInfraAsync(CancellationToken cancellationToken = default)
        => LoadInitialStateAsync(cancellationToken);

    [RelayCommand]
    private void CopyProfileSnippet()
    {
        string snippet;
        if (ShowPostCompletionProfileAutoCard)
        {
            snippet = CompletedProfilePreviewSnippet;
        }
        else if (ShowPostCompletionProfileManualCard)
        {
            snippet = ManualProfileFallbackSnippet;
        }
        else
        {
            snippet = ManagedProfilePreviewSnippet;
        }

        if (!string.IsNullOrWhiteSpace(snippet))
        {
            _clipboardService?.SetText(snippet);
        }
    }

    [RelayCommand]
    private void CopyManualProfileSnippet()
    {
        var snippet = ManualProfileFallbackSnippet;
        if (!string.IsNullOrWhiteSpace(snippet))
        {
            _clipboardService?.SetText(snippet);
        }
    }

    [RelayCommand(CanExecute = nameof(CanOpenProfileFile))]
    private void OpenProfileFile()
    {
        if (!string.IsNullOrWhiteSpace(ProfilePath))
        {
            _shellLauncher?.RevealInExplorer(ProfilePath);
        }
    }

    [RelayCommand(CanExecute = nameof(CanEditOptions))]
    private async Task WriteManagedProfileNowAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || _managedProfileWriter is null || (!ShowManagedProfileCard && !HasHookableProfileComponents))
        {
            return;
        }

        // Snapshot the selection represented by the invoking card so preview, confirmation dialog, and write match.
        var useManualFallbackSelection = ShowPostCompletionProfileManualCard || !ShowManagedProfileCard;
        var selection = useManualFallbackSelection
            ? BuildUnwrittenManualProfileSelection()
            : BuildProfileSnippetSelection();
        if (!HasAnySelection(selection))
        {
            selection = BuildManualFallbackProfileSelection();
        }

        var previewSnippet = CompositeProfileSnippetGenerator.GenerateManagedBlock(selection);
        var componentsSummary = FormatComponentsSummary(selection);
        if (string.IsNullOrWhiteSpace(previewSnippet))
        {
            return;
        }

        var profilePath = ProfilePath ?? "$PROFILE";
        var externalComponents = _detectedExternalProfileComponents;
        var executionPolicy = _profileExecutionPolicyStatus;
        var hasManagedBlock = ProfileManagedBlockExists;

        var latestProfileStatus = await Task.Run(
            async () => await _managedProfileWriter.InspectAsync(cancellationToken).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
        if (_disposed)
        {
            return;
        }

        if (latestProfileStatus.TryGetSuccess(out var inspectedProfile))
        {
            profilePath = inspectedProfile.ProfilePath ?? profilePath;
            externalComponents = inspectedProfile.DetectedExternalComponents;
            executionPolicy = inspectedProfile.ExecutionPolicyStatus;
            hasManagedBlock = inspectedProfile.HasManagedBlock;

            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() =>
            {
                if (_disposed)
                {
                    return;
                }

                ProfilePath = inspectedProfile.ProfilePath;
                ProfileManagedBlockExists = inspectedProfile.HasManagedBlock;
                AppliedManagedProfileBlock = inspectedProfile.ManagedBlockContent;
                _detectedExternalProfileComponents = inspectedProfile.DetectedExternalComponents;
                _profileExecutionPolicyStatus = inspectedProfile.ExecutionPolicyStatus;
            }).ConfigureAwait(false);
        }

        if (_disposed)
        {
            return;
        }

        if (_dialogService is not null)
        {
            var confirmVm = new ProfileWriteConfirmDialogViewModel(
                profilePath,
                selection,
                previewSnippet,
                componentsSummary,
                externalComponents,
                executionPolicy,
                hasManagedBlock);
            var confirmed = await _dialogService.ShowCustomDialogAsync<bool>(confirmVm, cancellationToken)
                .ConfigureAwait(false);
            if (!confirmed || _disposed)
            {
                return;
            }
        }

        var patch = new ProfileSnippetPatch(
            IncludePsReadLine: selection.IncludePsReadLine ? true : null,
            IncludeStarship: selection.IncludeStarship ? true : null,
            IncludeVfox: selection.IncludeVfox ? true : null,
            IncludeZoxide: selection.IncludeZoxide ? true : null);
        var result = await Task.Run(
            async () => await _managedProfileWriter.UpdateManagedComponentsAsync(patch, ensureExecutionPolicy: true, cancellationToken).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
        if (_disposed)
        {
            return;
        }

        string? postWriteBlock = null;
        if (result.TryGetSuccess(out var writtenPreview))
        {
            var postInspect = await Task.Run(
                async () => await _managedProfileWriter.InspectAsync(cancellationToken).ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);
            if (_disposed)
            {
                return;
            }

            if (postInspect.TryGetSuccess(out var refreshedProfile) && !string.IsNullOrWhiteSpace(refreshedProfile.ManagedBlockContent))
            {
                postWriteBlock = refreshedProfile.ManagedBlockContent;
            }
            else
            {
                var skippedSet = writtenPreview.SkippedDuplicateComponents.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
                postWriteBlock = CompositeProfileSnippetGenerator.GenerateManagedBlock(selection, skippedSet);
            }
        }

        await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() =>
        {
            if (_disposed)
            {
                return;
            }

            if (result.TryGetSuccess(out var written))
            {
                _lastWrittenProfileSelection = MergeWrittenSelection(_lastWrittenProfileSelection, selection);
                ProfilePath = written.ProfilePath;
                ManagedProfileWritten = true;
                ProfileManagedBlockExists = true;
                AppliedManagedProfileBlock = string.IsNullOrWhiteSpace(postWriteBlock) ? null : postWriteBlock;
                ErrorBanner = null;
            }
            else if (result.TryGetFailure(out var failure))
            {
                ErrorBanner = _errorCodeLocalizer.FormatFailure(failure);
            }
        }).ConfigureAwait(false);
    }

    [RelayCommand(CanExecute = nameof(CanStartBootstrap))]
    private async Task StartBootstrapAsync(CancellationToken cancellationToken = default)
    {
        ValidateDirectories();
        if (HasDirectoryValidationError)
        {
            return;
        }

        CancellationTokenSource linkedCts;
        CancellationToken runToken;
        lock (_runSync)
        {
            if (_disposed || _activeRunCts is not null)
            {
                return;
            }

            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            runToken = linkedCts.Token;
            _activeRunCts = linkedCts;
        }

        try
        {
            using var writeScope = _taskDrawer?.TrackWriteOperation(linkedCts);
            var selectedBaselines = BuildSelectedBaselineRuleIds();
            var selectedKit = BuildSelectedTerminalKitPackages();
            var normalizedProxy = string.IsNullOrWhiteSpace(TransientProxyUrl)
                ? null
                : TransientProxyUrl.Trim();
            var normalizedScoopDir = string.IsNullOrWhiteSpace(CustomScoopDir) ? null : CustomScoopDir.Trim();
            var normalizedGlobalDir = string.IsNullOrWhiteSpace(CustomScoopGlobalDir) ? null : CustomScoopGlobalDir.Trim();
            var normalizedVfoxSdk = string.IsNullOrWhiteSpace(CustomVfoxSdkPath) ? null : CustomVfoxSdkPath.Trim();

            await _uiDispatcher.EnqueueAsync(() =>
            {
                ActiveStepIndex = 4;
                IsRunning = true;
                HasCompleted = false;
                Succeeded = false;
                CompletedWithDegradations = false;
                ManagedProfileWritten = false;
                _lastWrittenProfileSelection = null;
                UnifiedProxySynced = false;
                CurrentStep = BootstrapStepKind.ProxySetup;
                CurrentStepMessage = _errorCodeLocalizer.Localization.GetStringOrFallback(
                    "Onboarding_Progress_Starting",
                    "Preparing WinRack environment setup...");
                StatusBanner = null;
                ErrorBanner = null;
                StepResults.Clear();
                Warnings.Clear();
                OutputLines.Clear();
                OnPropertyChanged(nameof(HasWarnings));
                OnPropertyChanged(nameof(HasOutputLines));
            }).ConfigureAwait(false);

            var options = new BootstrapOptions
            {
                TransientProxyUrl = normalizedProxy,
                SaveProxyAsUnified = SaveProxyAsUnified && normalizedProxy is not null,
                CustomScoopDir = normalizedScoopDir,
                CustomScoopGlobalDir = normalizedGlobalDir,
                InstallScoopIfMissing = InstallScoopIfMissing,
                EnableLongPaths = EnableLongPaths,
                EnableDeveloperMode = EnableDeveloperMode,
                InstallGitIfMissing = InstallGitIfMissing,
                EnableVfox = EnableVfox,
                InstallVfoxIfMissing = EnableVfox && InstallVfoxIfMissing,
                UpgradeOutdatedVfox = EnableVfox && UpgradeOutdatedVfox,
                CustomVfoxSdkPath = EnableVfox ? normalizedVfoxSdk : null,
                DisableVfoxLegacyVersionFile = DisableVfoxLegacyVersionFile,
                EnableVfoxDiagnosticsOnUse = EnableVfoxDiagnosticsOnUse,
                SelectedBaselineRuleIds = selectedBaselines,
                RegisterRunPath = RegisterRunPath,
                RegisterClassicContextMenu = RegisterClassicContextMenu,
                ContextMenuLabel = _errorCodeLocalizer.Localization.GetStringOrFallback(
                    "Settings_ClassicContextMenu_VerbLabel",
                    "Add to WinRack"),
                OptionalTerminalKitPackages = selectedKit,
                AutoWriteManagedProfile = AutoWriteManagedProfile,
                AutoWriteVfoxProfile = EnableVfox && AutoWriteVfoxProfile,
                AutoWriteTerminalProfile = AutoWriteTerminalProfile,
                MarkOnboardingCompleted = true,
                OnProgress = HandleBootstrapProgress,
                OnOutputLine = HandleBootstrapOutputLine,
            };

            var result = await Task.Run(
                async () => await _bootstrapOrchestrator.ExecuteAsync(options, runToken).ConfigureAwait(false),
                CancellationToken.None).ConfigureAwait(false);

            if (_disposed)
            {
                return;
            }

            ManagedProfileStatus? postBootstrapProfile = null;
            if (_managedProfileWriter is not null && result.TryGetSuccess(out var completedReport) && completedReport.Succeeded)
            {
                var refreshed = await Task.Run(
                    async () => await _managedProfileWriter.InspectAsync(CancellationToken.None).ConfigureAwait(false),
                    CancellationToken.None).ConfigureAwait(false);
                if (refreshed.TryGetSuccess(out var profileStatus))
                {
                    postBootstrapProfile = profileStatus;
                }
            }

            if (_disposed)
            {
                return;
            }

            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() =>
            {
                if (_disposed)
                {
                    return;
                }

                if (postBootstrapProfile is not null)
                {
                    if (!string.IsNullOrWhiteSpace(postBootstrapProfile.ProfilePath))
                    {
                        ProfilePath = postBootstrapProfile.ProfilePath;
                    }

                    ProfileManagedBlockExists = postBootstrapProfile.HasManagedBlock;
                    AppliedManagedProfileBlock = postBootstrapProfile.ManagedBlockContent;
                    _detectedExternalProfileComponents = postBootstrapProfile.DetectedExternalComponents;
                    _profileExecutionPolicyStatus = postBootstrapProfile.ExecutionPolicyStatus;
                }

                ApplyBootstrapResult(result);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!_disposed)
            {
                await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() =>
                {
                    ErrorBanner = _errorCodeLocalizer.Localization.GetStringOrFallback(
                        "Onboarding_Cancelled",
                        "Cold-start setup was cancelled. You can adjust options and retry, or skip into WinRack.");
                }).ConfigureAwait(false);
            }
        }
        finally
        {
            ReleaseRunCts(linkedCts);
            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() =>
            {
                if (!_disposed)
                {
                    IsRunning = false;
                }
            }).ConfigureAwait(false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanCancelBootstrap))]
    private void CancelBootstrap()
    {
        lock (_runSync)
        {
            if (_activeRunCts is { IsCancellationRequested: false } activeCts)
            {
                try
                {
                    activeCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // Ignore cancellation races as the bootstrap run concludes.
                }
            }
        }
    }

    [RelayCommand(CanExecute = nameof(CanSkipOnboarding))]
    private async Task SkipOnboardingAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }

        if (IsRerunMode)
        {
            NavigateBackToWorkbench();
            return;
        }

        await _uiDispatcher.EnqueueAsync(() =>
        {
            IsRunning = true;
            ErrorBanner = null;
        }).ConfigureAwait(false);

        var shouldClose = false;
        try
        {
            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var writeScope = _taskDrawer?.TrackWriteOperation(writeCts);

            var persistResult = await Task.Run(
                () => _settingsStore.SetOnboardingCompletedAsync(true, writeCts.Token).AsTask(),
                writeCts.Token).ConfigureAwait(false);

            if (persistResult.TryGetFailure(out var failure))
            {
                await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() =>
                {
                    ErrorBanner = _errorCodeLocalizer.FormatFailure(failure);
                }).ConfigureAwait(false);
                return;
            }

            shouldClose = true;
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation triggered while closing the onboarding wizard.
        }
        finally
        {
            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() =>
            {
                if (!_disposed)
                {
                    IsRunning = false;
                    if (shouldClose)
                    {
                        NavigateBackToWorkbench();
                    }
                }
            }).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private void FinishAndEnterApp()
    {
        if (!_disposed)
        {
            NavigateBackToWorkbench();
        }
    }

    /// <summary>
    /// Cancels any active bootstrap execution and releases synchronization resources.
    /// </summary>
    public void Dispose()
    {
        CancellationTokenSource? activeCts;
        lock (_runSync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            activeCts = _activeRunCts;
            _activeRunCts = null;
        }

        if (activeCts is not null)
        {
            // Cancel only; StartBootstrapAsync's finally block exclusively disposes linkedCts once ExecuteAsync unwinds.
            try
            {
                activeCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Ignore if already disposed during shutdown.
            }
        }
    }

    private bool CanBootstrapTerminalWithWinGet() => !IsRunning && !IsBootstrappingTerminal && WinGetAvailable;

    private bool CanOpenProfileFile() => !string.IsNullOrWhiteSpace(ProfilePath);

    private void NavigateBackToWorkbench()
    {
        _navigationService?.NavigateTo(AppPageKey.Overview);
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    private async ValueTask<(bool PrefillScoop, bool PrefillVfox)> EvaluateDirectoryPrefillEligibilityAsync(
        CancellationToken cancellationToken)
    {
        var isDriveDFixedNtfs = _driveInspector is not null
            ? IsInspectorFixedNtfs(_driveInspector, RecommendedDriveRoot)
            : BootstrapOrchestrator.IsFixedNtfsDrive(RecommendedDriveRoot);
        if (!isDriveDFixedNtfs)
        {
            return (false, false);
        }

        var loaded = await _settingsStore.LoadReadOnlyNoRepairAsync(cancellationToken).ConfigureAwait(false);
        var settings = loaded.TryGetSuccess(out var res) ? res.Settings : null;

        var scoopInstalled = false;
        if (_scoopPathResolver is not null &&
            _scoopPathResolver.Resolve(settings).TryGetSuccess(out var scoopRoots) &&
            scoopRoots.UserRootExists)
        {
            scoopInstalled = true;
        }

        var vfoxInstalled = false;
        if (_vfoxPathResolver is not null)
        {
            var vfoxProbe = await _vfoxPathResolver.ProbeAsync(settings, cancellationToken).ConfigureAwait(false);
            if (vfoxProbe.TryGetSuccess(out var vfoxEnv) && !string.IsNullOrWhiteSpace(vfoxEnv.ExecutablePath))
            {
                vfoxInstalled = true;
            }
        }

        return (!scoopInstalled, !vfoxInstalled);
    }

    private static bool IsInspectorFixedNtfs(
        Func<string, (bool IsFixed, string? DriveFormat)> inspector,
        string root)
    {
        var (isFixed, format) = inspector(root);
        return isFixed && string.Equals(format, "NTFS", StringComparison.OrdinalIgnoreCase);
    }

    private void HandleDirectoryFieldChanged(string propertyName, string? updatedValue)
    {
        _ = propertyName;
        _ = updatedValue;
        if (!_isInitializing)
        {
            ValidateDirectories();
        }
    }

    private void ValidateDirectories()
    {
        var validation = BootstrapOrchestrator.ValidateDirectorySelections(
            CustomScoopDir,
            CustomScoopGlobalDir,
            CustomVfoxSdkPath,
            EnableVfox,
            _driveInspector);

        ScoopDirError = validation.ScoopDirError;
        ScoopGlobalDirError = validation.ScoopGlobalDirError;
        VfoxSdkPathError = validation.VfoxSdkPathError;
    }

    private async Task<string?> PickFolderCoreAsync(CancellationToken cancellationToken)
    {
        if (_filePickerService is null)
        {
            return null;
        }

        return await _filePickerService.PickFolderAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task BootstrapTerminalPackageAsync(
        TerminalWinGetBootstrapTarget target,
        CancellationToken cancellationToken)
    {
        if (_terminalInfraInspector is null || !CanBootstrapTerminalWithWinGet())
        {
            return;
        }

        await _uiDispatcher.EnqueueAsync(() =>
        {
            IsBootstrappingTerminal = true;
            ErrorBanner = null;
        }).ConfigureAwait(false);

        try
        {
            var result = await Task.Run(
                () => _terminalInfraInspector.BootstrapWithWinGetAsync(target, HandleBootstrapOutputLine, cancellationToken).AsTask(),
                cancellationToken).ConfigureAwait(false);

            if (result.TryGetFailure(out var failure))
            {
                await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() =>
                {
                    if (!_disposed)
                    {
                        ErrorBanner = _errorCodeLocalizer.FormatFailure(failure);
                    }
                }).ConfigureAwait(false);
            }
            else
            {
                await LoadInitialStateAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() =>
            {
                if (!_disposed)
                {
                    IsBootstrappingTerminal = false;
                }
            }).ConfigureAwait(false);
        }
    }

    private ProfileSnippetSelection BuildProfileSnippetSelection()
        => new(
            IncludePsReadLine: AutoWriteTerminalProfile,
            IncludeStarship: AutoWriteTerminalProfile && InstallKitStarship,
            IncludeVfox: EnableVfox && AutoWriteVfoxProfile,
            IncludeZoxide: AutoWriteTerminalProfile && InstallKitZoxide);

    private ProfileSnippetSelection BuildManualFallbackProfileSelection()
        => new(
            IncludePsReadLine: true,
            IncludeStarship: InstallKitStarship,
            IncludeVfox: EnableVfox,
            IncludeZoxide: InstallKitZoxide);

    private ProfileSnippetSelection BuildUnwrittenManualProfileSelection()
    {
        var parsedManaged = CompositeProfileSnippetGenerator.ParseManagedSelection(AppliedManagedProfileBlock);
        var external = _detectedExternalProfileComponents.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

        var hasPsReadLine = parsedManaged.IncludePsReadLine ||
            external.Contains(CompositeProfileSnippetGenerator.ComponentPsReadLine) ||
            (ManagedProfileWritten && _lastWrittenProfileSelection?.IncludePsReadLine == true);
        var hasStarship = parsedManaged.IncludeStarship ||
            external.Contains(CompositeProfileSnippetGenerator.ComponentStarship) ||
            (ManagedProfileWritten && _lastWrittenProfileSelection?.IncludeStarship == true);
        var hasVfox = parsedManaged.IncludeVfox ||
            external.Contains(CompositeProfileSnippetGenerator.ComponentVfox) ||
            (ManagedProfileWritten && _lastWrittenProfileSelection?.IncludeVfox == true);
        var hasZoxide = parsedManaged.IncludeZoxide ||
            external.Contains(CompositeProfileSnippetGenerator.ComponentZoxide) ||
            (ManagedProfileWritten && _lastWrittenProfileSelection?.IncludeZoxide == true);

        var missingStarship = InstallKitStarship && !hasStarship;
        var missingVfox = EnableVfox && !hasVfox;
        var missingZoxide = InstallKitZoxide && !hasZoxide;
        var includePsReadLine = !hasPsReadLine && (missingStarship || missingZoxide || (!ProfileManagedBlockExists && missingVfox));

        return new ProfileSnippetSelection(
            IncludePsReadLine: includePsReadLine,
            IncludeStarship: missingStarship,
            IncludeVfox: missingVfox,
            IncludeZoxide: missingZoxide);
    }

    private static bool HasAnySelection(ProfileSnippetSelection selection)
        => selection.IncludePsReadLine ||
           selection.IncludeStarship ||
           selection.IncludeVfox ||
           selection.IncludeZoxide;

    private static ProfileSnippetSelection MergeWrittenSelection(
        ProfileSnippetSelection? existing,
        ProfileSnippetSelection added)
        => existing is null
            ? added
            : new ProfileSnippetSelection(
                IncludePsReadLine: existing.IncludePsReadLine || added.IncludePsReadLine,
                IncludeStarship: existing.IncludeStarship || added.IncludeStarship,
                IncludeVfox: existing.IncludeVfox || added.IncludeVfox,
                IncludeZoxide: existing.IncludeZoxide || added.IncludeZoxide);

    private static string FormatComponentsSummary(ProfileSnippetSelection selection)
    {
        var parts = new List<string>(4);
        if (selection.IncludePsReadLine)
        {
            parts.Add("PSReadLine");
        }

        if (selection.IncludeStarship)
        {
            parts.Add("Starship");
        }

        if (selection.IncludeVfox)
        {
            parts.Add("vfox");
        }

        if (selection.IncludeZoxide)
        {
            parts.Add("zoxide");
        }

        return string.Join(" · ", parts);
    }

    private string[] BuildSelectedBaselineRuleIds()
    {
        var selected = new List<string>(4);
        if (ApplyAria2Baseline)
        {
            selected.Add(BaselineAria2Rule.CanonicalRuleId);
        }

        if (ApplyExtractToolsBaseline)
        {
            selected.Add(BaselineExtractToolsRule.CanonicalRuleId);
        }

        if (ApplyExtrasBucketBaseline)
        {
            selected.Add(BaselineExtrasBucketRule.CanonicalRuleId);
        }

        if (ApplyScoopPolishBaseline)
        {
            selected.Add(BaselineScoopPolishRule.CanonicalRuleId);
        }

        // Return a non-null empty array when unchecked so BootstrapOptions does not re-enable defaults.
        return [.. selected];
    }

    private string[] BuildSelectedTerminalKitPackages()
    {
        var selected = new List<string>(5);
        if (InstallKitStarship)
        {
            selected.Add("starship");
        }

        if (InstallKitZoxide)
        {
            selected.Add("zoxide");
        }

        if (InstallKitFzf)
        {
            selected.Add("fzf");
        }

        if (InstallKitBat)
        {
            selected.Add("bat");
        }

        if (InstallKitNerdFont)
        {
            selected.Add("JetBrainsMono-NF");
        }

        return [.. selected];
    }

    private static string BuildMicrosoftStoreUrl(string productId)
        => new UriBuilder(Uri.UriSchemeHttps, "apps.microsoft.com", -1, $"/detail/{productId}").Uri.AbsoluteUri;

    private void HandleBootstrapProgress(BootstrapStepProgress? progress)
    {
        if (_disposed || progress is null)
        {
            return;
        }

        var safeMessage = SensitiveDataRedactor.Redact(AnsiLogParser.StripAnsi(progress.Message));
        _ = _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() =>
        {
            if (_disposed)
            {
                return;
            }

            CurrentStep = progress.Step;
            CurrentStepMessage = safeMessage;
        });
    }

    private void HandleBootstrapOutputLine(ProcessOutputLine? line)
    {
        if (_disposed || line is null)
        {
            return;
        }

        var safeText = SensitiveDataRedactor.Redact(AnsiLogParser.StripAnsi(line.Text));
        if (string.IsNullOrEmpty(safeText))
        {
            return;
        }

        _ = _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() =>
        {
            if (_disposed)
            {
                return;
            }

            while (OutputLines.Count >= MaxOutputLines)
            {
                OutputLines.RemoveAt(0);
            }

            OutputLines.Add(safeText);
            OnPropertyChanged(nameof(HasOutputLines));
        });
    }

    private void ApplyBootstrapResult(WinRackResult<BootstrapReport> result)
    {
        if (!result.TryGetSuccess(out var report))
        {
            result.TryGetFailure(out var failure);
            ErrorBanner = failure.Code == WinRackErrorCode.Cancelled
                ? _errorCodeLocalizer.Localization.GetStringOrFallback(
                    "Onboarding_Cancelled",
                    "Cold-start setup was cancelled. You can adjust options and retry, or skip into WinRack.")
                : _errorCodeLocalizer.FormatFailure(failure);
            return;
        }

        StepResults.Clear();
        foreach (var step in report.Steps)
        {
            StepResults.Add(step);
        }

        Warnings.Clear();
        foreach (var warning in report.Warnings)
        {
            Warnings.Add(warning);
        }

        OnPropertyChanged(nameof(HasWarnings));
        _lastWrittenProfileSelection = report.ManagedProfileWritten
            ? BuildProfileSnippetSelection()
            : null;
        HasCompleted = true;
        Succeeded = report.Succeeded;
        CompletedWithDegradations = report.CompletedWithDegradations;
        ManagedProfileWritten = report.ManagedProfileWritten;
        UnifiedProxySynced = report.UnifiedProxySynced;
        OnPropertyChanged(nameof(HasUnwrittenHookableProfileComponents));
        OnPropertyChanged(nameof(ShowPostCompletionProfileManualCard));
        OnPropertyChanged(nameof(ManualProfileFallbackSnippet));

        if (report.Succeeded)
        {
            // Clear proxy URI once bootstrap completes so credentials never linger in the input field.
            TransientProxyUrl = null;
            StatusBanner = report.CompletedWithDegradations
                ? _errorCodeLocalizer.Localization.FormatOrFallback(
                    "Onboarding_CompletedDegraded",
                    string.Format(
                        CultureInfo.CurrentCulture,
                        "WinRack setup completed with {0} notice(s). Review the warnings below or enter WinRack now.",
                        report.Warnings.Count),
                    report.Warnings.Count)
                : _errorCodeLocalizer.Localization.GetStringOrFallback(
                    "Onboarding_CompletedClean",
                    "WinRack cold-start setup completed successfully. You are ready to enter WinRack.");
        }
        else
        {
            ErrorBanner = _errorCodeLocalizer.Localization.GetStringOrFallback(
                "Onboarding_CompletedFailed",
                "Setup encountered blocking errors. Review the step details below, adjust options, and retry or skip.");
        }

        BootstrapCompleted?.Invoke(this, report);
    }

    private void ReleaseRunCts(CancellationTokenSource? linkedCts)
    {
        if (linkedCts is null)
        {
            return;
        }

        var shouldDispose = false;
        lock (_runSync)
        {
            if (ReferenceEquals(_activeRunCts, linkedCts))
            {
                _activeRunCts = null;
                shouldDispose = true;
            }
        }

        if (shouldDispose)
        {
            linkedCts.Dispose();
        }
    }

    private void NotifyActionStates()
    {
        OnPropertyChanged(nameof(CanEditOptions));
        OnPropertyChanged(nameof(CanGoNextStep));
        OnPropertyChanged(nameof(CanGoPreviousStep));
        OnPropertyChanged(nameof(CanStartBootstrap));
        OnPropertyChanged(nameof(CanCancelBootstrap));
        OnPropertyChanged(nameof(CanSkipOnboarding));
        GoToStepCommand.NotifyCanExecuteChanged();
        NextStepCommand.NotifyCanExecuteChanged();
        PreviousStepCommand.NotifyCanExecuteChanged();
        BackToAdjustOptionsCommand.NotifyCanExecuteChanged();
        ToggleAllKitItemsCommand.NotifyCanExecuteChanged();
        BrowseScoopDirCommand.NotifyCanExecuteChanged();
        BrowseScoopGlobalDirCommand.NotifyCanExecuteChanged();
        BrowseVfoxSdkPathCommand.NotifyCanExecuteChanged();
        ClearScoopDirCommand.NotifyCanExecuteChanged();
        ClearScoopGlobalDirCommand.NotifyCanExecuteChanged();
        ClearVfoxSdkPathCommand.NotifyCanExecuteChanged();
        BootstrapWindowsTerminalWithWinGetCommand.NotifyCanExecuteChanged();
        BootstrapPowerShell7WithWinGetCommand.NotifyCanExecuteChanged();
        WriteManagedProfileNowCommand.NotifyCanExecuteChanged();
        StartBootstrapCommand.NotifyCanExecuteChanged();
        CancelBootstrapCommand.NotifyCanExecuteChanged();
        SkipOnboardingCommand.NotifyCanExecuteChanged();
    }
}
