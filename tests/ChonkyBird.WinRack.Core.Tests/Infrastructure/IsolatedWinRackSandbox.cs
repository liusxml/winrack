using ChonkyBird.WinRack.Core.Foundation.Paths;
using Microsoft.Extensions.Time.Testing;

namespace ChonkyBird.WinRack.Core.Tests.Infrastructure;

public sealed class IsolatedWinRackSandbox : IDisposable
{
    public IsolatedWinRackSandbox()
    {
        RootDirectory = Path.Combine(
            Path.GetTempPath(),
            "WinRackTests",
            Guid.NewGuid().ToString("N"));
        AppDirectory = Path.Combine(RootDirectory, "app");
        UserProfileDirectory = Path.Combine(RootDirectory, "profile");
        CustomHomeDirectory = Path.Combine(RootDirectory, "custom-home");
        FallbackTempDirectory = Path.Combine(RootDirectory, "crash-temp");

        Directory.CreateDirectory(AppDirectory);
        Directory.CreateDirectory(UserProfileDirectory);
        Directory.CreateDirectory(CustomHomeDirectory);
        Directory.CreateDirectory(FallbackTempDirectory);

        TimeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero));
    }

    public string RootDirectory { get; }

    public string AppDirectory { get; }

    public string UserProfileDirectory { get; }

    public string CustomHomeDirectory { get; }

    public string FallbackTempDirectory { get; }

    public FakeTimeProvider TimeProvider { get; }

    public WinRackPathProvider CreatePathProvider(
        bool allowCustomHome = false,
        string? customHome = null,
        bool createPortableMarker = false,
        bool createDataDirectory = false)
    {
        if (createPortableMarker)
        {
            File.WriteAllText(Path.Combine(AppDirectory, ".portable"), string.Empty);
        }

        if (createDataDirectory)
        {
            Directory.CreateDirectory(Path.Combine(AppDirectory, "data"));
        }

        var env = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [WinRackPathProvider.AllowCustomHomeVariable] = allowCustomHome ? "1" : "0",
            [WinRackPathProvider.CustomHomeVariable] = customHome ?? CustomHomeDirectory,
        };

        return new WinRackPathProvider(
            name => env.TryGetValue(name, out var value) ? value : null,
            AppDirectory,
            UserProfileDirectory);
    }

    public IReadOnlyDictionary<string, string> CreateEnvironmentOverrides(bool allowCustomHome = true)
    {
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [WinRackPathProvider.AllowCustomHomeVariable] = allowCustomHome ? "1" : "0",
            [WinRackPathProvider.CustomHomeVariable] = CustomHomeDirectory,
        };
    }

    public void Dispose()
    {
        if (!Directory.Exists(RootDirectory))
        {
            return;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(RootDirectory, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(RootDirectory, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup for temp directories.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup for temp directories.
        }
    }
}
