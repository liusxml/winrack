using ChonkyBird.WinRack.Core.Orchestration.Terminal;

namespace ChonkyBird.WinRack.Presentation.ViewModels.Terminal;

/// <summary>
/// ViewModel payload presented inside the confirmation dialog before writing WinRack's fenced managed block
/// into the current user's PowerShell <c>$PROFILE</c>.
/// </summary>
public sealed class ProfileWriteConfirmDialogViewModel
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ProfileWriteConfirmDialogViewModel"/> class.
    /// </summary>
    /// <param name="profilePath">Validated local path of the target PowerShell <c>$PROFILE</c> file.</param>
    /// <param name="selection">Selected initialization components.</param>
    /// <param name="previewSnippet">Exact fenced managed block text to write.</param>
    /// <param name="selectedComponentsSummary">Human-readable summary of included components.</param>
    /// <param name="detectedExternalComponents">Components already configured outside WinRack's fence that will be skipped.</param>
    /// <param name="executionPolicyStatus">Current PowerShell execution policy inspection status.</param>
    /// <param name="isExistingManagedBlock"><see langword="true"/> when updating an existing managed block in place.</param>
    public ProfileWriteConfirmDialogViewModel(
        string profilePath,
        ProfileSnippetSelection selection,
        string previewSnippet,
        string selectedComponentsSummary,
        IReadOnlyList<string> detectedExternalComponents,
        PowerShellExecutionPolicyStatus executionPolicyStatus,
        bool isExistingManagedBlock)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profilePath);
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentException.ThrowIfNullOrWhiteSpace(previewSnippet);
        ArgumentException.ThrowIfNullOrWhiteSpace(selectedComponentsSummary);
        ArgumentNullException.ThrowIfNull(detectedExternalComponents);

        ProfilePath = profilePath;
        Selection = selection;
        PreviewSnippet = previewSnippet;
        SelectedComponentsSummary = selectedComponentsSummary;
        DetectedExternalComponents = detectedExternalComponents;
        DetectedExternalSummary = string.Join(", ", detectedExternalComponents);
        ExecutionPolicyStatus = executionPolicyStatus;
        IsExistingManagedBlock = isExistingManagedBlock;
    }

    /// <summary>
    /// Gets the validated local PowerShell <c>$PROFILE</c> target path.
    /// </summary>
    public string ProfilePath { get; }

    /// <summary>
    /// Gets the selected initialization components.
    /// </summary>
    public ProfileSnippetSelection Selection { get; }

    /// <summary>
    /// Gets the exact fenced block text that will be inserted or updated.
    /// </summary>
    public string PreviewSnippet { get; }

    /// <summary>
    /// Gets the human-readable summary of included components.
    /// </summary>
    public string SelectedComponentsSummary { get; }

    /// <summary>
    /// Gets component tokens detected outside WinRack's fence that will be skipped to prevent duplicate hooks.
    /// </summary>
    public IReadOnlyList<string> DetectedExternalComponents { get; }

    /// <summary>
    /// Gets a value indicating whether external duplicate component hooks were detected.
    /// </summary>
    public bool HasDetectedExternalComponents => DetectedExternalComponents.Count > 0;

    /// <summary>
    /// Gets a comma-separated summary of external duplicate components.
    /// </summary>
    public string DetectedExternalSummary { get; }

    /// <summary>
    /// Gets the current PowerShell execution policy readiness status.
    /// </summary>
    public PowerShellExecutionPolicyStatus ExecutionPolicyStatus { get; }

    /// <summary>
    /// Gets a value indicating whether Group Policy restricts script execution.
    /// </summary>
    public bool IsExecutionPolicyGroupPolicyLocked
        => ExecutionPolicyStatus == PowerShellExecutionPolicyStatus.LockedByGroupPolicy;

    /// <summary>
    /// Gets a value indicating whether WinRack will attempt to apply non-admin <c>CurrentUser</c> <c>RemoteSigned</c>.
    /// </summary>
    public bool WillUpdateExecutionPolicy
        => ExecutionPolicyStatus is not PowerShellExecutionPolicyStatus.AlreadyReady
            and not PowerShellExecutionPolicyStatus.LockedByGroupPolicy;

    /// <summary>
    /// Gets a value indicating whether an existing managed block is being updated rather than inserted.
    /// </summary>
    public bool IsExistingManagedBlock { get; }
}
