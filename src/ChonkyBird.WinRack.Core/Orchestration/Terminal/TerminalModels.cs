namespace ChonkyBird.WinRack.Core.Orchestration.Terminal;

/// <summary>
/// Closed 2-ID allowlist of official Microsoft terminal infrastructure packages that WinRack GUI may bootstrap
/// via <c>winget.exe</c> without introducing a general WinGet package manager backend.
/// </summary>
public enum TerminalWinGetBootstrapTarget
{
    /// <summary>
    /// Official Windows Terminal package (<c>Microsoft.WindowsTerminal</c>).
    /// </summary>
    WindowsTerminal = 0,

    /// <summary>
    /// Official PowerShell 7 package (<c>Microsoft.PowerShell</c>).
    /// </summary>
    PowerShell7 = 1,
}

/// <summary>
/// Describes the outcome of checking or updating the non-admin PowerShell <c>CurrentUser</c> execution policy
/// prior to loading a managed <c>$PROFILE</c> script.
/// </summary>
public enum PowerShellExecutionPolicyStatus
{
    /// <summary>
    /// Execution policy could not be inspected.
    /// </summary>
    Unknown = 0,

    /// <summary>
    /// Existing effective execution policy already allows loading local PowerShell profile scripts.
    /// </summary>
    AlreadyReady = 1,

    /// <summary>
    /// WinRack updated the non-admin <c>CurrentUser</c> execution policy to <c>RemoteSigned</c>.
    /// </summary>
    UpdatedCurrentUser = 2,

    /// <summary>
    /// Group Policy (<c>MachinePolicy</c> or <c>UserPolicy</c>) restricts script execution; WinRack did not override it.
    /// </summary>
    LockedByGroupPolicy = 3,

    /// <summary>
    /// Updating the <c>CurrentUser</c> execution policy failed.
    /// </summary>
    Failed = 4,
}

/// <summary>
/// Represents the installation status of one optional terminal productivity kit component installed via Scoop.
/// </summary>
/// <param name="PackageName">Canonical Scoop package name (for example <c>starship</c> or <c>JetBrainsMono-NF</c>).</param>
/// <param name="Bucket">Canonical Scoop bucket name (<c>main</c> or <c>nerd-fonts</c>).</param>
/// <param name="DisplayName">Human-readable component name.</param>
/// <param name="IsInstalled"><see langword="true"/> when installed via Scoop or detected on local <c>PATH</c>.</param>
/// <param name="InstalledVersion">Detected Scoop version string when installed via Scoop, if available.</param>
/// <param name="ExecutablePath">Validated local executable path when applicable, or <see langword="null"/>.</param>
public sealed record TerminalKitComponentStatus(
    string PackageName,
    string Bucket,
    string DisplayName,
    bool IsInstalled,
    string? InstalledVersion = null,
    string? ExecutablePath = null);

/// <summary>
/// Represents WinRack-managed per-user PowerShell environment variable preferences stored under <c>HKCU\Environment</c>.
/// </summary>
/// <param name="TelemetryOptOutEnabled"><see langword="true"/> when <c>POWERSHELL_TELEMETRY_OPTOUT=1</c> is set.</param>
/// <param name="UpdateCheckLtsEnabled"><see langword="true"/> when <c>POWERSHELL_UPDATECHECK=LTS</c> is set.</param>
public sealed record PowerShellEnvironmentSettings(
    bool TelemetryOptOutEnabled,
    bool UpdateCheckLtsEnabled);

/// <summary>
/// Read-only snapshot of Windows Terminal, PowerShell 7, WinGet availability, optional 5-item terminal kit,
/// and per-user PowerShell environment variables.
/// </summary>
/// <param name="WindowsTerminalInstalled"><see langword="true"/> when <c>wt.exe</c> was detected on a local drive.</param>
/// <param name="WindowsTerminalPath">Validated local path to <c>wt.exe</c>, if present.</param>
/// <param name="IsDefaultTerminalConfigured"><see langword="true"/> when <c>HKCU\Console\%%Startup</c> delegates to a modern terminal host.</param>
/// <param name="PowerShell7Installed"><see langword="true"/> when <c>pwsh.exe</c> (<c>&gt;= 7.0</c>) was detected.</param>
/// <param name="PowerShell7Path">Validated local path to <c>pwsh.exe</c>, if present.</param>
/// <param name="PowerShell7Version">Detected PowerShell 7 semantic version text, if available.</param>
/// <param name="IsPowerShell7ScoopManaged"><see langword="true"/> when the detected <c>pwsh.exe</c> resides under a Scoop root.</param>
/// <param name="WinGetAvailable"><see langword="true"/> when <c>winget.exe</c> was detected on a local drive.</param>
/// <param name="WinGetPath">Validated local path to <c>winget.exe</c>, if present.</param>
/// <param name="KitComponents">Installation status of the 5 optional terminal productivity components.</param>
/// <param name="EnvironmentSettings">Current <c>HKCU\Environment</c> PowerShell telemetry/update check preferences.</param>
public sealed record TerminalInfraSnapshot(
    bool WindowsTerminalInstalled,
    string? WindowsTerminalPath,
    bool IsDefaultTerminalConfigured,
    bool PowerShell7Installed,
    string? PowerShell7Path,
    string? PowerShell7Version,
    bool IsPowerShell7ScoopManaged,
    bool WinGetAvailable,
    string? WinGetPath,
    IReadOnlyList<TerminalKitComponentStatus> KitComponents,
    PowerShellEnvironmentSettings EnvironmentSettings);

/// <summary>
/// Selects which terminal components should be included in WinRack's PowerShell <c>$PROFILE</c> fenced block.
/// </summary>
/// <param name="IncludePsReadLine">Include <c>PSReadLine</c> history/list prediction setup.</param>
/// <param name="IncludeStarship">Include <c>starship init powershell</c>.</param>
/// <param name="IncludeVfox">Include <c>vfox activate pwsh</c>.</param>
/// <param name="IncludeZoxide">Include <c>zoxide init powershell</c> (always placed last to avoid prompt hook conflicts).</param>
public sealed record ProfileSnippetSelection(
    bool IncludePsReadLine = true,
    bool IncludeStarship = false,
    bool IncludeVfox = false,
    bool IncludeZoxide = false);

/// <summary>
/// Represents a partial update applied to WinRack's PowerShell <c>$PROFILE</c> fenced block.
/// Any <see langword="null"/> field preserves the component's existing state inside the managed block so
/// Terminal Tools and SDK settings can update their own hooks independently without clobbering each other.
/// </summary>
/// <param name="IncludePsReadLine">Optional override for <c>PSReadLine</c> inclusion; <see langword="null"/> preserves existing state.</param>
/// <param name="IncludeStarship">Optional override for <c>Starship</c> inclusion; <see langword="null"/> preserves existing state.</param>
/// <param name="IncludeVfox">Optional override for <c>vfox</c> inclusion; <see langword="null"/> preserves existing state.</param>
/// <param name="IncludeZoxide">Optional override for <c>zoxide</c> inclusion; <see langword="null"/> preserves existing state.</param>
public sealed record ProfileSnippetPatch(
    bool? IncludePsReadLine = null,
    bool? IncludeStarship = null,
    bool? IncludeVfox = null,
    bool? IncludeZoxide = null);

/// <summary>
/// Read-only inspection result describing the current user's PowerShell <c>$PROFILE</c> state and execution policy.
/// </summary>
/// <param name="ProfilePathResolved"><see langword="true"/> when a local drive-rooted <c>$PROFILE</c> path was resolved.</param>
/// <param name="ProfilePath">Resolved local <c>$PROFILE.CurrentUserCurrentHost</c> file path, if available.</param>
/// <param name="FileExists"><see langword="true"/> when the <c>$PROFILE</c> file currently exists on disk.</param>
/// <param name="HasManagedBlock"><see langword="true"/> when WinRack's fenced managed block is currently present.</param>
/// <param name="DetectedExternalComponents">Component tokens (<c>psreadline</c>, <c>starship</c>, <c>vfox</c>, <c>zoxide</c>) already configured outside WinRack's fence.</param>
/// <param name="ExecutionPolicyStatus">Current PowerShell execution policy readiness status.</param>
/// <param name="RawExecutionPolicySummary">Optional concise scope summary from <c>Get-ExecutionPolicy -List</c>.</param>
/// <param name="ManagedBlockContent">Exact WinRack fenced block text currently present in <c>$PROFILE</c>, if any.</param>
/// <param name="ManagedComponents">Ordered component tokens (<c>psreadline</c>, <c>starship</c>, <c>vfox</c>, <c>zoxide</c>) currently configured inside WinRack's fenced block.</param>
public sealed record ManagedProfileStatus(
    bool ProfilePathResolved,
    string? ProfilePath,
    bool FileExists,
    bool HasManagedBlock,
    IReadOnlyList<string> DetectedExternalComponents,
    PowerShellExecutionPolicyStatus ExecutionPolicyStatus,
    string? RawExecutionPolicySummary = null,
    string? ManagedBlockContent = null,
    IReadOnlyList<string>? ManagedComponents = null);

/// <summary>
/// Captures the outcome of writing WinRack's fenced managed block into PowerShell <c>$PROFILE</c>.
/// </summary>
/// <param name="ProfilePath">Validated local path of the updated <c>$PROFILE</c> file.</param>
/// <param name="FileCreated"><see langword="true"/> when <c>$PROFILE</c> did not previously exist on disk.</param>
/// <param name="BlockInserted"><see langword="true"/> when a new fenced block was appended.</param>
/// <param name="BlockUpdated"><see langword="true"/> when an existing fenced block was replaced idempotently.</param>
/// <param name="SkippedDuplicateComponents">Component tokens omitted from the fenced block because they were already configured outside the fence.</param>
/// <param name="ExecutionPolicyStatus">Resulting execution policy status.</param>
/// <param name="SnapshotId">Recorded <see cref="Foundation.Persistence.IChangeJournal"/> rollback snapshot identifier, if configured.</param>
/// <param name="WarningMessage">Optional non-fatal warning (for example when Group Policy restricts execution policy).</param>
/// <param name="BlockRemoved"><see langword="true"/> when clearing all remaining components removed the existing fenced block.</param>
public sealed record ManagedProfileWriteResult(
    string ProfilePath,
    bool FileCreated,
    bool BlockInserted,
    bool BlockUpdated,
    IReadOnlyList<string> SkippedDuplicateComponents,
    PowerShellExecutionPolicyStatus ExecutionPolicyStatus,
    string? SnapshotId,
    string? WarningMessage = null,
    bool BlockRemoved = false);

/// <summary>
/// Captures the outcome of removing WinRack's fenced managed block from PowerShell <c>$PROFILE</c>.
/// </summary>
/// <param name="ProfilePath">Validated local path of the <c>$PROFILE</c> file.</param>
/// <param name="BlockRemoved"><see langword="true"/> when a fenced block was found and removed.</param>
/// <param name="SnapshotId">Recorded <see cref="Foundation.Persistence.IChangeJournal"/> rollback snapshot identifier, if modified.</param>
public sealed record ManagedProfileRemoveResult(
    string ProfilePath,
    bool BlockRemoved,
    string? SnapshotId);

/// <summary>
/// Captures the outcome of applying an official Starship preset to <c>starship.toml</c>.
/// </summary>
/// <param name="PresetName">Official Starship preset identifier.</param>
/// <param name="ConfigPath">Validated local target path to <c>starship.toml</c>.</param>
/// <param name="SnapshotId">Recorded <see cref="Foundation.Persistence.IChangeJournal"/> rollback snapshot identifier, if configured.</param>
public sealed record StarshipPresetApplyResult(
    string PresetName,
    string ConfigPath,
    string? SnapshotId);
