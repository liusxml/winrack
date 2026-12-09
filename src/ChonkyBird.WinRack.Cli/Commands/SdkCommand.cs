using ChonkyBird.WinRack.Cli.Output;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Orchestration.Security;
using ChonkyBird.WinRack.Core.Vfox.Abstractions;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Core.Vfox.ProjectExport;
using ChonkyBird.WinRack.Core.Vfox.Runner;

namespace ChonkyBird.WinRack.Cli.Commands;

/// <summary>
/// Implements <c>winrack sdk &lt;list|current|link-detect|install|use-global|unuse-global|export-toml|link&gt;</c>
/// (<c>L0</c>/<c>L2</c>/<c>L3</c>).
/// </summary>
public sealed class SdkCommand : ICliCommand
{
    private readonly IWinRackPathProvider _pathProvider;
    private readonly IVfoxService _vfoxService;
    private readonly IVfoxTomlGenerator _tomlGenerator;

    /// <summary>
    /// Initializes a new <see cref="SdkCommand"/>.
    /// </summary>
    /// <param name="pathProvider">WinRack data root path provider.</param>
    /// <param name="vfoxService"><c>vfox</c> domain service.</param>
    /// <param name="tomlGenerator">Project <c>.vfox.toml</c> CST generator and preview renderer.</param>
    public SdkCommand(
        IWinRackPathProvider pathProvider,
        IVfoxService vfoxService,
        IVfoxTomlGenerator tomlGenerator)
    {
        ArgumentNullException.ThrowIfNull(pathProvider);
        ArgumentNullException.ThrowIfNull(vfoxService);
        ArgumentNullException.ThrowIfNull(tomlGenerator);

        _pathProvider = pathProvider;
        _vfoxService = vfoxService;
        _tomlGenerator = tomlGenerator;
    }

    /// <inheritdoc />
    public string Name => "sdk";

    /// <inheritdoc />
    public async Task<int> ExecuteAsync(CliCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (context.Arguments.Count == 0)
        {
            return await CliCommandHelpers.WriteInvalidArgumentsAsync(context).ConfigureAwait(false);
        }

        var subcommand = context.Arguments[0].Trim().ToLowerInvariant();
        var subArgs = context.Arguments.Skip(1).ToArray();

        return subcommand switch
        {
            "list" => await ExecuteListAsync(context, subArgs, cancellationToken).ConfigureAwait(false),
            "current" => await ExecuteCurrentAsync(context, subArgs, cancellationToken).ConfigureAwait(false),
            "link-detect" => await ExecuteLinkDetectAsync(context, subArgs, cancellationToken).ConfigureAwait(false),
            "install" => await ExecuteInstallAsync(context, subArgs, cancellationToken).ConfigureAwait(false),
            "use-global" => await ExecuteUseGlobalAsync(context, subArgs, cancellationToken).ConfigureAwait(false),
            "unuse-global" => await ExecuteUnuseGlobalAsync(context, subArgs, cancellationToken).ConfigureAwait(false),
            "export-toml" => await ExecuteExportTomlAsync(context, subArgs, cancellationToken).ConfigureAwait(false),
            "link" => await RejectLinkAsync(context).ConfigureAwait(false),
            _ => await CliCommandHelpers.WriteInvalidArgumentsAsync(context).ConfigureAwait(false),
        };
    }

    private async Task<int> ExecuteListAsync(
        CliCommandContext context,
        string[] args,
        CancellationToken cancellationToken)
    {
        if (args.Length > 0)
        {
            return await CliCommandHelpers.WriteInvalidArgumentsAsync(context, commandOverride: "sdk list").ConfigureAwait(false);
        }

        var settingsProbe = EnvCheckCommand.InspectSettingsReadOnly(_pathProvider.SettingsFilePath);
        var sdksResult = await _vfoxService.ListInstalledSdksWithSettingsAsync(settingsProbe.Settings, cancellationToken).ConfigureAwait(false);
        if (!sdksResult.TryGetSuccess(out var sdks))
        {
            sdksResult.TryGetFailure(out var failure);
            return await CliCommandHelpers.WriteFailureAsync(context, failure, "sdk list").ConfigureAwait(false);
        }

        var items = sdks
            .Select(static s => new SdkInstalledItem(
                SdkName: s.SdkName,
                ActiveGlobalVersion: s.ActiveGlobalVersion,
                Versions: s.Versions
                    .Select(static v => new SdkVersionItem(v.Version, v.IsCurrentGlobal, v.IsLinkedExternal))
                    .ToArray()))
            .ToArray();

        var data = new SdkListData(items);
        return await CliCommandHelpers.WriteSuccessAsync(
            context,
            data,
            CliJsonContext.Default.CliJsonEnvelopeSdkListData,
            d => HumanOutputFormatter.FormatSdkList(d, context.Culture),
            commandOverride: "sdk list",
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> ExecuteCurrentAsync(
        CliCommandContext context,
        string[] args,
        CancellationToken cancellationToken)
    {
        if (args.Length > 0)
        {
            return await CliCommandHelpers.WriteInvalidArgumentsAsync(context, commandOverride: "sdk current").ConfigureAwait(false);
        }

        var settingsProbe = EnvCheckCommand.InspectSettingsReadOnly(_pathProvider.SettingsFilePath);
        var sdksResult = await _vfoxService.ListInstalledSdksWithSettingsAsync(settingsProbe.Settings, cancellationToken).ConfigureAwait(false);
        if (!sdksResult.TryGetSuccess(out var sdks))
        {
            sdksResult.TryGetFailure(out var failure);
            return await CliCommandHelpers.WriteFailureAsync(context, failure, "sdk current").ConfigureAwait(false);
        }

        var globals = sdks
            .Where(static s => !string.IsNullOrWhiteSpace(s.ActiveGlobalVersion))
            .Select(static s => new CliGlobalSdkSummary(s.SdkName, s.ActiveGlobalVersion!))
            .ToArray();

        return await CliCommandHelpers.WriteSuccessAsync(
            context,
            new SdkCurrentData(globals),
            CliJsonContext.Default.CliJsonEnvelopeSdkCurrentData,
            HumanOutputFormatter.FormatSdkCurrent,
            commandOverride: "sdk current",
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> ExecuteLinkDetectAsync(
        CliCommandContext context,
        string[] args,
        CancellationToken cancellationToken)
    {
        if (args.Length > 1)
        {
            return await CliCommandHelpers.WriteInvalidArgumentsAsync(context, commandOverride: "sdk link-detect").ConfigureAwait(false);
        }

        var settingsProbe = EnvCheckCommand.InspectSettingsReadOnly(_pathProvider.SettingsFilePath);
        List<string> targetSdks;
        if (args.Length == 1)
        {
            if (!VfoxCommandRunner.TryValidateIdentifier(args[0], out var singleSdk))
            {
                return await CliCommandHelpers.WriteInvalidArgumentsAsync(context, commandOverride: "sdk link-detect").ConfigureAwait(false);
            }

            targetSdks = [singleSdk];
        }
        else
        {
            var installedResult = await _vfoxService.ListInstalledSdksWithSettingsAsync(settingsProbe.Settings, cancellationToken).ConfigureAwait(false);
            if (!installedResult.TryGetSuccess(out var installedSdks))
            {
                installedResult.TryGetFailure(out var installedFailure);
                return await CliCommandHelpers.WriteFailureAsync(context, installedFailure, "sdk link-detect").ConfigureAwait(false);
            }

            targetSdks = installedSdks.Select(static s => s.SdkName).ToList();
        }

        var candidates = new List<SdkLinkCandidateItem>();
        foreach (var sdkName in targetSdks)
        {
            var detectResult = await _vfoxService.DetectExternalSdksWithSettingsAsync(settingsProbe.Settings, sdkName, cancellationToken).ConfigureAwait(false);
            if (!detectResult.TryGetSuccess(out var sdkCandidates))
            {
                detectResult.TryGetFailure(out var detectFailure);
                return await CliCommandHelpers.WriteFailureAsync(context, detectFailure, "sdk link-detect").ConfigureAwait(false);
            }

            foreach (var candidate in sdkCandidates)
            {
                candidates.Add(new SdkLinkCandidateItem(
                    candidate.SdkName,
                    candidate.DirectoryPath,
                    candidate.DetectedVersion));
            }
        }

        var data = new SdkLinkDetectData(targetSdks, candidates);
        return await CliCommandHelpers.WriteSuccessAsync(
            context,
            data,
            CliJsonContext.Default.CliJsonEnvelopeSdkLinkDetectData,
            HumanOutputFormatter.FormatSdkLinkDetect,
            commandOverride: "sdk link-detect",
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> ExecuteInstallAsync(
        CliCommandContext context,
        string[] args,
        CancellationToken cancellationToken)
    {
        if (args.Length != 1 ||
            args[0].StartsWith('-') ||
            !CliCommandHelpers.TryParseExactSdkVersionSpec(args[0], out var normalizedSdk, out var normalizedVersion))
        {
            return await CliCommandHelpers.WriteInvalidArgumentsAsync(
                context,
                "Expected <sdk>@<exactVersion> (wildcards and 'latest' are rejected).",
                "sdk install").ConfigureAwait(false);
        }

        var pluginsResult = await _vfoxService.ListAvailablePluginsAsync(cancellationToken).ConfigureAwait(false);
        if (!pluginsResult.TryGetSuccess(out var availablePlugins))
        {
            pluginsResult.TryGetFailure(out var pluginsFailure);
            return await CliCommandHelpers.WriteFailureAsync(context, pluginsFailure, "sdk install").ConfigureAwait(false);
        }

        var policyResult = HeadlessPolicyGuard.EvaluateSdkInstall(normalizedSdk, normalizedVersion, availablePlugins);
        if (policyResult.TryGetFailure(out var policyFailure))
        {
            return await CliCommandHelpers.WriteFailureAsync(context, policyFailure, "sdk install").ConfigureAwait(false);
        }

        var onOutputLine = CliCommandHelpers.CreateOutputLineCallback(context);
        var matchedPlugin = availablePlugins.First(p => string.Equals(p.Name, normalizedSdk, StringComparison.OrdinalIgnoreCase));
        if (!matchedPlugin.IsInstalled)
        {
            var addPluginResult = await _vfoxService.AddPluginAsync(
                normalizedSdk,
                sourceUrl: null,
                onOutputLine: onOutputLine,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (addPluginResult.TryGetFailure(out var addPluginFailure))
            {
                return await CliCommandHelpers.WriteFailureAsync(context, addPluginFailure, "sdk install").ConfigureAwait(false);
            }
        }

        var installResult = await _vfoxService.InstallVersionAsync(
            normalizedSdk,
            normalizedVersion,
            reinstall: false,
            onOutputLine: onOutputLine,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!installResult.TryGetSuccess(out var cmdResult))
        {
            installResult.TryGetFailure(out var installFailure);
            return await CliCommandHelpers.WriteFailureAsync(context, installFailure, "sdk install").ConfigureAwait(false);
        }

        var data = new SdkOperationData(
            Action: "install",
            SdkName: normalizedSdk,
            Version: normalizedVersion,
            EnvironmentBroadcastSucceeded: cmdResult.EnvironmentBroadcastSucceeded,
            Summary: ExtractConciseOutcome(cmdResult, $"Installed {normalizedSdk}@{normalizedVersion}."));

        return await CliCommandHelpers.WriteSuccessAsync(
            context,
            data,
            CliJsonContext.Default.CliJsonEnvelopeSdkOperationData,
            d => HumanOutputFormatter.FormatSdkOperation(d, context.Culture),
            commandOverride: "sdk install",
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> ExecuteUseGlobalAsync(
        CliCommandContext context,
        string[] args,
        CancellationToken cancellationToken)
    {
        if (args.Length != 1 ||
            args[0].StartsWith('-') ||
            !CliCommandHelpers.TryParseExactSdkVersionSpec(args[0], out var normalizedSdk, out var normalizedVersion))
        {
            return await CliCommandHelpers.WriteInvalidArgumentsAsync(
                context,
                "Expected <sdk>@<exactVersion>.",
                "sdk use-global").ConfigureAwait(false);
        }

        var result = await _vfoxService.UseGlobalVersionAsync(
            normalizedSdk,
            normalizedVersion,
            onOutputLine: CliCommandHelpers.CreateOutputLineCallback(context),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!result.TryGetSuccess(out var cmdResult))
        {
            result.TryGetFailure(out var failure);
            return await CliCommandHelpers.WriteFailureAsync(context, failure, "sdk use-global").ConfigureAwait(false);
        }

        var data = new SdkOperationData(
            Action: "use-global",
            SdkName: normalizedSdk,
            Version: normalizedVersion,
            EnvironmentBroadcastSucceeded: cmdResult.EnvironmentBroadcastSucceeded,
            Summary: ExtractConciseOutcome(cmdResult, $"Activated global {normalizedSdk}@{normalizedVersion}."));

        return await CliCommandHelpers.WriteSuccessAsync(
            context,
            data,
            CliJsonContext.Default.CliJsonEnvelopeSdkOperationData,
            d => HumanOutputFormatter.FormatSdkOperation(d, context.Culture),
            commandOverride: "sdk use-global",
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> ExecuteUnuseGlobalAsync(
        CliCommandContext context,
        string[] args,
        CancellationToken cancellationToken)
    {
        if (args.Length != 1 || !VfoxCommandRunner.TryValidateIdentifier(args[0], out var normalizedSdk))
        {
            return await CliCommandHelpers.WriteInvalidArgumentsAsync(context, commandOverride: "sdk unuse-global").ConfigureAwait(false);
        }

        var result = await _vfoxService.UnuseGlobalVersionAsync(
            normalizedSdk,
            onOutputLine: CliCommandHelpers.CreateOutputLineCallback(context),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!result.TryGetSuccess(out var cmdResult))
        {
            result.TryGetFailure(out var failure);
            return await CliCommandHelpers.WriteFailureAsync(context, failure, "sdk unuse-global").ConfigureAwait(false);
        }

        var data = new SdkOperationData(
            Action: "unuse-global",
            SdkName: normalizedSdk,
            Version: null,
            EnvironmentBroadcastSucceeded: cmdResult.EnvironmentBroadcastSucceeded,
            Summary: ExtractConciseOutcome(cmdResult, $"Cleared global version for '{normalizedSdk}'."));

        return await CliCommandHelpers.WriteSuccessAsync(
            context,
            data,
            CliJsonContext.Default.CliJsonEnvelopeSdkOperationData,
            d => HumanOutputFormatter.FormatSdkOperation(d, context.Culture),
            commandOverride: "sdk unuse-global",
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> ExecuteExportTomlAsync(
        CliCommandContext context,
        string[] args,
        CancellationToken cancellationToken)
    {
        if (!TryParseExportTomlArgs(args, out var parsed))
        {
            return await CliCommandHelpers.WriteInvalidArgumentsAsync(context, commandOverride: "sdk export-toml").ConfigureAwait(false);
        }

        List<VfoxTomlSelection> selections;
        if (parsed.RawSpecs.Count > 0)
        {
            selections = new List<VfoxTomlSelection>(parsed.RawSpecs.Count);
            foreach (var rawSpec in parsed.RawSpecs)
            {
                if (!CliCommandHelpers.TrySplitSdkVersionSpec(rawSpec, out var sdk, out var verOrAlias))
                {
                    return await CliCommandHelpers.WriteInvalidArgumentsAsync(
                        context,
                        $"Invalid --sdk specifier '{rawSpec}'; expected <sdk>@<versionOrAlias>.",
                        "sdk export-toml").ConfigureAwait(false);
                }

                selections.Add(new VfoxTomlSelection(sdk, verOrAlias));
            }
        }
        else
        {
            var settingsProbe = EnvCheckCommand.InspectSettingsReadOnly(_pathProvider.SettingsFilePath);
            var installedResult = await _vfoxService.ListInstalledSdksWithSettingsAsync(settingsProbe.Settings, cancellationToken).ConfigureAwait(false);
            if (!installedResult.TryGetSuccess(out var installedSdks))
            {
                installedResult.TryGetFailure(out var installedFailure);
                return await CliCommandHelpers.WriteFailureAsync(context, installedFailure, "sdk export-toml").ConfigureAwait(false);
            }

            selections = installedSdks
                .Where(static s => !string.IsNullOrWhiteSpace(s.ActiveGlobalVersion))
                .Select(static s => new VfoxTomlSelection(s.SdkName, s.ActiveGlobalVersion!))
                .ToList();

            if (selections.Count == 0)
            {
                return await CliCommandHelpers.WriteFailureAsync(
                    context,
                    new WinRackFailure(WinRackErrorCode.ValidationFailed, "No active global SDKs found to export; pass --sdk <sdk>@<version> explicitly."),
                    "sdk export-toml").ConfigureAwait(false);
            }
        }

        if (string.IsNullOrWhiteSpace(parsed.Directory))
        {
            var previewResult = await _tomlGenerator.RenderPreviewAsync(selections, cancellationToken).ConfigureAwait(false);
            if (!previewResult.TryGetSuccess(out var preview))
            {
                previewResult.TryGetFailure(out var previewFailure);
                return await CliCommandHelpers.WriteFailureAsync(context, previewFailure, "sdk export-toml").ConfigureAwait(false);
            }

            var previewData = new SdkExportTomlData(
                WrittenToDisk: false,
                TargetFilePath: null,
                WriteMode: null,
                FileExistedBefore: false,
                ResolvedTools: preview.ResolvedTools,
                Toml: preview.Content);

            return await CliCommandHelpers.WriteSuccessAsync(
                context,
                previewData,
                CliJsonContext.Default.CliJsonEnvelopeSdkExportTomlData,
                HumanOutputFormatter.FormatSdkExportToml,
                commandOverride: "sdk export-toml",
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        if (!LocalPathGuard.TryNormalizeLocalPath(parsed.Directory, out var normalizedDir) ||
            !LocalPathGuard.IsSafeLocalDirectoryTarget(normalizedDir))
        {
            return await CliCommandHelpers.WriteFailureAsync(
                context,
                new WinRackFailure(WinRackErrorCode.ValidationFailed, "Target project directory must be an existing safe local drive path."),
                "sdk export-toml").ConfigureAwait(false);
        }

        VfoxTomlWriteMode writeMode;
        if (parsed.Overwrite)
        {
            writeMode = VfoxTomlWriteMode.FullOverwrite;
        }
        else if (parsed.Merge)
        {
            writeMode = VfoxTomlWriteMode.IncrementalMerge;
        }
        else
        {
            writeMode = VfoxTomlWriteMode.CreateNewOnly;
        }

        var writeResult = await _tomlGenerator.GenerateAsync(normalizedDir, selections, writeMode, cancellationToken).ConfigureAwait(false);
        if (!writeResult.TryGetSuccess(out var generated))
        {
            writeResult.TryGetFailure(out var generateFailure);
            return await CliCommandHelpers.WriteFailureAsync(context, generateFailure, "sdk export-toml").ConfigureAwait(false);
        }

        var writeData = new SdkExportTomlData(
            WrittenToDisk: true,
            TargetFilePath: generated.TargetFilePath,
            WriteMode: generated.WriteMode.ToString(),
            FileExistedBefore: generated.FileExistedBefore,
            ResolvedTools: generated.ResolvedTools,
            Toml: generated.Content);

        return await CliCommandHelpers.WriteSuccessAsync(
            context,
            writeData,
            CliJsonContext.Default.CliJsonEnvelopeSdkExportTomlData,
            HumanOutputFormatter.FormatSdkExportToml,
            commandOverride: "sdk export-toml",
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> RejectLinkAsync(CliCommandContext context)
    {
        HeadlessPolicyGuard.RejectL3Operation(HeadlessL3Operation.ExternalSdkLink).TryGetFailure(out var failure);
        return await CliCommandHelpers.WriteFailureAsync(context, failure, "sdk link").ConfigureAwait(false);
    }

    private static string ExtractConciseOutcome(VfoxCommandResult result, string fallbackSummary)
        => CliCommandHelpers.ExtractConciseProcessSummary(
            result.StandardOutput,
            result.StandardError,
            fallbackSummary);

    private static bool TryParseExportTomlArgs(string[] args, out ParsedExportTomlArgs parsed)
    {
        parsed = default;
        var specs = new List<string>();
        string? directory = null;
        var merge = false;
        var overwrite = false;
        var i = 0;

        while (i < args.Length)
        {
            var token = args[i];
            if (string.Equals(token, "--merge", StringComparison.Ordinal))
            {
                merge = true;
                i++;
                continue;
            }

            if (string.Equals(token, "--overwrite", StringComparison.Ordinal))
            {
                overwrite = true;
                i++;
                continue;
            }

            if (CliCommandHelpers.TryReadFlagValue(args, ref i, "--sdk", rejectDashValue: true, out var sdkSpec))
            {
                specs.Add(sdkSpec);
                i++;
                continue;
            }

            if (CliCommandHelpers.TryReadFlagValue(args, ref i, "--dir", rejectDashValue: true, out var dirValue))
            {
                if (directory is not null)
                {
                    return false;
                }

                directory = dirValue;
                i++;
                continue;
            }

            return false;
        }

        if (merge && overwrite)
        {
            return false;
        }

        if ((merge || overwrite) && string.IsNullOrWhiteSpace(directory))
        {
            return false;
        }

        parsed = new ParsedExportTomlArgs(specs, directory, merge, overwrite);
        return true;
    }

    private readonly record struct ParsedExportTomlArgs(
        IReadOnlyList<string> RawSpecs,
        string? Directory,
        bool Merge,
        bool Overwrite);
}
