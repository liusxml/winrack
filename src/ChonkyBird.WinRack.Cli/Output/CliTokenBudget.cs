using System.Text;

namespace ChonkyBird.WinRack.Cli.Output;

/// <summary>
/// Provides token estimation and bounded string truncation helpers enforcing WinRack CLI response budgets.
/// </summary>
public static class CliTokenBudget
{
    /// <summary>
    /// Maximum token budget permitted for <c>winrack summary --json</c> responses.
    /// </summary>
    public const int SummaryMaxTokens = 600;

    /// <summary>
    /// Maximum token budget permitted for <c>winrack find --json</c> responses.
    /// </summary>
    public const int FindMaxTokens = 2000;

    /// <summary>
    /// Estimates token consumption for serialized UTF-8 text using <c>Math.Ceiling(utf8Bytes / 3.0)</c>.
    /// </summary>
    /// <param name="utf8Text">Text payload to measure.</param>
    /// <returns>Estimated token count.</returns>
    public static int EstimateTokens(string utf8Text)
    {
        ArgumentNullException.ThrowIfNull(utf8Text);
        if (utf8Text.Length == 0)
        {
            return 0;
        }

        var byteCount = Encoding.UTF8.GetByteCount(utf8Text);
        return (int)Math.Ceiling(byteCount / 3.0);
    }

    /// <summary>
    /// Truncates <paramref name="value"/> cleanly at <paramref name="maxChars"/> while preserving UTF-16
    /// surrogate pairs and appending <c>...</c> when shortened.
    /// </summary>
    /// <param name="value">Optional input string.</param>
    /// <param name="maxChars">Maximum permitted character length including ellipsis.</param>
    /// <param name="wasTruncated">Set to <see langword="true"/> when truncation occurred.</param>
    /// <returns>Bounded string value.</returns>
    public static string TruncateWithEllipsis(string? value, int maxChars, out bool wasTruncated)
    {
        if (string.IsNullOrEmpty(value))
        {
            wasTruncated = false;
            return string.Empty;
        }

        if (maxChars <= 0)
        {
            wasTruncated = true;
            return string.Empty;
        }

        if (value.Length <= maxChars)
        {
            wasTruncated = false;
            return value;
        }

        wasTruncated = true;
        if (maxChars <= 3)
        {
            return new string('.', maxChars);
        }

        var sliceLength = maxChars - 3;
        if (char.IsHighSurrogate(value[sliceLength - 1]))
        {
            sliceLength--;
        }

        var prefix = value.AsSpan(0, sliceLength).TrimEnd();
        return string.Concat(prefix, "...");
    }
}
