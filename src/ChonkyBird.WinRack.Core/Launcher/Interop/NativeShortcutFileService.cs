using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Text;
using System.Text.Json;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Launcher.Models;

namespace ChonkyBird.WinRack.Core.Launcher.Interop;

/// <summary>
/// Creates and inspects native Windows <c>.lnk</c> Shell links (via source-generated COM wrappers)
/// and <c>.url</c> internet shortcuts, while preserving Scoop <c>current</c> NTFS junctions.
/// </summary>
public sealed class NativeShortcutFileService
{
    private const int MaxUrlFileBytes = 64 * 1024;
    private const int MaxScoopManifestBytes = 256 * 1024;
    private const string AppsFolderClsid = "{4234D49B-0245-4DF3-B780-3893943456E1}";
    private const string AddLaunchFlag = "--add-launch";

    private readonly AtomicFileWriter _atomicFileWriter;

    /// <summary>
    /// Initializes a new instance of <see cref="NativeShortcutFileService"/>.
    /// </summary>
    /// <param name="atomicFileWriter">Optional atomic writer used when persisting <c>.url</c> files.</param>
    public NativeShortcutFileService(AtomicFileWriter? atomicFileWriter = null)
    {
        _atomicFileWriter = atomicFileWriter ?? AtomicFileWriter.Default;
    }

    /// <summary>
    /// Creates or atomically replaces a <c>.lnk</c> or <c>.url</c> shortcut at <paramref name="shortcutFilePath"/>.
    /// </summary>
    /// <param name="shortcutFilePath">Destination shortcut file path (local drive-rooted).</param>
    /// <param name="kind">Shortcut target classification.</param>
    /// <param name="targetPath">Local executable/directory path or HTTP(S) URL target.</param>
    /// <param name="arguments">Optional launch arguments for executable <c>.lnk</c> targets.</param>
    /// <param name="workingDirectory">Optional working directory for <c>.lnk</c> targets.</param>
    /// <param name="iconPath">Optional custom icon path.</param>
    /// <param name="iconIndex">Optional zero-based icon resource index within <paramref name="iconPath"/>.</param>
    /// <param name="description">Optional shortcut description text.</param>
    /// <returns>A <see cref="WinRackResult"/> indicating creation success or structured validation failure.</returns>
    public WinRackResult CreateOrUpdateShortcut(
        string shortcutFilePath,
        ShortcutTargetKind kind,
        string targetPath,
        string? arguments = null,
        string? workingDirectory = null,
        string? iconPath = null,
        int iconIndex = 0,
        string? description = null)
    {
        if (!LocalPathGuard.TryNormalizeLocalPath(shortcutFilePath, out var normalizedShortcutPath))
        {
            return WinRackResult.Fail(WinRackErrorCode.ValidationFailed, "Shortcut output path must be a valid local path.");
        }

        if (!Enum.IsDefined(kind))
        {
            return WinRackResult.Fail(WinRackErrorCode.ValidationFailed, "Unknown shortcut target kind.");
        }

        if (kind == ShortcutTargetKind.Url)
        {
            return CreateOrUpdateUrlShortcut(normalizedShortcutPath, targetPath, iconPath, iconIndex);
        }

        if (IsUnsupportedShellTarget(targetPath))
        {
            return WinRackResult.Fail(
                WinRackErrorCode.UnsupportedShortcutTarget,
                "Shell namespace targets such as shell:AppsFolder are not supported.");
        }

        if (!LocalPathGuard.TryNormalizeLocalPath(targetPath, out var normalizedTargetPath))
        {
            return WinRackResult.Fail(
                WinRackErrorCode.ValidationFailed,
                "Shortcut target path must be a valid local drive-rooted path.");
        }

        string? normalizedWorkingDir = null;
        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            if (!LocalPathGuard.TryNormalizeLocalPath(workingDirectory, out var safeWorkingDir))
            {
                return WinRackResult.Fail(
                    WinRackErrorCode.ValidationFailed,
                    "Working directory must be a valid local drive-rooted path.");
            }

            normalizedWorkingDir = safeWorkingDir;
        }

        string? normalizedIconPath = null;
        if (!string.IsNullOrWhiteSpace(iconPath))
        {
            if (!LocalPathGuard.TryNormalizeLocalPath(iconPath, out var safeIconPath))
            {
                return WinRackResult.Fail(
                    WinRackErrorCode.ValidationFailed,
                    "Icon path must be a valid local drive-rooted path.");
            }

            normalizedIconPath = safeIconPath;
        }

        return CreateOrUpdateShellLink(
            normalizedShortcutPath,
            normalizedTargetPath,
            string.IsNullOrWhiteSpace(arguments) ? null : arguments.Trim(),
            normalizedWorkingDir,
            normalizedIconPath,
            iconIndex,
            string.IsNullOrWhiteSpace(description) ? null : description.Trim());
    }

    /// <summary>
    /// Reads metadata from an existing <c>.lnk</c> or <c>.url</c> file, expanding <c>EXP_SZ_LINK</c> environment
    /// strings, normalizing Scoop versioned targets back to <c>current</c>, and rejecting MSI/UWP shortcuts.
    /// </summary>
    /// <param name="shortcutFilePath">Local path to an existing <c>.lnk</c> or <c>.url</c> file.</param>
    /// <returns>Parsed shortcut metadata or a structured failure.</returns>
    public static WinRackResult<NativeShortcutMetadata> ReadShortcut(string shortcutFilePath)
    {
        if (!LocalPathGuard.TryNormalizeLocalPath(shortcutFilePath, out var normalizedShortcutPath))
        {
            return WinRackResult.Fail<NativeShortcutMetadata>(
                WinRackErrorCode.ValidationFailed,
                "Shortcut file path must be a valid local path.");
        }

        if (!File.Exists(normalizedShortcutPath))
        {
            return WinRackResult.Fail<NativeShortcutMetadata>(
                WinRackErrorCode.ValidationFailed,
                $"Shortcut file '{normalizedShortcutPath}' does not exist.");
        }

        var extension = Path.GetExtension(normalizedShortcutPath);
        if (string.Equals(extension, ".url", StringComparison.OrdinalIgnoreCase))
        {
            return ReadUrlShortcut(normalizedShortcutPath);
        }

        if (string.Equals(extension, ".lnk", StringComparison.OrdinalIgnoreCase))
        {
            return ReadShellLink(normalizedShortcutPath);
        }

        return WinRackResult.Fail<NativeShortcutMetadata>(
            WinRackErrorCode.UnsupportedShortcutTarget,
            $"Unsupported shortcut file extension '{extension}'.");
    }

    /// <summary>
    /// Reads the native <see cref="ShellLinkDataOptions"/> bitmask stored inside a <c>.lnk</c> file.
    /// </summary>
    /// <param name="lnkFilePath">Local path to the <c>.lnk</c> file.</param>
    /// <returns>The stored options bitmask or a structured error.</returns>
    public static WinRackResult<ShellLinkDataOptions> ReadShellLinkFlags(string lnkFilePath)
    {
        if (!LocalPathGuard.TryNormalizeLocalPath(lnkFilePath, out var normalizedPath) || !File.Exists(normalizedPath))
        {
            return WinRackResult.Fail<ShellLinkDataOptions>(
                WinRackErrorCode.ValidationFailed,
                "Shortcut file path does not exist or is invalid.");
        }

        return WithShellLink((_, persistFile, dataList) =>
        {
            var loadHr = persistFile.Load(normalizedPath, ShellLinkConstants.StgmRead);
            if (loadHr < 0)
            {
                return WinRackResult.Fail<ShellLinkDataOptions>(
                    WinRackErrorCode.GeneralError,
                    $"IPersistFile.Load failed with HRESULT 0x{loadHr:X8}.");
            }

            var flagsHr = dataList.GetFlags(out var rawFlags);
            if (flagsHr < 0)
            {
                return WinRackResult.Fail<ShellLinkDataOptions>(
                    WinRackErrorCode.GeneralError,
                    $"IShellLinkDataList.GetFlags failed with HRESULT 0x{flagsHr:X8}.");
            }

            return WinRackResult.Ok((ShellLinkDataOptions)rawFlags);
        });
    }

    /// <summary>
    /// Validates and normalizes an <c>http</c> or <c>https</c> URL target for internet shortcuts.
    /// </summary>
    /// <param name="candidate">Raw URL candidate.</param>
    /// <param name="normalizedUrl">Validated canonical URL string when returning <see langword="true"/>.</param>
    /// <returns><see langword="true"/> if valid and safe; otherwise <see langword="false"/>.</returns>
    public static bool TryValidateHttpUrl(string? candidate, out string normalizedUrl)
    {
        normalizedUrl = string.Empty;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        var trimmed = candidate.Trim();
        if (ContainsLineBreakOrControlChar(trimmed))
        {
            return false;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        normalizedUrl = uri.AbsoluteUri;
        return true;
    }

    /// <summary>
    /// Normalizes a filesystem path targeting a versioned Scoop package folder (<c>...\apps\&lt;name&gt;\&lt;ver&gt;\...</c>)
    /// back to its <c>current</c> NTFS junction when a valid sibling <c>current</c> directory exists.
    /// </summary>
    /// <param name="path">Expanded local path candidate.</param>
    /// <param name="wasNormalized">Receives <see langword="true"/> if a version segment was rewritten to <c>current</c>.</param>
    /// <returns>The normalized path preserving <c>current</c>, or the original path if not a Scoop versioned path.</returns>
    public static string NormalizeScoopVersionedPath(string path, out bool wasNormalized)
    {
        wasNormalized = false;
        if (!LocalPathGuard.TryNormalizeLocalPath(path, out var fullPath))
        {
            return path;
        }

        var trimmed = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (trimmed.Length <= 3)
        {
            return fullPath;
        }

        var segments = trimmed.Split(Path.DirectorySeparatorChar);
        for (var i = 1; i + 2 < segments.Length; i++)
        {
            if (!string.Equals(segments[i], "apps", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var versionSegment = segments[i + 2];
            if (string.Equals(versionSegment, "current", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(segments[i + 1]) ||
                string.IsNullOrWhiteSpace(versionSegment))
            {
                continue;
            }

            var versionDirectory = string.Join(Path.DirectorySeparatorChar, segments[..(i + 3)]);
            var currentDirectory = string.Join(Path.DirectorySeparatorChar, [.. segments[..(i + 2)], "current"]);
            var candidateNormalizedPath = string.Join(
                Path.DirectorySeparatorChar,
                [.. segments[..(i + 2)], "current", .. segments[(i + 3)..]]);
            if (IsVerifiedScoopVersionCurrentPair(versionDirectory, currentDirectory, candidateNormalizedPath))
            {
                wasNormalized = true;
                return candidateNormalizedPath;
            }
        }

        return fullPath;
    }

    /// <summary>
    /// Extracts the raw <c>--add-launch</c> target argument directly from <c>Environment.CommandLine</c>,
    /// preventing drive roots such as <c>"D:\"</c> from being corrupted by backslash-quote escaping rules.
    /// </summary>
    /// <param name="rawCommandLine">Full process command line string.</param>
    /// <param name="targetPath">Extracted target path when returning <see langword="true"/>.</param>
    /// <returns><see langword="true"/> when <c>--add-launch</c> and a non-empty target were found.</returns>
    public static bool TryExtractAddLaunchTarget(string? rawCommandLine, out string targetPath)
    {
        targetPath = string.Empty;
        if (string.IsNullOrWhiteSpace(rawCommandLine))
        {
            return false;
        }

        var span = rawCommandLine.AsSpan();
        var flagIndex = FindCommandLineFlagIndex(span, AddLaunchFlag);
        if (flagIndex < 0)
        {
            return false;
        }

        var remainder = span[(flagIndex + AddLaunchFlag.Length)..].TrimStart();
        if (remainder.IsEmpty)
        {
            return false;
        }

        if (remainder[0] == '"')
        {
            var inner = remainder[1..];
            var closingQuote = inner.IndexOf('"');
            var extracted = (closingQuote >= 0 ? inner[..closingQuote] : inner).Trim().ToString();
            if (string.IsNullOrWhiteSpace(extracted))
            {
                return false;
            }

            targetPath = extracted;
            return true;
        }

        var whitespaceIndex = FindFirstWhitespace(remainder);
        var unquoted = (whitespaceIndex >= 0 ? remainder[..whitespaceIndex] : remainder).Trim().ToString();
        if (string.IsNullOrWhiteSpace(unquoted) || unquoted.StartsWith("--", StringComparison.Ordinal))
        {
            return false;
        }

        targetPath = unquoted;
        return true;
    }

    /// <summary>
    /// Repairs an already-split command-line argument whose trailing <c>\"</c> escape turned a drive root
    /// (such as <c>D:\</c>) into <c>D:"</c>.
    /// </summary>
    /// <param name="rawTarget">Argument string received from standard argv splitting.</param>
    /// <returns>Cleaned local target string.</returns>
    public static string NormalizeAddLaunchTarget(string? rawTarget)
    {
        if (string.IsNullOrWhiteSpace(rawTarget))
        {
            return string.Empty;
        }

        var trimmed = rawTarget.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
        {
            trimmed = trimmed[1..^1].Trim();
        }
        else if (trimmed.Length >= 3 &&
                 char.IsAsciiLetter(trimmed[0]) &&
                 trimmed[1] == ':' &&
                 trimmed[^1] == '"')
        {
            trimmed = $"{trimmed[..^1]}\\";
        }

        return trimmed;
    }

    private WinRackResult CreateOrUpdateUrlShortcut(
        string normalizedShortcutPath,
        string targetPath,
        string? iconPath,
        int iconIndex)
    {
        if (!TryValidateHttpUrl(targetPath, out var validUrl))
        {
            return WinRackResult.Fail(
                WinRackErrorCode.UnsupportedShortcutTarget,
                "Internet shortcuts support only valid http:// or https:// URLs without control characters.");
        }

        var builder = new StringBuilder();
        builder.Append("[InternetShortcut]\r\n");
        builder.Append("URL=").Append(validUrl).Append("\r\n");

        if (!string.IsNullOrWhiteSpace(iconPath))
        {
            if (ContainsLineBreakOrControlChar(iconPath) || !LocalPathGuard.TryNormalizeLocalPath(iconPath, out var safeIcon))
            {
                return WinRackResult.Fail(
                    WinRackErrorCode.ValidationFailed,
                    "Icon path for internet shortcut must be a valid local path.");
            }

            builder.Append("IconFile=").Append(safeIcon).Append("\r\n");
            builder.Append("IconIndex=").Append(iconIndex.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        }

        try
        {
            var directory = Path.GetDirectoryName(normalizedShortcutPath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            _atomicFileWriter.WriteAllTextSync(normalizedShortcutPath, builder.ToString());
            return WinRackResult.Ok();
        }
        catch (IOException ex)
        {
            return WinRackResult.Fail(WinRackErrorCode.GeneralError, ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return WinRackResult.Fail(WinRackErrorCode.GeneralError, ex.Message);
        }
    }

    private static WinRackResult CreateOrUpdateShellLink(
        string normalizedShortcutPath,
        string normalizedTargetPath,
        string? arguments,
        string? workingDirectory,
        string? iconPath,
        int iconIndex,
        string? description)
    {
        var parentDir = Path.GetDirectoryName(normalizedShortcutPath);
        if (string.IsNullOrWhiteSpace(parentDir))
        {
            return WinRackResult.Fail(WinRackErrorCode.ValidationFailed, "Shortcut path has no parent directory.");
        }

        var tempShortcutPath = Path.Combine(
            parentDir,
            $"{Path.GetFileName(normalizedShortcutPath)}.{Guid.NewGuid():N}.tmp.lnk");
        var moved = false;

        try
        {
            Directory.CreateDirectory(parentDir);
            var saveResult = WithShellLink((shellLink, persistFile, dataList) =>
            {
                var setPathHr = shellLink.SetPath(normalizedTargetPath);
                if (setPathHr < 0)
                {
                    return WinRackResult.Fail(
                        WinRackErrorCode.GeneralError,
                        $"IShellLinkW.SetPath failed with HRESULT 0x{setPathHr:X8}.");
                }

                if (arguments is not null && shellLink.SetArguments(arguments) is var argHr and < 0)
                {
                    return WinRackResult.Fail(WinRackErrorCode.GeneralError, $"SetArguments failed: 0x{argHr:X8}.");
                }

                if (workingDirectory is not null && shellLink.SetWorkingDirectory(workingDirectory) is var wdHr and < 0)
                {
                    return WinRackResult.Fail(WinRackErrorCode.GeneralError, $"SetWorkingDirectory failed: 0x{wdHr:X8}.");
                }

                if (iconPath is not null && shellLink.SetIconLocation(iconPath, iconIndex) is var iconHr and < 0)
                {
                    return WinRackResult.Fail(WinRackErrorCode.GeneralError, $"SetIconLocation failed: 0x{iconHr:X8}.");
                }

                if (description is not null && shellLink.SetDescription(description) is var descHr and < 0)
                {
                    return WinRackResult.Fail(WinRackErrorCode.GeneralError, $"SetDescription failed: 0x{descHr:X8}.");
                }

                var reassertHr = ApplyPreservedJunctionFlags(dataList);
                if (reassertHr < 0)
                {
                    return WinRackResult.Fail(
                        WinRackErrorCode.GeneralError,
                        $"IShellLinkDataList.SetFlags failed with HRESULT 0x{reassertHr:X8}.");
                }

                var saveHr = persistFile.Save(tempShortcutPath, 0);
                return saveHr < 0
                    ? WinRackResult.Fail(WinRackErrorCode.GeneralError, $"IPersistFile.Save failed with HRESULT 0x{saveHr:X8}.")
                    : WinRackResult.Ok();
            });

            if (saveResult.IsFailure)
            {
                return saveResult;
            }

            MoveFileWithBackoff(tempShortcutPath, normalizedShortcutPath);
            moved = true;
            return WinRackResult.Ok();
        }
        catch (IOException ex)
        {
            return WinRackResult.Fail(WinRackErrorCode.GeneralError, ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return WinRackResult.Fail(WinRackErrorCode.GeneralError, ex.Message);
        }
        finally
        {
            if (!moved && File.Exists(tempShortcutPath))
            {
                TryDeleteSilent(tempShortcutPath);
            }
        }
    }

    private static int ApplyPreservedJunctionFlags(IShellLinkDataList dataList)
    {
        var getHr = dataList.GetFlags(out var flags);
        if (getHr < 0)
        {
            return getHr;
        }

        flags |= (uint)ShellLinkDataOptions.WinRackPreservedJunction;
        return dataList.SetFlags(flags);
    }

    private static WinRackResult<NativeShortcutMetadata> ReadShellLink(string normalizedShortcutPath)
    {
        return WithShellLink((shellLink, persistFile, dataList) =>
        {
            var loadHr = persistFile.Load(normalizedShortcutPath, ShellLinkConstants.StgmRead);
            if (loadHr < 0)
            {
                return WinRackResult.Fail<NativeShortcutMetadata>(
                    WinRackErrorCode.ConfigCorrupted,
                    $"IPersistFile.Load failed with HRESULT 0x{loadHr:X8}.");
            }

            var flagsHr = dataList.GetFlags(out var rawFlags);
            if (flagsHr < 0)
            {
                return WinRackResult.Fail<NativeShortcutMetadata>(
                    WinRackErrorCode.GeneralError,
                    $"IShellLinkDataList.GetFlags failed with HRESULT 0x{flagsHr:X8}.");
            }

            var flags = (ShellLinkDataOptions)rawFlags;
            if ((flags & ShellLinkDataOptions.HasDarwinId) != 0)
            {
                return WinRackResult.Fail<NativeShortcutMetadata>(
                    WinRackErrorCode.UnsupportedShortcutTarget,
                    "Windows Installer (MSI advertised) shortcuts are not supported.");
            }

            var resolvedTargetResult = ResolveShellLinkTarget(shellLink, dataList, flags);
            if (!resolvedTargetResult.TryGetSuccess(out var resolvedTarget))
            {
                resolvedTargetResult.TryGetFailure(out var failure);
                return WinRackResult.Fail<NativeShortcutMetadata>(
                    failure.Code,
                    failure.Detail,
                    failure.Parameters);
            }

            var normalizedTarget = NormalizeScoopVersionedPath(resolvedTarget.TargetPath, out var wasNormalizedToScoopCurrent);
            if (!LocalPathGuard.TryNormalizeLocalPath(normalizedTarget, out var safeTarget))
            {
                return WinRackResult.Fail<NativeShortcutMetadata>(
                    WinRackErrorCode.UnsupportedShortcutTarget,
                    "Shortcut target must resolve to a local drive-rooted path.");
            }

            var arguments = NullIfWhiteSpace(ReadComPathBuffer(shellLink, ComStringField.Arguments));
            var rawWorkingDir = NullIfWhiteSpace(ReadComPathBuffer(shellLink, ComStringField.WorkingDirectory));
            var workingDir = rawWorkingDir is not null
                ? Environment.ExpandEnvironmentVariables(rawWorkingDir)
                : null;

            var (iconPath, iconIndex) = ReadIconLocation(shellLink, dataList, flags);
            var targetKind = Directory.Exists(safeTarget)
                ? ShortcutTargetKind.Directory
                : ShortcutTargetKind.Executable;

            return WinRackResult.Ok(new NativeShortcutMetadata(
                targetKind,
                safeTarget,
                arguments,
                workingDir,
                iconPath,
                iconIndex,
                resolvedTarget.WasExpandedFromEnvVar,
                wasNormalizedToScoopCurrent));
        });
    }

    private static WinRackResult<(string TargetPath, bool WasExpandedFromEnvVar)> ResolveShellLinkTarget(
        IShellLinkW shellLink,
        IShellLinkDataList dataList,
        ShellLinkDataOptions flags)
    {
        var wasExpanded = false;
        string rawTarget = string.Empty;
        var ignoreExpSz = (flags & ShellLinkDataOptions.DisableLinkPathTracking) != 0;

        if ((flags & ShellLinkDataOptions.HasExpSz) != 0 && !ignoreExpSz)
        {
            rawTarget = ReadExpSzDataBlock(dataList, ShellLinkConstants.ExpSzLinkSignature);
            if (!string.IsNullOrWhiteSpace(rawTarget))
            {
                var expanded = Environment.ExpandEnvironmentVariables(rawTarget);
                wasExpanded = !string.Equals(expanded, rawTarget, StringComparison.Ordinal) || rawTarget.Contains('%');
                rawTarget = expanded;
            }
        }

        if (string.IsNullOrWhiteSpace(rawTarget))
        {
            if (ignoreExpSz && (flags & ShellLinkDataOptions.HasExpSz) != 0)
            {
                rawTarget = TryReadIdListParsingName(shellLink) ?? string.Empty;
            }
            else
            {
                rawTarget = ReadComPathBuffer(shellLink, ComStringField.Path);
                if (!string.IsNullOrWhiteSpace(rawTarget))
                {
                    var expanded = Environment.ExpandEnvironmentVariables(rawTarget);
                    if (!string.Equals(expanded, rawTarget, StringComparison.Ordinal))
                    {
                        wasExpanded = true;
                    }

                    rawTarget = expanded;
                }
            }
        }

        if (IsUnsupportedShellTarget(rawTarget))
        {
            return WinRackResult.Fail<(string, bool)>(
                WinRackErrorCode.UnsupportedShortcutTarget,
                "Shell namespace targets such as shell:AppsFolder are not supported.");
        }

        if (!string.IsNullOrWhiteSpace(rawTarget))
        {
            return WinRackResult.Ok((rawTarget, wasExpanded));
        }

        var idListTarget = TryReadIdListParsingName(shellLink);
        if (IsUnsupportedShellTarget(idListTarget) || string.IsNullOrWhiteSpace(idListTarget))
        {
            return WinRackResult.Fail<(string, bool)>(
                WinRackErrorCode.UnsupportedShortcutTarget,
                "Shell shortcut does not point to a supported local file or folder.");
        }

        return WinRackResult.Ok((idListTarget, wasExpanded));
    }

    private static WinRackResult<NativeShortcutMetadata> ReadUrlShortcut(string normalizedShortcutPath)
    {
        string text;
        try
        {
            using var stream = new FileStream(
                normalizedShortcutPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            if (!TryReadBoundedText(stream, MaxUrlFileBytes, out text))
            {
                return WinRackResult.Fail<NativeShortcutMetadata>(
                    WinRackErrorCode.ValidationFailed,
                    $"Internet shortcut exceeds the {MaxUrlFileBytes}-byte safety limit.");
            }
        }
        catch (IOException ex)
        {
            return WinRackResult.Fail<NativeShortcutMetadata>(WinRackErrorCode.GeneralError, ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return WinRackResult.Fail<NativeShortcutMetadata>(WinRackErrorCode.GeneralError, ex.Message);
        }

        string? rawUrl = null;
        string? iconFile = null;
        var iconIndex = 0;
        var inInternetSection = false;

        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] == ';' || line[0] == '#')
            {
                continue;
            }

            if (line[0] == '[' && line[^1] == ']')
            {
                inInternetSection = string.Equals(line, "[InternetShortcut]", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (!inInternetSection)
            {
                continue;
            }

            var eqIndex = line.IndexOf('=', StringComparison.Ordinal);
            if (eqIndex <= 0)
            {
                continue;
            }

            var key = line[..eqIndex].Trim();
            var value = line[(eqIndex + 1)..].Trim();

            if (string.Equals(key, "URL", StringComparison.OrdinalIgnoreCase))
            {
                rawUrl = value;
            }
            else if (string.Equals(key, "IconFile", StringComparison.OrdinalIgnoreCase))
            {
                iconFile = NullIfWhiteSpace(value);
            }
            else if (string.Equals(key, "IconIndex", StringComparison.OrdinalIgnoreCase) &&
                     int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedIndex))
            {
                iconIndex = parsedIndex;
            }
        }

        if (!TryValidateHttpUrl(rawUrl, out var validUrl))
        {
            return WinRackResult.Fail<NativeShortcutMetadata>(
                WinRackErrorCode.UnsupportedShortcutTarget,
                "Internet shortcut does not contain a valid http:// or https:// URL.");
        }

        return WinRackResult.Ok(new NativeShortcutMetadata(
            ShortcutTargetKind.Url,
            validUrl,
            Arguments: null,
            WorkingDirectory: null,
            IconPath: iconFile,
            IconIndex: iconIndex,
            WasExpandedFromEnvVar: false,
            WasNormalizedToScoopCurrent: false));
    }

    private static (string? IconPath, int IconIndex) ReadIconLocation(
        IShellLinkW shellLink,
        IShellLinkDataList dataList,
        ShellLinkDataOptions flags)
    {
        var (iconPath, iconIndex) = ReadComIconLocation(shellLink);
        if ((flags & ShellLinkDataOptions.HasExpIconSz) != 0)
        {
            var expIcon = ReadExpSzDataBlock(dataList, ShellLinkConstants.ExpSzIconSignature);
            if (!string.IsNullOrWhiteSpace(expIcon))
            {
                iconPath = Environment.ExpandEnvironmentVariables(expIcon);
            }
        }
        else if (!string.IsNullOrWhiteSpace(iconPath))
        {
            iconPath = Environment.ExpandEnvironmentVariables(iconPath);
        }

        return (NullIfWhiteSpace(iconPath), iconIndex);
    }

    private static WinRackResult<T> WithShellLink<T>(
        Func<IShellLinkW, IPersistFile, IShellLinkDataList, WinRackResult<T>> action)
    {
        var initHr = ShellLinkNativeMethods.CoInitializeEx(
            0,
            ShellLinkConstants.CoinitApartmentThreaded | ShellLinkConstants.CoinitDisableOle1Dde);

        if (initHr < 0 && initHr != ShellLinkConstants.RpcEChangedMode)
        {
            return WinRackResult.Fail<T>(
                WinRackErrorCode.GeneralError,
                $"CoInitializeEx failed with HRESULT 0x{initHr:X8}.");
        }

        var shouldUninitialize = initHr is 0 or 1;
        nint pUnknown = 0;
        object? rcw = null;

        try
        {
            var createHr = ShellLinkNativeMethods.CoCreateInstance(
                in ShellLinkConstants.ClsidShellLink,
                0,
                ShellLinkConstants.ClsctxInprocServer,
                in ShellLinkConstants.IidIShellLinkW,
                out pUnknown);

            if (createHr < 0 || pUnknown == 0)
            {
                return WinRackResult.Fail<T>(
                    WinRackErrorCode.GeneralError,
                    $"CoCreateInstance(CLSID_ShellLink) failed with HRESULT 0x{createHr:X8}.");
            }

            rcw = ShellLinkNativeMethods.ComWrappersInstance.GetOrCreateObjectForComInstance(
                pUnknown,
                CreateObjectFlags.UniqueInstance);

            var shellLink = (IShellLinkW)rcw;
            var persistFile = (IPersistFile)rcw;
            var dataList = (IShellLinkDataList)rcw;
            return action(shellLink, persistFile, dataList);
        }
        finally
        {
            if (rcw is ComObject comObject)
            {
                comObject.FinalRelease();
            }

            if (pUnknown != 0)
            {
                Marshal.Release(pUnknown);
            }

            if (shouldUninitialize)
            {
                ShellLinkNativeMethods.CoUninitialize();
            }
        }
    }

    private static WinRackResult WithShellLink(
        Func<IShellLinkW, IPersistFile, IShellLinkDataList, WinRackResult> action)
    {
        var wrapped = WithShellLink<bool>((shellLink, persistFile, dataList) =>
        {
            var result = action(shellLink, persistFile, dataList);
            return result.TryGetFailure(out var failure)
                ? WinRackResult.Fail<bool>(failure.Code, failure.Detail, failure.Parameters)
                : WinRackResult.Ok(true);
        });

        return wrapped.TryGetFailure(out var outerFailure)
            ? WinRackResult.Fail(outerFailure.Code, outerFailure.Detail, outerFailure.Parameters)
            : WinRackResult.Ok();
    }

    private static string ReadComPathBuffer(IShellLinkW shellLink, ComStringField field)
    {
        var bufferPtr = Marshal.AllocHGlobal(ShellLinkConstants.MaxBufferChars * sizeof(char));
        try
        {
            Marshal.WriteInt16(bufferPtr, 0);
            var hr = field switch
            {
                ComStringField.Path => shellLink.GetPath(bufferPtr, ShellLinkConstants.MaxBufferChars, 0, ShellLinkConstants.SlgpRawPath),
                ComStringField.Arguments => shellLink.GetArguments(bufferPtr, ShellLinkConstants.MaxBufferChars),
                ComStringField.WorkingDirectory => shellLink.GetWorkingDirectory(bufferPtr, ShellLinkConstants.MaxBufferChars),
                _ => -1,
            };

            return hr < 0 ? string.Empty : Marshal.PtrToStringUni(bufferPtr) ?? string.Empty;
        }
        finally
        {
            Marshal.FreeHGlobal(bufferPtr);
        }
    }

    private static (string? IconPath, int IconIndex) ReadComIconLocation(IShellLinkW shellLink)
    {
        var bufferPtr = Marshal.AllocHGlobal(ShellLinkConstants.MaxBufferChars * sizeof(char));
        try
        {
            Marshal.WriteInt16(bufferPtr, 0);
            var hr = shellLink.GetIconLocation(bufferPtr, ShellLinkConstants.MaxBufferChars, out var iconIndex);
            if (hr < 0)
            {
                return (null, 0);
            }

            var value = Marshal.PtrToStringUni(bufferPtr);
            return string.IsNullOrEmpty(value) ? (null, iconIndex) : (value, iconIndex);
        }
        finally
        {
            Marshal.FreeHGlobal(bufferPtr);
        }
    }

    private static string ReadExpSzDataBlock(IShellLinkDataList dataList, uint signature)
    {
        nint blockPtr = 0;
        try
        {
            var hr = dataList.CopyDataBlock(signature, out blockPtr);
            if (hr < 0 || blockPtr == 0)
            {
                return string.Empty;
            }

            var cbSize = unchecked((uint)Marshal.ReadInt32(blockPtr, 0));
            if (cbSize < (uint)ShellLinkConstants.ExpSzLinkStructBytes)
            {
                return string.Empty;
            }

            var wideChars = new char[ShellLinkConstants.MaxPathChars];
            Marshal.Copy(nint.Add(blockPtr, ShellLinkConstants.ExpSzUnicodeOffset), wideChars, 0, wideChars.Length);
            var wideNull = Array.IndexOf(wideChars, '\0');
            var wideLength = wideNull >= 0 ? wideNull : wideChars.Length;
            if (wideLength > 0)
            {
                return new string(wideChars, 0, wideLength);
            }

            var ansiBytes = new byte[ShellLinkConstants.MaxPathChars];
            Marshal.Copy(nint.Add(blockPtr, ShellLinkConstants.ExpSzAnsiOffset), ansiBytes, 0, ansiBytes.Length);
            var ansiNull = Array.IndexOf(ansiBytes, (byte)0);
            var ansiLength = ansiNull >= 0 ? ansiNull : ansiBytes.Length;
            return ansiLength == 0
                ? string.Empty
                : Marshal.PtrToStringAnsi(nint.Add(blockPtr, ShellLinkConstants.ExpSzAnsiOffset), ansiLength) ?? string.Empty;
        }
        finally
        {
            if (blockPtr != 0)
            {
                _ = ShellLinkNativeMethods.LocalFree(blockPtr);
            }
        }
    }

    private static string? TryReadIdListParsingName(IShellLinkW shellLink)
    {
        nint pidl = 0;
        nint namePtr = 0;
        try
        {
            if (shellLink.GetIDList(out pidl) < 0 || pidl == 0)
            {
                return null;
            }

            if (ShellLinkNativeMethods.SHGetNameFromIDList(pidl, ShellLinkConstants.SigdnDesktopAbsoluteParsing, out namePtr) < 0 ||
                namePtr == 0)
            {
                return null;
            }

            return Marshal.PtrToStringUni(namePtr);
        }
        finally
        {
            if (namePtr != 0)
            {
                ShellLinkNativeMethods.CoTaskMemFree(namePtr);
            }

            if (pidl != 0)
            {
                ShellLinkNativeMethods.CoTaskMemFree(pidl);
            }
        }
    }

    private static bool TryReadBoundedText(Stream stream, int maxBytes, out string content)
    {
        content = string.Empty;
        var buffer = new byte[Math.Min(maxBytes + 1, 8192)];
        using var memory = new MemoryStream();
        var total = 0;

        while (true)
        {
            var remaining = maxBytes + 1 - total;
            var toRead = Math.Min(buffer.Length, remaining);
            var read = stream.Read(buffer, 0, toRead);
            if (read == 0)
            {
                break;
            }

            total += read;
            if (total > maxBytes)
            {
                return false;
            }

            memory.Write(buffer, 0, read);
        }

        content = Encoding.UTF8.GetString(memory.GetBuffer(), 0, (int)memory.Length);
        if (content.StartsWith('\uFEFF'))
        {
            content = content[1..];
        }

        return true;
    }

    private static void MoveFileWithBackoff(string sourcePath, string destinationPath)
    {
        var delays = AtomicFileWriter.DefaultRetryDelays;
        for (var attempt = 0; attempt <= delays.Length; attempt++)
        {
            try
            {
                File.Move(sourcePath, destinationPath, overwrite: true);
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < delays.Length)
            {
                Thread.Sleep(delays[attempt]);
            }
        }
    }

    private static void TryDeleteSilent(string filePath)
    {
        try
        {
            File.Delete(filePath);
        }
        catch (IOException)
        {
            // Best-effort cleanup of abandoned staging shortcut file.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup of abandoned staging shortcut file.
        }
    }

    internal static bool IsUnsupportedShellTarget(string? target)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            return false;
        }

        var trimmed = target.Trim();
        return trimmed.StartsWith("shell:", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith($"::{AppsFolderClsid}", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Contains($"\\{AppsFolderClsid}", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsVerifiedScoopVersionCurrentPair(
        string versionDirectory,
        string currentDirectory,
        string candidateNormalizedPath)
    {
        if (!Directory.Exists(currentDirectory) || !LocalPathGuard.IsSafeLocalDirectoryTarget(currentDirectory))
        {
            return false;
        }

        try
        {
            var attrs = File.GetAttributes(currentDirectory);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                var rawTarget = new DirectoryInfo(currentDirectory).LinkTarget;
                if (string.IsNullOrWhiteSpace(rawTarget))
                {
                    return false;
                }

                const string ntPrefix = @"\??\";
                var candidate = rawTarget.StartsWith(ntPrefix, StringComparison.Ordinal)
                    ? rawTarget[ntPrefix.Length..]
                    : rawTarget;

                var appDir = Path.GetDirectoryName(currentDirectory);
                var resolved = string.IsNullOrEmpty(appDir) || Path.IsPathRooted(candidate)
                    ? candidate
                    : Path.Combine(appDir, candidate);

                if (LocalPathGuard.TryNormalizeLocalPath(resolved, out var safeResolved) &&
                    LocalPathGuard.TryNormalizeLocalPath(versionDirectory, out var safeVersion))
                {
                    return string.Equals(
                        safeResolved.TrimEnd(Path.DirectorySeparatorChar),
                        safeVersion.TrimEnd(Path.DirectorySeparatorChar),
                        StringComparison.OrdinalIgnoreCase);
                }

                return false;
            }

            return TryReadScoopManifestVersion(Path.Combine(currentDirectory, "manifest.json"), out var currentVersion) &&
                   TryReadScoopManifestVersion(Path.Combine(versionDirectory, "manifest.json"), out var pinnedVersion) &&
                   string.Equals(currentVersion, pinnedVersion, StringComparison.OrdinalIgnoreCase) &&
                   (File.Exists(candidateNormalizedPath) || Directory.Exists(candidateNormalizedPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return false;
        }
    }

    private static bool TryReadScoopManifestVersion(string manifestPath, out string version)
    {
        version = string.Empty;
        if (!File.Exists(manifestPath))
        {
            return false;
        }

        try
        {
            using var stream = new FileStream(
                manifestPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            if (!TryReadBoundedText(stream, MaxScoopManifestBytes, out var json))
            {
                return false;
            }

            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("version", out var versionProp) ||
                versionProp.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var raw = versionProp.GetString();
            if (string.IsNullOrWhiteSpace(raw))
            {
                return false;
            }

            version = raw.Trim();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    private static int FindCommandLineFlagIndex(ReadOnlySpan<char> commandLine, string flag)
    {
        var searchFrom = SkipLeadingExecutableToken(commandLine);
        while (searchFrom < commandLine.Length)
        {
            var relative = commandLine[searchFrom..].IndexOf(flag, StringComparison.OrdinalIgnoreCase);
            if (relative < 0)
            {
                return -1;
            }

            var candidate = searchFrom + relative;
            var validBefore = candidate == 0 || char.IsWhiteSpace(commandLine[candidate - 1]);
            var afterIndex = candidate + flag.Length;
            var validAfter = afterIndex < commandLine.Length && char.IsWhiteSpace(commandLine[afterIndex]);
            if (validBefore && validAfter)
            {
                return candidate;
            }

            searchFrom = candidate + flag.Length;
        }

        return -1;
    }

    private static int SkipLeadingExecutableToken(ReadOnlySpan<char> commandLine)
    {
        var trimmedOffset = commandLine.Length - commandLine.TrimStart().Length;
        var span = commandLine[trimmedOffset..];
        if (span.IsEmpty || span.StartsWith("--", StringComparison.Ordinal))
        {
            return trimmedOffset;
        }

        if (span[0] == '"')
        {
            var close = span[1..].IndexOf('"');
            return close >= 0 ? trimmedOffset + close + 2 : commandLine.Length;
        }

        var ws = FindFirstWhitespace(span);
        return ws >= 0 ? trimmedOffset + ws : commandLine.Length;
    }

    private static int FindFirstWhitespace(ReadOnlySpan<char> span)
    {
        for (var i = 0; i < span.Length; i++)
        {
            if (char.IsWhiteSpace(span[i]))
            {
                return i;
            }
        }

        return -1;
    }

    private static bool ContainsLineBreakOrControlChar(string value)
        => value.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0;

    private static string? NullIfWhiteSpace(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private enum ComStringField
    {
        Path = 0,
        Arguments = 1,
        WorkingDirectory = 2,
    }
}
