using System.ComponentModel;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Launcher.Interop;
using ChonkyBird.WinRack.Core.Launcher.Models;
using ChonkyBird.WinRack.Core.Launcher.Services;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ChonkyBird.WinRack.Presentation.ViewModels.Run;

/// <summary>
/// Modal dialog state and validation logic for adding or editing a WinRack shortcut alias.
/// </summary>
public sealed partial class AddShortcutDialogViewModel : ObservableObject
{
    private readonly AliasCollisionDetector _collisionDetector;
    private readonly ErrorCodeLocalizer _errorCodeLocalizer;
    private readonly IFilePickerService _filePickerService;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly IReadOnlyList<ShortcutEntry> _existingEntries;
    private readonly bool _isInitializing;
    private bool _suppressTargetAutoParse;
    private string? _rejectedTargetInput;
    private string? _rejectedTargetErrorMessage;

    /// <summary>
    /// Initializes a new <see cref="AddShortcutDialogViewModel"/>.
    /// </summary>
    /// <param name="collisionDetector">Alias syntax, reserved word, and PATH collision checker.</param>
    /// <param name="errorCodeLocalizer">Localized strings provider.</param>
    /// <param name="filePickerService">Host file and folder picker service.</param>
    /// <param name="uiDispatcher">UI thread dispatcher.</param>
    /// <param name="existingEntries">Current catalog entries for duplicate-alias checking.</param>
    /// <param name="editingEntry">Optional existing shortcut entry when editing.</param>
    /// <param name="prefillTargetPath">Optional local file, shortcut, or directory path passed via <c>--add-launch</c>.</param>
    public AddShortcutDialogViewModel(
        AliasCollisionDetector collisionDetector,
        ErrorCodeLocalizer errorCodeLocalizer,
        IFilePickerService filePickerService,
        IUiDispatcher uiDispatcher,
        IReadOnlyList<ShortcutEntry> existingEntries,
        ShortcutEntry? editingEntry = null,
        string? prefillTargetPath = null)
    {
        ArgumentNullException.ThrowIfNull(collisionDetector);
        ArgumentNullException.ThrowIfNull(errorCodeLocalizer);
        ArgumentNullException.ThrowIfNull(filePickerService);
        ArgumentNullException.ThrowIfNull(uiDispatcher);
        ArgumentNullException.ThrowIfNull(existingEntries);

        _collisionDetector = collisionDetector;
        _errorCodeLocalizer = errorCodeLocalizer;
        _filePickerService = filePickerService;
        _uiDispatcher = uiDispatcher;
        _existingEntries = existingEntries;

        IsEditMode = editingEntry is not null;
        EditingAliasId = editingEntry?.AliasId;
        EditingOwner = editingEntry?.Owner ?? ShortcutOwner.UserCustom;
        EditingScoopScope = editingEntry?.ScoopScope;
        EditingScoopAppName = editingEntry?.ScoopAppName;

        _isInitializing = true;
        if (editingEntry is not null)
        {
            Alias = editingEntry.Alias;
            Kind = editingEntry.Kind;
            TargetPath = editingEntry.TargetPath;
            Arguments = editingEntry.Arguments ?? string.Empty;
            WorkingDirectory = editingEntry.WorkingDirectory ?? string.Empty;
            IconPath = editingEntry.IconPath ?? string.Empty;
            ForceShadowedOverride = false;
        }
        else
        {
            Alias = string.Empty;
            Kind = ShortcutTargetKind.Executable;
            TargetPath = string.Empty;
            Arguments = string.Empty;
            WorkingDirectory = string.Empty;
            IconPath = string.Empty;
            ForceShadowedOverride = false;
        }

        AliasValidationMessage = null;
        TargetValidationMessage = null;
        NormalizationNotice = null;
        SaveErrorMessage = null;
        HasHardAliasError = false;
        IsShadowedByPathWarning = false;
        ShadowingPathsDisplay = string.Empty;
        CanConfirm = false;
        _isInitializing = false;

        if (!string.IsNullOrWhiteSpace(prefillTargetPath))
        {
            ApplyTargetInput(prefillTargetPath, overwriteAliasIfEmpty: true);
        }
        else
        {
            Revalidate();
        }
    }

    /// <summary>
    /// Gets a value indicating whether the dialog is editing an existing shortcut entry.
    /// </summary>
    public bool IsEditMode { get; }

    /// <summary>
    /// Gets the identifier of the entry being edited, or <see langword="null"/> when adding.
    /// </summary>
    public string? EditingAliasId { get; }

    /// <summary>
    /// Gets the preserved ownership mode for the shortcut entry.
    /// </summary>
    public ShortcutOwner EditingOwner { get; }

    /// <summary>
    /// Gets the preserved Scoop scope when editing a Scoop-managed shortcut.
    /// </summary>
    public ShortcutScoopScope? EditingScoopScope { get; }

    /// <summary>
    /// Gets the preserved Scoop app name when editing a Scoop-managed shortcut.
    /// </summary>
    public string? EditingScoopAppName { get; }

    /// <summary>
    /// Gets the dialog title aligned with add vs. edit mode.
    /// </summary>
    public string DialogTitle => IsEditMode
        ? _errorCodeLocalizer.Localization.GetStringOrFallback("Run_Dialog_EditTitle", "Edit shortcut alias")
        : _errorCodeLocalizer.Localization.GetStringOrFallback("Run_Dialog_AddTitle", "Add shortcut alias");

    /// <summary>
    /// Gets the list of available target kinds for selector binding.
    /// </summary>
    public IReadOnlyList<ShortcutTargetKind> AvailableKinds { get; } =
    [
        ShortcutTargetKind.Executable,
        ShortcutTargetKind.Directory,
        ShortcutTargetKind.Url,
    ];

    /// <summary>
    /// Gets or sets the Win+R command alias.
    /// </summary>
    [ObservableProperty]
    public partial string Alias { get; set; }

    /// <summary>
    /// Gets or sets the shortcut target kind.
    /// </summary>
    [ObservableProperty]
    public partial ShortcutTargetKind Kind { get; set; }

    /// <summary>
    /// Gets or sets the local executable path, directory path, or HTTP(S) URL.
    /// </summary>
    [ObservableProperty]
    public partial string TargetPath { get; set; }

    /// <summary>
    /// Gets or sets optional command-line arguments for executable shortcuts.
    /// </summary>
    [ObservableProperty]
    public partial string Arguments { get; set; }

    /// <summary>
    /// Gets or sets optional working directory for executable shortcuts.
    /// </summary>
    [ObservableProperty]
    public partial string WorkingDirectory { get; set; }

    /// <summary>
    /// Gets or sets optional custom icon file path.
    /// </summary>
    [ObservableProperty]
    public partial string IconPath { get; set; }

    /// <summary>
    /// Gets or sets alias validation error or warning text.
    /// </summary>
    [ObservableProperty]
    public partial string? AliasValidationMessage { get; set; }

    /// <summary>
    /// Gets or sets target path or URL validation error text.
    /// </summary>
    [ObservableProperty]
    public partial string? TargetValidationMessage { get; set; }

    /// <summary>
    /// Gets or sets a non-blocking informational notice (for example Scoop path normalization or parsed <c>.lnk</c> metadata).
    /// </summary>
    [ObservableProperty]
    public partial string? NormalizationNotice { get; set; }

    /// <summary>
    /// Gets or sets an inline save error returned by the catalog service when persistence fails.
    /// </summary>
    [ObservableProperty]
    public partial string? SaveErrorMessage { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether an unrecoverable alias error blocks saving.
    /// </summary>
    [ObservableProperty]
    public partial bool HasHardAliasError { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the alias is shadowed on Windows <c>PATH</c> and requires confirmation.
    /// </summary>
    [ObservableProperty]
    public partial bool IsShadowedByPathWarning { get; set; }

    /// <summary>
    /// Gets or sets formatted conflicting paths detected on Windows <c>PATH</c>.
    /// </summary>
    [ObservableProperty]
    public partial string ShadowingPathsDisplay { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the user explicitly confirmed overriding a <c>PATH</c>-shadowed alias.
    /// </summary>
    [ObservableProperty]
    public partial bool ForceShadowedOverride { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the primary save action is currently allowed.
    /// </summary>
    [ObservableProperty]
    public partial bool CanConfirm { get; set; }

    /// <summary>
    /// Gets a value indicating whether executable-only fields (arguments, working directory) are applicable.
    /// </summary>
    public bool ShowExecutableOptions => Kind == ShortcutTargetKind.Executable;

    /// <summary>
    /// Gets a value indicating whether a local browse button should be enabled for the active target kind.
    /// </summary>
    public bool CanBrowseTarget => Kind != ShortcutTargetKind.Url;

    /// <summary>
    /// Gets a value indicating whether <see cref="AliasValidationMessage"/> should be shown.
    /// </summary>
    public bool HasAliasValidationMessage => !string.IsNullOrWhiteSpace(AliasValidationMessage);

    /// <summary>
    /// Gets a value indicating whether <see cref="TargetValidationMessage"/> should be shown.
    /// </summary>
    public bool HasTargetValidationMessage => !string.IsNullOrWhiteSpace(TargetValidationMessage);

    /// <summary>
    /// Gets a value indicating whether <see cref="NormalizationNotice"/> should be shown.
    /// </summary>
    public bool HasNormalizationNotice => !string.IsNullOrWhiteSpace(NormalizationNotice);

    /// <summary>
    /// Gets a value indicating whether <see cref="SaveErrorMessage"/> should be displayed.
    /// </summary>
    public bool HasSaveError => !string.IsNullOrWhiteSpace(SaveErrorMessage);

    /// <summary>
    /// Parses a file, shortcut, folder, or URL target string, expanding <c>.lnk</c>/<c>.url</c> metadata and
    /// normalizing Scoop versioned paths where applicable.
    /// </summary>
    /// <param name="rawTarget">Raw local path or URL input.</param>
    /// <param name="overwriteAliasIfEmpty">When <see langword="true"/>, fills <see cref="Alias"/> if empty.</param>
    public void ApplyTargetInput(string? rawTarget, bool overwriteAliasIfEmpty)
    {
        var inspection = ShortcutDialogInputHelper.InspectRawTarget(rawTarget, Kind, _errorCodeLocalizer);

        _suppressTargetAutoParse = true;
        try
        {
            if (inspection.IsValid)
            {
                _rejectedTargetInput = null;
                _rejectedTargetErrorMessage = null;
            }
            else
            {
                _rejectedTargetInput = NormalizeComparableLocalPath(inspection.NormalizedTarget);
                _rejectedTargetErrorMessage = inspection.ErrorMessage;
            }

            Kind = inspection.Kind;
            TargetPath = inspection.NormalizedTarget;
            SaveErrorMessage = null;

            if (inspection.IsValid && inspection.WasImportedFromShortcutFile)
            {
                Arguments = inspection.Arguments ?? string.Empty;
                WorkingDirectory = inspection.WorkingDirectory ?? string.Empty;
                IconPath = inspection.IconPath ?? string.Empty;
            }
            else if (inspection.IsValid)
            {
                if (!string.IsNullOrWhiteSpace(inspection.Arguments))
                {
                    Arguments = inspection.Arguments;
                }

                if (!string.IsNullOrWhiteSpace(inspection.WorkingDirectory))
                {
                    WorkingDirectory = inspection.WorkingDirectory;
                }

                if (!string.IsNullOrWhiteSpace(inspection.IconPath))
                {
                    IconPath = inspection.IconPath;
                }
            }

            if (overwriteAliasIfEmpty &&
                string.IsNullOrWhiteSpace(Alias) &&
                !string.IsNullOrWhiteSpace(inspection.SuggestedAlias))
            {
                Alias = inspection.SuggestedAlias;
            }

            NormalizationNotice = inspection.NoticeMessage;
            OnPropertyChanged(nameof(HasNormalizationNotice));
        }
        finally
        {
            _suppressTargetAutoParse = false;
        }

        Revalidate(inspection);
    }

    /// <summary>
    /// Builds the validated <see cref="ShortcutUpsertRequest"/> from the dialog inputs.
    /// </summary>
    /// <returns>The request payload ready for <see cref="IShortcutCatalogService"/>.</returns>
    public ShortcutUpsertRequest BuildRequest()
    {
        string normalizedTarget;
        if (Kind == ShortcutTargetKind.Url)
        {
            normalizedTarget = NativeShortcutFileService.TryValidateHttpUrl(TargetPath, out var validUrl)
                ? validUrl
                : TargetPath.Trim();
        }
        else
        {
            var localCandidate = LocalPathGuard.TryNormalizeLocalPath(TargetPath, out var validLocal)
                ? validLocal
                : TargetPath.Trim();
            normalizedTarget = NativeShortcutFileService.NormalizeScoopVersionedPath(localCandidate, out _);
        }

        return new ShortcutUpsertRequest(
            Alias: Alias.Trim(),
            Kind: Kind,
            TargetPath: normalizedTarget,
            Owner: EditingOwner,
            ScoopScope: EditingScoopScope,
            ScoopAppName: EditingScoopAppName,
            Arguments: ShowExecutableOptions ? ShortcutDialogInputHelper.NullIfWhiteSpace(Arguments) : null,
            WorkingDirectory: ShowExecutableOptions ? ShortcutDialogInputHelper.NullIfWhiteSpace(WorkingDirectory) : null,
            IconPath: ShortcutDialogInputHelper.NullIfWhiteSpace(IconPath),
            AllowShadowedAlias: ForceShadowedOverride);
    }

    /// <inheritdoc />
    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (_isInitializing || _suppressTargetAutoParse)
        {
            return;
        }

        if (e.PropertyName is nameof(WorkingDirectory) or nameof(IconPath) or nameof(ForceShadowedOverride))
        {
            Revalidate();
        }
    }

    partial void OnSaveErrorMessageChanged(string? value)
    {
        _ = value;
        OnPropertyChanged(nameof(HasSaveError));
    }

    partial void OnAliasChanged(string value)
    {
        _ = value;
        if (!_isInitializing)
        {
            SaveErrorMessage = null;
            ForceShadowedOverride = false;
            Revalidate();
        }
    }

    partial void OnKindChanged(ShortcutTargetKind value)
    {
        _ = value;
        OnPropertyChanged(nameof(ShowExecutableOptions));
        OnPropertyChanged(nameof(CanBrowseTarget));
        if (!_isInitializing)
        {
            SaveErrorMessage = null;
            Revalidate();
        }
    }

    partial void OnTargetPathChanged(string value)
    {
        if (_isInitializing || _suppressTargetAutoParse)
        {
            return;
        }

        SaveErrorMessage = null;
        var comparableInput = NormalizeComparableLocalPath(value);
        if (_rejectedTargetInput is not null &&
            !string.Equals(comparableInput, _rejectedTargetInput, StringComparison.OrdinalIgnoreCase))
        {
            _rejectedTargetInput = null;
            _rejectedTargetErrorMessage = null;
        }

        var extension = Path.GetExtension(comparableInput);
        if ((string.Equals(extension, ".lnk", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(extension, ".url", StringComparison.OrdinalIgnoreCase)) &&
            LocalPathGuard.TryNormalizeLocalPath(comparableInput, out var safeShortcutPath) &&
            File.Exists(safeShortcutPath))
        {
            ApplyTargetInput(safeShortcutPath, overwriteAliasIfEmpty: true);
            return;
        }

        Revalidate();
    }

    [RelayCommand]
    private async Task BrowseTargetAsync(CancellationToken cancellationToken = default)
    {
        if (Kind == ShortcutTargetKind.Url)
        {
            return;
        }

        var picked = Kind == ShortcutTargetKind.Directory
            ? await _filePickerService.PickFolderAsync(cancellationToken).ConfigureAwait(false)
            : await _filePickerService.PickFileAsync(ShortcutDialogInputHelper.TargetFileFilters, cancellationToken)
                .ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(picked))
        {
            await _uiDispatcher.EnqueueAsync(() => ApplyTargetInput(picked, overwriteAliasIfEmpty: true))
                .ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private async Task BrowseWorkingDirectoryAsync(CancellationToken cancellationToken = default)
    {
        var picked = await _filePickerService.PickFolderAsync(cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(picked))
        {
            await _uiDispatcher.EnqueueAsync(() => WorkingDirectory = picked).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private async Task BrowseIconAsync(CancellationToken cancellationToken = default)
    {
        var picked = await _filePickerService.PickFileAsync(ShortcutDialogInputHelper.IconFileFilters, cancellationToken)
            .ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(picked))
        {
            await _uiDispatcher.EnqueueAsync(() => IconPath = picked).ConfigureAwait(false);
        }
    }

    private void Revalidate(TargetInspectionResult? precomputedInspection = null)
    {
        var targetValid = ValidateTarget(precomputedInspection);
        var aliasEval = ShortcutDialogInputHelper.EvaluateAlias(
            Alias,
            _existingEntries,
            EditingAliasId,
            _collisionDetector,
            _errorCodeLocalizer);

        HasHardAliasError = aliasEval.IsHardBlock;
        IsShadowedByPathWarning = aliasEval.IsShadowedByPath;
        ShadowingPathsDisplay = aliasEval.ShadowingPaths.Count > 0
            ? string.Join(Environment.NewLine, aliasEval.ShadowingPaths)
            : string.Empty;
        AliasValidationMessage = aliasEval.Message;
        OnPropertyChanged(nameof(HasAliasValidationMessage));

        var shadowCleared = !IsShadowedByPathWarning || ForceShadowedOverride;
        CanConfirm = targetValid && !HasHardAliasError && shadowCleared;
    }

    private bool ValidateTarget(TargetInspectionResult? precomputedInspection)
    {
        if (precomputedInspection is not null && !precomputedInspection.IsValid)
        {
            TargetValidationMessage = precomputedInspection.ErrorMessage;
            OnPropertyChanged(nameof(HasTargetValidationMessage));
            return false;
        }

        if (precomputedInspection is null &&
            _rejectedTargetInput is not null &&
            string.Equals(NormalizeComparableLocalPath(TargetPath), _rejectedTargetInput, StringComparison.OrdinalIgnoreCase))
        {
            TargetValidationMessage = _rejectedTargetErrorMessage;
            OnPropertyChanged(nameof(HasTargetValidationMessage));
            return false;
        }

        string? error = null;
        if (string.IsNullOrWhiteSpace(TargetPath))
        {
            error = _errorCodeLocalizer.Localization.GetStringOrFallback(
                "Run_Validation_TargetRequired",
                "Enter an executable path, folder path, or HTTP(S) URL.");
        }
        else if (Kind == ShortcutTargetKind.Url)
        {
            if (!NativeShortcutFileService.TryValidateHttpUrl(TargetPath, out _))
            {
                error = _errorCodeLocalizer.Localization.GetStringOrFallback(
                    "Run_Validation_InvalidUrl",
                    "Enter a valid http:// or https:// URL.");
            }
        }
        else
        {
            var trimmedTarget = TargetPath.Trim();
            if (trimmedTarget.StartsWith("shell:", StringComparison.OrdinalIgnoreCase) ||
                trimmedTarget.StartsWith("::{", StringComparison.OrdinalIgnoreCase) ||
                trimmedTarget.EndsWith(".appref-ms", StringComparison.OrdinalIgnoreCase))
            {
                error = _errorCodeLocalizer.Localization.GetStringOrFallback(
                    "Run_Validation_UnsupportedTarget",
                    "UWP apps (shell:AppsFolder) and Windows Installer advertised shortcuts are not supported.");
            }
            else if (!LocalPathGuard.TryNormalizeLocalPath(trimmedTarget, out _))
            {
                error = _errorCodeLocalizer.Localization.GetStringOrFallback(
                    "Run_Validation_InvalidTarget",
                    "Target must be a valid local drive-rooted path or an http(s) URL.");
            }
        }

        if (error is null &&
            ShowExecutableOptions &&
            !string.IsNullOrWhiteSpace(WorkingDirectory) &&
            !LocalPathGuard.TryNormalizeLocalPath(WorkingDirectory, out _))
        {
            error = _errorCodeLocalizer.Localization.GetStringOrFallback(
                "Run_Validation_InvalidWorkingDirectory",
                "Working directory must be a valid local drive-rooted path.");
        }

        if (error is null &&
            !string.IsNullOrWhiteSpace(IconPath) &&
            !LocalPathGuard.TryNormalizeLocalPath(IconPath, out _))
        {
            error = _errorCodeLocalizer.Localization.GetStringOrFallback(
                "Run_Validation_InvalidIconPath",
                "Icon path must be a valid local drive-rooted path.");
        }

        TargetValidationMessage = error;
        OnPropertyChanged(nameof(HasTargetValidationMessage));
        return error is null;
    }

    private static string NormalizeComparableLocalPath(string? value)
        => LocalPathGuard.TryNormalizeLocalPath(value, out var normalized)
            ? normalized
            : value?.Trim().Trim('"') ?? string.Empty;
}
