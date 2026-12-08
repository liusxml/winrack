using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;

namespace ChonkyBird.WinRack.Core.Foundation.Concurrency;

/// <summary>
/// File-backed cross-process lock manager enforcing canonical domain lock ordering
/// (<c>Settings -&gt; Scoop -&gt; Vfox -&gt; Launcher</c>) and strict non-locking guarantees for <see cref="ProcessRole.Uac"/>.
/// </summary>
public sealed class FileCrossProcessLockManager : ICrossProcessLockManager
{
    private const int HResultSharingViolation = unchecked((int)0x80070020);
    private const int HResultLockViolation = unchecked((int)0x80070021);
    private const int MaxLeaseFileBytes = 64 * 1024;

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> ProcessSemaphores =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly AsyncLocal<HeldLockFrame?> HeldLockStack = new();

    private readonly IWinRackPathProvider _pathProvider;
    private readonly string _normalizedDataRoot;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _pollInterval;

    /// <summary>
    /// Default contention timeout for CLI operations (<c>2,000 ms</c>).
    /// </summary>
    public static readonly TimeSpan CliDefaultTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Default contention timeout for desktop GUI operations (<c>10,000 ms</c>).
    /// </summary>
    public static readonly TimeSpan GuiDefaultTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Initializes a new instance of <see cref="FileCrossProcessLockManager"/>.
    /// </summary>
    /// <param name="pathProvider">Resolved WinRack path provider.</param>
    /// <param name="processRole">Executing process role.</param>
    /// <param name="timeProvider">Optional injectable time provider for lease timestamps.</param>
    /// <param name="pollInterval">Optional polling interval when retrying OS lock contention.</param>
    public FileCrossProcessLockManager(
        IWinRackPathProvider pathProvider,
        ProcessRole processRole,
        TimeProvider? timeProvider = null,
        TimeSpan? pollInterval = null)
    {
        ArgumentNullException.ThrowIfNull(pathProvider);

        if (!Enum.IsDefined(processRole))
        {
            throw new ArgumentOutOfRangeException(nameof(processRole), processRole, "Unknown process role.");
        }

        if (pollInterval is { } customPoll && customPoll <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(pollInterval), pollInterval, "Poll interval must be positive.");
        }

        _pathProvider = pathProvider;
        _normalizedDataRoot = NormalizePath(pathProvider.DataRoot);
        ProcessRole = processRole;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _pollInterval = pollInterval ?? TimeSpan.FromMilliseconds(15);
    }

    /// <inheritdoc />
    public ProcessRole ProcessRole { get; }

    /// <inheritdoc />
    public ValueTask<WinRackResult<ICrossProcessLockLease>> AcquireAsync(
        LockDomain domain,
        string operation,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(domain))
        {
            throw new ArgumentOutOfRangeException(nameof(domain), domain, "Unknown lock domain.");
        }

        return AcquireManyAsync([domain], operation, timeout, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<WinRackResult<ICrossProcessLockLease>> AcquireManyAsync(
        IEnumerable<LockDomain> domains,
        string operation,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        if (ProcessRole == ProcessRole.Uac)
        {
            throw new InvalidOperationException(
                "Elevated UAC workers (ProcessRole.Uac) must never acquire domain locks.");
        }

        ArgumentNullException.ThrowIfNull(domains);
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);

        if (timeout is { } customTimeout && customTimeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "Timeout cannot be negative.");
        }

        var orderedDomains = CanonicalizeDomains(domains);
        if (orderedDomains.Length == 0)
        {
            throw new ArgumentException("At least one lock domain must be specified.", nameof(domains));
        }

        var minRequestedRank = (int)orderedDomains[0];
        var maxRequestedRank = (int)orderedDomains[^1];

        ValidateNestingOrder(HeldLockStack, _normalizedDataRoot, minRequestedRank);

        // Discard already-released head frames so retry loops after LockBusy never accumulate dead frames.
        var previousFrame = HeldLockStack.Value;
        while (previousFrame is not null && previousFrame.IsReleased)
        {
            previousFrame = previousFrame.Parent;
        }

        // Push the active nesting frame synchronously in the caller's ExecutionContext before yielding.
        var currentFrame = new HeldLockFrame(_normalizedDataRoot, maxRequestedRank, previousFrame);
        HeldLockStack.Value = currentFrame;

        var effectiveTimeout = timeout ?? (ProcessRole == ProcessRole.Cli ? CliDefaultTimeout : GuiDefaultTimeout);
        return AcquireManyCoreAsync(orderedDomains, operation, effectiveTimeout, currentFrame, cancellationToken);
    }

    /// <inheritdoc />
    public LockLeaseInfo? TryReadLease(LockDomain domain)
    {
        if (!Enum.IsDefined(domain))
        {
            throw new ArgumentOutOfRangeException(nameof(domain), domain, "Unknown lock domain.");
        }

        var lockPath = NormalizePath(_pathProvider.GetLockFilePath(domain));
        if (!File.Exists(lockPath))
        {
            return null;
        }

        try
        {
            using var stream = new FileStream(
                lockPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);

            if (stream.Length == 0 || stream.Length > MaxLeaseFileBytes)
            {
                return null;
            }

            var lease = JsonSerializer.Deserialize(stream, FoundationJsonContext.Default.LockLeaseInfo);
            return lease is not null && Enum.IsDefined(lease.Role) ? lease : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    private async ValueTask<WinRackResult<ICrossProcessLockLease>> AcquireManyCoreAsync(
        LockDomain[] orderedDomains,
        string operation,
        TimeSpan effectiveTimeout,
        HeldLockFrame frame,
        CancellationToken cancellationToken)
    {
        var startTimestamp = Stopwatch.GetTimestamp();
        var acquiredSlots = new List<AcquiredSlot>(orderedDomains.Length);

        try
        {
            var ensureResult = _pathProvider.EnsureDirectoriesExist();
            if (ensureResult.TryGetFailure(out var ensureFailure))
            {
                frame.Release(HeldLockStack);
                return WinRackResult.Fail<ICrossProcessLockLease>(
                    ensureFailure.Code,
                    ensureFailure.Detail,
                    ensureFailure.Parameters);
            }

            LockLeaseInfo? lastLease = null;

            foreach (var domain in orderedDomains)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var lockPath = NormalizePath(_pathProvider.GetLockFilePath(domain));
                var semaphore = ProcessSemaphores.GetOrAdd(lockPath, static _ => new SemaphoreSlim(1, 1));
                var remainingForSemaphore = GetRemainingTimeout(startTimestamp, effectiveTimeout);

                var enteredSemaphore = await semaphore.WaitAsync(remainingForSemaphore, cancellationToken)
                    .ConfigureAwait(false);
                if (!enteredSemaphore)
                {
                    ReleaseSlotsInReverseOrder(acquiredSlots);
                    frame.Release(HeldLockStack);
                    return BuildLockBusyFailure(domain, orderedDomains, effectiveTimeout);
                }

                FileStream? stream = null;
                try
                {
                    stream = await TryAcquireFileLockAsync(
                        lockPath,
                        startTimestamp,
                        effectiveTimeout,
                        cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    semaphore.Release();
                    throw;
                }

                if (stream is null)
                {
                    semaphore.Release();
                    ReleaseSlotsInReverseOrder(acquiredSlots);
                    frame.Release(HeldLockStack);
                    return BuildLockBusyFailure(domain, orderedDomains, effectiveTimeout);
                }

                acquiredSlots.Add(new AcquiredSlot(lockPath, semaphore, stream));

                var domainLease = new LockLeaseInfo(
                    Environment.ProcessId,
                    ProcessRole,
                    operation,
                    _timeProvider.GetUtcNow());
                var leaseBytes = JsonSerializer.SerializeToUtf8Bytes(
                    domainLease,
                    FoundationJsonContext.Default.LockLeaseInfo);
                lastLease = domainLease;

                // Overwrite full file contents and truncate any leftover bytes from longer previous leases.
                stream.Seek(0, SeekOrigin.Begin);
                await stream.WriteAsync(leaseBytes, cancellationToken).ConfigureAwait(false);
                stream.SetLength(leaseBytes.Length);
                stream.Flush(flushToDisk: true);
            }

            return WinRackResult.Ok<ICrossProcessLockLease>(
                new LeaseHandle(orderedDomains, lastLease!, acquiredSlots, frame, HeldLockStack));
        }
        catch
        {
            ReleaseSlotsInReverseOrder(acquiredSlots);
            frame.Release(HeldLockStack);
            throw;
        }
    }

    private async Task<FileStream?> TryAcquireFileLockAsync(
        string lockPath,
        long startTimestamp,
        TimeSpan effectiveTimeout,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                return new FileStream(
                    lockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.Read,
                    bufferSize: 4096,
                    FileOptions.None);
            }
            catch (IOException ex) when (IsLockContention(ex))
            {
                var remaining = GetRemainingTimeout(startTimestamp, effectiveTimeout);
                if (remaining <= TimeSpan.Zero)
                {
                    return null;
                }

                var delay = remaining < _pollInterval ? remaining : _pollInterval;
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }

    private WinRackResult<ICrossProcessLockLease> BuildLockBusyFailure(
        LockDomain contendedDomain,
        LockDomain[] requestedDomains,
        TimeSpan timeout)
    {
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["domain"] = contendedDomain.ToFileToken(),
            ["timeoutMs"] = ((long)timeout.TotalMilliseconds).ToString(CultureInfo.InvariantCulture),
        };

        if (requestedDomains.Length > 1)
        {
            metadata["requestedDomains"] = string.Join(",", requestedDomains.Select(static d => d.ToFileToken()));
        }

        var holder = TryReadLease(contendedDomain);
        if (holder is not null)
        {
            metadata["holderPid"] = holder.Pid.ToString(CultureInfo.InvariantCulture);
            metadata["holderRole"] = holder.Role.ToFileToken();
            metadata["holderOperation"] = holder.Operation;
            metadata["holderAcquiredAtUtc"] = holder.AcquiredAtUtc.ToString("O", CultureInfo.InvariantCulture);
        }

        var detail = holder is null
            ? $"Could not acquire lock for domain '{contendedDomain.ToFileToken()}' within {(long)timeout.TotalMilliseconds} ms."
            : $"Lock for domain '{contendedDomain.ToFileToken()}' is held by PID {holder.Pid} ({holder.Role.ToFileToken()}) running '{holder.Operation}'.";

        return WinRackResult.Fail<ICrossProcessLockLease>(WinRackErrorCode.LockBusy, detail, metadata);
    }

    private static LockDomain[] CanonicalizeDomains(IEnumerable<LockDomain> domains)
    {
        var seen = new HashSet<LockDomain>();
        foreach (var domain in domains)
        {
            if (!Enum.IsDefined(domain))
            {
                throw new ArgumentOutOfRangeException(nameof(domains), domain, "Unknown lock domain.");
            }

            seen.Add(domain);
        }

        var sorted = seen.ToArray();
        Array.Sort(sorted, static (left, right) => ((int)left).CompareTo((int)right));
        return sorted;
    }

    private static void ValidateNestingOrder(
        AsyncLocal<HeldLockFrame?> heldLockStack,
        string normalizedDataRoot,
        int requestedMinRank)
    {
        for (var cursor = heldLockStack.Value; cursor is not null; cursor = cursor.Parent)
        {
            if (cursor.IsReleased || !string.Equals(cursor.DataRoot, normalizedDataRoot, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (cursor.MaxRank >= requestedMinRank)
            {
                throw new InvalidOperationException(
                    $"Invalid nested lock acquisition order: current async flow holds rank {cursor.MaxRank}, which must be strictly lower than requested rank {requestedMinRank}.");
            }
        }
    }

    private static TimeSpan GetRemainingTimeout(long startTimestamp, TimeSpan effectiveTimeout)
    {
        var elapsed = Stopwatch.GetElapsedTime(startTimestamp);
        var remaining = effectiveTimeout - elapsed;
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    private static bool IsLockContention(IOException exception)
        => exception.HResult == HResultSharingViolation || exception.HResult == HResultLockViolation;

    private static string NormalizePath(string path)
        => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static void ReleaseSlotsInReverseOrder(List<AcquiredSlot> slots)
    {
        for (var i = slots.Count - 1; i >= 0; i--)
        {
            var slot = slots[i];
            try
            {
                slot.Stream.Dispose();
            }
            catch (IOException)
            {
                // Best-effort cleanup of OS lock file stream.
            }
            catch (ObjectDisposedException)
            {
                // Ignore if already disposed.
            }
            finally
            {
                slot.Semaphore.Release();
            }
        }

        slots.Clear();
    }

    private sealed record AcquiredSlot(string LockPath, SemaphoreSlim Semaphore, FileStream Stream);

    private sealed class HeldLockFrame(string dataRoot, int maxRank, HeldLockFrame? parent)
    {
        private int _released;

        public string DataRoot { get; } = dataRoot;

        public int MaxRank { get; } = maxRank;

        public HeldLockFrame? Parent { get; } = parent;

        public bool IsReleased => Volatile.Read(ref _released) != 0;

        public void Release(AsyncLocal<HeldLockFrame?> stack)
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
            {
                return;
            }

            if (ReferenceEquals(stack.Value, this))
            {
                var next = Parent;
                while (next is not null && next.IsReleased)
                {
                    next = next.Parent;
                }

                stack.Value = next;
            }
        }
    }

    private sealed class LeaseHandle(
        LockDomain[] domains,
        LockLeaseInfo leaseInfo,
        List<AcquiredSlot> slots,
        HeldLockFrame frame,
        AsyncLocal<HeldLockFrame?> stack) : ICrossProcessLockLease
    {
        private List<AcquiredSlot>? _slots = slots;

        public IReadOnlyList<LockDomain> Domains { get; } = domains;

        public LockLeaseInfo LeaseInfo { get; } = leaseInfo;

        public void Dispose()
        {
            var remaining = Interlocked.Exchange(ref _slots, null);
            if (remaining is null)
            {
                return;
            }

            try
            {
                ReleaseSlotsInReverseOrder(remaining);
            }
            finally
            {
                frame.Release(stack);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
