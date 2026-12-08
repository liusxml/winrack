using System.Text.Json;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Scoop.Models;

namespace ChonkyBird.WinRack.Core.Scoop.Scanner;

/// <summary>
/// Resolves an installed Scoop app's active version cleanly from its <c>current</c> NTFS junction,
/// falling back to <c>manifest.json</c> or the highest sibling version directory when unlinked.
/// </summary>
public static class JunctionVersionResolver
{
    private const int MaxManifestBytes = 1024 * 1024;
    private const string NtNamespacePrefix = @"\??\";

    /// <summary>
    /// Resolves the active version directory name for a Scoop app directory (<c>apps\&lt;name&gt;</c>).
    /// </summary>
    /// <param name="appDirectory">Full path to <c>apps\&lt;name&gt;</c>.</param>
    /// <returns>Resolved version identifier, or <see langword="null"/> if no version can be identified.</returns>
    public static string? ResolveCurrentVersion(string appDirectory)
    {
        if (!LocalPathGuard.TryNormalizeLocalPath(appDirectory, out var safeAppDir) ||
            !Directory.Exists(safeAppDir))
        {
            return null;
        }

        var currentDir = Path.Combine(safeAppDir, "current");
        if (Directory.Exists(currentDir))
        {
            var junctionVersion = TryResolveFromJunctionTarget(safeAppDir, currentDir);
            if (!string.IsNullOrWhiteSpace(junctionVersion))
            {
                return junctionVersion;
            }

            var manifestVersion = TryReadManifestVersion(Path.Combine(currentDir, "manifest.json"));
            if (!string.IsNullOrWhiteSpace(manifestVersion))
            {
                return manifestVersion;
            }
        }

        return TryResolveHighestSiblingDirectory(safeAppDir);
    }

    private static string? TryResolveFromJunctionTarget(string safeAppDir, string currentDir)
    {
        try
        {
            var dirInfo = new DirectoryInfo(currentDir);
            var rawTarget = dirInfo.LinkTarget;
            if (string.IsNullOrWhiteSpace(rawTarget))
            {
                var resolved = dirInfo.ResolveLinkTarget(returnFinalTarget: false);
                rawTarget = resolved?.FullName;
            }

            if (string.IsNullOrWhiteSpace(rawTarget))
            {
                return null;
            }

            var candidate = rawTarget.StartsWith(NtNamespacePrefix, StringComparison.Ordinal)
                ? rawTarget[NtNamespacePrefix.Length..]
                : rawTarget;

            var combined = Path.IsPathRooted(candidate)
                ? candidate
                : Path.Combine(safeAppDir, candidate);

            if (!LocalPathGuard.TryNormalizeLocalPath(combined, out var safeTarget))
            {
                return null;
            }

            var leaf = Path.GetFileName(safeTarget.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            return string.IsNullOrWhiteSpace(leaf) || string.Equals(leaf, "current", StringComparison.OrdinalIgnoreCase)
                ? null
                : leaf;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    private static string? TryReadManifestVersion(string manifestPath)
    {
        if (!LocalPathGuard.IsSafeLocalPath(manifestPath) || !File.Exists(manifestPath))
        {
            return null;
        }

        try
        {
            if (!AtomicFileWriter.TryReadBoundedBytesShared(manifestPath, MaxManifestBytes, out var bytes))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });

            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("version", out var versionProp) &&
                versionProp.ValueKind == JsonValueKind.String)
            {
                var version = versionProp.GetString();
                return string.IsNullOrWhiteSpace(version) ? null : version.Trim();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or JsonException)
        {
            return null;
        }

        return null;
    }

    private static string? TryResolveHighestSiblingDirectory(string safeAppDir)
    {
        try
        {
            string? bestVersion = null;
            foreach (var subDir in Directory.EnumerateDirectories(safeAppDir))
            {
                var name = Path.GetFileName(subDir);
                if (string.IsNullOrWhiteSpace(name) ||
                    string.Equals(name, "current", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (bestVersion is null || ScoopVersionComparer.Instance.Compare(name, bestVersion) > 0)
                {
                    bestVersion = name;
                }
            }

            return bestVersion;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
