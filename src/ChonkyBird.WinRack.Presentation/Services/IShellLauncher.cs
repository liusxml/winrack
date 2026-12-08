namespace ChonkyBird.WinRack.Presentation.Services;

/// <summary>
/// Abstracts Windows Shell interactions for revealing local paths in Explorer and opening web URLs.
/// </summary>
public interface IShellLauncher
{
    /// <summary>
    /// Opens Explorer focused on or selecting <paramref name="filePath"/> after validating a safe local path.
    /// </summary>
    /// <param name="filePath">Validated local directory or file path.</param>
    void RevealInExplorer(string filePath);

    /// <summary>
    /// Opens an HTTP/HTTPS URL in the default browser.
    /// </summary>
    /// <param name="url">Validated external HTTP or HTTPS URL.</param>
    void OpenUrl(string url);
}

internal static class ShellLauncherExtensions
{
    public static void TryOpenExternalHttpUri(this IShellLauncher launcher, string? url)
    {
        if (Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var parsed) &&
            (string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            launcher.OpenUrl(parsed.AbsoluteUri);
        }
    }
}
