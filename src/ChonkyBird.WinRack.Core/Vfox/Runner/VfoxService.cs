using System.Collections.Frozen;
using System.Text.Json;
using System.Text.RegularExpressions;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Interop;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Vfox.Abstractions;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Core.Vfox.Paths;
using Tomlyn;
using Tomlyn.Parsing;
using Tomlyn.Syntax;

namespace ChonkyBird.WinRack.Core.Vfox.Runner;

/// <summary>
/// Default implementation of <see cref="IVfoxService"/> backed by <see cref="IVfoxPathResolver"/>
/// and <see cref="VfoxCommandRunner"/> aligned with upstream <c>vfox v1.1.1</c> CLI contracts.
/// </summary>
public sealed partial class VfoxService : IVfoxService
{
    private const int MaxManifestBytes = 1024 * 1024;
    private static readonly char[] LineSplitChars = ['\r', '\n'];
    private static readonly char[] TreeAndBulletTrimChars = ['│', '├', '└', '─', '┬', '-', '*', '>', '•', '→', '|', ' '];
    private static readonly char[] BulletTrimChars = ['-', '*', '>', '•', '→', '|', ' '];
    private static readonly char[] ColumnSplitChars = ['\t', ' '];
    private static readonly char[] VersionTrailingPunctuation = ['*', ',', ';', ')', ']', ':'];
    private static readonly char[] SearchFieldSeparators = [' ', '\t', '(', '['];
    private static readonly char[] SearchFallbackSplitChars = [',', ' ', '\t', '|'];
    private static readonly char[] SearchTokenForbiddenChars = [',', ';'];

    private static readonly FrozenDictionary<string, string?> GlobalUseHookEnvironment =
        FrozenDictionary.ToFrozenDictionary(
            [new KeyValuePair<string, string?>("__VFOX_SHELL", "pwsh")],
            StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> SkippedHeaderTokens =
        FrozenSet.ToFrozenSet(
            ["NAME", "SDK", "PLUGIN", "VERSION", "VERSIONS", "ALIAS", "PATH", "LOCATION", "AVAILABLE"],
            StringComparer.OrdinalIgnoreCase);

    private static readonly string[] InlineMarkerTags =
    [
        "(installed)",
        "[installed]",
        "(global)",
        "[global]",
        "(current)",
        "(linked)",
        "[linked]",
        "(external)",
    ];

    private readonly IVfoxPathResolver _pathResolver;
    private readonly VfoxCommandRunner _commandRunner;
    private readonly WinRackSettingsStore? _settingsStore;
    private readonly Func<bool> _broadcastEnvironmentChange;
    private readonly IChangeJournal? _changeJournal;

    /// <summary>
    /// Initializes a new instance of <see cref="VfoxService"/>.
    /// </summary>
    /// <param name="pathResolver">Resolved <c>vfox</c> paths and version probe service.</param>
    /// <param name="commandRunner">Guarded <c>vfox</c> process and domain lock runner.</param>
    /// <param name="settingsStore">Optional settings store supplying <c>customVfoxHome</c>.</param>
    /// <param name="broadcastEnvironmentChange">
    /// Optional post-lock <c>WM_SETTINGCHANGE</c> broadcaster override; defaults to
    /// <see cref="Win32EnvironmentInterop.BroadcastEnvironmentChange(uint)"/>.
    /// </param>
    /// <param name="changeJournal">Optional rollback snapshot journal used prior to <c>vfox migrate</c>.</param>
    public VfoxService(
        IVfoxPathResolver pathResolver,
        VfoxCommandRunner commandRunner,
        WinRackSettingsStore? settingsStore = null,
        Func<bool>? broadcastEnvironmentChange = null,
        IChangeJournal? changeJournal = null)
    {
        ArgumentNullException.ThrowIfNull(pathResolver);
        ArgumentNullException.ThrowIfNull(commandRunner);

        _pathResolver = pathResolver;
        _commandRunner = commandRunner;
        _settingsStore = settingsStore;
        _broadcastEnvironmentChange = broadcastEnvironmentChange ?? (() => Win32EnvironmentInterop.BroadcastEnvironmentChange());
        _changeJournal = changeJournal;
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<VfoxEnvironmentInfo>> ProbeEnvironmentAsync(CancellationToken cancellationToken = default)
    {
        var settingsResult = await LoadSettingsAsync(cancellationToken).ConfigureAwait(false);
        if (!settingsResult.TryGetSuccess(out var settings))
        {
            settingsResult.TryGetFailure(out var failure);
            return WinRackResult.Fail<VfoxEnvironmentInfo>(failure.Code, failure.Detail, failure.Parameters);
        }

        return await _pathResolver.ProbeAsync(settings, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<IReadOnlyList<VfoxInstalledSdk>>> ListInstalledSdksAsync(CancellationToken cancellationToken = default)
    {
        var settingsResult = await LoadSettingsAsync(cancellationToken).ConfigureAwait(false);
        if (!settingsResult.TryGetSuccess(out var settings))
        {
            settingsResult.TryGetFailure(out var settingsFailure);
            return WinRackResult.Fail<IReadOnlyList<VfoxInstalledSdk>>(
                settingsFailure.Code,
                settingsFailure.Detail,
                settingsFailure.Parameters);
        }

        return await ListInstalledSdksWithSettingsAsync(settings, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<IReadOnlyList<VfoxInstalledSdk>>> ListInstalledSdksWithSettingsAsync(
        WinRackSettings? settings,
        CancellationToken cancellationToken = default)
    {
        var listResult = await _commandRunner.RunReadWithSettingsAsync(
            settings,
            ["list"],
            allowNonZeroExit: true,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!listResult.TryGetSuccess(out var listCmd))
        {
            return PropagateFailure<IReadOnlyList<VfoxInstalledSdk>>(listResult);
        }

        if (listCmd.ExitCode != 0)
        {
            var combined = $"{listCmd.StandardOutput}\n{listCmd.StandardError}";
            if (combined.Contains("don't have any sdk installed", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("no sdk installed", StringComparison.OrdinalIgnoreCase))
            {
                return WinRackResult.Ok<IReadOnlyList<VfoxInstalledSdk>>([]);
            }

            var listFailure = VfoxCommandRunner.MapNonZeroExitFailure(listCmd.ExitCode, listCmd.StandardOutput, listCmd.StandardError);
            return WinRackResult.Fail<IReadOnlyList<VfoxInstalledSdk>>(listFailure.Code, listFailure.Detail, listFailure.Parameters);
        }

        var globalBySdk = await ResolveGlobalSelectionsWithSettingsAsync(settings, cancellationToken).ConfigureAwait(false);
        if (!globalBySdk.TryGetSuccess(out var globalMap))
        {
            globalBySdk.TryGetFailure(out var globalFailure);
            return WinRackResult.Fail<IReadOnlyList<VfoxInstalledSdk>>(
                globalFailure.Code,
                globalFailure.Detail,
                globalFailure.Parameters);
        }

        return WinRackResult.Ok<IReadOnlyList<VfoxInstalledSdk>>(ParseInstalledSdks(listCmd.StandardOutput, globalMap));
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<IReadOnlyList<VfoxPluginInfo>>> ListAvailablePluginsAsync(CancellationToken cancellationToken = default)
    {
        var availableResult = await _commandRunner.RunReadAsync(["available"], cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!availableResult.TryGetSuccess(out var cmd))
        {
            return PropagateFailure<IReadOnlyList<VfoxPluginInfo>>(availableResult);
        }

        var settingsResult = await LoadSettingsAsync(cancellationToken).ConfigureAwait(false);
        if (!settingsResult.TryGetSuccess(out var settings))
        {
            settingsResult.TryGetFailure(out var settingsFailure);
            return WinRackResult.Fail<IReadOnlyList<VfoxPluginInfo>>(
                settingsFailure.Code,
                settingsFailure.Detail,
                settingsFailure.Parameters);
        }

        var installedPlugins = await CollectInstalledPluginNamesAsync(settings, cancellationToken).ConfigureAwait(false);
        return WinRackResult.Ok<IReadOnlyList<VfoxPluginInfo>>(ParseAvailablePlugins(cmd.StandardOutput, installedPlugins));
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<IReadOnlyList<VfoxRemoteVersionInfo>>> SearchVersionsAsync(
        string sdkName,
        CancellationToken cancellationToken = default)
    {
        if (!VfoxCommandRunner.TryValidateIdentifier(sdkName, out var normalizedSdk))
        {
            return WinRackResult.Fail<IReadOnlyList<VfoxRemoteVersionInfo>>(
                WinRackErrorCode.ValidationFailed,
                "Invalid SDK identifier for vfox search.");
        }

        var result = await _commandRunner.RunReadAsync(["search", normalizedSdk], cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!result.TryGetSuccess(out var cmd))
        {
            return PropagateFailure<IReadOnlyList<VfoxRemoteVersionInfo>>(result);
        }

        return WinRackResult.Ok<IReadOnlyList<VfoxRemoteVersionInfo>>(ParseSearchVersions(cmd.StandardOutput));
    }

    /// <inheritdoc />
    public ValueTask<WinRackResult<VfoxCommandResult>> AddPluginAsync(
        string pluginName,
        string? sourceUrl = null,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default)
    {
        if (!VfoxCommandRunner.TryValidateIdentifier(pluginName, out var normalizedPlugin))
        {
            return ValueTask.FromResult(WinRackResult.Fail<VfoxCommandResult>(
                WinRackErrorCode.ValidationFailed,
                "Invalid vfox plugin identifier."));
        }

        List<string> args = ["add"];
        if (!string.IsNullOrWhiteSpace(sourceUrl))
        {
            if (!TryValidatePluginSource(sourceUrl, out var normalizedUrl))
            {
                return ValueTask.FromResult(WinRackResult.Fail<VfoxCommandResult>(
                    WinRackErrorCode.ValidationFailed,
                    "Plugin source must be a credential-free http(s) URL or a safe local directory path."));
            }

            args.Add("-s");
            args.Add(normalizedUrl);
        }

        args.Add(normalizedPlugin);
        return _commandRunner.RunWriteAsync(
            "vfox.plugin.add",
            args,
            timeout: null,
            hasExplicitTimeout: true,
            onOutputLine: onOutputLine,
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<WinRackResult<VfoxCommandResult>> RemovePluginAsync(
        string pluginName,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default)
    {
        if (!VfoxCommandRunner.TryValidateIdentifier(pluginName, out var normalizedPlugin))
        {
            return ValueTask.FromResult(WinRackResult.Fail<VfoxCommandResult>(
                WinRackErrorCode.ValidationFailed,
                "Invalid vfox plugin identifier."));
        }

        return _commandRunner.RunWriteAsync(
            "vfox.plugin.remove",
            ["remove", "--yes", normalizedPlugin],
            timeout: null,
            hasExplicitTimeout: false,
            onOutputLine: onOutputLine,
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<WinRackResult<VfoxCommandResult>> UpdatePluginAsync(
        string pluginName,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default)
        => RunSingleIdentifierWriteAsync(
            "vfox.plugin.update",
            "update",
            pluginName,
            hasExplicitTimeout: true,
            postLockAction: null,
            onOutputLine,
            cancellationToken);

    /// <inheritdoc />
    public ValueTask<WinRackResult<VfoxCommandResult>> UpdateAllPluginsAsync(
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default)
        => _commandRunner.RunWriteAsync(
            "vfox.plugin.updateAll",
            ["update", "--all"],
            timeout: null,
            hasExplicitTimeout: true,
            onOutputLine: onOutputLine,
            validateCommandResult: ValidateBulkPluginUpdateResult,
            cancellationToken: cancellationToken);

    /// <inheritdoc />
    public ValueTask<WinRackResult<VfoxCommandResult>> InstallVersionAsync(
        string sdkName,
        string version,
        bool reinstall = false,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default)
        => InstallVersionAsync(
            sdkName,
            version,
            reinstall,
            useAfterInstall: false,
            aliasName: null,
            onOutputLine,
            cancellationToken);

    /// <inheritdoc />
    public ValueTask<WinRackResult<VfoxCommandResult>> InstallVersionAsync(
        string sdkName,
        string version,
        bool reinstall,
        bool useAfterInstall,
        string? aliasName,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default)
    {
        var targetResult = BuildSdkVersionSpecifier(sdkName, version);
        if (!targetResult.TryGetSuccess(out var specifier))
        {
            return ValueTask.FromResult(PropagateFailure<VfoxCommandResult>(targetResult));
        }

        string? normalizedAlias = null;
        if (!string.IsNullOrWhiteSpace(aliasName))
        {
            if (reinstall)
            {
                return ValueTask.FromResult(WinRackResult.Fail<VfoxCommandResult>(
                    WinRackErrorCode.ValidationFailed,
                    "Cannot combine '--reinstall' with '--as' custom copy installation."));
            }

            if (!VfoxCommandRunner.TryValidateIdentifier(aliasName, out normalizedAlias))
            {
                return ValueTask.FromResult(WinRackResult.Fail<VfoxCommandResult>(
                    WinRackErrorCode.ValidationFailed,
                    "Invalid custom copy name identifier for vfox install --as."));
            }
        }

        var args = new List<string>(7) { "install", "--yes" };
        if (reinstall)
        {
            args.Add("--reinstall");
        }

        if (useAfterInstall)
        {
            args.Add("--use");
        }

        if (normalizedAlias is not null)
        {
            args.Add("--as");
            args.Add(normalizedAlias);
        }

        args.Add(specifier);

        return _commandRunner.RunWriteAsync(
            reinstall ? "vfox.sdk.reinstall" : "vfox.sdk.install",
            args,
            timeout: null,
            hasExplicitTimeout: true,
            onOutputLine: onOutputLine,
            postLockAction: useAfterInstall ? _broadcastEnvironmentChange : null,
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<VfoxCommandResult>> MigrateStorageAsync(
        string targetSdkPath,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default)
    {
        if (!LocalPathGuard.TryNormalizeLocalPath(targetSdkPath, out var normalizedTarget))
        {
            return WinRackResult.Fail<VfoxCommandResult>(
                WinRackErrorCode.ValidationFailed,
                "Target vfox storage directory must be a safe local drive-rooted path.");
        }

        string? recordedSnapshotId = null;
        var summary = $"Migrate vfox SDK storage to '{normalizedTarget}'";

        return await _commandRunner.RunWriteAsync(
            "vfox.storage.migrate",
            ["migrate", normalizedTarget],
            timeout: null,
            hasExplicitTimeout: true,
            onOutputLine: onOutputLine,
            beforeWriteUnderLock: async (env, ct) =>
            {
                if (_changeJournal is null || string.IsNullOrWhiteSpace(env.ConfigFilePath))
                {
                    return WinRackResult.Ok();
                }

                var snapResult = await TryRecordConfigSnapshotAsync(env.ConfigFilePath, summary, ct).ConfigureAwait(false);
                if (!snapResult.TryGetSuccess(out var snapId))
                {
                    snapResult.TryGetFailure(out var snapFailure);
                    return WinRackResult.Fail(snapFailure.Code, snapFailure.Detail, snapFailure.Parameters);
                }

                recordedSnapshotId = snapId;
                return WinRackResult.Ok();
            },
            afterWriteSuccessUnderLock: async (_, ct) =>
            {
                if (recordedSnapshotId is null || _changeJournal is null)
                {
                    return WinRackResult.Ok();
                }

                return await FinalizeConfigSnapshotAsync(recordedSnapshotId, ct).ConfigureAwait(false);
            },
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<string>> GetVersionHomePathAsync(
        string sdkName,
        string version,
        CancellationToken cancellationToken = default)
    {
        var targetResult = BuildSdkVersionSpecifier(sdkName, version);
        if (!targetResult.TryGetSuccess(out var specifier))
        {
            return PropagateFailure<string>(targetResult);
        }

        var result = await _commandRunner.RunReadAsync(
            ["info", "--json", specifier],
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!result.TryGetSuccess(out var cmd))
        {
            return PropagateFailure<string>(result);
        }

        if (!TryParseVersionHomePath(cmd.StandardOutput, out var safeHomePath))
        {
            return WinRackResult.Fail<string>(
                WinRackErrorCode.ValidationFailed,
                $"Unable to resolve a safe local installation home path for '{specifier}' from vfox info output.");
        }

        return WinRackResult.Ok(safeHomePath);
    }

    /// <inheritdoc />
    public ValueTask<WinRackResult<VfoxCommandResult>> UninstallVersionAsync(
        string sdkName,
        string version,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default)
    {
        var targetResult = BuildSdkVersionSpecifier(sdkName, version);
        if (!targetResult.TryGetSuccess(out var specifier))
        {
            return ValueTask.FromResult(PropagateFailure<VfoxCommandResult>(targetResult));
        }

        return _commandRunner.RunWriteAsync(
            "vfox.sdk.uninstall",
            ["uninstall", specifier],
            timeout: null,
            hasExplicitTimeout: false,
            onOutputLine: onOutputLine,
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<VfoxCommandResult>> UseGlobalVersionAsync(
        string sdkName,
        string version,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default)
    {
        var targetResult = BuildSdkVersionSpecifier(sdkName, version);
        if (!targetResult.TryGetSuccess(out var specifier))
        {
            return PropagateFailure<VfoxCommandResult>(targetResult);
        }

        // Inject __VFOX_SHELL so upstream vfox v1.1+ commits the global selection, symlinks, and Windows
        // registry entries without spawning a blocking interactive subshell in hookless GUI/CLI sessions.
        var runResult = await _commandRunner.RunWriteAsync(
            "vfox.sdk.useGlobal",
            ["use", "-g", specifier],
            timeout: null,
            hasExplicitTimeout: false,
            onOutputLine: onOutputLine,
            postLockAction: _broadcastEnvironmentChange,
            additionalEnvironmentVariables: GlobalUseHookEnvironment,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (runResult.IsSuccess ||
            cancellationToken.IsCancellationRequested ||
            !runResult.TryGetFailure(out var failure) ||
            failure.Code != WinRackErrorCode.ProcessTimeout)
        {
            return runResult;
        }

        // Reconcile committed global state if an external or legacy vfox build timed out waiting for a child shell
        // after persisting the requested global version.
        var atIndex = specifier.IndexOf('@');
        var normalizedSdk = atIndex > 0 ? specifier[..atIndex] : sdkName.Trim();
        var normalizedVersion = atIndex > 0 ? specifier[(atIndex + 1)..] : version.Trim();
        if (!await IsGlobalVersionCommittedAsync(normalizedSdk, normalizedVersion, cancellationToken).ConfigureAwait(false))
        {
            return runResult;
        }

        var broadcastOk = InvokeEnvironmentBroadcastBestEffort();
        return WinRackResult.Ok(new VfoxCommandResult(
            0,
            string.Empty,
            string.Empty,
            EnvironmentBroadcastSucceeded: broadcastOk));
    }

    private async ValueTask<bool> IsGlobalVersionCommittedAsync(
        string sdkName,
        string requestedVersion,
        CancellationToken cancellationToken)
    {
        var listResult = await ListInstalledSdksAsync(cancellationToken).ConfigureAwait(false);
        if (!listResult.TryGetSuccess(out var installedSdks))
        {
            return false;
        }

        var sdk = installedSdks.FirstOrDefault(
            s => string.Equals(s.SdkName, sdkName, StringComparison.OrdinalIgnoreCase));
        if (sdk is null || string.IsNullOrWhiteSpace(sdk.ActiveGlobalVersion))
        {
            return false;
        }

        var activeNormalized = NormalizeVersionString(sdk.ActiveGlobalVersion);
        var requestedNormalized = NormalizeVersionString(requestedVersion);
        return string.Equals(sdk.ActiveGlobalVersion, requestedVersion, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(activeNormalized, requestedNormalized, StringComparison.OrdinalIgnoreCase);
    }

    private bool InvokeEnvironmentBroadcastBestEffort()
    {
        try
        {
            return _broadcastEnvironmentChange();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public ValueTask<WinRackResult<VfoxCommandResult>> UnuseGlobalVersionAsync(
        string sdkName,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default)
    {
        if (!VfoxCommandRunner.TryValidateIdentifier(sdkName, out var normalizedSdk))
        {
            return ValueTask.FromResult(WinRackResult.Fail<VfoxCommandResult>(
                WinRackErrorCode.ValidationFailed,
                "Invalid SDK identifier."));
        }

        return _commandRunner.RunWriteAsync(
            "vfox.sdk.unuseGlobal",
            ["unuse", "-g", normalizedSdk],
            timeout: null,
            hasExplicitTimeout: false,
            onOutputLine: onOutputLine,
            postLockAction: _broadcastEnvironmentChange,
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<WinRackResult<IReadOnlyList<VfoxAliasEntry>>> ListAliasesAsync(
        string? sdkName = null,
        CancellationToken cancellationToken = default)
        => ListAliasesCoreAsync(useExplicitSettings: false, explicitSettings: null, sdkName, cancellationToken);

    /// <inheritdoc />
    public ValueTask<WinRackResult<IReadOnlyList<VfoxAliasEntry>>> ListAliasesWithSettingsAsync(
        WinRackSettings? settings,
        string? sdkName = null,
        CancellationToken cancellationToken = default)
        => ListAliasesCoreAsync(useExplicitSettings: true, explicitSettings: settings, sdkName, cancellationToken);

    private async ValueTask<WinRackResult<IReadOnlyList<VfoxAliasEntry>>> ListAliasesCoreAsync(
        bool useExplicitSettings,
        WinRackSettings? explicitSettings,
        string? sdkName,
        CancellationToken cancellationToken)
    {
        List<string> args = ["alias", "list"];
        string? scopedSdk = null;
        if (!string.IsNullOrWhiteSpace(sdkName))
        {
            if (!VfoxCommandRunner.TryValidateIdentifier(sdkName, out var normalizedSdk))
            {
                return WinRackResult.Fail<IReadOnlyList<VfoxAliasEntry>>(
                    WinRackErrorCode.ValidationFailed,
                    "Invalid SDK identifier for vfox alias list.");
            }

            scopedSdk = normalizedSdk;
            args.Add(normalizedSdk);
        }

        var result = useExplicitSettings
            ? await _commandRunner.RunReadWithSettingsAsync(explicitSettings, args, cancellationToken: cancellationToken).ConfigureAwait(false)
            : await _commandRunner.RunReadAsync(args, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!result.TryGetSuccess(out var cmd))
        {
            return PropagateFailure<IReadOnlyList<VfoxAliasEntry>>(result);
        }

        return WinRackResult.Ok<IReadOnlyList<VfoxAliasEntry>>(ParseAliases(cmd.StandardOutput, scopedSdk));
    }

    /// <inheritdoc />
    public ValueTask<WinRackResult<VfoxCommandResult>> SetAliasAsync(
        string sdkName,
        string aliasName,
        string version,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default)
    {
        if (!VfoxCommandRunner.TryValidateIdentifier(sdkName, out var normalizedSdk) ||
            !VfoxCommandRunner.TryValidateIdentifier(aliasName, out var normalizedAlias) ||
            !VfoxCommandRunner.TryValidateToken(version, out var normalizedVersion))
        {
            return ValueTask.FromResult(WinRackResult.Fail<VfoxCommandResult>(
                WinRackErrorCode.ValidationFailed,
                "SDK name, alias name, and version must be valid non-empty tokens."));
        }

        return _commandRunner.RunWriteAsync(
            "vfox.alias.set",
            ["alias", "set", normalizedSdk, normalizedAlias, normalizedVersion],
            timeout: null,
            hasExplicitTimeout: false,
            onOutputLine: onOutputLine,
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<WinRackResult<VfoxCommandResult>> UnsetAliasAsync(
        string sdkName,
        string aliasName,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default)
    {
        if (!VfoxCommandRunner.TryValidateIdentifier(sdkName, out var normalizedSdk) ||
            !VfoxCommandRunner.TryValidateIdentifier(aliasName, out var normalizedAlias))
        {
            return ValueTask.FromResult(WinRackResult.Fail<VfoxCommandResult>(
                WinRackErrorCode.ValidationFailed,
                "SDK name and alias name must be valid identifiers."));
        }

        return _commandRunner.RunWriteAsync(
            "vfox.alias.unset",
            ["alias", "unset", normalizedSdk, normalizedAlias],
            timeout: null,
            hasExplicitTimeout: false,
            onOutputLine: onOutputLine,
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<WinRackResult<IReadOnlyList<VfoxLinkCandidate>>> DetectExternalSdksAsync(
        string sdkName,
        CancellationToken cancellationToken = default)
        => DetectExternalSdksCoreAsync(useExplicitSettings: false, explicitSettings: null, sdkName, cancellationToken);

    /// <inheritdoc />
    public ValueTask<WinRackResult<IReadOnlyList<VfoxLinkCandidate>>> DetectExternalSdksWithSettingsAsync(
        WinRackSettings? settings,
        string sdkName,
        CancellationToken cancellationToken = default)
        => DetectExternalSdksCoreAsync(useExplicitSettings: true, explicitSettings: settings, sdkName, cancellationToken);

    private async ValueTask<WinRackResult<IReadOnlyList<VfoxLinkCandidate>>> DetectExternalSdksCoreAsync(
        bool useExplicitSettings,
        WinRackSettings? explicitSettings,
        string sdkName,
        CancellationToken cancellationToken)
    {
        if (!VfoxCommandRunner.TryValidateIdentifier(sdkName, out var normalizedSdk))
        {
            return WinRackResult.Fail<IReadOnlyList<VfoxLinkCandidate>>(
                WinRackErrorCode.ValidationFailed,
                "Invalid SDK identifier for vfox link --detect.");
        }

        var result = useExplicitSettings
            ? await _commandRunner.RunReadWithSettingsAsync(
                explicitSettings,
                ["link", "--detect", normalizedSdk],
                allowNonZeroExit: true,
                cancellationToken: cancellationToken).ConfigureAwait(false)
            : await _commandRunner.RunReadAsync(
                ["link", "--detect", normalizedSdk],
                allowNonZeroExit: true,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!result.TryGetSuccess(out var cmd))
        {
            return PropagateFailure<IReadOnlyList<VfoxLinkCandidate>>(result);
        }

        if (!ParseLinkCandidates(cmd.StandardOutput, normalizedSdk, out var candidates, out var ambiguousError))
        {
            return WinRackResult.Fail<IReadOnlyList<VfoxLinkCandidate>>(
                WinRackErrorCode.ValidationFailed,
                ambiguousError!);
        }

        var isNonInteractivePromptExit = cmd.ExitCode == 1 &&
            (candidates.Count > 0 ||
             cmd.StandardOutput.Contains("Use the -y flag", StringComparison.OrdinalIgnoreCase) ||
             cmd.StandardError.Contains("Use the -y flag", StringComparison.OrdinalIgnoreCase));

        if (cmd.ExitCode == 0 || isNonInteractivePromptExit)
        {
            return WinRackResult.Ok<IReadOnlyList<VfoxLinkCandidate>>(candidates);
        }

        var failure = VfoxCommandRunner.MapNonZeroExitFailure(cmd.ExitCode, cmd.StandardOutput, cmd.StandardError);
        return WinRackResult.Fail<IReadOnlyList<VfoxLinkCandidate>>(failure.Code, failure.Detail, failure.Parameters);
    }

    /// <inheritdoc />
    public ValueTask<WinRackResult<VfoxCommandResult>> LinkExternalSdkAsync(
        string sdkName,
        string versionLabel,
        string directoryPath,
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default)
    {
        if (!VfoxCommandRunner.TryValidateIdentifier(sdkName, out var normalizedSdk))
        {
            return ValueTask.FromResult(WinRackResult.Fail<VfoxCommandResult>(
                WinRackErrorCode.ValidationFailed,
                "Invalid SDK identifier for external link."));
        }

        if (!VfoxCommandRunner.TryValidateToken(versionLabel, out var normalizedVersion) ||
            normalizedVersion.Contains('@', StringComparison.Ordinal))
        {
            return ValueTask.FromResult(WinRackResult.Fail<VfoxCommandResult>(
                WinRackErrorCode.ValidationFailed,
                "External link version label must be a valid non-empty token without '@'."));
        }

        if (!LocalPathGuard.TryNormalizeLocalPath(directoryPath, out var normalizedDir) ||
            !LocalPathGuard.IsSafeLocalDirectoryTarget(normalizedDir))
        {
            return ValueTask.FromResult(WinRackResult.Fail<VfoxCommandResult>(
                WinRackErrorCode.ValidationFailed,
                "External SDK directory must be an existing safe local drive path."));
        }

        return _commandRunner.RunWriteAsync(
            "vfox.link.external",
            ["link", $"{normalizedSdk}@{normalizedVersion}", normalizedDir],
            timeout: null,
            hasExplicitTimeout: false,
            onOutputLine: onOutputLine,
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<WinRackResult<VfoxDoctorReport>> RunDoctorAsync(CancellationToken cancellationToken = default)
        => RunDoctorCoreAsync(useExplicitSettings: false, explicitSettings: null, ignoredFindings: null, cancellationToken);

    /// <inheritdoc />
    public ValueTask<WinRackResult<VfoxDoctorReport>> RunDoctorAsync(
        IReadOnlyList<string>? ignoredFindings,
        CancellationToken cancellationToken = default)
        => RunDoctorCoreAsync(useExplicitSettings: false, explicitSettings: null, ignoredFindings, cancellationToken);

    /// <inheritdoc />
    public ValueTask<WinRackResult<VfoxDoctorReport>> RunDoctorWithSettingsAsync(
        WinRackSettings? settings,
        CancellationToken cancellationToken = default)
        => RunDoctorCoreAsync(useExplicitSettings: true, explicitSettings: settings, ignoredFindings: null, cancellationToken);

    private async ValueTask<WinRackResult<VfoxDoctorReport>> RunDoctorCoreAsync(
        bool useExplicitSettings,
        WinRackSettings? explicitSettings,
        IReadOnlyList<string>? ignoredFindings,
        CancellationToken cancellationToken)
    {
        List<string> args = ["doctor", "--json"];
        if (ignoredFindings is { Count: > 0 })
        {
            foreach (var rawSelector in ignoredFindings)
            {
                if (string.IsNullOrWhiteSpace(rawSelector))
                {
                    continue;
                }

                if (!VfoxCommandRunner.TryValidateToken(rawSelector, out var selector) ||
                    selector.StartsWith('-') ||
                    selector.Any(static ch => char.IsWhiteSpace(ch)))
                {
                    return WinRackResult.Fail<VfoxDoctorReport>(
                        WinRackErrorCode.ValidationFailed,
                        "Each vfox doctor --ignore selector must be a valid non-empty token without leading dashes or whitespace.");
                }

                args.Add("--ignore");
                args.Add(selector);
            }
        }

        var result = useExplicitSettings
            ? await _commandRunner.RunReadWithSettingsAsync(
                explicitSettings,
                args,
                allowNonZeroExit: true,
                cancellationToken: cancellationToken).ConfigureAwait(false)
            : await _commandRunner.RunReadAsync(
                args,
                allowNonZeroExit: true,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!result.TryGetSuccess(out var cmd))
        {
            return PropagateFailure<VfoxDoctorReport>(result);
        }

        var trimmed = cmd.StandardOutput.Trim();
        var looksLikeJson = LooksLikeJsonPayload(trimmed);
        if (looksLikeJson)
        {
            if ((cmd.ExitCode == 0 || cmd.ExitCode == 1) &&
                TryParseDoctorJson(trimmed, cmd.StandardOutput, out var parsedJsonReport))
            {
                return WinRackResult.Ok(parsedJsonReport);
            }

            if (cmd.ExitCode == 0)
            {
                return WinRackResult.Fail<VfoxDoctorReport>(
                    WinRackErrorCode.ConfigCorrupted,
                    "vfox doctor --json returned malformed or invalid diagnostic JSON.");
            }
        }
        else if (cmd.ExitCode == 0)
        {
            return WinRackResult.Ok(ParseDoctorTextOutput(cmd.StandardOutput));
        }

        var failure = VfoxCommandRunner.MapNonZeroExitFailure(cmd.ExitCode, cmd.StandardOutput, cmd.StandardError);
        return WinRackResult.Fail<VfoxDoctorReport>(failure.Code, failure.Detail, failure.Parameters);
    }

    /// <inheritdoc />
    public ValueTask<WinRackResult<VfoxCommandResult>> AdoptDoctorReceiptsAsync(
        Action<ProcessOutputLine>? onOutputLine = null,
        CancellationToken cancellationToken = default)
        => _commandRunner.RunWriteAsync(
            "vfox.doctor.adopt",
            ["doctor", "--adopt"],
            timeout: null,
            hasExplicitTimeout: false,
            onOutputLine: onOutputLine,
            cancellationToken: cancellationToken);

    private ValueTask<WinRackResult<VfoxCommandResult>> RunSingleIdentifierWriteAsync(
        string lockOperation,
        string subcommand,
        string identifier,
        bool hasExplicitTimeout,
        Func<bool>? postLockAction,
        Action<ProcessOutputLine>? onOutputLine,
        CancellationToken cancellationToken)
    {
        if (!VfoxCommandRunner.TryValidateIdentifier(identifier, out var normalized))
        {
            return ValueTask.FromResult(WinRackResult.Fail<VfoxCommandResult>(
                WinRackErrorCode.ValidationFailed,
                "Invalid vfox identifier."));
        }

        return _commandRunner.RunWriteAsync(
            lockOperation,
            [subcommand, normalized],
            timeout: null,
            hasExplicitTimeout: hasExplicitTimeout,
            onOutputLine: onOutputLine,
            postLockAction: postLockAction,
            cancellationToken: cancellationToken);
    }

    private async ValueTask<WinRackResult<WinRackSettings?>> LoadSettingsAsync(CancellationToken cancellationToken)
    {
        if (_settingsStore is null)
        {
            return WinRackResult.Ok<WinRackSettings?>(null);
        }

        var settingsResult = await _settingsStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (!settingsResult.TryGetSuccess(out var loaded))
        {
            settingsResult.TryGetFailure(out var failure);
            return WinRackResult.Fail<WinRackSettings?>(failure.Code, failure.Detail, failure.Parameters);
        }

        return WinRackResult.Ok<WinRackSettings?>(loaded.Settings);
    }

    private async ValueTask<WinRackResult<Dictionary<string, string>>> ResolveGlobalSelectionsWithSettingsAsync(
        WinRackSettings? settings,
        CancellationToken cancellationToken)
    {
        var globalBySdk = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var envResult = _pathResolver.ResolvePaths(settings);
        if (envResult.TryGetSuccess(out var env) && !string.IsNullOrWhiteSpace(env.ConfigFilePath))
        {
            var userHomeDir = Path.GetDirectoryName(env.ConfigFilePath);
            if (!string.IsNullOrWhiteSpace(userHomeDir))
            {
                foreach (var tomlName in (string[])[".vfox.toml", "vfox.toml"])
                {
                    var globalTomlPath = Path.Combine(userHomeDir, tomlName);
                    if (File.Exists(globalTomlPath))
                    {
                        await TryReadGlobalTomlAsync(globalTomlPath, globalBySdk, cancellationToken).ConfigureAwait(false);
                        return WinRackResult.Ok(globalBySdk);
                    }
                }

                var globalToolVersionsPath = Path.Combine(userHomeDir, ".tool-versions");
                if (File.Exists(globalToolVersionsPath))
                {
                    await TryReadToolVersionsAsync(globalToolVersionsPath, globalBySdk, cancellationToken).ConfigureAwait(false);
                    return WinRackResult.Ok(globalBySdk);
                }
            }
        }

        // Do not read `vfox current`, which includes session and project overrides; return empty global selections when no global manifest exists.
        return WinRackResult.Ok(globalBySdk);
    }

    private async ValueTask<HashSet<string>> CollectInstalledPluginNamesAsync(
        WinRackSettings? settings,
        CancellationToken cancellationToken)
    {
        var installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var envResult = _pathResolver.ResolvePaths(settings);
        if (envResult.TryGetSuccess(out var env))
        {
            AddPluginDirectoryNames(env.VfoxHome, installed);
            var userHome = Path.GetDirectoryName(env.ConfigFilePath);
            if (!string.IsNullOrWhiteSpace(userHome))
            {
                AddPluginDirectoryNames(userHome, installed);
            }
        }

        var listResult = await _commandRunner.RunReadAsync(
            ["list"],
            allowNonZeroExit: true,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (listResult.TryGetSuccess(out var listCmd) && listCmd.ExitCode == 0)
        {
            foreach (var sdk in ParseInstalledSdks(listCmd.StandardOutput))
            {
                installed.Add(sdk.SdkName);
            }
        }

        return installed;
    }

    private static void AddPluginDirectoryNames(string? rootDirectory, HashSet<string> installed)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory))
        {
            return;
        }

        foreach (var folderName in (string[])["plugin", "plugins"])
        {
            var pluginsDir = Path.Combine(rootDirectory, folderName);
            if (!Directory.Exists(pluginsDir))
            {
                continue;
            }

            try
            {
                foreach (var dir in Directory.EnumerateDirectories(pluginsDir))
                {
                    var name = Path.GetFileName(dir);
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        installed.Add(name);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best-effort plugin directory inspection.
            }
        }
    }

    private static async ValueTask TryReadGlobalTomlAsync(
        string filePath,
        Dictionary<string, string> globalBySdk,
        CancellationToken cancellationToken)
    {
        try
        {
            var (ok, bytes) = await AtomicFileWriter.TryReadBoundedBytesSharedAsync(
                filePath,
                MaxManifestBytes,
                cancellationToken).ConfigureAwait(false);
            if (!ok)
            {
                return;
            }

            var content = System.Text.Encoding.UTF8.GetString(AtomicFileWriter.StripUtf8Bom(bytes).Span);
            var doc = SyntaxParser.Parse(content, ".vfox.toml", validate: true);
            if (doc.HasErrors)
            {
                return;
            }

            var toolsTable = doc.Tables.OfType<TableSyntax>()
                .FirstOrDefault(static t => string.Equals(DecodeTomlKey(t.Name), "tools", StringComparison.OrdinalIgnoreCase));
            if (toolsTable is null)
            {
                return;
            }

            foreach (var item in toolsTable.Items)
            {
                var key = DecodeTomlKey(item.Key);
                var ver = ExtractVersionFromTomlValue(item.Value);
                if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(ver))
                {
                    globalBySdk[key] = NormalizeVersionString(ver);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TomlException)
        {
            // Ignore unreadable global manifest and allow explicit vfox list markers.
        }
    }

    private static async ValueTask TryReadToolVersionsAsync(
        string filePath,
        Dictionary<string, string> globalBySdk,
        CancellationToken cancellationToken)
    {
        try
        {
            var (ok, bytes) = await AtomicFileWriter.TryReadBoundedBytesSharedAsync(
                filePath,
                MaxManifestBytes,
                cancellationToken).ConfigureAwait(false);
            if (!ok)
            {
                return;
            }

            var content = System.Text.Encoding.UTF8.GetString(AtomicFileWriter.StripUtf8Bom(bytes).Span);
            foreach (var rawLine in SplitLines(content))
            {
                var trimmed = rawLine.Trim();
                if (string.IsNullOrWhiteSpace(trimmed) || trimmed.StartsWith('#'))
                {
                    continue;
                }

                var parts = trimmed.Split(ColumnSplitChars, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 &&
                    VfoxCommandRunner.TryValidateIdentifier(parts[0], out var sdkName))
                {
                    globalBySdk[sdkName] = NormalizeVersionString(parts[1]);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ignore unreadable .tool-versions and allow explicit vfox list markers.
        }
    }

    private static string? DecodeTomlKey(KeySyntax? key)
    {
        if (key is null)
        {
            return null;
        }

        if (key.Key is StringValueSyntax strKey)
        {
            return strKey.Value;
        }

        if (key.Key is BareKeySyntax bareKey)
        {
            return bareKey.Key?.Text ?? bareKey.ToString().Trim();
        }

        return key.ToString().Trim().Trim('"', '\'');
    }

    private static string? ExtractVersionFromTomlValue(ValueSyntax? value)
    {
        if (value is StringValueSyntax strVal)
        {
            return strVal.Value;
        }

        if (value is InlineTableSyntax inlineTable)
        {
            foreach (var item in inlineTable.Items)
            {
                if (item.KeyValue is { } kv &&
                    string.Equals(DecodeTomlKey(kv.Key), "version", StringComparison.OrdinalIgnoreCase) &&
                    kv.Value is StringValueSyntax innerStr)
                {
                    return innerStr.Value;
                }
            }
        }

        return null;
    }

    private static WinRackFailure? ValidateBulkPluginUpdateResult(VfoxCommandResult result)
    {
        List<string> failedPlugins = [];
        List<string> failureMessages = [];

        foreach (var rawLine in SplitLines($"{result.StandardOutput}\n{result.StandardError}"))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var match = UpdatePluginFailedRegex().Match(line);
            if (match.Success)
            {
                var pluginName = match.Groups[1].Value.Trim();
                if (!failedPlugins.Contains(pluginName, StringComparer.OrdinalIgnoreCase))
                {
                    failedPlugins.Add(pluginName);
                }

                failureMessages.Add(line);
            }
        }

        if (failedPlugins.Count == 0)
        {
            return null;
        }

        var detail = SensitiveDataRedactor.Redact(
            $"One or more plugins failed during vfox update --all (other plugins may have updated): {string.Join("; ", failureMessages)}");
        return new WinRackFailure(WinRackErrorCode.GeneralError, detail);
    }

    private static WinRackResult<string> BuildSdkVersionSpecifier(string sdkName, string version)
    {
        if (!VfoxCommandRunner.TryValidateIdentifier(sdkName, out var normalizedSdk))
        {
            return WinRackResult.Fail<string>(WinRackErrorCode.ValidationFailed, "Invalid SDK identifier.");
        }

        if (!VfoxCommandRunner.TryValidateToken(version, out var normalizedVersion))
        {
            return WinRackResult.Fail<string>(WinRackErrorCode.ValidationFailed, "Invalid SDK version token.");
        }

        return WinRackResult.Ok($"{normalizedSdk}@{normalizedVersion}");
    }

    private static bool TryValidatePluginSource(string rawSource, out string normalizedSource)
    {
        normalizedSource = string.Empty;
        if (!VfoxCommandRunner.TryValidateToken(rawSource, out var candidate))
        {
            return false;
        }

        if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            // Never pass embedded HTTP/HTTPS credentials on process command lines or cleartext transports.
            if (!string.IsNullOrEmpty(uri.UserInfo) ||
                uri.GetLeftPart(UriPartial.Authority).Contains('@', StringComparison.Ordinal))
            {
                return false;
            }

            normalizedSource = candidate;
            return true;
        }

        if (LocalPathGuard.TryNormalizeLocalPath(candidate, out var localPath))
        {
            normalizedSource = localPath;
            return true;
        }

        return false;
    }

    private static WinRackResult<T> PropagateFailure<T>(WinRackResult<VfoxCommandResult> failed)
    {
        failed.TryGetFailure(out var failure);
        return WinRackResult.Fail<T>(failure.Code, failure.Detail, failure.Parameters);
    }

    private static WinRackResult<T> PropagateFailure<T>(WinRackResult<string> failed)
    {
        failed.TryGetFailure(out var failure);
        return WinRackResult.Fail<T>(failure.Code, failure.Detail, failure.Parameters);
    }

    private static List<VfoxInstalledSdk> ParseInstalledSdks(
        string output,
        Dictionary<string, string>? currentBySdk = null)
    {
        var grouped = new Dictionary<string, List<VfoxSdkVersionInfo>>(StringComparer.OrdinalIgnoreCase);
        var orderedSdks = new List<string>();
        string? currentSectionSdk = null;

        foreach (var rawLine in SplitLines(output))
        {
            var trimmed = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(trimmed) || IsListPreambleOrDivider(trimmed))
            {
                continue;
            }

            if (TryParseTreeSectionHeader(rawLine, out var headerSdk))
            {
                currentSectionSdk = headerSdk;
                EnsureSdkGroup(headerSdk, grouped, orderedSdks);
                continue;
            }

            var line = CleanTreeOrBulletLine(trimmed);
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var isGlobal = ContainsGlobalMarker(rawLine);
            var isLinked = ContainsLinkedMarker(rawLine);

            if (TrySplitSdkAtVersion(line, out var inlineSdk, out var inlineVer))
            {
                currentSectionSdk = inlineSdk;
                AddInstalledEntry(inlineSdk, inlineVer, isGlobal, isLinked, trimmed, grouped, orderedSdks);
                continue;
            }

            var isNestedRow = rawLine.Length > 0 && (char.IsWhiteSpace(rawLine[0]) || rawLine[0] == '│');
            if (currentSectionSdk is not null && (isNestedRow || ContainsTreeBranchPrefix(trimmed)))
            {
                var versionLabel = ExtractVersionLabelFromTreeLine(line);
                if (!string.IsNullOrWhiteSpace(versionLabel))
                {
                    AddInstalledEntry(currentSectionSdk, versionLabel, isGlobal, isLinked, trimmed, grouped, orderedSdks);
                }

                continue;
            }

            var tokens = line.Split(ColumnSplitChars, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length >= 2 && IsSdkHeaderCandidate(tokens[0]))
            {
                currentSectionSdk = tokens[0].TrimEnd(':');
                var versionToken = ExtractFirstVersionToken(tokens.Skip(1));
                if (versionToken is not null)
                {
                    AddInstalledEntry(currentSectionSdk, versionToken, isGlobal, isLinked, trimmed, grouped, orderedSdks);
                }
                else
                {
                    EnsureSdkGroup(currentSectionSdk, grouped, orderedSdks);
                }
            }
            else if (tokens.Length == 1 && currentSectionSdk is not null)
            {
                var versionToken = StripMarkerWords(tokens[0]);
                if (!string.IsNullOrWhiteSpace(versionToken))
                {
                    AddInstalledEntry(currentSectionSdk, versionToken, isGlobal, isLinked, trimmed, grouped, orderedSdks);
                }
            }
        }

        var results = new List<VfoxInstalledSdk>(orderedSdks.Count);
        foreach (var sdk in orderedSdks)
        {
            var entries = grouped[sdk];
            string? currentVer = null;
            currentBySdk?.TryGetValue(sdk, out currentVer);

            var enriched = new List<VfoxSdkVersionInfo>(entries.Count);
            string? activeVersion = null;
            foreach (var entry in entries)
            {
                var matchesCurrent = currentVer is not null &&
                    string.Equals(NormalizeVersionString(entry.Version), currentVer, StringComparison.OrdinalIgnoreCase);
                var isGlobal = entry.IsCurrentGlobal || matchesCurrent;
                if (isGlobal && activeVersion is null)
                {
                    activeVersion = entry.Version;
                }

                enriched.Add(isGlobal == entry.IsCurrentGlobal
                    ? entry
                    : entry with { IsCurrentGlobal = true });
            }

            if (activeVersion is null && currentVer is not null)
            {
                activeVersion = currentVer;
            }

            results.Add(new VfoxInstalledSdk(sdk, activeVersion, enriched));
        }

        return results;
    }

    private static List<VfoxPluginInfo> ParseAvailablePlugins(
        string output,
        HashSet<string> installedPlugins)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var plugins = new List<VfoxPluginInfo>();

        foreach (var rawLine in SplitLines(output))
        {
            var trimmed = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(trimmed) ||
                IsDividerOrHeader(trimmed) ||
                trimmed.StartsWith("AVAILABLE PLUGINS", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("Use 'vfox add", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var cleaned = CleanBulletLine(trimmed);
            if (string.IsNullOrWhiteSpace(cleaned))
            {
                continue;
            }

            var columns = SplitTableColumns(cleaned);
            if (columns.Count == 0)
            {
                continue;
            }

            var nameToken = StripMarkerWords(columns[0]);
            if (string.IsNullOrWhiteSpace(nameToken) ||
                SkippedHeaderTokens.Contains(nameToken) ||
                !VfoxCommandRunner.TryValidateIdentifier(nameToken, out var normalizedName) ||
                !seen.Add(normalizedName))
            {
                continue;
            }

            string? category = null;
            string? sourceUrl = null;
            for (var i = 1; i < columns.Count; i++)
            {
                var part = StripMarkerWords(columns[i])
                    .Replace("✓", string.Empty, StringComparison.Ordinal)
                    .Replace("✗", string.Empty, StringComparison.Ordinal)
                    .Trim();
                if (string.IsNullOrWhiteSpace(part))
                {
                    continue;
                }

                if (part.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    part.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    sourceUrl ??= part;
                }
                else
                {
                    category ??= part;
                }
            }

            plugins.Add(new VfoxPluginInfo(
                normalizedName,
                category,
                sourceUrl,
                IsInstalled: installedPlugins.Contains(normalizedName)));
        }

        return plugins;
    }

    private static List<VfoxRemoteVersionInfo> ParseSearchVersions(string output)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var versions = new List<VfoxRemoteVersionInfo>();

        foreach (var rawLine in SplitLines(output))
        {
            var trimmed = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(trimmed) ||
                IsDividerOrHeader(trimmed) ||
                trimmed.StartsWith("Available versions:", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("Please ", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("Select ", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var cleaned = CleanBulletLine(trimmed);
            if (string.IsNullOrWhiteSpace(cleaned))
            {
                continue;
            }

            var isBulleted = trimmed.StartsWith('-') ||
                             trimmed.StartsWith('*') ||
                             trimmed.StartsWith("->", StringComparison.Ordinal);

            // Upstream `vfox search` emits `- 26.15.0 (LTS) [npm 11.21.3]` or
            // `26.13.1 (LTS) [npm 11.20.0] (installed)` with release notes and companion additions.
            if (isBulleted || LooksLikeSingleStructuredSearchLine(cleaned))
            {
                if (TryParseStructuredSearchVersion(cleaned, out var parsed) && seen.Add(parsed.Version))
                {
                    versions.Add(parsed);
                }

                continue;
            }

            var withoutBracketMeta = BracketedMetadataRegex().Replace(cleaned, string.Empty);
            var tokens = withoutBracketMeta.Split(SearchFallbackSplitChars, StringSplitOptions.RemoveEmptyEntries);
            foreach (var rawToken in tokens)
            {
                var candidate = StripMarkerWords(rawToken).TrimEnd(VersionTrailingPunctuation);
                if (string.IsNullOrWhiteSpace(candidate) ||
                    SkippedHeaderTokens.Contains(candidate) ||
                    candidate.Equals("latest", StringComparison.OrdinalIgnoreCase) ||
                    candidate.Equals("<-", StringComparison.Ordinal) ||
                    candidate.Equals("->", StringComparison.Ordinal))
                {
                    continue;
                }

                if (LooksLikeSearchVersionToken(candidate) && seen.Add(candidate))
                {
                    versions.Add(new VfoxRemoteVersionInfo(candidate));
                }
            }
        }

        return versions;
    }

    private static bool LooksLikeSingleStructuredSearchLine(string cleaned)
    {
        if (!cleaned.Contains('(', StringComparison.Ordinal) &&
            !cleaned.Contains('[', StringComparison.Ordinal))
        {
            return false;
        }

        var separatorIndex = cleaned.IndexOfAny(SearchFieldSeparators);
        if (separatorIndex <= 0)
        {
            return false;
        }

        var firstField = StripMarkerWords(cleaned[..separatorIndex]).TrimEnd(VersionTrailingPunctuation);
        if (!LooksLikeSearchVersionToken(firstField))
        {
            return false;
        }

        var remainder = cleaned[separatorIndex..];
        var stripped = StripTopLevelParenthesizedSegments(
            BracketedMetadataRegex().Replace(remainder, string.Empty));
        return string.IsNullOrWhiteSpace(stripped);
    }

    private static bool TryParseStructuredSearchVersion(string cleaned, out VfoxRemoteVersionInfo entry)
    {
        var separatorIndex = cleaned.IndexOfAny(SearchFieldSeparators);
        var firstField = separatorIndex < 0 ? cleaned : cleaned[..separatorIndex];
        var candidate = StripMarkerWords(firstField).TrimEnd(VersionTrailingPunctuation);
        if (!LooksLikeSearchVersionToken(candidate))
        {
            entry = null!;
            return false;
        }

        var remainder = separatorIndex < 0 ? string.Empty : cleaned[separatorIndex..];
        List<string>? notes = null;
        List<string>? additions = null;
        var isInstalled = false;

        if (!string.IsNullOrWhiteSpace(remainder))
        {
            foreach (var rawNote in ExtractTopLevelParenthesizedSegments(remainder))
            {
                var noteText = rawNote.Trim();
                if (string.IsNullOrWhiteSpace(noteText))
                {
                    continue;
                }

                if (noteText.Equals("installed", StringComparison.OrdinalIgnoreCase))
                {
                    isInstalled = true;
                    continue;
                }

                notes ??= [];
                notes.Add(noteText);
            }

            foreach (Match match in BracketedMetadataRegex().Matches(remainder))
            {
                var additionText = match.Groups[1].Value.Trim();
                if (string.IsNullOrWhiteSpace(additionText))
                {
                    continue;
                }

                if (additionText.Equals("installed", StringComparison.OrdinalIgnoreCase))
                {
                    isInstalled = true;
                    continue;
                }

                additions ??= [];
                additions.Add(additionText);
            }
        }

        var note = notes is { Count: > 0 } ? string.Join(" · ", notes) : null;
        entry = new VfoxRemoteVersionInfo(candidate, note, additions, isInstalled);
        return true;
    }

    private static List<string> ExtractTopLevelParenthesizedSegments(string text)
    {
        var segments = new List<string>();
        var depth = 0;
        var contentStart = -1;

        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch == '(')
            {
                if (depth == 0)
                {
                    contentStart = i + 1;
                }

                depth++;
            }
            else if (ch == ')' && depth > 0)
            {
                depth--;
                if (depth == 0 && contentStart >= 0)
                {
                    segments.Add(text[contentStart..i]);
                    contentStart = -1;
                }
            }
        }

        return segments;
    }

    private static string StripTopLevelParenthesizedSegments(string text)
    {
        var chars = new char[text.Length];
        var length = 0;
        var depth = 0;

        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch == '(')
            {
                depth++;
            }
            else if (ch == ')' && depth > 0)
            {
                depth--;
            }
            else if (depth == 0)
            {
                chars[length++] = ch;
            }
        }

        return new string(chars, 0, length);
    }

    private static List<VfoxAliasEntry> ParseAliases(string output, string? scopedSdk)
    {
        var entries = new List<VfoxAliasEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var currentSdk = scopedSdk;

        foreach (var rawLine in SplitLines(output))
        {
            var trimmed = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(trimmed) ||
                IsDividerOrHeader(trimmed) ||
                trimmed.StartsWith("No aliases defined", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (TryParseTreeSectionHeader(rawLine, out var sectionSdk))
            {
                currentSdk = sectionSdk;
                continue;
            }

            var cleaned = CleanBulletLine(trimmed);

            // Native `vfox alias list`: `<sdk>@<alias> -> <sdk>@<version>` (check before generic column parser).
            var arrowIdx = cleaned.IndexOf("->", StringComparison.Ordinal);
            if (arrowIdx > 0)
            {
                var left = cleaned[..arrowIdx].Trim();
                var right = cleaned[(arrowIdx + 2)..].Trim();

                if (TrySplitSdkAtVersion(left, out var leftSdk, out var leftAlias) &&
                    TrySplitSdkAtVersion(right, out var rightSdk, out var rightVer) &&
                    string.Equals(leftSdk, rightSdk, StringComparison.OrdinalIgnoreCase) &&
                    VfoxCommandRunner.TryValidateIdentifier(leftAlias, out var normAlias) &&
                    VfoxCommandRunner.TryValidateToken(rightVer, out var normVer))
                {
                    AddAliasEntry(leftSdk, normAlias, NormalizeVersionString(normVer), entries, seen);
                    continue;
                }

                if (currentSdk is not null &&
                    VfoxCommandRunner.TryValidateIdentifier(left, out var scopedAlias) &&
                    VfoxCommandRunner.TryValidateToken(right, out var scopedTarget))
                {
                    var resolved = TrySplitSdkAtVersion(scopedTarget, out _, out var innerVer)
                        ? innerVer
                        : scopedTarget;
                    AddAliasEntry(currentSdk, scopedAlias, NormalizeVersionString(resolved), entries, seen);
                    continue;
                }
            }

            var columns = SplitTableColumns(cleaned);
            if (columns.Count == 3 &&
                VfoxCommandRunner.TryValidateIdentifier(columns[0], out var colSdk) &&
                !columns[0].Contains('@', StringComparison.Ordinal) &&
                VfoxCommandRunner.TryValidateIdentifier(columns[1], out var colAlias) &&
                VfoxCommandRunner.TryValidateToken(columns[2], out var colVersion) &&
                !SkippedHeaderTokens.Contains(colSdk))
            {
                AddAliasEntry(colSdk, colAlias, NormalizeVersionString(colVersion), entries, seen);
                continue;
            }

            var eqParts = cleaned.Split(['=', ':'], 2, StringSplitOptions.TrimEntries);
            if (eqParts.Length == 2 && currentSdk is not null &&
                VfoxCommandRunner.TryValidateIdentifier(eqParts[0], out var kvAlias) &&
                VfoxCommandRunner.TryValidateToken(eqParts[1], out var kvVersion))
            {
                AddAliasEntry(currentSdk, kvAlias, NormalizeVersionString(kvVersion), entries, seen);
                continue;
            }

            if (columns.Count == 2 && currentSdk is not null &&
                VfoxCommandRunner.TryValidateIdentifier(columns[0], out var pairAlias) &&
                VfoxCommandRunner.TryValidateToken(columns[1], out var pairVersion) &&
                !SkippedHeaderTokens.Contains(pairAlias))
            {
                AddAliasEntry(currentSdk, pairAlias, NormalizeVersionString(pairVersion), entries, seen);
            }
        }

        return entries;
    }

    private static bool ParseLinkCandidates(
        string output,
        string requestedSdk,
        out List<VfoxLinkCandidate> candidates,
        out string? ambiguousError)
    {
        candidates = [];
        ambiguousError = null;
        foreach (var rawLine in SplitLines(output))
        {
            var trimmed = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(trimmed) ||
                IsDividerOrHeader(trimmed) ||
                trimmed.StartsWith("Found:", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("Skipping ", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("No new ", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("Use the -y flag", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var cleaned = CleanBulletLine(trimmed);
            var pathMatch = WindowsPathRegex().Match(cleaned);
            if (!pathMatch.Success)
            {
                continue;
            }

            // Upstream `vfox link --detect` prints `  <sdk>@<version>  <path>  (<note>)`.
            var rawMatchedPath = pathMatch.Value.Trim();
            var strippedPath = TrailingNoteRegex().Replace(rawMatchedPath, string.Empty).Trim();
            var hasStrippedSuffix = !string.Equals(rawMatchedPath, strippedPath, StringComparison.Ordinal);

            var directValid = LocalPathGuard.TryNormalizeLocalPath(rawMatchedPath, out var directPath);
            var directExists = directValid && Directory.Exists(directPath);
            var strippedNormalized = string.Empty;
            var strippedValid = hasStrippedSuffix && LocalPathGuard.TryNormalizeLocalPath(strippedPath, out strippedNormalized);
            var strippedExists = strippedValid && Directory.Exists(strippedNormalized);

            if (directExists && strippedExists)
            {
                ambiguousError = $"Ambiguous vfox link path '{rawMatchedPath}': both '{directPath}' and '{strippedNormalized}' exist on disk.";
                return false;
            }

            string normalizedPath;
            if (directExists)
            {
                normalizedPath = directPath;
            }
            else if (hasStrippedSuffix)
            {
                if (!strippedValid)
                {
                    continue;
                }

                normalizedPath = strippedNormalized;
            }
            else if (directValid)
            {
                normalizedPath = directPath;
            }
            else
            {
                continue;
            }

            var prefix = cleaned[..pathMatch.Index].Trim();
            if (TrySplitSdkAtVersion(prefix, out var atSdk, out var atVersion))
            {
                candidates.Add(new VfoxLinkCandidate(atSdk, normalizedPath, NormalizeVersionString(atVersion)));
                continue;
            }

            var prefixTokens = prefix.Split([' ', '\t', '|', '@', ':'], StringSplitOptions.RemoveEmptyEntries);
            var sdkName = prefixTokens.Length > 0 && VfoxCommandRunner.TryValidateIdentifier(prefixTokens[0], out var parsedSdk)
                ? parsedSdk
                : requestedSdk;
            var detectedVersion = prefixTokens.Length >= 2 ? NormalizeVersionString(prefixTokens[1]) : null;
            candidates.Add(new VfoxLinkCandidate(sdkName, normalizedPath, detectedVersion));
        }

        return true;
    }

    private static VfoxDoctorReport ParseDoctorTextOutput(string rawOutput)
    {
        var issues = new List<VfoxDoctorIssue>();
        foreach (var rawLine in SplitLines(rawOutput))
        {
            var line = CleanBulletLine(rawLine);
            if (string.IsNullOrWhiteSpace(line) || IsDividerOrHeader(line))
            {
                continue;
            }

            var severity = ClassifyDoctorSeverity(line, explicitSeverity: null);
            var isDrift = line.Contains("sdk.drift", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("drift", StringComparison.OrdinalIgnoreCase);
            var requiresAdopt = line.Contains("--adopt", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("adopt", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("receipt", StringComparison.OrdinalIgnoreCase);

            var code = isDrift ? "sdk.drift" : "doctor.message";
            issues.Add(new VfoxDoctorIssue(
                Code: code,
                Severity: severity,
                Message: line,
                IsSdkDrift: isDrift,
                RequiresAdopt: requiresAdopt));
        }

        var healthy = issues.Where(static i => !i.Ignored)
            .All(static issue => issue.Severity is VfoxDoctorSeverity.Ok or VfoxDoctorSeverity.Info);
        return new VfoxDoctorReport(healthy, issues, rawOutput, ParsedFromJson: false);
    }

    private static bool TryParseDoctorJson(string trimmedJson, string rawOutput, out VfoxDoctorReport report)
    {
        report = default!;
        try
        {
            List<VfoxDoctorJsonItem?>? items = null;
            bool hasEnvelope = false;

            if (trimmedJson.StartsWith('['))
            {
                items = JsonSerializer.Deserialize(trimmedJson, VfoxJsonContext.Default.ListVfoxDoctorJsonItem);
            }
            else
            {
                var doc = JsonSerializer.Deserialize(trimmedJson, VfoxJsonContext.Default.VfoxDoctorJsonDocument);
                if (doc is not null)
                {
                    hasEnvelope = doc.Ok.HasValue || doc.Healthy.HasValue || doc.Findings is not null || doc.Issues is not null || doc.Checks is not null;
                    items = doc.Findings ?? doc.Issues ?? doc.Checks;
                }
            }

            if (items is null && !hasEnvelope)
            {
                return false;
            }

            if (items is not null && items.Any(static item => item is null))
            {
                return false;
            }

            var issues = new List<VfoxDoctorIssue>(items?.Count ?? 0);
            if (items is not null)
            {
                foreach (var item in items)
                {
                    if (item is null)
                    {
                        continue;
                    }

                    var code = FirstNonEmpty(item.Code, item.Id) ?? "doctor.check";
                    var detailText = ExtractDoctorDetail(item.Detail);
                    var message = FirstNonEmpty(item.Message, item.Summary, detailText) ?? code;
                    var severity = ClassifyDoctorSeverity(message, FirstNonEmpty(item.Severity, item.Status, item.Level));
                    if (string.Equals(code, "path.not-activated", StringComparison.OrdinalIgnoreCase) &&
                        severity == VfoxDoctorSeverity.Warning)
                    {
                        // WinRack runs `vfox doctor --json` inside a non-interactive child process without loading shell profiles.
                        severity = VfoxDoctorSeverity.Info;
                    }
                    var sdkName = FirstNonEmpty(item.SdkName, item.Sdk, item.Tool);
                    var fixText = ExtractDoctorFix(item.Fix);
                    var hintsText = item.Hints is { Count: > 0 }
                        ? string.Join("; ", item.Hints.Where(static h => !string.IsNullOrWhiteSpace(h)).Select(static h => h.Trim()))
                        : null;
                    var suggestedAction = FirstNonEmpty(fixText, item.SuggestedAction, item.Suggestion, hintsText);
                    var ignored = item.Ignored ?? false;

                    var isDrift = code.Contains("sdk.drift", StringComparison.OrdinalIgnoreCase) ||
                        code.Contains("drift", StringComparison.OrdinalIgnoreCase) ||
                        (suggestedAction?.Contains("--reinstall", StringComparison.OrdinalIgnoreCase) ?? false);
                    var requiresAdopt = code.Contains("adopt", StringComparison.OrdinalIgnoreCase) ||
                        code.Contains("receipt", StringComparison.OrdinalIgnoreCase) ||
                        (suggestedAction?.Contains("--adopt", StringComparison.OrdinalIgnoreCase) ?? false) ||
                        message.Contains("adopt", StringComparison.OrdinalIgnoreCase);

                    issues.Add(new VfoxDoctorIssue(
                        Code: code,
                        Severity: severity,
                        Message: message,
                        SdkName: sdkName,
                        Version: item.Version,
                        SuggestedAction: suggestedAction,
                        IsSdkDrift: isDrift,
                        RequiresAdopt: requiresAdopt,
                        Ignored: ignored));
                }
            }

            // Treat non-ignored Warning and Error findings as unhealthy even when upstream `ok` only flags errors.
            var healthy = issues
                .Where(static issue => !issue.Ignored)
                .All(static issue => issue.Severity is VfoxDoctorSeverity.Ok or VfoxDoctorSeverity.Info);

            report = new VfoxDoctorReport(healthy, issues, rawOutput, ParsedFromJson: true);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? ExtractDoctorDetail(JsonElement? detail)
    {
        if (detail is not { } element || element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        if (element.ValueKind == JsonValueKind.String)
        {
            return element.GetString();
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var propName in (string[])["message", "detail", "summary", "reason"])
            {
                if (element.TryGetProperty(propName, out var prop) && prop.ValueKind == JsonValueKind.String)
                {
                    return prop.GetString();
                }
            }
        }

        return element.GetRawText();
    }

    private static string? ExtractDoctorFix(JsonElement? fix)
    {
        if (fix is not { } element || element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        if (element.ValueKind == JsonValueKind.String)
        {
            return element.GetString();
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            var commands = new List<string>();
            foreach (var entry in element.EnumerateArray())
            {
                if (entry.ValueKind == JsonValueKind.String)
                {
                    var text = entry.GetString();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        commands.Add(text.Trim());
                    }
                }
            }

            return commands.Count > 0 ? string.Join("; ", commands) : null;
        }

        return element.GetRawText();
    }

    private static bool LooksLikeJsonPayload(string trimmed)
    {
        if (trimmed.StartsWith('{'))
        {
            return true;
        }

        if (!trimmed.StartsWith('['))
        {
            return false;
        }

        var afterBracket = trimmed.AsSpan(1).TrimStart();
        if (afterBracket.IsEmpty ||
            afterBracket[0] is '{' or ']' or '"' or '[' ||
            IsJsonKeywordToken(afterBracket, "null") ||
            IsJsonKeywordToken(afterBracket, "true") ||
            IsJsonKeywordToken(afterBracket, "false"))
        {
            return true;
        }

        if (afterBracket[0] is '-' || char.IsAsciiDigit(afterBracket[0]))
        {
            try
            {
                using (JsonDocument.Parse(trimmed))
                {
                    return true;
                }
            }
            catch (JsonException)
            {
                return !IsNumberedTextDiagnosticLine(afterBracket);
            }
        }

        return false;
    }

    private static bool IsNumberedTextDiagnosticLine(ReadOnlySpan<char> afterBracket)
    {
        var digitCount = 0;
        while (digitCount < afterBracket.Length && char.IsAsciiDigit(afterBracket[digitCount]))
        {
            digitCount++;
        }

        return digitCount > 0 &&
               digitCount + 1 < afterBracket.Length &&
               afterBracket[digitCount] == ']' &&
               char.IsWhiteSpace(afterBracket[digitCount + 1]);
    }

    private static bool IsJsonKeywordToken(ReadOnlySpan<char> span, string keyword)
        => span.StartsWith(keyword, StringComparison.Ordinal) &&
           (span.Length == keyword.Length ||
            span[keyword.Length] is ',' or ']' ||
            char.IsWhiteSpace(span[keyword.Length]));

    private static VfoxDoctorSeverity ClassifyDoctorSeverity(string text, string? explicitSeverity)
    {
        if (!string.IsNullOrWhiteSpace(explicitSeverity))
        {
            var token = explicitSeverity.Trim();
            if (token.Equals("error", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("fail", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("failed", StringComparison.OrdinalIgnoreCase))
            {
                return VfoxDoctorSeverity.Error;
            }

            if (token.Equals("warn", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("warning", StringComparison.OrdinalIgnoreCase))
            {
                return VfoxDoctorSeverity.Warning;
            }

            if (token.Equals("ok", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("pass", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("passed", StringComparison.OrdinalIgnoreCase))
            {
                return VfoxDoctorSeverity.Ok;
            }

            if (token.Equals("info", StringComparison.OrdinalIgnoreCase))
            {
                return VfoxDoctorSeverity.Info;
            }
        }

        if (text.Contains("[ERROR]", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("error", StringComparison.OrdinalIgnoreCase))
        {
            return VfoxDoctorSeverity.Error;
        }

        if (text.Contains("[WARN]", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("warning", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("sdk.drift", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("shadowed", StringComparison.OrdinalIgnoreCase))
        {
            return VfoxDoctorSeverity.Warning;
        }

        if (text.Contains("[OK]", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("ok", StringComparison.OrdinalIgnoreCase))
        {
            return VfoxDoctorSeverity.Ok;
        }

        return VfoxDoctorSeverity.Info;
    }

    private static string[] SplitLines(string text)
        => text.Split(LineSplitChars, StringSplitOptions.RemoveEmptyEntries);

    private static string CleanBulletLine(string rawLine)
        => rawLine.Trim().TrimStart(BulletTrimChars).Trim();

    private static string CleanTreeOrBulletLine(string rawLine)
        => rawLine.Trim().TrimStart(TreeAndBulletTrimChars).Trim();

    private static bool ContainsTreeBranchPrefix(string trimmedLine)
        => trimmedLine.StartsWith('├') || trimmedLine.StartsWith('└') || trimmedLine.StartsWith('│');

    private static bool IsListPreambleOrDivider(string trimmed)
        => IsDividerOrHeader(trimmed) ||
           trimmed.Equals("All installed sdk versions", StringComparison.OrdinalIgnoreCase) ||
           trimmed.Equals("No sdk installed", StringComparison.OrdinalIgnoreCase) ||
           trimmed.StartsWith("you don't have any sdk", StringComparison.OrdinalIgnoreCase);

    private static bool IsDividerOrHeader(string line)
    {
        if (line.All(static ch => ch is '-' or '=' or '+' or '|' or ' '))
        {
            return true;
        }

        return line.StartsWith("NAME", StringComparison.OrdinalIgnoreCase) ||
               line.StartsWith("SDK", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryParseTreeSectionHeader(string rawLine, out string sdkName)
    {
        sdkName = string.Empty;
        if (rawLine.Length == 0 || char.IsWhiteSpace(rawLine[0]) || rawLine[0] == '│')
        {
            return false;
        }

        var trimmed = rawLine.Trim();

        // Upstream `vfox list`: top-level SDK branches rendered as `├─┬java`, `└─┬nodejs`,
        // or standalone installed plugins with no versions (`├──golang`, `└──python`).
        if (trimmed.StartsWith("├─┬", StringComparison.Ordinal) ||
            trimmed.StartsWith("└─┬", StringComparison.Ordinal) ||
            trimmed.StartsWith("├──", StringComparison.Ordinal) ||
            trimmed.StartsWith("└──", StringComparison.Ordinal))
        {
            var treeCandidate = trimmed[3..].Trim();
            if (VfoxCommandRunner.TryValidateIdentifier(treeCandidate, out var treeSdk) &&
                !SkippedHeaderTokens.Contains(treeSdk))
            {
                sdkName = treeSdk;
                return true;
            }

            return false;
        }

        if (!trimmed.EndsWith(':'))
        {
            return false;
        }

        var candidate = trimmed[..^1].Trim();
        if (!VfoxCommandRunner.TryValidateIdentifier(candidate, out var normalized) ||
            SkippedHeaderTokens.Contains(normalized))
        {
            return false;
        }

        sdkName = normalized;
        return true;
    }

    private static string ExtractVersionLabelFromTreeLine(string line)
    {
        var label = line;
        foreach (var marker in (string[])[" (linked", " [linked", " (external", " [alias:", " <-", " <—", " (global)", " [global]", " (current)"])
        {
            var idx = label.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                label = label[..idx];
            }
        }

        var stripped = StripMarkerWords(label);
        return StripTrailingParenthesizedSourceVersion(stripped);
    }

    private static string StripTrailingParenthesizedSourceVersion(string label)
    {
        var trimmed = label.Trim();
        if (!trimmed.EndsWith(')'))
        {
            return trimmed;
        }

        var openIndex = trimmed.LastIndexOf(" (", StringComparison.Ordinal);
        if (openIndex <= 0)
        {
            return trimmed;
        }

        var prefix = trimmed[..openIndex].TrimEnd();
        return prefix.Length > 0 ? prefix : trimmed;
    }

    private static bool TrySplitSdkAtVersion(string line, out string sdk, out string version)
    {
        sdk = string.Empty;
        version = string.Empty;

        var firstSpace = line.IndexOfAny(ColumnSplitChars);
        var head = firstSpace > 0 ? line[..firstSpace] : line;
        var atIdx = head.IndexOf('@');
        if (atIdx <= 0 || atIdx >= head.Length - 1)
        {
            return false;
        }

        var candidateSdk = head[..atIdx].Trim();
        var candidateVer = StripMarkerWords(head[(atIdx + 1)..]);
        if (!VfoxCommandRunner.TryValidateIdentifier(candidateSdk, out var normalizedSdk) ||
            string.IsNullOrWhiteSpace(candidateVer))
        {
            return false;
        }

        sdk = normalizedSdk;
        version = candidateVer;
        return true;
    }

    private static bool ContainsGlobalMarker(string line)
        => line.TrimStart().StartsWith('*') ||
           line.Contains("<-", StringComparison.Ordinal) ||
           line.Contains("<—", StringComparison.Ordinal) ||
           line.Contains("(global)", StringComparison.OrdinalIgnoreCase) ||
           line.Contains("[global]", StringComparison.OrdinalIgnoreCase) ||
           line.Contains("(current)", StringComparison.OrdinalIgnoreCase);

    private static bool ContainsLinkedMarker(string line)
        => line.Contains("(linked", StringComparison.OrdinalIgnoreCase) ||
           line.Contains("[linked", StringComparison.OrdinalIgnoreCase) ||
           line.Contains("(external)", StringComparison.OrdinalIgnoreCase);

    private static bool IsSdkHeaderCandidate(string token)
    {
        var candidate = token.TrimEnd(':');
        return VfoxCommandRunner.TryValidateIdentifier(candidate, out _) &&
               !SkippedHeaderTokens.Contains(candidate);
    }

    private static string? ExtractFirstVersionToken(IEnumerable<string> tokens)
    {
        foreach (var token in tokens)
        {
            var cleaned = StripMarkerWords(token);
            if (!string.IsNullOrWhiteSpace(cleaned) &&
                !cleaned.Equals("<-", StringComparison.Ordinal) &&
                !cleaned.Equals("<—", StringComparison.Ordinal) &&
                !cleaned.Equals("->", StringComparison.Ordinal))
            {
                return cleaned;
            }
        }

        return null;
    }

    private static string StripMarkerWords(string token)
    {
        var current = token.Trim().Trim('*', ',', ';');
        foreach (var marker in InlineMarkerTags)
        {
            current = current.Replace(marker, string.Empty, StringComparison.OrdinalIgnoreCase);
        }

        return current.Trim().Trim('*', ',', ';');
    }

    private static string NormalizeVersionString(string version)
    {
        var trimmed = version.Trim();
        if ((trimmed.StartsWith('v') || trimmed.StartsWith('V')) &&
            trimmed.Length > 1 &&
            char.IsAsciiDigit(trimmed[1]))
        {
            return trimmed[1..];
        }

        return trimmed;
    }

    private static bool LooksLikeSearchVersionToken(string token)
    {
        var normalized = NormalizeVersionString(token);
        return normalized.Length > 0 &&
               normalized.IndexOfAny(SearchTokenForbiddenChars) < 0 &&
               normalized.Any(static ch => char.IsAsciiDigit(ch)) &&
               !normalized.Contains(":\\", StringComparison.Ordinal);
    }

    private static List<string> SplitTableColumns(string line)
    {
        var pipeParts = line.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (pipeParts.Length > 1)
        {
            return [.. pipeParts];
        }

        var wideParts = WideWhitespaceRegex().Split(line)
            .Select(static s => s.Trim())
            .Where(static s => s.Length > 0)
            .ToList();
        if (wideParts.Count > 1)
        {
            return wideParts;
        }

        return [.. line.Split(ColumnSplitChars, StringSplitOptions.RemoveEmptyEntries)];
    }

    private static void EnsureSdkGroup(
        string sdk,
        Dictionary<string, List<VfoxSdkVersionInfo>> grouped,
        List<string> orderedSdks)
    {
        if (!grouped.ContainsKey(sdk))
        {
            grouped[sdk] = [];
            orderedSdks.Add(sdk);
        }
    }

    private static void AddInstalledEntry(
        string sdk,
        string version,
        bool isGlobal,
        bool isLinked,
        string rawLabel,
        Dictionary<string, List<VfoxSdkVersionInfo>> grouped,
        List<string> orderedSdks)
    {
        EnsureSdkGroup(sdk, grouped, orderedSdks);
        var normalizedVer = NormalizeVersionString(version);
        var list = grouped[sdk];

        var existingIdx = list.FindIndex(item => string.Equals(item.Version, normalizedVer, StringComparison.OrdinalIgnoreCase));
        if (existingIdx >= 0)
        {
            var existing = list[existingIdx];
            list[existingIdx] = existing with
            {
                IsCurrentGlobal = existing.IsCurrentGlobal || isGlobal,
                IsLinkedExternal = existing.IsLinkedExternal || isLinked,
            };
            return;
        }

        list.Add(new VfoxSdkVersionInfo(sdk, normalizedVer, isGlobal, isLinked, rawLabel));
    }

    private static void AddAliasEntry(
        string sdk,
        string alias,
        string version,
        List<VfoxAliasEntry> entries,
        HashSet<string> seen)
    {
        if (seen.Add($"{sdk}\0{alias}"))
        {
            entries.Add(new VfoxAliasEntry(sdk, alias, version));
        }
    }

    private async ValueTask<WinRackResult<string>> TryRecordConfigSnapshotAsync(
        string configPath,
        string sourceSummary,
        CancellationToken cancellationToken)
    {
        byte[]? existingBytes = null;
        if (File.Exists(configPath))
        {
            var (readOk, bytes) = await AtomicFileWriter.TryReadBoundedBytesSharedAsync(
                configPath,
                MaxManifestBytes,
                cancellationToken).ConfigureAwait(false);
            if (!readOk)
            {
                return WinRackResult.Fail<string>(
                    WinRackErrorCode.ValidationFailed,
                    $"vfox config.yaml exceeds the {MaxManifestBytes} byte safety limit.");
            }

            existingBytes = bytes;
        }

        var existedBefore = existingBytes is not null;
        var entry = new ChangeSnapshotEntry(
            SnapshotTargetKind.YamlFile,
            Path.GetFullPath(configPath),
            RegistryKey: null,
            ValueName: null,
            ValueKind: null,
            ExistedBefore: existedBefore,
            PreviousContent: existedBefore ? System.Text.Encoding.UTF8.GetString(existingBytes!) : null,
            PreviousHash: existedBefore ? FileChangeJournal.ComputeSha256Hex(existingBytes!) : null,
            PostChangeHash: null);

        var snapResult = await _changeJournal!.RecordSnapshotAsync(
            ChangeTrigger.VfoxConfig,
            sourceSummary,
            [entry],
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!snapResult.TryGetSuccess(out var snapshot))
        {
            snapResult.TryGetFailure(out var failure);
            return WinRackResult.Fail<string>(failure.Code, failure.Detail, failure.Parameters);
        }

        return WinRackResult.Ok(snapshot.SnapshotId);
    }

    private async ValueTask<WinRackResult> FinalizeConfigSnapshotAsync(
        string snapshotId,
        CancellationToken cancellationToken)
    {
        try
        {
            var finResult = await _changeJournal!.FinalizePostChangeStateAsync(snapshotId, cancellationToken).ConfigureAwait(false);
            if (!finResult.TryGetSuccess(out _))
            {
                finResult.TryGetFailure(out var finFailure);
                var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["snapshotId"] = snapshotId,
                };
                return WinRackResult.Fail(finFailure.Code, finFailure.Detail, parameters);
            }

            return WinRackResult.Ok();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or OperationCanceledException)
        {
            var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["snapshotId"] = snapshotId,
            };
            var failureCode = ex is OperationCanceledException
                ? WinRackErrorCode.Cancelled
                : WinRackErrorCode.GeneralError;
            return WinRackResult.Fail(failureCode, ex.Message, parameters);
        }
    }

    internal static bool TryParseVersionHomePath(string? rawOutput, out string safeHomePath)
    {
        safeHomePath = string.Empty;
        if (string.IsNullOrWhiteSpace(rawOutput))
        {
            return false;
        }

        var trimmed = rawOutput.Trim();
        if (trimmed.StartsWith('{') && trimmed.EndsWith('}'))
        {
            try
            {
                var doc = JsonSerializer.Deserialize(trimmed, VfoxJsonContext.Default.VfoxInfoJsonDocument);
                var candidate = FirstNonEmpty(doc?.Home, doc?.Path, doc?.InstallPath);
                if (!string.IsNullOrWhiteSpace(candidate) &&
                    LocalPathGuard.TryNormalizeLocalPath(candidate, out safeHomePath))
                {
                    return true;
                }
            }
            catch (JsonException)
            {
                // Fall through to text-line extraction if output is not valid JSON.
            }
        }

        var candidateLines = trimmed
            .Split(LineSplitChars, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(static line =>
                line.StartsWith("Home", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("Path", StringComparison.OrdinalIgnoreCase));
        foreach (var rawLine in candidateLines)
        {
            var match = WindowsPathRegex().Match(rawLine);
            if (match.Success && LocalPathGuard.TryNormalizeLocalPath(match.Value.Trim(), out safeHomePath))
            {
                return true;
            }
        }

        return false;
    }

    private static string? FirstNonEmpty(params string?[] candidates)
        => candidates.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value))?.Trim();

    [GeneratedRegex(@"\s{2,}", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 500)]
    private static partial Regex WideWhitespaceRegex();

    [GeneratedRegex(@"[A-Za-z]:\\[^\r\n]+", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 500)]
    private static partial Regex WindowsPathRegex();

    [GeneratedRegex(@"\s{2,}\([^)]*\)\s*$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 500)]
    private static partial Regex TrailingNoteRegex();

    [GeneratedRegex(@"\[([^\]]*)\]", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 500)]
    private static partial Regex BracketedMetadataRegex();

    [GeneratedRegex(@"Update plugin\(([^)]+)\) failed", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 500)]
    private static partial Regex UpdatePluginFailedRegex();
}
