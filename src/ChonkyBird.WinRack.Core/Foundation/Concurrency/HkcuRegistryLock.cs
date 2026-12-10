using System.Diagnostics;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using ChonkyBird.WinRack.Core.Foundation.Errors;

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
    private static readonly TimeSpan DeletePendingRetryBudget = TimeSpan.FromMilliseconds(250);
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

    public static async ValueTask<WinRackResult<IAsyncDisposable>> TryAcquireAsync(
        string scopeToken,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        string? lockRootDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeToken);

        var effectiveRoot = string.IsNullOrWhiteSpace(lockRootDirectory)
            ? LockRootDirectory
            : lockRootDirectory;

        var hashHex = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(scopeToken)))[..24];
        var lockPath = Path.Combine(effectiveRoot, $"hkcu-{hashHex}.lock");
        var startTimestamp = Stopwatch.GetTimestamp();

        try
        {
            Directory.CreateDirectory(effectiveRoot);

            var isCustomScope = !IsStandardProductionScope(scopeToken);
            var deletePendingDeadline = timeout < DeletePendingRetryBudget ? timeout : DeletePendingRetryBudget;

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
                    var cleanupPath = isCustomScope ? lockPath : null;
                    return WinRackResult.Ok<IAsyncDisposable>(new ScopeLease(stream, cleanupPath));
                }
                catch (IOException ex) when (ex.HResult == HResultSharingViolation || ex.HResult == HResultLockViolation)
                {
                    if (Stopwatch.GetElapsedTime(startTimestamp) >= timeout)
                    {
                        return WinRackResult.Fail<IAsyncDisposable>(
                            WinRackErrorCode.LockBusy,
                            $"Another WinRack instance holds the HKCU lock for scope '{scopeToken}'.");
                    }

                    await Task.Delay(RetryPollInterval, cancellationToken).ConfigureAwait(false);
                }
                catch (UnauthorizedAccessException) when (isCustomScope && Stopwatch.GetElapsedTime(startTimestamp) < deletePendingDeadline)
                {
                    // NTFS returns ERROR_ACCESS_DENIED briefly while a contender's File.Delete is still STATUS_DELETE_PENDING.
                    await Task.Delay(RetryPollInterval, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return WinRackResult.Fail<IAsyncDisposable>(WinRackErrorCode.GeneralError, ex.Message);
        }
    }

    public static async ValueTask<WinRackResult<IAsyncDisposable>> TryAcquireManyAsync(
        IReadOnlyList<string> scopeTokens,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        string? lockRootDirectory = null)
    {
        if (scopeTokens.Count == 0)
        {
            return WinRackResult.Ok<IAsyncDisposable>(new CompositeLease([]));
        }

        var orderedDistinct = scopeTokens
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static s => s, StringComparer.Ordinal)
            .ToArray();

        var acquired = new List<IAsyncDisposable>(orderedDistinct.Length);
        foreach (var token in orderedDistinct)
        {
            WinRackResult<IAsyncDisposable> leaseResult;
            try
            {
                leaseResult = await TryAcquireAsync(token, timeout, cancellationToken, lockRootDirectory)
                    .ConfigureAwait(false);
            }
            catch
            {
                await DisposeAllAsync(acquired).ConfigureAwait(false);
                throw;
            }

            if (!leaseResult.TryGetSuccess(out var lease))
            {
                await DisposeAllAsync(acquired).ConfigureAwait(false);
                leaseResult.TryGetFailure(out var failure);
                return WinRackResult.Fail<IAsyncDisposable>(failure.Code, failure.Detail, failure.Parameters);
            }

            acquired.Add(lease);
        }

        return WinRackResult.Ok<IAsyncDisposable>(new CompositeLease(acquired));
    }

    private static async ValueTask DisposeAllAsync(List<IAsyncDisposable> leases)
    {
        for (var i = leases.Count - 1; i >= 0; i--)
        {
            await leases[i].DisposeAsync().ConfigureAwait(false);
        }
    }

    private static bool IsStandardProductionScope(string scopeToken)
        => string.Equals(scopeToken, "environment", StringComparison.Ordinal) ||
           string.Equals(scopeToken, @"software\classes", StringComparison.Ordinal);

    private static string ResolveLockRootDirectory()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var baseDir = !string.IsNullOrWhiteSpace(localAppData)
            ? localAppData
            : Path.GetTempPath();
        return Path.Combine(baseDir, "WinRack", "locks");
    }

    private sealed class ScopeLease(FileStream stream, string? cleanupLockPath) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(cleanupLockPath))
            {
                try
                {
                    File.Delete(cleanupLockPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Another contender already reopened the lock file; leave it in place.
                }
            }
        }
    }

    private sealed class CompositeLease(List<IAsyncDisposable> leases) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await DisposeAllAsync(leases).ConfigureAwait(false);
    }
}
