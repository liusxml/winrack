using System.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Presentation.Services;

namespace ChonkyBird.WinRack.App.Services;

/// <summary>
/// Opens validated local folders/files in Windows Explorer and launches safe <c>http://</c>/<c>https://</c> URLs.
/// </summary>
public sealed class ShellLauncherService : IShellLauncher
{
    /// <inheritdoc />
    public void RevealInExplorer(string filePath)
    {
        if (!LocalPathGuard.TryNormalizeLocalPath(filePath, out var safePath) ||
            safePath.Contains('"', StringComparison.Ordinal))
        {
            return;
        }

        if (File.Exists(safePath))
        {
            var explorerPath = ResolveExplorerExecutablePath();
            var startInfo = new ProcessStartInfo
            {
                FileName = explorerPath,
                Arguments = $"/select,\"{safePath}\"",
                UseShellExecute = false,
            };
            using var process = Process.Start(startInfo);
            return;
        }

        if (Directory.Exists(safePath))
        {
            var explorerPath = ResolveExplorerExecutablePath();
            var startInfo = new ProcessStartInfo
            {
                FileName = explorerPath,
                UseShellExecute = false,
            };
            startInfo.ArgumentList.Add(safePath);
            using var process = Process.Start(startInfo);
        }
    }

    private static string ResolveExplorerExecutablePath()
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");

    /// <inheritdoc />
    public void OpenUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url) ||
            !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
            (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = uri.AbsoluteUri,
            UseShellExecute = true,
        };
        using var process = Process.Start(startInfo);
    }
}
