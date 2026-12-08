using System.Text;
using System.Text.Json;
using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Tests.Infrastructure;
using Xunit;

namespace ChonkyBird.WinRack.Core.Tests.Foundation;

public sealed class CrossProcessLockManagerTests
{
    [Fact]
    public async Task AcquireAsyncCreatesLockFileWritesLeaseAndTruncatesShorterLease()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider();
        var manager = new FileCrossProcessLockManager(paths, ProcessRole.Cli, sandbox.TimeProvider);
        var lockPath = paths.GetLockFilePath(LockDomain.Scoop);

        var longResult = await manager.AcquireAsync(
            LockDomain.Scoop,
            "long-initial-scoop-operation-for-length-truncation",
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(longResult.TryGetSuccess(out var longLease));

        await using (longLease)
        {
            Assert.True(File.Exists(lockPath));
            var activeLease = manager.TryReadLease(LockDomain.Scoop);
            Assert.NotNull(activeLease);
            Assert.Equal(Environment.ProcessId, activeLease.Pid);
            Assert.Equal(ProcessRole.Cli, activeLease.Role);
            Assert.Equal("long-initial-scoop-operation-for-length-truncation", activeLease.Operation);
            Assert.Equal(sandbox.TimeProvider.GetUtcNow(), activeLease.AcquiredAtUtc);
        }

        sandbox.TimeProvider.Advance(TimeSpan.FromSeconds(5));

        var shortResult = await manager.AcquireAsync(
            LockDomain.Scoop,
            "ok",
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(shortResult.TryGetSuccess(out var shortLease));

        await using (shortLease)
        {
            var rawJson = ReadLockText(lockPath);
            var parsed = JsonSerializer.Deserialize(rawJson, FoundationJsonContext.Default.LockLeaseInfo);
            Assert.NotNull(parsed);
            Assert.Equal("ok", parsed.Operation);
            Assert.Equal(sandbox.TimeProvider.GetUtcNow(), parsed.AcquiredAtUtc);
        }
    }

    [Fact]
    public async Task AcquireAsyncHoldsExclusiveFileShareReadWhileTryReadLeaseRemainsNonBlocking()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider();
        var manager = new FileCrossProcessLockManager(paths, ProcessRole.Gui, sandbox.TimeProvider);
        var lockPath = paths.GetLockFilePath(LockDomain.Settings);

        var result = await manager.AcquireAsync(
            LockDomain.Settings,
            "settings-update",
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.TryGetSuccess(out var lease));

        await using (lease)
        {
            Assert.Throws<IOException>(() =>
                new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read));

            var observedLease = manager.TryReadLease(LockDomain.Settings);
            Assert.NotNull(observedLease);
            Assert.Equal("settings-update", observedLease.Operation);
            Assert.Equal(ProcessRole.Gui, observedLease.Role);
        }

        using var verifiedReleased = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        Assert.True(verifiedReleased.CanWrite);
    }

    [Fact]
    public async Task AcquireManyAsyncDeduplicatesAndSortsInCanonicalOrder()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider();
        var manager = new FileCrossProcessLockManager(paths, ProcessRole.Cli, sandbox.TimeProvider);

        var result = await manager.AcquireManyAsync(
            [LockDomain.Launcher, LockDomain.Vfox, LockDomain.Settings, LockDomain.Scoop, LockDomain.Launcher],
            "reconcile-all",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.TryGetSuccess(out var lease));
        await using (lease)
        {
            Assert.Equal(
                [LockDomain.Settings, LockDomain.Scoop, LockDomain.Vfox, LockDomain.Launcher],
                lease.Domains);
            Assert.Equal("reconcile-all", lease.LeaseInfo.Operation);
        }
    }

    [Fact]
    public async Task AcquireAsyncAllowsStrictlyAscendingNestingAndRejectsReverseOrReentrantNesting()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider();
        var manager = new FileCrossProcessLockManager(paths, ProcessRole.Gui, sandbox.TimeProvider);

        var outerResult = await manager.AcquireAsync(
            LockDomain.Scoop,
            "outer-scoop",
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(outerResult.TryGetSuccess(out var outerLease));

        await using (outerLease)
        {
            var descendingEx = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await manager.AcquireAsync(
                    LockDomain.Settings,
                    "reverse-settings",
                    cancellationToken: TestContext.Current.CancellationToken));
            Assert.Contains("rank", descendingEx.Message, StringComparison.OrdinalIgnoreCase);

            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await manager.AcquireAsync(
                    LockDomain.Scoop,
                    "reentrant-scoop",
                    cancellationToken: TestContext.Current.CancellationToken));

            var ascendingResult = await manager.AcquireAsync(
                LockDomain.Vfox,
                "nested-vfox",
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(ascendingResult.TryGetSuccess(out var innerLease));
            await innerLease.DisposeAsync();
        }
    }

    [Fact]
    public async Task AcquireAsyncRejectsElevatedUacWorkerRole()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider();
        var uacManager = new FileCrossProcessLockManager(paths, ProcessRole.Uac, sandbox.TimeProvider);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await uacManager.AcquireAsync(
                LockDomain.Settings,
                "forbidden-uac-lock",
                cancellationToken: TestContext.Current.CancellationToken));

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await uacManager.AcquireManyAsync(
                [LockDomain.Scoop],
                "forbidden-uac-lock",
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.False(File.Exists(paths.GetLockFilePath(LockDomain.Settings)));
    }

    [Fact]
    public async Task AcquireAsyncContentionReturnsLockBusyWithHolderMetadata()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider();
        var holder = new FileCrossProcessLockManager(paths, ProcessRole.Gui, sandbox.TimeProvider);
        var contender = new FileCrossProcessLockManager(
            paths,
            ProcessRole.Cli,
            sandbox.TimeProvider,
            pollInterval: TimeSpan.FromMilliseconds(10));

        var holderAcquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHolder = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var holderTask = Task.Run(
            async () =>
            {
                try
                {
                    var holderLeaseResult = await holder.AcquireAsync(
                        LockDomain.Vfox,
                        "vfox-install",
                        cancellationToken: TestContext.Current.CancellationToken);
                    Assert.True(holderLeaseResult.TryGetSuccess(out var holderLease));

                    await using (holderLease)
                    {
                        holderAcquired.TrySetResult();
                        await releaseHolder.Task.WaitAsync(TestContext.Current.CancellationToken);
                    }
                }
                catch (Exception ex)
                {
                    holderAcquired.TrySetException(ex);
                    throw;
                }
            },
            TestContext.Current.CancellationToken);

        try
        {
            await Task.WhenAny(holderAcquired.Task, holderTask).WaitAsync(TestContext.Current.CancellationToken);
            if (!holderAcquired.Task.IsCompletedSuccessfully)
            {
                await holderTask;
            }

            var busyResult = await contender.AcquireAsync(
                LockDomain.Vfox,
                "cli-check",
                TimeSpan.FromMilliseconds(80),
                TestContext.Current.CancellationToken);

            Assert.True(busyResult.TryGetFailure(out var failure));
            Assert.Equal(WinRackErrorCode.LockBusy, failure.Code);
            Assert.NotNull(failure.Parameters);
            Assert.Equal("vfox", failure.Parameters["domain"]);
            Assert.Equal("vfox-install", failure.Parameters["holderOperation"]);
            Assert.Equal("gui", failure.Parameters["holderRole"]);
            Assert.Equal(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture), failure.Parameters["holderPid"]);
        }
        finally
        {
            releaseHolder.TrySetResult();
            await holderTask;
        }

        var retryAfterRelease = await contender.AcquireAsync(
            LockDomain.Vfox,
            "cli-check",
            TimeSpan.FromMilliseconds(200),
            TestContext.Current.CancellationToken);
        Assert.True(retryAfterRelease.TryGetSuccess(out var acquiredAfterRelease));
        await acquiredAfterRelease.DisposeAsync();
    }

    [Fact]
    public async Task AcquireManyAsyncPartialFailureReleasesAlreadyAcquiredDomains()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider();
        paths.EnsureDirectoriesExist();

        var launcherLockPath = paths.GetLockFilePath(LockDomain.Launcher);
        using var externalLauncherLock = new FileStream(
            launcherLockPath,
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.Read);

        var contender = new FileCrossProcessLockManager(
            paths,
            ProcessRole.Cli,
            sandbox.TimeProvider,
            pollInterval: TimeSpan.FromMilliseconds(10));

        var multiResult = await contender.AcquireManyAsync(
            [LockDomain.Settings, LockDomain.Launcher],
            "multi-lock-op",
            TimeSpan.FromMilliseconds(70),
            TestContext.Current.CancellationToken);

        Assert.True(multiResult.TryGetFailure(out var failure));
        Assert.Equal(WinRackErrorCode.LockBusy, failure.Code);
        Assert.Equal("launcher", failure.Parameters?["domain"]);

        var settingsRetry = await contender.AcquireAsync(
            LockDomain.Settings,
            "after-partial-failure",
            TimeSpan.FromMilliseconds(100),
            TestContext.Current.CancellationToken);
        Assert.True(settingsRetry.TryGetSuccess(out var settingsLease));
        await settingsLease.DisposeAsync();
    }

    [Fact]
    public void TryReadLeaseReturnsNullOnMissingEmptyOrTruncatedJson()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider();
        paths.EnsureDirectoriesExist();
        var manager = new FileCrossProcessLockManager(paths, ProcessRole.Cli, sandbox.TimeProvider);

        Assert.Null(manager.TryReadLease(LockDomain.Scoop));

        var lockPath = paths.GetLockFilePath(LockDomain.Scoop);
        File.WriteAllBytes(lockPath, []);
        Assert.Null(manager.TryReadLease(LockDomain.Scoop));

        File.WriteAllText(lockPath, "{\"pid\":123,\"role\":\"Gui\",\"oper");
        Assert.Null(manager.TryReadLease(LockDomain.Scoop));
    }

    [Fact]
    public async Task ParameterValidationAndRoleDefaultTimeoutsBehaveAsSpecified()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider();
        var manager = new FileCrossProcessLockManager(paths, ProcessRole.Cli, sandbox.TimeProvider);

        Assert.Equal(TimeSpan.FromSeconds(2), FileCrossProcessLockManager.CliDefaultTimeout);
        Assert.Equal(TimeSpan.FromSeconds(10), FileCrossProcessLockManager.GuiDefaultTimeout);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FileCrossProcessLockManager(paths, (ProcessRole)99));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FileCrossProcessLockManager(paths, ProcessRole.Cli, pollInterval: TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => manager.TryReadLease((LockDomain)42));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await manager.AcquireAsync((LockDomain)42, "bad-domain", cancellationToken: TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await manager.AcquireManyAsync([], "empty-domains", cancellationToken: TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await manager.AcquireAsync(LockDomain.Settings, "   ", cancellationToken: TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await manager.AcquireAsync(LockDomain.Settings, "bad-timeout", TimeSpan.FromMilliseconds(-1), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AcquireAsyncEnforcesOrderAcrossManagersOnSameRootAndIsolatesDifferentRoots()
    {
        using var sandboxOne = new IsolatedWinRackSandbox();
        using var sandboxTwo = new IsolatedWinRackSandbox();
        var pathsOne = sandboxOne.CreatePathProvider();
        var pathsTwo = sandboxTwo.CreatePathProvider();

        var managerA = new FileCrossProcessLockManager(pathsOne, ProcessRole.Gui, sandboxOne.TimeProvider);
        var managerB = new FileCrossProcessLockManager(pathsOne, ProcessRole.Cli, sandboxOne.TimeProvider);
        var otherRootManager = new FileCrossProcessLockManager(pathsTwo, ProcessRole.Cli, sandboxTwo.TimeProvider);

        var scoopResult = await managerA.AcquireAsync(
            LockDomain.Scoop,
            "scoop-op",
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(scoopResult.TryGetSuccess(out var scoopLease));

        await using (scoopLease)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await managerB.AcquireAsync(
                    LockDomain.Settings,
                    "out-of-order",
                    cancellationToken: TestContext.Current.CancellationToken));

            var isolatedResult = await otherRootManager.AcquireAsync(
                LockDomain.Settings,
                "other-root-settings",
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(isolatedResult.TryGetSuccess(out var isolatedLease));
            await isolatedLease.DisposeAsync();
        }
    }

    [Fact]
    public async Task TryReadLeaseAndLockBusyRejectUndefinedNumericRole()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider();
        paths.EnsureDirectoriesExist();
        var manager = new FileCrossProcessLockManager(paths, ProcessRole.Cli, sandbox.TimeProvider, pollInterval: TimeSpan.FromMilliseconds(10));
        var lockPath = paths.GetLockFilePath(LockDomain.Scoop);

        const string undefinedRoleJson = "{\"pid\":999,\"role\":99,\"operation\":\"foreign\",\"acquiredAtUtc\":\"2026-01-01T00:00:00+00:00\"}";
        await File.WriteAllTextAsync(lockPath, undefinedRoleJson, TestContext.Current.CancellationToken);
        Assert.Null(manager.TryReadLease(LockDomain.Scoop));

        await using var externalLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        externalLock.SetLength(0);
        await externalLock.WriteAsync(Encoding.UTF8.GetBytes(undefinedRoleJson), TestContext.Current.CancellationToken);
        externalLock.Flush(flushToDisk: true);

        var busyResult = await manager.AcquireAsync(
            LockDomain.Scoop,
            "contend-invalid-role",
            TimeSpan.FromMilliseconds(50),
            TestContext.Current.CancellationToken);
        Assert.True(busyResult.TryGetFailure(out var failure));
        Assert.Equal(WinRackErrorCode.LockBusy, failure.Code);
        Assert.NotNull(failure.Parameters);
        Assert.False(failure.Parameters.ContainsKey("holderRole"));
    }

    private static string ReadLockText(string lockPath)
    {
        using var stream = new FileStream(lockPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
