using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace ChonkyBird.WinRack.Core.Foundation.Concurrency;

/// <summary>
/// Coordinates per-user HKCU registry mutations across independent WinRack data roots
/// (such as portable, user-profile, and custom <c>WINRACK_HOME</c> instances).
/// </summary>
internal static class HkcuRegistryLock
{
    private const int HResultSharingViolation = unchecked((int)0x80070020);
    private const int HResultLockViolation = unchecked((int)0x80070021);
    private static readonly TimeSpan RetryPollInterval = TimeSpan.FromMilliseconds(15);
    private static readonly string[] ContextMenuSuffixes =
    [
        @"\*\shell\addtowinrack\command",
        @"\*\shell\addtowinrack",
        @"\directory\shell\addtowinrack\command",
        @"\directory\shell\addtowinrack",
    ];

    private static readonly string LockRootDirectory = ResolveLockRootDirectory();

    public static string ResolveScopeToken(string subKey)
    {
        var normalized = subKey.Replace('/', '\\').Trim('\\').ToLowerInvariant();
        if (string.Equals(normalized, "environment", StringComparison.Ordinal))
        {
            return "environment";
        }

        var matchedSuffix = ContextMenuSuffixes.FirstOrDefault(
            suffix => normalized.EndsWith(suffix, StringComparison.Ordinal));
        return matchedSuffix is not null
            ? normalized[..^matchedSuffix.Length]
            : normalized;
    }

    public static async ValueTask<IAsyncDisposable?> TryAcquireAsync(
        string scopeToken,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeToken);

        Directory.CreateDirectory(LockRootDirectory);
        var hashHex = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(scopeToken)))[..24];
        var lockPath = Path.Combine(LockRootDirectory, $"hkcu-{hashHex}.lock");
        var startTimestamp = Stopwatch.GetTimestamp();

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var stream = new FileStream(
                    lockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.None);
                return new ScopeLease(stream);
            }
            catch (IOException ex) when (ex.HResult == HResultSharingViolation || ex.HResult == HResultLockViolation)
            {
                if (Stopwatch.GetElapsedTime(startTimestamp) >= timeout)
                {
                    return null;
                }

                await Task.Delay(RetryPollInterval, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public static async ValueTask<IAsyncDisposable?> TryAcquireManyAsync(
        IReadOnlyList<string> scopeTokens,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (scopeTokens.Count == 0)
        {
            return new CompositeLease([]);
        }

        var orderedDistinct = scopeTokens
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static s => s, StringComparer.Ordinal)
            .ToArray();

        var acquired = new List<IAsyncDisposable>(orderedDistinct.Length);
        foreach (var token in orderedDistinct)
        {
            IAsyncDisposable? lease;
            try
            {
                lease = await TryAcquireAsync(token, timeout, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await DisposeAllAsync(acquired).ConfigureAwait(false);
                throw;
            }

            if (lease is null)
            {
                await DisposeAllAsync(acquired).ConfigureAwait(false);
                return null;
            }

            acquired.Add(lease);
        }

        return new CompositeLease(acquired);
    }

    private static async ValueTask DisposeAllAsync(List<IAsyncDisposable> leases)
    {
        for (var i = leases.Count - 1; i >= 0; i--)
        {
            await leases[i].DisposeAsync().ConfigureAwait(false);
        }
    }

    private static string ResolveLockRootDirectory()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var baseDir = !string.IsNullOrWhiteSpace(localAppData)
            ? localAppData
            : Path.GetTempPath();
        return Path.Combine(baseDir, "WinRack", "locks");
    }

    private sealed class ScopeLease(FileStream stream) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => stream.DisposeAsync();
    }

    private sealed class CompositeLease(List<IAsyncDisposable> leases) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await DisposeAllAsync(leases).ConfigureAwait(false);
    }
}
