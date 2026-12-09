using System.Text;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Launcher.Interop;
using ChonkyBird.WinRack.Core.Launcher.Models;
using ChonkyBird.WinRack.Core.Launcher.Services;
using ChonkyBird.WinRack.Presentation.Localization;

namespace ChonkyBird.WinRack.Presentation.ViewModels.Run;

internal sealed record TargetInspectionResult(
    bool IsValid,
    ShortcutTargetKind Kind,
    string NormalizedTarget,
    string? Arguments,
    string? WorkingDirectory,
    string? IconPath,
    string SuggestedAlias,
    string? NoticeMessage,
    string? ErrorMessage,
    bool IsUnsupportedTarget,
    bool WasImportedFromShortcutFile = false);

internal sealed record AliasEvaluationResult(
    bool IsHardBlock,
    bool IsShadowedByPath,
    IReadOnlyList<string> ShadowingPaths,
    string? Message);

internal static class ShortcutDialogInputHelper
{
    public static readonly string[] TargetFileFilters =
    [
        ".exe",
        ".cmd",
        ".bat",
        ".ps1",
        ".lnk",
        ".url",
        ".msc",
        ".cpl",
    ];

    public static readonly string[] BatchSupportedExtensions =
    [
        ".exe",
        ".cmd",
        ".bat",
        ".ps1",
        ".lnk",
        ".url",
    ];

    public static readonly string[] IconFileFilters = [".ico", ".exe", ".dll"];

    public static TargetInspectionResult InspectRawTarget(
        string? rawTarget,
        ShortcutTargetKind preferredKind,
        ErrorCodeLocalizer errorCodeLocalizer)
    {
        var trimmed = rawTarget?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return new TargetInspectionResult(
                IsValid: false,
                Kind: preferredKind,
                NormalizedTarget: string.Empty,
                Arguments: null,
                WorkingDirectory: null,
                IconPath: null,
                SuggestedAlias: string.Empty,
                NoticeMessage: null,
                ErrorMessage: errorCodeLocalizer.Localization.GetStringOrFallback(
                    "Run_Validation_TargetRequired",
                    "Enter an executable path, folder path, or HTTP(S) URL."),
                IsUnsupportedTarget: false);
        }

        if (LooksLikeUnsupportedShellTarget(trimmed))
        {
            return new TargetInspectionResult(
                IsValid: false,
                Kind: ShortcutTargetKind.Executable,
                NormalizedTarget: trimmed,
                Arguments: null,
                WorkingDirectory: null,
                IconPath: null,
                SuggestedAlias: string.Empty,
                NoticeMessage: null,
                ErrorMessage: errorCodeLocalizer.Localization.GetStringOrFallback(
                    "Run_Validation_UnsupportedTarget",
                    "UWP apps (shell:AppsFolder) and Windows Installer advertised shortcuts are not supported."),
                IsUnsupportedTarget: true);
        }

        if (NativeShortcutFileService.TryValidateHttpUrl(trimmed, out var normalizedUrl))
        {
            return new TargetInspectionResult(
                IsValid: true,
                Kind: ShortcutTargetKind.Url,
                NormalizedTarget: normalizedUrl,
                Arguments: null,
                WorkingDirectory: null,
                IconPath: null,
                SuggestedAlias: SuggestAlias(normalizedUrl, ShortcutTargetKind.Url),
                NoticeMessage: null,
                ErrorMessage: null,
                IsUnsupportedTarget: false);
        }

        if (!LocalPathGuard.TryNormalizeLocalPath(trimmed, out var normalizedPath))
        {
            return new TargetInspectionResult(
                IsValid: false,
                Kind: preferredKind,
                NormalizedTarget: trimmed,
                Arguments: null,
                WorkingDirectory: null,
                IconPath: null,
                SuggestedAlias: string.Empty,
                NoticeMessage: null,
                ErrorMessage: errorCodeLocalizer.Localization.GetStringOrFallback(
                    "Run_Validation_InvalidTarget",
                    "Target must be a valid local drive-rooted path or an http(s) URL."),
                IsUnsupportedTarget: false);
        }

        var extension = Path.GetExtension(normalizedPath);
        if ((string.Equals(extension, ".lnk", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(extension, ".url", StringComparison.OrdinalIgnoreCase)) &&
            File.Exists(normalizedPath))
        {
            return InspectShortcutFile(normalizedPath, errorCodeLocalizer);
        }

        var normalizedScoopTarget = NativeShortcutFileService.NormalizeScoopVersionedPath(
            normalizedPath,
            out var wasNormalizedToScoop);
        ShortcutTargetKind resolvedKind;
        if (Directory.Exists(normalizedScoopTarget) || preferredKind == ShortcutTargetKind.Directory)
        {
            resolvedKind = ShortcutTargetKind.Directory;
        }
        else
        {
            resolvedKind = ShortcutTargetKind.Executable;
        }

        var notice = wasNormalizedToScoop
            ? errorCodeLocalizer.Localization.GetStringOrFallback(
                "Run_Notice_ScoopCurrentNormalized",
                "Scoop versioned path was normalized to the stable current junction.")
            : null;

        return new TargetInspectionResult(
            IsValid: true,
            Kind: resolvedKind,
            NormalizedTarget: normalizedScoopTarget,
            Arguments: null,
            WorkingDirectory: null,
            IconPath: null,
            SuggestedAlias: SuggestAlias(normalizedScoopTarget, resolvedKind),
            NoticeMessage: notice,
            ErrorMessage: null,
            IsUnsupportedTarget: false);
    }

    public static AliasEvaluationResult EvaluateAlias(
        string? rawAlias,
        IReadOnlyList<ShortcutEntry> existingEntries,
        string? excludeAliasId,
        AliasCollisionDetector collisionDetector,
        ErrorCodeLocalizer errorCodeLocalizer,
        ISet<string>? batchDuplicateAliases = null)
    {
        var report = collisionDetector.CheckAlias(rawAlias, existingEntries, excludeAliasId);

        if (report.Kind is AliasCollisionKind.None or AliasCollisionKind.ShadowedByPath &&
            batchDuplicateAliases is not null &&
            batchDuplicateAliases.Contains(report.Alias))
        {
            return new AliasEvaluationResult(
                IsHardBlock: true,
                IsShadowedByPath: false,
                ShadowingPaths: [],
                Message: errorCodeLocalizer.Localization.GetStringOrFallback(
                    "Run_Validation_DuplicateBatchAlias",
                    "Duplicate alias selected in this batch. Rename one entry or uncheck it."));
        }

        return report.Kind switch
        {
            AliasCollisionKind.None => new AliasEvaluationResult(false, false, [], null),
            AliasCollisionKind.InvalidFormat => new AliasEvaluationResult(
                true,
                false,
                [],
                errorCodeLocalizer.Localization.GetStringOrFallback(
                    "Run_Validation_InvalidAliasFormat",
                    "Alias must be 1-32 ASCII letters, digits, '.', '_', or '-', starting with a letter or digit and not ending with '.'")),
            AliasCollisionKind.ReservedWindowsCommand => new AliasEvaluationResult(
                true,
                false,
                [],
                errorCodeLocalizer.Localization.FormatOrFallback(
                    "Run_Validation_ReservedCommand",
                    $"'{report.Alias}' conflicts with a reserved Windows command name.",
                    report.Alias)),
            AliasCollisionKind.DuplicateCatalogAlias => new AliasEvaluationResult(
                true,
                false,
                [],
                errorCodeLocalizer.Localization.FormatOrFallback(
                    "Run_Validation_DuplicateAlias",
                    $"Alias '{report.Alias}' is already registered in WinRack.",
                    report.Alias)),
            AliasCollisionKind.ShadowedByPath => new AliasEvaluationResult(
                false,
                true,
                report.ShadowingPaths,
                errorCodeLocalizer.Localization.FormatOrFallback(
                    "Run_Validation_ShadowedByPath",
                    $"'{report.Alias}' is already present on Windows PATH ({string.Join("; ", report.ShadowingPaths)}).",
                    report.Alias,
                    string.Join("; ", report.ShadowingPaths))),
            _ => new AliasEvaluationResult(
                true,
                false,
                [],
                errorCodeLocalizer.GetErrorMessage(report.ErrorCode)),
        };
    }

    public static string SuggestAlias(string target, ShortcutTargetKind kind)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            return "tool";
        }

        string rawCandidate;
        if (kind == ShortcutTargetKind.Url && Uri.TryCreate(target, UriKind.Absolute, out var uri))
        {
            var host = uri.Host;
            if (host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) && host.Length > 4)
            {
                host = host[4..];
            }

            var dotIndex = host.IndexOf('.', StringComparison.Ordinal);
            rawCandidate = dotIndex > 0 ? host[..dotIndex] : host;
        }
        else
        {
            var trimmed = target.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (trimmed.Length == 2 && trimmed[1] == ':' && char.IsAsciiLetter(trimmed[0]))
            {
                rawCandidate = $"drive-{char.ToLowerInvariant(trimmed[0])}";
            }
            else
            {
                rawCandidate = kind == ShortcutTargetKind.Directory
                    ? Path.GetFileName(trimmed)
                    : Path.GetFileNameWithoutExtension(trimmed);
            }
        }

        return SanitizeAliasCandidate(rawCandidate);
    }

    public static string SanitizeAliasCandidate(string? rawCandidate)
    {
        if (string.IsNullOrWhiteSpace(rawCandidate))
        {
            return "tool";
        }

        var builder = new StringBuilder(32);
        foreach (var ch in rawCandidate.Trim())
        {
            if (builder.Length >= 32)
            {
                break;
            }

            if (char.IsAsciiLetterOrDigit(ch))
            {
                builder.Append(char.ToLowerInvariant(ch));
            }
            else if (ch is '.' or '_' or '-')
            {
                if (builder.Length > 0)
                {
                    builder.Append(ch);
                }
            }
            else if (char.IsWhiteSpace(ch) && builder.Length > 0 && builder[^1] != '-')
            {
                builder.Append('-');
            }
        }

        while (builder.Length > 0 && builder[^1] == '.')
        {
            builder.Length--;
        }

        if (builder.Length == 0 || !char.IsAsciiLetterOrDigit(builder[0]))
        {
            return "tool";
        }

        return builder.ToString();
    }

    public static string? NullIfWhiteSpace(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static TargetInspectionResult InspectShortcutFile(
        string shortcutFilePath,
        ErrorCodeLocalizer errorCodeLocalizer)
    {
        var readResult = NativeShortcutFileService.ReadShortcut(shortcutFilePath);
        if (!readResult.TryGetSuccess(out var metadata))
        {
            readResult.TryGetFailure(out var failure);
            var isUnsupported = failure.Code == WinRackErrorCode.UnsupportedShortcutTarget;
            var errorMessage = isUnsupported
                ? errorCodeLocalizer.Localization.GetStringOrFallback(
                    "Run_Validation_UnsupportedTarget",
                    "UWP apps (shell:AppsFolder) and Windows Installer advertised shortcuts are not supported.")
                : errorCodeLocalizer.FormatFailure(failure);

            return new TargetInspectionResult(
                IsValid: false,
                Kind: ShortcutTargetKind.Executable,
                NormalizedTarget: shortcutFilePath,
                Arguments: null,
                WorkingDirectory: null,
                IconPath: null,
                SuggestedAlias: SanitizeAliasCandidate(Path.GetFileNameWithoutExtension(shortcutFilePath)),
                NoticeMessage: null,
                ErrorMessage: errorMessage,
                IsUnsupportedTarget: isUnsupported);
        }

        var notice = metadata.WasNormalizedToScoopCurrent
            ? errorCodeLocalizer.Localization.GetStringOrFallback(
                "Run_Notice_ShortcutAndScoopNormalized",
                "Parsed shortcut file and normalized Scoop versioned path to the current junction.")
            : errorCodeLocalizer.Localization.GetStringOrFallback(
                "Run_Notice_ShortcutParsed",
                "Extracted target metadata from the shortcut file.");

        return new TargetInspectionResult(
            IsValid: true,
            Kind: metadata.Kind,
            NormalizedTarget: metadata.TargetPath,
            Arguments: metadata.Arguments,
            WorkingDirectory: metadata.WorkingDirectory,
            IconPath: metadata.IconPath,
            SuggestedAlias: SanitizeAliasCandidate(Path.GetFileNameWithoutExtension(shortcutFilePath)),
            NoticeMessage: notice,
            ErrorMessage: null,
            IsUnsupportedTarget: false,
            WasImportedFromShortcutFile: true);
    }

    private static bool LooksLikeUnsupportedShellTarget(string candidate)
        => candidate.StartsWith("shell:", StringComparison.OrdinalIgnoreCase)
            || candidate.StartsWith("::{", StringComparison.OrdinalIgnoreCase)
            || candidate.EndsWith(".appref-ms", StringComparison.OrdinalIgnoreCase);
}
