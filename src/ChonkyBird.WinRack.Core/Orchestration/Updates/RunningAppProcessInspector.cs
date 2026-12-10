using System.Collections.Frozen;
using System.ComponentModel;
using System.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Interop;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Scoop.Paths;

namespace ChonkyBird.WinRack.Core.Orchestration.Updates;

/// <summary>
/// Default on-demand implementation of <see cref="IRunningAppProcessInspector"/> backed by
/// <see cref="Win32ProcessQueryInterop.EnumerateRunningProcesses"/>.
/// </summary>
public sealed class RunningAppProcessInspector : IRunningAppProcessInspector
{
    private static readonly FrozenSet<string> InteractiveShellExecutableStems = FrozenSet.ToFrozenSet(
        ["pwsh", "powershell", "windowsterminal", "wt", "cmd", "conhost", "openconsole"],
        StringComparer.OrdinalIgnoreCase);

    private readonly IScoopPathResolver _scoopPathResolver;
    private readonly WinRackSettingsStore? _settingsStore;
    private readonly Func<IReadOnlyList<RunningProcessImageInfo>> _processEnumerator;
    private readonly Func<int, bool> _hasMainWindowProbe;
    private readonly Func<int, bool> _canTerminateProbe;

    /// <summary>
    /// Initializes a new <see cref="RunningAppProcessInspector"/>.
    /// </summary>
    /// <param name="scoopPathResolver">Scoop path resolver locating User and Global roots.</param>
    /// <param name="settingsStore">Optional settings store supplying <c>customScoopRoot</c>.</param>
    /// <param name="processEnumerator">Optional process enumerator override for testing.</param>
    /// <param name="hasMainWindowProbe">Optional main-window handle probe override for testing.</param>
    /// <param name="canTerminateProbe">Optional elevation/terminate permission probe override for testing.</param>
    public RunningAppProcessInspector(
        IScoopPathResolver scoopPathResolver,
        WinRackSettingsStore? settingsStore = null,
        Func<IReadOnlyList<RunningProcessImageInfo>>? processEnumerator = null,
        Func<int, bool>? hasMainWindowProbe = null,
        Func<int, bool>? canTerminateProbe = null)
    {
        ArgumentNullException.ThrowIfNull(scoopPathResolver);

        _scoopPathResolver = scoopPathResolver;
        _settingsStore = settingsStore;
        _processEnumerator = processEnumerator ?? Win32ProcessQueryInterop.EnumerateRunningProcesses;
        _hasMainWindowProbe = hasMainWindowProbe ?? DefaultHasMainWindow;
        _canTerminateProbe = canTerminateProbe ?? Win32ProcessQueryInterop.CanTerminateProcess;
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<IReadOnlyList<RunningAppOccupancy>>> InspectOccupiedAppsAsync(
        IReadOnlyCollection<string>? filterAppNames = null,
        WinRackSettings? settings = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var effectiveSettings = settings;
        if (effectiveSettings is null && _settingsStore is not null)
        {
            var loadRes = await _settingsStore.LoadReadOnlyNoRepairAsync(cancellationToken).ConfigureAwait(false);
            if (loadRes.TryGetSuccess(out var loaded))
            {
                effectiveSettings = loaded.Settings;
            }
        }

        var rootsRes = _scoopPathResolver.Resolve(effectiveSettings);
        if (!rootsRes.TryGetSuccess(out var roots))
        {
            rootsRes.TryGetFailure(out var rootFail);
            return WinRackResult.Fail<IReadOnlyList<RunningAppOccupancy>>(rootFail.Code, rootFail.Detail, rootFail.Parameters);
        }

        var userAppsPrefix = BuildNormalizedAppsPrefix(roots.UserRoot);
        var globalAppsPrefix = BuildNormalizedAppsPrefix(roots.GlobalRoot);
        if (userAppsPrefix is null && globalAppsPrefix is null)
        {
            return WinRackResult.Ok<IReadOnlyList<RunningAppOccupancy>>([]);
        }

        var filterSet = filterAppNames is { Count: > 0 }
            ? filterAppNames
                .Where(static name => !string.IsNullOrWhiteSpace(name))
                .Select(static name => name.Trim())
                .ToFrozenSet(StringComparer.OrdinalIgnoreCase)
            : null;

        var runningProcesses = _processEnumerator();
        var grouped = new Dictionary<(string AppName, bool IsGlobal), List<RunningAppProcessMatch>>(
            new AppScopeKeyComparer());

        foreach (var proc in runningProcesses)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(proc.FullImagePath) ||
                !LocalPathGuard.TryNormalizeLocalPath(proc.FullImagePath, out var normalizedImagePath))
            {
                continue;
            }

            if (!TryExtractScoopApp(normalizedImagePath, userAppsPrefix, globalAppsPrefix, out var appName, out var isGlobal))
            {
                continue;
            }

            if (filterSet is not null && !filterSet.Contains(appName))
            {
                continue;
            }

            var isShell = IsInteractiveShellExecutable(proc.ExecutableName, normalizedImagePath);
            var isElevatedOrInaccessible = proc.AccessDenied || !_canTerminateProbe(proc.ProcessId);
            var hasMainWindow = !isElevatedOrInaccessible && _hasMainWindowProbe(proc.ProcessId);

            var key = (appName, isGlobal);
            if (!grouped.TryGetValue(key, out var list))
            {
                list = [];
                grouped[key] = list;
            }

            list.Add(new RunningAppProcessMatch(
                proc.ProcessId,
                proc.ExecutableName,
                normalizedImagePath,
                hasMainWindow,
                isElevatedOrInaccessible,
                isShell));
        }

        var occupancies = grouped
            .OrderBy(static kv => kv.Key.AppName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static kv => kv.Key.IsGlobal)
            .Select(static kv => new RunningAppOccupancy(
                kv.Key.AppName,
                kv.Key.IsGlobal,
                kv.Value,
                kv.Value.Any(static p => p.IsElevatedOrInaccessible),
                kv.Value.Any(static p => p.IsInteractiveShellOrTerminal)))
            .ToArray();

        return WinRackResult.Ok<IReadOnlyList<RunningAppOccupancy>>(occupancies);
    }

    /// <summary>
    /// Determines whether an executable name or path represents an interactive shell or terminal host that
    /// WinRack must never automatically close.
    /// </summary>
    /// <param name="executableName">Process base executable name.</param>
    /// <param name="fullImagePath">Optional full image path.</param>
    /// <returns><see langword="true"/> when protected; otherwise, <see langword="false"/>.</returns>
    public static bool IsInteractiveShellExecutable(string? executableName, string? fullImagePath = null)
    {
        var candidate = !string.IsNullOrWhiteSpace(executableName)
            ? executableName
            : Path.GetFileName(fullImagePath);
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        var stem = Path.GetFileNameWithoutExtension(candidate.Trim());
        return InteractiveShellExecutableStems.Contains(stem);
    }

    /// <summary>
    /// Rewrites a versioned Scoop executable path (<c>&lt;ScoopRoot&gt;\apps\&lt;app&gt;\&lt;version&gt;\...</c>)
    /// to its stable <c>current</c> junction path (<c>&lt;ScoopRoot&gt;\apps\&lt;app&gt;\current\...</c>) for safe post-update relaunch.
    /// </summary>
    /// <param name="fullImagePath">Previously running process image path.</param>
    /// <param name="scoopAppsRoot">Normalized <c>&lt;ScoopRoot&gt;\apps</c> directory path.</param>
    /// <param name="appName">Scoop application directory name.</param>
    /// <returns>Stable <c>current</c>-junction executable path when remappable; otherwise, <see langword="null"/>.</returns>
    public static string? RemapExecutableToCurrentJunction(
        string? fullImagePath,
        string? scoopAppsRoot,
        string appName)
    {
        if (string.IsNullOrWhiteSpace(fullImagePath) ||
            string.IsNullOrWhiteSpace(scoopAppsRoot) ||
            string.IsNullOrWhiteSpace(appName) ||
            !LocalPathGuard.TryNormalizeLocalPath(fullImagePath, out var safeImage) ||
            !LocalPathGuard.TryNormalizeLocalPath(scoopAppsRoot, out var safeAppsRoot))
        {
            return null;
        }

        var appPrefix = Path.Combine(safeAppsRoot, appName.Trim()) + Path.DirectorySeparatorChar;
        if (!safeImage.StartsWith(appPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var remainder = safeImage[appPrefix.Length..];
        var nextSep = remainder.IndexOf(Path.DirectorySeparatorChar);
        if (nextSep <= 0 || nextSep >= remainder.Length - 1)
        {
            return null;
        }

        var relativeWithinVersion = remainder[(nextSep + 1)..];
        var remapped = Path.Combine(safeAppsRoot, appName.Trim(), "current", relativeWithinVersion);
        return LocalPathGuard.TryNormalizeLocalPath(remapped, out var safeRemapped)
            ? safeRemapped
            : null;
    }

    private static string? BuildNormalizedAppsPrefix(string? rawRoot)
    {
        if (string.IsNullOrWhiteSpace(rawRoot) || !LocalPathGuard.TryNormalizeLocalPath(rawRoot, out var safeRoot))
        {
            return null;
        }

        return Path.Combine(safeRoot, "apps") + Path.DirectorySeparatorChar;
    }

    private static bool TryExtractScoopApp(
        string normalizedImagePath,
        string? userAppsPrefix,
        string? globalAppsPrefix,
        out string appName,
        out bool isGlobal)
    {
        if (userAppsPrefix is not null &&
            TryExtractAppNameFromPrefix(normalizedImagePath, userAppsPrefix, out appName))
        {
            isGlobal = false;
            return true;
        }

        if (globalAppsPrefix is not null &&
            TryExtractAppNameFromPrefix(normalizedImagePath, globalAppsPrefix, out appName))
        {
            isGlobal = true;
            return true;
        }

        appName = string.Empty;
        isGlobal = false;
        return false;
    }

    private static bool TryExtractAppNameFromPrefix(string normalizedImagePath, string appsPrefix, out string appName)
    {
        if (!normalizedImagePath.StartsWith(appsPrefix, StringComparison.OrdinalIgnoreCase))
        {
            appName = string.Empty;
            return false;
        }

        var remainder = normalizedImagePath[appsPrefix.Length..];
        var sepIndex = remainder.IndexOf(Path.DirectorySeparatorChar);
        if (sepIndex <= 0)
        {
            appName = string.Empty;
            return false;
        }

        appName = remainder[..sepIndex];
        return true;
    }

    private static bool DefaultHasMainWindow(int processId)
    {
        try
        {
            using var proc = Process.GetProcessById(processId);
            return proc.MainWindowHandle != 0;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    private sealed class AppScopeKeyComparer : IEqualityComparer<(string AppName, bool IsGlobal)>
    {
        public bool Equals((string AppName, bool IsGlobal) x, (string AppName, bool IsGlobal) y)
            => x.IsGlobal == y.IsGlobal &&
               string.Equals(x.AppName, y.AppName, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string AppName, bool IsGlobal) obj)
            => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.AppName), obj.IsGlobal);
    }
}
