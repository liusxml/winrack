namespace ChonkyBird.WinRack.Core.Scoop.Models;

/// <summary>
/// Compares Scoop package version strings using numeric segment ordering for dotted version parts
/// and pre-release awareness without requiring strict SemVer syntax.
/// </summary>
public sealed class ScoopVersionComparer : IComparer<string>
{
    /// <summary>
    /// Gets the singleton <see cref="ScoopVersionComparer"/> instance.
    /// </summary>
    public static ScoopVersionComparer Instance { get; } = new();

    private ScoopVersionComparer()
    {
    }

    /// <inheritdoc />
    public int Compare(string? x, string? y)
    {
        var xEmpty = string.IsNullOrWhiteSpace(x);
        var yEmpty = string.IsNullOrWhiteSpace(y);
        if (xEmpty && yEmpty)
        {
            return 0;
        }

        if (xEmpty)
        {
            return -1;
        }

        if (yEmpty)
        {
            return 1;
        }

        SplitVersionParts(x!.AsSpan().Trim(), out var mainX, out var preX);
        SplitVersionParts(y!.AsSpan().Trim(), out var mainY, out var preY);

        var mainComparison = CompareDottedIdentifiers(mainX, mainY);
        if (mainComparison != 0)
        {
            return mainComparison;
        }

        if (preX.IsEmpty && preY.IsEmpty)
        {
            return 0;
        }

        if (preX.IsEmpty)
        {
            return 1;
        }

        if (preY.IsEmpty)
        {
            return -1;
        }

        return CompareDottedIdentifiers(preX, preY);
    }

    private static void SplitVersionParts(
        ReadOnlySpan<char> version,
        out ReadOnlySpan<char> main,
        out ReadOnlySpan<char> preRelease)
    {
        var plusIndex = version.IndexOf('+');
        if (plusIndex >= 0)
        {
            version = version[..plusIndex];
        }

        var dashIndex = version.IndexOf('-');
        if (dashIndex >= 0)
        {
            main = version[..dashIndex];
            preRelease = version[(dashIndex + 1)..];
        }
        else
        {
            main = version;
            preRelease = ReadOnlySpan<char>.Empty;
        }
    }

    private static int CompareDottedIdentifiers(ReadOnlySpan<char> left, ReadOnlySpan<char> right)
    {
        while (!left.IsEmpty || !right.IsEmpty)
        {
            var leftSeg = NextSegment(ref left);
            var rightSeg = NextSegment(ref right);

            var cmp = CompareSegment(leftSeg, rightSeg);
            if (cmp != 0)
            {
                return cmp;
            }
        }

        return 0;
    }

    private static ReadOnlySpan<char> NextSegment(ref ReadOnlySpan<char> remaining)
    {
        if (remaining.IsEmpty)
        {
            return ReadOnlySpan<char>.Empty;
        }

        var dotIndex = remaining.IndexOf('.');
        if (dotIndex < 0)
        {
            var result = remaining;
            remaining = ReadOnlySpan<char>.Empty;
            return result;
        }

        var segment = remaining[..dotIndex];
        remaining = remaining[(dotIndex + 1)..];
        return segment;
    }

    private static int CompareSegment(ReadOnlySpan<char> left, ReadOnlySpan<char> right)
    {
        if (left.IsEmpty && right.IsEmpty)
        {
            return 0;
        }

        var leftNumeric = IsAllAsciiDigits(left);
        var rightNumeric = IsAllAsciiDigits(right);

        if (leftNumeric && rightNumeric)
        {
            return CompareAsciiIntegers(left, right);
        }

        if (leftNumeric)
        {
            return right.IsEmpty ? 1 : -1;
        }

        if (rightNumeric)
        {
            return left.IsEmpty ? -1 : 1;
        }

        return left.CompareTo(right, StringComparison.OrdinalIgnoreCase);
    }

    private static int CompareAsciiIntegers(ReadOnlySpan<char> left, ReadOnlySpan<char> right)
    {
        var trimmedLeft = TrimLeadingZeros(left);
        var trimmedRight = TrimLeadingZeros(right);

        if (trimmedLeft.Length != trimmedRight.Length)
        {
            return trimmedLeft.Length.CompareTo(trimmedRight.Length);
        }

        return trimmedLeft.CompareTo(trimmedRight, StringComparison.Ordinal);
    }

    private static ReadOnlySpan<char> TrimLeadingZeros(ReadOnlySpan<char> digits)
    {
        var index = 0;
        while (index < digits.Length - 1 && digits[index] == '0')
        {
            index++;
        }

        return digits[index..];
    }

    private static bool IsAllAsciiDigits(ReadOnlySpan<char> value)
    {
        if (value.IsEmpty)
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (!char.IsAsciiDigit(ch))
            {
                return false;
            }
        }

        return true;
    }
}
