using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Errors;

namespace ChonkyBird.WinRack.Core.Foundation.Paths;

/// <summary>
/// Resolves the unified WinRack data root using portable-marker and sandbox anti-hijack guards.
/// </summary>
public sealed class WinRackPathProvider : IWinRackPathProvider
{
    /// <summary>
    /// Environment variable containing an explicit custom WinRack home directory.
    /// </summary>
    public const string CustomHomeVariable = "WINRACK_HOME";

    /// <summary>
    /// Environment variable opt-in guard that must equal <c>1</c> to honor <see cref="CustomHomeVariable"/>.
    /// </summary>
    public const string AllowCustomHomeVariable = "WINRACK_ALLOW_CUSTOM_HOME";

    /// <summary>
    /// Initializes a new <see cref="WinRackPathProvider"/> using the current process environment.
    /// </summary>
    public WinRackPathProvider()
        : this(
            Environment.GetEnvironmentVariable,
            AppContext.BaseDirectory,
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))
    {
    }

    /// <summary>
    /// Initializes a new <see cref="WinRackPathProvider"/> with explicit environment and base paths.
    /// </summary>
    /// <param name="getEnvironmentVariable">Delegate used to query environment variables.</param>
    /// <param name="appBaseDirectory">Directory containing the running WinRack executable.</param>
    /// <param name="userProfileDirectory">Fallback user profile directory (<c>%USERPROFILE%</c>).</param>
    public WinRackPathProvider(
        Func<string, string?> getEnvironmentVariable,
        string appBaseDirectory,
        string userProfileDirectory)
    {
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);
        ArgumentException.ThrowIfNullOrWhiteSpace(appBaseDirectory);

        var allowCustomHome = string.Equals(
            getEnvironmentVariable(AllowCustomHomeVariable)?.Trim(),
            "1",
            StringComparison.Ordinal);
        var customHome = getEnvironmentVariable(CustomHomeVariable)?.Trim();

        if (allowCustomHome && !string.IsNullOrWhiteSpace(customHome))
        {
            DataRoot = Path.GetFullPath(customHome);
            IsCustomHomeActive = true;
            IsPortableMode = false;
            return;
        }

        var normalizedBaseDir = Path.GetFullPath(appBaseDirectory);
        var portableMarkerPath = Path.Combine(normalizedBaseDir, ".portable");
        var portableDataDir = Path.Combine(normalizedBaseDir, "data");

        if (File.Exists(portableMarkerPath) || Directory.Exists(portableDataDir))
        {
            DataRoot = portableDataDir;
            IsPortableMode = true;
            IsCustomHomeActive = false;
            return;
        }

        var fallbackRoot = string.IsNullOrWhiteSpace(userProfileDirectory)
            ? normalizedBaseDir
            : Path.GetFullPath(userProfileDirectory);

        DataRoot = Path.Combine(fallbackRoot, ".winrack");
        IsPortableMode = false;
        IsCustomHomeActive = false;
    }

    /// <inheritdoc />
    public string DataRoot { get; }

    /// <inheritdoc />
    public bool IsPortableMode { get; }

    /// <inheritdoc />
    public bool IsCustomHomeActive { get; }

    /// <inheritdoc />
    public string SettingsFilePath => Path.Combine(DataRoot, "settings.json");

    /// <inheritdoc />
    public string ShortcutsFilePath => Path.Combine(DataRoot, "shortcuts.json");

    /// <inheritdoc />
    public string LocksDirectory => Path.Combine(DataRoot, "locks");

    /// <inheritdoc />
    public string SnapshotsDirectory => Path.Combine(DataRoot, "snapshots");

    /// <inheritdoc />
    public string CacheDirectory => Path.Combine(DataRoot, "cache");

    /// <inheritdoc />
    public string CatalogIndexFilePath => Path.Combine(CacheDirectory, "scoop-catalog.idx");

    /// <inheritdoc />
    public string LogsDirectory => Path.Combine(DataRoot, "logs");

    /// <inheritdoc />
    public string AuditDirectory => Path.Combine(DataRoot, "audit");

    /// <inheritdoc />
    public string RunDirectory => Path.Combine(DataRoot, "run");

    /// <inheritdoc />
    public string GetLockFilePath(LockDomain domain)
    {
        return Path.Combine(LocksDirectory, $"{domain.ToFileToken()}.lock");
    }

    /// <inheritdoc />
    public WinRackResult EnsureDirectoriesExist()
    {
        try
        {
            Directory.CreateDirectory(DataRoot);
            Directory.CreateDirectory(LocksDirectory);
            Directory.CreateDirectory(SnapshotsDirectory);
            Directory.CreateDirectory(CacheDirectory);
            Directory.CreateDirectory(LogsDirectory);
            Directory.CreateDirectory(AuditDirectory);
            Directory.CreateDirectory(RunDirectory);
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
        catch (NotSupportedException ex)
        {
            return WinRackResult.Fail(WinRackErrorCode.GeneralError, ex.Message);
        }
    }
}
