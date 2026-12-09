using System.Collections.ObjectModel;
using ChonkyBird.WinRack.Core.Launcher.Models;
using ChonkyBird.WinRack.Core.Launcher.Services;
using ChonkyBird.WinRack.Presentation.Localization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ChonkyBird.WinRack.Presentation.ViewModels.Run;

/// <summary>
/// Editable row item inside <see cref="BatchAddShortcutViewModel"/> representing one dropped or desktop shortcut candidate.
/// </summary>
public sealed partial class BatchShortcutCandidateItem : ObservableObject
{
    private readonly Action _onChanged;
    private readonly bool _isInitializing;

    internal BatchShortcutCandidateItem(
        string sourcePath,
        string sourceFileName,
        ShortcutTargetKind kind,
        string kindDisplay,
        string targetPath,
        string? arguments,
        string? workingDirectory,
        string? iconPath,
        string initialAlias,
        bool isUnsupported,
        string? initialErrorMessage,
        Action onChanged)
    {
        SourcePath = sourcePath;
        SourceFileName = sourceFileName;
        Kind = kind;
        KindDisplay = kindDisplay;
        TargetPath = targetPath;
        Arguments = arguments;
        WorkingDirectory = workingDirectory;
        IconPath = iconPath;
        IsUnsupported = isUnsupported;
        _onChanged = onChanged;

        _isInitializing = true;
        IsSelected = !isUnsupported;
        Alias = initialAlias;
        AllowShadowedAlias = false;
        HasHardError = isUnsupported;
        IsShadowedWarning = false;
        StatusMessage = initialErrorMessage;
        _isInitializing = false;
    }

    /// <summary>
    /// Gets the original dropped or desktop file path.
    /// </summary>
    public string SourcePath { get; }

    /// <summary>
    /// Gets the short display file name of the source item.
    /// </summary>
    public string SourceFileName { get; }

    /// <summary>
    /// Gets the resolved target classification.
    /// </summary>
    public ShortcutTargetKind Kind { get; }

    /// <summary>
    /// Gets the localized kind display label.
    /// </summary>
    public string KindDisplay { get; }

    /// <summary>
    /// Gets the resolved executable path, folder path, or HTTP(S) URL.
    /// </summary>
    public string TargetPath { get; }

    /// <summary>
    /// Gets optional arguments extracted from a <c>.lnk</c> source file.
    /// </summary>
    public string? Arguments { get; }

    /// <summary>
    /// Gets optional working directory extracted from a <c>.lnk</c> source file.
    /// </summary>
    public string? WorkingDirectory { get; }

    /// <summary>
    /// Gets optional icon path extracted from a <c>.lnk</c>/<c>.url</c> source file.
    /// </summary>
    public string? IconPath { get; }

    /// <summary>
    /// Gets a value indicating whether the item is an unsupported shortcut type (such as UWP or MSI advertised)
    /// that cannot be imported.
    /// </summary>
    public bool IsUnsupported { get; }

    /// <summary>
    /// Gets a value indicating whether the user may toggle selection for this candidate.
    /// </summary>
    public bool CanToggleSelection => !IsUnsupported;

    /// <summary>
    /// Gets or sets whether this candidate will be created during batch import.
    /// </summary>
    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    /// <summary>
    /// Gets or sets the proposed command alias.
    /// </summary>
    [ObservableProperty]
    public partial string Alias { get; set; }

    /// <summary>
    /// Gets or sets whether overriding a Windows <c>PATH</c> shadow is confirmed for this candidate.
    /// </summary>
    [ObservableProperty]
    public partial bool AllowShadowedAlias { get; set; }

    /// <summary>
    /// Gets or sets the validation or unsupported status text shown below the row.
    /// </summary>
    [ObservableProperty]
    public partial string? StatusMessage { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether an unrecoverable validation error applies.
    /// </summary>
    [ObservableProperty]
    public partial bool HasHardError { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether this candidate's alias shadows an existing <c>PATH</c> executable.
    /// </summary>
    [ObservableProperty]
    public partial bool IsShadowedWarning { get; set; }

    /// <summary>
    /// Gets a value indicating whether <see cref="StatusMessage"/> should be rendered.
    /// </summary>
    public bool HasStatusMessage => !string.IsNullOrWhiteSpace(StatusMessage);

    partial void OnIsSelectedChanged(bool value)
    {
        if (_isInitializing)
        {
            return;
        }

        if (value && IsUnsupported)
        {
            IsSelected = false;
            return;
        }

        _onChanged();
    }

    partial void OnAliasChanged(string value)
    {
        _ = value;
        if (!_isInitializing)
        {
            AllowShadowedAlias = false;
            _onChanged();
        }
    }

    partial void OnAllowShadowedAliasChanged(bool value)
    {
        _ = value;
        if (!_isInitializing)
        {
            _onChanged();
        }
    }

    internal void SetValidationState(bool hasHardError, bool isShadowedWarning, string? statusMessage)
    {
        HasHardError = hasHardError;
        IsShadowedWarning = isShadowedWarning;
        StatusMessage = statusMessage;
        OnPropertyChanged(nameof(HasStatusMessage));
    }
}

/// <summary>
/// Batch shortcut import ViewModel supporting dropped files/folders and Desktop shortcut discovery.
/// </summary>
public sealed partial class BatchAddShortcutViewModel : ObservableObject
{
    private readonly AliasCollisionDetector _collisionDetector;
    private readonly ErrorCodeLocalizer _errorCodeLocalizer;
    private readonly IReadOnlyList<ShortcutEntry> _existingEntries;

    /// <summary>
    /// Initializes a new <see cref="BatchAddShortcutViewModel"/>.
    /// </summary>
    /// <param name="sourcePaths">Candidate file or folder paths to inspect.</param>
    /// <param name="collisionDetector">Alias collision detector.</param>
    /// <param name="errorCodeLocalizer">Localization helper.</param>
    /// <param name="existingEntries">Existing catalog entries for collision detection.</param>
    /// <param name="isDesktopImport">Whether candidates came from Desktop scan (controls dialog heading).</param>
    public BatchAddShortcutViewModel(
        IEnumerable<string> sourcePaths,
        AliasCollisionDetector collisionDetector,
        ErrorCodeLocalizer errorCodeLocalizer,
        IReadOnlyList<ShortcutEntry> existingEntries,
        bool isDesktopImport = false)
    {
        ArgumentNullException.ThrowIfNull(sourcePaths);
        ArgumentNullException.ThrowIfNull(collisionDetector);
        ArgumentNullException.ThrowIfNull(errorCodeLocalizer);
        ArgumentNullException.ThrowIfNull(existingEntries);

        _collisionDetector = collisionDetector;
        _errorCodeLocalizer = errorCodeLocalizer;
        _existingEntries = existingEntries;
        IsDesktopImport = isDesktopImport;

        PopulateCandidates(sourcePaths);
        RevalidateAll();
    }

    /// <summary>
    /// Gets a value indicating whether the dialog was launched for Desktop import vs. drag-and-drop.
    /// </summary>
    public bool IsDesktopImport { get; }

    /// <summary>
    /// Gets the localized dialog title.
    /// </summary>
    public string DialogTitle => IsDesktopImport
        ? _errorCodeLocalizer.Localization.GetStringOrFallback("Run_Batch_DesktopTitle", "Import Desktop shortcuts")
        : _errorCodeLocalizer.Localization.GetStringOrFallback("Run_Batch_DropTitle", "Batch add dropped shortcuts");

    /// <summary>
    /// Gets the candidate rows displayed in the batch review dialog.
    /// </summary>
    public ObservableCollection<BatchShortcutCandidateItem> Items { get; } = [];

    /// <summary>
    /// Gets a value indicating whether no candidate shortcuts were found.
    /// </summary>
    public bool IsEmpty => Items.Count == 0;

    /// <summary>
    /// Gets or sets the number of currently selected valid candidates.
    /// </summary>
    [ObservableProperty]
    public partial int SelectedCount { get; set; }

    /// <summary>
    /// Gets or sets the count of detected unsupported entries.
    /// </summary>
    [ObservableProperty]
    public partial int UnsupportedCount { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether at least one selectable item exists.
    /// </summary>
    [ObservableProperty]
    public partial bool HasImportableItems { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the batch can be committed safely.
    /// </summary>
    [ObservableProperty]
    public partial bool CanConfirm { get; set; }

    /// <summary>
    /// Gets or sets an inline summary of selection and conflict state.
    /// </summary>
    [ObservableProperty]
    public partial string SummaryText { get; set; } = string.Empty;

    /// <summary>
    /// Builds validated upsert requests for every selected candidate.
    /// </summary>
    /// <returns>Ordered list of shortcut requests ready for persistence.</returns>
    public IReadOnlyList<ShortcutUpsertRequest> BuildRequests()
    {
        var requests = new List<ShortcutUpsertRequest>();
        foreach (var item in Items)
        {
            if (!item.IsSelected || item.IsUnsupported)
            {
                continue;
            }

            requests.Add(new ShortcutUpsertRequest(
                Alias: item.Alias.Trim(),
                Kind: item.Kind,
                TargetPath: item.TargetPath,
                Owner: ShortcutOwner.UserCustom,
                Arguments: item.Arguments,
                WorkingDirectory: item.WorkingDirectory,
                IconPath: item.IconPath,
                AllowShadowedAlias: item.AllowShadowedAlias));
        }

        return requests;
    }

    private void PopulateCandidates(IEnumerable<string> sourcePaths)
    {
        var seenSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var reservedAliases = new HashSet<string>(_existingEntries.Select(static e => e.Alias), StringComparer.OrdinalIgnoreCase);

        foreach (var rawPath in sourcePaths)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                continue;
            }

            var trimmed = rawPath.Trim();
            if (!seenSources.Add(trimmed))
            {
                continue;
            }

            var isDirectory = Directory.Exists(trimmed);
            var extension = Path.GetExtension(trimmed);
            if (!isDirectory &&
                !ShortcutDialogInputHelper.BatchSupportedExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            var inspection = ShortcutDialogInputHelper.InspectRawTarget(
                trimmed,
                isDirectory ? ShortcutTargetKind.Directory : ShortcutTargetKind.Executable,
                _errorCodeLocalizer);

            var suggestedAlias = inspection.SuggestedAlias;
            if (inspection.IsValid && !string.IsNullOrWhiteSpace(suggestedAlias))
            {
                suggestedAlias = MakeUniqueBatchAlias(suggestedAlias, reservedAliases);
            }

            var fileName = Path.GetFileName(trimmed.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(fileName))
            {
                fileName = trimmed;
            }

            var candidate = new BatchShortcutCandidateItem(
                sourcePath: trimmed,
                sourceFileName: fileName,
                kind: inspection.Kind,
                kindDisplay: GetKindDisplay(inspection.Kind),
                targetPath: inspection.NormalizedTarget,
                arguments: inspection.Arguments,
                workingDirectory: inspection.WorkingDirectory,
                iconPath: inspection.IconPath,
                initialAlias: suggestedAlias,
                isUnsupported: !inspection.IsValid,
                initialErrorMessage: inspection.ErrorMessage ?? inspection.NoticeMessage,
                onChanged: RevalidateAll);

            Items.Add(candidate);
        }
    }

    private void RevalidateAll()
    {
        var seenSelectedAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var duplicateSelectedAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in Items)
        {
            if (!item.IsSelected || item.IsUnsupported)
            {
                continue;
            }

            var trimmedAlias = item.Alias.Trim();
            if (!string.IsNullOrEmpty(trimmedAlias) && !seenSelectedAliases.Add(trimmedAlias))
            {
                duplicateSelectedAliases.Add(trimmedAlias);
            }
        }

        var selectedCount = 0;
        var unsupportedCount = 0;
        var importableCount = 0;
        var anyBlockingErrorOnSelected = false;

        foreach (var item in Items)
        {
            if (item.IsUnsupported)
            {
                unsupportedCount++;
                continue;
            }

            importableCount++;
            var evaluation = ShortcutDialogInputHelper.EvaluateAlias(
                item.Alias,
                _existingEntries,
                excludeAliasId: null,
                _collisionDetector,
                _errorCodeLocalizer,
                item.IsSelected ? duplicateSelectedAliases : null);

            item.SetValidationState(evaluation.IsHardBlock, evaluation.IsShadowedByPath, evaluation.Message);

            if (item.IsSelected)
            {
                selectedCount++;
                if (evaluation.IsHardBlock || (evaluation.IsShadowedByPath && !item.AllowShadowedAlias))
                {
                    anyBlockingErrorOnSelected = true;
                }
            }
        }

        SelectedCount = selectedCount;
        UnsupportedCount = unsupportedCount;
        HasImportableItems = importableCount > 0;
        CanConfirm = selectedCount > 0 && !anyBlockingErrorOnSelected;
        SummaryText = _errorCodeLocalizer.Localization.FormatOrFallback(
            "Run_Batch_SummaryFormat",
            $"{selectedCount} selected ({unsupportedCount} unsupported)",
            selectedCount,
            unsupportedCount);
    }

    private string GetKindDisplay(ShortcutTargetKind kind)
        => kind switch
        {
            ShortcutTargetKind.Executable => _errorCodeLocalizer.Localization.GetStringOrFallback("Run_Kind_Executable", "Executable"),
            ShortcutTargetKind.Directory => _errorCodeLocalizer.Localization.GetStringOrFallback("Run_Kind_Directory", "Folder"),
            ShortcutTargetKind.Url => _errorCodeLocalizer.Localization.GetStringOrFallback("Run_Kind_Url", "URL"),
            _ => kind.ToString(),
        };

    private string MakeUniqueBatchAlias(string baseAlias, HashSet<string> reservedAliases)
    {
        if (!_collisionDetector.CheckAlias(baseAlias, _existingEntries).IsHardBlock &&
            reservedAliases.Add(baseAlias))
        {
            return baseAlias;
        }

        for (var suffix = 2; suffix < 100; suffix++)
        {
            var suffixText = $"-{suffix}";
            var maxStemLength = 32 - suffixText.Length;
            var stem = baseAlias.Length > maxStemLength ? baseAlias[..maxStemLength] : baseAlias;
            var candidate = ShortcutDialogInputHelper.SanitizeAliasCandidate($"{stem}{suffixText}");
            if (!_collisionDetector.CheckAlias(candidate, _existingEntries).IsHardBlock &&
                reservedAliases.Add(candidate))
            {
                return candidate;
            }
        }

        return baseAlias;
    }
}
