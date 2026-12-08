using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using ChonkyBird.WinRack.Core.DependencyInjection;
using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Elevation;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Interop;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Foundation.Updates;
using ChonkyBird.WinRack.Core.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace ChonkyBird.WinRack.Core.Tests.Foundation;

public sealed partial class ElevationProtocolTests
{
    [Fact]
    public void ElevatedPipeProtocolEnforcesRestrictedAclsConstantTimeComparisonAndTokenDeletion()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var tokenDir = Path.Combine(sandbox.RootDirectory, "tokens");

        var currentUserSid = WindowsIdentity.GetCurrent().User;
        var adminsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);

        var fileSecurity = ElevatedPipeProtocol.CreateRestrictedFileSecurity();
        Assert.True(fileSecurity.AreAccessRulesProtected);
        var fileRules = fileSecurity.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .ToArray();
        Assert.Contains(fileRules, rule =>
            rule.AccessControlType == AccessControlType.Allow &&
            rule.IdentityReference.Equals(currentUserSid) &&
            rule.FileSystemRights.HasFlag(FileSystemRights.FullControl));
        Assert.Contains(fileRules, rule =>
            rule.AccessControlType == AccessControlType.Allow &&
            rule.IdentityReference.Equals(adminsSid) &&
            rule.FileSystemRights.HasFlag(FileSystemRights.FullControl));
        Assert.All(fileRules, rule =>
            Assert.True(rule.IdentityReference.Equals(currentUserSid) || rule.IdentityReference.Equals(adminsSid)));
        Assert.Equal(currentUserSid, fileSecurity.GetOwner(typeof(SecurityIdentifier)));

        var pipeSecurity = ElevatedPipeProtocol.CreateRestrictedPipeSecurity();
        Assert.True(pipeSecurity.AreAccessRulesProtected);
        var pipeRules = pipeSecurity.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
            .Cast<PipeAccessRule>()
            .ToArray();
        Assert.Contains(pipeRules, rule =>
            rule.AccessControlType == AccessControlType.Allow &&
            rule.IdentityReference.Equals(currentUserSid) &&
            rule.PipeAccessRights.HasFlag(PipeAccessRights.FullControl));
        Assert.Contains(pipeRules, rule =>
            rule.AccessControlType == AccessControlType.Allow &&
            rule.IdentityReference.Equals(adminsSid) &&
            rule.PipeAccessRights.HasFlag(PipeAccessRights.ReadWrite));
        Assert.All(pipeRules, rule =>
            Assert.True(rule.IdentityReference.Equals(currentUserSid) || rule.IdentityReference.Equals(adminsSid)));
        Assert.Equal(currentUserSid, pipeSecurity.GetOwner(typeof(SecurityIdentifier)));

        var tokenHex = ElevatedPipeProtocol.GenerateOneTimeTokenHex();
        Assert.Equal(64, tokenHex.Length);
        Assert.True(ElevatedPipeProtocol.FixedTimeEqualsTokenHex(tokenHex, tokenHex));
        Assert.True(ElevatedPipeProtocol.FixedTimeEqualsTokenHex(tokenHex, tokenHex.ToUpperInvariant()));
        Assert.False(ElevatedPipeProtocol.FixedTimeEqualsTokenHex(tokenHex, null));
        Assert.False(ElevatedPipeProtocol.FixedTimeEqualsTokenHex(tokenHex, "short"));
        Assert.False(ElevatedPipeProtocol.FixedTimeEqualsTokenHex(tokenHex, new string('z', 64)));
        var tampered = (tokenHex[0] == 'a' ? 'b' : 'a') + tokenHex[1..];
        Assert.False(ElevatedPipeProtocol.FixedTimeEqualsTokenHex(tokenHex, tampered));
        Assert.False(ElevatedPipeProtocol.FixedTimeEqualsTokenHex(tokenHex, "0g" + new string('0', 62)));

        Assert.Throws<ArgumentException>(() => ElevatedPipeProtocol.WriteOneTimeTokenFile(tokenDir, "not-hex"));
        ElevatedPipeProtocol.TryDeleteTokenFile(null);
        ElevatedPipeProtocol.TryDeleteTokenFile("   ");

        using var closedPipeHandle = new SafePipeHandle(0, ownsHandle: false);
        Assert.False(Win32NamedPipeInterop.TryGetClientProcessId(closedPipeHandle, out var closedClientPid));
        Assert.Equal(0, closedClientPid);
        Assert.False(Win32NamedPipeInterop.TryGetServerProcessId(closedPipeHandle, out var closedServerPid));
        Assert.Equal(0, closedServerPid);

        using var disconnectedClientPipe = new NamedPipeClientStream(".", $"winrack-test-disconn-{Guid.NewGuid():N}", PipeDirection.InOut);
        Assert.Null(ElevatedPipeProtocol.TryGetPipeOwnerSid(disconnectedClientPipe));

        using var unconnectedPipe = ElevatedPipeProtocol.CreateServerPipe($"winrack-test-unconn-{Guid.NewGuid():N}");
        Assert.False(Win32NamedPipeInterop.TryGetClientProcessId(unconnectedPipe.SafePipeHandle, out var unconnClientPid));
        Assert.Equal(0, unconnClientPid);
        Assert.True(Win32NamedPipeInterop.TryGetServerProcessId(unconnectedPipe.SafePipeHandle, out var selfServerPid));
        Assert.Equal(Environment.ProcessId, selfServerPid);

        using var currentProcess = Process.GetCurrentProcess();
        using var nonPipeHandle = new SafePipeHandle(currentProcess.Handle, ownsHandle: false);
        Assert.False(Win32NamedPipeInterop.TryGetServerProcessId(nonPipeHandle, out var nonPipeServerPid));
        Assert.Equal(0, nonPipeServerPid);

        var tokenPath = ElevatedPipeProtocol.WriteOneTimeTokenFile(tokenDir, tokenHex);
        Assert.True(File.Exists(tokenPath));

        var onDiskSecurity = new FileInfo(tokenPath).GetAccessControl();
        Assert.True(onDiskSecurity.AreAccessRulesProtected);
        Assert.Equal(currentUserSid, onDiskSecurity.GetOwner(typeof(SecurityIdentifier)));

        var uncTokenPath = @"\\attacker\share\winrack-uac-" + new string('a', 32) + ".tok";
        Assert.False(ElevatedPipeProtocol.IsLexicallyValidTokenFilePath(uncTokenPath));
        Assert.False(ElevatedPipeProtocol.IsValidTokenFilePath(uncTokenPath));

        var readBack = ElevatedPipeProtocol.ReadAndDeleteOneTimeTokenFile(tokenPath);
        Assert.True(readBack.TryGetSuccess(out var loadedToken));
        Assert.Equal(tokenHex, loadedToken);
        Assert.False(File.Exists(tokenPath));

        // Corrupt and missing valid-pattern token files fail with ElevationDenied and are always deleted;
        // arbitrary non-token paths or paths outside expectedDirectory are rejected WITHOUT deleting them.
        Directory.CreateDirectory(tokenDir);
        var badTokenPath = Path.Combine(tokenDir, $"winrack-uac-{Guid.NewGuid():N}.tok");
        File.WriteAllText(badTokenPath, "not-a-valid-hex-token");
        var badRead = ElevatedPipeProtocol.ReadAndDeleteOneTimeTokenFile(badTokenPath, tokenDir);
        Assert.True(badRead.TryGetFailure(out var badReadFailure));
        Assert.Equal(WinRackErrorCode.ElevationDenied, badReadFailure.Code);
        Assert.False(File.Exists(badTokenPath));

        var missingRead = ElevatedPipeProtocol.ReadAndDeleteOneTimeTokenFile(badTokenPath, tokenDir);
        Assert.True(missingRead.TryGetFailure(out var missingFailure));
        Assert.Equal(WinRackErrorCode.ElevationDenied, missingFailure.Code);

        var arbitraryPath = Path.Combine(tokenDir, "arbitrary.txt");
        File.WriteAllText(arbitraryPath, "keep-me");
        var arbitraryRead = ElevatedPipeProtocol.ReadAndDeleteOneTimeTokenFile(arbitraryPath, tokenDir);
        Assert.True(arbitraryRead.TryGetFailure(out var arbitraryFailure));
        Assert.Equal(WinRackErrorCode.ElevationDenied, arbitraryFailure.Code);
        Assert.True(File.Exists(arbitraryPath));

        var wrongDirToken = ElevatedPipeProtocol.WriteOneTimeTokenFile(tokenDir, tokenHex);
        var wrongDirRead = ElevatedPipeProtocol.ReadAndDeleteOneTimeTokenFile(wrongDirToken, Path.Combine(sandbox.RootDirectory, "other-dir"));
        Assert.True(wrongDirRead.TryGetFailure(out var wrongDirFailure));
        Assert.Equal(WinRackErrorCode.ElevationDenied, wrongDirFailure.Code);
        Assert.True(File.Exists(wrongDirToken));
        ElevatedPipeProtocol.TryDeleteTokenFile(wrongDirToken, tokenDir);

        // If another handle prevents exclusive read/delete, ReadAndDeleteOneTimeTokenFile must fail with ElevationDenied.
        var lockedTokenPath = ElevatedPipeProtocol.WriteOneTimeTokenFile(tokenDir, tokenHex);
        using (new FileStream(lockedTokenPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var lockedRead = ElevatedPipeProtocol.ReadAndDeleteOneTimeTokenFile(lockedTokenPath, tokenDir);
            Assert.True(lockedRead.TryGetFailure(out var lockedFailure));
            Assert.Equal(WinRackErrorCode.ElevationDenied, lockedFailure.Code);
        }

        ElevatedPipeProtocol.TryDeleteTokenFile(lockedTokenPath, tokenDir);
    }

    [Fact]
    public async Task ElevatedPipeProtocolRoundTripsFramesAndRejectsOversizedOrMalformedFrames()
    {
        using var stream = new MemoryStream();
        var request = new ElevatedActionRequest(ElevatedActionKind.AddDefenderExclusion, TargetPath: @"D:\Scoop");
        var writeResult = await ElevatedPipeProtocol.WriteFrameAsync(
            stream,
            request,
            FoundationJsonContext.Default.ElevatedActionRequest,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(writeResult.IsSuccess);

        stream.Position = 0;
        var readResult = await ElevatedPipeProtocol.ReadFrameAsync(
            stream,
            FoundationJsonContext.Default.ElevatedActionRequest,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(readResult.TryGetSuccess(out var decoded));
        Assert.Equal(request, decoded);

        // Zero-length, oversized (> 64 KB), truncated, and corrupt JSON frames are rejected.
        foreach (var badLength in new[] { 0, -4, ElevatedPipeProtocol.MaxFrameBytes + 1 })
        {
            using var badStream = new MemoryStream();
            var header = new byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(header, badLength);
            await badStream.WriteAsync(header, TestContext.Current.CancellationToken);
            badStream.Position = 0;

            var badRead = await ElevatedPipeProtocol.ReadFrameAsync(
                badStream,
                FoundationJsonContext.Default.ElevatedActionRequest,
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(badRead.TryGetFailure(out var failure));
            Assert.Equal(WinRackErrorCode.ValidationFailed, failure.Code);
        }

        // Oversized payload blocked on WriteFrameAsync too.
        var hugePayload = new ElevatedActionRequest(ElevatedActionKind.AddDefenderExclusion, TargetPath: new string('a', 70_000));
        using var dummyStream = new MemoryStream();
        var hugeWrite = await ElevatedPipeProtocol.WriteFrameAsync(
            dummyStream,
            hugePayload,
            FoundationJsonContext.Default.ElevatedActionRequest,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(hugeWrite.TryGetFailure(out var hugeFailure));
        Assert.Equal(WinRackErrorCode.ValidationFailed, hugeFailure.Code);

        // Invalid JSON frame returns ConfigCorrupted.
        using var corruptStream = new MemoryStream();
        var invalidJsonBytes = "{not-json"u8.ToArray();
        var jsonHeader = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(jsonHeader, invalidJsonBytes.Length);
        await corruptStream.WriteAsync(jsonHeader, TestContext.Current.CancellationToken);
        await corruptStream.WriteAsync(invalidJsonBytes, TestContext.Current.CancellationToken);
        corruptStream.Position = 0;

        var corruptRead = await ElevatedPipeProtocol.ReadFrameAsync(
            corruptStream,
            FoundationJsonContext.Default.ElevatedActionRequest,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(corruptRead.TryGetFailure(out var corruptFailure));
        Assert.Equal(WinRackErrorCode.ConfigCorrupted, corruptFailure.Code);

        // Omitting required "kind" field fails JSON deserialization with ConfigCorrupted.
        using var missingKindStream = new MemoryStream();
        var missingKindBytes = "{\"enabled\":true}"u8.ToArray();
        var missingKindHeader = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(missingKindHeader, missingKindBytes.Length);
        await missingKindStream.WriteAsync(missingKindHeader, TestContext.Current.CancellationToken);
        await missingKindStream.WriteAsync(missingKindBytes, TestContext.Current.CancellationToken);
        missingKindStream.Position = 0;
        Assert.True((await ElevatedPipeProtocol.ReadFrameAsync(
                missingKindStream,
                FoundationJsonContext.Default.ElevatedActionRequest,
                cancellationToken: TestContext.Current.CancellationToken))
            .TryGetFailure(out var missingKindFailure));
        Assert.Equal(WinRackErrorCode.ConfigCorrupted, missingKindFailure.Code);

        // Literal "null" JSON payload returns ConfigCorrupted.
        using var nullJsonStream = new MemoryStream();
        var nullBytes = "null"u8.ToArray();
        var nullHeader = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(nullHeader, nullBytes.Length);
        await nullJsonStream.WriteAsync(nullHeader, TestContext.Current.CancellationToken);
        await nullJsonStream.WriteAsync(nullBytes, TestContext.Current.CancellationToken);
        nullJsonStream.Position = 0;
        Assert.True((await ElevatedPipeProtocol.ReadFrameAsync(
                nullJsonStream,
                FoundationJsonContext.Default.ElevatedActionRequest,
                cancellationToken: TestContext.Current.CancellationToken))
            .TryGetFailure(out var nullJsonFailure));
        Assert.Equal(WinRackErrorCode.ConfigCorrupted, nullJsonFailure.Code);

        // Invalid timeout, empty stream, disposed stream, and cancelled/timed-out I/O return structured failures.
        using var emptyStream = new MemoryStream();
        Assert.True((await ElevatedPipeProtocol.WriteFrameAsync(
                emptyStream,
                request,
                FoundationJsonContext.Default.ElevatedActionRequest,
                ioTimeout: TimeSpan.Zero,
                cancellationToken: TestContext.Current.CancellationToken))
            .TryGetFailure(out var zeroWriteTimeout));
        Assert.Equal(WinRackErrorCode.ValidationFailed, zeroWriteTimeout.Code);

        Assert.True((await ElevatedPipeProtocol.ReadFrameAsync(
                emptyStream,
                FoundationJsonContext.Default.ElevatedActionRequest,
                ioTimeout: TimeSpan.Zero,
                cancellationToken: TestContext.Current.CancellationToken))
            .TryGetFailure(out var zeroReadTimeout));
        Assert.Equal(WinRackErrorCode.ValidationFailed, zeroReadTimeout.Code);

        Assert.True((await ElevatedPipeProtocol.ReadFrameAsync(
                emptyStream,
                FoundationJsonContext.Default.ElevatedActionRequest,
                cancellationToken: TestContext.Current.CancellationToken))
            .TryGetFailure(out var eofFailure));
        Assert.Equal(WinRackErrorCode.GeneralError, eofFailure.Code);

        using var cancelledCts = new CancellationTokenSource();
        await cancelledCts.CancelAsync();
        Assert.True((await ElevatedPipeProtocol.WriteFrameAsync(
                emptyStream,
                request,
                FoundationJsonContext.Default.ElevatedActionRequest,
                cancellationToken: cancelledCts.Token))
            .TryGetFailure(out var cancelledWrite));
        Assert.Equal(WinRackErrorCode.Cancelled, cancelledWrite.Code);

        var blockingPipeName = $"winrack-test-timeout-{Guid.NewGuid():N}";
        await using var blockingPipeServer = ElevatedPipeProtocol.CreateServerPipe(blockingPipeName);
        await using var blockingPipeClient = new NamedPipeClientStream(".", blockingPipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(
            blockingPipeServer.WaitForConnectionAsync(TestContext.Current.CancellationToken),
            blockingPipeClient.ConnectAsync(TestContext.Current.CancellationToken));
        Assert.True((await ElevatedPipeProtocol.ReadFrameAsync(
                blockingPipeClient,
                FoundationJsonContext.Default.ElevatedActionRequest,
                ioTimeout: TimeSpan.FromMilliseconds(50),
                cancellationToken: TestContext.Current.CancellationToken))
            .TryGetFailure(out var readTimeoutFailure));
        Assert.Equal(WinRackErrorCode.ProcessTimeout, readTimeoutFailure.Code);

        var ownerPipeName = $"winrack-test-owner-{Guid.NewGuid():N}";
        await using (var ownerServer = ElevatedPipeProtocol.CreateServerPipe(ownerPipeName))
        await using (var ownerClient = ElevatedPipeProtocol.CreateClientPipe(ownerPipeName))
        {
            using var acceptCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            acceptCts.CancelAfter(TimeSpan.FromSeconds(5));
            var waitTask = ownerServer.WaitForConnectionAsync(acceptCts.Token);
            var connectTask = ownerClient.ConnectAsync(2000, acceptCts.Token);
            var first = await Task.WhenAny(waitTask, connectTask);
            if (first == connectTask && connectTask.IsFaulted)
            {
                await acceptCts.CancelAsync();
                await connectTask;
            }
            else if (first == waitTask && waitTask.IsFaulted)
            {
                await acceptCts.CancelAsync();
                await waitTask;
            }

            await Task.WhenAll(waitTask, connectTask);
            using var identity = WindowsIdentity.GetCurrent();
            Assert.Equal(identity.User, ElevatedPipeProtocol.TryGetPipeOwnerSid(ownerClient));
        }

        var disposedStream = new MemoryStream();
        await disposedStream.DisposeAsync();
        Assert.True((await ElevatedPipeProtocol.WriteFrameAsync(
                disposedStream,
                request,
                FoundationJsonContext.Default.ElevatedActionRequest,
                cancellationToken: TestContext.Current.CancellationToken))
            .TryGetFailure(out var disposedWriteFailure));
        Assert.Equal(WinRackErrorCode.GeneralError, disposedWriteFailure.Code);
    }

    [Fact]
    public async Task ElevationHelperAndWorkerSessionCompleteLoopbackPipeAndHandleSecurityFailures()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider();
        paths.EnsureDirectoriesExist();
        var tokenDir = Path.Combine(sandbox.RootDirectory, "uac-tokens");
        var scoopTargetDir = Path.Combine(sandbox.RootDirectory, "scoop-root");
        Directory.CreateDirectory(scoopTargetDir);

        var executor = new StubElevatedActionExecutor();
        Task<int>? workerTask = null;

        var launcher = new DelegateElevatedWorkerLauncher(parameters =>
        {
            workerTask = Task.Run(
                () => ElevationHelper.RunWorkerSessionAsync(
                    parameters.PipeName,
                    parameters.ParentProcessId,
                    parameters.TokenFilePath,
                    executor,
                    exceptionRecorder: null,
                    ioTimeout: TimeSpan.FromSeconds(5),
                    timeProvider: TimeProvider.System,
                    expectedTokenDirectory: tokenDir,
                    cancellationToken: TestContext.Current.CancellationToken),
                TestContext.Current.CancellationToken);
            return WinRackResult.Ok(Environment.ProcessId);
        });

        var helper = new ElevationHelper(
            launcher,
            TimeProvider.System,
            ioTimeout: TimeSpan.FromSeconds(5),
            workerExecutablePath: @"C:\dummy\WinRack.App.exe",
            tokenDirectory: tokenDir);

        var result = await helper.ExecuteAsync(
            new ElevatedActionRequest(ElevatedActionKind.AddDefenderExclusion, TargetPath: scoopTargetDir),
            TestContext.Current.CancellationToken);

        Assert.NotNull(workerTask);
        Assert.Equal(0, await workerTask);
        Assert.True(result.TryGetSuccess(out var response));
        Assert.True(response.Success);
        Assert.Single(executor.RecordedRequests);
        Assert.Empty(Directory.GetFiles(tokenDir, "*.tok"));

        // Mismatched client PID must be rejected as ElevationDenied.
        Task<int>? mismatchedWorkerTask = null;
        var badPidLauncher = new DelegateElevatedWorkerLauncher(parameters =>
        {
            mismatchedWorkerTask = Task.Run(
                () => ElevationHelper.RunWorkerSessionAsync(
                    parameters.PipeName,
                    parameters.ParentProcessId,
                    parameters.TokenFilePath,
                    executor,
                    expectedTokenDirectory: tokenDir,
                    cancellationToken: TestContext.Current.CancellationToken),
                TestContext.Current.CancellationToken);
            return WinRackResult.Ok(Environment.ProcessId + 999);
        });
        var badPidHelper = new ElevationHelper(badPidLauncher, TimeProvider.System, workerExecutablePath: @"C:\dummy\WinRack.App.exe", tokenDirectory: tokenDir);
        var badPidResult = await badPidHelper.ExecuteAsync(new ElevatedActionRequest(ElevatedActionKind.SetLongPaths, Enabled: true), TestContext.Current.CancellationToken);
        Assert.True(badPidResult.TryGetFailure(out var pidFailure));
        Assert.Equal(WinRackErrorCode.ElevationDenied, pidFailure.Code);
        Assert.Equal(1, await mismatchedWorkerTask!);
        Assert.Empty(Directory.GetFiles(tokenDir, "*.tok"));

        // Worker verifies expectedParentPid and refuses connection if mismatched.
        Task<int>? wrongParentWorkerTask = null;
        var wrongParentLauncher = new DelegateElevatedWorkerLauncher(parameters =>
        {
            wrongParentWorkerTask = Task.Run(
                () => ElevationHelper.RunWorkerSessionAsync(
                    parameters.PipeName,
                    parameters.ParentProcessId + 555,
                    parameters.TokenFilePath,
                    executor,
                    ioTimeout: TimeSpan.FromMilliseconds(300),
                    expectedTokenDirectory: tokenDir,
                    cancellationToken: TestContext.Current.CancellationToken),
                TestContext.Current.CancellationToken);
            return WinRackResult.Ok(Environment.ProcessId);
        });
        var wrongParentHelper = new ElevationHelper(wrongParentLauncher, TimeProvider.System, ioTimeout: TimeSpan.FromMilliseconds(500), workerExecutablePath: @"C:\dummy\WinRack.App.exe", tokenDirectory: tokenDir);
        var wrongParentResult = await wrongParentHelper.ExecuteAsync(new ElevatedActionRequest(ElevatedActionKind.SetDeveloperMode, Enabled: true), TestContext.Current.CancellationToken);
        Assert.True(wrongParentResult.IsFailure);
        Assert.Equal(1, await wrongParentWorkerTask!);
        Assert.Empty(Directory.GetFiles(tokenDir, "*.tok"));

        // Unhandled worker exception records crash log via GlobalExceptionRecorder and sends GeneralError response.
        var crashRecorder = new GlobalExceptionRecorder(paths, ProcessRole.Uac, sandbox.TimeProvider);
        var crashingExecutor = new StubElevatedActionExecutor { ExceptionToThrow = new InvalidOperationException("Boom with token=secret123") };
        Task<int>? crashWorkerTask = null;
        var crashLauncher = new DelegateElevatedWorkerLauncher(parameters =>
        {
            crashWorkerTask = Task.Run(
                () => ElevationHelper.RunWorkerSessionAsync(
                    parameters.PipeName,
                    parameters.ParentProcessId,
                    parameters.TokenFilePath,
                    crashingExecutor,
                    crashRecorder,
                    ioTimeout: TimeSpan.FromSeconds(5),
                    expectedTokenDirectory: tokenDir,
                    cancellationToken: TestContext.Current.CancellationToken),
                TestContext.Current.CancellationToken);
            return WinRackResult.Ok(Environment.ProcessId);
        });
        var crashHelper = new ElevationHelper(crashLauncher, TimeProvider.System, workerExecutablePath: @"C:\dummy\WinRack.App.exe", tokenDirectory: tokenDir);
        var crashResult = await crashHelper.ExecuteAsync(new ElevatedActionRequest(ElevatedActionKind.SetLongPaths, Enabled: false), TestContext.Current.CancellationToken);
        Assert.Equal(1, await crashWorkerTask!);
        Assert.True(crashResult.TryGetSuccess(out var crashResponse));
        Assert.False(crashResponse.Success);
        Assert.Equal(WinRackErrorCode.GeneralError, crashResponse.ErrorCode);
        Assert.DoesNotContain("secret123", crashResponse.Detail ?? string.Empty, StringComparison.Ordinal);
        Assert.NotEmpty(Directory.GetFiles(paths.LogsDirectory, "winrack-uac-*.log"));
        Assert.Empty(Directory.GetFiles(tokenDir, "*.tok"));

        // Cancelled UAC (Win32 1223) returns ElevationDenied and cleans up token file.
        var cancelUacLauncher = new DelegateElevatedWorkerLauncher(_ =>
            ShellExecuteElevatedWorkerLauncher.MapWin32Exception(new Win32Exception(1223)));
        var cancelUacHelper = new ElevationHelper(cancelUacLauncher, TimeProvider.System, workerExecutablePath: @"C:\dummy\WinRack.App.exe", tokenDirectory: tokenDir);
        var uacCancelResult = await cancelUacHelper.ExecuteAsync(new ElevatedActionRequest(ElevatedActionKind.SetLongPaths, Enabled: true), TestContext.Current.CancellationToken);
        Assert.True(uacCancelResult.TryGetFailure(out var uacFailure));
        Assert.Equal(WinRackErrorCode.ElevationDenied, uacFailure.Code);
        Assert.Empty(Directory.GetFiles(tokenDir, "*.tok"));
    }

    [Fact]
    public async Task ElevationHelperHandlesConnectTimeoutsCancellationTokenTamperingAndExecutorFailures()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var tokenDir = Path.Combine(sandbox.RootDirectory, "uac-edge-tokens");
        var executor = new StubElevatedActionExecutor();

        Assert.Throws<ArgumentOutOfRangeException>(() => new ElevationHelper(ioTimeout: TimeSpan.Zero));
        Assert.Throws<ArgumentException>(() => new ElevationHelper(tokenDirectory: tokenDir));
        var defaultTokenDir = ElevationHelper.GetDefaultTokenDirectory();
        Assert.NotNull(new ElevationHelper(tokenDirectory: defaultTokenDir));

        using (var currentIdentity = WindowsIdentity.GetCurrent())
        {
            Assert.Null(ElevationHelper.ResolveUserTempDirectoryForSid(null));
            Assert.Null(ElevationHelper.ResolveUserTempDirectoryForSid(new SecurityIdentifier(WellKnownSidType.BuiltinGuestsSid, null)));
            Assert.Equal(defaultTokenDir, ElevationHelper.ResolveUserTempDirectoryForSid(currentIdentity.User), StringComparer.OrdinalIgnoreCase);
        }

        // 1. Connect timeout when launched worker never connects.
        var silentHelper = new ElevationHelper(
            new DelegateElevatedWorkerLauncher(_ => WinRackResult.Ok(Environment.ProcessId)),
            TimeProvider.System,
            ioTimeout: TimeSpan.FromMilliseconds(60),
            workerExecutablePath: @"C:\dummy\WinRack.App.exe",
            tokenDirectory: tokenDir);
        var timeoutResult = await silentHelper.ExecuteAsync(
            new ElevatedActionRequest(ElevatedActionKind.SetLongPaths, Enabled: true),
            TestContext.Current.CancellationToken);
        Assert.True(timeoutResult.TryGetFailure(out var connectTimeoutFailure));
        Assert.Equal(WinRackErrorCode.ProcessTimeout, connectTimeoutFailure.Code);
        Assert.Empty(Directory.GetFiles(tokenDir, "*.tok"));

        // 2. Caller cancellation during WaitForConnectionAsync returns Cancelled.
        using var cancelWaitCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(40));
        using var linkedWaitCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken, cancelWaitCts.Token);
        var slowHelper = new ElevationHelper(
            new DelegateElevatedWorkerLauncher(_ => WinRackResult.Ok(Environment.ProcessId)),
            TimeProvider.System,
            ioTimeout: TimeSpan.FromSeconds(5),
            workerExecutablePath: @"C:\dummy\WinRack.App.exe",
            tokenDirectory: tokenDir);
        var cancelledWaitResult = await slowHelper.ExecuteAsync(
            new ElevatedActionRequest(ElevatedActionKind.SetLongPaths, Enabled: false),
            linkedWaitCts.Token);
        Assert.True(cancelledWaitResult.TryGetFailure(out var cancelledWaitFailure));
        Assert.Equal(WinRackErrorCode.Cancelled, cancelledWaitFailure.Code);

        // 3. Handshake token mismatch & PID mismatch in payload rejected as ElevationDenied.
        foreach (var wrongPidInFrame in new[] { false, true })
        {
            Task? clientTask = null;
            var badHandshakeHelper = new ElevationHelper(
                new DelegateElevatedWorkerLauncher(parameters =>
                {
                    clientTask = Task.Run(async () =>
                    {
                        using var client = new NamedPipeClientStream(".", parameters.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                        await client.ConnectAsync(2000, TestContext.Current.CancellationToken);
                        var tokenRead = ElevatedPipeProtocol.ReadAndDeleteOneTimeTokenFile(parameters.TokenFilePath);
                        tokenRead.TryGetSuccess(out var validToken);
                        var sentToken = wrongPidInFrame ? validToken! : new string('f', 64);
                        var sentPid = wrongPidInFrame ? Environment.ProcessId + 17 : Environment.ProcessId;
                        await ElevatedPipeProtocol.WriteFrameAsync(
                            client,
                            new ElevatedHandshakeFrame(sentToken, sentPid),
                            FoundationJsonContext.Default.ElevatedHandshakeFrame,
                            cancellationToken: TestContext.Current.CancellationToken);
                    }, TestContext.Current.CancellationToken);
                    return WinRackResult.Ok(Environment.ProcessId);
                }),
                TimeProvider.System,
                ioTimeout: TimeSpan.FromSeconds(5),
                workerExecutablePath: @"C:\dummy\WinRack.App.exe",
                tokenDirectory: tokenDir);

            var hsResult = await badHandshakeHelper.ExecuteAsync(
                new ElevatedActionRequest(ElevatedActionKind.SetLongPaths, Enabled: true),
                TestContext.Current.CancellationToken);
            Assert.NotNull(clientTask);
            await clientTask;
            Assert.True(hsResult.TryGetFailure(out var hsFailure));
            Assert.Equal(WinRackErrorCode.ElevationDenied, hsFailure.Code);
        }

        // 4. Worker returns early on missing token file, handles invalid requests from host, and propagates executor failures.
        Assert.Equal(1, await ElevationHelper.RunWorkerSessionAsync(
            "nonexistent-pipe",
            Environment.ProcessId,
            Path.Combine(tokenDir, "missing.tok"),
            executor,
            cancellationToken: TestContext.Current.CancellationToken));

        var missingServerTokenPath = ElevatedPipeProtocol.WriteOneTimeTokenFile(tokenDir, ElevatedPipeProtocol.GenerateOneTimeTokenHex());
        Assert.Equal(1, await ElevationHelper.RunWorkerSessionAsync(
            $"missing-server-{Guid.NewGuid():N}",
            Environment.ProcessId,
            missingServerTokenPath,
            executor,
            new GlobalExceptionRecorder(sandbox.CreatePathProvider(), ProcessRole.Uac, sandbox.TimeProvider),
            ioTimeout: TimeSpan.FromMilliseconds(50),
            expectedTokenDirectory: tokenDir,
            cancellationToken: TestContext.Current.CancellationToken));
        Assert.False(File.Exists(missingServerTokenPath));

        // When pipe connection fails without an explicit expectedTokenDirectory, worker must not delete unverified token files.
        var unverifiedServerTokenPath = ElevatedPipeProtocol.WriteOneTimeTokenFile(tokenDir, ElevatedPipeProtocol.GenerateOneTimeTokenHex());
        try
        {
            Assert.Equal(1, await ElevationHelper.RunWorkerSessionAsync(
                $"missing-server-{Guid.NewGuid():N}",
                Environment.ProcessId,
                unverifiedServerTokenPath,
                executor,
                ioTimeout: TimeSpan.FromMilliseconds(50),
                cancellationToken: TestContext.Current.CancellationToken));
            Assert.True(File.Exists(unverifiedServerTokenPath));
        }
        finally
        {
            ElevatedPipeProtocol.TryDeleteTokenFile(unverifiedServerTokenPath, tokenDir);
        }

        // Server sends invalid ElevatedActionRequest directly over raw pipe -> worker returns ValidationFailed response + exit 1.
        var invalidReqPipeName = $"winrack-uac-raw-{Guid.NewGuid():N}";
        var rawTokenHex = ElevatedPipeProtocol.GenerateOneTimeTokenHex();
        var rawTokenPath = ElevatedPipeProtocol.WriteOneTimeTokenFile(tokenDir, rawTokenHex);
        await using (var rawServer = ElevatedPipeProtocol.CreateServerPipe(invalidReqPipeName))
        {
            var workerTask = ElevationHelper.RunWorkerSessionAsync(
                invalidReqPipeName,
                Environment.ProcessId,
                rawTokenPath,
                executor,
                ioTimeout: TimeSpan.FromSeconds(5),
                expectedTokenDirectory: tokenDir,
                cancellationToken: TestContext.Current.CancellationToken);

            await rawServer.WaitForConnectionAsync(TestContext.Current.CancellationToken);
            Assert.True((await ElevatedPipeProtocol.ReadFrameAsync(
                rawServer,
                FoundationJsonContext.Default.ElevatedHandshakeFrame,
                cancellationToken: TestContext.Current.CancellationToken)).IsSuccess);
            Assert.True((await ElevatedPipeProtocol.WriteFrameAsync(
                rawServer,
                new ElevatedActionRequest((ElevatedActionKind)99),
                FoundationJsonContext.Default.ElevatedActionRequest,
                cancellationToken: TestContext.Current.CancellationToken)).IsSuccess);
            var workerReply = await ElevatedPipeProtocol.ReadFrameAsync(
                rawServer,
                FoundationJsonContext.Default.ElevatedActionResponse,
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(1, await workerTask);
            Assert.True(workerReply.TryGetSuccess(out var invalidReqReply));
            Assert.False(invalidReqReply.Success);
            Assert.Equal(WinRackErrorCode.ValidationFailed, invalidReqReply.ErrorCode);
        }

        // Executor returns structured WinRackResult.Fail -> forwarded cleanly in ElevatedActionResponse.
        var failingExecutor = new StubElevatedActionExecutor
        {
            NextResult = WinRackResult.Fail(WinRackErrorCode.ElevationDenied, "Mock policy denial"),
        };
        Task<int>? deniedWorkerTask = null;
        var deniedHelper = new ElevationHelper(
            new DelegateElevatedWorkerLauncher(parameters =>
            {
                deniedWorkerTask = ElevationHelper.RunWorkerSessionAsync(
                    parameters.PipeName,
                    parameters.ParentProcessId,
                    parameters.TokenFilePath,
                    failingExecutor,
                    ioTimeout: TimeSpan.FromSeconds(5),
                    expectedTokenDirectory: tokenDir,
                    cancellationToken: TestContext.Current.CancellationToken);
                return WinRackResult.Ok(Environment.ProcessId);
            }),
            TimeProvider.System,
            ioTimeout: TimeSpan.FromSeconds(5),
            workerExecutablePath: @"C:\dummy\WinRack.App.exe",
            tokenDirectory: tokenDir);
        var execDeniedResult = await deniedHelper.ExecuteAsync(
            new ElevatedActionRequest(ElevatedActionKind.SetDeveloperMode, Enabled: true),
            TestContext.Current.CancellationToken);
        Assert.Equal(1, await deniedWorkerTask!);
        Assert.True(execDeniedResult.TryGetSuccess(out var execDeniedResponse));
        Assert.False(execDeniedResponse.Success);
        Assert.Equal(WinRackErrorCode.ElevationDenied, execDeniedResponse.ErrorCode);

        // Pre-cancelled caller must return Cancelled immediately without invoking UAC launcher.
        var launchInvoked = false;
        using var preCancelledUac = new CancellationTokenSource();
        await preCancelledUac.CancelAsync();
        var noLaunchHelper = new ElevationHelper(
            new DelegateElevatedWorkerLauncher(_ =>
            {
                launchInvoked = true;
                return WinRackResult.Ok(Environment.ProcessId);
            }),
            TimeProvider.System,
            workerExecutablePath: @"C:\dummy\WinRack.App.exe",
            tokenDirectory: tokenDir);
        Assert.True((await noLaunchHelper.ExecuteAsync(
                new ElevatedActionRequest(ElevatedActionKind.SetLongPaths, Enabled: true),
                preCancelledUac.Token))
            .TryGetFailure(out var preCancelledFailure));
        Assert.Equal(WinRackErrorCode.Cancelled, preCancelledFailure.Code);
        Assert.False(launchInvoked);

        // Worker failure detail > 64 KB is capped cleanly into a valid response frame.
        var hugeFailureExecutor = new StubElevatedActionExecutor
        {
            NextResult = WinRackResult.Fail(WinRackErrorCode.GeneralError, new string('x', 80_000)),
        };
        Task<int>? cappedWorkerTask = null;
        var cappedHelper = new ElevationHelper(
            new DelegateElevatedWorkerLauncher(parameters =>
            {
                cappedWorkerTask = ElevationHelper.RunWorkerSessionAsync(
                    parameters.PipeName,
                    parameters.ParentProcessId,
                    parameters.TokenFilePath,
                    hugeFailureExecutor,
                    ioTimeout: TimeSpan.FromSeconds(5),
                    expectedTokenDirectory: tokenDir,
                    cancellationToken: TestContext.Current.CancellationToken);
                return WinRackResult.Ok(Environment.ProcessId);
            }),
            TimeProvider.System,
            ioTimeout: TimeSpan.FromSeconds(5),
            workerExecutablePath: @"C:\dummy\WinRack.App.exe",
            tokenDirectory: tokenDir);
        Assert.True((await cappedHelper.ExecuteAsync(
                new ElevatedActionRequest(ElevatedActionKind.SetLongPaths, Enabled: true),
                TestContext.Current.CancellationToken))
            .TryGetSuccess(out var cappedResponse));
        Assert.Equal(1, await cappedWorkerTask!);
        Assert.False(cappedResponse.Success);
        Assert.NotNull(cappedResponse.Detail);
        Assert.InRange(cappedResponse.Detail.Length, 1, 16_384);

        // Headless worker host helpers validate CLI args and run worker sessions without WinUI.
        var hostCrashRecorder = new GlobalExceptionRecorder(sandbox.CreatePathProvider(), ProcessRole.Uac, sandbox.TimeProvider);
        Assert.False(ElevationHelper.IsElevatedWorkerInvocation(["--normal-launch"]));
        Assert.True(ElevationHelper.IsElevatedWorkerInvocation(["--elevated-worker", "--pipe", "p"]));
        Assert.False(ElevationHelper.TryParseElevatedWorkerArguments(["--pipe", "p"], out _, out _, out _));
        Assert.Equal(2, ElevationHelper.RunElevatedWorkerHost(["--elevated-worker", "--bad-flag"], executor, hostCrashRecorder));

        var hostLoopPipe = $"winrack-uac-host-{Guid.NewGuid():N}";
        var hostTokenPath = ElevatedPipeProtocol.WriteOneTimeTokenFile(tokenDir, ElevatedPipeProtocol.GenerateOneTimeTokenHex());
        await using (var hostServer = ElevatedPipeProtocol.CreateServerPipe(hostLoopPipe))
        {
            var hostArgs = new[]
            {
                "--elevated-worker",
                "--pipe",
                hostLoopPipe,
                "--parent-pid",
                Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "--token-file",
                hostTokenPath,
            };
            var hostTask = Task.Run(
                () => ElevationHelper.RunElevatedWorkerHost(hostArgs, executor, hostCrashRecorder, tokenDir),
                TestContext.Current.CancellationToken);

            var connectTask = hostServer.WaitForConnectionAsync(TestContext.Current.CancellationToken);
            var completedFirst = await Task.WhenAny(
                connectTask,
                hostTask,
                Task.Delay(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            if (completedFirst == hostTask)
            {
                Assert.Fail($"Elevated worker host exited prematurely with code {await hostTask}.");
            }

            if (completedFirst != connectTask)
            {
                Assert.Fail("Timed out waiting for elevated worker host pipe connection.");
            }

            await connectTask;
            Assert.True((await ElevatedPipeProtocol.ReadFrameAsync(
                hostServer,
                FoundationJsonContext.Default.ElevatedHandshakeFrame,
                cancellationToken: TestContext.Current.CancellationToken)).IsSuccess);
            Assert.True((await ElevatedPipeProtocol.WriteFrameAsync(
                hostServer,
                new ElevatedActionRequest(ElevatedActionKind.SetLongPaths, Enabled: true),
                FoundationJsonContext.Default.ElevatedActionRequest,
                cancellationToken: TestContext.Current.CancellationToken)).IsSuccess);
            Assert.True((await ElevatedPipeProtocol.ReadFrameAsync(
                hostServer,
                FoundationJsonContext.Default.ElevatedActionResponse,
                cancellationToken: TestContext.Current.CancellationToken)).TryGetSuccess(out var hostReply));
            Assert.True(hostReply.Success);
            Assert.Equal(0, await hostTask);
        }

        // Default worker host mode (expectedTokenDirectory: null) resolves the pipe owner's default token directory
        // for valid host tokens and refuses tokens placed in an unrelated sandbox directory without deleting them.
        using var currentIdentityForHost = WindowsIdentity.GetCurrent();
        var hostUserSid = currentIdentityForHost.User!;
        var sandboxDefaultTokenDir = Path.Combine(sandbox.RootDirectory, "sandbox-default-temp");
        string? ResolveSandboxDefaultTemp(SecurityIdentifier sid)
            => sid.Equals(hostUserSid) ? sandboxDefaultTokenDir : null;

        var defaultHostPipe = $"winrack-uac-def-{Guid.NewGuid():N}";
        var defaultHostTokenPath = ElevatedPipeProtocol.WriteOneTimeTokenFile(sandboxDefaultTokenDir, ElevatedPipeProtocol.GenerateOneTimeTokenHex());
        await using (var defaultHostServer = ElevatedPipeProtocol.CreateServerPipe(defaultHostPipe))
        {
            var defaultHostArgs = new[]
            {
                "--elevated-worker",
                "--pipe",
                defaultHostPipe,
                "--parent-pid",
                Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "--token-file",
                defaultHostTokenPath,
            };
            var defaultHostTask = Task.Run(
                () => ElevationHelper.RunElevatedWorkerHost(
                    defaultHostArgs,
                    executor,
                    hostCrashRecorder,
                    userTempDirectoryResolver: ResolveSandboxDefaultTemp),
                TestContext.Current.CancellationToken);

            using var defAcceptCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            defAcceptCts.CancelAfter(TimeSpan.FromSeconds(5));
            var defConnectTask = defaultHostServer.WaitForConnectionAsync(defAcceptCts.Token);
            var defFirst = await Task.WhenAny(defConnectTask, defaultHostTask, Task.Delay(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            if (defFirst == defaultHostTask)
            {
                await defAcceptCts.CancelAsync();
                Assert.Fail($"Default elevated worker host exited prematurely with code {await defaultHostTask}.");
            }

            if (defFirst != defConnectTask)
            {
                await defAcceptCts.CancelAsync();
                Assert.Fail("Timed out waiting for default elevated worker host pipe connection.");
            }

            await defConnectTask;

            Assert.True((await ElevatedPipeProtocol.ReadFrameAsync(
                defaultHostServer,
                FoundationJsonContext.Default.ElevatedHandshakeFrame,
                cancellationToken: TestContext.Current.CancellationToken)).IsSuccess);
            Assert.True((await ElevatedPipeProtocol.WriteFrameAsync(
                defaultHostServer,
                new ElevatedActionRequest(ElevatedActionKind.SetLongPaths, Enabled: true),
                FoundationJsonContext.Default.ElevatedActionRequest,
                cancellationToken: TestContext.Current.CancellationToken)).IsSuccess);
            Assert.True((await ElevatedPipeProtocol.ReadFrameAsync(
                defaultHostServer,
                FoundationJsonContext.Default.ElevatedActionResponse,
                cancellationToken: TestContext.Current.CancellationToken)).TryGetSuccess(out var defReply));
            Assert.True(defReply.Success);
            Assert.Equal(0, await defaultHostTask);
            Assert.False(File.Exists(defaultHostTokenPath));
        }

        var outsidePipe = $"winrack-uac-outside-{Guid.NewGuid():N}";
        var outsideTokenPath = ElevatedPipeProtocol.WriteOneTimeTokenFile(tokenDir, ElevatedPipeProtocol.GenerateOneTimeTokenHex());
        await using (var outsideServer = ElevatedPipeProtocol.CreateServerPipe(outsidePipe))
        {
            var outsideArgs = new[]
            {
                "--elevated-worker",
                "--pipe",
                outsidePipe,
                "--parent-pid",
                Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "--token-file",
                outsideTokenPath,
            };
            var outsideTask = Task.Run(
                () => ElevationHelper.RunElevatedWorkerHost(
                    outsideArgs,
                    executor,
                    hostCrashRecorder,
                    userTempDirectoryResolver: ResolveSandboxDefaultTemp),
                TestContext.Current.CancellationToken);

            using var outsideAcceptCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            outsideAcceptCts.CancelAfter(TimeSpan.FromSeconds(5));
            var outsideConnectTask = outsideServer.WaitForConnectionAsync(outsideAcceptCts.Token);
            var outsideFirst = await Task.WhenAny(outsideConnectTask, outsideTask, Task.Delay(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            if (outsideFirst == outsideTask)
            {
                await outsideAcceptCts.CancelAsync();
                Assert.Fail($"Outside-directory worker exited unexpectedly before connecting with code {await outsideTask}.");
            }

            if (outsideFirst != outsideConnectTask)
            {
                await outsideAcceptCts.CancelAsync();
                Assert.Fail("Timed out waiting for outside-directory worker pipe connection.");
            }

            await outsideConnectTask;
            Assert.Equal(1, await outsideTask);
            Assert.True(File.Exists(outsideTokenPath));
        }

        // ElevationHelper without a custom tokenDirectory resolves the default directory dynamically per ExecuteAsync call.
        var dynamicDirA = Path.Combine(sandbox.RootDirectory, "dynamic-temp-a");
        var dynamicDirB = Path.Combine(sandbox.RootDirectory, "dynamic-temp-b");
        var currentDynamicDir = dynamicDirA;
        string? ResolveDynamicDefaultDir(SecurityIdentifier sid)
            => sid.Equals(hostUserSid) ? currentDynamicDir : null;

        var dynamicSeenTokenPaths = new List<string>();
        Task<int>? dynamicWorkerTask = null;
        var dynamicHelper = new ElevationHelper(
            new DelegateElevatedWorkerLauncher(parameters =>
            {
                dynamicSeenTokenPaths.Add(parameters.TokenFilePath);
                dynamicWorkerTask = ElevationHelper.RunWorkerSessionAsync(
                    parameters.PipeName,
                    parameters.ParentProcessId,
                    parameters.TokenFilePath,
                    executor,
                    ioTimeout: TimeSpan.FromSeconds(5),
                    userTempDirectoryResolver: ResolveDynamicDefaultDir,
                    cancellationToken: TestContext.Current.CancellationToken);
                return WinRackResult.Ok(Environment.ProcessId);
            }),
            TimeProvider.System,
            ioTimeout: TimeSpan.FromSeconds(5),
            workerExecutablePath: @"C:\dummy\WinRack.App.exe",
            userTempDirectoryResolver: ResolveDynamicDefaultDir);

        Assert.True((await dynamicHelper.ExecuteAsync(
            new ElevatedActionRequest(ElevatedActionKind.SetLongPaths, Enabled: true),
            TestContext.Current.CancellationToken)).IsSuccess);
        Assert.Equal(0, await dynamicWorkerTask!);

        currentDynamicDir = dynamicDirB;
        Assert.True((await dynamicHelper.ExecuteAsync(
            new ElevatedActionRequest(ElevatedActionKind.SetLongPaths, Enabled: false),
            TestContext.Current.CancellationToken)).IsSuccess);
        Assert.Equal(0, await dynamicWorkerTask);

        Assert.Equal(2, dynamicSeenTokenPaths.Count);
        Assert.Equal(Path.GetFullPath(dynamicDirA), Path.GetDirectoryName(dynamicSeenTokenPaths[0]));
        Assert.Equal(Path.GetFullPath(dynamicDirB), Path.GetDirectoryName(dynamicSeenTokenPaths[1]));
    }

    [Fact]
    public async Task ElevationValidationLauncherHelpersAndExecutorBehaveAsSpecified()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var missingPath = Path.Combine(sandbox.RootDirectory, "does-not-exist-winrack");

        Assert.NotNull(ElevationHelper.ValidateRequest(new ElevatedActionRequest((ElevatedActionKind)99)));
        Assert.NotNull(ElevationHelper.ValidateRequest(new ElevatedActionRequest(ElevatedActionKind.SetLongPaths)));
        Assert.NotNull(ElevationHelper.ValidateRequest(new ElevatedActionRequest(ElevatedActionKind.SetLongPaths, Enabled: true, DeleteValue: true)));
        Assert.NotNull(ElevationHelper.ValidateRequest(new ElevatedActionRequest(ElevatedActionKind.AddDefenderExclusion, DeleteValue: true)));
        Assert.NotNull(ElevationHelper.ValidateRequest(new ElevatedActionRequest(ElevatedActionKind.AddDefenderExclusion)));
        Assert.NotNull(ElevationHelper.ValidateRequest(new ElevatedActionRequest(ElevatedActionKind.AddDefenderExclusion, TargetPath: "relative/dir")));
        Assert.NotNull(ElevationHelper.ValidateRequest(new ElevatedActionRequest(ElevatedActionKind.AddDefenderExclusion, TargetPath: @"\\server\share\dir")));
        Assert.NotNull(ElevationHelper.ValidateRequest(new ElevatedActionRequest(ElevatedActionKind.AddDefenderExclusion, TargetPath: "C:\\bad\0path")));
        Assert.NotNull(ElevationHelper.ValidateRequest(new ElevatedActionRequest(ElevatedActionKind.AddDefenderExclusion, TargetPath: @"C:\")));
        Assert.NotNull(ElevationHelper.ValidateRequest(new ElevatedActionRequest(ElevatedActionKind.AddDefenderExclusion, TargetPath: Environment.SystemDirectory)));
        Assert.NotNull(ElevationHelper.ValidateRequest(new ElevatedActionRequest(ElevatedActionKind.AddDefenderExclusion, TargetPath: missingPath)));

        Assert.Throws<ArgumentException>(() => ShellExecuteElevatedWorkerLauncher.BuildStartInfo(
            new ElevatedWorkerLaunchParameters(" ", "pipe", 1, "tok")));

        var startInfo = ShellExecuteElevatedWorkerLauncher.BuildStartInfo(new ElevatedWorkerLaunchParameters(
            @"C:\Apps\WinRack.App.exe",
            "winrack-pipe-123",
            4242,
            @"C:\Temp\abc.tok"));
        Assert.Equal("runas", startInfo.Verb);
        Assert.True(startInfo.UseShellExecute);
        Assert.Equal(
            ["--elevated-worker", "--pipe", "winrack-pipe-123", "--parent-pid", "4242", "--token-file", @"C:\Temp\abc.tok"],
            startInfo.ArgumentList);

        var accessDenied = ShellExecuteElevatedWorkerLauncher.MapWin32Exception(new Win32Exception(5));
        Assert.True(accessDenied.TryGetFailure(out var accessFailure));
        Assert.Equal(WinRackErrorCode.GeneralError, accessFailure.Code);

        var writtenRegistry = new List<(string SubKey, string Name, int Value)>();
        var deletedRegistry = new List<(string SubKey, string Name)>();
        var stubRunner = new StubProcessRunner();
        var executor = new WindowsElevatedActionExecutor(
            stubRunner,
            (subKey, name, value) => writtenRegistry.Add((subKey, name, value)),
            (subKey, name) => deletedRegistry.Add((subKey, name)));

        Assert.True((await executor.ExecuteActionAsync(new ElevatedActionRequest(ElevatedActionKind.SetLongPaths, Enabled: true), TestContext.Current.CancellationToken)).IsSuccess);
        Assert.True((await executor.ExecuteActionAsync(new ElevatedActionRequest(ElevatedActionKind.SetDeveloperMode, Enabled: false), TestContext.Current.CancellationToken)).IsSuccess);
        Assert.True((await executor.ExecuteActionAsync(new ElevatedActionRequest(ElevatedActionKind.SetDeveloperMode, DeleteValue: true), TestContext.Current.CancellationToken)).IsSuccess);
        Assert.Equal((@"SYSTEM\CurrentControlSet\Control\FileSystem", "LongPathsEnabled", 1), writtenRegistry[0]);
        Assert.Equal((@"SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock", "AllowDevelopmentWithoutDevLicense", 0), writtenRegistry[1]);
        Assert.Equal((@"SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock", "AllowDevelopmentWithoutDevLicense"), Assert.Single(deletedRegistry));

        var excludeDir = Path.Combine(sandbox.RootDirectory, "scoop");
        Directory.CreateDirectory(excludeDir);
        var scopedExecutor = new WindowsElevatedActionExecutor(
            stubRunner,
            defenderTargetValidator: path => string.Equals(path, excludeDir, StringComparison.OrdinalIgnoreCase));
        Assert.True((await scopedExecutor.ExecuteActionAsync(
                new ElevatedActionRequest(ElevatedActionKind.AddDefenderExclusion, TargetPath: sandbox.RootDirectory),
                TestContext.Current.CancellationToken))
            .TryGetFailure(out var rejectedScopeFailure));
        Assert.Equal(WinRackErrorCode.ValidationFailed, rejectedScopeFailure.Code);
        Assert.True((await executor.ExecuteActionAsync(
            new ElevatedActionRequest(ElevatedActionKind.AddDefenderExclusion, TargetPath: excludeDir),
            TestContext.Current.CancellationToken)).IsSuccess);
        var recordedProcess = Assert.Single(stubRunner.Requests);
        var systemPsDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell",
            "v1.0");
        var expectedPowerShellPath = Path.Combine(systemPsDir, "powershell.exe");
        var expectedModulesDir = Path.Combine(systemPsDir, "Modules");
        var expectedDefenderModulePath = Path.Combine(expectedModulesDir, "Defender", "Defender.psd1");
        Assert.Equal(expectedPowerShellPath, recordedProcess.FilePath);
        Assert.Equal(expectedModulesDir, recordedProcess.AdditionalEnvironmentVariables!["PSModulePath"]);
        Assert.Equal(expectedDefenderModulePath, recordedProcess.AdditionalEnvironmentVariables["WINRACK_DEFENDER_MODULE_PATH"]);
        Assert.Equal(Path.GetFullPath(excludeDir), recordedProcess.AdditionalEnvironmentVariables["WINRACK_DEFENDER_EXCLUSION_PATH"]);
        Assert.Contains(@"Microsoft.PowerShell.Core\Import-Module -Name $env:WINRACK_DEFENDER_MODULE_PATH -Force", recordedProcess.Arguments[3], StringComparison.Ordinal);
        Assert.Contains(@"Defender\Add-MpPreference", recordedProcess.Arguments[3], StringComparison.Ordinal);

        stubRunner.NextResult = WinRackResult.Ok(new ProcessExecutionResult(1, string.Empty, "Access token=abc", TimeSpan.FromMilliseconds(5)));
        var defenderFail = await executor.ExecuteActionAsync(
            new ElevatedActionRequest(ElevatedActionKind.AddDefenderExclusion, TargetPath: excludeDir),
            TestContext.Current.CancellationToken);
        Assert.True(defenderFail.TryGetFailure(out var defenderFailure));
        Assert.Equal(WinRackErrorCode.GeneralError, defenderFailure.Code);
        Assert.DoesNotContain("abc", defenderFailure.Detail ?? string.Empty, StringComparison.Ordinal);

        stubRunner.NextResult = WinRackResult.Ok(new ProcessExecutionResult(2, "stdout error info", string.Empty, TimeSpan.FromMilliseconds(5)));
        Assert.True((await executor.ExecuteActionAsync(
                new ElevatedActionRequest(ElevatedActionKind.AddDefenderExclusion, TargetPath: excludeDir),
                TestContext.Current.CancellationToken))
            .TryGetFailure(out var stdoutFail));
        Assert.Contains("stdout error info", stdoutFail.Detail ?? string.Empty, StringComparison.Ordinal);

        stubRunner.NextResult = WinRackResult.Fail<ProcessExecutionResult>(WinRackErrorCode.ProcessTimeout, "ps timed out");
        Assert.True((await executor.ExecuteActionAsync(
                new ElevatedActionRequest(ElevatedActionKind.AddDefenderExclusion, TargetPath: excludeDir),
                TestContext.Current.CancellationToken))
            .TryGetFailure(out var runnerFail));
        Assert.Equal(WinRackErrorCode.ProcessTimeout, runnerFail.Code);

        Assert.True((await executor.ExecuteActionAsync(
                new ElevatedActionRequest((ElevatedActionKind)99),
                TestContext.Current.CancellationToken))
            .TryGetFailure(out var invalidExecFailure));
        Assert.Equal(WinRackErrorCode.ValidationFailed, invalidExecFailure.Code);

        var unauthExecutor = new WindowsElevatedActionExecutor(stubRunner, (_, _, _) => throw new UnauthorizedAccessException("access denied"));
        Assert.True((await unauthExecutor.ExecuteActionAsync(
                new ElevatedActionRequest(ElevatedActionKind.SetLongPaths, Enabled: true),
                TestContext.Current.CancellationToken))
            .TryGetFailure(out var regDenied));
        Assert.Equal(WinRackErrorCode.ElevationDenied, regDenied.Code);

        var ioExecutor = new WindowsElevatedActionExecutor(stubRunner, (_, _, _) => throw new IOException("registry io failure"));
        Assert.True((await ioExecutor.ExecuteActionAsync(
                new ElevatedActionRequest(ElevatedActionKind.SetLongPaths, Enabled: false),
                TestContext.Current.CancellationToken))
            .TryGetFailure(out var regIoFail));
        Assert.Equal(WinRackErrorCode.GeneralError, regIoFail.Code);
    }

    [Fact]
    public async Task ElevatedHklmRegistryRollbackHandlerIntegratesWithFileChangeJournal()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider();
        paths.EnsureDirectoriesExist();

        var stubHelper = new StubElevationHelper();
        var handler = new ElevatedHklmRegistryRollbackHandler(stubHelper);
        var journal = new FileChangeJournal(paths, AtomicFileWriter.Default, sandbox.TimeProvider, handler);

        var longPathsEntry = new ChangeSnapshotEntry(
            SnapshotTargetKind.RegistryValue,
            null,
            @"HKLM\SYSTEM\CurrentControlSet\Control\FileSystem",
            "LongPathsEnabled",
            nameof(RegistryValueKind.DWord),
            ExistedBefore: true,
            PreviousContent: "0",
            PreviousHash: FileChangeJournal.ComputeRegistryValueHash(RegistryValueKind.DWord, "0"));
        var devModeNewEntry = new ChangeSnapshotEntry(
            SnapshotTargetKind.RegistryValue,
            null,
            @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock",
            "AllowDevelopmentWithoutDevLicense",
            nameof(RegistryValueKind.DWord),
            ExistedBefore: false,
            PreviousContent: null,
            PreviousHash: null);

        Assert.True((await journal.RecordSnapshotAsync(
            ChangeTrigger.CheckupBaseline,
            "Apply baseline",
            [longPathsEntry, devModeNewEntry],
            "hklm-rollback",
            TestContext.Current.CancellationToken)).IsSuccess);

        var rollback = await journal.RollbackAsync("hklm-rollback", forceOnConflict: true, TestContext.Current.CancellationToken);
        Assert.True(rollback.IsSuccess);
        Assert.Equal(2, stubHelper.Requests.Count);
        Assert.Equal(new ElevatedActionRequest(ElevatedActionKind.SetDeveloperMode, DeleteValue: true), stubHelper.Requests[0]);
        Assert.Equal(new ElevatedActionRequest(ElevatedActionKind.SetLongPaths, Enabled: false), stubHelper.Requests[1]);

        Assert.True((await journal.RecordSnapshotAsync(
                ChangeTrigger.CheckupBaseline,
                "Reject non-dword HKLM",
                [longPathsEntry with { ValueKind = nameof(RegistryValueKind.String), PreviousContent = "1" }],
                "hklm-reject-kind",
                TestContext.Current.CancellationToken))
            .TryGetFailure(out var preflightKindFailure));
        Assert.Equal(WinRackErrorCode.ValidationFailed, preflightKindFailure.Code);

        Assert.True((await handler.ApplyHklmRollbackAsync(
                longPathsEntry with { ValueKind = nameof(RegistryValueKind.String), PreviousContent = "1" },
                TestContext.Current.CancellationToken))
            .TryGetFailure(out var nonDwordFailure));
        Assert.Equal(WinRackErrorCode.ValidationFailed, nonDwordFailure.Code);

        var badKeyRollback = await handler.ApplyHklmRollbackAsync(
            longPathsEntry with { RegistryKey = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run" },
            TestContext.Current.CancellationToken);
        Assert.True(badKeyRollback.TryGetFailure(out var badKeyFailure));
        Assert.Equal(WinRackErrorCode.ValidationFailed, badKeyFailure.Code);

        Assert.True((await handler.ApplyHklmRollbackAsync(
                longPathsEntry with { RegistryKey = null },
                TestContext.Current.CancellationToken))
            .TryGetFailure(out var missingKeyFailure));
        Assert.Equal(WinRackErrorCode.ValidationFailed, missingKeyFailure.Code);

        Assert.True((await handler.ApplyHklmRollbackAsync(
                longPathsEntry with { RegistryKey = @"HKCU\SOFTWARE\Test" },
                TestContext.Current.CancellationToken))
            .TryGetFailure(out var nonHklmFailure));
        Assert.Equal(WinRackErrorCode.ValidationFailed, nonHklmFailure.Code);

        Assert.True((await handler.ApplyHklmRollbackAsync(
                longPathsEntry with { PreviousContent = "9" },
                TestContext.Current.CancellationToken))
            .TryGetFailure(out var badValueFailure));
        Assert.Equal(WinRackErrorCode.ValidationFailed, badValueFailure.Code);

        stubHelper.NextResult = WinRackResult.Ok(new ElevatedActionResponse(Success: false, ErrorCode: WinRackErrorCode.None, Detail: "generic fail"));
        Assert.True((await handler.ApplyHklmRollbackAsync(longPathsEntry, TestContext.Current.CancellationToken))
            .TryGetFailure(out var responseNoneFail));
        Assert.Equal(WinRackErrorCode.GeneralError, responseNoneFail.Code);

        stubHelper.NextResult = WinRackResult.Fail<ElevatedActionResponse>(WinRackErrorCode.ElevationDenied, "uac cancelled");
        Assert.True((await handler.ApplyHklmRollbackAsync(longPathsEntry, TestContext.Current.CancellationToken))
            .TryGetFailure(out var execDeniedFail));
        Assert.Equal(WinRackErrorCode.ElevationDenied, execDeniedFail.Code);
    }

    [Fact]
    public async Task CoreServiceCollectionExtensionsRegistersFoundationAndLogsByRole()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider();

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ServiceCollection().AddWinRackCoreFoundation((ProcessRole)99));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ServiceCollection().AddLogging(builder => builder.AddWinRackFileLogging((ProcessRole)99)));

        var guiServices = new ServiceCollection();
        guiServices.AddSingleton<IWinRackPathProvider>(paths);
        guiServices.AddWinRackCoreFoundation(ProcessRole.Gui, @"C:\dummy\WinRack.App.exe");
        guiServices.AddLogging(builder => builder.AddWinRackFileLogging(ProcessRole.Gui, LogLevel.Information));

        await using (var guiProvider = guiServices.BuildServiceProvider())
        {
            Assert.NotNull(guiProvider.GetRequiredService<ICrossProcessLockManager>());
            Assert.NotNull(guiProvider.GetRequiredService<IFreshEnvironmentProvider>());
            Assert.NotNull(guiProvider.GetRequiredService<IProcessRunner>());
            Assert.NotNull(guiProvider.GetRequiredService<IElevationHelper>());
            Assert.NotNull(guiProvider.GetService<IHklmRegistryRollbackHandler>());
            Assert.NotNull(guiProvider.GetRequiredService<IChangeJournal>());
            Assert.NotNull(guiProvider.GetRequiredService<WinRackSettingsStore>());
            Assert.NotNull(guiProvider.GetRequiredService<IAuditLogWriter>());
            Assert.NotNull(guiProvider.GetRequiredService<GlobalExceptionRecorder>());
            Assert.NotNull(guiProvider.GetRequiredService<IManualUpdateChecker>());

            var logger = guiProvider.GetRequiredService<ILogger<ElevationProtocolTests>>();
            LogFoundationDiCheck(logger);
        }

        Assert.NotEmpty(Directory.GetFiles(paths.LogsDirectory, "winrack-gui-*.log"));

        var cliServices = new ServiceCollection();
        cliServices.AddSingleton<IWinRackPathProvider>(paths);
        cliServices.AddWinRackCoreFoundation(ProcessRole.Cli);
        await using var cliProvider = cliServices.BuildServiceProvider();
        Assert.Null(cliProvider.GetService<IHklmRegistryRollbackHandler>());
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "WinRack foundation DI initialization check")]
    private static partial void LogFoundationDiCheck(ILogger logger);

    public sealed class DelegateElevatedWorkerLauncher(Func<ElevatedWorkerLaunchParameters, WinRackResult<int>> callback)
        : IElevatedWorkerLauncher
    {
        public WinRackResult<int> LaunchWorker(ElevatedWorkerLaunchParameters parameters) => callback(parameters);
    }

    public sealed class StubElevatedActionExecutor : IElevatedActionExecutor
    {
        public List<ElevatedActionRequest> RecordedRequests { get; } = [];

        public Exception? ExceptionToThrow { get; set; }

        public WinRackResult NextResult { get; set; } = WinRackResult.Ok();

        public ValueTask<WinRackResult> ExecuteActionAsync(ElevatedActionRequest request, CancellationToken cancellationToken = default)
        {
            if (ExceptionToThrow is not null)
            {
                throw ExceptionToThrow;
            }

            RecordedRequests.Add(request);
            return ValueTask.FromResult(NextResult);
        }
    }

    public sealed class StubProcessRunner : IProcessRunner
    {
        public List<ProcessExecutionRequest> Requests { get; } = [];

        public WinRackResult<ProcessExecutionResult> NextResult { get; set; } =
            WinRackResult.Ok(new ProcessExecutionResult(0, string.Empty, string.Empty, TimeSpan.FromMilliseconds(1)));

        public ValueTask<WinRackResult<ProcessExecutionResult>> RunAsync(
            ProcessExecutionRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return ValueTask.FromResult(NextResult);
        }
    }

    public sealed class StubElevationHelper : IElevationHelper
    {
        public List<ElevatedActionRequest> Requests { get; } = [];

        public WinRackResult<ElevatedActionResponse> NextResult { get; set; } =
            WinRackResult.Ok(new ElevatedActionResponse(Success: true));

        public ValueTask<WinRackResult<ElevatedActionResponse>> ExecuteAsync(
            ElevatedActionRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return ValueTask.FromResult(NextResult);
        }
    }
}
