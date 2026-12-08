using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Errors;

namespace ChonkyBird.WinRack.Core.Foundation.Paths;

/// <summary>
/// Resolves the canonical WinRack data root and managed storage locations.
/// </summary>
public interface IWinRackPathProvider
{
    /// <summary>
    /// Gets the resolved WinRack data root directory.
    /// </summary>
    string DataRoot { get; }

    /// <summary>
    /// Gets a value indicating whether WinRack is running in portable directory mode.
    /// </summary>
    bool IsPortableMode { get; }

    /// <summary>
    /// Gets a value indicating whether <c>WINRACK_HOME</c> was activated via <c>WINRACK_ALLOW_CUSTOM_HOME=1</c>.
    /// </summary>
    bool IsCustomHomeActive { get; }

    /// <summary>
    /// Gets the path to <c>settings.json</c>.
    /// </summary>
    string SettingsFilePath { get; }

    /// <summary>
    /// Gets the path to <c>shortcuts.json</c>.
    /// </summary>
    string ShortcutsFilePath { get; }

    /// <summary>
    /// Gets the directory storing cross-process lock files.
    /// </summary>
    string LocksDirectory { get; }

    /// <summary>
    /// Gets the directory storing configuration rollback snapshots.
    /// </summary>
    string SnapshotsDirectory { get; }

    /// <summary>
    /// Gets the directory storing compiled cache files.
    /// </summary>
    string CacheDirectory { get; }

    /// <summary>
    /// Gets the binary Scoop catalog index path (<c>cache/scoop-catalog.idx</c>).
    /// </summary>
    string CatalogIndexFilePath { get; }

    /// <summary>
    /// Gets the directory storing per-role rolling log files.
    /// </summary>
    string LogsDirectory { get; }

    /// <summary>
    /// Gets the directory storing per-role JSONL audit logs.
    /// </summary>
    string AuditDirectory { get; }

    /// <summary>
    /// Gets the directory storing WinRack Run <c>.lnk</c> and <c>.url</c> launcher entries.
    /// </summary>
    string RunDirectory { get; }

    /// <summary>
    /// Returns the lock file path for the specified <see cref="LockDomain"/>.
    /// </summary>
    /// <param name="domain">The domain whose lock file path is requested.</param>
    /// <returns>The full path to the domain lock file.</returns>
    string GetLockFilePath(LockDomain domain);

    /// <summary>
    /// Ensures the data root and all managed subdirectories exist on disk.
    /// </summary>
    /// <returns>A <see cref="WinRackResult"/> indicating success or structured I/O failure.</returns>
    WinRackResult EnsureDirectoriesExist();
}
