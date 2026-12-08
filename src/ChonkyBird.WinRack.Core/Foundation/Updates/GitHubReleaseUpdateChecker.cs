using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Persistence;

namespace ChonkyBird.WinRack.Core.Foundation.Updates;

/// <summary>
/// Source-generated DTO for the GitHub Releases API <c>latest</c> payload.
/// </summary>
/// <param name="TagName">Release tag name (for example, <c>v1.2.0</c>).</param>
/// <param name="HtmlUrl">Public release webpage URL.</param>
/// <param name="Prerelease">Whether the release is marked as pre-release.</param>
/// <param name="Draft">Whether the release is still a draft.</param>
/// <param name="PublishedAt">Optional publication timestamp.</param>
public sealed record GitHubReleaseDto(
    [property: JsonPropertyName("tag_name")] string? TagName,
    [property: JsonPropertyName("html_url")] Uri? HtmlUrl,
    [property: JsonPropertyName("prerelease")] bool Prerelease,
    [property: JsonPropertyName("draft")] bool Draft,
    [property: JsonPropertyName("published_at")] DateTimeOffset? PublishedAt);

/// <summary>
/// Performs on-demand read-only update checks against GitHub Releases without cookies or device fingerprints.
/// </summary>
public sealed class GitHubReleaseUpdateChecker : IManualUpdateChecker, IDisposable
{
    /// <summary>
    /// Default GitHub Releases API endpoint for WinRack.
    /// </summary>
    public static readonly Uri DefaultLatestReleaseUri = new("https://api.github.com/repos/liusxml/winrack/releases/latest");

    /// <summary>
    /// Default HTTP request timeout (10,000 ms).
    /// </summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMilliseconds(10_000);

    private readonly HttpClient _httpClient;
    private readonly Uri _latestReleaseEndpoint;
    private readonly TimeProvider _timeProvider;
    private bool _disposed;

    /// <summary>
    /// Initializes a new <see cref="GitHubReleaseUpdateChecker"/>.
    /// </summary>
    /// <param name="messageHandler">Optional custom message handler for testing; when <see langword="null"/>, a cookie-free handler is created.</param>
    /// <param name="latestReleaseEndpoint">Optional endpoint override; defaults to <see cref="DefaultLatestReleaseUri"/>.</param>
    /// <param name="timeProvider">Optional time provider; defaults to <see cref="TimeProvider.System"/>.</param>
    public GitHubReleaseUpdateChecker(
        HttpMessageHandler? messageHandler = null,
        Uri? latestReleaseEndpoint = null,
        TimeProvider? timeProvider = null)
    {
        _latestReleaseEndpoint = latestReleaseEndpoint ?? DefaultLatestReleaseUri;
        _timeProvider = timeProvider ?? TimeProvider.System;

        if (messageHandler is null)
        {
            var handler = new SocketsHttpHandler
            {
                UseCookies = false,
                AllowAutoRedirect = false,
            };
            _httpClient = new HttpClient(handler, disposeHandler: true);
        }
        else
        {
            _httpClient = new HttpClient(messageHandler, disposeHandler: false);
        }

        _httpClient.Timeout = Timeout.InfiniteTimeSpan;
    }

    /// <inheritdoc />
    public async Task<WinRackResult<UpdateCheckResult>> CheckForUpdatesAsync(
        string currentVersion,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!TryParseSemVer(currentVersion, out var parsedCurrent))
        {
            return WinRackResult.Fail<UpdateCheckResult>(
                WinRackErrorCode.ValidationFailed,
                "Current version must be a valid semantic version.");
        }

        using var timeoutCts = new CancellationTokenSource(DefaultTimeout, _timeProvider);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, _latestReleaseEndpoint);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("WinRack", parsedCurrent.CoreVersionString));
            request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");

            using var response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return WinRackResult.Fail<UpdateCheckResult>(
                    WinRackErrorCode.NetworkError,
                    string.Create(CultureInfo.InvariantCulture, $"HTTP {(int)response.StatusCode}"));
            }

            await using var stream = await response.Content
                .ReadAsStreamAsync(linkedCts.Token)
                .ConfigureAwait(false);

            var release = await JsonSerializer
                .DeserializeAsync(stream, FoundationJsonContext.Default.GitHubReleaseDto, linkedCts.Token)
                .ConfigureAwait(false);

            if (release is null || release.Draft || release.Prerelease)
            {
                return WinRackResult.Fail<UpdateCheckResult>(
                    WinRackErrorCode.NetworkError,
                    "Latest release payload did not contain a published stable release.");
            }

            if (!TryParseSemVer(release.TagName, out var parsedLatest))
            {
                return WinRackResult.Fail<UpdateCheckResult>(
                    WinRackErrorCode.NetworkError,
                    "Release tag_name is missing or invalid.");
            }

            if (release.HtmlUrl is null ||
                !release.HtmlUrl.IsAbsoluteUri ||
                (release.HtmlUrl.Scheme != Uri.UriSchemeHttps && release.HtmlUrl.Scheme != Uri.UriSchemeHttp))
            {
                return WinRackResult.Fail<UpdateCheckResult>(
                    WinRackErrorCode.NetworkError,
                    "Release html_url is missing or uses an unsupported URI scheme.");
            }

            var isUpdateAvailable = CompareSemVer(parsedLatest, parsedCurrent) > 0;
            return WinRackResult.Ok(new UpdateCheckResult(
                isUpdateAvailable,
                parsedCurrent.NormalizedVersion,
                parsedLatest.NormalizedVersion,
                release.HtmlUrl,
                release.PublishedAt));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return WinRackResult.Fail<UpdateCheckResult>(
                WinRackErrorCode.Cancelled,
                "Update check was cancelled.");
        }
        catch (OperationCanceledException)
        {
            return WinRackResult.Fail<UpdateCheckResult>(
                WinRackErrorCode.NetworkError,
                "Update check timed out.");
        }
        catch (HttpRequestException ex)
        {
            return WinRackResult.Fail<UpdateCheckResult>(WinRackErrorCode.NetworkError, ex.Message);
        }
        catch (IOException ex)
        {
            return WinRackResult.Fail<UpdateCheckResult>(WinRackErrorCode.NetworkError, ex.Message);
        }
        catch (JsonException)
        {
            return WinRackResult.Fail<UpdateCheckResult>(
                WinRackErrorCode.NetworkError,
                "Failed to parse GitHub release response.");
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _httpClient.Dispose();
    }

    private static bool TryParseSemVer(string? input, out ParsedSemVer result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        var trimmed = input.Trim();
        if (trimmed[0] is 'v' or 'V')
        {
            trimmed = trimmed[1..];
        }

        var plusIndex = trimmed.IndexOf('+', StringComparison.Ordinal);
        if (plusIndex >= 0)
        {
            trimmed = trimmed[..plusIndex];
        }

        string? prerelease = null;
        var dashIndex = trimmed.IndexOf('-', StringComparison.Ordinal);
        if (dashIndex >= 0)
        {
            prerelease = trimmed[(dashIndex + 1)..];
            if (string.IsNullOrWhiteSpace(prerelease))
            {
                return false;
            }

            trimmed = trimmed[..dashIndex];
        }

        var parts = trimmed.Split('.');
        if (parts.Length is < 2 or > 3)
        {
            return false;
        }

        if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minor))
        {
            return false;
        }

        var patch = 0;
        if (parts.Length == 3 && !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out patch))
        {
            return false;
        }

        var coreVersion = string.Create(CultureInfo.InvariantCulture, $"{major}.{minor}.{patch}");
        var normalized = prerelease is null
            ? coreVersion
            : string.Create(CultureInfo.InvariantCulture, $"{coreVersion}-{prerelease}");

        result = new ParsedSemVer(major, minor, patch, prerelease, coreVersion, normalized);
        return true;
    }

    private static int CompareSemVer(ParsedSemVer left, ParsedSemVer right)
    {
        var majorCmp = left.Major.CompareTo(right.Major);
        if (majorCmp != 0)
        {
            return majorCmp;
        }

        var minorCmp = left.Minor.CompareTo(right.Minor);
        if (minorCmp != 0)
        {
            return minorCmp;
        }

        var patchCmp = left.Patch.CompareTo(right.Patch);
        if (patchCmp != 0)
        {
            return patchCmp;
        }

        if (left.Prerelease is null && right.Prerelease is null)
        {
            return 0;
        }

        if (left.Prerelease is null)
        {
            return 1;
        }

        if (right.Prerelease is null)
        {
            return -1;
        }

        var leftIds = left.Prerelease.Split('.');
        var rightIds = right.Prerelease.Split('.');
        var count = Math.Min(leftIds.Length, rightIds.Length);

        for (var i = 0; i < count; i++)
        {
            var leftIsNum = int.TryParse(leftIds[i], NumberStyles.None, CultureInfo.InvariantCulture, out var leftNum);
            var rightIsNum = int.TryParse(rightIds[i], NumberStyles.None, CultureInfo.InvariantCulture, out var rightNum);

            if (leftIsNum && rightIsNum)
            {
                var numCmp = leftNum.CompareTo(rightNum);
                if (numCmp != 0)
                {
                    return numCmp;
                }
            }
            else if (leftIsNum != rightIsNum)
            {
                return leftIsNum ? -1 : 1;
            }
            else
            {
                var strCmp = string.CompareOrdinal(leftIds[i], rightIds[i]);
                if (strCmp != 0)
                {
                    return strCmp;
                }
            }
        }

        return leftIds.Length.CompareTo(rightIds.Length);
    }

    private readonly record struct ParsedSemVer(
        int Major,
        int Minor,
        int Patch,
        string? Prerelease,
        string CoreVersionString,
        string NormalizedVersion);
}
