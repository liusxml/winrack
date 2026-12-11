using System.Text;

namespace ChonkyBird.WinRack.Core.Orchestration.Terminal;

/// <summary>
/// Generates conflict-free PowerShell <c>$PROFILE</c> initialization blocks strictly ordered as
/// <c>PSReadLine → Starship → vfox → zoxide</c>, wrapped inside WinRack's fenced markers, and provides
/// idempotent detection, upsert, and removal helpers that preserve all surrounding user script content.
/// </summary>
public static class CompositeProfileSnippetGenerator
{
    /// <summary>
    /// Opening marker delimiting WinRack's managed fenced block inside PowerShell <c>$PROFILE</c>.
    /// </summary>
    public const string ManagedBlockStartMarker = "# >>> WinRack managed block >>>";

    /// <summary>
    /// Closing marker delimiting WinRack's managed fenced block inside PowerShell <c>$PROFILE</c>.
    /// </summary>
    public const string ManagedBlockEndMarker = "# <<< WinRack managed block <<<";

    /// <summary>
    /// Canonical component token for <c>PSReadLine</c>.
    /// </summary>
    public const string ComponentPsReadLine = "psreadline";

    /// <summary>
    /// Canonical component token for <c>Starship</c>.
    /// </summary>
    public const string ComponentStarship = "starship";

    /// <summary>
    /// Canonical component token for <c>vfox</c>.
    /// </summary>
    public const string ComponentVfox = "vfox";

    /// <summary>
    /// Canonical component token for <c>zoxide</c>.
    /// </summary>
    public const string ComponentZoxide = "zoxide";

    /// <summary>
    /// Builds the inner PowerShell snippet lines for the requested components in strict non-conflicting order
    /// (<c>PSReadLine → Starship → vfox → zoxide</c>), omitting any component keys present in <paramref name="skipComponents"/>.
    /// </summary>
    /// <param name="selection">Selected terminal components.</param>
    /// <param name="skipComponents">Optional case-insensitive set of component tokens to omit due to external deduplication.</param>
    /// <returns>Inner snippet body separated by LF newlines, or empty string if nothing remains selected.</returns>
    public static string GenerateInnerBody(
        ProfileSnippetSelection selection,
        IReadOnlySet<string>? skipComponents = null)
    {
        ArgumentNullException.ThrowIfNull(selection);

        var blocks = new List<string>(4);

        if (selection.IncludePsReadLine && !ShouldSkip(skipComponents, ComponentPsReadLine))
        {
            blocks.Add(
                "if (Get-Module -ListAvailable -Name PSReadLine) {\n" +
                "    Set-PSReadLineOption -PredictionSource HistoryAndPlugin -PredictionViewStyle ListView\n" +
                "}");
        }

        if (selection.IncludeStarship && !ShouldSkip(skipComponents, ComponentStarship))
        {
            blocks.Add(
                "if (Get-Command starship -ErrorAction SilentlyContinue) {\n" +
                "    Invoke-Expression (& starship init powershell)\n" +
                "}");
        }

        if (selection.IncludeVfox && !ShouldSkip(skipComponents, ComponentVfox))
        {
            blocks.Add(
                "if (Get-Command vfox -ErrorAction SilentlyContinue) {\n" +
                "    Invoke-Expression \"$(vfox activate pwsh)\"\n" +
                "}");
        }

        if (selection.IncludeZoxide && !ShouldSkip(skipComponents, ComponentZoxide))
        {
            blocks.Add(
                "if (Get-Command zoxide -ErrorAction SilentlyContinue) {\n" +
                "    Invoke-Expression (& { (zoxide init powershell | Out-String) })\n" +
                "}");
        }

        return string.Join("\n\n", blocks);
    }

    /// <summary>
    /// Builds the complete fenced WinRack managed block (<see cref="ManagedBlockStartMarker"/> through
    /// <see cref="ManagedBlockEndMarker"/>) in strict <c>PSReadLine → Starship → vfox → zoxide</c> order.
    /// </summary>
    /// <param name="selection">Selected terminal components.</param>
    /// <param name="skipComponents">Optional set of component tokens already configured outside the fence.</param>
    /// <returns>Complete fenced block text using LF line endings, or empty string if no component lines remain.</returns>
    public static string GenerateManagedBlock(
        ProfileSnippetSelection selection,
        IReadOnlySet<string>? skipComponents = null)
    {
        var body = GenerateInnerBody(selection, skipComponents);
        if (string.IsNullOrWhiteSpace(body))
        {
            return string.Empty;
        }

        return $"{ManagedBlockStartMarker}\n{body}\n{ManagedBlockEndMarker}";
    }

    /// <summary>
    /// Determines whether <paramref name="profileContent"/> already contains a well-formed WinRack fenced block.
    /// </summary>
    /// <param name="profileContent">Existing PowerShell <c>$PROFILE</c> content.</param>
    /// <returns><see langword="true"/> if both opening and closing markers appear in order; otherwise, <see langword="false"/>.</returns>
    public static bool ContainsManagedBlock(string? profileContent)
        => TryFindManagedBlockLineRange(SplitLines(profileContent), out _, out _);

    /// <summary>
    /// Extracts WinRack's fenced managed block (<see cref="ManagedBlockStartMarker"/> through
    /// <see cref="ManagedBlockEndMarker"/>) from <paramref name="profileContent"/>, if present.
    /// </summary>
    /// <param name="profileContent">Existing PowerShell <c>$PROFILE</c> content.</param>
    /// <returns>Extracted managed block separated by LF newlines, or <see langword="null"/> when absent.</returns>
    public static string? ExtractManagedBlock(string? profileContent)
    {
        var lines = SplitLines(profileContent);
        return TryFindManagedBlockLineRange(lines, out var startIdx, out var endIdx)
            ? string.Join('\n', lines.GetRange(startIdx, endIdx - startIdx + 1))
            : null;
    }

    /// <summary>
    /// Scans lines outside WinRack's fenced block in <paramref name="profileContent"/> and reports component tokens
    /// already configured manually by the user so WinRack avoids duplicate activation hooks.
    /// </summary>
    /// <param name="profileContent">Existing PowerShell <c>$PROFILE</c> content.</param>
    /// <returns>Ordered list of detected external component tokens.</returns>
    public static IReadOnlyList<string> DetectExternalComponents(string? profileContent)
    {
        if (string.IsNullOrWhiteSpace(profileContent))
        {
            return [];
        }

        var lines = SplitLines(profileContent);
        var hasBlock = TryFindManagedBlockLineRange(lines, out var startIdx, out var endIdx);
        return ScanComponents(lines, i => !hasBlock || i < startIdx || i > endIdx);
    }

    /// <summary>
    /// Scans lines inside WinRack's fenced block in <paramref name="profileContent"/> and reports component tokens
    /// currently managed by WinRack.
    /// </summary>
    /// <param name="profileContent">Existing PowerShell <c>$PROFILE</c> content.</param>
    /// <returns>Ordered list of component tokens inside WinRack's fenced block, or empty when no fenced block exists.</returns>
    public static IReadOnlyList<string> DetectManagedComponents(string? profileContent)
    {
        if (string.IsNullOrWhiteSpace(profileContent))
        {
            return [];
        }

        var lines = SplitLines(profileContent);
        if (!TryFindManagedBlockLineRange(lines, out var startIdx, out var endIdx))
        {
            return [];
        }

        return ScanComponents(lines, i => i > startIdx && i < endIdx);
    }

    /// <summary>
    /// Parses the component flags currently present inside WinRack's fenced block in <paramref name="profileContent"/>.
    /// </summary>
    /// <param name="profileContent">Existing PowerShell <c>$PROFILE</c> content.</param>
    /// <returns>A <see cref="ProfileSnippetSelection"/> reflecting components currently managed inside the fence.</returns>
    public static ProfileSnippetSelection ParseManagedSelection(string? profileContent)
    {
        var components = DetectManagedComponents(profileContent);
        return new ProfileSnippetSelection(
            IncludePsReadLine: components.Contains(ComponentPsReadLine, StringComparer.OrdinalIgnoreCase),
            IncludeStarship: components.Contains(ComponentStarship, StringComparer.OrdinalIgnoreCase),
            IncludeVfox: components.Contains(ComponentVfox, StringComparer.OrdinalIgnoreCase),
            IncludeZoxide: components.Contains(ComponentZoxide, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Merges a partial <see cref="ProfileSnippetPatch"/> over an existing <see cref="ProfileSnippetSelection"/>,
    /// preserving any component whose patch value is <see langword="null"/>.
    /// </summary>
    /// <param name="existing">Existing managed selection parsed from <c>$PROFILE</c>.</param>
    /// <param name="patch">Partial overrides for one domain's components.</param>
    /// <returns>Combined selection ready for ordered block generation.</returns>
    public static ProfileSnippetSelection MergeSelection(
        ProfileSnippetSelection existing,
        ProfileSnippetPatch patch)
    {
        ArgumentNullException.ThrowIfNull(existing);
        ArgumentNullException.ThrowIfNull(patch);

        return new ProfileSnippetSelection(
            IncludePsReadLine: patch.IncludePsReadLine ?? existing.IncludePsReadLine,
            IncludeStarship: patch.IncludeStarship ?? existing.IncludeStarship,
            IncludeVfox: patch.IncludeVfox ?? existing.IncludeVfox,
            IncludeZoxide: patch.IncludeZoxide ?? existing.IncludeZoxide);
    }

    private static List<string> ScanComponents(List<string> lines, Func<int, bool> shouldInspectLine)
    {
        var hasPsReadLine = false;
        var hasStarship = false;
        var hasVfox = false;
        var hasZoxide = false;

        for (var i = 0; i < lines.Count; i++)
        {
            if (!shouldInspectLine(i))
            {
                continue;
            }

            var trimmed = lines[i].Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                continue;
            }

            if (trimmed.Contains("Set-PSReadLineOption", StringComparison.OrdinalIgnoreCase))
            {
                hasPsReadLine = true;
            }

            if (trimmed.Contains("starship", StringComparison.OrdinalIgnoreCase) &&
                trimmed.Contains("init", StringComparison.OrdinalIgnoreCase) &&
                trimmed.Contains("powershell", StringComparison.OrdinalIgnoreCase))
            {
                hasStarship = true;
            }

            if (trimmed.Contains("vfox", StringComparison.OrdinalIgnoreCase) &&
                trimmed.Contains("activate", StringComparison.OrdinalIgnoreCase) &&
                trimmed.Contains("pwsh", StringComparison.OrdinalIgnoreCase))
            {
                hasVfox = true;
            }

            if (trimmed.Contains("zoxide", StringComparison.OrdinalIgnoreCase) &&
                trimmed.Contains("init", StringComparison.OrdinalIgnoreCase) &&
                trimmed.Contains("powershell", StringComparison.OrdinalIgnoreCase))
            {
                hasZoxide = true;
            }
        }

        var detected = new List<string>(4);
        if (hasPsReadLine)
        {
            detected.Add(ComponentPsReadLine);
        }

        if (hasStarship)
        {
            detected.Add(ComponentStarship);
        }

        if (hasVfox)
        {
            detected.Add(ComponentVfox);
        }

        if (hasZoxide)
        {
            detected.Add(ComponentZoxide);
        }

        return detected;
    }

    /// <summary>
    /// Idempotently inserts or replaces WinRack's fenced block inside <paramref name="existingContent"/> while
    /// preserving all user lines outside the fence.
    /// </summary>
    /// <param name="existingContent">Existing <c>$PROFILE</c> content (empty or <see langword="null"/> for new files).</param>
    /// <param name="managedBlock">Fenced block text produced by <see cref="GenerateManagedBlock"/>.</param>
    /// <param name="wasUpdated"><see langword="true"/> if an existing fenced block was replaced; <see langword="false"/> if inserted.</param>
    /// <returns>Updated <c>$PROFILE</c> text normalized with LF line endings and a single trailing newline.</returns>
    public static string UpsertManagedBlock(
        string? existingContent,
        string managedBlock,
        out bool wasUpdated)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(managedBlock);

        var normalizedBlock = NormalizeNewlines(managedBlock).Trim('\n');
        var blockLines = normalizedBlock.Split('\n');
        var existingLines = SplitLines(existingContent);

        if (TryFindManagedBlockLineRange(existingLines, out var startIdx, out var endIdx))
        {
            wasUpdated = true;
            var merged = new List<string>(existingLines.Count - (endIdx - startIdx + 1) + blockLines.Length);
            for (var i = 0; i < startIdx; i++)
            {
                merged.Add(existingLines[i]);
            }

            merged.AddRange(blockLines);

            for (var i = endIdx + 1; i < existingLines.Count; i++)
            {
                merged.Add(existingLines[i]);
            }

            return JoinWithSingleTrailingNewline(merged);
        }

        wasUpdated = false;
        TrimTrailingBlankLines(existingLines);
        if (existingLines.Count > 0)
        {
            existingLines.Add(string.Empty);
        }

        existingLines.AddRange(blockLines);
        return JoinWithSingleTrailingNewline(existingLines);
    }

    /// <summary>
    /// Removes WinRack's fenced managed block from <paramref name="existingContent"/> while preserving all
    /// surrounding user script lines untouched.
    /// </summary>
    /// <param name="existingContent">Existing <c>$PROFILE</c> content.</param>
    /// <param name="updatedContent">Resulting content after removal when a fenced block was found.</param>
    /// <returns><see langword="true"/> if a fenced block was present and removed; otherwise, <see langword="false"/>.</returns>
    public static bool TryRemoveManagedBlock(string? existingContent, out string updatedContent)
    {
        var lines = SplitLines(existingContent);
        if (!TryFindManagedBlockLineRange(lines, out var startIdx, out var endIdx))
        {
            updatedContent = existingContent ?? string.Empty;
            return false;
        }

        // Collapse one adjacent blank separator line introduced before the fenced block when removing it.
        var removeStart = startIdx;
        if (removeStart > 0 && string.IsNullOrWhiteSpace(lines[removeStart - 1]))
        {
            removeStart--;
        }

        var remaining = new List<string>(lines.Count - (endIdx - removeStart + 1));
        for (var i = 0; i < removeStart; i++)
        {
            remaining.Add(lines[i]);
        }

        for (var i = endIdx + 1; i < lines.Count; i++)
        {
            remaining.Add(lines[i]);
        }

        TrimTrailingBlankLines(remaining);
        updatedContent = remaining.Count == 0
            ? string.Empty
            : JoinWithSingleTrailingNewline(remaining);
        return true;
    }

    private static bool ShouldSkip(IReadOnlySet<string>? skipComponents, string componentToken)
        => skipComponents is not null &&
           skipComponents.Any(item => string.Equals(item, componentToken, StringComparison.OrdinalIgnoreCase));

    private static bool TryFindManagedBlockLineRange(
        List<string> lines,
        out int startIndex,
        out int endIndex)
    {
        startIndex = -1;
        endIndex = -1;

        for (var i = 0; i < lines.Count; i++)
        {
            var trimmed = lines[i].Trim();
            if (startIndex < 0)
            {
                if (string.Equals(trimmed, ManagedBlockStartMarker, StringComparison.Ordinal))
                {
                    startIndex = i;
                }
            }
            else if (string.Equals(trimmed, ManagedBlockEndMarker, StringComparison.Ordinal))
            {
                endIndex = i;
                return true;
            }
        }

        startIndex = -1;
        endIndex = -1;
        return false;
    }

    private static List<string> SplitLines(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        var normalized = NormalizeNewlines(text);
        if (normalized.EndsWith('\n'))
        {
            normalized = normalized[..^1];
        }

        return normalized.Length == 0 ? [] : [.. normalized.Split('\n')];
    }

    private static string NormalizeNewlines(string text)
        => text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal);

    private static void TrimTrailingBlankLines(List<string> lines)
    {
        while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1]))
        {
            lines.RemoveAt(lines.Count - 1);
        }
    }

    private static string JoinWithSingleTrailingNewline(List<string> lines)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < lines.Count; i++)
        {
            sb.Append(lines[i]);
            sb.Append('\n');
        }

        return sb.ToString();
    }
}
