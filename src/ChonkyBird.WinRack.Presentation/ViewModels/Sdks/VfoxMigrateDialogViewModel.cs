namespace ChonkyBird.WinRack.Presentation.ViewModels.Sdks;

/// <summary>
/// User decision returned from the <c>vfox</c> storage directory change modal dialog.
/// </summary>
public enum VfoxStorageChangeDecision
{
    /// <summary>
    /// User cancelled changing <c>storage.sdkPath</c>.
    /// </summary>
    Cancel = 0,

    /// <summary>
    /// Migrate existing SDK installations using <c>vfox migrate "&lt;target&gt;"</c>.
    /// </summary>
    MigrateWithVfox = 1,

    /// <summary>
    /// Update only <c>storage.sdkPath</c> in <c>config.yaml</c> without moving files.
    /// </summary>
    UpdateConfigOnly = 2,
}

/// <summary>
/// ViewModel payload presented when changing <c>vfox</c> <c>storage.sdkPath</c> so the user can choose
/// between running <c>vfox migrate</c> or updating only <c>config.yaml</c>.
/// </summary>
public sealed class VfoxMigrateDialogViewModel
{
    /// <summary>
    /// Initializes a new instance of the <see cref="VfoxMigrateDialogViewModel"/> class.
    /// </summary>
    /// <param name="currentStoragePath">Currently configured or default SDK storage path.</param>
    /// <param name="targetStoragePath">Validated local destination directory path.</param>
    /// <param name="installedSdksCount">Number of installed SDK plugins currently detected.</param>
    public VfoxMigrateDialogViewModel(
        string currentStoragePath,
        string targetStoragePath,
        int installedSdksCount)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetStoragePath);

        CurrentStoragePath = string.IsNullOrWhiteSpace(currentStoragePath) ? "(default)" : currentStoragePath;
        TargetStoragePath = targetStoragePath;
        InstalledSdksCount = Math.Max(0, installedSdksCount);
        MigrateCommandPreview = $"vfox migrate \"{targetStoragePath}\"";
        ConfigOnlyCommandPreview = $"vfox config storage.sdkPath \"{targetStoragePath}\"";
    }

    /// <summary>
    /// Gets the previous or default <c>storage.sdkPath</c> value.
    /// </summary>
    public string CurrentStoragePath { get; }

    /// <summary>
    /// Gets the validated local destination path.
    /// </summary>
    public string TargetStoragePath { get; }

    /// <summary>
    /// Gets the number of installed SDK plugins detected in the current environment.
    /// </summary>
    public int InstalledSdksCount { get; }

    /// <summary>
    /// Gets the preview command string for <c>vfox migrate</c>.
    /// </summary>
    public string MigrateCommandPreview { get; }

    /// <summary>
    /// Gets the preview command string for config-only update.
    /// </summary>
    public string ConfigOnlyCommandPreview { get; }
}
