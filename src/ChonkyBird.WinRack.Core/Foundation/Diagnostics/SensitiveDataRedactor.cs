using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ChonkyBird.WinRack.Core.Foundation.Diagnostics;

/// <summary>
/// Masks sensitive proxy credentials, authorization tokens, and user-identifying paths in logs and diagnostics.
/// </summary>
public static partial class SensitiveDataRedactor
{
    private const string RedactedPlaceholder = "***";
    private const string UserProfileToken = "<USERPROFILE>";

    private static readonly FrozenSet<string> s_secretKeyNames = new[]
    {
        "token",
        "tokenHex",
        "password",
        "passwd",
        "pwd",
        "secret",
        "api_key",
        "apikey",
        "access_token",
        "proxy_password",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Redacts proxy credentials, bearer/basic auth headers, tokens, and secret key-value fields from text.
    /// </summary>
    /// <param name="input">Input text to sanitize.</param>
    /// <returns>The sanitized text, or <see langword="null"/> when <paramref name="input"/> is <see langword="null"/>.</returns>
    [return: NotNullIfNotNull(nameof(input))]
    public static string? Redact(string? input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return input;
        }

        var result = UrlCredentialsRegex().Replace(input, "$1://***:***@");
        result = ProxyCredentialsRegex().Replace(result, "***:***@$3");
        result = AuthorizationHeaderRegex().Replace(result, "$1 ***");
        result = JsonStringPropertyRegex().Replace(result, static match =>
        {
            var rawKey = match.Groups["key"].Value;
            return TryDecodeJsonString(rawKey, out var decodedKey) && s_secretKeyNames.Contains(decodedKey)
                ? $"\"{rawKey}\":\"***\""
                : match.Value;
        });
        result = KeyValueSecretRegex().Replace(result, "$1$2***");
        result = GitHubTokenRegex().Replace(result, RedactedPlaceholder);
        return result;
    }

    /// <summary>
    /// Replaces occurrences of the user profile directory path with <c>&lt;USERPROFILE&gt;</c> across slash variants.
    /// </summary>
    /// <param name="input">Input text to anonymize.</param>
    /// <param name="userProfilePath">Optional user profile root override; defaults to <see cref="Environment.SpecialFolder.UserProfile"/>.</param>
    /// <returns>The anonymized text with user profile paths replaced.</returns>
    public static string AnonymizeUserProfile(string input, string? userProfilePath = null)
    {
        ArgumentNullException.ThrowIfNull(input);

        var profile = (userProfilePath ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))
            .TrimEnd('\\', '/');

        if (string.IsNullOrEmpty(profile))
        {
            return input;
        }

        var result = input;
        var jsonEscapedProfile = profile.Replace("\\", "\\\\", StringComparison.Ordinal);
        if (!string.Equals(jsonEscapedProfile, profile, StringComparison.Ordinal))
        {
            result = result.Replace(jsonEscapedProfile, UserProfileToken, StringComparison.OrdinalIgnoreCase);
        }

        result = result.Replace(profile, UserProfileToken, StringComparison.OrdinalIgnoreCase);

        var forwardSlashProfile = profile.Replace('\\', '/');
        if (!string.Equals(forwardSlashProfile, profile, StringComparison.Ordinal))
        {
            result = result.Replace(forwardSlashProfile, UserProfileToken, StringComparison.OrdinalIgnoreCase);
        }

        return result;
    }

    [GeneratedRegex(
        @"\b(https?|socks4a?|socks5h?|ftp)://([^/\s:@""'`]+):([^/\s@""'`]+)@",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex UrlCredentialsRegex();

    [GeneratedRegex(
        @"(?<=^|[\s=,;""'])([A-Za-z0-9._%+-]+):([^\s@/""';,]+?)@([A-Za-z0-9.-]+(?::\d+)?)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex ProxyCredentialsRegex();

    [GeneratedRegex(
        @"\b(Bearer|Basic)\s+([A-Za-z0-9\-._~+/=]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex AuthorizationHeaderRegex();

    [GeneratedRegex(
        @"""(?<key>(?>[^""\\]+|\\.)*)""\s*:\s*""(?>[^""\\]+|\\.)*""",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex JsonStringPropertyRegex();

    private static bool TryDecodeJsonString(string rawInner, out string decoded)
    {
        if (!rawInner.Contains('\\', StringComparison.Ordinal))
        {
            decoded = rawInner;
            return true;
        }

        var jsonBytes = Encoding.UTF8.GetBytes($"\"{rawInner}\"");
        try
        {
            var reader = new Utf8JsonReader(jsonBytes);
            if (reader.Read() && reader.TokenType == JsonTokenType.String && reader.GetString() is { } value)
            {
                decoded = value;
                return true;
            }
        }
        catch (JsonException)
        {
            // Ignore malformed JSON escape sequences and keep the original text unmodified.
        }

        decoded = string.Empty;
        return false;
    }

    [GeneratedRegex(
        @"\b(token|tokenHex|password|passwd|pwd|secret|api_key|apikey|access_token|proxy_password)\s*([=:])\s*(?:""(?>[^""\\]+|\\.)*""|'(?>[^'\\]+|\\.)*'|[^\s""',;}\]]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex KeyValueSecretRegex();

    [GeneratedRegex(
        @"\b(?:gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,})\b",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex GitHubTokenRegex();
}
