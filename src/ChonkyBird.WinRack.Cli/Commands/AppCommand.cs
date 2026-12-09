using System.Collections.Frozen;
using ChonkyBird.WinRack.Cli.Output;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Launcher.Models;
using ChonkyBird.WinRack.Core.Launcher.Services;
using ChonkyBird.WinRack.Core.Orchestration.Security;
using ChonkyBird.WinRack.Core.Scoop.Execution;
using ChonkyBird.WinRack.Core.Scoop.Paths;

namespace ChonkyBird.WinRack.Cli.Commands;

/// <summary>
/// Implements guarded <c>winrack app install|update|uninstall</c> (<c>L2</c>) commands and rejects
/// third-party bucket or privileged flag mutations (<c>L3</c>).
/// </summary>
public sealed class AppCommand : ICliCommand
{
    private static readonly FrozenSet<string> PolicyCheckedFlags = FrozenSet.ToFrozenSet(
        ["-g", "--global", "-p", "--purge", "-s", "--skip-hash-check"],
        StringComparer.OrdinalIgnoreCase);

    private readonly IScoopPathResolver _scoopPathResolver;
    private readonly IScoopCommandExecutor _scoopExecutor;
    private readonly IShortcutCatalogService _shortcutCatalogService;
    private readonly HeadlessPolicyGuard _policyGuard;
    private readonly WinRackSettingsStore _settingsStore;

    /// <summary>
    /// Initializes a new <see cref="AppCommand"/>.
    /// </summary>
    /// <param name="scoopPathResolver">Scoop installation root resolver.</param>
    /// <param name="scoopExecutor">Supervised Scoop CLI command executor.</param>
    /// <param name="shortcutCatalogService">Managed launcher shortcut service used to clean up uninstalled app aliases.</param>
    /// <param name="policyGuard">Headless security policy guard.</param>
    /// <param name="settingsStore">WinRack persisted settings store.</param>
    public AppCommand(
        IScoopPathResolver scoopPathResolver,
        IScoopCommandExecutor scoopExecutor,
        IShortcutCatalogService shortcutCatalogService,
        HeadlessPolicyGuard policyGuard,
        WinRackSettingsStore settingsStore)
    {
        ArgumentNullException.ThrowIfNull(scoopPathResolver);
        ArgumentNullException.ThrowIfNull(scoopExecutor);
        ArgumentNullException.ThrowIfNull(shortcutCatalogService);
        ArgumentNullException.ThrowIfNull(policyGuard);
        ArgumentNullException.ThrowIfNull(settingsStore);

        _scoopPathResolver = scoopPathResolver;
        _scoopExecutor = scoopExecutor;
        _shortcutCatalogService = shortcutCatalogService;
        _policyGuard = policyGuard;
        _settingsStore = settingsStore;
    }

    /// <inheritdoc />
    public string Name => "app";

    /// <inheritdoc />
    public async Task<int> ExecuteAsync(CliCommandContext context, CancellationToken cancellationToken)
    {
        if (!CliCommandHelpers.TryExtractSubcommand(context, cancellationToken, out var subcommand, out var subArgs))
        {
            return await CliCommandHelpers.WriteInvalidArgumentsAsync(context).ConfigureAwait(false);
        }

        return subcommand switch
        {
            "bucket" => await RejectBucketMutationAsync(context).ConfigureAwait(false),
            "install" => await ExecuteInstallAsync(context, subArgs, cancellationToken).ConfigureAwait(false),
            "update" => await ExecuteUpdateAsync(context, subArgs, cancellationToken).ConfigureAwait(false),
            "uninstall" => await ExecuteUninstallAsync(context, subArgs, cancellationToken).ConfigureAwait(false),
            _ => await CliCommandHelpers.WriteInvalidArgumentsAsync(context).ConfigureAwait(false),
        };
    }

    private static async Task<int> RejectBucketMutationAsync(CliCommandContext context)
    {
        HeadlessPolicyGuard.RejectL3Operation(HeadlessL3Operation.ThirdPartyBucket).TryGetFailure(out var failure);
        return await CliCommandHelpers.WriteFailureAsync(context, failure, "app bucket").ConfigureAwait(false);
    }

    private async Task<int> ExecuteInstallAsync(
        CliCommandContext context,
        string[] args,
        CancellationToken cancellationToken)
    {
        if (!TryPartitionArguments(args, allowBulkFlags: false, out var positionals, out var flags))
        {
            return await CliCommandHelpers.WriteInvalidArgumentsAsync(context, commandOverride: "app install").ConfigureAwait(false);
        }

        var env = await CliCommandHelpers.TryLoadSettingsAndScoopRootsAsync(
            _settingsStore,
            _scoopPathResolver,
            context,
            "app install",
            cancellationToken).ConfigureAwait(false);
        if (!env.Ok)
        {
            return env.FailureExitCode;
        }

        var loadedSettings = env.Settings!;
        var roots = env.Roots!;

        if (positionals.Count != 1)
        {
            // Check L3 forbidden flags first when present even if target is omitted.
            if (flags.Count > 0)
            {
                var preFlagCheck = HeadlessPolicyGuard.EvaluateAppInstall("dummy", flags, roots);
                if (preFlagCheck.TryGetFailure(out var preFlagFailure) &&
                    preFlagFailure.Code == WinRackErrorCode.RequiresInteractiveGui)
                {
                    return await CliCommandHelpers.WriteFailureAsync(context, preFlagFailure, "app install").ConfigureAwait(false);
                }
            }

            return await CliCommandHelpers.WriteInvalidArgumentsAsync(context, commandOverride: "app install").ConfigureAwait(false);
        }

        var decisionResult = HeadlessPolicyGuard.EvaluateAppInstall(positionals[0], flags, roots);
        if (!decisionResult.TryGetSuccess(out var decision))
        {
            decisionResult.TryGetFailure(out var policyFailure);
            return await CliCommandHelpers.WriteFailureAsync(context, policyFailure, "app install").ConfigureAwait(false);
        }

        var write = await ExecuteScoopWriteAndSummarizeAsync(
            context,
            ScoopCommandBuilder.BuildInstallArgs(decision.CanonicalPackageSpec),
            loadedSettings,
            "app install",
            $"Installed '{decision.CanonicalPackageSpec}'.",
            cancellationToken).ConfigureAwait(false);
        if (!write.Ok)
        {
            return write.FailureExitCode;
        }

        var data = new AppOperationData(
            Action: "install",
            Package: decision.CanonicalPackageSpec,
            VerifiedBucket: decision.VerifiedBucketName,
            ExitCode: write.ExecResult!.ExitCode,
            OutputTruncated: write.ExecResult.OutputTruncated,
            RemovedShortcuts: [],
            Summary: write.Summary);

        return await CliCommandHelpers.WriteSuccessAsync(
            context,
            data,
            CliJsonContext.Default.CliJsonEnvelopeAppOperationData,
            HumanOutputFormatter.FormatAppOperation,
            commandOverride: "app install",
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> ExecuteUpdateAsync(
        CliCommandContext context,
        string[] args,
        CancellationToken cancellationToken)
    {
        if (!TryPartitionArguments(args, allowBulkFlags: true, out var positionals, out var flags))
        {
            return await CliCommandHelpers.WriteInvalidArgumentsAsync(context, commandOverride: "app update").ConfigureAwait(false);
        }

        var env = await CliCommandHelpers.TryLoadSettingsAndScoopRootsAsync(
            _settingsStore,
            _scoopPathResolver,
            context,
            "app update",
            cancellationToken).ConfigureAwait(false);
        if (!env.Ok)
        {
            return env.FailureExitCode;
        }

        var loadedSettings = env.Settings!;
        var roots = env.Roots!;

        var hasBulkFlag = flags.Any(static f =>
            string.Equals(f, "-a", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(f, "--all", StringComparison.OrdinalIgnoreCase));

        if (positionals.Count > 1 || (positionals.Count == 0 && !hasBulkFlag))
        {
            if (flags.Count > 0)
            {
                var preFlagCheck = _policyGuard.EvaluateAppUpdate("dummy", flags, roots);
                if (preFlagCheck.TryGetFailure(out var preFlagFailure) &&
                    preFlagFailure.Code == WinRackErrorCode.RequiresInteractiveGui)
                {
                    return await CliCommandHelpers.WriteFailureAsync(context, preFlagFailure, "app update").ConfigureAwait(false);
                }
            }

            return await CliCommandHelpers.WriteInvalidArgumentsAsync(context, commandOverride: "app update").ConfigureAwait(false);
        }

        var targetSpec = positionals.Count == 1 ? positionals[0] : null;
        var guardResult = _policyGuard.EvaluateAppUpdate(targetSpec, flags, roots);
        if (guardResult.TryGetFailure(out var guardFailure))
        {
            return await CliCommandHelpers.WriteFailureAsync(context, guardFailure, "app update").ConfigureAwait(false);
        }

        var updateAll = hasBulkFlag || string.Equals(targetSpec?.Trim(), "*", StringComparison.Ordinal);
        var packageLabel = updateAll ? "*" : targetSpec!.Trim();
        var write = await ExecuteScoopWriteAndSummarizeAsync(
            context,
            ScoopCommandBuilder.BuildUpdateArgs(updateAll ? null : targetSpec, global: false, updateAll: updateAll),
            loadedSettings,
            "app update",
            $"Updated '{packageLabel}'.",
            cancellationToken).ConfigureAwait(false);
        if (!write.Ok)
        {
            return write.FailureExitCode;
        }

        var data = new AppOperationData(
            Action: "update",
            Package: packageLabel,
            VerifiedBucket: null,
            ExitCode: write.ExecResult!.ExitCode,
            OutputTruncated: write.ExecResult.OutputTruncated,
            RemovedShortcuts: [],
            Summary: write.Summary);

        return await CliCommandHelpers.WriteSuccessAsync(
            context,
            data,
            CliJsonContext.Default.CliJsonEnvelopeAppOperationData,
            HumanOutputFormatter.FormatAppOperation,
            commandOverride: "app update",
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> ExecuteUninstallAsync(
        CliCommandContext context,
        string[] args,
        CancellationToken cancellationToken)
    {
        if (!TryPartitionArguments(args, allowBulkFlags: false, out var positionals, out var flags))
        {
            return await CliCommandHelpers.WriteInvalidArgumentsAsync(context, commandOverride: "app uninstall").ConfigureAwait(false);
        }

        var settingsResult = await _settingsStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (!settingsResult.TryGetSuccess(out var loadedSettings))
        {
            settingsResult.TryGetFailure(out var settingsFailure);
            return await CliCommandHelpers.WriteFailureAsync(context, settingsFailure, "app uninstall").ConfigureAwait(false);
        }

        if (positionals.Count != 1)
        {
            if (flags.Count > 0)
            {
                var preFlagCheck = HeadlessPolicyGuard.EvaluateAppUninstall("dummy", flags);
                if (preFlagCheck.TryGetFailure(out var preFlagFailure) &&
                    preFlagFailure.Code == WinRackErrorCode.RequiresInteractiveGui)
                {
                    return await CliCommandHelpers.WriteFailureAsync(context, preFlagFailure, "app uninstall").ConfigureAwait(false);
                }
            }

            return await CliCommandHelpers.WriteInvalidArgumentsAsync(context, commandOverride: "app uninstall").ConfigureAwait(false);
        }

        var packageName = positionals[0].Trim();
        var guardResult = HeadlessPolicyGuard.EvaluateAppUninstall(packageName, flags);
        if (guardResult.TryGetFailure(out var guardFailure))
        {
            return await CliCommandHelpers.WriteFailureAsync(context, guardFailure, "app uninstall").ConfigureAwait(false);
        }

        var write = await ExecuteScoopWriteAndSummarizeAsync(
            context,
            ScoopCommandBuilder.BuildUninstallArgs(packageName),
            loadedSettings.Settings,
            "app uninstall",
            $"Uninstalled '{packageName}'.",
            cancellationToken).ConfigureAwait(false);
        if (!write.Ok)
        {
            return write.FailureExitCode;
        }

        // Scoop lock has now been released by ScoopCommandExecutor; clean up associated user-scoped ScoopManaged shortcuts.
        var cleanupResult = await _shortcutCatalogService.RemoveByScoopAppAsync(
            packageName,
            scoopScope: ShortcutScoopScope.User,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!cleanupResult.TryGetSuccess(out var removedEntries))
        {
            cleanupResult.TryGetFailure(out var cleanupFailure);
            return await CliCommandHelpers.WriteFailureAsync(context, cleanupFailure, "app uninstall").ConfigureAwait(false);
        }

        var data = new AppOperationData(
            Action: "uninstall",
            Package: packageName,
            VerifiedBucket: null,
            ExitCode: write.ExecResult!.ExitCode,
            OutputTruncated: write.ExecResult.OutputTruncated,
            RemovedShortcuts: removedEntries.Select(static e => e.Alias).ToArray(),
            Summary: write.Summary);

        return await CliCommandHelpers.WriteSuccessAsync(
            context,
            data,
            CliJsonContext.Default.CliJsonEnvelopeAppOperationData,
            HumanOutputFormatter.FormatAppOperation,
            commandOverride: "app uninstall",
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task<(bool Ok, ScoopCommandExecutionResult? ExecResult, string Summary, int FailureExitCode)> ExecuteScoopWriteAndSummarizeAsync(
        CliCommandContext context,
        WinRackResult<IReadOnlyList<string>> buildResult,
        WinRackSettings settings,
        string commandOverride,
        string fallbackSummary,
        CancellationToken cancellationToken)
    {
        if (!buildResult.TryGetSuccess(out var scoopArgs))
        {
            buildResult.TryGetFailure(out var buildFailure);
            var code = await CliCommandHelpers.WriteFailureAsync(context, buildFailure, commandOverride).ConfigureAwait(false);
            return (false, null, string.Empty, code);
        }

        var execOutcome = await RunScoopCommandAsync(context, scoopArgs, settings, cancellationToken).ConfigureAwait(false);
        if (!execOutcome.TryGetSuccess(out var execResult))
        {
            execOutcome.TryGetFailure(out var execFailure);
            var code = await CliCommandHelpers.WriteFailureAsync(context, execFailure, commandOverride).ConfigureAwait(false);
            return (false, null, string.Empty, code);
        }

        var summary = BuildProcessSummary(execResult, fallbackSummary);
        if (execResult.ExitCode != 0)
        {
            var code = await CliCommandHelpers.WriteFailureAsync(
                context,
                new WinRackFailure(WinRackErrorCode.GeneralError, summary),
                commandOverride).ConfigureAwait(false);
            return (false, null, string.Empty, code);
        }

        return (true, execResult, summary, 0);
    }

    private ValueTask<WinRackResult<ScoopCommandExecutionResult>> RunScoopCommandAsync(
        CliCommandContext context,
        IReadOnlyList<string> scoopArgs,
        WinRackSettings settings,
        CancellationToken cancellationToken)
        => _scoopExecutor.ExecuteAsync(
            scoopArgs,
            new ScoopCommandExecutionOptions
            {
                IsWriteOperation = true,
                Settings = settings,
                OnOutputLine = CliCommandHelpers.CreateOutputLineCallback(context),
            },
            cancellationToken);

    private static bool TryPartitionArguments(
        string[] args,
        bool allowBulkFlags,
        out List<string> positionals,
        out List<string> flags)
    {
        positionals = [];
        flags = [];

        foreach (var raw in args)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return false;
            }

            var trimmed = raw.Trim();
            if (trimmed.StartsWith('-'))
            {
                var sepIdx = trimmed.IndexOfAny(['=', ':']);
                var baseFlag = sepIdx > 0 ? trimmed[..sepIdx] : trimmed;
                var isBulk = allowBulkFlags &&
                             (string.Equals(baseFlag, "-a", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(baseFlag, "--all", StringComparison.OrdinalIgnoreCase));

                if (!PolicyCheckedFlags.Contains(baseFlag) && !isBulk)
                {
                    return false;
                }

                flags.Add(trimmed);
            }
            else
            {
                positionals.Add(trimmed);
            }
        }

        return true;
    }

    private static string BuildProcessSummary(ScoopCommandExecutionResult result, string fallbackSummary)
        => CliCommandHelpers.ExtractConciseProcessSummary(
            result.StandardError,
            result.StandardOutput,
            fallbackSummary);
}
