using System.Collections.ObjectModel;
using System.Globalization;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Orchestration.Bootstrap;
using ChonkyBird.WinRack.Core.Scoop.Checkup.Rules;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ChonkyBird.WinRack.Presentation.ViewModels.Onboarding;

/// <summary>
/// ViewModel orchestrating WinRack's 4-step cold-start onboarding wizard, streaming redacted setup logs,
/// surfacing non-fatal degradations (UAC denial or legacy <c>vfox</c>), and persisting completion status.
/// </summary>
public sealed partial class OnboardingViewModel : ObservableObject, IDisposable
{
    /// <summary>
    /// Maximum number of streaming output lines retained in <see cref="OutputLines"/>.
    /// </summary>
    public const int MaxOutputLines = 500;

    private readonly IBootstrapOrchestrator _bootstrapOrchestrator;
    private readonly WinRackSettingsStore _settingsStore;
    private readonly ErrorCodeLocalizer _errorCodeLocalizer;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly TaskDrawerViewModel? _taskDrawer;
    private readonly Lock _runSync = new();
    private readonly bool _isInitializing;

    private CancellationTokenSource? _activeRunCts;
    private bool _disposed;

    /// <summary>
    /// Initializes a new <see cref="OnboardingViewModel"/>.
    /// </summary>
    /// <param name="bootstrapOrchestrator">Core 4-step cold-start bootstrap orchestrator.</param>
    /// <param name="settingsStore">Settings persistence store recording onboarding completion.</param>
    /// <param name="errorCodeLocalizer">Error code and UI localization helper.</param>
    /// <param name="uiDispatcher">UI thread dispatcher.</param>
    /// <param name="taskDrawer">Optional shared drawer tracker registering active setup writes for window-close protection.</param>
    public OnboardingViewModel(
        IBootstrapOrchestrator bootstrapOrchestrator,
        WinRackSettingsStore settingsStore,
        ErrorCodeLocalizer errorCodeLocalizer,
        IUiDispatcher uiDispatcher,
        TaskDrawerViewModel? taskDrawer = null)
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

        _isInitializing = true;
        TransientProxyUrl = null;
        InstallScoopIfMissing = true;
        EnableLongPaths = true;
        EnableDeveloperMode = true;
        InstallGitIfMissing = true;
        InstallVfoxIfMissing = true;
        UpgradeOutdatedVfox = true;
        ApplyAria2Baseline = true;
        ApplyExtractToolsBaseline = true;
        ApplyExtrasBucketBaseline = true;
        IsRunning = false;
        HasCompleted = false;
        Succeeded = false;
        CompletedWithDegradations = false;
        CurrentStep = BootstrapStepKind.ProxySetup;
        CurrentStepMessage = null;
        StatusBanner = null;
        ErrorBanner = null;
        _isInitializing = false;
    }

    /// <summary>
    /// Occurs when the onboarding window should close (after skipping or clicking finish).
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
    /// Gets or sets an optional transient proxy URI applied solely to bootstrap process environment variables.
    /// </summary>
    [ObservableProperty]
    public partial string? TransientProxyUrl { get; set; }

    /// <summary>
    /// Gets or sets whether missing Scoop should be installed automatically via <c>get.scoop.sh</c>.
    /// </summary>
    [ObservableProperty]
    public partial bool InstallScoopIfMissing { get; set; }

    /// <summary>
    /// Gets or sets whether WinRack should request UAC to enable Windows Long Paths during Step 3.
    /// </summary>
    [ObservableProperty]
    public partial bool EnableLongPaths { get; set; }

    /// <summary>
    /// Gets or sets whether WinRack should request UAC to enable Windows Developer Mode during Step 3.
    /// </summary>
    [ObservableProperty]
    public partial bool EnableDeveloperMode { get; set; }

    /// <summary>
    /// Gets or sets whether missing <c>git</c> should be installed from <c>main/git</c> via Scoop.
    /// </summary>
    [ObservableProperty]
    public partial bool InstallGitIfMissing { get; set; }

    /// <summary>
    /// Gets or sets whether missing <c>vfox</c> should be installed idempotently via Scoop.
    /// </summary>
    [ObservableProperty]
    public partial bool InstallVfoxIfMissing { get; set; }

    /// <summary>
    /// Gets or sets whether an outdated Scoop-managed <c>vfox (&lt; 1.1.0)</c> should be upgraded automatically.
    /// </summary>
    [ObservableProperty]
    public partial bool UpgradeOutdatedVfox { get; set; }

    /// <summary>
    /// Gets or sets whether the <c>baseline.aria2</c> Scoop optimization rule is applied in Step 4.
    /// </summary>
    [ObservableProperty]
    public partial bool ApplyAria2Baseline { get; set; }

    /// <summary>
    /// Gets or sets whether the <c>baseline.extract-tools</c> Scoop optimization rule is applied in Step 4.
    /// </summary>
    [ObservableProperty]
    public partial bool ApplyExtractToolsBaseline { get; set; }

    /// <summary>
    /// Gets or sets whether the <c>baseline.extras-bucket</c> Scoop optimization rule is applied in Step 4.
    /// </summary>
    [ObservableProperty]
    public partial bool ApplyExtrasBucketBaseline { get; set; }

    /// <summary>
    /// Gets a value indicating whether bootstrap or settings persistence is currently running.
    /// </summary>
    [ObservableProperty]
    public partial bool IsRunning { get; set; }

    /// <summary>
    /// Gets a value indicating whether a bootstrap execution finished and populated <see cref="StepResults"/>.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCleanSuccess))]
    [NotifyPropertyChangedFor(nameof(IsDegradedSuccess))]
    public partial bool HasCompleted { get; set; }

    /// <summary>
    /// Gets a value indicating whether onboarding succeeded (possibly with degradations).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCleanSuccess))]
    [NotifyPropertyChangedFor(nameof(IsDegradedSuccess))]
    public partial bool Succeeded { get; set; }

    /// <summary>
    /// Gets a value indicating whether onboarding completed with non-fatal degradations.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCleanSuccess))]
    [NotifyPropertyChangedFor(nameof(IsDegradedSuccess))]
    public partial bool CompletedWithDegradations { get; set; }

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
    /// Gets a value indicating whether onboarding configuration checkboxes and inputs are editable.
    /// </summary>
    public bool CanEditOptions => !IsRunning;

    /// <summary>
    /// Gets a value indicating whether setup execution may be started right now.
    /// </summary>
    public bool CanStartBootstrap => !IsRunning;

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

    partial void OnIsRunningChanged(bool value)
    {
        _ = value;
        if (!_isInitializing)
        {
            NotifyActionStates();
        }
    }

    [RelayCommand(CanExecute = nameof(CanStartBootstrap))]
    private async Task StartBootstrapAsync(CancellationToken cancellationToken = default)
    {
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
            var normalizedProxy = string.IsNullOrWhiteSpace(TransientProxyUrl)
                ? null
                : TransientProxyUrl.Trim();

            await _uiDispatcher.EnqueueAsync(() =>
            {
                IsRunning = true;
                HasCompleted = false;
                Succeeded = false;
                CompletedWithDegradations = false;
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
                InstallScoopIfMissing = InstallScoopIfMissing,
                EnableLongPaths = EnableLongPaths,
                EnableDeveloperMode = EnableDeveloperMode,
                InstallGitIfMissing = InstallGitIfMissing,
                InstallVfoxIfMissing = InstallVfoxIfMissing,
                UpgradeOutdatedVfox = UpgradeOutdatedVfox,
                SelectedBaselineRuleIds = selectedBaselines,
                MarkOnboardingCompleted = true,
                OnProgress = HandleBootstrapProgress,
                OnOutputLine = HandleBootstrapOutputLine,
            };

            var result = await Task.Run(
                () => _bootstrapOrchestrator.ExecuteAsync(options, runToken).AsTask(),
                CancellationToken.None).ConfigureAwait(false);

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
                        CloseRequested?.Invoke(this, EventArgs.Empty);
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
            CloseRequested?.Invoke(this, EventArgs.Empty);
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

    private string[] BuildSelectedBaselineRuleIds()
    {
        var selected = new List<string>(3);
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

        // Return a non-null empty array when unchecked so BootstrapOptions does not re-enable defaults.
        return [.. selected];
    }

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
        HasCompleted = true;
        Succeeded = report.Succeeded;
        CompletedWithDegradations = report.CompletedWithDegradations;

        if (report.Succeeded)
        {
            // Clear transient proxy URI once bootstrap completes so credentials never linger in the input field.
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
        OnPropertyChanged(nameof(CanStartBootstrap));
        OnPropertyChanged(nameof(CanCancelBootstrap));
        OnPropertyChanged(nameof(CanSkipOnboarding));
        StartBootstrapCommand.NotifyCanExecuteChanged();
        CancelBootstrapCommand.NotifyCanExecuteChanged();
        SkipOnboardingCommand.NotifyCanExecuteChanged();
    }
}
