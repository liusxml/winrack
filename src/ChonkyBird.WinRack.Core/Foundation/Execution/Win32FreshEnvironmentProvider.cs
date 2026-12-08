using System.Collections;
using System.Collections.Immutable;
using ChonkyBird.WinRack.Core.Foundation.Interop;

namespace ChonkyBird.WinRack.Core.Foundation.Execution;

/// <summary>
/// Rebuilds expanded <c>HKLM + HKCU + Volatile</c> environment blocks via Win32 <c>CreateEnvironmentBlock</c>
/// and selectively overlays the 11 whitelisted process variables.
/// </summary>
public sealed class Win32FreshEnvironmentProvider : IFreshEnvironmentProvider
{
    /// <summary>
    /// The exact whitelist of process-level environment variables overlaid onto the fresh Registry block.
    /// </summary>
    public static readonly ImmutableArray<string> WhitelistedProcessVariables =
    [
        "WINRACK_HOME",
        "WINRACK_ALLOW_CUSTOM_HOME",
        "SCOOP",
        "SCOOP_GLOBAL",
        "VFOX_HOME",
        "XDG_CONFIG_HOME",
        "HTTP_PROXY",
        "HTTPS_PROXY",
        "NO_PROXY",
        "NO_COLOR",
        "SSH_AUTH_SOCK",
    ];

    private readonly Func<IReadOnlyDictionary<string, string>> _freshBlockReader;
    private readonly Func<IReadOnlyDictionary<string, string>> _currentProcessEnvironmentReader;

    /// <summary>
    /// Initializes a new <see cref="Win32FreshEnvironmentProvider"/> backed by Win32
    /// <see cref="Win32EnvironmentInterop.ReadFreshUserEnvironmentBlock"/> and <see cref="Environment.GetEnvironmentVariables()"/>.
    /// </summary>
    public Win32FreshEnvironmentProvider()
        : this(Win32EnvironmentInterop.ReadFreshUserEnvironmentBlock, ReadCurrentProcessEnvironment)
    {
    }

    /// <summary>
    /// Initializes a new <see cref="Win32FreshEnvironmentProvider"/> with injectable environment readers for testing.
    /// </summary>
    /// <param name="freshBlockReader">Delegate returning fresh expanded Registry environment entries.</param>
    /// <param name="currentProcessEnvironmentReader">Delegate returning current process environment entries.</param>
    public Win32FreshEnvironmentProvider(
        Func<IReadOnlyDictionary<string, string>> freshBlockReader,
        Func<IReadOnlyDictionary<string, string>> currentProcessEnvironmentReader)
    {
        ArgumentNullException.ThrowIfNull(freshBlockReader);
        ArgumentNullException.ThrowIfNull(currentProcessEnvironmentReader);

        _freshBlockReader = freshBlockReader;
        _currentProcessEnvironmentReader = currentProcessEnvironmentReader;
    }

    /// <inheritdoc />
    public IReadOnlyDictionary<string, string> GetFreshEnvironment()
    {
        var fresh = _freshBlockReader();
        var current = _currentProcessEnvironmentReader();
        var merged = new Dictionary<string, string>(fresh.Count, StringComparer.OrdinalIgnoreCase);

        foreach (var entry in fresh.Where(item => !string.IsNullOrEmpty(item.Key)))
        {
            merged[entry.Key] = entry.Value;
        }

        foreach (var whitelistedKey in WhitelistedProcessVariables)
        {
            if (current.TryGetValue(whitelistedKey, out var value) && value is not null)
            {
                merged[whitelistedKey] = value;
            }
        }

        return merged;
    }

    /// <inheritdoc />
    public IReadOnlyDictionary<string, string?> BuildChildEnvironmentOverrides()
    {
        var merged = GetFreshEnvironment();
        var current = _currentProcessEnvironmentReader();
        var overrides = new Dictionary<string, string?>(merged.Count + current.Count, StringComparer.OrdinalIgnoreCase);

        foreach (var entry in merged)
        {
            overrides[entry.Key] = entry.Value;
        }

        foreach (var currentKey in current.Keys.Where(key => !string.IsNullOrEmpty(key) && !merged.ContainsKey(key)))
        {
            overrides[currentKey] = null;
        }

        return overrides;
    }

    private static Dictionary<string, string> ReadCurrentProcessEnvironment()
    {
        var raw = Environment.GetEnvironmentVariables();
        var result = new Dictionary<string, string>(raw.Count, StringComparer.OrdinalIgnoreCase);

        foreach (DictionaryEntry entry in raw)
        {
            if (entry.Key is string key && !string.IsNullOrEmpty(key) && entry.Value is string value)
            {
                result[key] = value;
            }
        }

        return result;
    }
}
