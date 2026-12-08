using System.Text;
using System.Text.RegularExpressions;

namespace ChonkyBird.WinRack.Core.Foundation.Execution;

/// <summary>
/// Semantic console color classification extracted from ANSI SGR escape sequences.
/// </summary>
public enum AnsiTextTone
{
    /// <summary>
    /// Standard default foreground color.
    /// </summary>
    Default = 0,

    /// <summary>
    /// Muted/dim or dark-gray text.
    /// </summary>
    Muted = 1,

    /// <summary>
    /// Informational blue or cyan text.
    /// </summary>
    Info = 2,

    /// <summary>
    /// Success green text.
    /// </summary>
    Success = 3,

    /// <summary>
    /// Warning yellow text.
    /// </summary>
    Warning = 4,

    /// <summary>
    /// Error red text.
    /// </summary>
    Error = 5,
}

/// <summary>
/// Represents a single uniformly styled slice of console output produced by <see cref="AnsiLogParser"/>.
/// </summary>
/// <param name="Text">Cleaned text content without escape sequences.</param>
/// <param name="Tone">Semantic color tone for rendering.</param>
/// <param name="IsBold">Whether bold emphasis (<c>SGR 1</c>) is active.</param>
public sealed record AnsiTextSegment(string Text, AnsiTextTone Tone, bool IsBold = false);

/// <summary>
/// Strips ANSI/VT escape sequences, normalizes <c>\r</c> progress overwrites, and parses SGR color segments.
/// </summary>
public static partial class AnsiLogParser
{
    private const char EscapeChar = '\x1B';

    /// <summary>
    /// Normalizes carriage-return progress overwrites and strips all ANSI/VT control sequences from <paramref name="input"/>.
    /// </summary>
    /// <param name="input">Raw console output string.</param>
    /// <returns>Plain normalized text without ANSI escape sequences.</returns>
    public static string StripAnsi(string input)
    {
        ArgumentNullException.ThrowIfNull(input);

        if (input.Length == 0)
        {
            return string.Empty;
        }

        var segments = ParseSegments(input);
        if (segments.Count == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        foreach (var segment in segments)
        {
            builder.Append(segment.Text);
        }

        return builder.ToString();
    }

    /// <summary>
    /// Normalizes <c>\r</c> progress overwrites and splits <paramref name="input"/> into semantic <see cref="AnsiTextSegment"/> items.
    /// </summary>
    /// <param name="input">Raw console output string.</param>
    /// <returns>Coalesced styled text segments with escape sequences stripped.</returns>
    public static IReadOnlyList<AnsiTextSegment> ParseSegments(string input)
    {
        ArgumentNullException.ThrowIfNull(input);

        if (input.Length == 0)
        {
            return [];
        }

        var unixText = input.Replace("\r\n", "\n", StringComparison.Ordinal);
        var lines = unixText.Split('\n');
        var result = new List<AnsiTextSegment>();
        var currentTone = AnsiTextTone.Default;
        var currentBold = false;

        for (var lineIndex = 0; lineIndex < lines.Length; lineIndex++)
        {
            if (lineIndex > 0)
            {
                AppendSegment(result, "\n", currentTone, currentBold);
            }

            var line = lines[lineIndex];
            if (line.Length == 0)
            {
                continue;
            }

            var fragments = line.Split('\r');
            var activeLineSegments = new List<AnsiTextSegment>();

            foreach (var fragment in fragments)
            {
                if (fragment.Length == 0)
                {
                    continue;
                }

                var fragmentSegments = new List<AnsiTextSegment>();
                ParseFragmentWithSgrState(fragment, fragmentSegments, ref currentTone, ref currentBold);
                if (fragmentSegments.Count > 0)
                {
                    activeLineSegments = fragmentSegments;
                }
            }

            foreach (var segment in activeLineSegments)
            {
                AppendSegment(result, segment.Text, segment.Tone, segment.IsBold);
            }
        }

        return result;
    }

    private static void ParseFragmentWithSgrState(
        string fragment,
        List<AnsiTextSegment> targetSegments,
        ref AnsiTextTone currentTone,
        ref bool currentBold)
    {
        var lastIndex = 0;

        foreach (Match match in AllEscapeSequencesRegex().Matches(fragment))
        {
            if (match.Index > lastIndex)
            {
                AppendSegment(targetSegments, fragment[lastIndex..match.Index], currentTone, currentBold);
            }

            if (TryParseSgrParameters(match.ValueSpan, out var parameters))
            {
                ApplySgrParameters(parameters, ref currentTone, ref currentBold);
            }

            lastIndex = match.Index + match.Length;
        }

        if (lastIndex < fragment.Length)
        {
            AppendSegment(targetSegments, fragment[lastIndex..], currentTone, currentBold);
        }
    }

    private static bool TryParseSgrParameters(ReadOnlySpan<char> sequence, out ReadOnlySpan<char> parameters)
    {
        if (sequence.Length >= 3 && sequence[0] == EscapeChar && sequence[1] == '[' && sequence[^1] == 'm')
        {
            parameters = sequence[2..^1];
            foreach (var ch in parameters)
            {
                if ((ch < '0' || ch > '9') && ch != ';')
                {
                    parameters = default;
                    return false;
                }
            }

            return true;
        }

        parameters = default;
        return false;
    }

    private static void ApplySgrParameters(ReadOnlySpan<char> parameters, ref AnsiTextTone tone, ref bool isBold)
    {
        if (parameters.IsEmpty)
        {
            tone = AnsiTextTone.Default;
            isBold = false;
            return;
        }

        var tokens = ParseIntTokens(parameters);
        var index = 0;
        while (index < tokens.Count)
        {
            var code = tokens[index];
            switch (code)
            {
                case 0:
                    tone = AnsiTextTone.Default;
                    isBold = false;
                    index++;
                    break;
                case 1:
                    isBold = true;
                    index++;
                    break;
                case 22:
                    isBold = false;
                    index++;
                    break;
                case 30:
                case 90:
                    tone = AnsiTextTone.Muted;
                    index++;
                    break;
                case 31:
                case 91:
                    tone = AnsiTextTone.Error;
                    index++;
                    break;
                case 32:
                case 92:
                    tone = AnsiTextTone.Success;
                    index++;
                    break;
                case 33:
                case 93:
                    tone = AnsiTextTone.Warning;
                    index++;
                    break;
                case 34:
                case 36:
                case 94:
                case 96:
                    tone = AnsiTextTone.Info;
                    index++;
                    break;
                case 35:
                case 37:
                case 39:
                case 95:
                case 97:
                    tone = AnsiTextTone.Default;
                    index++;
                    break;
                case 38:
                case 48:
                    if (index + 1 < tokens.Count && tokens[index + 1] == 5)
                    {
                        index += 3;
                    }
                    else if (index + 1 < tokens.Count && tokens[index + 1] == 2)
                    {
                        index += 5;
                    }
                    else
                    {
                        index++;
                    }

                    break;
                default:
                    index++;
                    break;
            }
        }
    }

    private static List<int> ParseIntTokens(ReadOnlySpan<char> parameters)
    {
        var tokens = new List<int>(4);
        var start = 0;

        for (var i = 0; i <= parameters.Length; i++)
        {
            if (i < parameters.Length && parameters[i] != ';')
            {
                continue;
            }

            var slice = parameters[start..i];
            if (slice.IsEmpty)
            {
                tokens.Add(0);
            }
            else if (int.TryParse(slice, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
            {
                tokens.Add(parsed);
            }

            start = i + 1;
        }

        return tokens;
    }

    private static void AppendSegment(List<AnsiTextSegment> segments, string text, AnsiTextTone tone, bool isBold)
    {
        if (text.Length == 0)
        {
            return;
        }

        if (segments.Count > 0)
        {
            var previous = segments[^1];
            if (previous.Tone == tone && previous.IsBold == isBold)
            {
                segments[^1] = previous with { Text = string.Concat(previous.Text, text) };
                return;
            }
        }

        segments.Add(new AnsiTextSegment(text, tone, isBold));
    }

    [GeneratedRegex(@"\x1B(?:\[[0-?]*[ -/]*[@-~]|\][^\x07\x1B]*(?:\x07|\x1B\\)|[ -/]+[0-~]|[@-Z\\-_])", RegexOptions.CultureInvariant)]
    private static partial Regex AllEscapeSequencesRegex();
}
