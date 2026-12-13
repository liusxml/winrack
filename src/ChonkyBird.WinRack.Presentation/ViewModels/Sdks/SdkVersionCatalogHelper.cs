using System.Collections.Frozen;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Presentation.Localization;

namespace ChonkyBird.WinRack.Presentation.ViewModels.Sdks;

internal static class SdkVersionCatalogHelper
{
    public static string NormalizeVersionKey(string version)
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

    public static IEnumerable<VfoxInstalledSdk> FilterInstalledSdks(
        IEnumerable<VfoxInstalledSdk> installedSdks,
        string? rawQuery)
    {
        var query = (rawQuery ?? string.Empty).Trim();
        return string.IsNullOrEmpty(query)
            ? installedSdks
            : installedSdks.Where(s =>
                s.SdkName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                s.Versions.Any(v => v.Version.Contains(query, StringComparison.OrdinalIgnoreCase)));
    }

    public static List<SdkInstalledVersionRowItem> BuildInstalledVersionRows(
        IReadOnlyList<VfoxSdkVersionInfo> versions,
        IReadOnlyList<VfoxAliasEntry> aliases)
    {
        var aliasLookup = aliases
            .GroupBy(static a => a.ResolvedVersion, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                static g => g.Key,
                static g => string.Join(" · ", g.Select(static a => a.AliasName)),
                StringComparer.OrdinalIgnoreCase);

        return
        [
            .. versions.Select(v => new SdkInstalledVersionRowItem(
                v,
                aliasLookup.TryGetValue(v.Version, out var aliasDisplay) ? aliasDisplay : string.Empty)),
        ];
    }

    public static bool TrySyncRemoteVersionInstalledFlags(
        IReadOnlyList<VfoxRemoteVersionInfo> availableVersions,
        VfoxInstalledSdk? sdk,
        out List<VfoxRemoteVersionInfo> updated)
    {
        if (availableVersions.Count == 0)
        {
            updated = [];
            return false;
        }

        var installedVersions = (sdk?.Versions ?? [])
            .Select(static v => NormalizeVersionKey(v.Version))
            .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

        if (!availableVersions.Any(v => v.IsInstalled != installedVersions.Contains(NormalizeVersionKey(v.Version))))
        {
            updated = [];
            return false;
        }

        updated =
        [
            .. availableVersions.Select(v => v with { IsInstalled = installedVersions.Contains(NormalizeVersionKey(v.Version)) }),
        ];
        return true;
    }

    public static IEnumerable<VfoxRemoteVersionInfo> FilterAvailableVersions(
        IEnumerable<VfoxRemoteVersionInfo> availableVersions,
        string? rawQuery,
        bool ltsOnly)
    {
        var query = (rawQuery ?? string.Empty).Trim();
        var filtered = ltsOnly
            ? availableVersions.Where(static v => v.IsLts)
            : availableVersions;

        return string.IsNullOrEmpty(query)
            ? filtered
            : filtered.Where(v => v.MatchesQuery(query));
    }

    public static string FormatAvailableVersionsSummary(
        int filteredCount,
        int totalCount,
        ILocalizationService loc)
    {
        if (totalCount <= 0)
        {
            return string.Empty;
        }

        return filteredCount == totalCount
            ? loc.FormatOrFallback("Sdks_RemoteVersions_TotalFormat", $"{totalCount} versions", totalCount)
            : loc.FormatOrFallback("Sdks_RemoteVersions_FilteredFormat", $"{filteredCount} / {totalCount} versions", filteredCount, totalCount);
    }

    public static bool TrySyncPluginInstalledFlags(
        IReadOnlyList<VfoxPluginInfo> allPlugins,
        IEnumerable<VfoxInstalledSdk> installedSdks,
        out List<VfoxPluginInfo> updated)
    {
        var installedNames = installedSdks
            .Select(static s => s.SdkName)
            .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

        if (!allPlugins.Any(p => installedNames.Contains(p.Name) != p.IsInstalled))
        {
            updated = [];
            return false;
        }

        updated = [.. allPlugins.Select(p => p with { IsInstalled = installedNames.Contains(p.Name) })];
        return true;
    }

    public static IEnumerable<VfoxPluginInfo> FilterPlugins(
        IEnumerable<VfoxPluginInfo> allPlugins,
        string? rawQuery)
    {
        var query = (rawQuery ?? string.Empty).Trim();
        return string.IsNullOrEmpty(query)
            ? allPlugins
            : allPlugins.Where(p =>
                p.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(p.Category) && p.Category.Contains(query, StringComparison.OrdinalIgnoreCase)));
    }
}
