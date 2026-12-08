namespace ChonkyBird.WinRack.Core.Foundation.Execution;

/// <summary>
/// Builds a clean environment block from the Windows Registry and overlays strictly whitelisted variables
/// from the current process.
/// </summary>
public interface IFreshEnvironmentProvider
{
    /// <summary>
    /// Resolves the merged environment dictionary consisting of fresh Registry variables
    /// plus whitelisted overrides present in the current process.
    /// </summary>
    /// <returns>Case-insensitive environment dictionary.</returns>
    IReadOnlyDictionary<string, string> GetFreshEnvironment();

    /// <summary>
    /// Builds child-process environment overrides that apply fresh environment values and
    /// map stale non-whitelisted parent variables to <see langword="null"/> for removal.
    /// </summary>
    /// <returns>Nullable override dictionary suitable for process launchers such as <c>CliWrap</c>.</returns>
    IReadOnlyDictionary<string, string?> BuildChildEnvironmentOverrides();
}
