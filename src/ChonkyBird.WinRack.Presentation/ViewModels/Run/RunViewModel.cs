using System.Collections.ObjectModel;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Launcher.Models;
using ChonkyBird.WinRack.Core.Launcher.Registry;
using ChonkyBird.WinRack.Core.Launcher.Services;
using ChonkyBird.WinRack.Core.Orchestration.Launching;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ChonkyBird.WinRack.Presentation.ViewModels.Run;

/// <summary>
/// Outcome of committing a <see cref="BatchAddShortcutViewModel"/> batch import operation.
/// </summary>
/// <param name="AddedCount">Number of shortcuts created cleanly.</param>
/// <param name="Failures">Human-readable failure messages for candidates that failed creation.</param>
public sealed record BatchCommitResult(
    int AddedCount,
    IReadOnlyList<string> Failures);

/// <summary>
/// ViewModel driving WinRack's Run alias management page, health diagnostics, orphan reconciliation,
/// Desktop import, and single/batch shortcut editing workflows.
/// </summary>
public sealed partial class RunViewModel : ObservableObject
{
    private readonly IShortcutCatalogService _catalogService;
    private readonly ShortcutReconciler _shortcutReconciler;
    private readonly IUserPathRegistrar _userPathRegistrar;
    private readonly AliasCollisionDetector _collisionDetector;
    private readonly IWinRackPathProvider _pathProvider;
    private readonly IDialogService _dialogService;
    private readonly IFilePickerService _filePickerService;
    private readonly IShellLauncher _shellLauncher;
    private readonly ErrorCodeLocalizer _errorCodeLocalizer;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly Func<bool> _isProcessElevated;
    private readonly Func<IReadOnlyList<string>> _desktopCandidateEnumerator;
    private readonly TaskDrawerViewModel? _taskDrawer;
    private readonly IClipboardService? _clipboardService;
    private readonly IFreshEnvironmentLauncher? _shortcutLauncher;
    private readonly PageFilterStateStore? _filterStateStore;
    private readonly List<RunShortcutItem> _allItems = [];
    private readonly bool _isInitializing;

    private IReadOnlyList<ShortcutEntry> _rawEntries = [];
    private string? _pendingSelectionAliasId;

    /// <summary>
    /// Initializes a new <see cref="RunViewModel"/>.
    /// </summary>
    /// <param name="catalogService">Shortcut manifest catalog service.</param>
    /// <param name="shortcutReconciler">Scoop orphan reconciler.</param>
    /// <param name="userPathRegistrar">User <c>PATH</c> integration registrar for <c>run/</c>.</param>
    /// <param name="collisionDetector">Alias syntax and PATH shadow validator.</param>
    /// <param name="pathProvider">WinRack data root path provider.</param>
    /// <param name="dialogService">Confirmation dialog abstraction.</param>
    /// <param name="filePickerService">Host file/folder picker abstraction.</param>
    /// <param name="shellLauncher">Explorer and URL shell launcher.</param>
    /// <param name="errorCodeLocalizer">Error and UI string localization helper.</param>
    /// <param name="uiDispatcher">UI thread dispatcher.</param>
    /// <param name="isProcessElevated">Optional elevation probe override for testing.</param>
    /// <param name="desktopCandidateEnumerator">Optional Desktop file enumerator override for testing.</param>
    /// <param name="taskDrawer">Optional shared drawer tracker registering Run writes for window-close protection.</param>
    /// <param name="clipboardService">Optional clipboard service for copying <c>winrack launch</c> commands.</param>
    /// <param name="shortcutLauncher">Optional fresh-environment shortcut launcher for direct Run execution.</param>
    /// <param name="filterStateStore">Optional session-scoped filter and selection state store.</param>
    public RunViewModel(
        IShortcutCatalogService catalogService,
        ShortcutReconciler shortcutReconciler,
        IUserPathRegistrar userPathRegistrar,
        AliasCollisionDetector collisionDetector,
        IWinRackPathProvider pathProvider,
        IDialogService dialogService,
        IFilePickerService filePickerService,
        IShellLauncher shellLauncher,
        ErrorCodeLocalizer errorCodeLocalizer,
        IUiDispatcher uiDispatcher,
        Func<bool>? isProcessElevated = null,
        Func<IReadOnlyList<string>>? desktopCandidateEnumerator = null,
        TaskDrawerViewModel? taskDrawer = null,
        IClipboardService? clipboardService = null,
        IFreshEnvironmentLauncher? shortcutLauncher = null,
        PageFilterStateStore? filterStateStore = null)
    {
        ArgumentNullException.ThrowIfNull(catalogService);
        ArgumentNullException.ThrowIfNull(shortcutReconciler);
        ArgumentNullException.ThrowIfNull(userPathRegistrar);
        ArgumentNullException.ThrowIfNull(collisionDetector);
        ArgumentNullException.ThrowIfNull(pathProvider);
        ArgumentNullException.ThrowIfNull(dialogService);
        ArgumentNullException.ThrowIfNull(filePickerService);
        ArgumentNullException.ThrowIfNull(shellLauncher);
        ArgumentNullException.ThrowIfNull(errorCodeLocalizer);
        ArgumentNullException.ThrowIfNull(uiDispatcher);

        _catalogService = catalogService;
        _shortcutReconciler = shortcutReconciler;
        _userPathRegistrar = userPathRegistrar;
        _collisionDetector = collisionDetector;
        _pathProvider = pathProvider;
        _dialogService = dialogService;
        _filePickerService = filePickerService;
        _shellLauncher = shellLauncher;
        _errorCodeLocalizer = errorCodeLocalizer;
        _uiDispatcher = uiDispatcher;
        _isProcessElevated = isProcessElevated ?? (static () => Environment.IsPrivilegedProcess);
        _desktopCandidateEnumerator = desktopCandidateEnumerator ?? EnumerateDefaultDesktopCandidates;
        _taskDrawer = taskDrawer;
        _clipboardService = clipboardService;
        _shortcutLauncher = shortcutLauncher;
        _filterStateStore = filterStateStore;

        var savedState = _filterStateStore?.GetRun();
        _isInitializing = true;
        SearchQuery = savedState?.SearchQuery ?? string.Empty;
        OwnerFilter = savedState?.OwnerFilter ?? RunOwnerFilter.All;
        _pendingSelectionAliasId = savedState?.SelectedAliasId;
        SelectedShortcut = null;
        IsLoading = false;
        IsBusy = false;
        IsReadOnlyDegraded = false;
        CorruptBackupPath = null;
        IsRunDirectoryOnPath = false;
        IsRunningElevated = _isProcessElevated();
        BrokenUserCount = 0;
        TotalCount = 0;
        ScoopManagedCount = 0;
        UserCustomCount = 0;
        BrokenCount = 0;
        StatusMessage = null;
        ErrorBanner = null;
        _isInitializing = false;
    }

    /// <summary>
    /// Gets the filtered collection of shortcuts bound to the list view.
    /// </summary>
    public ObservableCollection<RunShortcutItem> FilteredShortcuts { get; } = [];

    /// <summary>
    /// Gets the WinRack managed <c>run/</c> directory path.
    /// </summary>
    public string RunDirectoryPath => _pathProvider.RunDirectory;

    /// <summary>
    /// Gets or sets the search query filtering alias, target path, arguments, and Scoop app name.
    /// </summary>
    [ObservableProperty]
    public partial string SearchQuery { get; set; }

    /// <summary>
    /// Gets or sets the active shortcut ownership filter.
    /// </summary>
    [ObservableProperty]
    public partial RunOwnerFilter OwnerFilter { get; set; }

    /// <summary>
    /// Gets or sets the currently selected shortcut row for detail inspection and editing.
    /// </summary>
    [ObservableProperty]
    public partial RunShortcutItem? SelectedShortcut { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether catalog loading or health diagnostics are active.
    /// </summary>
    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether a write mutation is in flight.
    /// </summary>
    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether <c>shortcuts.json</c> fell back to read-only degraded mode after corruption.
    /// </summary>
    [ObservableProperty]
    public partial bool IsReadOnlyDegraded { get; set; }

    /// <summary>
    /// Gets or sets the path to the backed-up corrupt catalog file when degraded.
    /// </summary>
    [ObservableProperty]
    public partial string? CorruptBackupPath { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether <c>&lt;WinRackHome&gt;\run</c> is present on User <c>PATH</c>.
    /// </summary>
    [ObservableProperty]
    public partial bool IsRunDirectoryOnPath { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether WinRack is running with Administrator privileges.
    /// </summary>
    [ObservableProperty]
    public partial bool IsRunningElevated { get; set; }

    /// <summary>
    /// Gets or sets the number of broken <see cref="ShortcutOwner.UserCustom"/> shortcuts requiring manual attention.
    /// </summary>
    [ObservableProperty]
    public partial int BrokenUserCount { get; set; }

    /// <summary>
    /// Gets or sets the total count of registered shortcuts in the loaded catalog.
    /// </summary>
    [ObservableProperty]
    public partial int TotalCount { get; set; }

    /// <summary>
    /// Gets the count of Scoop-managed shortcuts in the loaded catalog.
    /// </summary>
    [ObservableProperty]
    public partial int ScoopManagedCount { get; set; }

    /// <summary>
    /// Gets the count of user-custom shortcuts in the loaded catalog.
    /// </summary>
    [ObservableProperty]
    public partial int UserCustomCount { get; set; }

    /// <summary>
    /// Gets the total count of broken shortcuts across both Scoop and user owners.
    /// </summary>
    [ObservableProperty]
    public partial int BrokenCount { get; set; }

    /// <summary>
    /// Gets or sets an informational status banner message.
    /// </summary>
    [ObservableProperty]
    public partial string? StatusMessage { get; set; }

    /// <summary>
    /// Gets or sets an error banner message when an operation fails.
    /// </summary>
    [ObservableProperty]
    public partial string? ErrorBanner { get; set; }

    /// <summary>
    /// Gets a value indicating whether <see cref="SelectedShortcut"/> is non-null.
    /// </summary>
    public bool HasSelectedShortcut => SelectedShortcut is not null;

    /// <summary>
    /// Gets a value indicating whether the list is empty after filtering.
    /// </summary>
    public bool IsFilteredEmpty => FilteredShortcuts.Count == 0 && !IsLoading;

    /// <summary>
    /// Gets a value indicating whether <see cref="StatusMessage"/> is non-empty.
    /// </summary>
    public bool HasStatusMessage => !string.IsNullOrWhiteSpace(StatusMessage);

    /// <summary>
    /// Gets a value indicating whether <see cref="ErrorBanner"/> is non-empty.
    /// </summary>
    public bool HasErrorBanner => !string.IsNullOrWhiteSpace(ErrorBanner);

    /// <summary>
    /// Gets a value indicating whether any user-custom shortcuts are currently flagged broken.
    /// </summary>
    public bool HasBrokenUserShortcuts => BrokenUserCount > 0;

    /// <summary>
    /// Gets a value indicating whether <see cref="IsRunDirectoryOnPath"/> is <see langword="false"/>.
    /// </summary>
    public bool NeedsRunPathRegistration => !IsRunDirectoryOnPath;

    /// <summary>
    /// Gets the UIPI / elevation guidance text appropriate for the current process token.
    /// </summary>
    public string UipiGuidanceText => IsRunningElevated
        ? _errorCodeLocalizer.Localization.GetStringOrFallback(
            "Run_Uipi_ElevatedHint",
            "Win+R executes commands with your standard Explorer token; tools launched from Win+R still honor Windows UAC.")
        : _errorCodeLocalizer.Localization.GetStringOrFallback(
            "Run_Uipi_StandardHint",
            "Win+R aliases launch immediately without requiring elevation; administrative targets still prompt UAC when needed.");

    /// <summary>
    /// Applies a typed deep-link navigation payload (broken filter, search query, or pre-selected alias).
    /// </summary>
    /// <param name="request">Deep-link navigation payload.</param>
    public void ApplyNavigationRequest(RunNavigationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.FilterBrokenOnly)
        {
            OwnerFilter = RunOwnerFilter.Broken;
        }
        else if (!string.IsNullOrWhiteSpace(request.SelectedAliasId))
        {
            OwnerFilter = RunOwnerFilter.All;
        }

        if (request.SearchQuery is not null)
        {
            SearchQuery = request.SearchQuery;
        }
        else if (request.FilterBrokenOnly || !string.IsNullOrWhiteSpace(request.SelectedAliasId))
        {
            SearchQuery = string.Empty;
        }

        if (!string.IsNullOrWhiteSpace(request.SelectedAliasId))
        {
            _pendingSelectionAliasId = request.SelectedAliasId.Trim();
            ApplyFilter();
        }
    }

    /// <summary>
    /// Creates an <see cref="AddShortcutDialogViewModel"/> configured for adding a new shortcut alias.
    /// </summary>
    /// <param name="prefillTargetPath">Optional target path pre-populated from drag-and-drop or <c>--add-launch</c>.</param>
    /// <returns>A configured dialog ViewModel instance.</returns>
    public AddShortcutDialogViewModel CreateAddDialogViewModel(string? prefillTargetPath = null)
        => new(
            _collisionDetector,
            _errorCodeLocalizer,
            _filePickerService,
            _uiDispatcher,
            _rawEntries,
            editingEntry: null,
            prefillTargetPath: prefillTargetPath);

    /// <summary>
    /// Creates an <see cref="AddShortcutDialogViewModel"/> configured for editing an existing shortcut alias.
    /// </summary>
    /// <param name="item">The item to edit.</param>
    /// <returns>A configured dialog ViewModel instance.</returns>
    public AddShortcutDialogViewModel CreateEditDialogViewModel(RunShortcutItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return new(
            _collisionDetector,
            _errorCodeLocalizer,
            _filePickerService,
            _uiDispatcher,
            _rawEntries,
            editingEntry: item.Entry);
    }

    /// <summary>
    /// Creates a <see cref="BatchAddShortcutViewModel"/> for dropped files or Desktop shortcut discovery.
    /// </summary>
    /// <param name="droppedPaths">Dropped paths; when <see langword="null"/>, Desktop shortcuts are scanned.</param>
    /// <returns>A configured batch review ViewModel instance.</returns>
    public BatchAddShortcutViewModel CreateBatchAddDialogViewModel(IEnumerable<string>? droppedPaths = null)
    {
        var isDesktopImport = droppedPaths is null;
        var paths = droppedPaths ?? _desktopCandidateEnumerator();
        return new BatchAddShortcutViewModel(
            paths,
            _collisionDetector,
            _errorCodeLocalizer,
            _rawEntries,
            isDesktopImport);
    }

    /// <summary>
    /// Persists the add or edit dialog inputs via <see cref="IShortcutCatalogService"/> and refreshes the list.
    /// </summary>
    /// <param name="dialogViewModel">Dialog ViewModel supplying the validated request.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><see langword="true"/> when the save succeeded; otherwise <see langword="false"/> with <see cref="ErrorBanner"/> populated.</returns>
    public async Task<bool> CommitAddOrEditAsync(
        AddShortcutDialogViewModel dialogViewModel,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dialogViewModel);

        if (IsReadOnlyDegraded)
        {
            var degradedMessage = _errorCodeLocalizer.Localization.GetStringOrFallback(
                "Run_Error_ReadOnlyDegraded",
                "Shortcuts catalog is in read-only recovery mode. Reset the corrupt catalog before saving changes.");
            await DispatchAsync(() =>
            {
                ErrorBanner = degradedMessage;
                dialogViewModel.SaveErrorMessage = degradedMessage;
            }).ConfigureAwait(false);
            return false;
        }

        return await ExecuteTrackedWriteAsync(
            async writeToken =>
            {
                var request = dialogViewModel.BuildRequest();
                var saveResult = dialogViewModel.EditingAliasId is { } editingAliasId
                    ? await _catalogService.UpdateAsync(editingAliasId, request, writeToken).ConfigureAwait(false)
                    : await _catalogService.AddAsync(request, writeToken).ConfigureAwait(false);

                if (!saveResult.TryGetSuccess(out var savedEntry))
                {
                    saveResult.TryGetFailure(out var failure);
                    var message = _errorCodeLocalizer.FormatFailure(failure);
                    await DispatchAsync(() =>
                    {
                        ErrorBanner = message;
                        dialogViewModel.SaveErrorMessage = message;
                    }).ConfigureAwait(false);
                    return false;
                }

                await ReloadCatalogCoreAsync(preferredSelectionAliasId: savedEntry.AliasId, writeToken)
                    .ConfigureAwait(false);
                await DispatchAsync(() => StatusMessage = _errorCodeLocalizer.Localization.FormatOrFallback(
                    "Run_Status_SavedShortcut",
                    $"Saved Win+R alias '{savedEntry.Alias}'.",
                    savedEntry.Alias)).ConfigureAwait(false);
                return true;
            },
            cancelledFallbackFactory: static () => false,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Commits selected candidates from a batch import dialog sequentially and refreshes the shortcut catalog.
    /// </summary>
    /// <param name="batchViewModel">Batch review ViewModel.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Summary of added count and any item-level error messages.</returns>
    public async Task<BatchCommitResult> CommitBatchAddAsync(
        BatchAddShortcutViewModel batchViewModel,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batchViewModel);

        var requests = batchViewModel.BuildRequests();
        if (requests.Count == 0)
        {
            return new BatchCommitResult(0, []);
        }

        if (IsReadOnlyDegraded)
        {
            var degradedMessage = _errorCodeLocalizer.Localization.GetStringOrFallback(
                "Run_Error_ReadOnlyDegraded",
                "Shortcuts catalog is in read-only recovery mode. Reset the corrupt catalog before saving changes.");
            await DispatchAsync(() => ErrorBanner = degradedMessage).ConfigureAwait(false);
            return new BatchCommitResult(0, [degradedMessage]);
        }

        var addedCount = 0;
        string? lastAddedId = null;
        List<string> failures = [];

        return await ExecuteTrackedWriteAsync(
            async writeToken =>
            {
                foreach (var request in requests)
                {
                    writeToken.ThrowIfCancellationRequested();
                    var result = await _catalogService.AddAsync(request, writeToken).ConfigureAwait(false);
                    if (result.TryGetSuccess(out var created))
                    {
                        addedCount++;
                        lastAddedId = created.AliasId;
                    }
                    else
                    {
                        result.TryGetFailure(out var failure);
                        failures.Add($"{request.Alias}: {_errorCodeLocalizer.FormatFailure(failure)}");
                    }
                }

                await ReloadCatalogCoreAsync(preferredSelectionAliasId: lastAddedId, writeToken).ConfigureAwait(false);

                await DispatchAsync(() =>
                {
                    StatusMessage = _errorCodeLocalizer.Localization.FormatOrFallback(
                        "Run_Status_BatchAdded",
                        $"Added {addedCount} shortcut(s).",
                        addedCount);
                    if (failures.Count > 0)
                    {
                        ErrorBanner = string.Join(" | ", failures);
                    }
                }).ConfigureAwait(false);

                return new BatchCommitResult(addedCount, failures);
            },
            cancelledFallbackFactory: () => new BatchCommitResult(addedCount, [.. failures]),
            cancellationToken).ConfigureAwait(false);
    }

    partial void OnSearchQueryChanged(string value)
    {
        _ = value;
        if (!_isInitializing)
        {
            PersistFilterState();
            ApplyFilter();
        }
    }

    partial void OnOwnerFilterChanged(RunOwnerFilter value)
    {
        _ = value;
        if (!_isInitializing)
        {
            PersistFilterState();
            ApplyFilter();
        }
    }

    partial void OnSelectedShortcutChanged(RunShortcutItem? value)
    {
        _ = value;
        if (!_isInitializing)
        {
            PersistFilterState();
        }

        OnPropertyChanged(nameof(HasSelectedShortcut));
    }

    private void PersistFilterState()
        => _filterStateStore?.SaveRun(new RunFilterState(
            SearchQuery,
            OwnerFilter,
            SelectedShortcut?.AliasId ?? _pendingSelectionAliasId));

    partial void OnBrokenUserCountChanged(int value)
    {
        _ = value;
        OnPropertyChanged(nameof(HasBrokenUserShortcuts));
    }

    partial void OnIsRunDirectoryOnPathChanged(bool value)
    {
        _ = value;
        OnPropertyChanged(nameof(NeedsRunPathRegistration));
    }

    partial void OnIsLoadingChanged(bool value)
    {
        _ = value;
        OnPropertyChanged(nameof(IsFilteredEmpty));
    }

    partial void OnIsRunningElevatedChanged(bool value)
    {
        _ = value;
        OnPropertyChanged(nameof(UipiGuidanceText));
    }

    partial void OnStatusMessageChanged(string? value)
    {
        _ = value;
        OnPropertyChanged(nameof(HasStatusMessage));
    }

    partial void OnErrorBannerChanged(string? value)
    {
        _ = value;
        OnPropertyChanged(nameof(HasErrorBanner));
    }

    [RelayCommand]
    private async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        await DispatchAsync(() =>
        {
            IsLoading = true;
            ErrorBanner = null;
            IsRunningElevated = _isProcessElevated();
        }).ConfigureAwait(false);

        try
        {
            var pathRegisteredResult = await _userPathRegistrar.IsRunDirectoryRegisteredAsync(cancellationToken)
                .ConfigureAwait(false);
            var pathRegistered = pathRegisteredResult.TryGetSuccess(out var isPathReg) && isPathReg;
            await DispatchAsync(() => IsRunDirectoryOnPath = pathRegistered).ConfigureAwait(false);

            await ReloadCatalogCoreAsync(preferredSelectionAliasId: SelectedShortcut?.AliasId, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            await DispatchAsync(() => IsLoading = false).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private async Task RegisterRunPathAsync(CancellationToken cancellationToken = default)
        => await ExecuteTrackedWriteAsync(
            async writeToken =>
            {
                var result = await _userPathRegistrar.EnsureRunDirectoryRegisteredAsync(writeToken)
                    .ConfigureAwait(false);
                if (!result.TryGetSuccess(out _))
                {
                    result.TryGetFailure(out var failure);
                    var message = _errorCodeLocalizer.FormatFailure(failure);
                    await DispatchAsync(() => ErrorBanner = message).ConfigureAwait(false);
                    return;
                }

                await DispatchAsync(() =>
                {
                    IsRunDirectoryOnPath = true;
                    StatusMessage = _errorCodeLocalizer.Localization.GetStringOrFallback(
                        "Run_Status_PathRegistered",
                        "Added WinRack run/ directory to User PATH.");
                }).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);

    [RelayCommand]
    private async Task ReconcileAsync(CancellationToken cancellationToken = default)
        => await ExecuteTrackedWriteAsync(
            async writeToken =>
            {
                var result = await _shortcutReconciler.ReconcileAsync(writeToken).ConfigureAwait(false);
                if (!result.TryGetSuccess(out var summary))
                {
                    result.TryGetFailure(out var failure);
                    var message = _errorCodeLocalizer.FormatFailure(failure);
                    await DispatchAsync(() => ErrorBanner = message).ConfigureAwait(false);
                    return;
                }

                await ReloadCatalogCoreAsync(preferredSelectionAliasId: SelectedShortcut?.AliasId, writeToken)
                    .ConfigureAwait(false);

                var removedCount = summary.RemovedScoopManagedEntries.Count;
                var preservedCount = summary.PreservedBrokenUserEntries.Count;
                await DispatchAsync(() => StatusMessage = _errorCodeLocalizer.Localization.FormatOrFallback(
                    "Run_Status_Reconciled",
                    $"Reconciled shortcuts: removed {removedCount} dead Scoop link(s), preserved {preservedCount} broken user shortcut(s).",
                    removedCount,
                    preservedCount)).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);

    [RelayCommand]
    private async Task DeleteShortcutAsync(RunShortcutItem? item, CancellationToken cancellationToken = default)
    {
        var target = item ?? SelectedShortcut;
        if (target is null)
        {
            return;
        }

        if (IsReadOnlyDegraded)
        {
            await DispatchAsync(() => ErrorBanner = _errorCodeLocalizer.Localization.GetStringOrFallback(
                "Run_Error_ReadOnlyDegraded",
                "Shortcuts catalog is in read-only recovery mode. Reset the corrupt catalog before saving changes."))
                .ConfigureAwait(false);
            return;
        }

        var confirmTitle = _errorCodeLocalizer.Localization.GetStringOrFallback(
            "Run_Dialog_DeleteTitle",
            "Delete shortcut alias");
        var confirmMessage = _errorCodeLocalizer.Localization.FormatOrFallback(
            "Run_Dialog_DeleteMessage",
            $"Remove Win+R alias '{target.Alias}' and delete its shortcut file?",
            target.Alias);
        var confirmAction = _errorCodeLocalizer.Localization.GetStringOrFallback(
            "Run_Dialog_DeletePrimaryAction",
            "Delete alias");

        var confirmed = await _dialogService.ShowConfirmationAsync(confirmTitle, confirmMessage, confirmAction, closeActionText: null, cancellationToken)
            .ConfigureAwait(false);
        if (!confirmed)
        {
            return;
        }

        await ExecuteTrackedWriteAsync(
            async writeToken =>
            {
                var removeResult = await _catalogService.RemoveAsync(
                    target.AliasId,
                    requireScoopManaged: false,
                    writeToken).ConfigureAwait(false);
                if (removeResult.TryGetFailure(out var failure))
                {
                    var message = _errorCodeLocalizer.FormatFailure(failure);
                    await DispatchAsync(() => ErrorBanner = message).ConfigureAwait(false);
                    return;
                }

                await ReloadCatalogCoreAsync(preferredSelectionAliasId: null, writeToken).ConfigureAwait(false);
                await DispatchAsync(() => StatusMessage = _errorCodeLocalizer.Localization.FormatOrFallback(
                    "Run_Status_DeletedShortcut",
                    $"Deleted Win+R alias '{target.Alias}'.",
                    target.Alias)).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task ResetCorruptCatalogAsync(CancellationToken cancellationToken = default)
    {
        var confirmTitle = _errorCodeLocalizer.Localization.GetStringOrFallback(
            "Run_Dialog_ResetCatalogTitle",
            "Reset corrupt shortcuts catalog");
        var confirmMessage = _errorCodeLocalizer.Localization.GetStringOrFallback(
            "Run_Dialog_ResetCatalogMessage",
            "Create a fresh empty shortcuts.json catalog? The corrupt file backup has already been preserved.");
        var confirmAction = _errorCodeLocalizer.Localization.GetStringOrFallback(
            "Run_Dialog_ResetCatalogPrimaryAction",
            "Reset catalog");

        var confirmed = await _dialogService.ShowConfirmationAsync(confirmTitle, confirmMessage, confirmAction, closeActionText: null, cancellationToken)
            .ConfigureAwait(false);
        if (!confirmed)
        {
            return;
        }

        await ExecuteTrackedWriteAsync(
            async writeToken =>
            {
                var resetResult = await _catalogService.ResetCorruptCatalogAsync(writeToken)
                    .ConfigureAwait(false);
                if (resetResult.TryGetFailure(out var failure))
                {
                    var message = _errorCodeLocalizer.FormatFailure(failure);
                    await DispatchAsync(() => ErrorBanner = message).ConfigureAwait(false);
                    return;
                }

                await ReloadCatalogCoreAsync(preferredSelectionAliasId: null, writeToken).ConfigureAwait(false);
                await DispatchAsync(() => StatusMessage = _errorCodeLocalizer.Localization.GetStringOrFallback(
                    "Run_Status_CatalogReset",
                    "Initialized a fresh shortcuts catalog.")).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task ExecuteTrackedWriteAsync(
        Func<CancellationToken, Task> operation,
        CancellationToken cancellationToken)
        => _ = await ExecuteTrackedWriteAsync(
            async writeToken =>
            {
                await operation(writeToken).ConfigureAwait(false);
                return true;
            },
            cancelledFallbackFactory: static () => false,
            cancellationToken).ConfigureAwait(false);

    private async Task<T> ExecuteTrackedWriteAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        Func<T> cancelledFallbackFactory,
        CancellationToken cancellationToken)
    {
        await DispatchAsync(() =>
        {
            IsBusy = true;
            ErrorBanner = null;
        }).ConfigureAwait(false);

        try
        {
            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var writeScope = _taskDrawer?.TrackWriteOperation(writeCts);
            return await operation(writeCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Ignore cancellation triggered by user-confirmed shutdown mid-write.
            return cancelledFallbackFactory();
        }
        finally
        {
            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() => IsBusy = false).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private void CopyCliLaunch(RunShortcutItem? item)
    {
        var target = item ?? SelectedShortcut;
        if (target is null || _clipboardService is null)
        {
            return;
        }

        _clipboardService.SetText(target.CliLaunchCommand);
        ErrorBanner = null;
        StatusMessage = _errorCodeLocalizer.Localization.FormatOrFallback(
            "Run_Status_CliCopied",
            $"Copied '{target.CliLaunchCommand}' to clipboard.",
            target.CliLaunchCommand);
    }

    [RelayCommand]
    private async Task LaunchShortcutAsync(RunShortcutItem? item, CancellationToken cancellationToken = default)
    {
        var target = item ?? SelectedShortcut;
        if (target is null)
        {
            return;
        }

        if (_shortcutLauncher is null)
        {
            OpenTargetLocation(target);
            return;
        }

        await DispatchAsync(() =>
        {
            ErrorBanner = null;
            StatusMessage = null;
        }).ConfigureAwait(false);

        var launchResult = await _shortcutLauncher.LaunchByAliasIdAsync(target.AliasId, cancellationToken)
            .ConfigureAwait(false);
        await DispatchAsync(() =>
        {
            if (launchResult.TryGetFailure(out var failure))
            {
                ErrorBanner = _errorCodeLocalizer.FormatFailure(failure);
                return;
            }

            StatusMessage = _errorCodeLocalizer.Localization.FormatOrFallback(
                "Run_Status_Launched",
                $"Launched '{target.Alias}' with fresh Registry environment.",
                target.Alias);
        }).ConfigureAwait(false);
    }

    [RelayCommand]
    private void OpenTargetLocation(RunShortcutItem? item)
    {
        var target = item ?? SelectedShortcut;
        if (target is null)
        {
            return;
        }

        if (target.Kind == ShortcutTargetKind.Url)
        {
            _shellLauncher.TryOpenExternalHttpUri(target.TargetPath);
            return;
        }

        if (LocalPathGuard.TryNormalizeLocalPath(target.TargetPath, out var safePath))
        {
            _shellLauncher.RevealInExplorer(safePath);
        }
    }

    [RelayCommand]
    private void OpenRunDirectory()
    {
        if (LocalPathGuard.TryNormalizeLocalPath(_pathProvider.RunDirectory, out var safeRunDir))
        {
            _shellLauncher.RevealInExplorer(safeRunDir);
        }
    }

    private async Task ReloadCatalogCoreAsync(string? preferredSelectionAliasId, CancellationToken cancellationToken)
    {
        var loadResult = await _catalogService.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (!loadResult.TryGetSuccess(out var catalogLoad))
        {
            loadResult.TryGetFailure(out var failure);
            var message = _errorCodeLocalizer.FormatFailure(failure);
            await DispatchAsync(() => ErrorBanner = message).ConfigureAwait(false);
            return;
        }

        var healthResult = await _catalogService.InspectHealthAsync(cancellationToken).ConfigureAwait(false);
        var diagnosticsAvailable = healthResult.TryGetSuccess(out var diagnostics);
        string? healthErrorBanner = null;
        if (!diagnosticsAvailable)
        {
            healthResult.TryGetFailure(out var healthFailure);
            healthErrorBanner = _errorCodeLocalizer.FormatFailure(healthFailure);
            diagnostics = catalogLoad.Document.Items
                .Select(entry => new ShortcutDiagnosticItem(
                    entry,
                    ShortcutHealthStatus.TargetInaccessible,
                    Path.Combine(
                        _pathProvider.RunDirectory,
                        entry.Kind == ShortcutTargetKind.Url ? $"{entry.Alias}.url" : $"{entry.Alias}.lnk"),
                    Detail: healthErrorBanner))
                .ToArray();
        }

        await DispatchAsync(() =>
        {
            _rawEntries = catalogLoad.Document.Items;
            IsReadOnlyDegraded = catalogLoad.IsReadOnlyDegraded;
            CorruptBackupPath = catalogLoad.CorruptBackupPath;
            if (healthErrorBanner is not null)
            {
                ErrorBanner = healthErrorBanner;
            }

            _allItems.Clear();
            var brokenUser = 0;
            var scoopCount = 0;
            var userCount = 0;
            var brokenTotal = 0;
            foreach (var diag in diagnostics!)
            {
                var row = BuildRowItem(diag, isHealthUnknown: !diagnosticsAvailable);
                if (row.IsScoopManaged)
                {
                    scoopCount++;
                }
                else
                {
                    userCount++;
                }

                if (row.IsBroken)
                {
                    brokenTotal++;
                }

                if (diagnosticsAvailable &&
                    diag.Entry.Owner == ShortcutOwner.UserCustom &&
                    diag.Status != ShortcutHealthStatus.Healthy)
                {
                    brokenUser++;
                }

                _allItems.Add(row);
            }

            BrokenUserCount = brokenUser;
            TotalCount = _allItems.Count;
            ScoopManagedCount = scoopCount;
            UserCustomCount = userCount;
            BrokenCount = brokenTotal;
            ApplyFilter(preferredSelectionAliasId);
        }).ConfigureAwait(false);
    }

    private RunShortcutItem BuildRowItem(ShortcutDiagnosticItem diagnostic, bool isHealthUnknown)
    {
        var ownerDisplay = diagnostic.Entry.Owner == ShortcutOwner.ScoopManaged
            ? _errorCodeLocalizer.Localization.GetStringOrFallback("Run_Owner_ScoopManaged", "Scoop")
            : _errorCodeLocalizer.Localization.GetStringOrFallback("Run_Owner_UserCustom", "User");

        var kindDisplay = diagnostic.Entry.Kind switch
        {
            ShortcutTargetKind.Executable => _errorCodeLocalizer.Localization.GetStringOrFallback("Run_Kind_Executable", "Executable"),
            ShortcutTargetKind.Directory => _errorCodeLocalizer.Localization.GetStringOrFallback("Run_Kind_Directory", "Folder"),
            ShortcutTargetKind.Url => _errorCodeLocalizer.Localization.GetStringOrFallback("Run_Kind_Url", "URL"),
            _ => diagnostic.Entry.Kind.ToString(),
        };

        var healthDisplay = isHealthUnknown
            ? _errorCodeLocalizer.Localization.GetStringOrFallback("Run_Health_Unknown", "Unknown")
            : diagnostic.Status switch
            {
                ShortcutHealthStatus.Healthy => _errorCodeLocalizer.Localization.GetStringOrFallback("Run_Health_Healthy", "Healthy"),
                ShortcutHealthStatus.TargetMissing => _errorCodeLocalizer.Localization.GetStringOrFallback("Run_Health_TargetMissing", "Target missing"),
                ShortcutHealthStatus.ShortcutFileMissing => _errorCodeLocalizer.Localization.GetStringOrFallback("Run_Health_ShortcutMissing", "File missing"),
                ShortcutHealthStatus.TargetMismatch => _errorCodeLocalizer.Localization.GetStringOrFallback("Run_Health_TargetMismatch", "Target mismatch"),
                ShortcutHealthStatus.TargetInaccessible => _errorCodeLocalizer.Localization.GetStringOrFallback("Run_Health_TargetInaccessible", "Inaccessible"),
                _ => diagnostic.Status.ToString(),
            };

        return new RunShortcutItem(diagnostic, ownerDisplay, kindDisplay, healthDisplay, isHealthUnknown);
    }

    private void ApplyFilter(string? preferredAliasId = null)
    {
        var pendingId = _pendingSelectionAliasId;
        var targetSelectionId = preferredAliasId ?? SelectedShortcut?.AliasId;
        var query = SearchQuery.Trim();

        FilteredShortcuts.Clear();
        RunShortcutItem? pendingMatch = null;
        RunShortcutItem? nextSelection = null;

        foreach (var item in _allItems)
        {
            if (OwnerFilter == RunOwnerFilter.UserCustom && item.Owner != ShortcutOwner.UserCustom)
            {
                continue;
            }

            if (OwnerFilter == RunOwnerFilter.ScoopManaged && item.Owner != ShortcutOwner.ScoopManaged)
            {
                continue;
            }

            if (OwnerFilter == RunOwnerFilter.Broken && !item.IsBroken)
            {
                continue;
            }

            if (!string.IsNullOrEmpty(query) && !MatchesQuery(item, query))
            {
                continue;
            }

            FilteredShortcuts.Add(item);
            if (pendingId is not null &&
                string.Equals(item.AliasId, pendingId, StringComparison.OrdinalIgnoreCase))
            {
                pendingMatch = item;
            }

            if (targetSelectionId is not null &&
                string.Equals(item.AliasId, targetSelectionId, StringComparison.OrdinalIgnoreCase))
            {
                nextSelection = item;
            }
        }

        if (pendingMatch is not null)
        {
            _pendingSelectionAliasId = null;
            SelectedShortcut = pendingMatch;
        }
        else
        {
            SelectedShortcut = nextSelection ?? FilteredShortcuts.FirstOrDefault();
        }

        OnPropertyChanged(nameof(IsFilteredEmpty));
    }

    private static bool MatchesQuery(RunShortcutItem item, string query)
        => item.Alias.Contains(query, StringComparison.OrdinalIgnoreCase)
            || item.TargetPath.Contains(query, StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrWhiteSpace(item.Arguments) &&
                item.Arguments.Contains(query, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrWhiteSpace(item.Entry.ScoopAppName) &&
                item.Entry.ScoopAppName.Contains(query, StringComparison.OrdinalIgnoreCase));

    private static List<string> EnumerateDefaultDesktopCandidates()
    {
        List<string> candidates = [];
        ReadOnlySpan<Environment.SpecialFolder> folders =
        [
            Environment.SpecialFolder.DesktopDirectory,
            Environment.SpecialFolder.CommonDesktopDirectory,
        ];

        foreach (var folder in folders)
        {
            var path = Environment.GetFolderPath(folder);
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            {
                continue;
            }

            try
            {
                foreach (var file in Directory.EnumerateFiles(path))
                {
                    var ext = Path.GetExtension(file);
                    if (ShortcutDialogInputHelper.BatchSupportedExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
                    {
                        candidates.Add(file);
                    }
                }
            }
            catch (IOException)
            {
                // Skip unreadable Desktop entries without failing the import dialog.
            }
            catch (UnauthorizedAccessException)
            {
                // Skip protected Desktop entries without failing the import dialog.
            }
        }

        return candidates;
    }

    private Task DispatchAsync(Action action) => _uiDispatcher.EnqueueAsync(action);
}
