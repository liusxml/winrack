using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace ChonkyBird.WinRack.Core.Foundation.Localization;

/// <summary>
/// Supported UI and CLI display language settings.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<WinRackLanguage>))]
public enum WinRackLanguage
{
    /// <summary>
    /// Follow the operating system UI language, falling back to English when unsupported.
    /// </summary>
    [JsonStringEnumMemberName("system")]
    System = 0,

    /// <summary>
    /// Simplified Chinese (<c>zh-CN</c>).
    /// </summary>
    [JsonStringEnumMemberName("zh-CN")]
    ZhCn = 1,

    /// <summary>
    /// English (<c>en-US</c>).
    /// </summary>
    [JsonStringEnumMemberName("en-US")]
    EnUs = 2,

    /// <summary>
    /// Traditional Chinese (<c>zh-TW</c>).
    /// </summary>
    [JsonStringEnumMemberName("zh-TW")]
    ZhTw = 3,
}

/// <summary>
/// Provides resolution and parsing helpers for <see cref="WinRackLanguage"/>.
/// </summary>
public static partial class WinRackLanguageExtensions
{
    /// <summary>
    /// Resolves the effective <see cref="CultureInfo"/> for the specified language preference.
    /// </summary>
    /// <param name="language">Configured WinRack language preference.</param>
    /// <param name="systemUiCulture">Optional system UI culture override used when <paramref name="language"/> is <see cref="WinRackLanguage.System"/>.</param>
    /// <returns>The resolved <see cref="CultureInfo"/> (<c>zh-CN</c>, <c>zh-TW</c>, or <c>en-US</c>).</returns>
    public static CultureInfo ResolveCulture(this WinRackLanguage language, CultureInfo? systemUiCulture = null)
    {
        switch (language)
        {
            case WinRackLanguage.ZhCn:
                return CultureInfo.GetCultureInfo("zh-CN");
            case WinRackLanguage.EnUs:
                return CultureInfo.GetCultureInfo("en-US");
            case WinRackLanguage.ZhTw:
                return CultureInfo.GetCultureInfo("zh-TW");
            case WinRackLanguage.System:
                var effective = systemUiCulture ?? GetUserDisplayCulture();
                var name = effective.Name;
                if (name.StartsWith("zh-TW", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("zh-HK", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("zh-MO", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("zh-Hant", StringComparison.OrdinalIgnoreCase))
                {
                    return CultureInfo.GetCultureInfo("zh-TW");
                }

                if (name.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
                {
                    return CultureInfo.GetCultureInfo("zh-CN");
                }

                return CultureInfo.GetCultureInfo("en-US");
            default:
                return CultureInfo.GetCultureInfo("en-US");
        }
    }

    /// <summary>
    /// Returns the canonical BCP-47 or <c>system</c> tag string for the language preference.
    /// </summary>
    /// <param name="language">The language preference.</param>
    /// <returns>The canonical tag string.</returns>
    public static string ToLanguageTag(this WinRackLanguage language) => language switch
    {
        WinRackLanguage.System => "system",
        WinRackLanguage.ZhCn => "zh-CN",
        WinRackLanguage.EnUs => "en-US",
        WinRackLanguage.ZhTw => "zh-TW",
        _ => "system",
    };

    /// <summary>
    /// Attempts to parse a language tag string into a <see cref="WinRackLanguage"/> value.
    /// </summary>
    /// <param name="value">Input tag string (case-insensitive).</param>
    /// <param name="language">When this method returns <see langword="true"/>, contains the parsed value.</param>
    /// <returns><see langword="true"/> if the value was recognized; otherwise, <see langword="false"/>.</returns>
    public static bool TryParse(string? value, out WinRackLanguage language)
    {
        if (string.Equals(value, "system", StringComparison.OrdinalIgnoreCase))
        {
            language = WinRackLanguage.System;
            return true;
        }

        if (string.Equals(value, "zh-CN", StringComparison.OrdinalIgnoreCase))
        {
            language = WinRackLanguage.ZhCn;
            return true;
        }

        if (string.Equals(value, "en-US", StringComparison.OrdinalIgnoreCase))
        {
            language = WinRackLanguage.EnUs;
            return true;
        }

        if (string.Equals(value, "zh-TW", StringComparison.OrdinalIgnoreCase))
        {
            language = WinRackLanguage.ZhTw;
            return true;
        }

        language = WinRackLanguage.System;
        return false;
    }

    private static CultureInfo GetUserDisplayCulture()
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                var langId = NativeMethods.GetUserDefaultUILanguage();
                if (langId != 0)
                {
                    return CultureInfo.GetCultureInfo(langId);
                }
            }
            catch (CultureNotFoundException)
            {
                // Fall back to InstalledUICulture when Windows reports a custom/unmapped LANGID.
            }
        }

        return CultureInfo.InstalledUICulture;
    }

    private static partial class NativeMethods
    {
        [SuppressMessage(
            "ApiDesign",
            "RS0030:Do not use banned APIs",
            Justification = "LibraryImportGenerator lowers [LibraryImport] to a generated DllImportAttribute stub in LibraryImports.g.cs.")]
        [LibraryImport("kernel32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static partial ushort GetUserDefaultUILanguage();
    }
}
