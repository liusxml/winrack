using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Scoop.Models;

namespace ChonkyBird.WinRack.Core.Scoop.Scanner;

/// <summary>
/// Resolves Scoop bucket fingerprints, Git commit SHAs (<c>HEAD -> refs/heads/* / packed-refs</c>),
/// worktree links, and <c>origin</c> URLs without spawning <c>git.exe</c>.
/// </summary>
public static class BucketFingerprintResolver
{
    private const int MaxSmallGitFileBytes = 64 * 1024;
    private const int MaxConfigBytes = 256 * 1024;
    private const int MaxPackedRefsBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Inspects <paramref name="bucketDirectory"/> and returns a <see cref="ScoopBucketInfo"/> containing
    /// its manifest folder, manifest count, <c>origin</c> URL, and deterministic fingerprint.
    /// </summary>
    /// <param name="bucketDirectory">Path to a Scoop bucket root (<c>buckets\&lt;name&gt;</c>).</param>
    /// <returns>Computed <see cref="ScoopBucketInfo"/>, or <see langword="null"/> if invalid/non-existent.</returns>
    public static ScoopBucketInfo? Resolve(string bucketDirectory)
    {
        if (!LocalPathGuard.TryNormalizeLocalPath(bucketDirectory, out var safeBucketDir) ||
            !Directory.Exists(safeBucketDir))
        {
            return null;
        }

        var bucketName = Path.GetFileName(safeBucketDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var manifestSubdir = Path.Combine(safeBucketDir, "bucket");
        var manifestDir = Directory.Exists(manifestSubdir) ? manifestSubdir : safeBucketDir;

        var (manifestCount, maxManifestTicks, namesAndMtimesHash, hadEnumerationError) = InspectManifestDirectory(manifestDir);
        var lastModifiedUtc = maxManifestTicks > 0
            ? new DateTimeOffset(maxManifestTicks, TimeSpan.Zero)
            : DateTimeOffset.MinValue;

        var fallbackFingerprint = hadEnumerationError
            ? $"dir:err:{manifestCount}:{maxManifestTicks}:{namesAndMtimesHash}"
            : $"dir:{manifestCount}:{maxManifestTicks}:{namesAndMtimesHash}";

        var (gitDir, commonDir) = LocateGitDirectories(safeBucketDir);
        if (gitDir is null)
        {
            return new ScoopBucketInfo(
                bucketName,
                safeBucketDir,
                manifestDir,
                OriginUrl: null,
                fallbackFingerprint,
                manifestCount,
                lastModifiedUtc,
                IsGitRepository: false);
        }

        var effectiveCommonDir = commonDir ?? gitDir;
        var originUrl = ReadOriginRemoteUrl(gitDir, effectiveCommonDir);
        var commitSha = ResolveHeadCommitSha(gitDir, effectiveCommonDir);

        var fingerprint = fallbackFingerprint;
        if (!hadEnumerationError &&
            commitSha is not null &&
            TryGetCleanGitIndexTicks(gitDir, maxManifestTicks, out var indexTicks))
        {
            fingerprint = $"git:{commitSha}:{indexTicks}:{namesAndMtimesHash}";
        }

        return new ScoopBucketInfo(
            bucketName,
            safeBucketDir,
            manifestDir,
            originUrl,
            fingerprint,
            manifestCount,
            lastModifiedUtc,
            IsGitRepository: true);
    }

    private static (int Count, long MaxWriteTicksUtc, string ContentHashHex, bool HadError) InspectManifestDirectory(string manifestDir)
    {
        var items = new List<(string Name, long WriteTicksUtc, long ByteLength)>();
        long maxTicks = 0;
        var hadError = false;

        try
        {
            foreach (var file in Directory.EnumerateFiles(manifestDir, "*.json", SearchOption.TopDirectoryOnly))
            {
                var info = new FileInfo(file);
                var ticks = info.LastWriteTimeUtc.Ticks;
                if (ticks > maxTicks)
                {
                    maxTicks = ticks;
                }

                items.Add((info.Name, ticks, info.Length));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            hadError = true;
        }

        items.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (name, ticks, length) in items)
        {
            var record = string.Create(CultureInfo.InvariantCulture, $"{name}\n{ticks}\n{length}\n");
            hasher.AppendData(Encoding.UTF8.GetBytes(record));
        }

        var digest = hasher.GetHashAndReset();
        var shortHex = Convert.ToHexStringLower(digest.AsSpan(0, 8));
        return (items.Count, maxTicks, shortHex, hadError);
    }

    private static (string? GitDir, string? CommonDir) LocateGitDirectories(string safeBucketDir)
    {
        var dotGitPath = Path.Combine(safeBucketDir, ".git");
        if (Directory.Exists(dotGitPath))
        {
            var commonFromDir = TryResolveCommonDir(dotGitPath);
            return (dotGitPath, commonFromDir);
        }

        if (!File.Exists(dotGitPath))
        {
            return (null, null);
        }

        var content = TryReadTrimmedSmallFile(dotGitPath, MaxSmallGitFileBytes);
        if (string.IsNullOrWhiteSpace(content) ||
            !content.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase))
        {
            return (null, null);
        }

        var rawGitDir = content["gitdir:".Length..].Trim();
        var combinedGitDir = Path.IsPathRooted(rawGitDir)
            ? rawGitDir
            : Path.Combine(safeBucketDir, rawGitDir);

        if (!LocalPathGuard.TryNormalizeLocalPath(combinedGitDir, out var safeGitDir) ||
            !Directory.Exists(safeGitDir))
        {
            return (null, null);
        }

        var commonDir = TryResolveCommonDir(safeGitDir);
        return (safeGitDir, commonDir);
    }

    private static string? TryResolveCommonDir(string gitDir)
    {
        var commonDirFile = Path.Combine(gitDir, "commondir");
        if (!File.Exists(commonDirFile))
        {
            return null;
        }

        var rawCommon = TryReadTrimmedSmallFile(commonDirFile, MaxSmallGitFileBytes);
        if (string.IsNullOrWhiteSpace(rawCommon))
        {
            return null;
        }

        var combined = Path.IsPathRooted(rawCommon)
            ? rawCommon
            : Path.Combine(gitDir, rawCommon);

        return LocalPathGuard.TryNormalizeLocalPath(combined, out var safeCommonDir) &&
               Directory.Exists(safeCommonDir)
            ? safeCommonDir
            : null;
    }

    private static string? ResolveHeadCommitSha(string gitDir, string commonDir)
    {
        var headFile = Path.Combine(gitDir, "HEAD");
        if (!File.Exists(headFile))
        {
            return null;
        }

        var headText = TryReadTrimmedSmallFile(headFile, MaxSmallGitFileBytes);
        if (string.IsNullOrWhiteSpace(headText))
        {
            return null;
        }

        if (headText.StartsWith("ref:", StringComparison.OrdinalIgnoreCase))
        {
            var refPath = headText["ref:".Length..].Trim();
            if (string.IsNullOrWhiteSpace(refPath) ||
                refPath.Contains("..", StringComparison.Ordinal) ||
                refPath.Contains('\\', StringComparison.Ordinal) ||
                Path.IsPathRooted(refPath))
            {
                return null;
            }

            var relativeOsPath = refPath.Replace('/', Path.DirectorySeparatorChar);
            var localRefCandidate = Path.Combine(gitDir, relativeOsPath);
            if (TryReadShaFromRefFile(localRefCandidate, out var localSha))
            {
                return localSha;
            }

            if (!string.Equals(gitDir, commonDir, StringComparison.OrdinalIgnoreCase))
            {
                var commonRefCandidate = Path.Combine(commonDir, relativeOsPath);
                if (TryReadShaFromRefFile(commonRefCandidate, out var commonSha))
                {
                    return commonSha;
                }
            }

            return TryReadShaFromPackedRefs(Path.Combine(commonDir, "packed-refs"), refPath);
        }

        return IsFortyHexSha(headText) ? headText.ToLowerInvariant() : null;
    }

    private static bool TryReadShaFromRefFile(string refFilePath, out string? sha)
    {
        sha = null;
        if (!LocalPathGuard.IsSafeLocalPath(refFilePath) || !File.Exists(refFilePath))
        {
            return false;
        }

        var text = TryReadTrimmedSmallFile(refFilePath, MaxSmallGitFileBytes);
        if (text is not null && IsFortyHexSha(text))
        {
            sha = text.ToLowerInvariant();
            return true;
        }

        return false;
    }

    private static string? TryReadShaFromPackedRefs(string packedRefsPath, string targetRef)
    {
        if (!LocalPathGuard.IsSafeLocalPath(packedRefsPath) || !File.Exists(packedRefsPath))
        {
            return null;
        }

        try
        {
            if (!AtomicFileWriter.TryReadBoundedBytesShared(packedRefsPath, MaxPackedRefsBytes, out var bytes))
            {
                return null;
            }

            var content = Encoding.UTF8.GetString(bytes);
            foreach (var rawLine in content.Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line[0] == '#' || line[0] == '^')
                {
                    continue;
                }

                var spaceIndex = line.IndexOf(' ');
                if (spaceIndex != 40)
                {
                    continue;
                }

                var shaCandidate = line[..40];
                var refName = line[(spaceIndex + 1)..].Trim();
                if (string.Equals(refName, targetRef, StringComparison.Ordinal) &&
                    IsFortyHexSha(shaCandidate))
                {
                    return shaCandidate.ToLowerInvariant();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }

        return null;
    }

    private static IEnumerable<string> ReadLogicalConfigLines(string content)
    {
        StringBuilder? pending = null;
        foreach (var rawSegment in content.Split('\n'))
        {
            var line = rawSegment.TrimEnd('\r');
            if (pending is null)
            {
                var trimmedStart = line.AsSpan().TrimStart();
                if (trimmedStart.IsEmpty || trimmedStart[0] is '#' or ';')
                {
                    continue;
                }
            }

            if (HasOddTrailingBackslashes(line))
            {
                pending ??= new StringBuilder();
                pending.Append(line.AsSpan(0, line.Length - 1));
                continue;
            }

            if (pending is not null)
            {
                pending.Append(line);
                yield return pending.ToString();
                pending = null;
            }
            else
            {
                yield return line;
            }
        }

        if (pending is not null)
        {
            yield return pending.ToString();
        }
    }

    private static bool HasOddTrailingBackslashes(ReadOnlySpan<char> line)
    {
        var count = 0;
        for (var i = line.Length - 1; i >= 0 && line[i] == '\\'; i--)
        {
            count++;
        }

        return (count & 1) == 1;
    }

    private static string? ReadOriginRemoteUrl(string gitDir, string commonDir)
    {
        var configPath = Path.Combine(commonDir, "config");
        if (!File.Exists(configPath))
        {
            configPath = Path.Combine(gitDir, "config");
        }

        if (!LocalPathGuard.IsSafeLocalPath(configPath) || !File.Exists(configPath))
        {
            return null;
        }

        try
        {
            if (!AtomicFileWriter.TryReadBoundedBytesShared(configPath, MaxConfigBytes, out var bytes))
            {
                return null;
            }

            var content = Encoding.UTF8.GetString(bytes);
            var inOriginSection = false;
            foreach (var rawLine in ReadLogicalConfigLines(content))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line[0] == '#' || line[0] == ';')
                {
                    continue;
                }

                if (line.StartsWith('[') && line.EndsWith(']'))
                {
                    inOriginSection = string.Equals(line, "[remote \"origin\"]", StringComparison.OrdinalIgnoreCase);
                    continue;
                }

                if (!inOriginSection)
                {
                    continue;
                }

                var equalsIndex = line.IndexOf('=');
                if (equalsIndex <= 0)
                {
                    continue;
                }

                var key = line[..equalsIndex].Trim();
                if (string.Equals(key, "url", StringComparison.OrdinalIgnoreCase))
                {
                    return ParseGitConfigValue(line[(equalsIndex + 1)..]);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }

        return null;
    }

    internal static string? ParseGitConfigValue(string rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return null;
        }

        var span = rawValue.AsSpan().TrimStart();
        var builder = new StringBuilder(span.Length);
        var inQuotes = false;
        var trailingUnquotedLength = 0;

        for (var i = 0; i < span.Length; i++)
        {
            if (inQuotes)
            {
                if (!TryAppendQuotedChar(span, ref i, builder, out inQuotes, ref trailingUnquotedLength))
                {
                    return null;
                }

                continue;
            }

            var ch = span[i];
            if (ch is '#' or ';')
            {
                break;
            }

            if (ch == '"')
            {
                inQuotes = true;
                continue;
            }

            builder.Append(ch);
            if (!char.IsWhiteSpace(ch))
            {
                trailingUnquotedLength = builder.Length;
            }
        }

        if (inQuotes)
        {
            return null;
        }

        builder.Length = trailingUnquotedLength;
        return builder.Length == 0 ? null : builder.ToString();
    }

    private static bool TryAppendQuotedChar(
        ReadOnlySpan<char> span,
        ref int index,
        StringBuilder builder,
        out bool stillInQuotes,
        ref int trailingUnquotedLength)
    {
        var ch = span[index];
        if (ch == '"')
        {
            stillInQuotes = false;
            trailingUnquotedLength = builder.Length;
            return true;
        }

        stillInQuotes = true;
        if (ch != '\\')
        {
            builder.Append(ch);
            return true;
        }

        if (index + 1 >= span.Length)
        {
            return false;
        }

        var decoded = span[++index] switch
        {
            '"' => '"',
            '\\' => '\\',
            'n' => '\n',
            't' => '\t',
            'b' => '\b',
            _ => '\0',
        };
        if (decoded == '\0')
        {
            return false;
        }

        builder.Append(decoded);
        return true;
    }

    private static bool TryGetCleanGitIndexTicks(string gitDir, long maxManifestTicksUtc, out long indexTicks)
    {
        indexTicks = 0;
        var indexPath = Path.Combine(gitDir, "index");
        if (!File.Exists(indexPath))
        {
            return false;
        }

        try
        {
            indexTicks = File.GetLastWriteTimeUtc(indexPath).Ticks;
            return maxManifestTicksUtc <= indexTicks;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            indexTicks = 0;
            return false;
        }
    }

    private static string? TryReadTrimmedSmallFile(string path, int maxBytes)
    {
        if (!LocalPathGuard.IsSafeLocalPath(path))
        {
            return null;
        }

        try
        {
            if (!AtomicFileWriter.TryReadBoundedBytesShared(path, maxBytes, out var bytes))
            {
                return null;
            }

            return Encoding.UTF8.GetString(bytes).Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool IsFortyHexSha(string candidate)
        => candidate.Length == 40 && candidate.All(Uri.IsHexDigit);
}
