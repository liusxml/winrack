using System.Reflection;

namespace ChonkyBird.WinRack.Core;

/// <summary>
/// Assembly marker for <c>ChonkyBird.WinRack.Core</c>.
/// </summary>
public static class WinRackCoreAssembly
{
    /// <summary>
    /// Gets the core assembly instance.
    /// </summary>
    public static Assembly Assembly => typeof(WinRackCoreAssembly).Assembly;
}
