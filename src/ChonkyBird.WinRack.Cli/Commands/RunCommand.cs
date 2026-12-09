using System.Collections.Frozen;
using ChonkyBird.WinRack.Cli.Output;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Launcher.Models;
using ChonkyBird.WinRack.Core.Launcher.Registry;
using ChonkyBird.WinRack.Core.Launcher.Services;
using ChonkyBird.WinRack.Core.Orchestration.Security;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Core.Scoop.Paths;
using ChonkyBird.WinRack.Core.Scoop.Scanner;

namespace ChonkyBird.WinRack.Cli.Commands;

/// <summary>
/// Implements <c>winrack run &lt;list|add|remove|reconcile|cleanup-host&gt;</c> (<c>L0</c>/<c>L2</c>/<c>L3</c>).
/// </summary>
public sealed class RunCommand : ICliCommand
{
    private static readonly FrozenSet<string> ArbitraryTargetFlags = FrozenSet.ToFrozenSet(
        ["--target", "--path", "--file", "--dir", "--url"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> AllowedExecutableExtensions = FrozenSet.ToFrozenSet(
        [".exe", ".com", ".bat", ".cmd"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly char[] PathSegmentSeparators = ['\\', '/'];
    private static readonly char[] FlagValueSeparators = ['=', ':'];

    private readonly IWinRackPathProvider _pathProvider;
    private readonly WinRackSettingsStore _settingsStore;
    private readonly IScoopPathResolver _scoopPathResolver;
    private readonly IScoopScanner _scoopScanner;
    private readonly IShortcutCatalogService _shortcutCatalogService;
    private readonly ShortcutReconciler _reconciler;
    private readonly IUserPathRegistrar _userPathRegistrar;
    private readonly IContextMenuRegistrar _contextMenuRegistrar;

    /// <summary>
    /// Initializes a new <see cref="RunCommand"/>.
    /// </summary>
    /// <param name="pathProvider">WinRack data root path provider.</param>
    /// <param name="settingsStore">WinRack settings store.</param>
    /// <param name="scoopPathResolver">Scoop installation root resolver.</param>
    /// <param name="scoopScanner">Read-only Scoop app scanner.</param>
    /// <param name="shortcutCatalogService">Managed shortcut catalog service.</param>
    /// <param name="reconciler">Dead-link reconciler for <c>ScoopManaged</c> entries.</param>
    /// <param name="userPathRegistrar">User <c>PATH</c> registrar for <c>run/</c>.</param>
    /// <param name="contextMenuRegistrar">Classic Explorer context menu registrar.</param>
    public RunCommand(
        IWinRackPathProvider pathProvider,
        WinRackSettingsStore settingsStore,
        IScoopPathResolver scoopPathResolver,
        IScoopScanner scoopScanner,
        IShortcutCatalogService shortcutCatalogService,
        ShortcutReconciler reconciler,
        IUserPathRegistrar userPathRegistrar,
        IContextMenuRegistrar contextMenuRegistrar)
    {
        ArgumentNullException.ThrowIfNull(pathProvider);
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(scoopPathResolver);
        ArgumentNullException.ThrowIfNull(scoopScanner);
        ArgumentNullException.ThrowIfNull(shortcutCatalogService);
        ArgumentNullException.ThrowIfNull(reconciler);
        ArgumentNullException.ThrowIfNull(userPathRegistrar);
        ArgumentNullException.ThrowIfNull(contextMenuRegistrar);

        _pathProvider = pathProvider;
        _settingsStore = settingsStore;
        _scoopPathResolver = scoopPathResolver;
        _scoopScanner = scoopScanner;
        _shortcutCatalogService = shortcutCatalogService;
        _reconciler = reconciler;
        _userPathRegistrar = userPathRegistrar;
        _contextMenuRegistrar = contextMenuRegistrar;
    }

    /// <inheritdoc />
    public string Name => "run";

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
            "add" => await ExecuteAddAsync(context, subArgs, cancellationToken).ConfigureAwait(false),
            "remove" => await ExecuteRemoveAsync(context, subArgs, cancellationToken).ConfigureAwait(false),
            "reconcile" => await ExecuteReconcileAsync(context, subArgs, cancellationToken).ConfigureAwait(false),
            "cleanup-host" => await ExecuteCleanupHostAsync(context, subArgs, cancellationToken).ConfigureAwait(false),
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
            return await CliCommandHelpers.WriteInvalidArgumentsAsync(context, commandOverride: "run list").ConfigureAwait(false);
        }

        var healthResult = await _shortcutCatalogService.InspectHealthAsync(cancellationToken).ConfigureAwait(false);
        if (!healthResult.TryGetSuccess(out var diagnostics))
        {
            healthResult.TryGetFailure(out var failure);
            return await CliCommandHelpers.WriteFailureAsync(context, failure, "run list").ConfigureAwait(false);
        }

        var items = diagnostics
            .Select(static d => MapShortcutItem(d.Entry, d.Status.ToString(), d.Detail))
            .ToArray();

        return await CliCommandHelpers.WriteSuccessAsync(
            context,
            new RunListData(items),
            CliJsonContext.Default.CliJsonEnvelopeRunListData,
            HumanOutputFormatter.FormatRunList,
            commandOverride: "run list",
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> ExecuteAddAsync(
        CliCommandContext context,
        string[] args,
        CancellationToken cancellationToken)
    {
        if (args.Length == 0)
        {
            return await CliCommandHelpers.WriteInvalidArgumentsAsync(context, commandOverride: "run add").ConfigureAwait(false);
        }

        var parseOutcome = ParseAddArgs(args);
        if (parseOutcome.IsArbitraryL3)
        {
            HeadlessPolicyGuard.RejectL3Operation(HeadlessL3Operation.ArbitraryLocalShortcutAdd).TryGetFailure(out var l3Failure);
            return await CliCommandHelpers.WriteFailureAsync(context, l3Failure, "run add").ConfigureAwait(false);
        }

        if (!parseOutcome.IsValid)
        {
            return await CliCommandHelpers.WriteInvalidArgumentsAsync(context, commandOverride: "run add").ConfigureAwait(false);
        }

        var settingsResult = await _settingsStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (!settingsResult.TryGetSuccess(out var loadedSettings))
        {
            settingsResult.TryGetFailure(out var settingsFailure);
            return await CliCommandHelpers.WriteFailureAsync(context, settingsFailure, "run add").ConfigureAwait(false);
        }

        var rootResult = _scoopPathResolver.Resolve(loadedSettings.Settings);
        if (!rootResult.TryGetSuccess(out var roots))
        {
            rootResult.TryGetFailure(out var rootFailure);
            return await CliCommandHelpers.WriteFailureAsync(context, rootFailure, "run add").ConfigureAwait(false);
        }

        var installedApps = _scoopScanner.ScanInstalledApps(roots);
        var app = installedApps
            .Where(a => string.Equals(a.Name, parseOutcome.ScoopApp, StringComparison.OrdinalIgnoreCase))
            .OrderBy(static a => a.Scope)
            .FirstOrDefault();

        if (app is null || app.IsBroken || string.IsNullOrWhiteSpace(app.CurrentDirectory) ||
            !LocalPathGuard.TryNormalizeLocalPath(app.CurrentDirectory, out var safeCurrentDir) ||
            !Directory.Exists(safeCurrentDir))
        {
            return await CliCommandHelpers.WriteFailureAsync(
                context,
                new WinRackFailure(
                    WinRackErrorCode.ValidationFailed,
                    $"Installed Scoop application '{parseOutcome.ScoopApp}' was not found or lacks a valid 'current' directory."),
                "run add").ConfigureAwait(false);
        }

        string targetExePath;
        if (!string.IsNullOrWhiteSpace(parseOutcome.RelativeExe))
        {
            if (!TryResolveContainedRelativeExecutable(safeCurrentDir, parseOutcome.RelativeExe, out targetExePath))
            {
                return await CliCommandHelpers.WriteFailureAsync(
                    context,
                    new WinRackFailure(
                        WinRackErrorCode.ValidationFailed,
                        $"Executable '{parseOutcome.RelativeExe}' was not found inside '{app.Name}' current directory."),
                    "run add").ConfigureAwait(false);
            }
        }
        else if (app.PrimaryExecutable.IsAmbiguous)
        {
            var candidates = string.Join(", ", app.PrimaryExecutable.CandidateRelativePaths);
            return await CliCommandHelpers.WriteFailureAsync(
                context,
                new WinRackFailure(
                    WinRackErrorCode.AmbiguousExecutableCandidate,
                    $"Multiple executables detected for '{app.Name}': {candidates}. Pass --exe <relPath> explicitly."),
                "run add").ConfigureAwait(false);
        }
        else if (string.IsNullOrWhiteSpace(app.PrimaryExecutable.PrimaryExecutablePath) ||
                 !File.Exists(app.PrimaryExecutable.PrimaryExecutablePath))
        {
            return await CliCommandHelpers.WriteFailureAsync(
                context,
                new WinRackFailure(
                    WinRackErrorCode.ValidationFailed,
                    $"No launchable executable was resolved for Scoop application '{app.Name}'."),
                "run add").ConfigureAwait(false);
        }
        else
        {
            targetExePath = app.PrimaryExecutable.PrimaryExecutablePath;
        }

        var mappedScope = app.Scope == ScoopScope.Global
            ? ShortcutScoopScope.Global
            : ShortcutScoopScope.User;

        var addResult = await _shortcutCatalogService.AddAsync(
            new ShortcutUpsertRequest(
                Alias: parseOutcome.Alias,
                Kind: ShortcutTargetKind.Executable,
                TargetPath: targetExePath,
                Owner: ShortcutOwner.ScoopManaged,
                ScoopScope: mappedScope,
                ScoopAppName: app.Name,
                WorkingDirectory: safeCurrentDir),
            cancellationToken).ConfigureAwait(false);
        if (!addResult.TryGetSuccess(out var entry))
        {
            addResult.TryGetFailure(out var addFailure);
            return await CliCommandHelpers.WriteFailureAsync(context, addFailure, "run add").ConfigureAwait(false);
        }

        var data = new RunAddData(MapShortcutItem(entry, ShortcutHealthStatus.Healthy.ToString(), null));
        return await CliCommandHelpers.WriteSuccessAsync(
            context,
            data,
            CliJsonContext.Default.CliJsonEnvelopeRunAddData,
            HumanOutputFormatter.FormatRunAdd,
            commandOverride: "run add",
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> ExecuteRemoveAsync(
        CliCommandContext context,
        string[] args,
        CancellationToken cancellationToken)
    {
        if (args.Length != 1 || string.IsNullOrWhiteSpace(args[0]) || args[0].StartsWith('-'))
        {
            return await CliCommandHelpers.WriteInvalidArgumentsAsync(context, commandOverride: "run remove").ConfigureAwait(false);
        }

        var aliasId = args[0].Trim();
        var removeResult = await _shortcutCatalogService.RemoveAsync(
            aliasId,
            requireScoopManaged: true,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!removeResult.TryGetSuccess(out var removed))
        {
            removeResult.TryGetFailure(out var removeFailure);
            return await CliCommandHelpers.WriteFailureAsync(context, removeFailure, "run remove").ConfigureAwait(false);
        }

        var data = new RunRemoveData(MapShortcutItem(removed, "Removed", null));
        return await CliCommandHelpers.WriteSuccessAsync(
            context,
            data,
            CliJsonContext.Default.CliJsonEnvelopeRunRemoveData,
            HumanOutputFormatter.FormatRunRemove,
            commandOverride: "run remove",
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> ExecuteReconcileAsync(
        CliCommandContext context,
        string[] args,
        CancellationToken cancellationToken)
    {
        if (args.Length > 0)
        {
            return await CliCommandHelpers.WriteInvalidArgumentsAsync(context, commandOverride: "run reconcile").ConfigureAwait(false);
        }

        var reconcileResult = await _reconciler.ReconcileAsync(cancellationToken).ConfigureAwait(false);
        if (!reconcileResult.TryGetSuccess(out var outcome))
        {
            reconcileResult.TryGetFailure(out var failure);
            return await CliCommandHelpers.WriteFailureAsync(context, failure, "run reconcile").ConfigureAwait(false);
        }

        var data = new RunReconcileData(
            RemovedCount: outcome.RemovedScoopManagedEntries.Count,
            RemovedAliases: outcome.RemovedScoopManagedEntries.Select(static e => e.Alias).ToArray(),
            PreservedBrokenUserCount: outcome.PreservedBrokenUserEntries.Count,
            HealthyCount: outcome.HealthyCount,
            PreservedManagedDiscrepancyCount: outcome.PreservedManagedDiscrepancies?.Count ?? 0);

        return await CliCommandHelpers.WriteSuccessAsync(
            context,
            data,
            CliJsonContext.Default.CliJsonEnvelopeRunReconcileData,
            HumanOutputFormatter.FormatRunReconcile,
            commandOverride: "run reconcile",
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> ExecuteCleanupHostAsync(
        CliCommandContext context,
        string[] args,
        CancellationToken cancellationToken)
    {
        if (args.Length > 0)
        {
            return await CliCommandHelpers.WriteInvalidArgumentsAsync(context, commandOverride: "run cleanup-host").ConfigureAwait(false);
        }

        var pathResult = await _userPathRegistrar.RemoveRunDirectoryAsync(cancellationToken).ConfigureAwait(false);
        if (!pathResult.TryGetSuccess(out var pathOutcome))
        {
            pathResult.TryGetFailure(out var pathFailure);
            return await CliCommandHelpers.WriteFailureAsync(context, pathFailure, "run cleanup-host").ConfigureAwait(false);
        }

        var menuResult = await _contextMenuRegistrar.UnregisterAsync(cancellationToken).ConfigureAwait(false);
        if (!menuResult.TryGetSuccess(out var menuOutcome))
        {
            menuResult.TryGetFailure(out var menuFailure);
            return await CliCommandHelpers.WriteFailureAsync(context, menuFailure, "run cleanup-host").ConfigureAwait(false);
        }

        if (File.Exists(_pathProvider.SettingsFilePath))
        {
            var probe = EnvCheckCommand.InspectSettingsReadOnly(_pathProvider.SettingsFilePath);
            if (probe.Status == "loaded" && probe.Settings.EnableClassicContextMenu)
            {
                var settingsResult = await _settingsStore.SetClassicContextMenuEnabledAsync(false, cancellationToken)
                    .ConfigureAwait(false);
                if (settingsResult.TryGetFailure(out var settingsFailure))
                {
                    return await CliCommandHelpers.WriteFailureAsync(context, settingsFailure, "run cleanup-host").ConfigureAwait(false);
                }
            }
        }

        var data = new RunCleanupHostData(
            RunPathRemoved: pathOutcome.Changed,
            RunDirectory: pathOutcome.RunDirectory,
            PathBroadcastSucceeded: pathOutcome.BroadcastSucceeded,
            ContextMenuRemoved: menuOutcome.Changed,
            PathSnapshotId: pathOutcome.SnapshotId,
            ContextMenuSnapshotId: menuOutcome.SnapshotId);

        return await CliCommandHelpers.WriteSuccessAsync(
            context,
            data,
            CliJsonContext.Default.CliJsonEnvelopeRunCleanupHostData,
            d => HumanOutputFormatter.FormatRunCleanupHost(d, context.Culture),
            commandOverride: "run cleanup-host",
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static RunShortcutItem MapShortcutItem(ShortcutEntry entry, string healthStatus, string? detail)
        => new(
            AliasId: entry.AliasId,
            Alias: entry.Alias,
            Owner: entry.Owner.ToString(),
            ScoopScope: entry.ScoopScope?.ToString(),
            ScoopAppName: entry.ScoopAppName,
            Kind: entry.Kind.ToString(),
            TargetPath: SensitiveDataRedactor.Redact(entry.TargetPath),
            HealthStatus: healthStatus,
            Detail: string.IsNullOrWhiteSpace(detail) ? null : SensitiveDataRedactor.Redact(detail));

    private static bool TryResolveContainedRelativeExecutable(
        string safeCurrentDir,
        string relativeExecutablePath,
        out string resolvedPath)
    {
        resolvedPath = string.Empty;
        var trimmed = relativeExecutablePath.Trim();
        if (string.IsNullOrWhiteSpace(trimmed) || Path.IsPathRooted(trimmed))
        {
            return false;
        }

        // Reject empty, ".", "..", or colon-containing segments while permitting filenames like "app..v2.exe".
        var segments = trimmed.Split(PathSegmentSeparators);
        if (segments.Length == 0 || segments.Any(IsInvalidRelativeSegment))
        {
            return false;
        }

        var extension = Path.GetExtension(segments[^1]);
        if (string.IsNullOrEmpty(extension) || !AllowedExecutableExtensions.Contains(extension))
        {
            return false;
        }

        // Dereference Scoop's legitimate "current" junction first so child link containment is checked against the physical app version root.
        if (!LocalPathGuard.IsSafeLocalDirectoryTarget(safeCurrentDir) ||
            !TryResolveContainedReparseNode(safeCurrentDir, isDirectory: true, null, null, out var physicalRoot))
        {
            return false;
        }

        var trimmedPhysicalRoot = physicalRoot.TrimEnd(Path.DirectorySeparatorChar);
        var physicalBasePrefix = trimmedPhysicalRoot + Path.DirectorySeparatorChar;
        var current = trimmedPhysicalRoot;

        for (var i = 0; i < segments.Length; i++)
        {
            var nextPath = Path.Combine(current, segments[i]);
            var isLast = i == segments.Length - 1;

            if (!LocalPathGuard.TryNormalizeLocalPath(nextPath, out var normalizedNext) ||
                !normalizedNext.StartsWith(physicalBasePrefix, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (isLast)
            {
                if (!TryResolveContainedReparseNode(normalizedNext, isDirectory: false, physicalBasePrefix, trimmedPhysicalRoot, out var resolvedFile))
                {
                    return false;
                }

                var resolvedExtension = Path.GetExtension(resolvedFile);
                if (string.IsNullOrEmpty(resolvedExtension) || !AllowedExecutableExtensions.Contains(resolvedExtension))
                {
                    return false;
                }

                var canonicalBase = safeCurrentDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var canonicalCandidate = Path.Combine([canonicalBase, .. segments]);
                if (!LocalPathGuard.TryNormalizeLocalPath(canonicalCandidate, out var normalizedCanonical))
                {
                    return false;
                }

                resolvedPath = normalizedCanonical;
                return true;
            }

            if (!TryResolveContainedReparseNode(normalizedNext, isDirectory: true, physicalBasePrefix, trimmedPhysicalRoot, out current))
            {
                return false;
            }
        }

        return false;
    }

    private static bool TryResolveContainedReparseNode(
        string path,
        bool isDirectory,
        string? requiredBasePrefix,
        string? requiredBaseExact,
        out string physicalPath)
    {
        physicalPath = string.Empty;
        if (!LocalPathGuard.TryNormalizeLocalPath(path, out var current))
        {
            return false;
        }

        const int maxHops = 16;
        for (var hop = 0; hop < maxHops; hop++)
        {
            FileSystemInfo info;
            bool exists;
            FileAttributes attributes;
            try
            {
                info = isDirectory ? new DirectoryInfo(current) : new FileInfo(current);
                exists = info.Exists;
                attributes = info.Attributes;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return false;
            }

            if (!exists)
            {
                return false;
            }

            var actualIsDirectory = (attributes & FileAttributes.Directory) != 0;
            if (actualIsDirectory != isDirectory)
            {
                return false;
            }

            if ((attributes & FileAttributes.ReparsePoint) == 0)
            {
                if (requiredBasePrefix is not null &&
                    !IsContainedInBase(current, isDirectory, requiredBasePrefix, requiredBaseExact))
                {
                    return false;
                }

                physicalPath = current;
                return true;
            }

            FileSystemInfo? nextTarget;
            try
            {
                nextTarget = info.ResolveLinkTarget(returnFinalTarget: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or PlatformNotSupportedException)
            {
                return false;
            }

            if (nextTarget is null || !LocalPathGuard.TryNormalizeLocalPath(nextTarget.FullName, out var nextPath))
            {
                return false;
            }

            if (requiredBasePrefix is not null &&
                !IsContainedInBase(nextPath, isDirectory, requiredBasePrefix, requiredBaseExact))
            {
                return false;
            }

            current = nextPath;
        }

        return false;
    }

    private static bool IsInvalidRelativeSegment(string segment)
        => string.IsNullOrEmpty(segment) ||
           string.Equals(segment, ".", StringComparison.Ordinal) ||
           string.Equals(segment, "..", StringComparison.Ordinal) ||
           segment.Contains(':', StringComparison.Ordinal);

    private static bool IsContainedInBase(
        string candidatePath,
        bool isDirectory,
        string basePrefix,
        string? baseExact)
        => candidatePath.StartsWith(basePrefix, StringComparison.OrdinalIgnoreCase) ||
           (isDirectory &&
            !string.IsNullOrEmpty(baseExact) &&
            string.Equals(candidatePath, baseExact, StringComparison.OrdinalIgnoreCase));

    private static ParsedRunAddArgs ParseAddArgs(string[] args)
    {
        string? scoopApp = null;
        string? alias = null;
        string? relativeExe = null;
        var i = 0;

        while (i < args.Length)
        {
            var token = args[i];
            var sepIdx = token.IndexOfAny(FlagValueSeparators);
            var flagBase = sepIdx > 0 ? token[..sepIdx] : token;
            if (ArbitraryTargetFlags.Contains(flagBase))
            {
                return new ParsedRunAddArgs(false, true, string.Empty, string.Empty, null);
            }

            if (CliCommandHelpers.TryReadFlagValue(args, ref i, "--scoop", rejectDashValue: true, out var scoopVal))
            {
                if (scoopApp is not null)
                {
                    return default;
                }

                scoopApp = scoopVal;
                i++;
                continue;
            }

            if (CliCommandHelpers.TryReadFlagValue(args, ref i, "--alias", rejectDashValue: true, out var aliasVal))
            {
                if (alias is not null)
                {
                    return default;
                }

                alias = aliasVal;
                i++;
                continue;
            }

            if (CliCommandHelpers.TryReadFlagValue(args, ref i, "--exe", rejectDashValue: true, out var exeVal))
            {
                if (relativeExe is not null)
                {
                    return default;
                }

                relativeExe = exeVal;
                i++;
                continue;
            }

            if (!token.StartsWith('-'))
            {
                return new ParsedRunAddArgs(false, true, string.Empty, string.Empty, null);
            }

            return default;
        }

        if (string.IsNullOrWhiteSpace(scoopApp) || string.IsNullOrWhiteSpace(alias))
        {
            return default;
        }

        return new ParsedRunAddArgs(true, false, scoopApp.Trim(), alias.Trim(), relativeExe?.Trim());
    }

    private readonly record struct ParsedRunAddArgs(
        bool IsValid,
        bool IsArbitraryL3,
        string ScoopApp,
        string Alias,
        string? RelativeExe);
}
