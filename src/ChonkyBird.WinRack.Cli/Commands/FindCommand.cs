using System.Globalization;
using System.Text.Json;
using ChonkyBird.WinRack.Cli.Output;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Launcher.Models;
using ChonkyBird.WinRack.Core.Launcher.Services;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Core.Scoop.Paths;
using ChonkyBird.WinRack.Core.Scoop.Scanner;

namespace ChonkyBird.WinRack.Cli.Commands;

/// <summary>
/// Implements <c>winrack find &lt;query&gt; [--scope all|apps|installed|run] [--limit 15] [--no-cache] [--json]</c> (<c>L0</c>),
/// bounded at <c>&lt;= 2,000 tokens</c>.
/// </summary>
public sealed class FindCommand : ICliCommand
{
    private const int DefaultLimit = 15;
    private const int MaxLimit = 200;
    private static readonly int[] FieldCharLimits = [140, 60];

    private readonly IWinRackPathProvider _pathProvider;
    private readonly IScoopPathResolver _scoopPathResolver;
    private readonly IScoopScanner _scoopScanner;
    private readonly IShortcutCatalogService _shortcutCatalogService;

    /// <summary>
    /// Initializes a new <see cref="FindCommand"/>.
    /// </summary>
    /// <param name="pathProvider">WinRack data root path provider.</param>
    /// <param name="scoopPathResolver">Scoop root resolver.</param>
    /// <param name="scoopScanner">Read-only Scoop scanner and binary index store.</param>
    /// <param name="shortcutCatalogService">Managed launcher shortcut catalog service.</param>
    public FindCommand(
        IWinRackPathProvider pathProvider,
        IScoopPathResolver scoopPathResolver,
        IScoopScanner scoopScanner,
        IShortcutCatalogService shortcutCatalogService)
    {
        ArgumentNullException.ThrowIfNull(pathProvider);
        ArgumentNullException.ThrowIfNull(scoopPathResolver);
        ArgumentNullException.ThrowIfNull(scoopScanner);
        ArgumentNullException.ThrowIfNull(shortcutCatalogService);

        _pathProvider = pathProvider;
        _scoopPathResolver = scoopPathResolver;
        _scoopScanner = scoopScanner;
        _shortcutCatalogService = shortcutCatalogService;
    }

    /// <inheritdoc />
    public string Name => "find";

    /// <inheritdoc />
    public async Task<int> ExecuteAsync(CliCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (!TryParseArguments(context.Arguments, out var parsed))
        {
            return await CliCommandHelpers.WriteInvalidArgumentsAsync(context).ConfigureAwait(false);
        }

        var settingsProbe = EnvCheckCommand.InspectSettingsReadOnly(_pathProvider.SettingsFilePath);
        var scoredMatches = new List<(int Rank, int DomainOrder, FindResultItem Item)>();

        if (parsed.Scope is "all" or "installed" or "apps")
        {
            var rootsResult = _scoopPathResolver.Resolve(settingsProbe.Settings);
            if (!rootsResult.TryGetSuccess(out var roots))
            {
                if (parsed.Scope is "installed" or "apps")
                {
                    rootsResult.TryGetFailure(out var rootFailure);
                    return await CliCommandHelpers.WriteFailureAsync(context, rootFailure).ConfigureAwait(false);
                }
            }
            else
            {
                if (parsed.Scope is "all" or "installed")
                {
                    var installedApps = _scoopScanner.ScanInstalledApps(roots);
                    CollectInstalledMatches(installedApps, parsed.Query, scoredMatches);
                }

                if (parsed.Scope is "all" or "apps")
                {
                    var snapshot = await _scoopScanner.ScanCatalogAsync(
                        roots,
                        forceRefresh: parsed.NoCache,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    CollectCatalogMatches(snapshot.Entries, parsed.Query, scoredMatches);
                }
            }
        }

        if (parsed.Scope is "all" or "run")
        {
            var healthResult = await _shortcutCatalogService.InspectHealthAsync(cancellationToken).ConfigureAwait(false);
            if (healthResult.TryGetSuccess(out var shortcuts))
            {
                CollectShortcutMatches(shortcuts, parsed.Query, scoredMatches);
            }
            else if (parsed.Scope == "run")
            {
                healthResult.TryGetFailure(out var shortcutFailure);
                return await CliCommandHelpers.WriteFailureAsync(context, shortcutFailure).ConfigureAwait(false);
            }
        }

        scoredMatches.Sort(static (left, right) =>
        {
            var rankCmp = left.Rank.CompareTo(right.Rank);
            if (rankCmp != 0)
            {
                return rankCmp;
            }

            var domainCmp = left.DomainOrder.CompareTo(right.DomainOrder);
            if (domainCmp != 0)
            {
                return domainCmp;
            }

            var nameCmp = StringComparer.OrdinalIgnoreCase.Compare(left.Item.Name, right.Item.Name);
            return nameCmp != 0
                ? nameCmp
                : StringComparer.OrdinalIgnoreCase.Compare(left.Item.Bucket, right.Item.Bucket);
        });

        var totalMatches = scoredMatches.Count;
        var initialItems = scoredMatches
            .Take(parsed.Limit)
            .Select(static m => m.Item)
            .ToList();
        var initiallyTruncated = totalMatches > initialItems.Count;

        var initialData = new FindData(
            Query: parsed.Query,
            Scope: parsed.Scope,
            Limit: parsed.Limit,
            TotalMatches: totalMatches,
            Items: initialItems);

        var (fittedData, serializedJson) = FitToTokenBudget(initialData, Name, initiallyTruncated);
        var humanText = HumanOutputFormatter.FormatFind(fittedData);

        return await CliCommandHelpers.WritePreSerializedSuccessAsync(
            context,
            serializedJson,
            humanText,
            cancellationToken).ConfigureAwait(false);
    }

    internal static (FindData Data, string Json) FitToTokenBudget(
        FindData initialData,
        string commandName,
        bool initiallyTruncated)
    {
        var truncated = initiallyTruncated;
        var current = initialData;
        var json = SerializeFind(commandName, current, truncated);
        if (CliTokenBudget.EstimateTokens(json) <= CliTokenBudget.FindMaxTokens)
        {
            return (current, json);
        }

        var workingItems = initialData.Items.ToList();
        foreach (var maxFieldChars in FieldCharLimits)
        {
            for (var i = 0; i < workingItems.Count; i++)
            {
                var item = workingItems[i];
                var desc = CliTokenBudget.TruncateWithEllipsis(item.Description, maxFieldChars, out var descCut);
                var targetCut = false;
                var target = item.Target is null
                    ? null
                    : CliTokenBudget.TruncateWithEllipsis(item.Target, maxFieldChars, out targetCut);
                if (descCut || targetCut)
                {
                    truncated = true;
                    workingItems[i] = item with { Description = desc, Target = target };
                }
            }

            current = current with { Items = workingItems };
            json = SerializeFind(commandName, current, truncated);
            if (CliTokenBudget.EstimateTokens(json) <= CliTokenBudget.FindMaxTokens)
            {
                return (current, json);
            }
        }

        while (CliTokenBudget.EstimateTokens(json) > CliTokenBudget.FindMaxTokens && workingItems.Count > 0)
        {
            workingItems.RemoveAt(workingItems.Count - 1);
            truncated = true;
            current = current with { Items = workingItems };
            json = SerializeFind(commandName, current, truncated);
        }

        var workingQuery = current.Query;
        while (CliTokenBudget.EstimateTokens(json) > CliTokenBudget.FindMaxTokens && workingQuery.Length > 0)
        {
            var nextMaxChars = workingQuery.Length <= 4 ? 0 : workingQuery.Length / 2;
            workingQuery = nextMaxChars == 0
                ? string.Empty
                : CliTokenBudget.TruncateWithEllipsis(workingQuery, nextMaxChars, out _);
            truncated = true;
            current = current with { Query = workingQuery };
            json = SerializeFind(commandName, current, truncated);
        }

        return (current, json);
    }

    private static string SerializeFind(string commandName, FindData data, bool truncated)
    {
        var envelope = CliEnvelopes.Success(commandName, data, truncated);
        return JsonSerializer.Serialize(envelope, CliJsonContext.Default.CliJsonEnvelopeFindData);
    }

    private static void CollectInstalledMatches(
        IReadOnlyList<ScoopInstalledApp> installedApps,
        string query,
        List<(int Rank, int DomainOrder, FindResultItem Item)> sink)
    {
        foreach (var app in installedApps)
        {
            var rank = ScoreTextFields(query, app.Name, app.Bucket, app.Description);
            if (rank < 0)
            {
                continue;
            }

            var desc = string.IsNullOrWhiteSpace(app.Description) ? string.Empty : SensitiveDataRedactor.Redact(app.Description);
            var target = string.IsNullOrWhiteSpace(app.CurrentDirectory) ? app.AppDirectory : app.CurrentDirectory;
            sink.Add((
                rank,
                0,
                new FindResultItem(
                    Kind: "installed",
                    Name: app.Name,
                    Bucket: app.Bucket,
                    Version: app.Version,
                    Scope: app.Scope.ToString(),
                    AliasId: null,
                    Target: target,
                    Description: desc)));
        }
    }

    private static void CollectCatalogMatches(
        IReadOnlyList<ScoopCatalogEntry> entries,
        string query,
        List<(int Rank, int DomainOrder, FindResultItem Item)> sink)
    {
        foreach (var entry in entries)
        {
            var rank = ScoreTextFields(query, entry.PackageName, entry.BucketName, entry.Description, entry.Homepage);
            if (rank < 0)
            {
                continue;
            }

            sink.Add((
                rank,
                1,
                new FindResultItem(
                    Kind: "app",
                    Name: entry.PackageName,
                    Bucket: entry.BucketName,
                    Version: entry.Version,
                    Scope: null,
                    AliasId: null,
                    Target: string.IsNullOrWhiteSpace(entry.Homepage) ? null : SensitiveDataRedactor.Redact(entry.Homepage),
                    Description: SensitiveDataRedactor.Redact(entry.Description))));
        }
    }

    private static void CollectShortcutMatches(
        IReadOnlyList<ShortcutDiagnosticItem> shortcuts,
        string query,
        List<(int Rank, int DomainOrder, FindResultItem Item)> sink)
    {
        foreach (var diagnostic in shortcuts)
        {
            var entry = diagnostic.Entry;
            var rank = ScoreTextFields(query, entry.Alias, entry.AliasId, entry.ScoopAppName, entry.TargetPath);
            if (rank < 0)
            {
                continue;
            }

            sink.Add((
                rank,
                2,
                new FindResultItem(
                    Kind: "run",
                    Name: entry.Alias,
                    Bucket: null,
                    Version: null,
                    Scope: entry.Owner.ToString(),
                    AliasId: entry.AliasId,
                    Target: SensitiveDataRedactor.Redact(entry.TargetPath),
                    Description: $"owner={entry.Owner}, health={diagnostic.Status}")));
        }
    }

    private static int ScoreTextFields(string query, string primary, params string?[] secondary)
    {
        if (string.Equals(primary, query, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (primary.StartsWith(query, StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        if (primary.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return 2;
        }

        return secondary.Any(field =>
            !string.IsNullOrWhiteSpace(field) &&
            field.Contains(query, StringComparison.OrdinalIgnoreCase))
            ? 3
            : -1;
    }

    private static bool TryParseArguments(IReadOnlyList<string> args, out ParsedFindArgs parsed)
    {
        parsed = default;
        string? query = null;
        string? scope = null;
        int? limit = null;
        var noCache = false;

        var i = 0;
        while (i < args.Count)
        {
            var token = args[i];
            if (string.Equals(token, "--no-cache", StringComparison.Ordinal))
            {
                noCache = true;
                i++;
                continue;
            }

            if (CliCommandHelpers.TryReadFlagValue(args, ref i, "--scope", rejectDashValue: false, out var scopeValue))
            {
                if (scope is not null || !TryNormalizeScope(scopeValue, out var normalizedScope))
                {
                    return false;
                }

                scope = normalizedScope;
                i++;
                continue;
            }

            if (CliCommandHelpers.TryReadFlagValue(args, ref i, "--limit", rejectDashValue: false, out var limitValue))
            {
                if (limit.HasValue ||
                    !int.TryParse(limitValue, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedLimit) ||
                    parsedLimit is < 1 or > MaxLimit)
                {
                    return false;
                }

                limit = parsedLimit;
                i++;
                continue;
            }

            if (token.StartsWith('-'))
            {
                return false;
            }

            if (query is not null || string.IsNullOrWhiteSpace(token))
            {
                return false;
            }

            query = token.Trim();
            i++;
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            return false;
        }

        parsed = new ParsedFindArgs(query, scope ?? "all", limit ?? DefaultLimit, noCache);
        return true;
    }

    private static bool TryNormalizeScope(string rawScope, out string normalized)
    {
        switch (rawScope.Trim().ToLowerInvariant())
        {
            case "all":
                normalized = "all";
                return true;
            case "apps":
                normalized = "apps";
                return true;
            case "installed":
                normalized = "installed";
                return true;
            case "run":
                normalized = "run";
                return true;
            default:
                normalized = string.Empty;
                return false;
        }
    }

    private readonly record struct ParsedFindArgs(
        string Query,
        string Scope,
        int Limit,
        bool NoCache);
}
