using System.ComponentModel;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using ChonkyBird.WinRack.Core.DependencyInjection;
using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Elevation;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Foundation.Updates;
using ChonkyBird.WinRack.Core.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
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
            .Cast<FileSystemAccessRule>();
        Assert.All(fileRules, rule =>
            Assert.True(rule.IdentityReference.Equals(currentUserSid) || rule.IdentityReference.Equals(adminsSid)));

        var pipeSecurity = ElevatedPipeProtocol.CreateRestrictedPipeSecurity();
        Assert.True(pipeSecurity.AreAccessRulesProtected);
        var pipeRules = pipeSecurity.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
            .Cast<PipeAccessRule>();
        Assert.All(pipeRules, rule =>
            Assert.True(rule.IdentityReference.Equals(currentUserSid) || rule.IdentityReference.Equals(adminsSid)));

        var tokenHex = ElevatedPipeProtocol.GenerateOneTimeTokenHex();
        Assert.Equal(64, tokenHex.Length);
        Assert.True(ElevatedPipeProtocol.FixedTimeEqualsTokenHex(tokenHex, tokenHex));
        Assert.True(ElevatedPipeProtocol.FixedTimeEqualsTokenHex(tokenHex, tokenHex.ToUpperInvariant()));
        Assert.False(ElevatedPipeProtocol.FixedTimeEqualsTokenHex(tokenHex, null));
        Assert.False(ElevatedPipeProtocol.FixedTimeEqualsTokenHex(tokenHex, "short"));
        Assert.False(ElevatedPipeProtocol.FixedTimeEqualsTokenHex(tokenHex, new string('z', 64)));
        var tampered = (tokenHex[0] == 'a' ? 'b' : 'a') + tokenHex[1..];
        Assert.False(ElevatedPipeProtocol.FixedTimeEqualsTokenHex(tokenHex, tampered));

        var tokenPath = ElevatedPipeProtocol.WriteOneTimeTokenFile(tokenDir, tokenHex);
        Assert.True(File.Exists(tokenPath));

        var onDiskSecurity = new FileInfo(tokenPath).GetAccessControl();
        Assert.True(onDiskSecurity.AreAccessRulesProtected);

        var readBack = ElevatedPipeProtocol.ReadAndDeleteOneTimeTokenFile(tokenPath);
        Assert.True(readBack.TryGetSuccess(out var loadedToken));
        Assert.Equal(tokenHex, loadedToken);
        Assert.False(File.Exists(tokenPath));

        // Corrupt and missing token files fail with ElevationDenied and are always deleted.
        var badTokenPath = Path.Combine(tokenDir, "bad.tok");
        Directory.CreateDirectory(tokenDir);
        File.WriteAllText(badTokenPath, "not-a-valid-hex-token");
        var badRead = ElevatedPipeProtocol.ReadAndDeleteOneTimeTokenFile(badTokenPath);
        Assert.True(badRead.TryGetFailure(out var badReadFailure));
        Assert.Equal(WinRackErrorCode.ElevationDenied, badReadFailure.Code);
        Assert.False(File.Exists(badTokenPath));

        var missingRead = ElevatedPipeProtocol.ReadAndDeleteOneTimeTokenFile(badTokenPath);
        Assert.True(missingRead.TryGetFailure(out var missingFailure));
        Assert.Equal(WinRackErrorCode.ElevationDenied, missingFailure.Code);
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
    public async Task ElevationValidationLauncherHelpersAndExecutorBehaveAsSpecified()
    {
        Assert.NotNull(ElevationHelper.ValidateRequest(new ElevatedActionRequest((ElevatedActionKind)99)));
        Assert.NotNull(ElevationHelper.ValidateRequest(new ElevatedActionRequest(ElevatedActionKind.SetLongPaths)));
        Assert.NotNull(ElevationHelper.ValidateRequest(new ElevatedActionRequest(ElevatedActionKind.AddDefenderExclusion, TargetPath: "relative/dir")));
        Assert.NotNull(ElevationHelper.ValidateRequest(new ElevatedActionRequest(ElevatedActionKind.AddDefenderExclusion, TargetPath: @"\\server\share\dir")));
        Assert.NotNull(ElevationHelper.ValidateRequest(new ElevatedActionRequest(ElevatedActionKind.AddDefenderExclusion, TargetPath: @"C:\")));
        Assert.NotNull(ElevationHelper.ValidateRequest(new ElevatedActionRequest(ElevatedActionKind.AddDefenderExclusion, TargetPath: @"Z:\does-not-exist-winrack")));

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
        var stubRunner = new StubProcessRunner();
        var executor = new WindowsElevatedActionExecutor(
            stubRunner,
            (subKey, name, value) => writtenRegistry.Add((subKey, name, value)));

        Assert.True((await executor.ExecuteActionAsync(new ElevatedActionRequest(ElevatedActionKind.SetLongPaths, Enabled: true), TestContext.Current.CancellationToken)).IsSuccess);
        Assert.True((await executor.ExecuteActionAsync(new ElevatedActionRequest(ElevatedActionKind.SetDeveloperMode, Enabled: false), TestContext.Current.CancellationToken)).IsSuccess);
        Assert.Equal((@"SYSTEM\CurrentControlSet\Control\FileSystem", "LongPathsEnabled", 1), writtenRegistry[0]);
        Assert.Equal((@"SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock", "AllowDevelopmentWithoutDevLicense", 0), writtenRegistry[1]);

        using var sandbox = new IsolatedWinRackSandbox();
        var excludeDir = Path.Combine(sandbox.RootDirectory, "scoop");
        Directory.CreateDirectory(excludeDir);
        Assert.True((await executor.ExecuteActionAsync(
            new ElevatedActionRequest(ElevatedActionKind.AddDefenderExclusion, TargetPath: excludeDir),
            TestContext.Current.CancellationToken)).IsSuccess);
        var recordedProcess = Assert.Single(stubRunner.Requests);
        Assert.Equal("powershell.exe", recordedProcess.FilePath);
        Assert.Equal(Path.GetFullPath(excludeDir), recordedProcess.AdditionalEnvironmentVariables!["WINRACK_DEFENDER_EXCLUSION_PATH"]);

        stubRunner.NextResult = WinRackResult.Ok(new ProcessExecutionResult(1, string.Empty, "Access token=abc", TimeSpan.FromMilliseconds(5)));
        var defenderFail = await executor.ExecuteActionAsync(
            new ElevatedActionRequest(ElevatedActionKind.AddDefenderExclusion, TargetPath: excludeDir),
            TestContext.Current.CancellationToken);
        Assert.True(defenderFail.TryGetFailure(out var defenderFailure));
        Assert.Equal(WinRackErrorCode.GeneralError, defenderFailure.Code);
        Assert.DoesNotContain("abc", defenderFailure.Detail ?? string.Empty, StringComparison.Ordinal);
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
        Assert.Equal(new ElevatedActionRequest(ElevatedActionKind.SetDeveloperMode, Enabled: false), stubHelper.Requests[0]);
        Assert.Equal(new ElevatedActionRequest(ElevatedActionKind.SetLongPaths, Enabled: false), stubHelper.Requests[1]);

        var badKeyRollback = await handler.ApplyHklmRollbackAsync(
            longPathsEntry with { RegistryKey = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run" },
            TestContext.Current.CancellationToken);
        Assert.True(badKeyRollback.TryGetFailure(out var badKeyFailure));
        Assert.Equal(WinRackErrorCode.ValidationFailed, badKeyFailure.Code);
    }

    [Fact]
    public async Task CoreServiceCollectionExtensionsRegistersFoundationAndLogsByRole()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider();

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ServiceCollection().AddWinRackCoreFoundation((ProcessRole)99));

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

        public ValueTask<WinRackResult> ExecuteActionAsync(ElevatedActionRequest request, CancellationToken cancellationToken = default)
        {
            if (ExceptionToThrow is not null)
            {
                throw ExceptionToThrow;
            }

            RecordedRequests.Add(request);
            return ValueTask.FromResult(WinRackResult.Ok());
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

        public ValueTask<WinRackResult<ElevatedActionResponse>> ExecuteAsync(
            ElevatedActionRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return ValueTask.FromResult(WinRackResult.Ok(new ElevatedActionResponse(Success: true)));
        }
    }
}
