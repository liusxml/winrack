namespace ChonkyBird.WinRack.Core.Foundation.Paths;

/// <summary>
/// Enforces local drive-rooted path validation before filesystem probing to prevent remote share,
/// device namespace, and path-traversal access.
/// </summary>
public static class LocalPathGuard
{
    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="path"/> resolves to a local drive-rooted path
    /// rather than a UNC share, network drive, device namespace, or relative path.
    /// </summary>
    /// <param name="path">Candidate directory or file path.</param>
    /// <returns><see langword="true"/> if safe to probe locally; otherwise <see langword="false"/>.</returns>
    public static bool IsSafeLocalPath(string? path)
        => TryNormalizeLocalPath(path, out _);

    /// <summary>
    /// Validates and normalizes <paramref name="candidate"/> as a local drive-rooted path.
    /// </summary>
    /// <param name="candidate">Candidate directory or file path.</param>
    /// <param name="fullPath">When this method returns <see langword="true"/>, receives the normalized full path.</param>
    /// <returns><see langword="true"/> when valid and safe to probe locally; otherwise <see langword="false"/>.</returns>
    public static bool TryNormalizeLocalPath(string? candidate, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        var trimmed = candidate.Trim().Trim('"').Trim();
        if (trimmed.Length < 3 ||
            trimmed.StartsWith(@"\\", StringComparison.Ordinal) ||
            trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return false;
        }

        if (!char.IsAsciiLetter(trimmed[0]) ||
            trimmed[1] != ':' ||
            (trimmed[2] != '\\' && trimmed[2] != '/'))
        {
            return false;
        }

        string normalized;
        try
        {
            normalized = Path.GetFullPath(trimmed);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        if (normalized.Length < 3 ||
            normalized.StartsWith(@"\\", StringComparison.Ordinal) ||
            !char.IsAsciiLetter(normalized[0]) ||
            normalized[1] != ':' ||
            normalized[2] != '\\')
        {
            return false;
        }

        try
        {
            var drive = new DriveInfo(normalized[..1]);
            if (drive.DriveType == DriveType.Network)
            {
                return false;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return false;
        }

        fullPath = normalized;
        return true;
    }

    /// <summary>
    /// Validates that <paramref name="directoryPath"/> resolves through any local directory reparse chain
    /// (junctions/symlinks) to an existing local directory without probing non-local targets.
    /// </summary>
    /// <param name="directoryPath">Candidate directory path.</param>
    /// <returns><see langword="true"/> when the path and its resolved target chain stay on local drives; otherwise <see langword="false"/>.</returns>
    public static bool IsSafeLocalDirectoryTarget(string? directoryPath)
    {
        if (!TryNormalizeLocalPath(directoryPath, out var current))
        {
            return false;
        }

        const string ntNamespacePrefix = @"\??\";
        const int maxHops = 16;

        try
        {
            for (var hop = 0; hop < maxHops; hop++)
            {
                var attrs = File.GetAttributes(current);
                if ((attrs & FileAttributes.Directory) == 0)
                {
                    return false;
                }

                if ((attrs & FileAttributes.ReparsePoint) == 0)
                {
                    return true;
                }

                var rawTarget = new DirectoryInfo(current).LinkTarget;
                if (string.IsNullOrWhiteSpace(rawTarget))
                {
                    return false;
                }

                var candidate = rawTarget.StartsWith(ntNamespacePrefix, StringComparison.Ordinal)
                    ? rawTarget[ntNamespacePrefix.Length..]
                    : rawTarget;

                var parentDir = Path.GetDirectoryName(current.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                var combined = Path.IsPathRooted(candidate) || string.IsNullOrEmpty(parentDir)
                    ? candidate
                    : Path.Combine(parentDir, candidate);

                if (!TryNormalizeLocalPath(combined, out var nextSafe))
                {
                    return false;
                }

                current = nextSafe;
            }

            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return false;
        }
    }
}
