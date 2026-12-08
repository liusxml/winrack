using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Execution;

namespace ChonkyBird.WinRack.Core.Scoop.Checkup;

/// <summary>
/// Parses native <c>scoop checkup</c> stdout/stderr output into ANSI-stripped, secret-redacted structured notices.
/// </summary>
public static class CheckupOutputParser
{
    /// <summary>
    /// Parses combined stdout and stderr from <c>scoop checkup</c> into categorized notices.
    /// </summary>
    /// <param name="standardOutput">Raw standard output text.</param>
    /// <param name="standardError">Raw standard error text.</param>
    /// <returns>Structured list of redacted notices.</returns>
    public static IReadOnlyList<CheckupOutputNotice> Parse(string? standardOutput, string? standardError = null)
    {
        var combined = string.Join(
            '\n',
            new[] { standardOutput, standardError }.Where(static s => !string.IsNullOrWhiteSpace(s)));

        if (string.IsNullOrWhiteSpace(combined))
        {
            return [];
        }

        var cleaned = AnsiLogParser.StripAnsi(combined);
        var notices = new List<CheckupOutputNotice>();

        foreach (var rawLine in cleaned.Split('\n'))
        {
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            var isWarningOrError = trimmed.StartsWith("WARN", StringComparison.OrdinalIgnoreCase) ||
                                   trimmed.StartsWith("ERR", StringComparison.OrdinalIgnoreCase) ||
                                   trimmed.Contains("not enabled", StringComparison.OrdinalIgnoreCase) ||
                                   trimmed.Contains("missing", StringComparison.OrdinalIgnoreCase) ||
                                   trimmed.Contains("not installed", StringComparison.OrdinalIgnoreCase) ||
                                   trimmed.Contains("recommended", StringComparison.OrdinalIgnoreCase) ||
                                   trimmed.Contains("Windows Defender", StringComparison.OrdinalIgnoreCase);

            if (!isWarningOrError)
            {
                continue;
            }

            var categoryKey = ClassifyCategory(trimmed);
            var severity = ClassifySeverity(trimmed);
            var redacted = SensitiveDataRedactor.Redact(trimmed);
            notices.Add(new CheckupOutputNotice(categoryKey, severity, redacted));
        }

        return notices;
    }

    private static string ClassifyCategory(string line)
    {
        if (line.Contains("Defender", StringComparison.OrdinalIgnoreCase))
        {
            return "defender";
        }

        if (line.Contains("long paths", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("LongPathsEnabled", StringComparison.OrdinalIgnoreCase))
        {
            return "long_paths";
        }

        if (line.Contains("Developer Mode", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("symlinks", StringComparison.OrdinalIgnoreCase))
        {
            return "developer_mode";
        }

        if (line.Contains("7zip", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("7z", StringComparison.OrdinalIgnoreCase))
        {
            return "7zip";
        }

        if (line.Contains("lessmsi", StringComparison.OrdinalIgnoreCase))
        {
            return "lessmsi";
        }

        if (line.Contains("innounp", StringComparison.OrdinalIgnoreCase))
        {
            return "innounp";
        }

        if (line.Contains("dark", StringComparison.OrdinalIgnoreCase))
        {
            return "dark";
        }

        if (line.Contains("aria2", StringComparison.OrdinalIgnoreCase))
        {
            return "aria2";
        }

        if (line.Contains("NTFS", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("filesystem", StringComparison.OrdinalIgnoreCase))
        {
            return "filesystem";
        }

        if (line.Contains("git", StringComparison.OrdinalIgnoreCase))
        {
            return "git";
        }

        return "general";
    }

    private static CheckupSeverity ClassifySeverity(string line)
    {
        if (line.StartsWith("ERR", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("not NTFS", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("fatal", StringComparison.OrdinalIgnoreCase))
        {
            return CheckupSeverity.Error;
        }

        return CheckupSeverity.Warning;
    }
}
