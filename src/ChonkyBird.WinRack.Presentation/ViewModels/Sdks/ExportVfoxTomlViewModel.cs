using System.Collections.Frozen;
using System.Collections.ObjectModel;
using System.ComponentModel;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Core.Vfox.ProjectExport;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ChonkyBird.WinRack.Presentation.ViewModels.Sdks;

/// <summary>
/// Represents a selectable SDK row inside <see cref="ExportVfoxTomlViewModel"/> with live alias-to-SemVer preview.
/// </summary>
public sealed partial class ExportSdkSelectionItem : ObservableObject
{
    private readonly FrozenDictionary<string, string> _aliasToVersion;
    private readonly ErrorCodeLocalizer _errorCodeLocalizer;
    private readonly bool _isInitializing;

    /// <summary>
    /// Initializes a new instance of the <see cref="ExportSdkSelectionItem"/> class.
    /// </summary>
    /// <param name="sdk">Installed SDK inventory entry.</param>
    /// <param name="aliases">Aliases associated with <paramref name="sdk"/>.</param>
    /// <param name="errorCodeLocalizer">UI string localizer for resolution preview hints.</param>
    public ExportSdkSelectionItem(
        VfoxInstalledSdk sdk,
        IReadOnlyList<VfoxAliasEntry> aliases,
        ErrorCodeLocalizer errorCodeLocalizer)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(aliases);
        ArgumentNullException.ThrowIfNull(errorCodeLocalizer);

        _errorCodeLocalizer = errorCodeLocalizer;
        SdkName = sdk.SdkName;

        var aliasMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var choices = new List<string>(
            sdk.Versions
                .Select(static v => v.Version)
                .Distinct(StringComparer.OrdinalIgnoreCase));

        foreach (var a in aliases.Where(a => string.Equals(a.SdkName, sdk.SdkName, StringComparison.OrdinalIgnoreCase)))
        {
            aliasMap[a.AliasName] = a.ResolvedVersion;
            if (!choices.Contains(a.AliasName, StringComparer.OrdinalIgnoreCase))
            {
                choices.Add(a.AliasName);
            }
        }

        _aliasToVersion = aliasMap.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        AvailableChoices = choices;

        var defaultChoice = !string.IsNullOrWhiteSpace(sdk.ActiveGlobalVersion)
            ? sdk.ActiveGlobalVersion
            : choices.FirstOrDefault() ?? string.Empty;

        _isInitializing = true;
        IsSelected = !string.IsNullOrWhiteSpace(sdk.ActiveGlobalVersion);
        SelectedVersionOrAlias = defaultChoice;
        ResolvedSemVerPreview = ComputePreview(defaultChoice);
        _isInitializing = false;
    }

    /// <summary>
    /// Gets the SDK identifier (for example <c>nodejs</c> or <c>java</c>).
    /// </summary>
    public string SdkName { get; }

    /// <summary>
    /// Gets ordered selectable installed versions and aliases for this SDK.
    /// </summary>
    public IReadOnlyList<string> AvailableChoices { get; }

    /// <summary>
    /// Gets or sets a value indicating whether this SDK is included in the exported <c>.vfox.toml</c>.
    /// </summary>
    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    /// <summary>
    /// Gets or sets the selected concrete version or short alias.
    /// </summary>
    [ObservableProperty]
    public partial string SelectedVersionOrAlias { get; set; }

    /// <summary>
    /// Gets a localized preview showing whether an alias inverts to an exact SemVer before writing.
    /// </summary>
    [ObservableProperty]
    public partial string ResolvedSemVerPreview { get; set; }

    partial void OnSelectedVersionOrAliasChanged(string value)
    {
        if (_isInitializing)
        {
            return;
        }

        ResolvedSemVerPreview = ComputePreview(value);
    }

    private string ComputePreview(string selection)
    {
        if (string.IsNullOrWhiteSpace(selection))
        {
            return string.Empty;
        }

        var trimmed = selection.Trim();
        if (_aliasToVersion.TryGetValue(trimmed, out var resolved))
        {
            return _errorCodeLocalizer.Localization.FormatOrFallback(
                "Sdks_Export_PreviewAliasResolved",
                $"Alias '{trimmed}' -> {resolved}",
                trimmed,
                resolved);
        }

        return _errorCodeLocalizer.Localization.FormatOrFallback(
            "Sdks_Export_PreviewExact",
            $"Exact SemVer: {trimmed}",
            trimmed);
    }
}

/// <summary>
/// ViewModel backing the Export <c>.vfox.toml</c> modal dialog, performing local-path safety checks,
/// existing <c>.vfox.toml</c> detection, alias-to-SemVer inversion, and write-mode selection.
/// </summary>
public sealed partial class ExportVfoxTomlViewModel : ObservableObject, IDisposable
{
    private readonly IVfoxTomlGenerator _tomlGenerator;
    private readonly IFilePickerService _filePickerService;
    private readonly ErrorCodeLocalizer _errorCodeLocalizer;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly TaskDrawerViewModel? _taskDrawer;
    private readonly bool _isInitializing;

    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="ExportVfoxTomlViewModel"/> class.
    /// </summary>
    /// <param name="installedSdks">Current installed SDK inventory.</param>
    /// <param name="aliases">Current defined short aliases.</param>
    /// <param name="tomlGenerator"><c>.vfox.toml</c> CST generator service.</param>
    /// <param name="filePickerService">Native folder picker service.</param>
    /// <param name="errorCodeLocalizer">UI string and error localizer.</param>
    /// <param name="uiDispatcher">UI thread dispatcher.</param>
    /// <param name="taskDrawer">Optional drawer tracker protecting active writes on close.</param>
    public ExportVfoxTomlViewModel(
        IReadOnlyList<VfoxInstalledSdk> installedSdks,
        IReadOnlyList<VfoxAliasEntry> aliases,
        IVfoxTomlGenerator tomlGenerator,
        IFilePickerService filePickerService,
        ErrorCodeLocalizer errorCodeLocalizer,
        IUiDispatcher uiDispatcher,
        TaskDrawerViewModel? taskDrawer = null)
    {
        ArgumentNullException.ThrowIfNull(installedSdks);
        ArgumentNullException.ThrowIfNull(aliases);
        ArgumentNullException.ThrowIfNull(tomlGenerator);
        ArgumentNullException.ThrowIfNull(filePickerService);
        ArgumentNullException.ThrowIfNull(errorCodeLocalizer);
        ArgumentNullException.ThrowIfNull(uiDispatcher);

        _tomlGenerator = tomlGenerator;
        _filePickerService = filePickerService;
        _errorCodeLocalizer = errorCodeLocalizer;
        _uiDispatcher = uiDispatcher;
        _taskDrawer = taskDrawer;

        _isInitializing = true;
        ProjectDirectory = string.Empty;
        ExistingTomlDetected = false;
        WriteMode = VfoxTomlWriteMode.IncrementalMerge;
        IsExporting = false;
        ErrorMessage = null;
        LastResult = null;
        _isInitializing = false;

        foreach (var sdk in installedSdks)
        {
            if (sdk.Versions.Count == 0)
            {
                continue;
            }

            var item = new ExportSdkSelectionItem(sdk, aliases, errorCodeLocalizer);
            item.PropertyChanged += OnItemPropertyChanged;
            Items.Add(item);
        }

        OnPropertyChanged(nameof(HasExportableSdks));
        OnPropertyChanged(nameof(CanExport));
    }

    /// <summary>
    /// Gets or sets the target local project directory receiving <c>.vfox.toml</c>.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExport))]
    public partial string ProjectDirectory { get; set; }

    /// <summary>
    /// Gets a value indicating whether <c>.vfox.toml</c> already exists in <see cref="ProjectDirectory"/>.
    /// </summary>
    [ObservableProperty]
    public partial bool ExistingTomlDetected { get; set; }

    /// <summary>
    /// Gets or sets whether export uses incremental CST merge or clean overwrite.
    /// </summary>
    [ObservableProperty]
    public partial VfoxTomlWriteMode WriteMode { get; set; }

    /// <summary>
    /// Gets a value indicating whether export generation is currently running.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExport))]
    public partial bool IsExporting { get; set; }

    /// <summary>
    /// Gets the latest export validation or I/O error message, if any.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasErrorMessage))]
    public partial string? ErrorMessage { get; set; }

    /// <summary>
    /// Gets the persisted generation result once export succeeds.
    /// </summary>
    public VfoxTomlGenerationResult? LastResult { get; private set; }

    /// <summary>
    /// Gets a value indicating whether <see cref="ErrorMessage"/> is populated.
    /// </summary>
    public bool HasErrorMessage => !string.IsNullOrWhiteSpace(ErrorMessage);

    /// <summary>
    /// Gets a value indicating whether at least one installed SDK version exists for export.
    /// </summary>
    public bool HasExportableSdks => Items.Count > 0;

    /// <summary>
    /// Gets a value indicating whether directory validation passes and at least one SDK row is selected.
    /// </summary>
    public bool CanExport
        => !IsExporting &&
           LocalPathGuard.TryNormalizeLocalPath(ProjectDirectory, out _) &&
           Items.Any(static i => i.IsSelected && !string.IsNullOrWhiteSpace(i.SelectedVersionOrAlias));

    /// <summary>
    /// Gets selectable SDK rows shown in the dialog.
    /// </summary>
    public ObservableCollection<ExportSdkSelectionItem> Items { get; } = [];

    /// <summary>
    /// Executes alias inversion and writes <c>.vfox.toml</c> into <see cref="ProjectDirectory"/>.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><see langword="true"/> when generation succeeded; otherwise <see langword="false"/> with <see cref="ErrorMessage"/> populated.</returns>
    public async Task<bool> ExportAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(ProjectDirectory))
        {
            ErrorMessage = _errorCodeLocalizer.Localization.GetStringOrFallback(
                "Sdks_Export_Error_DirectoryRequired",
                "Choose a target project directory.");
            return false;
        }

        var selections = Items
            .Where(static i => i.IsSelected && !string.IsNullOrWhiteSpace(i.SelectedVersionOrAlias))
            .Select(static i => new VfoxTomlSelection(i.SdkName, i.SelectedVersionOrAlias.Trim()))
            .ToArray();

        if (selections.Length == 0)
        {
            ErrorMessage = _errorCodeLocalizer.Localization.GetStringOrFallback(
                "Sdks_Export_Error_SelectSdk",
                "Select at least one SDK version to export.");
            return false;
        }

        await _uiDispatcher.EnqueueAsync(() =>
        {
            IsExporting = true;
            ErrorMessage = null;
        }).ConfigureAwait(false);

        try
        {
            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var writeScope = _taskDrawer?.TrackWriteOperation(writeCts);

            var genResult = await _tomlGenerator.GenerateAsync(
                ProjectDirectory,
                selections,
                WriteMode,
                writeCts.Token).ConfigureAwait(false);

            var succeeded = false;
            await _uiDispatcher.EnqueueAsync(() =>
            {
                if (_disposed)
                {
                    return;
                }

                if (genResult.TryGetSuccess(out var generated))
                {
                    LastResult = generated;
                    ExistingTomlDetected = true;
                    succeeded = true;
                }
                else if (genResult.TryGetFailure(out var failure))
                {
                    ErrorMessage = _errorCodeLocalizer.FormatFailure(failure);
                }
            }).ConfigureAwait(false);

            return succeeded;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() =>
            {
                if (!_disposed)
                {
                    IsExporting = false;
                }
            }).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private async Task BrowseProjectDirectoryAsync(CancellationToken cancellationToken = default)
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
                ProjectDirectory = picked;
                ErrorMessage = null;
            }
        }).ConfigureAwait(false);
    }

    partial void OnProjectDirectoryChanged(string value)
    {
        if (_isInitializing)
        {
            return;
        }

        ErrorMessage = null;
        ExistingTomlDetected = LocalPathGuard.TryNormalizeLocalPath(value, out var normalizedDir) &&
                               File.Exists(Path.Combine(normalizedDir, ".vfox.toml"));
    }

    private void OnItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ExportSdkSelectionItem.IsSelected) or nameof(ExportSdkSelectionItem.SelectedVersionOrAlias))
        {
            OnPropertyChanged(nameof(CanExport));
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var item in Items)
        {
            item.PropertyChanged -= OnItemPropertyChanged;
        }
    }
}
