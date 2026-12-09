using System.Collections.Frozen;
using System.Text.RegularExpressions;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Launcher.Models;

namespace ChonkyBird.WinRack.Core.Launcher.Services;

/// <summary>
/// Validates WinRack launcher alias syntax, rejects reserved Windows/built-in commands and DOS device names,
/// and detects shadowing executables along effective Windows <c>PATH</c> outside WinRack's own <c>run/</c> directory.
/// </summary>
public sealed partial class AliasCollisionDetector
{
    private static readonly string[] DefaultExecutableExtensions =
    [
        ".EXE",
        ".CMD",
        ".BAT",
        ".COM",
        ".MSC",
        ".LNK",
        ".URL",
    ];

    private static readonly FrozenSet<string> DosDeviceNames = FrozenSet.ToFrozenSet(
        [
            "CON",
            "PRN",
            "AUX",
            "NUL",
            "CONIN$",
            "CONOUT$",
            "COM1",
            "COM2",
            "COM3",
            "COM4",
            "COM5",
            "COM6",
            "COM7",
            "COM8",
            "COM9",
            "LPT1",
            "LPT2",
            "LPT3",
            "LPT4",
            "LPT5",
            "LPT6",
            "LPT7",
            "LPT8",
            "LPT9",
        ],
        StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> ReservedCommandNames = FrozenSet.ToFrozenSet(
        [
            "assoc",
            "attrib",
            "bcdedit",
            "break",
            "calc",
            "call",
            "cd",
            "chdir",
            "chcp",
            "cls",
            "cmd",
            "color",
            "conhost",
            "control",
            "copy",
            "date",
            "del",
            "dir",
            "diskpart",
            "dism",
            "echo",
            "endlocal",
            "erase",
            "exit",
            "explorer",
            "findstr",
            "for",
            "format",
            "ftype",
            "git",
            "goto",
            "hostname",
            "icacls",
            "if",
            "ipconfig",
            "md",
            "mkdir",
            "mklink",
            "mmc",
            "more",
            "move",
            "msconfig",
            "msiexec",
            "net",
            "netsh",
            "notepad",
            "path",
            "pause",
            "ping",
            "popd",
            "powershell",
            "prompt",
            "pushd",
            "pwsh",
            "rd",
            "reg",
            "regedit",
            "rem",
            "ren",
            "rename",
            "rmdir",
            "runas",
            "sc",
            "scoop",
            "services",
            "set",
            "setlocal",
            "sfc",
            "shift",
            "shutdown",
            "sort",
            "start",
            "sudo",
            "taskkill",
            "tasklist",
            "taskmgr",
            "time",
            "title",
            "type",
            "ver",
            "verify",
            "vfox",
            "vol",
            "where",
            "whoami",
            "winget",
            "winrack",
            "winver",
            "wmic",
            "wsl",
            "wt",
        ],
        StringComparer.OrdinalIgnoreCase);

    private readonly IWinRackPathProvider _pathProvider;
    private readonly IFreshEnvironmentProvider? _freshEnvironmentProvider;
    private readonly Func<IReadOnlyDictionary<string, string>>? _environmentOverride;

    /// <summary>
    /// Initializes a new instance of <see cref="AliasCollisionDetector"/>.
    /// </summary>
    /// <param name="pathProvider">WinRack path provider identifying <c>run/</c> so self-entries are excluded from shadowing checks.</param>
    /// <param name="freshEnvironmentProvider">Optional fresh Registry environment provider used for live <c>PATH</c>/<c>PATHEXT</c> lookup.</param>
    /// <param name="environmentOverride">Optional deterministic environment override for isolated testing.</param>
    public AliasCollisionDetector(
        IWinRackPathProvider pathProvider,
        IFreshEnvironmentProvider? freshEnvironmentProvider = null,
        Func<IReadOnlyDictionary<string, string>>? environmentOverride = null)
    {
        ArgumentNullException.ThrowIfNull(pathProvider);

        _pathProvider = pathProvider;
        _freshEnvironmentProvider = freshEnvironmentProvider;
        _environmentOverride = environmentOverride;
    }

    /// <summary>
    /// Validates <paramref name="alias"/> format, reserved commands, catalog duplicates, and external <c>PATH</c> shadowing.
    /// </summary>
    /// <param name="alias">Candidate shortcut alias.</param>
    /// <param name="existingEntries">Optional current catalog entries used to check for duplicates.</param>
    /// <param name="excludeAliasId">Optional entry identifier excluded from duplicate comparison (used during edits).</param>
    /// <returns>Detailed collision report classifying hard blocks versus overridable <c>PATH</c> shadows.</returns>
    public ShortcutCollisionReport CheckAlias(
        string? alias,
        IReadOnlyList<ShortcutEntry>? existingEntries = null,
        string? excludeAliasId = null)
    {
        var candidate = alias?.Trim() ?? string.Empty;
        if (!IsValidAliasSyntax(candidate))
        {
            return new ShortcutCollisionReport(
                candidate,
                AliasCollisionKind.InvalidFormat,
                WinRackErrorCode.InvalidAlias,
                [],
                "Alias must be 1-32 characters matching ^[A-Za-z0-9][A-Za-z0-9._-]{0,31}$ without a trailing dot.");
        }

        if (IsReservedCommand(candidate))
        {
            return new ShortcutCollisionReport(
                candidate,
                AliasCollisionKind.ReservedWindowsCommand,
                WinRackErrorCode.ReservedCommandConflict,
                [],
                $"Alias '{candidate}' conflicts with a reserved Windows command or device name.");
        }

        if (existingEntries is not null &&
            existingEntries.Any(entry =>
                !string.Equals(entry.AliasId, excludeAliasId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(entry.Alias, candidate, StringComparison.OrdinalIgnoreCase)))
        {
            return new ShortcutCollisionReport(
                candidate,
                AliasCollisionKind.DuplicateCatalogAlias,
                WinRackErrorCode.ValidationFailed,
                [],
                $"Alias '{candidate}' is already registered in WinRack.");
        }

        var shadowingPaths = FindPathShadowingExecutables(candidate);
        if (shadowingPaths.Count > 0)
        {
            return new ShortcutCollisionReport(
                candidate,
                AliasCollisionKind.ShadowedByPath,
                WinRackErrorCode.AliasShadowed,
                shadowingPaths,
                $"Alias '{candidate}' is shadowed by existing command(s) on PATH: {string.Join(", ", shadowingPaths)}.");
        }

        return new ShortcutCollisionReport(
            candidate,
            AliasCollisionKind.None,
            WinRackErrorCode.None,
            []);
    }

    /// <summary>
    /// Checks whether <paramref name="alias"/> satisfies WinRack alias naming rules.
    /// </summary>
    /// <param name="alias">Trimmed alias string.</param>
    /// <returns><see langword="true"/> when valid; otherwise <see langword="false"/>.</returns>
    public static bool IsValidAliasSyntax(string? alias)
        => !string.IsNullOrEmpty(alias) &&
           !alias.EndsWith('.') &&
           AliasSyntaxRegex().IsMatch(alias);

    private List<string> FindPathShadowingExecutables(string alias)
    {
        var env = ResolveEnvironmentDictionary();
        if (!TryGetEnvironmentValue(env, "PATH", out var rawPath) || string.IsNullOrWhiteSpace(rawPath))
        {
            return [];
        }

        var normalizedRunDir = NormalizeDirectoryForCompare(_pathProvider.RunDirectory);
        var extensions = BuildSearchExtensions(TryGetEnvironmentValue(env, "PATHEXT", out var rawPathExt) ? rawPathExt : null);

        List<string> matches = [];
        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawDir in rawPath.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var expandedDir = Environment.ExpandEnvironmentVariables(rawDir);
            if (!LocalPathGuard.TryNormalizeLocalPath(expandedDir, out var localDir))
            {
                continue;
            }

            var compareDir = NormalizeDirectoryForCompare(localDir);
            if (string.Equals(compareDir, normalizedRunDir, StringComparison.OrdinalIgnoreCase) ||
                !seenDirs.Add(compareDir) ||
                !Directory.Exists(localDir))
            {
                continue;
            }

            CollectMatchesInDirectory(localDir, alias, extensions, matches, seenFiles);
        }

        return matches;
    }

    private IReadOnlyDictionary<string, string> ResolveEnvironmentDictionary()
    {
        if (_environmentOverride is not null)
        {
            return _environmentOverride();
        }

        if (_freshEnvironmentProvider is not null)
        {
            return _freshEnvironmentProvider.GetFreshEnvironment();
        }

        var fallback = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key && entry.Value is string val)
            {
                fallback[key] = val;
            }
        }

        return fallback;
    }

    private static void CollectMatchesInDirectory(
        string directory,
        string alias,
        IReadOnlyList<string> extensions,
        List<string> matches,
        HashSet<string> seenFiles)
    {
        if (Path.HasExtension(alias))
        {
            var exactCandidate = Path.Combine(directory, alias);
            if (File.Exists(exactCandidate) && seenFiles.Add(exactCandidate))
            {
                matches.Add(exactCandidate);
            }
        }

        foreach (var ext in extensions
            .Select(ext => Path.Combine(directory, $"{alias}{ext}"))
            .Where(candidate => File.Exists(candidate) && seenFiles.Add(candidate)))
        {
            matches.Add(ext);
        }
    }

    private static List<string> BuildSearchExtensions(string? rawPathExt)
    {
        List<string> extensions = [];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(rawPathExt))
        {
            extensions.AddRange(
                rawPathExt.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(static token => token.StartsWith('.') ? token : $".{token}")
                    .Where(seen.Add));
        }

        extensions.AddRange(DefaultExecutableExtensions.Where(seen.Add));

        return extensions;
    }

    private static bool IsReservedCommand(string candidate)
    {
        if (ReservedCommandNames.Contains(candidate))
        {
            return true;
        }

        var dotIndex = candidate.IndexOf('.', StringComparison.Ordinal);
        var stem = dotIndex > 0 ? candidate[..dotIndex] : candidate;
        if (DosDeviceNames.Contains(stem))
        {
            return true;
        }

        if (dotIndex <= 0)
        {
            return false;
        }

        var ext = candidate[dotIndex..];
        return DefaultExecutableExtensions.Any(execExt => string.Equals(execExt, ext, StringComparison.OrdinalIgnoreCase)) &&
               ReservedCommandNames.Contains(stem);
    }

    private static bool TryGetEnvironmentValue(
        IReadOnlyDictionary<string, string> env,
        string key,
        out string value)
    {
        if (env.TryGetValue(key, out var exact))
        {
            value = exact;
            return true;
        }

        var matched = env.FirstOrDefault(pair =>
            string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase));
        if (matched.Key is not null)
        {
            value = matched.Value;
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static string NormalizeDirectoryForCompare(string path)
    {
        var full = Path.GetFullPath(path).Trim();
        return full.Length > 3
            ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : full;
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,31}$", RegexOptions.CultureInvariant)]
    private static partial Regex AliasSyntaxRegex();
}
