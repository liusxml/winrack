using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Vfox.Models;

namespace ChonkyBird.WinRack.Core.Vfox.Abstractions;

/// <summary>
/// High-level domain service orchestrating <c>vfox</c> SDK management, global switching with
/// <c>WM_SETTINGCHANGE</c> broadcasts, plugin lifecycle, aliases, external linking, and doctor diagnostics.
/// </summary>
public interface IVfoxService
{
    /// <summary>
    /// Probes the local <c>vfox</c> installation, home resolution, Scoop ownership, and CLI semantic version.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Resolved <see cref="VfoxEnvironmentInfo"/> even when <c>vfox</c> is not yet installed.</returns>
    ValueTask<WinRackResult<VfoxEnvironmentInfo>> ProbeEnvironmentAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all locally installed SDK plugins and their versions, enriched with active global markers.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Grouped SDK inventory.</returns>
    ValueTask<WinRackResult<IReadOnlyList<VfoxInstalledSdk>>> ListInstalledSdksAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists locally installed SDK plugins and their versions using the supplied <paramref name="settings"/>
    /// snapshot without reloading or triggering corruption recovery on <c>settings.json</c>.
    /// </summary>
    /// <param name="settings">Pre-loaded settings snapshot, or <see langword="null"/> for defaults.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Grouped SDK inventory.</returns>
    ValueTask<WinRackResult<IReadOnlyList<VfoxInstalledSdk>>> ListInstalledSdksWithSettingsAsync(
        WinRackSettings? settings,
        CancellationToken cancellationToken = default)
        => ListInstalledSdksAsync(cancellationToken);

    /// <summary>
    /// Queries <c>vfox available</c> to enumerate discoverable SDK plugins and their upstream metadata.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Available SDK plugin entries.</returns>
    ValueTask<WinRackResult<IReadOnlyList<VfoxPluginInfo>>> ListAvailablePluginsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Queries <c>vfox search &lt;sdk&gt;</c> for installable versions of an installed SDK plugin,
    /// preserving release notes (such as <c>LTS</c> or <c>stable</c>), companion additions, and installed status.
    /// </summary>
    /// <param name="sdkName">Target SDK plugin name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Ordered distinct remote version entries available for installation.</returns>
    ValueTask<WinRackResult<IReadOnlyList<VfoxRemoteVersionInfo>>> SearchVersionsAsync(
        string sdkName,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds a <c>vfox</c> SDK plugin under <c>LockDomain.Vfox</c>.
    /// </summary>
    /// <param name="pluginName">Plugin identifier or alias.</param>
    /// <param name="sourceUrl">Optional custom repository source URL (<c>-s</c>).</param>
    /// <param name="onOutputLine">Optional streaming output handler.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>CLI command outcome.</returns>
    ValueTask<WinRackResult<VfoxCommandResult>> AddPluginAsync(
        string pluginName,
        string? sourceUrl = null,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes an installed <c>vfox</c> SDK plugin under <c>LockDomain.Vfox</c>.
    /// </summary>
    /// <param name="pluginName">Target plugin identifier.</param>
    /// <param name="onOutputLine">Optional streaming output handler.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>CLI command outcome.</returns>
    ValueTask<WinRackResult<VfoxCommandResult>> RemovePluginAsync(
        string pluginName,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates a specific installed <c>vfox</c> SDK plugin under <c>LockDomain.Vfox</c>.
    /// </summary>
    /// <param name="pluginName">Target plugin identifier.</param>
    /// <param name="onOutputLine">Optional streaming output handler.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>CLI command outcome.</returns>
    ValueTask<WinRackResult<VfoxCommandResult>> UpdatePluginAsync(
        string pluginName,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates all installed <c>vfox</c> SDK plugins under <c>LockDomain.Vfox</c>.
    /// </summary>
    /// <param name="onOutputLine">Optional streaming output handler.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>CLI command outcome.</returns>
    ValueTask<WinRackResult<VfoxCommandResult>> UpdateAllPluginsAsync(
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Installs or reinstalls a concrete version for an SDK plugin under <c>LockDomain.Vfox</c>.
    /// </summary>
    /// <param name="sdkName">Target SDK identifier.</param>
    /// <param name="version">Target semantic version or specifier.</param>
    /// <param name="reinstall">When <see langword="true"/>, passes <c>--reinstall</c> to repair drifted installations.</param>
    /// <param name="onOutputLine">Optional streaming output handler.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>CLI command outcome.</returns>
    ValueTask<WinRackResult<VfoxCommandResult>> InstallVersionAsync(
        string sdkName,
        string version,
        bool reinstall = false,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Installs or reinstalls a concrete version for an SDK plugin under <c>LockDomain.Vfox</c> using non-interactive
    /// <c>vfox install --yes</c>, optionally passing <c>--use</c> or installing an independent second copy under a custom
    /// name (<c>--as</c>).
    /// </summary>
    /// <remarks>
    /// In upstream <c>vfox v1.1.1+</c>, <c>--use</c> targets the current shell session when a shell hook
    /// (<c>__VFOX_SHELL</c>) is active, but on Windows falls back to global activation when no shell hook is present in
    /// the child environment. Because this method inherits the host process environment without forcing
    /// <c>__VFOX_SHELL</c>, callers requiring deterministic persistent global activation should invoke
    /// <see cref="UseGlobalVersionAsync"/> (<c>vfox use -g</c>) explicitly.
    /// </remarks>
    /// <param name="sdkName">Target SDK identifier.</param>
    /// <param name="version">Target semantic version or specifier.</param>
    /// <param name="reinstall">When <see langword="true"/>, passes <c>--reinstall</c> to repair drifted installations.</param>
    /// <param name="useAfterInstall">When <see langword="true"/>, passes <c>--use</c> (session-scoped when a shell hook is active, with Windows global fallback when hookless) and broadcasts environment changes after lock release.</param>
    /// <param name="aliasName">Optional custom copy name passed via <c>--as</c> to install an independent second copy (disallowed when <paramref name="reinstall"/> is <see langword="true"/>).</param>
    /// <param name="onOutputLine">Optional streaming output handler.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>CLI command outcome.</returns>
    ValueTask<WinRackResult<VfoxCommandResult>> InstallVersionAsync(
        string sdkName,
        string version,
        bool reinstall,
        bool useAfterInstall,
        string? aliasName,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default)
        => InstallVersionAsync(sdkName, version, reinstall, onOutputLine, cancellationToken);

    /// <summary>
    /// Migrates existing <c>vfox</c> managed SDK installations to <paramref name="targetSdkPath"/> via
    /// <c>vfox migrate</c> under <c>LockDomain.Vfox</c> after validating local path safety and capturing a config snapshot.
    /// </summary>
    /// <param name="targetSdkPath">Validated local drive-rooted target SDK directory path.</param>
    /// <param name="onOutputLine">Optional streaming output handler.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>CLI command outcome.</returns>
    ValueTask<WinRackResult<VfoxCommandResult>> MigrateStorageAsync(
        string targetSdkPath,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(WinRackResult.Fail<VfoxCommandResult>(
            WinRackErrorCode.ValidationFailed,
            "Storage migration is not supported by this IVfoxService implementation."));

    /// <summary>
    /// Resolves the exact installation home directory (<c>.Home</c>) of an installed SDK version via read-only
    /// <c>vfox info --json &lt;sdk&gt;@&lt;version&gt;</c>.
    /// </summary>
    /// <param name="sdkName">Target SDK identifier.</param>
    /// <param name="version">Installed semantic version or linked label.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Validated local home directory path or structured failure.</returns>
    ValueTask<WinRackResult<string>> GetVersionHomePathAsync(
        string sdkName,
        string version,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(WinRackResult.Fail<string>(
            WinRackErrorCode.ValidationFailed,
            "Version home path inspection is not supported by this IVfoxService implementation."));

    /// <summary>
    /// Uninstalls a specific version of an SDK under <c>LockDomain.Vfox</c>.
    /// </summary>
    /// <param name="sdkName">Target SDK identifier.</param>
    /// <param name="version">Installed semantic version.</param>
    /// <param name="onOutputLine">Optional streaming output handler.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>CLI command outcome.</returns>
    ValueTask<WinRackResult<VfoxCommandResult>> UninstallVersionAsync(
        string sdkName,
        string version,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Switches the global version (<c>vfox use -g</c>) under <c>LockDomain.Vfox</c> and broadcasts
    /// <c>WM_SETTINGCHANGE</c> strictly after releasing the lock.
    /// </summary>
    /// <param name="sdkName">Target SDK identifier.</param>
    /// <param name="version">Version or alias to activate globally.</param>
    /// <param name="onOutputLine">Optional streaming output handler.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>CLI command outcome including <c>WM_SETTINGCHANGE</c> broadcast status.</returns>
    ValueTask<WinRackResult<VfoxCommandResult>> UseGlobalVersionAsync(
        string sdkName,
        string version,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Clears the global activation (<c>vfox unuse -g</c>) under <c>LockDomain.Vfox</c> and broadcasts
    /// <c>WM_SETTINGCHANGE</c> strictly after releasing the lock.
    /// </summary>
    /// <param name="sdkName">Target SDK identifier.</param>
    /// <param name="onOutputLine">Optional streaming output handler.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>CLI command outcome including <c>WM_SETTINGCHANGE</c> broadcast status.</returns>
    ValueTask<WinRackResult<VfoxCommandResult>> UnuseGlobalVersionAsync(
        string sdkName,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists defined <c>vfox</c> aliases globally or scoped to a single SDK.
    /// </summary>
    /// <param name="sdkName">Optional SDK identifier filter.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Parsed alias-to-version mappings.</returns>
    ValueTask<WinRackResult<IReadOnlyList<VfoxAliasEntry>>> ListAliasesAsync(
        string? sdkName = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists defined <c>vfox</c> aliases using the supplied <paramref name="settings"/> snapshot without
    /// reloading or triggering corruption recovery on <c>settings.json</c>.
    /// </summary>
    /// <param name="settings">Pre-loaded settings snapshot, or <see langword="null"/> for defaults.</param>
    /// <param name="sdkName">Optional SDK identifier filter.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Parsed alias-to-version mappings.</returns>
    ValueTask<WinRackResult<IReadOnlyList<VfoxAliasEntry>>> ListAliasesWithSettingsAsync(
        WinRackSettings? settings,
        string? sdkName = null,
        CancellationToken cancellationToken = default)
        => ListAliasesAsync(sdkName, cancellationToken);

    /// <summary>
    /// Assigns or updates an alias (<c>vfox alias set</c>) under <c>LockDomain.Vfox</c>.
    /// </summary>
    /// <param name="sdkName">Target SDK identifier.</param>
    /// <param name="aliasName">Short alias identifier.</param>
    /// <param name="version">Concrete target version.</param>
    /// <param name="onOutputLine">Optional streaming output handler.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>CLI command outcome.</returns>
    ValueTask<WinRackResult<VfoxCommandResult>> SetAliasAsync(
        string sdkName,
        string aliasName,
        string version,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes an alias (<c>vfox alias unset</c>) under <c>LockDomain.Vfox</c>.
    /// </summary>
    /// <param name="sdkName">Target SDK identifier.</param>
    /// <param name="aliasName">Short alias identifier.</param>
    /// <param name="onOutputLine">Optional streaming output handler.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>CLI command outcome.</returns>
    ValueTask<WinRackResult<VfoxCommandResult>> UnsetAliasAsync(
        string sdkName,
        string aliasName,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs read-only candidate discovery for a single SDK plugin via <c>vfox link --detect &lt;sdk&gt;</c>
    /// without auto-registering discovered directories.
    /// </summary>
    /// <param name="sdkName">Target SDK plugin identifier to scan for external installations.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Detected unmanaged SDK directory candidates.</returns>
    ValueTask<WinRackResult<IReadOnlyList<VfoxLinkCandidate>>> DetectExternalSdksAsync(
        string sdkName,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs read-only candidate discovery for a single SDK plugin using the supplied <paramref name="settings"/>
    /// snapshot without reloading or triggering corruption recovery on <c>settings.json</c>.
    /// </summary>
    /// <param name="settings">Pre-loaded settings snapshot, or <see langword="null"/> for defaults.</param>
    /// <param name="sdkName">Target SDK plugin identifier to scan for external installations.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Detected unmanaged SDK directory candidates.</returns>
    ValueTask<WinRackResult<IReadOnlyList<VfoxLinkCandidate>>> DetectExternalSdksWithSettingsAsync(
        WinRackSettings? settings,
        string sdkName,
        CancellationToken cancellationToken = default)
        => DetectExternalSdksAsync(sdkName, cancellationToken);

    /// <summary>
    /// Links an existing unmanaged local SDK directory into <c>vfox</c> as <c>&lt;sdk&gt;@&lt;versionLabel&gt;</c>
    /// under <c>LockDomain.Vfox</c>.
    /// </summary>
    /// <param name="sdkName">Target SDK plugin identifier.</param>
    /// <param name="versionLabel">User-assigned version label for the linked SDK directory.</param>
    /// <param name="directoryPath">Validated local directory path of the external SDK installation.</param>
    /// <param name="onOutputLine">Optional streaming output handler.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>CLI command outcome.</returns>
    ValueTask<WinRackResult<VfoxCommandResult>> LinkExternalSdkAsync(
        string sdkName,
        string versionLabel,
        string directoryPath,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs <c>vfox doctor --json</c> and normalizes structured or text-fallback diagnostic findings.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Parsed doctor report including <c>sdk.drift</c> and receipt adoption flags.</returns>
    ValueTask<WinRackResult<VfoxDoctorReport>> RunDoctorAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs <c>vfox doctor --json</c> with optional one-shot <c>--ignore</c> finding filters
    /// (each formatted as <c>&lt;finding-id&gt;[:&lt;sdk&gt;[@&lt;version&gt;]]</c>).
    /// </summary>
    /// <param name="ignoredFindings">Optional finding selectors muted for this diagnostic run only.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Parsed doctor report including <c>sdk.drift</c> and receipt adoption flags.</returns>
    ValueTask<WinRackResult<VfoxDoctorReport>> RunDoctorAsync(
        IReadOnlyList<string>? ignoredFindings,
        CancellationToken cancellationToken = default)
        => RunDoctorAsync(cancellationToken);

    /// <summary>
    /// Runs read-only <c>vfox doctor --json</c> using the supplied <paramref name="settings"/> snapshot without
    /// reloading or triggering corruption recovery on <c>settings.json</c>.
    /// </summary>
    /// <param name="settings">Pre-loaded settings snapshot, or <see langword="null"/> for defaults.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Parsed doctor report including <c>sdk.drift</c> and receipt adoption flags.</returns>
    ValueTask<WinRackResult<VfoxDoctorReport>> RunDoctorWithSettingsAsync(
        WinRackSettings? settings,
        CancellationToken cancellationToken = default)
        => RunDoctorAsync(cancellationToken);

    /// <summary>
    /// Executes <c>vfox doctor --adopt</c> under <c>LockDomain.Vfox</c> to record receipts for pre-existing SDK installs.
    /// </summary>
    /// <param name="onOutputLine">Optional streaming output handler.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>CLI command outcome.</returns>
    ValueTask<WinRackResult<VfoxCommandResult>> AdoptDoctorReceiptsAsync(
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default);
}
