using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Scoop.Models;

namespace ChonkyBird.WinRack.Core.Scoop.Paths;

/// <summary>
/// Resolves user and global Scoop root directories and locates Scoop's upstream configuration file.
/// </summary>
public interface IScoopPathResolver
{
    /// <summary>
    /// Resolves the active user and global Scoop roots according to WinRack's 5-tier precedence chain.
    /// Returns a <see cref="WinRackErrorCode.ValidationFailed"/> failure if an explicit <c>customScoopRoot</c>
    /// setting is invalid or lacks <c>apps\scoop\current</c>.
    /// </summary>
    /// <param name="settings">Optional WinRack settings containing <c>customScoopRoot</c>.</param>
    /// <returns>The resolved Scoop roots or a validation failure.</returns>
    WinRackResult<ScoopRootResolution> Resolve(WinRackSettings? settings = null);

    /// <summary>
    /// Returns the path to Scoop's upstream user configuration file (<c>~/.config/scoop/config.json</c>
    /// or <c>$XDG_CONFIG_HOME/scoop/config.json</c>).
    /// </summary>
    /// <returns>Full local path to Scoop's <c>config.json</c>.</returns>
    string GetScoopConfigFilePath();
}
