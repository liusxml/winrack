using System.Runtime.InteropServices;
using System.Text.Json;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Scoop.Models;

namespace ChonkyBird.WinRack.Core.Scoop.Scanner;

/// <summary>
/// Parses Scoop v0.6.0 and legacy <c>manifest.json</c> / <c>install.json</c> files without runtime reflection,
/// and resolves primary desktop executables while excluding installer/uninstaller binaries.
/// </summary>
public static class ManifestReader
{
    private const int MaxManifestBytes = 4 * 1024 * 1024;
    private const int MaxInstallMetadataBytes = 512 * 1024;
    private const int MaxExecutableScanDepth = 16;

    private static readonly JsonDocumentOptions LenientJsonOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>
    /// Reads and parses a Scoop <c>manifest.json</c> file into a normalized <see cref="ScoopManifestData"/>.
    /// </summary>
    /// <param name="manifestPath">Full path to <c>manifest.json</c>.</param>
    /// <param name="preferredArchitecture">Optional Scoop architecture token (<c>64bit</c>, <c>arm64</c>, <c>32bit</c>).</param>
    /// <returns>Parsed manifest metadata, or <see langword="null"/> when unreadable or invalid JSON.</returns>
    public static ScoopManifestData? TryReadManifest(string manifestPath, string? preferredArchitecture = null)
    {
        if (!LocalPathGuard.TryNormalizeLocalPath(manifestPath, out var safePath) || !File.Exists(safePath))
        {
            return null;
        }

        try
        {
            if (!AtomicFileWriter.TryReadBoundedBytesShared(safePath, MaxManifestBytes, out var bytes))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(AtomicFileWriter.StripUtf8Bom(bytes), LenientJsonOptions);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            return ParseManifestElement(doc.RootElement, preferredArchitecture);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Resolves the preferred installed Scoop manifest file path (<c>scoop-manifest.json</c> before <c>manifest.json</c>).
    /// </summary>
    /// <param name="activeDirectory">Installed app's active directory (<c>current</c> or version folder).</param>
    /// <returns>Existing local manifest file path, or <see langword="null"/> if none found.</returns>
    internal static string? ResolveInstalledManifestPath(string activeDirectory)
        => ResolveFirstExistingFile(activeDirectory, "scoop-manifest.json", "manifest.json");

    /// <summary>
    /// Resolves the preferred installed Scoop metadata file path (<c>scoop-install.json</c> before <c>install.json</c>).
    /// </summary>
    /// <param name="activeDirectory">Installed app's active directory (<c>current</c> or version folder).</param>
    /// <returns>Existing local install metadata file path, or <see langword="null"/> if none found.</returns>
    internal static string? ResolveInstalledMetadataPath(string activeDirectory)
        => ResolveFirstExistingFile(activeDirectory, "scoop-install.json", "install.json");

    /// <summary>
    /// Reads optional installation metadata from Scoop's <c>scoop-install.json</c> or <c>install.json</c>.
    /// </summary>
    /// <param name="installJsonPath">Full path to install metadata JSON.</param>
    /// <returns>Parsed install metadata, or <see langword="null"/> when missing or unreadable.</returns>
    internal static ScoopInstallMetadataDto? TryReadInstallMetadata(string installJsonPath)
    {
        if (!LocalPathGuard.TryNormalizeLocalPath(installJsonPath, out var safePath) || !File.Exists(safePath))
        {
            return null;
        }

        try
        {
            if (!AtomicFileWriter.TryReadBoundedBytesShared(safePath, MaxInstallMetadataBytes, out var bytes))
            {
                return null;
            }

            return JsonSerializer.Deserialize(
                AtomicFileWriter.StripUtf8Bom(bytes).Span,
                ScoopJsonContext.Default.ScoopInstallMetadataDto);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Resolves the primary desktop executable path inside <paramref name="currentDirectory"/> according to
    /// WinRack's 3-tier <c>shortcuts -> bin -> .exe</c> precedence while ignoring uninstaller/setup stubs.
    /// </summary>
    /// <param name="currentDirectory">Path to the installed app's <c>current</c> (or active version) directory.</param>
    /// <param name="manifest">Parsed manifest metadata for the app.</param>
    /// <returns>A <see cref="ScoopPrimaryExecutableResolution"/> describing unambiguous or ambiguous targets.</returns>
    public static ScoopPrimaryExecutableResolution ResolvePrimaryExecutable(
        string currentDirectory,
        ScoopManifestData? manifest)
    {
        if (!LocalPathGuard.TryNormalizeLocalPath(currentDirectory, out var safeCurrentDir) ||
            !Directory.Exists(safeCurrentDir))
        {
            return new ScoopPrimaryExecutableResolution(null, [], IsAmbiguous: false);
        }

        if (manifest is not null)
        {
            foreach (var shortcut in manifest.Shortcuts)
            {
                if (TryResolveConfinedFile(safeCurrentDir, shortcut.Target, out var shortcutFullPath) &&
                    !IsUninstallOrSetupExecutable(shortcutFullPath))
                {
                    var rel = Path.GetRelativePath(safeCurrentDir, shortcutFullPath);
                    return new ScoopPrimaryExecutableResolution(shortcutFullPath, [rel], IsAmbiguous: false);
                }
            }

            foreach (var binEntry in manifest.BinEntries)
            {
                if (!binEntry.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                    IsUninstallOrSetupExecutable(binEntry))
                {
                    continue;
                }

                if (TryResolveConfinedFile(safeCurrentDir, binEntry, out var binFullPath))
                {
                    var rel = Path.GetRelativePath(safeCurrentDir, binFullPath);
                    return new ScoopPrimaryExecutableResolution(binFullPath, [rel], IsAmbiguous: false);
                }
            }
        }

        return ScanDirectoryExecutables(safeCurrentDir);
    }

    /// <summary>
    /// Returns <see langword="true"/> if an executable path represents an uninstaller or setup bootstrapper
    /// that should be ignored when auto-selecting a desktop launcher target.
    /// </summary>
    /// <param name="executablePathOrName">Executable file name or path.</param>
    /// <returns><see langword="true"/> for uninstaller/setup executables; otherwise <see langword="false"/>.</returns>
    public static bool IsUninstallOrSetupExecutable(string? executablePathOrName)
    {
        if (string.IsNullOrWhiteSpace(executablePathOrName))
        {
            return false;
        }

        var fileName = Path.GetFileName(executablePathOrName.Trim());
        return fileName.StartsWith("unins", StringComparison.OrdinalIgnoreCase) ||
               fileName.Contains("uninstall", StringComparison.OrdinalIgnoreCase) ||
               fileName.Contains("setup", StringComparison.OrdinalIgnoreCase);
    }

    private static ScoopManifestData ParseManifestElement(JsonElement root, string? preferredArchitecture)
    {
        var version = ReadStringProperty(root, "version") ?? string.Empty;
        var description = ReadStringProperty(root, "description") ?? string.Empty;
        var homepage = ReadStringProperty(root, "homepage") ?? string.Empty;
        var license = ReadLicense(root);
        var notes = ReadNotes(root);

        var selectedArchKey = GetSelectedArchitectureKey(preferredArchitecture);
        JsonElement? selectedArchBlock = null;
        var architectures = new List<string>();
        var shortcuts = new List<ScoopShortcutSpec>();
        var binEntries = new List<string>();

        if (root.TryGetProperty("architecture", out var archObject) && archObject.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in archObject.EnumerateObject())
            {
                architectures.Add(prop.Name);
            }

            if (TryGetObjectPropertyIgnoreCase(archObject, selectedArchKey, out var archBlock) &&
                archBlock.ValueKind == JsonValueKind.Object)
            {
                selectedArchBlock = archBlock;
            }
        }

        if (selectedArchBlock is { } blockForShortcuts)
        {
            ExtractShortcuts(blockForShortcuts, shortcuts);
        }

        ExtractShortcuts(root, shortcuts);

        if (selectedArchBlock is { } blockForBin)
        {
            ExtractBinEntries(blockForBin, binEntries);
        }

        ExtractBinEntries(root, binEntries);

        return new ScoopManifestData(
            version,
            description,
            homepage,
            license,
            binEntries,
            shortcuts,
            notes,
            architectures);
    }

    private static ScoopPrimaryExecutableResolution ScanDirectoryExecutables(string safeCurrentDir)
    {
        try
        {
            var candidates = new List<string>();
            var pendingDirs = new Queue<(string DirPath, int Depth)>();
            var truncatedByDepth = false;
            pendingDirs.Enqueue((safeCurrentDir, 0));

            while (pendingDirs.TryDequeue(out var current))
            {
                foreach (var file in Directory.EnumerateFiles(current.DirPath, "*.exe", SearchOption.TopDirectoryOnly)
                             .Where(static file => !IsUninstallOrSetupExecutable(file)))
                {
                    candidates.Add(Path.GetRelativePath(safeCurrentDir, file));
                }

                if (current.Depth >= MaxExecutableScanDepth)
                {
                    if (Directory.EnumerateDirectories(current.DirPath, "*", SearchOption.TopDirectoryOnly)
                        .Any(static subDir => (File.GetAttributes(subDir) & FileAttributes.ReparsePoint) == 0))
                    {
                        truncatedByDepth = true;
                    }

                    continue;
                }

                foreach (var subDir in Directory.EnumerateDirectories(current.DirPath, "*", SearchOption.TopDirectoryOnly)
                             .Where(static subDir => (File.GetAttributes(subDir) & FileAttributes.ReparsePoint) == 0))
                {
                    pendingDirs.Enqueue((subDir, current.Depth + 1));
                }
            }

            candidates.Sort(StringComparer.OrdinalIgnoreCase);

            if (candidates.Count == 1 && !truncatedByDepth)
            {
                var fullPath = Path.Combine(safeCurrentDir, candidates[0]);
                return new ScoopPrimaryExecutableResolution(fullPath, candidates, IsAmbiguous: false);
            }

            if (candidates.Count > 1 || (candidates.Count == 1 && truncatedByDepth))
            {
                return new ScoopPrimaryExecutableResolution(null, candidates, IsAmbiguous: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new ScoopPrimaryExecutableResolution(null, [], IsAmbiguous: false);
        }

        return new ScoopPrimaryExecutableResolution(null, [], IsAmbiguous: false);
    }

    private static bool TryResolveConfinedFile(string safeBaseDir, string? relativeTarget, out string resolvedFullPath)
    {
        resolvedFullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(relativeTarget))
        {
            return false;
        }

        var trimmed = relativeTarget.Trim().Trim('"');
        if (Path.IsPathRooted(trimmed))
        {
            return false;
        }

        try
        {
            var baseWithSep = Path.EndsInDirectorySeparator(safeBaseDir)
                ? safeBaseDir
                : safeBaseDir + Path.DirectorySeparatorChar;
            var candidate = Path.GetFullPath(Path.Combine(safeBaseDir, trimmed));
            if (!candidate.StartsWith(baseWithSep, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!LocalPathGuard.IsSafeLocalPath(candidate) || !File.Exists(candidate))
            {
                return false;
            }

            resolvedFullPath = candidate;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static string? ResolveFirstExistingFile(string directory, string primaryFileName, string fallbackFileName)
    {
        if (!LocalPathGuard.TryNormalizeLocalPath(directory, out var safeDir))
        {
            return null;
        }

        var primary = Path.Combine(safeDir, primaryFileName);
        if (LocalPathGuard.IsSafeLocalPath(primary) && File.Exists(primary))
        {
            return primary;
        }

        var fallback = Path.Combine(safeDir, fallbackFileName);
        return LocalPathGuard.IsSafeLocalPath(fallback) && File.Exists(fallback) ? fallback : null;
    }

    private static string GetSelectedArchitectureKey(string? preferredArchitecture)
    {
        if (!string.IsNullOrWhiteSpace(preferredArchitecture))
        {
            return preferredArchitecture.Trim();
        }

        return RuntimeInformation.OSArchitecture switch
        {
            Architecture.Arm64 => "arm64",
            Architecture.X86 => "32bit",
            _ => "64bit",
        };
    }

    private static string? ReadStringProperty(JsonElement obj, string propertyName)
    {
        if (obj.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString();
        }

        return null;
    }

    private static string ReadLicense(JsonElement root)
    {
        if (!root.TryGetProperty("license", out var prop))
        {
            return string.Empty;
        }

        if (prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString() ?? string.Empty;
        }

        if (prop.ValueKind == JsonValueKind.Object)
        {
            return ReadStringProperty(prop, "identifier") ?? string.Empty;
        }

        return string.Empty;
    }

    private static List<string> ReadNotes(JsonElement root)
    {
        var result = new List<string>();
        if (!root.TryGetProperty("notes", out var prop))
        {
            return result;
        }

        if (prop.ValueKind == JsonValueKind.String)
        {
            var single = prop.GetString();
            if (single is not null)
            {
                result.Add(single);
            }
        }
        else if (prop.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in prop.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var text = item.GetString();
                    if (text is not null)
                    {
                        result.Add(text);
                    }
                }
            }
        }

        return result;
    }

    private static void ExtractShortcuts(JsonElement container, List<ScoopShortcutSpec> destination)
    {
        if (!container.TryGetProperty("shortcuts", out var shortcutsElement) ||
            shortcutsElement.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var entry in shortcutsElement.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Array || entry.GetArrayLength() == 0)
            {
                continue;
            }

            var target = entry[0].ValueKind == JsonValueKind.String ? entry[0].GetString() : null;
            if (string.IsNullOrWhiteSpace(target))
            {
                continue;
            }

            var name = entry.GetArrayLength() > 1 && entry[1].ValueKind == JsonValueKind.String
                ? entry[1].GetString()
                : null;
            var args = entry.GetArrayLength() > 2 && entry[2].ValueKind == JsonValueKind.String
                ? entry[2].GetString()
                : null;
            var icon = entry.GetArrayLength() > 3 && entry[3].ValueKind == JsonValueKind.String
                ? entry[3].GetString()
                : null;

            destination.Add(new ScoopShortcutSpec(target, name, args, icon));
        }
    }

    private static void ExtractBinEntries(JsonElement container, List<string> destination)
    {
        if (!container.TryGetProperty("bin", out var binElement))
        {
            return;
        }

        if (binElement.ValueKind == JsonValueKind.String)
        {
            var value = binElement.GetString();
            if (!string.IsNullOrWhiteSpace(value))
            {
                destination.Add(value);
            }

            return;
        }

        if (binElement.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var item in binElement.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var value = item.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    destination.Add(value);
                }
            }
            else if (item.ValueKind == JsonValueKind.Array && item.GetArrayLength() > 0 &&
                     item[0].ValueKind == JsonValueKind.String)
            {
                var value = item[0].GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    destination.Add(value);
                }
            }
        }
    }

    private static bool TryGetObjectPropertyIgnoreCase(JsonElement obj, string key, out JsonElement value)
    {
        var match = obj.EnumerateObject().FirstOrDefault(p => string.Equals(p.Name, key, StringComparison.OrdinalIgnoreCase));
        if (match.Value.ValueKind != JsonValueKind.Undefined)
        {
            value = match.Value;
            return true;
        }

        value = default;
        return false;
    }
}
