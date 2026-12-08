using ChonkyBird.WinRack.Core.Foundation.Diagnostics;

namespace ChonkyBird.WinRack.Core.Foundation.Concurrency;

/// <summary>
/// Describes the current holder lease written inside a domain lock file.
/// </summary>
/// <param name="Pid">The operating system process identifier holding the lock.</param>
/// <param name="Role">The role of the WinRack process holding the lock.</param>
/// <param name="Operation">The descriptive name of the operation holding the lock.</param>
/// <param name="AcquiredAtUtc">The UTC timestamp when the lock lease was acquired.</param>
public sealed record LockLeaseInfo(
    int Pid,
    ProcessRole Role,
    string Operation,
    DateTimeOffset AcquiredAtUtc);
