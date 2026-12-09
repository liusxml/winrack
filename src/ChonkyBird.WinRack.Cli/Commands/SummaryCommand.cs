using System.Text.Json;
using ChonkyBird.WinRack.Cli.Output;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Scoop.Paths;
using ChonkyBird.WinRack.Core.Scoop.Scanner;
using ChonkyBird.WinRack.Core.Vfox.Abstractions;
using ChonkyBird.WinRack.Core.Vfox.Paths;

namespace ChonkyBird.WinRack.Cli.Commands;

/// <summary>
/// Implements the strictly read-only <c>winrack summary [--json]</c> (<c>L0</c>) command
/// bounded at <c>&lt;= 600 tokens</c>.
/// </summary>
public sealed class SummaryCommand : ICliCommand
{
    private static readonly int[] NoteCharLimits = [120, 60];

    private readonly IWinRackPathProvider _pathProvider;
    private readonly IScoopPathResolver _scoopPathResolver;
    private readonly IScoopScanner _scoopScanner;
    private readonly IVfoxPathResolver _vfoxPathResolver;
    private readonly IVfoxService _vfoxService;
    private readonly Core.Launcher.Services.IShortcutCatalogService _shortcutCatalogService;

    /// <summary>
    /// Initializes a new <see cref="SummaryCommand"/>.
    /// </summary>
    /// <param name="pathProvider">WinRack data root path provider.</param>
    /// <param name="scoopPathResolver">Scoop path resolver.</param>
    /// <param name="scoopScanner">Read-only Scoop workspace scanner.</param>
    /// <param name="vfoxPathResolver"><c>vfox</c> path and version resolver.</param>
    /// <param name="vfoxService"><c>vfox</c> domain service.</param>
    /// <param name="shortcutCatalogService">Managed launcher shortcut catalog service.</param>
    public SummaryCommand(
        IWinRackPathProvider pathProvider,
        IScoopPathResolver scoopPathResolver,
        IScoopScanner scoopScanner,
        IVfoxPathResolver vfoxPathResolver,
        IVfoxService vfoxService,
        Core.Launcher.Services.IShortcutCatalogService shortcutCatalogService)
    {
        ArgumentNullException.ThrowIfNull(pathProvider);
        ArgumentNullException.ThrowIfNull(scoopPathResolver);
        ArgumentNullException.ThrowIfNull(scoopScanner);
        ArgumentNullException.ThrowIfNull(vfoxPathResolver);
        ArgumentNullException.ThrowIfNull(vfoxService);
        ArgumentNullException.ThrowIfNull(shortcutCatalogService);

        _pathProvider = pathProvider;
        _scoopPathResolver = scoopPathResolver;
        _scoopScanner = scoopScanner;
        _vfoxPathResolver = vfoxPathResolver;
        _vfoxService = vfoxService;
        _shortcutCatalogService = shortcutCatalogService;
    }

    /// <inheritdoc />
    public string Name => "summary";

    /// <inheritdoc />
    public async Task<int> ExecuteAsync(CliCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (context.Arguments.Count > 0)
        {
            return await CliCommandHelpers.WriteInvalidArgumentsAsync(context).ConfigureAwait(false);
        }

        var settingsProbe = EnvCheckCommand.InspectSettingsReadOnly(_pathProvider.SettingsFilePath);
        var notes = new List<string>();
        if (settingsProbe.Status is not ("loaded" or "default"))
        {
            notes.Add($"settings.json status: {settingsProbe.Status}");
        }

        var scoopDetected = false;
        var installedAppCount = 0;
        var brokenAppCount = 0;
        var bucketCount = 0;

        var scoopRootsResult = _scoopPathResolver.Resolve(settingsProbe.Settings);
        if (scoopRootsResult.TryGetSuccess(out var roots))
        {
            scoopDetected = roots.UserRootExists;
            var installedApps = _scoopScanner.ScanInstalledApps(roots);
            var buckets = _scoopScanner.ScanBuckets(roots);
            installedAppCount = installedApps.Count;
            brokenAppCount = installedApps.Count(static a => a.IsBroken);
            bucketCount = buckets.Count;
        }
        else if (scoopRootsResult.TryGetFailure(out var scoopFailure))
        {
            notes.Add(SensitiveDataRedactor.Redact(scoopFailure.Detail ?? scoopFailure.Code.ToCodeString()));
        }

        var vfoxDetected = false;
        string? vfoxVersion = null;
        var vfoxSupported = false;
        var installedSdkCount = 0;
        var globalSdks = new List<CliGlobalSdkSummary>();

        var vfoxProbeResult = await _vfoxPathResolver.ProbeAsync(settingsProbe.Settings, cancellationToken).ConfigureAwait(false);
        if (vfoxProbeResult.TryGetSuccess(out var vfoxEnv))
        {
            vfoxDetected = !string.IsNullOrWhiteSpace(vfoxEnv.ExecutablePath);
            vfoxVersion = vfoxEnv.Version?.ToString();
            vfoxSupported = vfoxEnv.IsVersionSupported;
            if (vfoxDetected && vfoxSupported)
            {
                var sdksResult = await _vfoxService.ListInstalledSdksWithSettingsAsync(
                    settingsProbe.Settings,
                    cancellationToken).ConfigureAwait(false);
                if (sdksResult.TryGetSuccess(out var sdks))
                {
                    installedSdkCount = sdks.Count;
                    globalSdks.AddRange(sdks
                        .Where(static s => !string.IsNullOrWhiteSpace(s.ActiveGlobalVersion))
                        .Select(static s => new CliGlobalSdkSummary(s.SdkName, s.ActiveGlobalVersion!)));
                }
                else if (sdksResult.TryGetFailure(out var sdksFailure))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    notes.Add(SensitiveDataRedactor.Redact(sdksFailure.Detail ?? sdksFailure.Code.ToCodeString()));
                }
            }
        }
        else if (vfoxProbeResult.TryGetFailure(out var vfoxFailure))
        {
            cancellationToken.ThrowIfCancellationRequested();
            notes.Add(SensitiveDataRedactor.Redact(vfoxFailure.Detail ?? vfoxFailure.Code.ToCodeString()));
        }

        var shortcutCount = 0;
        var brokenShortcutCount = 0;
        var shortcutHealthResult = await _shortcutCatalogService.InspectHealthAsync(cancellationToken).ConfigureAwait(false);
        if (shortcutHealthResult.TryGetSuccess(out var diagnostics))
        {
            shortcutCount = diagnostics.Count;
            brokenShortcutCount = diagnostics.Count(static d => d.Status != Core.Launcher.Models.ShortcutHealthStatus.Healthy);
        }
        else if (shortcutHealthResult.TryGetFailure(out var shortcutFailure))
        {
            cancellationToken.ThrowIfCancellationRequested();
            notes.Add(SensitiveDataRedactor.Redact(shortcutFailure.Detail ?? shortcutFailure.Code.ToCodeString()));
        }

        var initialData = new SummaryData(
            DataRoot: _pathProvider.DataRoot,
            HomeMode: CliCommandHelpers.ResolveHomeMode(_pathProvider),
            SettingsStatus: settingsProbe.Status,
            ScoopDetected: scoopDetected,
            InstalledAppCount: installedAppCount,
            BrokenAppCount: brokenAppCount,
            BucketCount: bucketCount,
            VfoxDetected: vfoxDetected,
            VfoxVersion: vfoxVersion,
            VfoxSupported: vfoxSupported,
            InstalledSdkCount: installedSdkCount,
            GlobalSdks: globalSdks,
            ShortcutCount: shortcutCount,
            BrokenShortcutCount: brokenShortcutCount,
            Notes: notes);

        var (fittedData, serializedJson) = FitToTokenBudget(initialData, Name);
        var humanText = HumanOutputFormatter.FormatSummary(fittedData, context.Culture);

        return await CliCommandHelpers.WritePreSerializedSuccessAsync(
            context,
            serializedJson,
            humanText,
            cancellationToken).ConfigureAwait(false);
    }

    internal static (SummaryData Data, string Json) FitToTokenBudget(SummaryData initialData, string commandName)
    {
        var truncated = false;
        var workingNotes = initialData.Notes.ToList();
        var workingGlobals = initialData.GlobalSdks.ToList();
        var workingRoot = initialData.DataRoot;

        var current = initialData with
        {
            Notes = workingNotes,
            GlobalSdks = workingGlobals,
            DataRoot = workingRoot,
        };

        var json = SerializeSummary(commandName, current, truncated);
        if (CliTokenBudget.EstimateTokens(json) <= CliTokenBudget.SummaryMaxTokens)
        {
            return (current, json);
        }

        // First shrink note lengths to 120, then 60 characters cleanly.
        foreach (var maxNoteChars in NoteCharLimits)
        {
            for (var i = 0; i < workingNotes.Count; i++)
            {
                var bounded = CliTokenBudget.TruncateWithEllipsis(workingNotes[i], maxNoteChars, out var cut);
                if (cut)
                {
                    workingNotes[i] = bounded;
                    truncated = true;
                }
            }

            current = current with { Notes = workingNotes };
            json = SerializeSummary(commandName, current, truncated);
            if (CliTokenBudget.EstimateTokens(json) <= CliTokenBudget.SummaryMaxTokens)
            {
                return (current, json);
            }
        }

        while (CliTokenBudget.EstimateTokens(json) > CliTokenBudget.SummaryMaxTokens && workingNotes.Count > 0)
        {
            workingNotes.RemoveAt(workingNotes.Count - 1);
            truncated = true;
            current = current with { Notes = workingNotes };
            json = SerializeSummary(commandName, current, truncated);
        }

        while (CliTokenBudget.EstimateTokens(json) > CliTokenBudget.SummaryMaxTokens && workingGlobals.Count > 0)
        {
            workingGlobals.RemoveAt(workingGlobals.Count - 1);
            truncated = true;
            current = current with { GlobalSdks = workingGlobals };
            json = SerializeSummary(commandName, current, truncated);
        }

        while (CliTokenBudget.EstimateTokens(json) > CliTokenBudget.SummaryMaxTokens && workingRoot.Length > 0)
        {
            var nextMaxChars = workingRoot.Length <= 4 ? 0 : Math.Min(48, workingRoot.Length / 2);
            workingRoot = nextMaxChars == 0
                ? string.Empty
                : CliTokenBudget.TruncateWithEllipsis(workingRoot, nextMaxChars, out _);
            truncated = true;
            current = current with { DataRoot = workingRoot };
            json = SerializeSummary(commandName, current, truncated);
        }

        return (current, json);
    }

    private static string SerializeSummary(string commandName, SummaryData data, bool truncated)
    {
        var envelope = CliEnvelopes.Success(commandName, data, truncated);
        return JsonSerializer.Serialize(envelope, CliJsonContext.Default.CliJsonEnvelopeSummaryData);
    }
}
