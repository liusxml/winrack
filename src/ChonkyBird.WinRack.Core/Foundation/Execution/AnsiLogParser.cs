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

        var committedRuns = new List<SegmentRunBuilder>();
        var currentLineRuns = new List<SegmentRunBuilder>();
        var currentTone = AnsiTextTone.Default;
        var currentBold = false;
        var pendingCarriageReturn = false;
        var lastIndex = 0;

        var inputSpan = input.AsSpan();
        foreach (var match in AllEscapeSequencesRegex().EnumerateMatches(inputSpan))
        {
            if (match.Index > lastIndex)
            {
                AppendVisibleSlice(
                    inputSpan.Slice(lastIndex, match.Index - lastIndex),
                    committedRuns,
                    currentLineRuns,
                    currentTone,
                    currentBold,
                    ref pendingCarriageReturn);
            }

            if (TryParseSgrParameters(inputSpan.Slice(match.Index, match.Length), out var parameters))
            {
                ApplySgrParameters(parameters, ref currentTone, ref currentBold);
            }

            lastIndex = match.Index + match.Length;
        }

        if (lastIndex < input.Length)
        {
            AppendVisibleSlice(
                inputSpan.Slice(lastIndex),
                committedRuns,
                currentLineRuns,
                currentTone,
                currentBold,
                ref pendingCarriageReturn);
        }

        FlushLineRuns(currentLineRuns, committedRuns);

        if (committedRuns.Count == 0)
        {
            return [];
        }

        var result = new List<AnsiTextSegment>(committedRuns.Count);
        foreach (var run in committedRuns)
        {
            result.Add(new AnsiTextSegment(run.Text.ToString(), run.Tone, run.IsBold));
        }

        return result;
    }

    private static void AppendVisibleSlice(
        ReadOnlySpan<char> slice,
        List<SegmentRunBuilder> committedRuns,
        List<SegmentRunBuilder> currentLineRuns,
        AnsiTextTone currentTone,
        bool currentBold,
        ref bool pendingCarriageReturn)
    {
        var index = 0;
        while (index < slice.Length)
        {
            var offset = slice[index..].IndexOfAny('\r', '\n');
            if (offset < 0)
            {
                AppendStyledVisibleChunk(slice[index..], currentLineRuns, currentTone, currentBold, ref pendingCarriageReturn);
                break;
            }

            if (offset > 0)
            {
                AppendStyledVisibleChunk(slice.Slice(index, offset), currentLineRuns, currentTone, currentBold, ref pendingCarriageReturn);
            }

            var separator = slice[index + offset];
            if (separator == '\r')
            {
                if (index + offset + 1 < slice.Length && slice[index + offset + 1] == '\n')
                {
                    CommitLineBreak(currentLineRuns, committedRuns, currentTone, currentBold, ref pendingCarriageReturn);
                    index += offset + 2;
                    continue;
                }

                pendingCarriageReturn = true;
                index += offset + 1;
                continue;
            }

            CommitLineBreak(currentLineRuns, committedRuns, currentTone, currentBold, ref pendingCarriageReturn);
            index += offset + 1;
        }
    }

    private static void AppendStyledVisibleChunk(
        ReadOnlySpan<char> text,
        List<SegmentRunBuilder> currentLineRuns,
        AnsiTextTone tone,
        bool isBold,
        ref bool pendingCarriageReturn)
    {
        if (text.IsEmpty)
        {
            return;
        }

        if (pendingCarriageReturn)
        {
            currentLineRuns.Clear();
            pendingCarriageReturn = false;
        }

        AppendRun(currentLineRuns, text, tone, isBold);
    }

    private static void CommitLineBreak(
        List<SegmentRunBuilder> currentLineRuns,
        List<SegmentRunBuilder> committedRuns,
        AnsiTextTone currentTone,
        bool currentBold,
        ref bool pendingCarriageReturn)
    {
        FlushLineRuns(currentLineRuns, committedRuns);
        AppendRun(committedRuns, "\n", currentTone, currentBold);
        pendingCarriageReturn = false;
    }

    private static void FlushLineRuns(List<SegmentRunBuilder> currentLineRuns, List<SegmentRunBuilder> committedRuns)
    {
        if (currentLineRuns.Count == 0)
        {
            return;
        }

        foreach (var run in currentLineRuns)
        {
            if (committedRuns.Count > 0)
            {
                var previous = committedRuns[^1];
                if (previous.Tone == run.Tone && previous.IsBold == run.IsBold)
                {
                    previous.Text.Append(run.Text);
                    continue;
                }
            }

            committedRuns.Add(run);
        }

        currentLineRuns.Clear();
    }

    private static void AppendRun(List<SegmentRunBuilder> runs, ReadOnlySpan<char> text, AnsiTextTone tone, bool isBold)
    {
        if (text.IsEmpty)
        {
            return;
        }

        if (runs.Count > 0)
        {
            var previous = runs[^1];
            if (previous.Tone == tone && previous.IsBold == isBold)
            {
                previous.Text.Append(text);
                return;
            }
        }

        var builder = new SegmentRunBuilder(tone, isBold);
        builder.Text.Append(text);
        runs.Add(builder);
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

    [GeneratedRegex(
        @"\x1B(?:\[[0-?]*[ -/]*[@-~]|\][^\x07\x1B]*(?:\x07|\x1B\\)|[PX^_][^\x1B]*(?:\x1B(?!\\)[^\x1B]*)*\x1B\\|[ -/]+[0-~]|[@-OQ-WYZ\\78=>])",
        RegexOptions.CultureInvariant)]
    private static partial Regex AllEscapeSequencesRegex();

    private sealed class SegmentRunBuilder(AnsiTextTone tone, bool isBold)
    {
        public AnsiTextTone Tone { get; } = tone;

        public bool IsBold { get; } = isBold;

        public StringBuilder Text { get; } = new();
    }
}
