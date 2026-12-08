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

    private static readonly JsonDocumentOptions LenientJsonOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly string[] Arm64Priority = ["arm64", "64bit", "32bit"];
    private static readonly string[] X64Priority = ["64bit", "32bit", "arm64"];
    private static readonly string[] X86Priority = ["32bit", "64bit", "arm64"];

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

            using var doc = JsonDocument.Parse(bytes, LenientJsonOptions);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            return ParseManifestElement(doc.RootElement, preferredArchitecture);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads optional installation metadata from Scoop's <c>install.json</c>.
    /// </summary>
    /// <param name="installJsonPath">Full path to <c>install.json</c>.</param>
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

            return JsonSerializer.Deserialize(bytes, ScoopJsonContext.Default.ScoopInstallMetadataDto);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or JsonException)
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

        var archOrder = BuildArchitecturePriority(preferredArchitecture);
        var architectures = new List<string>();
        var shortcuts = new List<ScoopShortcutSpec>();
        var binEntries = new List<string>();

        if (root.TryGetProperty("architecture", out var archObject) && archObject.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in archObject.EnumerateObject())
            {
                architectures.Add(prop.Name);
            }

            foreach (var archKey in archOrder)
            {
                if (TryGetObjectPropertyIgnoreCase(archObject, archKey, out var archBlock) &&
                    archBlock.ValueKind == JsonValueKind.Object)
                {
                    ExtractShortcuts(archBlock, shortcuts);
                    ExtractBinEntries(archBlock, binEntries);
                }
            }
        }

        ExtractShortcuts(root, shortcuts);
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
            foreach (var file in Directory.EnumerateFiles(safeCurrentDir, "*.exe", SearchOption.AllDirectories))
            {
                if (IsUninstallOrSetupExecutable(file))
                {
                    continue;
                }

                candidates.Add(Path.GetRelativePath(safeCurrentDir, file));
            }

            candidates.Sort(StringComparer.OrdinalIgnoreCase);

            if (candidates.Count == 1)
            {
                var fullPath = Path.Combine(safeCurrentDir, candidates[0]);
                return new ScoopPrimaryExecutableResolution(fullPath, candidates, IsAmbiguous: false);
            }

            if (candidates.Count > 1)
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

    private static string[] BuildArchitecturePriority(string? preferredArchitecture)
    {
        if (string.Equals(preferredArchitecture, "arm64", StringComparison.OrdinalIgnoreCase))
        {
            return Arm64Priority;
        }

        if (string.Equals(preferredArchitecture, "32bit", StringComparison.OrdinalIgnoreCase))
        {
            return X86Priority;
        }

        if (string.Equals(preferredArchitecture, "64bit", StringComparison.OrdinalIgnoreCase))
        {
            return X64Priority;
        }

        return RuntimeInformation.OSArchitecture == Architecture.Arm64 ? Arm64Priority : X64Priority;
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
