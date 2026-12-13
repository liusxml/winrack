using System.Collections.Frozen;
using ChonkyBird.WinRack.Core.Orchestration.Terminal;
using ChonkyBird.WinRack.Core.Scoop.Checkup.Rules;

namespace ChonkyBird.WinRack.Presentation.ViewModels.Onboarding;

internal static class OnboardingBootstrapPlanHelper
{
    public static bool IsInspectorFixedNtfs(
        Func<string, (bool IsFixed, string? DriveFormat)> inspector,
        string root)
    {
        var (isFixed, format) = inspector(root);
        return isFixed && string.Equals(format, "NTFS", StringComparison.OrdinalIgnoreCase);
    }

    public static ProfileSnippetSelection BuildProfileSnippetSelection(
        bool autoWriteTerminalProfile,
        bool installKitStarship,
        bool enableVfox,
        bool autoWriteVfoxProfile,
        bool installKitZoxide)
        => new(
            IncludePsReadLine: autoWriteTerminalProfile,
            IncludeStarship: autoWriteTerminalProfile && installKitStarship,
            IncludeVfox: enableVfox && autoWriteVfoxProfile,
            IncludeZoxide: autoWriteTerminalProfile && installKitZoxide);

    public static ProfileSnippetSelection BuildManualFallbackProfileSelection(
        bool installKitStarship,
        bool enableVfox,
        bool installKitZoxide)
        => new(
            IncludePsReadLine: true,
            IncludeStarship: installKitStarship,
            IncludeVfox: enableVfox,
            IncludeZoxide: installKitZoxide);

    public static ProfileSnippetSelection BuildUnwrittenManualProfileSelection(
        string? appliedManagedProfileBlock,
        IReadOnlyList<string> detectedExternalComponents,
        bool managedProfileWritten,
        ProfileSnippetSelection? lastWrittenProfileSelection,
        bool profileManagedBlockExists,
        bool installKitStarship,
        bool enableVfox,
        bool installKitZoxide)
    {
        var parsedManaged = CompositeProfileSnippetGenerator.ParseManagedSelection(appliedManagedProfileBlock);
        var external = detectedExternalComponents.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

        var hasPsReadLine = parsedManaged.IncludePsReadLine ||
            external.Contains(CompositeProfileSnippetGenerator.ComponentPsReadLine) ||
            (managedProfileWritten && lastWrittenProfileSelection?.IncludePsReadLine == true);
        var hasStarship = parsedManaged.IncludeStarship ||
            external.Contains(CompositeProfileSnippetGenerator.ComponentStarship) ||
            (managedProfileWritten && lastWrittenProfileSelection?.IncludeStarship == true);
        var hasVfox = parsedManaged.IncludeVfox ||
            external.Contains(CompositeProfileSnippetGenerator.ComponentVfox) ||
            (managedProfileWritten && lastWrittenProfileSelection?.IncludeVfox == true);
        var hasZoxide = parsedManaged.IncludeZoxide ||
            external.Contains(CompositeProfileSnippetGenerator.ComponentZoxide) ||
            (managedProfileWritten && lastWrittenProfileSelection?.IncludeZoxide == true);

        var missingStarship = installKitStarship && !hasStarship;
        var missingVfox = enableVfox && !hasVfox;
        var missingZoxide = installKitZoxide && !hasZoxide;
        var includePsReadLine = !hasPsReadLine && (missingStarship || missingZoxide || (!profileManagedBlockExists && missingVfox));

        return new ProfileSnippetSelection(
            IncludePsReadLine: includePsReadLine,
            IncludeStarship: missingStarship,
            IncludeVfox: missingVfox,
            IncludeZoxide: missingZoxide);
    }

    public static string[] BuildSelectedBaselineRuleIds(
        bool applyAria2,
        bool applyExtractTools,
        bool applyExtrasBucket,
        bool applyScoopPolish)
    {
        var selected = new List<string>(4);
        if (applyAria2)
        {
            selected.Add(BaselineAria2Rule.CanonicalRuleId);
        }

        if (applyExtractTools)
        {
            selected.Add(BaselineExtractToolsRule.CanonicalRuleId);
        }

        if (applyExtrasBucket)
        {
            selected.Add(BaselineExtrasBucketRule.CanonicalRuleId);
        }

        if (applyScoopPolish)
        {
            selected.Add(BaselineScoopPolishRule.CanonicalRuleId);
        }

        // Return a non-null empty array when unchecked so BootstrapOptions does not re-enable defaults.
        return [.. selected];
    }

    public static string[] BuildSelectedTerminalKitPackages(
        bool starship,
        bool zoxide,
        bool fzf,
        bool bat,
        bool nerdFont)
    {
        var selected = new List<string>(5);
        if (starship)
        {
            selected.Add("starship");
        }

        if (zoxide)
        {
            selected.Add("zoxide");
        }

        if (fzf)
        {
            selected.Add("fzf");
        }

        if (bat)
        {
            selected.Add("bat");
        }

        if (nerdFont)
        {
            selected.Add("JetBrainsMono-NF");
        }

        return [.. selected];
    }
}
