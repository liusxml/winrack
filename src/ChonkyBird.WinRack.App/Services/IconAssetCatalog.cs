using System.Buffers;
using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;

namespace ChonkyBird.WinRack.App.Services;

/// <summary>
/// Central compile-time catalog resolving WinRack's bundled SVG icon assets for brands, terminal tools,
/// Scoop buckets, vfox SDK runtimes, and lightweight vector illustrations.
/// </summary>
[SuppressMessage(
    "Minor Code Smell",
    "S1075:URIs should not be hardcoded",
    Justification = "WinUI 3 ms-appx URIs address local packaged SVG assets inside the application bundle.")]
public static class IconAssetCatalog
{
    private const string IconsBaseUri = "ms-appx:///Assets/Icons/";

    /// <summary>
    /// Packaged SVG URI for WinRack's full-color Fluent brand logo.
    /// </summary>
    public const string WinRackLogoUri = IconsBaseUri + "brand/winrack-logo.svg";

    /// <summary>
    /// Packaged SVG URI for the WinRackMcp emblem.
    /// </summary>
    public const string WinRackMcpUri = IconsBaseUri + "brand/winrack-mcp.svg";

    /// <summary>
    /// Packaged SVG URI for Scoop ecosystem cards and badges.
    /// </summary>
    public const string ScoopUri = IconsBaseUri + "tools/scoop.svg";

    /// <summary>
    /// Packaged SVG URI for vfox (VersionFox) ecosystem cards and badges.
    /// </summary>
    public const string VfoxUri = IconsBaseUri + "tools/vfox.svg";

    /// <summary>
    /// Packaged SVG URI for Windows Terminal cards and readiness pills.
    /// </summary>
    public const string WindowsTerminalUri = IconsBaseUri + "tools/windows-terminal.svg";

    /// <summary>
    /// Packaged SVG URI for PowerShell 7 cards, readiness pills, and shell tabs.
    /// </summary>
    public const string PowerShellUri = IconsBaseUri + "tools/powershell.svg";

    /// <summary>
    /// Packaged SVG URI for Git and Git Bash UI elements.
    /// </summary>
    public const string GitUri = IconsBaseUri + "tools/git.svg";

    /// <summary>
    /// Packaged SVG URI for Nushell shell-hook tabs.
    /// </summary>
    public const string NushellUri = IconsBaseUri + "tools/nushell.svg";

    /// <summary>
    /// Packaged SVG URI for CMD + Clink shell-hook tabs.
    /// </summary>
    public const string CmdUri = IconsBaseUri + "tools/cmd.svg";

    /// <summary>
    /// Packaged SVG URI for Microsoft Store guidance buttons.
    /// </summary>
    public const string MicrosoftStoreUri = IconsBaseUri + "tools/microsoft-store.svg";

    /// <summary>
    /// Packaged SVG URI for WinGet bootstrap buttons.
    /// </summary>
    public const string WinGetUri = IconsBaseUri + "tools/winget.svg";

    /// <summary>
    /// Packaged SVG URI for Starship prompt cards and preset rows.
    /// </summary>
    public const string StarshipUri = IconsBaseUri + "tools/starship.svg";

    /// <summary>
    /// Packaged SVG URI for unified network proxy headers.
    /// </summary>
    public const string ProxyUri = IconsBaseUri + "tools/proxy.svg";

    /// <summary>
    /// Packaged SVG URI for unknown or custom vfox SDK plugins.
    /// </summary>
    public const string GenericSdkUri = IconsBaseUri + "sdks/sdk-generic.svg";

    /// <summary>
    /// Packaged SVG URI for the Run page empty-state illustration.
    /// </summary>
    public const string EmptyRunIllustrationUri = IconsBaseUri + "illustrations/empty-run-shortcuts.svg";

    /// <summary>
    /// Packaged SVG URI for the SDKs empty-state illustration.
    /// </summary>
    public const string EmptySdksIllustrationUri = IconsBaseUri + "illustrations/empty-sdks.svg";

    /// <summary>
    /// Packaged SVG URI for the Overview all-clear shield badge.
    /// </summary>
    public const string EmptyAllClearIllustrationUri = IconsBaseUri + "illustrations/empty-all-clear.svg";

    private static readonly FrozenDictionary<string, string> SdkIconMap =
        FrozenDictionary.ToFrozenDictionary(
        [
            KeyValuePair.Create("java", IconsBaseUri + "sdks/sdk-java.svg"),
            KeyValuePair.Create("jdk", IconsBaseUri + "sdks/sdk-java.svg"),
            KeyValuePair.Create("openjdk", IconsBaseUri + "sdks/sdk-java.svg"),
            KeyValuePair.Create("temurin", IconsBaseUri + "sdks/sdk-java.svg"),
            KeyValuePair.Create("zulu", IconsBaseUri + "sdks/sdk-java.svg"),
            KeyValuePair.Create("corretto", IconsBaseUri + "sdks/sdk-java.svg"),
            KeyValuePair.Create("graalvm", IconsBaseUri + "sdks/sdk-java.svg"),
            KeyValuePair.Create("nodejs", IconsBaseUri + "sdks/sdk-nodejs.svg"),
            KeyValuePair.Create("node", IconsBaseUri + "sdks/sdk-nodejs.svg"),
            KeyValuePair.Create("python", IconsBaseUri + "sdks/sdk-python.svg"),
            KeyValuePair.Create("py", IconsBaseUri + "sdks/sdk-python.svg"),
            KeyValuePair.Create("golang", IconsBaseUri + "sdks/sdk-golang.svg"),
            KeyValuePair.Create("go", IconsBaseUri + "sdks/sdk-golang.svg"),
            KeyValuePair.Create("flutter", IconsBaseUri + "sdks/sdk-flutter.svg"),
            KeyValuePair.Create("dotnet", IconsBaseUri + "sdks/sdk-dotnet.svg"),
            KeyValuePair.Create("dotnet-sdk", IconsBaseUri + "sdks/sdk-dotnet.svg"),
            KeyValuePair.Create("maven", IconsBaseUri + "sdks/sdk-maven.svg"),
            KeyValuePair.Create("mvn", IconsBaseUri + "sdks/sdk-maven.svg"),
            KeyValuePair.Create("gradle", IconsBaseUri + "sdks/sdk-gradle.svg"),
            KeyValuePair.Create("php", IconsBaseUri + "sdks/sdk-php.svg"),
            KeyValuePair.Create("rust", IconsBaseUri + "sdks/sdk-rust.svg"),
            KeyValuePair.Create("dart", IconsBaseUri + "sdks/sdk-dart.svg"),
            KeyValuePair.Create("kotlin", IconsBaseUri + "sdks/sdk-kotlin.svg"),
            KeyValuePair.Create("ruby", IconsBaseUri + "sdks/sdk-ruby.svg"),
            KeyValuePair.Create("bun", IconsBaseUri + "sdks/sdk-bun.svg"),
            KeyValuePair.Create("deno", IconsBaseUri + "sdks/sdk-deno.svg"),
            KeyValuePair.Create("zig", IconsBaseUri + "sdks/sdk-zig.svg"),
            KeyValuePair.Create("cmake", IconsBaseUri + "sdks/sdk-cmake.svg"),
            KeyValuePair.Create("lua", IconsBaseUri + "sdks/sdk-lua.svg"),
            KeyValuePair.Create("scala", IconsBaseUri + "sdks/sdk-scala.svg"),
        ],
        StringComparer.OrdinalIgnoreCase);

    private static readonly SearchValues<char> SdkSeparatorChars = SearchValues.Create("-_@/");

    private static readonly FrozenDictionary<string, string> TerminalKitIconMap =
        FrozenDictionary.ToFrozenDictionary(
        [
            KeyValuePair.Create("starship", StarshipUri),
            KeyValuePair.Create("zoxide", IconsBaseUri + "tools/zoxide.svg"),
            KeyValuePair.Create("fzf", IconsBaseUri + "tools/fzf.svg"),
            KeyValuePair.Create("bat", IconsBaseUri + "tools/bat.svg"),
            KeyValuePair.Create("JetBrainsMono-NF", IconsBaseUri + "tools/nerd-fonts.svg"),
            KeyValuePair.Create("jetbrains-mono-nerd-font", IconsBaseUri + "tools/nerd-fonts.svg"),
        ],
        StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, string> KnownAppIconMap =
        FrozenDictionary.ToFrozenDictionary(
        [
            KeyValuePair.Create("winrack", WinRackLogoUri),
            KeyValuePair.Create("scoop", ScoopUri),
            KeyValuePair.Create("vfox", VfoxUri),
            KeyValuePair.Create("git", GitUri),
            KeyValuePair.Create("pwsh", PowerShellUri),
            KeyValuePair.Create("powershell", PowerShellUri),
            KeyValuePair.Create("windows-terminal", WindowsTerminalUri),
            KeyValuePair.Create("starship", StarshipUri),
            KeyValuePair.Create("zoxide", IconsBaseUri + "tools/zoxide.svg"),
            KeyValuePair.Create("fzf", IconsBaseUri + "tools/fzf.svg"),
            KeyValuePair.Create("bat", IconsBaseUri + "tools/bat.svg"),
            KeyValuePair.Create("nu", NushellUri),
            KeyValuePair.Create("nushell", NushellUri),
            KeyValuePair.Create("JetBrainsMono-NF", IconsBaseUri + "tools/nerd-fonts.svg"),
            KeyValuePair.Create("jetbrains-mono-nerd-font", IconsBaseUri + "tools/nerd-fonts.svg"),
            KeyValuePair.Create("nodejs", IconsBaseUri + "sdks/sdk-nodejs.svg"),
            KeyValuePair.Create("nodejs-lts", IconsBaseUri + "sdks/sdk-nodejs.svg"),
            KeyValuePair.Create("python", IconsBaseUri + "sdks/sdk-python.svg"),
            KeyValuePair.Create("go", IconsBaseUri + "sdks/sdk-golang.svg"),
            KeyValuePair.Create("rust", IconsBaseUri + "sdks/sdk-rust.svg"),
            KeyValuePair.Create("rustup", IconsBaseUri + "sdks/sdk-rust.svg"),
            KeyValuePair.Create("flutter", IconsBaseUri + "sdks/sdk-flutter.svg"),
            KeyValuePair.Create("dart", IconsBaseUri + "sdks/sdk-dart.svg"),
            KeyValuePair.Create("maven", IconsBaseUri + "sdks/sdk-maven.svg"),
            KeyValuePair.Create("gradle", IconsBaseUri + "sdks/sdk-gradle.svg"),
            KeyValuePair.Create("cmake", IconsBaseUri + "sdks/sdk-cmake.svg"),
            KeyValuePair.Create("php", IconsBaseUri + "sdks/sdk-php.svg"),
            KeyValuePair.Create("ruby", IconsBaseUri + "sdks/sdk-ruby.svg"),
            KeyValuePair.Create("bun", IconsBaseUri + "sdks/sdk-bun.svg"),
            KeyValuePair.Create("deno", IconsBaseUri + "sdks/sdk-deno.svg"),
            KeyValuePair.Create("zig", IconsBaseUri + "sdks/sdk-zig.svg"),
            KeyValuePair.Create("lua", IconsBaseUri + "sdks/sdk-lua.svg"),
            KeyValuePair.Create("kotlin", IconsBaseUri + "sdks/sdk-kotlin.svg"),
            KeyValuePair.Create("scala", IconsBaseUri + "sdks/sdk-scala.svg"),
        ],
        StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, string> KnownBucketIconMap =
        FrozenDictionary.ToFrozenDictionary(
        [
            KeyValuePair.Create("java", IconsBaseUri + "sdks/sdk-java.svg"),
            KeyValuePair.Create("php", IconsBaseUri + "sdks/sdk-php.svg"),
            KeyValuePair.Create("nerd-fonts", IconsBaseUri + "tools/nerd-fonts.svg"),
        ],
        StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, string> KnownBucketFallbackGlyphMap =
        FrozenDictionary.ToFrozenDictionary(
        [
            KeyValuePair.Create("main", "\uE756"),
            KeyValuePair.Create("extras", "\uE71D"),
            KeyValuePair.Create("versions", "\uE81C"),
            KeyValuePair.Create("nonportable", "\uEA18"),
            KeyValuePair.Create("games", "\uE7FC"),
            KeyValuePair.Create("nerd-fonts", "\uE8D2"),
            KeyValuePair.Create("java", "\uE943"),
            KeyValuePair.Create("php", "\uE943"),
        ],
        StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Resolves the packaged SVG URI for a <c>vfox</c> SDK plugin identifier, falling back to
    /// <see cref="GenericSdkUri"/> when no dedicated language emblem exists.
    /// </summary>
    /// <param name="sdkName">Canonical <c>vfox</c> plugin name (for example <c>java</c>, <c>nodejs</c>, or <c>flutter</c>).</param>
    /// <returns>Packaged <c>ms-appx:///</c> SVG asset URI.</returns>
    public static string ResolveSdkIconUri(string? sdkName)
    {
        if (string.IsNullOrWhiteSpace(sdkName))
        {
            return GenericSdkUri;
        }

        var trimmed = sdkName.Trim();
        if (SdkIconMap.TryGetValue(trimmed, out var exactUri))
        {
            return exactUri;
        }

        var separatorIndex = trimmed.AsSpan().IndexOfAny(SdkSeparatorChars);
        if (separatorIndex > 0 && SdkIconMap.TryGetValue(trimmed[..separatorIndex], out var stemUri))
        {
            return stemUri;
        }

        return GenericSdkUri;
    }

    /// <summary>
    /// Resolves the packaged SVG URI for a component in WinRack's optional 5-item terminal productivity kit.
    /// </summary>
    /// <param name="packageName">Canonical Scoop package name (for example <c>starship</c> or <c>JetBrainsMono-NF</c>).</param>
    /// <returns>Packaged <c>ms-appx:///</c> SVG URI, or <see langword="null"/> if no dedicated icon exists.</returns>
    public static string? ResolveTerminalKitIconUri(string? packageName)
    {
        if (string.IsNullOrWhiteSpace(packageName))
        {
            return null;
        }

        return TerminalKitIconMap.TryGetValue(packageName.Trim(), out var uri) ? uri : null;
    }

    /// <summary>
    /// Attempts to resolve a bespoke packaged SVG icon URI for a well-known developer package or CLI tool
    /// before falling back to Win32 Shell icon extraction.
    /// </summary>
    /// <param name="packageName">Scoop package name or canonical tool identifier.</param>
    /// <returns>Packaged <c>ms-appx:///</c> SVG URI, or <see langword="null"/> if native extraction should be used.</returns>
    public static string? TryResolveKnownAppSvgUri(string? packageName)
    {
        if (string.IsNullOrWhiteSpace(packageName))
        {
            return null;
        }

        return KnownAppIconMap.TryGetValue(packageName.Trim(), out var uri) ? uri : null;
    }

    /// <summary>
    /// Resolves a brand SVG URI for official Scoop buckets that have a matching language/font emblem
    /// (<c>java</c>, <c>php</c>, <c>nerd-fonts</c>); returns <see langword="null"/> when a Fluent glyph should be used.
    /// </summary>
    /// <param name="bucketName">Scoop bucket name.</param>
    /// <returns>Packaged <c>ms-appx:///</c> SVG URI, or <see langword="null"/>.</returns>
    public static string? TryResolveBucketSvgUri(string? bucketName)
    {
        if (string.IsNullOrWhiteSpace(bucketName))
        {
            return null;
        }

        return KnownBucketIconMap.TryGetValue(bucketName.Trim(), out var uri) ? uri : null;
    }

    /// <summary>
    /// Resolves a Segoe Fluent Icons fallback glyph codepoint for a Scoop bucket card.
    /// </summary>
    /// <param name="bucketName">Scoop bucket name.</param>
    /// <returns>Unicode glyph character string.</returns>
    public static string ResolveBucketFallbackGlyph(string? bucketName)
    {
        if (string.IsNullOrWhiteSpace(bucketName))
        {
            return "\uE7B8";
        }

        return KnownBucketFallbackGlyphMap.TryGetValue(bucketName.Trim(), out var glyph)
            ? glyph
            : "\uE7B8";
    }
}
