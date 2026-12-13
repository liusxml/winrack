using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using ChonkyBird.WinRack.Core.DependencyInjection;
using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Tests.Infrastructure;
using ChonkyBird.WinRack.Core.Vfox.Abstractions;
using ChonkyBird.WinRack.Core.Vfox.Config;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Core.Vfox.Paths;
using ChonkyBird.WinRack.Core.Vfox.ProjectExport;
using ChonkyBird.WinRack.Core.Vfox.Runner;
using ChonkyBird.WinRack.Core.Vfox.ShellHooks;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ChonkyBird.WinRack.Core.Tests.Vfox;

public sealed class VfoxServiceAndConfigTests
{
    [Fact]
    public async Task VfoxPathResolverFollowsFourTierHomePriorityUsesFreshPathAndValidatesSemVer()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var ct = TestContext.Current.CancellationToken;

        var dotVfox = Path.Combine(sandbox.UserProfileDirectory, ".vfox");
        var legacyHome = Path.Combine(sandbox.UserProfileDirectory, ".version-fox");
        var envHome = Path.Combine(sandbox.RootDirectory, "env-vfox");
        var customHome = Path.Combine(sandbox.RootDirectory, "custom-vfox");
        var scoopRoot = Path.Combine(sandbox.RootDirectory, "scoop");

        Directory.CreateDirectory(dotVfox);
        Directory.CreateDirectory(legacyHome);
        Directory.CreateDirectory(envHome);
        Directory.CreateDirectory(customHome);

        var envVars = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var processRunner = new CliWrapProcessRunner(new Win32FreshEnvironmentProvider());

        var resolver = new VfoxPathResolver(
            processRunner,
            environmentVariableReader: name => envVars.TryGetValue(name, out var val) ? val : null,
            userProfileDirectory: sandbox.UserProfileDirectory,
            programDataDirectory: sandbox.RootDirectory,
            executableFileName: "vfox.cmd",
            useFreshEnvironment: false);

        // Tier 3 (.version-fox overrides .vfox when both exist, matching upstream NewPathMeta) and flags dual presence without modifying disk.
        var bothResult = resolver.ResolvePaths();
        Assert.True(bothResult.TryGetSuccess(out var bothInfo));
        Assert.Equal(legacyHome, bothInfo.VfoxHome);
        Assert.Equal(VfoxHomeSource.LegacyDotVersionFox, bothInfo.HomeSource);
        Assert.True(bothInfo.HasBothDotVfoxAndLegacyHome);
        Assert.Equal(Path.Combine(legacyHome, "config.yaml"), bothInfo.ConfigFilePath);
        Assert.Null(bothInfo.SharedConfigFilePath);
        Assert.Null(bothInfo.ExecutablePath);

        // Tier 4 fallback to `.vfox` when `.version-fox` is absent.
        Directory.Delete(legacyHome);
        var dotVfoxResult = resolver.ResolvePaths();
        Assert.True(dotVfoxResult.TryGetSuccess(out var dotVfoxInfo));
        Assert.Equal(dotVfox, dotVfoxInfo.VfoxHome);
        Assert.Equal(VfoxHomeSource.DefaultDotVfox, dotVfoxInfo.HomeSource);
        Assert.False(dotVfoxInfo.HasBothDotVfoxAndLegacyHome);

        // Missing executable check via ResolveVerifiedAsync -> VfoxNotFound.
        var notFound = await resolver.ResolveVerifiedAsync(cancellationToken: ct);
        Assert.True(notFound.TryGetFailure(out var notFoundFailure));
        Assert.Equal(WinRackErrorCode.VfoxNotFound, notFoundFailure.Code);

        // Tier 2: VFOX_HOME models shared config separately from user config.yaml.
        Directory.CreateDirectory(dotVfox);
        envVars["VFOX_HOME"] = envHome;
        envVars["SCOOP"] = scoopRoot;
        var scoopShimDir = Path.Combine(scoopRoot, "shims");
        var scoopAppDir = Path.Combine(scoopRoot, "apps", "vfox");
        Directory.CreateDirectory(scoopShimDir);
        Directory.CreateDirectory(scoopAppDir);
        WriteVfoxCmd(Path.Combine(scoopShimDir, "vfox.cmd"), versionOutput: "vfox version 1.0.9");

        var oldVerResult = await resolver.ResolveVerifiedAsync(cancellationToken: ct);
        Assert.True(oldVerResult.TryGetFailure(out var oldVerFailure));
        Assert.Equal(WinRackErrorCode.VfoxVersionTooOld, oldVerFailure.Code);

        // Nonzero exit during `--version` probe must fail verification even if stdout prints 1.1.0.
        var badProbePath = Path.Combine(scoopShimDir, "vfox.cmd");
        await File.WriteAllTextAsync(badProbePath, "@echo off\necho vfox version 1.1.0\nexit /b 1\n", new UTF8Encoding(false), ct);
        var nonzeroProbe = await resolver.ResolveVerifiedAsync(cancellationToken: ct);
        Assert.True(nonzeroProbe.TryGetFailure(out var nonzeroFailure));
        Assert.Equal(WinRackErrorCode.VfoxVersionTooOld, nonzeroFailure.Code);

        // Scoop current takes precedence over Scoop shims and reports IsScoopManaged=true.
        var scoopCurrentDir = Path.Combine(scoopAppDir, "current");
        Directory.CreateDirectory(scoopCurrentDir);
        WriteVfoxCmd(Path.Combine(scoopCurrentDir, "vfox.cmd"), versionOutput: "vfox version 1.1.0");

        var verifiedResult = await resolver.ResolveVerifiedAsync(cancellationToken: ct);
        Assert.True(verifiedResult.TryGetSuccess(out var verifiedInfo));
        Assert.Equal(envHome, verifiedInfo.VfoxHome);
        Assert.Equal(VfoxHomeSource.EnvironmentVariable, verifiedInfo.HomeSource);
        Assert.Equal(Path.Combine(dotVfox, "config.yaml"), verifiedInfo.ConfigFilePath);
        Assert.Equal(Path.Combine(envHome, "config.yaml"), verifiedInfo.SharedConfigFilePath);
        Assert.Equal(VfoxExecutableSource.ScoopCurrent, verifiedInfo.ExecutableSource);
        Assert.True(verifiedInfo.IsScoopManaged);
        Assert.True(verifiedInfo.IsVersionSupported);
        Assert.Equal(new VfoxSemVer(1, 1, 0), verifiedInfo.Version);

        // Cancellation forwarded during ProbeAsync instead of degrading into missing version.
        using var cancelCts = new CancellationTokenSource();
        await cancelCts.CancelAsync();
        var cancelledProbe = await resolver.ProbeAsync(cancellationToken: cancelCts.Token);
        Assert.True(cancelledProbe.TryGetFailure(out var cancelFailure));
        Assert.Equal(WinRackErrorCode.Cancelled, cancelFailure.Code);

        // Fresh-environment mode checks IFreshEnvironmentProvider PATH before non-empty inherited PATH.
        var stalePathDir = Path.Combine(sandbox.RootDirectory, "stale-path");
        var freshPathDir = Path.Combine(sandbox.RootDirectory, "fresh-path");
        Directory.CreateDirectory(stalePathDir);
        Directory.CreateDirectory(freshPathDir);
        WriteVfoxCmd(Path.Combine(freshPathDir, "vfox.cmd"), versionOutput: "vfox version 1.1.0");
        var emptyProgramDataDir = Path.Combine(sandbox.RootDirectory, "empty-progdata");
        Directory.CreateDirectory(emptyProgramDataDir);
        var freshResolver = new VfoxPathResolver(
            processRunner,
            freshEnvironmentProvider: new StaticFreshEnvProvider(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["PATH"] = freshPathDir,
            }),
            environmentVariableReader: name => string.Equals(name, "PATH", StringComparison.OrdinalIgnoreCase) ? stalePathDir : null,
            userProfileDirectory: sandbox.UserProfileDirectory,
            programDataDirectory: emptyProgramDataDir,
            executableFileName: "vfox.cmd",
            useFreshEnvironment: true);
        var freshPaths = freshResolver.ResolvePaths();
        Assert.True(freshPaths.TryGetSuccess(out var freshEnvInfo));
        Assert.Equal(VfoxExecutableSource.Path, freshEnvInfo.ExecutableSource);
        Assert.Equal(Path.Combine(freshPathDir, "vfox.cmd"), freshEnvInfo.ExecutablePath);

        // Tier 1 customVfoxHome and unsafe UNC rejection.
        var customExe = Path.Combine(customHome, "vfox.cmd");
        WriteVfoxCmd(customExe, versionOutput: "vfox version 1.2.3-beta.1");
        var customSettings = WinRackSettings.CreateDefault() with { CustomVfoxHome = customHome };
        var customVerified = await resolver.ResolveVerifiedAsync(customSettings, ct);
        Assert.True(customVerified.TryGetSuccess(out var customInfo));
        Assert.Equal(customHome, customInfo.VfoxHome);
        Assert.Equal(VfoxHomeSource.CustomSettings, customInfo.HomeSource);
        Assert.Equal(VfoxExecutableSource.CustomVfoxHome, customInfo.ExecutableSource);
        Assert.Equal(customExe, customInfo.ExecutablePath);
        Assert.True(customInfo.IsVersionSupported);

        var uncSettings = WinRackSettings.CreateDefault() with { CustomVfoxHome = @"\\server\share\vfox" };
        var uncResult = resolver.ResolvePaths(uncSettings);
        Assert.True(uncResult.TryGetFailure(out var uncFailure));
        Assert.Equal(WinRackErrorCode.ValidationFailed, uncFailure.Code);
    }

    [Fact]
    public void VfoxSemVerRequiresCompleteTokenAndOrdersPreReleasePerSemVer2()
    {
        Assert.True(VfoxSemVer.TryParse("vfox version 1.1.0", out var v110));
        Assert.NotNull(v110);
        Assert.True(v110.IsSupported);
        Assert.Equal("1.1.0", v110.ToString());

        Assert.False(VfoxSemVer.TryParse("vfox version 1.1", out _));
        Assert.False(VfoxSemVer.TryParse("vfox version 1.1.0oops", out _));
        Assert.False(VfoxSemVer.TryParse("vfox version 01.1.0", out _));
        Assert.False(VfoxSemVer.TryParse("1.1.0-01", out _));
        Assert.True(VfoxSemVer.TryParse("v1.1.0+build.01", out var withBuildMeta));
        Assert.NotNull(withBuildMeta);
        Assert.False(VfoxSemVer.TryParse("no version here", out _));
        Assert.False(VfoxSemVer.TryParse(null, out _));

        Assert.True(VfoxSemVer.TryParse("1.1.0-rc.2", out var rc2));
        Assert.True(VfoxSemVer.TryParse("1.1.0-rc.10", out var rc10));
        Assert.True(VfoxSemVer.TryParse("1.1.0-RC.1", out var upperRc));
        Assert.True(VfoxSemVer.TryParse("1.1.0-rc.1", out var lowerRc));
        Assert.True(VfoxSemVer.TryParse("1.1.0-1", out var numericPre));
        Assert.True(VfoxSemVer.TryParse("1.1.0-alpha", out var alphaPre));

        Assert.NotNull(rc2);
        Assert.NotNull(rc10);
        Assert.NotNull(upperRc);
        Assert.NotNull(lowerRc);
        Assert.NotNull(numericPre);
        Assert.NotNull(alphaPre);

        Assert.True(rc10 > rc2);
        Assert.True(rc2 < rc10);
        Assert.True(upperRc < lowerRc);
        Assert.True(numericPre < alphaPre);
        Assert.True(v110 > rc10);
        Assert.True(v110 >= new VfoxSemVer(1, 1, 0));
        Assert.True(v110 <= new VfoxSemVer(1, 1, 0));
    }

    [Fact]
    public async Task VfoxCommandRunnerLoadsSettingsBeforeLockClosesStdinAndHandlesFailuresSafely()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var ct = TestContext.Current.CancellationToken;
        var harness = CreateHarness(sandbox);
        WriteDispatchVfoxCmd(harness.VfoxExePath, harness.FixturesDir, harness.ArgsLogPath);

        // Corrupt settings.json must recover under LockDomain.Settings BEFORE acquiring LockDomain.Vfox.
        await File.WriteAllTextAsync(harness.PathProvider.SettingsFilePath, "{corrupt json", ct);
        var broadcastCalledWithReleasedLock = false;
        var runAfterCorruptSettings = await harness.CommandRunner.RunWriteAsync(
            "vfox.test.write",
            ["use", "-g", "nodejs@20.11.0"],
            timeout: TimeSpan.FromSeconds(10),
            postLockAction: () =>
            {
                var probeLock = harness.LockManager.AcquireAsync(LockDomain.Vfox, "probe.postlock", TimeSpan.Zero, ct)
                    .AsTask()
                    .GetAwaiter()
                    .GetResult();
                if (probeLock.TryGetSuccess(out var probeLease))
                {
                    broadcastCalledWithReleasedLock = true;
                    probeLease.Dispose();
                }

                return true;
            },
            cancellationToken: ct);

        Assert.True(runAfterCorruptSettings.TryGetSuccess(out var result));
        Assert.True(result.EnvironmentBroadcastSucceeded);
        Assert.True(broadcastCalledWithReleasedLock);

        // Verify real child process sees closed stdin EOF immediately (0 lines read, no hang).
        var stdinProbe = await harness.CommandRunner.RunReadAsync(["stdin-probe"], cancellationToken: ct);
        Assert.True(stdinProbe.TryGetSuccess(out var stdinCmd));
        Assert.Equal("0", stdinCmd.StandardOutput.Trim());

        // Distinguish committed write whose post-write finalization failed from a failed pre-write hook.
        var preWriteFail = await harness.CommandRunner.RunWriteAsync(
            "vfox.test.prefail",
            ["use", "-g", "nodejs@20.11.0"],
            beforeWriteUnderLock: static (_, _) => ValueTask.FromResult(WinRackResult.Fail(WinRackErrorCode.ValidationFailed, "Blocked pre-write")),
            cancellationToken: ct);
        Assert.True(preWriteFail.TryGetFailure(out var preFailure));
        Assert.Equal(WinRackErrorCode.ValidationFailed, preFailure.Code);

        var postWriteFail = await harness.CommandRunner.RunWriteAsync(
            "vfox.test.postfail",
            ["use", "-g", "nodejs@20.11.0"],
            afterWriteSuccessUnderLock: static (_, _) => ValueTask.FromResult(
                WinRackResult.Fail(
                    WinRackErrorCode.LockBusy,
                    "Journal busy",
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["snapshotId"] = "snap-pending-1" })),
            cancellationToken: ct);
        Assert.True(postWriteFail.TryGetSuccess(out var postFailCmd));
        Assert.False(postFailCmd.SnapshotFinalized);
        Assert.Equal("snap-pending-1", postFailCmd.PendingSnapshotId);

        // Throwing journal finalization after exit 0 must still return a committed result with SnapshotFinalized = false.
        var postWriteThrow = await harness.CommandRunner.RunWriteAsync(
            "vfox.test.postthrow",
            ["use", "-g", "nodejs@20.11.0"],
            afterWriteSuccessUnderLock: static (_, _) => throw new IOException("Simulated post-write journal I/O error."),
            cancellationToken: ct);
        Assert.True(postWriteThrow.TryGetSuccess(out var postThrowCmd));
        Assert.False(postThrowCmd.SnapshotFinalized);

        // Cancellation during post-write journal finalization must still preserve exit-0 committed result.
        var postWriteCancel = await harness.CommandRunner.RunWriteAsync(
            "vfox.test.postcancel",
            ["use", "-g", "nodejs@20.11.0"],
            afterWriteSuccessUnderLock: static (_, _) => throw new OperationCanceledException("Simulated post-write cancellation."),
            cancellationToken: ct);
        Assert.True(postWriteCancel.TryGetSuccess(out var postCancelCmd));
        Assert.False(postCancelCmd.SnapshotFinalized);

        // Post-lock exception must not mask completed mutation or abort audit logging.
        var throwingBroadcastRes = await harness.CommandRunner.RunWriteAsync(
            "vfox.test.throwpost",
            ["use", "-g", "nodejs@20.11.0"],
            postLockAction: static () => throw new InvalidOperationException("Broadcast failure"),
            cancellationToken: ct);
        Assert.True(throwingBroadcastRes.TryGetSuccess(out var throwBroadcastCmd));
        Assert.False(throwBroadcastCmd.EnvironmentBroadcastSucceeded);

        // Settings forward-schema failure must fail rather than falling back to defaults.
        await File.WriteAllTextAsync(harness.PathProvider.SettingsFilePath, "{\"schemaVersion\": 999}", ct);
        var schemaFailRes = await harness.CommandRunner.RunWriteAsync(
            "vfox.test.schemafail",
            ["use", "-g", "nodejs@20.11.0"],
            cancellationToken: ct);
        Assert.True(schemaFailRes.TryGetFailure(out var schemaFailure));
        Assert.Equal(WinRackErrorCode.UnsupportedSchemaVersion, schemaFailure.Code);

        // Restore valid settings for remaining checks.
        File.Delete(harness.PathProvider.SettingsFilePath);

        // Generic failure containing a secret URL -> GeneralError with redacted detail.
        WriteVfoxCmd(
            harness.VfoxExePath,
            versionOutput: "vfox version 1.1.0",
            errorText: "failed connecting to http://bob:TopSecret99@proxy.local:8080",
            exitCodeOnCommands: 2);

        var genericFail = await harness.CommandRunner.RunReadAsync(["doctor", "--json"], cancellationToken: ct);
        Assert.True(genericFail.TryGetFailure(out var genericFailure));
        Assert.Equal(WinRackErrorCode.GeneralError, genericFailure.Code);
        Assert.DoesNotContain("TopSecret99", genericFailure.Detail, StringComparison.Ordinal);

        // Structured logger records non-zero exit (2002) and non-cancelled process failure (2001), while skipping Cancelled.
        var vfoxLogger = new CapturingLogger<VfoxCommandRunner>();
        var loggedRunner = new VfoxCommandRunner(
            harness.PathResolver,
            new CliWrapProcessRunner(new Win32FreshEnvironmentProvider()),
            harness.LockManager,
            harness.SettingsStore,
            harness.AuditLogWriter,
            sandbox.TimeProvider,
            logger: vfoxLogger);
        var loggedNonZero = await loggedRunner.RunReadAsync(["doctor", "--json"], cancellationToken: ct);
        Assert.True(loggedNonZero.IsFailure);
        Assert.Contains(vfoxLogger.Entries, static e => e.EventId.Id == 2002);

        // Real timeout against a slow vfox shim logs process failure (2001) including empty-arg fallback.
        var slowShimPath = Path.Combine(sandbox.RootDirectory, "slow-vfox.cmd");
        await File.WriteAllTextAsync(
            slowShimPath,
            "@echo off\r\nif \"%~1\"==\"--version\" (\r\n  echo vfox version 1.1.0\r\n  exit /b 0\r\n)\r\nping -n 4 127.0.0.1 >nul\r\nexit /b 0\r\n",
            ct);
        var slowEnv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["PATH"] = sandbox.RootDirectory,
            ["VFOX_HOME"] = harness.VfoxHome,
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        var slowResolver = new VfoxPathResolver(
            new CliWrapProcessRunner(new Win32FreshEnvironmentProvider()),
            new StaticFreshEnvProvider(slowEnv),
            key => slowEnv.TryGetValue(key, out var val) ? val : null,
            sandbox.UserProfileDirectory,
            sandbox.RootDirectory,
            "slow-vfox.cmd");
        var processFailLogger = new CapturingLogger<VfoxCommandRunner>();
        var timeoutRunner = new VfoxCommandRunner(
            slowResolver,
            new CliWrapProcessRunner(new Win32FreshEnvironmentProvider()),
            harness.LockManager,
            harness.SettingsStore,
            logger: processFailLogger);
        var timeoutRes = await timeoutRunner.RunReadAsync([], timeout: TimeSpan.FromMilliseconds(200), cancellationToken: ct);
        Assert.True(timeoutRes.TryGetFailure(out var timeoutFailure));
        Assert.Equal(WinRackErrorCode.ProcessTimeout, timeoutFailure.Code);
        Assert.Contains(processFailLogger.Entries, static e => e.EventId.Id == 2001 && e.Message.Contains("<empty>", StringComparison.Ordinal));

        // Real cooperative cancellation maps to Cancelled and must not emit warning logs.
        var cancelledLogger = new CapturingLogger<VfoxCommandRunner>();
        var cancelledRunner = new VfoxCommandRunner(
            slowResolver,
            new CliWrapProcessRunner(new Win32FreshEnvironmentProvider()),
            harness.LockManager,
            harness.SettingsStore,
            logger: cancelledLogger);
        using var cancelCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cancelCts.CancelAfter(TimeSpan.FromMilliseconds(350));
        var cancelledRes = await cancelledRunner.RunReadAsync(["list"], timeout: TimeSpan.FromSeconds(5), cancellationToken: cancelCts.Token);
        Assert.True(cancelledRes.TryGetFailure(out var cancelledFailure));
        Assert.Equal(WinRackErrorCode.Cancelled, cancelledFailure.Code);
        Assert.Empty(cancelledLogger.Entries);

        // Developer Mode symlink privilege error (0x80070522).
        WriteVfoxCmd(
            harness.VfoxExePath,
            versionOutput: "vfox version 1.1.0",
            errorText: "A required privilege is not held by the client (0x80070522)",
            exitCodeOnCommands: 1);

        var devModeResult = await harness.CommandRunner.RunWriteAsync(
            "vfox.test.devmode",
            ["install", "nodejs@20.11.0"],
            hasExplicitTimeout: true,
            timeout: null,
            cancellationToken: ct);

        Assert.True(devModeResult.TryGetFailure(out var devModeFailure));
        Assert.Equal(WinRackErrorCode.DeveloperModeDisabled, devModeFailure.Code);

        // Lock contention test via suppressed ExecutionContext flow.
        var outerLease = await harness.LockManager.AcquireAsync(LockDomain.Vfox, "outer.hold", TimeSpan.FromSeconds(5), ct);
        Assert.True(outerLease.TryGetSuccess(out var held));
        await using (held)
        {
            var busyLockManager = new FileCrossProcessLockManager(harness.PathProvider, ProcessRole.Cli);
            var busyRunner = new VfoxCommandRunner(
                harness.PathResolver,
                new CliWrapProcessRunner(new Win32FreshEnvironmentProvider()),
                busyLockManager,
                harness.SettingsStore,
                harness.AuditLogWriter,
                sandbox.TimeProvider,
                useFreshEnvironment: false);

            Task<WinRackResult<VfoxCommandResult>> busyTask;
            using (ExecutionContext.SuppressFlow())
            {
                busyTask = Task.Run(
                    async () => await busyRunner.RunWriteAsync("vfox.test.busy", ["list"], cancellationToken: ct),
                    ct);
            }

            var busyRes = await busyTask;
            Assert.True(busyRes.TryGetFailure(out var busyFailure));
            Assert.Equal(WinRackErrorCode.LockBusy, busyFailure.Code);
        }

        var auditRead = await harness.AuditLogWriter.ReadMergedAsync(cancellationToken: ct);
        Assert.True(auditRead.TryGetSuccess(out var auditEntries));
        Assert.Contains(auditEntries, static e => e.Operation == "vfox.test.write" && e.Outcome == AuditOutcome.Success);
        Assert.Contains(auditEntries, static e => e.Operation == "vfox.test.throwpost" && e.Outcome == AuditOutcome.Success);
        Assert.Contains(auditEntries, static e => e.Operation == "vfox.test.devmode" && e.ErrorCode == WinRackErrorCode.DeveloperModeDisabled);

        Assert.False(VfoxCommandRunner.TryValidateIdentifier("-bad", out _));
        Assert.False(VfoxCommandRunner.TryValidateIdentifier("bad name", out _));
        Assert.False(VfoxCommandRunner.TryValidateToken("bad\nline", out _));
        Assert.False(VfoxCommandRunner.TryValidateToken(null, out _));
    }

    [Fact]
    public async Task VfoxServiceHandlesUpstreamVfox110ContractsAndSecurityGuards()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var ct = TestContext.Current.CancellationToken;
        var externalNodeDir = Path.Combine(sandbox.RootDirectory, "external-node");
        Directory.CreateDirectory(externalNodeDir);

        var harness = CreateHarness(sandbox);
        var installedPluginDir = Path.Combine(harness.VfoxHome, "plugin", "nodejs");
        Directory.CreateDirectory(installedPluginDir);

        // User global `.vfox.toml` provides global active versions (even if project/session `vfox current` differs).
        await File.WriteAllTextAsync(
            Path.Combine(harness.UserVfoxHome, ".vfox.toml"),
            "[tools]\nnodejs = \"20.11.0\"\njava = { version = \"21.0.1+12\", vendor = \"openjdk\" }\n",
            new UTF8Encoding(false),
            ct);

        var broadcastCount = 0;
        var lockHeldDuringBroadcast = true;
        var service = new VfoxService(
            harness.PathResolver,
            harness.CommandRunner,
            harness.SettingsStore,
            broadcastEnvironmentChange: () =>
            {
                broadcastCount++;
                var probeLock = harness.LockManager.AcquireAsync(LockDomain.Vfox, "probe.service", TimeSpan.Zero, ct)
                    .AsTask()
                    .GetAwaiter()
                    .GetResult();
                if (probeLock.TryGetSuccess(out var probeLease))
                {
                    lockHeldDuringBroadcast = false;
                    probeLease.Dispose();
                }

                return true;
            });

        // Upstream `vfox 1.1.0` fixtures.
        WriteFixture(harness.FixturesDir, "list.txt",
            "All installed sdk versions\n" +
            "├─┬java\n" +
            "│ └──21.0.1+12 (linked → C:\\jdk21) [alias: lts]\n" +
            "└─┬nodejs\n" +
            "  ├──20.11.0\n" +
            "  └──18.20.4\n");
        WriteFixture(harness.FixturesDir, "current.txt", "nodejs -> 18.20.4\npython -> N/A\n");
        WriteFixture(harness.FixturesDir, "available.txt",
            "AVAILABLE PLUGINS\n\n" +
            "  nodejs   ✓  https://github.com/version-fox/vfox-nodejs\n" +
            "  flutter  ✓  https://github.com/version-fox/vfox-flutter\n" +
            "  custom   ✗  https://example.com/custom-plugin\n\n" +
            "  Use 'vfox add <plugin>' to install\n");
        WriteFixture(harness.FixturesDir, "search.txt",
            "Available versions:\n" +
            " - 21.0.1 (LTS) [jre 21.0.1+12] (installed)\n" +
            " - 17.0.10+7 (LTS)\n");
        WriteFixture(harness.FixturesDir, "alias.txt",
            "nodejs@lts -> nodejs@20.11.0\n" +
            "nodejs@work -> nodejs@18.20.4\n");
        var linkWithParensDir = Path.Combine(sandbox.RootDirectory, "SDKs", "JDK (x64)");
        var linkWithTwoSpaceParensDir = Path.Combine(sandbox.RootDirectory, "SDKs", "JDK  (x64)");
        Directory.CreateDirectory(linkWithParensDir);
        Directory.CreateDirectory(linkWithTwoSpaceParensDir);
        WriteFixture(harness.FixturesDir, "linkdetect.txt",
            $"Found:\n  nodejs@20.10.0  {externalNodeDir}  (preinstalled)\n  java@21.0.2  {linkWithParensDir}\n  rust@1.80.0  {linkWithTwoSpaceParensDir}\nUse the -y flag to link what was found in non-interactive environments\n");
        WriteFixture(
            harness.FixturesDir,
            "doctor.txt",
            """
            {
              "ok": false,
              "findings": [
                {
                  "id": "sdk.drift",
                  "severity": "warn",
                  "sdk": "flutter",
                  "version": "3.24.0",
                  "message": "Flutter SDK files modified in place",
                  "detail": { "message": "Checksum mismatch", "path": "C:\\sdks\\flutter" },
                  "fix": [ "vfox install --reinstall flutter@3.24.0" ],
                  "ignored": false
                },
                {
                  "id": "sdk.no-receipt",
                  "severity": "warn",
                  "message": "Run vfox doctor --adopt to record receipts",
                  "ignored": true
                },
                {
                  "id": "path.shadowed",
                  "severity": "error",
                  "message": "System node shadows vfox shim"
                }
              ]
            }
            """);

        WriteDispatchVfoxCmd(harness.VfoxExePath, harness.FixturesDir, harness.ArgsLogPath, linkDetectExitCode: 1, doctorExitCode: 1);

        var envProbe = await service.ProbeEnvironmentAsync(ct);
        Assert.True(envProbe.TryGetSuccess(out var envInfo));
        Assert.True(envInfo.IsVersionSupported);

        // Verify tree parser + global `.vfox.toml` precedence over session `vfox current` (20.11.0 wins over 18.20.4!).
        var installed = await service.ListInstalledSdksAsync(ct);
        Assert.True(installed.TryGetSuccess(out var sdks));
        Assert.Equal(2, sdks.Count);
        Assert.DoesNotContain(sdks, static s => s.SdkName.Equals("All", StringComparison.OrdinalIgnoreCase));
        var javaSdk = Assert.Single(sdks, static s => s.SdkName == "java");
        Assert.Equal("21.0.1+12", javaSdk.ActiveGlobalVersion);
        Assert.True(javaSdk.Versions[0].IsLinkedExternal);
        Assert.Equal("21.0.1+12", javaSdk.Versions[0].Version);
        var nodeSdk = Assert.Single(sdks, static s => s.SdkName == "nodejs");
        Assert.Equal("20.11.0", nodeSdk.ActiveGlobalVersion);

        // Verify `vfox.toml` (`["tools"]` quoted table) takes precedence over `.tool-versions`.
        File.Delete(Path.Combine(harness.UserVfoxHome, ".vfox.toml"));
        await File.WriteAllTextAsync(
            Path.Combine(harness.UserVfoxHome, "vfox.toml"),
            "[\"tools\"]\nnodejs = \"20.11.0\"\n",
            new UTF8Encoding(false),
            ct);
        await File.WriteAllTextAsync(
            Path.Combine(harness.UserVfoxHome, ".tool-versions"),
            "# global versions\nnodejs 18.20.4\n",
            new UTF8Encoding(false),
            ct);
        var vfoxTomlPriorityRes = await service.ListInstalledSdksAsync(ct);
        Assert.True(vfoxTomlPriorityRes.TryGetSuccess(out var vfoxTomlSdks));
        Assert.Equal("20.11.0", Assert.Single(vfoxTomlSdks, static s => s.SdkName == "nodejs").ActiveGlobalVersion);

        // Verify `.tool-versions` fallback when neither `.vfox.toml` nor `vfox.toml` exists.
        File.Delete(Path.Combine(harness.UserVfoxHome, "vfox.toml"));
        var toolVersionsRes = await service.ListInstalledSdksAsync(ct);
        Assert.True(toolVersionsRes.TryGetSuccess(out var toolVersionsSdks));
        Assert.Equal("18.20.4", Assert.Single(toolVersionsSdks, static s => s.SdkName == "nodejs").ActiveGlobalVersion);

        // Verify session `vfox current` does NOT leak into global highlight when no global manifest exists.
        File.Delete(Path.Combine(harness.UserVfoxHome, ".tool-versions"));
        var installedNoGlobal = await service.ListInstalledSdksAsync(ct);
        Assert.True(installedNoGlobal.TryGetSuccess(out var noGlobalSdks));
        var nodeNoGlobal = Assert.Single(noGlobalSdks, static s => s.SdkName == "nodejs");
        Assert.Null(nodeNoGlobal.ActiveGlobalVersion);

        // Verify clean vfox install (exit 1 `you don't have any sdk installed yet`) returns empty list instead of GeneralError.
        var prevListText = await File.ReadAllTextAsync(Path.Combine(harness.FixturesDir, "list.txt"), ct);
        WriteFixture(harness.FixturesDir, "list.txt", "you don't have any sdk installed yet\n");
        var dispatchBackup = await File.ReadAllTextAsync(harness.VfoxExePath, ct);
        await File.WriteAllTextAsync(
            harness.VfoxExePath,
            dispatchBackup.Replace("if \"%~1\"==\"list\" (\n  if exist \"" + harness.FixturesDir + "\\list.txt\" type \"" + harness.FixturesDir + "\\list.txt\"\n  exit /b 0\n)",
                "if \"%~1\"==\"list\" (\n  type \"" + harness.FixturesDir + "\\list.txt\"\n  exit /b 1\n)", StringComparison.Ordinal),
            new UTF8Encoding(false),
            ct);
        var emptyListRes = await service.ListInstalledSdksAsync(ct);
        Assert.True(emptyListRes.TryGetSuccess(out var emptySdks));
        Assert.Empty(emptySdks);
        WriteFixture(harness.FixturesDir, "list.txt", prevListText);
        WriteDispatchVfoxCmd(harness.VfoxExePath, harness.FixturesDir, harness.ArgsLogPath, linkDetectExitCode: 1, doctorExitCode: 1);

        // Verify `ListInstalledSdksWithSettingsAsync` does not mutate corrupt `settings.json` on disk.
        await File.WriteAllTextAsync(harness.PathProvider.SettingsFilePath, "{corrupt json", ct);
        var withSettingsRes = await service.ListInstalledSdksWithSettingsAsync(WinRackSettings.CreateDefault(), ct);
        Assert.True(withSettingsRes.TryGetSuccess(out var withSettingsSdks));
        Assert.Equal(2, withSettingsSdks.Count);
        Assert.Equal("{corrupt json", await File.ReadAllTextAsync(harness.PathProvider.SettingsFilePath, ct));
        Assert.Empty(Directory.EnumerateFiles(harness.PathProvider.DataRoot, "settings.corrupt-*.bak"));
        File.Delete(harness.PathProvider.SettingsFilePath);

        // Verify `vfox available`: `Use` footer is skipped, `✓` does not mark uninstalled plugins as installed.
        var avail = await service.ListAvailablePluginsAsync(ct);
        Assert.True(avail.TryGetSuccess(out var plugins));
        Assert.Equal(3, plugins.Count);
        Assert.DoesNotContain(plugins, static p => p.Name.Equals("Use", StringComparison.OrdinalIgnoreCase));
        Assert.True(Assert.Single(plugins, static p => p.Name == "nodejs").IsInstalled);
        Assert.False(Assert.Single(plugins, static p => p.Name == "flutter").IsInstalled);
        Assert.False(Assert.Single(plugins, static p => p.Name == "custom").IsInstalled);

        // Verify `vfox search` preserves primary version token, `(LTS)` note, `[jre 21.0.1+12]` addition, and `(installed)` flag.
        var versions = await service.SearchVersionsAsync("java", ct);
        Assert.True(versions.TryGetSuccess(out var verList));
        Assert.Equal(2, verList.Count);
        Assert.Equal("21.0.1", verList[0].Version);
        Assert.Equal("LTS", verList[0].Note);
        Assert.True(verList[0].IsLts);
        Assert.Equal(["jre 21.0.1+12"], verList[0].Additions);
        Assert.Equal("jre 21.0.1+12", verList[0].AdditionsDisplay);
        Assert.True(verList[0].IsInstalled);
        Assert.Equal("17.0.10+7", verList[1].Version);
        Assert.Equal("LTS", verList[1].Note);
        Assert.Null(verList[1].Additions);
        Assert.Equal(string.Empty, verList[1].AdditionsDisplay);
        Assert.False(verList[1].IsInstalled);

        // Verify structured unbulleted lines, multi-addition lines, non-LTS notes, `[installed]`, and plain fallback tokens.
        WriteFixture(
            harness.FixturesDir,
            "search.txt",
            "Available versions:\n" +
            "-> 26.15.0 (LTS) [npm 11.21.3]\n" +
            "   26.14.0 (LTS) [npm 11.21.3] [corepack 0.31.0]\n" +
            " - 3.50.3-x64 (stable) [dart 3.14.3] [installed]\n" +
            " - 22.14.0 (LTS) (recommended) ( ) [ ]\n" +
            " - 26.15.0 (duplicate ignored)\n" +
            "20.11.0, 18.20.4 | latest\n");
        var richVersions = await service.SearchVersionsAsync("nodejs", ct);
        Assert.True(richVersions.TryGetSuccess(out var richList));
        Assert.Equal(6, richList.Count);
        Assert.Equal("26.15.0", richList[0].Version);
        Assert.Equal("LTS", richList[0].Note);
        Assert.Equal(["npm 11.21.3"], richList[0].Additions);
        Assert.False(richList[0].IsInstalled);
        Assert.True(richList[0].MatchesQuery(null));
        Assert.True(richList[0].MatchesQuery("26.15"));
        Assert.True(richList[0].MatchesQuery("lts"));
        Assert.True(richList[0].MatchesQuery("npm 11.21"));
        Assert.False(richList[0].MatchesQuery("dart"));

        Assert.Equal("26.14.0", richList[1].Version);
        Assert.Equal("npm 11.21.3 · corepack 0.31.0", richList[1].AdditionsDisplay);

        Assert.Equal("3.50.3-x64", richList[2].Version);
        Assert.Equal("stable", richList[2].Note);
        Assert.False(richList[2].IsLts);
        Assert.Equal(["dart 3.14.3"], richList[2].Additions);
        Assert.True(richList[2].IsInstalled);

        Assert.Equal("22.14.0", richList[3].Version);
        Assert.Equal("LTS · recommended", richList[3].Note);
        Assert.Null(richList[3].Additions);

        Assert.Equal("20.11.0", richList[4].Version);
        Assert.Null(richList[4].Note);
        Assert.Equal("18.20.4", richList[5].Version);

        // Verify `vfox alias list` native `sdk@alias -> sdk@version` format.
        var aliasesRes = await service.ListAliasesAsync("nodejs", ct);
        Assert.True(aliasesRes.TryGetSuccess(out var aliasList));
        Assert.Equal(2, aliasList.Count);
        Assert.Contains(aliasList, static a => a.SdkName == "nodejs" && a.AliasName == "lts" && a.ResolvedVersion == "20.11.0");

        // Verify `vfox doctor --json` native schema even with exit code 1.
        var doctorRes = await service.RunDoctorAsync(ct);
        Assert.True(doctorRes.TryGetSuccess(out var report));
        Assert.True(report.ParsedFromJson);
        Assert.False(report.Healthy);
        Assert.Contains(report.Issues, static i => i.IsSdkDrift && i.SdkName == "flutter" && i.Version == "3.24.0" && i.SuggestedAction == "vfox install --reinstall flutter@3.24.0");
        Assert.Contains(report.Issues, static i => i.RequiresAdopt && i.Ignored);
        Assert.Contains(report.Issues, static i => i.Code == "path.shadowed" && i.Severity == VfoxDoctorSeverity.Error);

        // Verify null element inside doctor JSON array returns clean failure on BOTH exit 1 and exit 0 (never falls back to healthy text).
        WriteFixture(harness.FixturesDir, "doctor.txt", "{\"issues\":[null]}");
        var nullDoctorExit1 = await service.RunDoctorAsync(ct);
        Assert.True(nullDoctorExit1.TryGetFailure(out _));

        WriteDispatchVfoxCmd(harness.VfoxExePath, harness.FixturesDir, harness.ArgsLogPath, linkDetectExitCode: 1, doctorExitCode: 0);
        var nullDoctorExit0 = await service.RunDoctorAsync(ct);
        Assert.True(nullDoctorExit0.TryGetFailure(out var nullDoctorExit0Fail));
        Assert.Equal(WinRackErrorCode.ConfigCorrupted, nullDoctorExit0Fail.Code);
        WriteDispatchVfoxCmd(harness.VfoxExePath, harness.FixturesDir, harness.ArgsLogPath, linkDetectExitCode: 1, doctorExitCode: 1);

        // Plugin source with embedded HTTP or HTTPS credentials must be rejected (CWE-319 / CWE-214).
        Assert.True((await service.AddPluginAsync("nodejs", "http://alice:pass@example.com/plug", cancellationToken: ct)).IsFailure);
        Assert.True((await service.AddPluginAsync("nodejs", "https://alice:pass@github.com/example/plug", cancellationToken: ct)).IsFailure);
        Assert.True((await service.AddPluginAsync("nodejs", "ftp://invalid.local/plug", cancellationToken: ct)).IsFailure);

        // Registry catalog add omits `-s`, whereas custom plugin source accepts `.zip`/`.lua` URLs via `-s`.
        Assert.True((await service.AddPluginAsync("java", cancellationToken: ct)).IsSuccess);
        Assert.True((await service.AddPluginAsync("nodejs", "https://github.com/version-fox/vfox-nodejs/releases/download/v0.0.5/vfox-nodejs_0.0.5.zip", cancellationToken: ct)).IsSuccess);
        Assert.True((await service.UpdatePluginAsync("nodejs", cancellationToken: ct)).IsSuccess);
        Assert.True((await service.UpdateAllPluginsAsync(cancellationToken: ct)).IsSuccess);
        Assert.True((await service.InstallVersionAsync("go", "1.23.0", reinstall: false, cancellationToken: ct)).IsSuccess);
        Assert.True((await service.InstallVersionAsync("flutter", "3.24.0", reinstall: true, cancellationToken: ct)).IsSuccess);
        Assert.True((await service.UseGlobalVersionAsync("nodejs", "20.11.0", cancellationToken: ct)).IsSuccess);
        Assert.True((await service.UnuseGlobalVersionAsync("nodejs", cancellationToken: ct)).IsSuccess);
        Assert.True((await service.SetAliasAsync("nodejs", "lts", "20.11.0", cancellationToken: ct)).IsSuccess);
        Assert.True((await service.UnsetAliasAsync("nodejs", "lts", cancellationToken: ct)).IsSuccess);
        Assert.True((await service.UninstallVersionAsync("nodejs", "18.20.4", cancellationToken: ct)).IsSuccess);
        Assert.True((await service.RemovePluginAsync("nodejs", cancellationToken: ct)).IsSuccess);
        Assert.True((await service.AdoptDoctorReceiptsAsync(cancellationToken: ct)).IsSuccess);

        // Scoped `vfox link --detect <sdk>` handles exit code 1 discovery and preserves trailing parentheses on existing directory names including double spaces (`JDK  (x64)`).
        var detected = await service.DetectExternalSdksAsync("nodejs", ct);
        Assert.True(detected.TryGetSuccess(out var linkCandidates));
        Assert.Equal(3, linkCandidates.Count);
        var firstCandidate = Assert.Single(linkCandidates, static c => c.SdkName == "nodejs");
        Assert.Equal("20.10.0", firstCandidate.DetectedVersion);
        Assert.Equal(externalNodeDir, firstCandidate.DirectoryPath);
        var parensCandidate = Assert.Single(linkCandidates, static c => c.SdkName == "java");
        Assert.Equal(linkWithParensDir, parensCandidate.DirectoryPath);
        var twoSpaceParensCandidate = Assert.Single(linkCandidates, static c => c.SdkName == "rust");
        Assert.Equal(linkWithTwoSpaceParensDir, twoSpaceParensCandidate.DirectoryPath);

        Assert.True((await service.LinkExternalSdkAsync("nodejs", "20.10.0-custom", externalNodeDir, cancellationToken: ct)).IsSuccess);
        Assert.True((await service.LinkExternalSdkAsync("nodejs", "bad@ver", externalNodeDir, cancellationToken: ct)).IsFailure);
        Assert.True((await service.LinkExternalSdkAsync("nodejs", "20.10.0", @"\\unc\bad", cancellationToken: ct)).IsFailure);

        // When both stripped base directory and full `  (note)` directory exist, link detection must fail as ambiguous.
        var dualBaseDir = Path.Combine(sandbox.RootDirectory, "SDKs", "Dual");
        var dualFullDir = Path.Combine(sandbox.RootDirectory, "SDKs", "Dual  (preinstalled)");
        Directory.CreateDirectory(dualBaseDir);
        Directory.CreateDirectory(dualFullDir);
        WriteFixture(harness.FixturesDir, "linkdetect.txt", $"Found:\n  nodejs@20.10.0  {dualBaseDir}  (preinstalled)\n");
        var ambiguousLink = await service.DetectExternalSdksAsync("nodejs", ct);
        Assert.True(ambiguousLink.TryGetFailure(out var ambiguousLinkFail));
        Assert.Equal(WinRackErrorCode.ValidationFailed, ambiguousLinkFail.Code);

        Assert.Equal(2, broadcastCount);
        Assert.False(lockHeldDuringBroadcast);

        var loggedArgs = await File.ReadAllTextAsync(harness.ArgsLogPath, ct);
        Assert.Contains("add java", loggedArgs, StringComparison.Ordinal);
        Assert.DoesNotContain(
            loggedArgs.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries),
            static line => line.Contains("add -s", StringComparison.Ordinal) && line.Contains("java", StringComparison.Ordinal));
        Assert.Contains("add -s https://github.com/version-fox/vfox-nodejs/releases/download/v0.0.5/vfox-nodejs_0.0.5.zip nodejs", loggedArgs, StringComparison.Ordinal);
        Assert.Contains("remove --yes nodejs", loggedArgs, StringComparison.Ordinal);
        Assert.Contains("install --yes go@1.23.0", loggedArgs, StringComparison.Ordinal);
        Assert.Contains("install --yes --reinstall flutter@3.24.0", loggedArgs, StringComparison.Ordinal);
        Assert.Contains("use -g nodejs@20.11.0", loggedArgs, StringComparison.Ordinal);
        Assert.Contains("unuse -g nodejs", loggedArgs, StringComparison.Ordinal);
        Assert.Contains("doctor --adopt", loggedArgs, StringComparison.Ordinal);
        Assert.Contains($"link nodejs@20.10.0-custom {externalNodeDir}", loggedArgs, StringComparison.Ordinal);

        // Bulk update printing per-plugin failure on exit code 0 must promote to GeneralError.
        WriteFixture(harness.FixturesDir, "updateall.txt", "[1/2]: Updating nodejs plugin...\nUpdate plugin(broken) failed, network timeout\n");
        var partialUpdate = await service.UpdateAllPluginsAsync(cancellationToken: ct);
        Assert.True(partialUpdate.TryGetFailure(out var updateFailure));
        Assert.Equal(WinRackErrorCode.GeneralError, updateFailure.Code);
        Assert.Contains("broken", updateFailure.Detail, StringComparison.Ordinal);

        // Text fallback doctor when exit code 0 prints plain diagnostics (including numbered `[1]` bullets).
        WriteDispatchVfoxCmd(harness.VfoxExePath, harness.FixturesDir, harness.ArgsLogPath, linkDetectExitCode: 0, doctorExitCode: 0);
        WriteFixture(
            harness.FixturesDir,
            "doctor.txt",
            "[WARN] sdk.drift detected in flutter; run vfox install --reinstall\n" +
            "[ERROR] shadowed binary on PATH\n" +
            "[OK] registry reachable\n" +
            "[1] PATH check passed\n");
        var textDoctor = await service.RunDoctorAsync(ct);
        Assert.True(textDoctor.TryGetSuccess(out var textReport));
        Assert.False(textReport.ParsedFromJson);
        Assert.False(textReport.Healthy);
        Assert.Contains(textReport.Issues, static i => i.IsSdkDrift && i.Severity == VfoxDoctorSeverity.Warning);
        Assert.Contains(textReport.Issues, static i => i.Severity == VfoxDoctorSeverity.Error);
        Assert.Contains(textReport.Issues, static i => i.Severity == VfoxDoctorSeverity.Ok);
        Assert.Contains(textReport.Issues, static i => i.Message.StartsWith("[1]", StringComparison.Ordinal));

        // JSON arrays with invalid finding primitives or truncated arrays ([0], [0,, [true], [false], [null]) must fail with ConfigCorrupted rather than falling back to healthy text.
        foreach (var invalidArrayPayload in (string[])["[0]", "[0,", "[true]", "[false]", "[null]"])
        {
            WriteFixture(harness.FixturesDir, "doctor.txt", invalidArrayPayload);
            var invalidArrayRes = await service.RunDoctorAsync(ct);
            Assert.True(invalidArrayRes.TryGetFailure(out var invalidArrayFailure));
            Assert.Equal(WinRackErrorCode.ConfigCorrupted, invalidArrayFailure.Code);
        }

        // Array-root JSON doctor output & validation failure branches across IVfoxService.
        WriteFixture(
            harness.FixturesDir,
            "doctor.txt",
            """[{"code":"doctor.ok","severity":"ok","message":"Environment healthy"}]""");
        var arrayDoctor = await service.RunDoctorAsync(ct);
        Assert.True(arrayDoctor.TryGetSuccess(out var arrayReport));
        Assert.True(arrayReport.Healthy);
        Assert.Single(arrayReport.Issues);

        // Non-interactive child-process `path.not-activated` warning downgrades to Info so doctor stays healthy.
        WriteFixture(
            harness.FixturesDir,
            "doctor.txt",
            """{"ok":true,"issues":[{"code":"path.not-activated","severity":"warning","message":"vfox is not activated in this shell"}]}""");
        var notActivatedDoctor = await service.RunDoctorAsync(ct);
        Assert.True(notActivatedDoctor.TryGetSuccess(out var notActivatedReport));
        Assert.True(notActivatedReport.Healthy);
        var notActivatedIssue = Assert.Single(notActivatedReport.Issues);
        Assert.Equal(VfoxDoctorSeverity.Info, notActivatedIssue.Severity);

        Assert.True((await service.SearchVersionsAsync("-bad", ct)).IsFailure);
        Assert.True((await service.RemovePluginAsync("-bad", cancellationToken: ct)).IsFailure);
        Assert.True((await service.UpdatePluginAsync("-bad", cancellationToken: ct)).IsFailure);
        Assert.True((await service.InstallVersionAsync("bad name", "1.0.0", cancellationToken: ct)).IsFailure);
        Assert.True((await service.UninstallVersionAsync("bad name", "1.0.0", cancellationToken: ct)).IsFailure);
        Assert.True((await service.UseGlobalVersionAsync("nodejs", "bad\nver", cancellationToken: ct)).IsFailure);
        Assert.True((await service.UnuseGlobalVersionAsync("-bad", cancellationToken: ct)).IsFailure);
        Assert.True((await service.ListAliasesAsync("-bad", ct)).IsFailure);
        Assert.True((await service.SetAliasAsync("-bad", "lts", "1.0.0", cancellationToken: ct)).IsFailure);
        Assert.True((await service.UnsetAliasAsync("-bad", "lts", cancellationToken: ct)).IsFailure);
        Assert.True((await service.DetectExternalSdksAsync("-bad", ct)).IsFailure);
    }

    [Fact]
    public async Task VfoxConfigStoreMergesSharedAndUserYamlPreservesMultilineAndQuotedProxyAndLocksRollback()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var ct = TestContext.Current.CancellationToken;
        var harness = CreateHarness(sandbox);
        WriteDispatchVfoxCmd(harness.VfoxExePath, harness.FixturesDir, harness.ArgsLogPath);

        // Shared config under VFOX_HOME provides base registry & path defaults; user config under ~/.vfox overrides.
        await File.WriteAllTextAsync(
            harness.SharedConfigFilePath,
            "registry:\n  address: https://shared.example.com/vfox\npath:\n  mode: legacy\n",
            new UTF8Encoding(false),
            ct);

        var sharedOnlyLoad = await harness.ConfigStore.LoadAsync(ct);
        Assert.True(sharedOnlyLoad.TryGetSuccess(out var sharedDoc));
        Assert.True(sharedDoc.ConfigFileExists);
        Assert.Equal(harness.UserConfigFilePath, sharedDoc.ConfigFilePath);
        Assert.Equal("https://shared.example.com/vfox", sharedDoc.RegistryAddress);
        Assert.Equal(VfoxPathMode.Legacy, sharedDoc.PathMode);

        // User YAML with UTF-8 BOM, folded multiline proxy scalar, and quoted key `"proxy":` section.
        const string initialYaml =
            "# Top config comment\n" +
            "storage:\n" +
            "  sdkPath: \"C:\\\\vfox-sdks\"\n" +
            "\"proxy\":\n" +
            "  # Keep proxy note\n" +
            "  enable: true # preserve enable flag\n" +
            "  url: >-\n" +
            "    http://stale-folded.example.com:3128/\n" +
            "    old-path\n" +
            "path:\n" +
            "  mode: aggressive\n" +
            "  preserve:\n" +
            "    - \"C:\\\\tools\\\\python\"\n" +
            "legacyVersionFile:\n" +
            "  enable: false\n" +
            "  strategy: specified\n" +
            "diagnostics:\n" +
            "  ignore:\n" +
            "    - path.shadowed\n";

        var bomBytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(initialYaml)).ToArray();
        await File.WriteAllBytesAsync(harness.UserConfigFilePath, bomBytes, ct);

        var loadedRes = await harness.ConfigStore.LoadAsync(ct);
        Assert.True(loadedRes.TryGetSuccess(out var loaded));
        Assert.Equal(VfoxPathMode.Aggressive, loaded.PathMode);
        Assert.Equal("https://shared.example.com/vfox", loaded.RegistryAddress);
        Assert.Equal(["C:\\tools\\python"], loaded.PathPreserve);
        Assert.Equal(["path.shadowed"], loaded.DiagnosticsIgnore);

        // Scoop proxy sentinels, allowlist, and malformed YAML / value validations.
        var emptyConfigStore = new VfoxConfigStore(
            harness.PathResolver,
            harness.CommandRunner,
            harness.LockManager,
            AtomicFileWriter.Default,
            harness.SettingsStore,
            harness.ChangeJournal,
            harness.AuditLogWriter,
            sandbox.TimeProvider);
        Assert.True((await emptyConfigStore.SyncProxyAsync(true, "default", ct)).IsFailure);
        Assert.True((await harness.ConfigStore.SetValueAsync("proxy.url", "currentuser", ct)).IsFailure);
        Assert.True((await harness.ConfigStore.SetValueAsync("unknown.key", "x", ct)).IsFailure);
        Assert.True((await harness.ConfigStore.SetValueAsync("storage.sdkPath", @"\\remote\share", ct)).IsFailure);
        Assert.True((await harness.ConfigStore.SetValueAsync("proxy.enable", "notbool", ct)).IsFailure);
        Assert.True((await harness.ConfigStore.SetValueAsync("path.mode", "bogus", ct)).IsFailure);
        Assert.True((await harness.ConfigStore.SetValueAsync("legacyVersionFile.strategy", "bogus", ct)).IsFailure);
        Assert.True((await harness.ConfigStore.SetValueAsync("proxy.url", "ftp://bad-scheme", ct)).IsFailure);

        // Valid CLI config keys + corrupt YAML detection.
        var validSdkStorage = Path.Combine(sandbox.RootDirectory, "custom-sdk-storage");
        Assert.True((await harness.ConfigStore.SetValueAsync("storage.sdkPath", validSdkStorage, ct)).IsSuccess);
        Assert.True((await harness.ConfigStore.SetValueAsync("legacyVersionFile.enable", "true", ct)).IsSuccess);
        Assert.True((await harness.ConfigStore.SetValueAsync("legacyVersionFile.strategy", "latest_available", ct)).IsSuccess);

        await File.WriteAllTextAsync(harness.UserConfigFilePath, "path: [\n", new UTF8Encoding(false), ct);
        var corruptYaml = await harness.ConfigStore.LoadAsync(ct);
        Assert.True(corruptYaml.TryGetFailure(out var corruptYamlFailure));
        Assert.Equal(WinRackErrorCode.ConfigCorrupted, corruptYamlFailure.Code);

        // Insert missing `proxy:` block and normalize `proxy: {}` without comments lost.
        await File.WriteAllTextAsync(harness.UserConfigFilePath, "path:\n  mode: baseline\n", new UTF8Encoding(false), ct);
        Assert.True((await harness.ConfigStore.SyncProxyAsync(false, null, ct)).IsSuccess);
        await File.WriteAllTextAsync(harness.UserConfigFilePath, "proxy: {}\n", new UTF8Encoding(false), ct);
        Assert.True((await harness.ConfigStore.SyncProxyAsync(true, "http://127.0.0.1:8888", ct)).IsSuccess);

        // Many leading blank lines before keys must not time out regex / throw from LoadAsync.
        var manyBlankYaml = new string('\n', 6000) + "path:\n  mode: legacy\n";
        await File.WriteAllTextAsync(harness.UserConfigFilePath, manyBlankYaml, new UTF8Encoding(false), ct);
        var blankLinesLoad = await harness.ConfigStore.LoadAsync(ct);
        Assert.True(blankLinesLoad.TryGetSuccess(out var blankLoaded));
        Assert.Equal(VfoxPathMode.Legacy, blankLoaded.PathMode);

        // Updating proxy.url when neither config defines proxy.enable preserves default disabled state (false), and preserves deeper indented comments.
        await File.WriteAllTextAsync(
            harness.UserConfigFilePath,
            "path:\n  mode: baseline\n",
            new UTF8Encoding(false),
            ct);
        var savedShared = File.Exists(harness.SharedConfigFilePath) ? await File.ReadAllBytesAsync(harness.SharedConfigFilePath, ct) : null;
        if (savedShared is not null)
        {
            File.Delete(harness.SharedConfigFilePath);
        }

        var defaultDisabledProxy = await harness.ConfigStore.SetValueAsync("proxy.url", "http://alice:OnlySecret@127.0.0.1:7891", ct);
        Assert.True(defaultDisabledProxy.TryGetSuccess(out var defaultDisabledMutation));
        Assert.True(defaultDisabledMutation.Committed);
        Assert.True(defaultDisabledMutation.SnapshotFinalized);
        Assert.NotNull(defaultDisabledMutation.Document);
        Assert.False(defaultDisabledMutation.Document.ProxyEnable);

        if (savedShared is not null)
        {
            await File.WriteAllBytesAsync(harness.SharedConfigFilePath, savedShared, ct);
        }

        // Preserve standalone deeper-indented comment outside block scalars AND process huge blank runs in linear O(N) time inside folded scalar.
        var commentPreserveYaml =
            "proxy:\n" +
            "  enable: false # Keep this explanation\n" +
            "    # Keep standalone indented comment\n" +
            "  url: >-\n" +
            new string('\n', 50000) +
            "    http://old-folded.example:8080/a\n";
        await File.WriteAllTextAsync(harness.UserConfigFilePath, commentPreserveYaml, new UTF8Encoding(false), ct);
        var fastBlankRes = await harness.ConfigStore.SetValueAsync("proxy.url", "http://alice:FastPass@127.0.0.1:7892", ct);
        Assert.True(fastBlankRes.IsSuccess);
        var fastYamlAfter = await File.ReadAllTextAsync(harness.UserConfigFilePath, ct);
        Assert.Contains("# Keep this explanation", fastYamlAfter, StringComparison.Ordinal);
        Assert.Contains("# Keep standalone indented comment", fastYamlAfter, StringComparison.Ordinal);
        Assert.DoesNotContain("old-folded", fastYamlAfter, StringComparison.Ordinal);

        // Restore rich YAML and test non-sensitive `vfox config` with finalized under-lock snapshot.
        await File.WriteAllBytesAsync(harness.UserConfigFilePath, bomBytes, ct);
        var setModeRes = await harness.ConfigStore.SetValueAsync("path.mode", "baseline", ct);
        Assert.True(setModeRes.IsSuccess);

        // Credential-bearing proxy via SetValueAsync bypasses vfox CLI, strips folded scalar continuation, preserves enable & quoted section!
        const string secretProxy = "http://alice:S3cr3tPass@127.0.0.1:7890";
        var syncRes = await harness.ConfigStore.SetValueAsync("proxy.url", secretProxy, ct);
        Assert.True(syncRes.TryGetSuccess(out var syncMutation));
        Assert.True(syncMutation.Committed);
        Assert.True(syncMutation.SnapshotFinalized);
        var syncedDoc = syncMutation.Document!;
        Assert.NotNull(syncedDoc);
        Assert.True(syncedDoc.ProxyEnable);
        Assert.Equal(secretProxy, syncedDoc.ProxyUrl);
        Assert.NotNull(syncedDoc.RedactedProxyUrl);
        Assert.DoesNotContain("S3cr3tPass", syncedDoc.RedactedProxyUrl, StringComparison.Ordinal);

        var rawYamlAfter = await File.ReadAllTextAsync(harness.UserConfigFilePath, ct);
        Assert.Contains("# Top config comment", rawYamlAfter, StringComparison.Ordinal);
        Assert.Contains("# Keep proxy note", rawYamlAfter, StringComparison.Ordinal);
        Assert.DoesNotContain("old-path", rawYamlAfter, StringComparison.Ordinal);
        Assert.DoesNotContain("stale-folded", rawYamlAfter, StringComparison.Ordinal);
        Assert.Equal(1, CountOccurrences(rawYamlAfter, "\"proxy\":"));
        Assert.DoesNotContain("\nproxy:", rawYamlAfter, StringComparison.Ordinal);

        var allCliArgs = await File.ReadAllTextAsync(harness.ArgsLogPath, ct);
        Assert.DoesNotContain("S3cr3tPass", allCliArgs, StringComparison.Ordinal);
        Assert.DoesNotContain("proxy.url", allCliArgs, StringComparison.Ordinal);

        // Verify FileChangeJournal snapshots exist, finalize PostChangeHash, redact summaries, and acquire LockDomain.Vfox on RollbackAsync.
        var snapshots = await harness.ChangeJournal.ListSnapshotsAsync(ct);
        Assert.True(snapshots.TryGetSuccess(out var snapList));
        Assert.NotEmpty(snapList);
        Assert.All(snapList, s =>
        {
            Assert.Equal(ChangeTrigger.VfoxConfig, s.Trigger);
            Assert.False(string.IsNullOrEmpty(s.Entries[0].PostChangeHash));
            Assert.DoesNotContain("S3cr3tPass", s.SourceSummary, StringComparison.Ordinal);
        });

        var latestSnap = snapList[0];
        var vfoxHold = await harness.LockManager.AcquireAsync(LockDomain.Vfox, "test.hold", TimeSpan.FromSeconds(5), ct);
        Assert.True(vfoxHold.TryGetSuccess(out var vfoxLease));
        await using (vfoxLease)
        {
            var rollbackJournal = new FileChangeJournal(
                harness.PathProvider,
                lockManager: new FileCrossProcessLockManager(harness.PathProvider, ProcessRole.Cli));

            Task<WinRackResult> rollbackTask;
            using (ExecutionContext.SuppressFlow())
            {
                rollbackTask = Task.Run(
                    async () => await rollbackJournal.RollbackAsync(latestSnap.SnapshotId, cancellationToken: ct),
                    ct);
            }

            var busyRollback = await rollbackTask;
            Assert.True(busyRollback.TryGetFailure(out var rollbackFailure));
            Assert.Equal(WinRackErrorCode.LockBusy, rollbackFailure.Code);
        }

        // Now rollback succeeds cleanly once LockDomain.Vfox is released.
        var rollbackOk = await harness.ChangeJournal.RollbackAsync(latestSnap.SnapshotId, cancellationToken: ct);
        Assert.True(rollbackOk.IsSuccess);

        var auditEntries = await harness.AuditLogWriter.ReadMergedAsync(cancellationToken: ct);
        Assert.True(auditEntries.TryGetSuccess(out var logs));
        Assert.DoesNotContain(logs, static e => (e.Target ?? string.Empty).Contains("S3cr3tPass", StringComparison.Ordinal));
    }

    [Fact]
    public async Task VfoxTomlGeneratorPreservesInlineTablesQuotedKeysCommentsAndSerializesConcurrentExports()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var ct = TestContext.Current.CancellationToken;
        var projectDir = Path.Combine(sandbox.RootDirectory, "my-app");
        Directory.CreateDirectory(projectDir);

        var harness = CreateHarness(sandbox);
        WriteFixture(harness.FixturesDir, "list.txt",
            "All installed sdk versions\n" +
            "├─┬nodejs\n" +
            "│ ├──20.11.0\n" +
            "│ └──22.12.0\n" +
            "├─┬java\n" +
            "│ └──21.0.2+13\n" +
            "└─┬python\n" +
            "  └──3.12.2\n");
        WriteFixture(harness.FixturesDir, "alias.txt",
            "nodejs@lts -> nodejs@20.11.0\n");
        WriteFixture(harness.FixturesDir, "linkdetect.txt",
            "  java@21.0.2   C:\\ExternalJava   (detected)\n");
        WriteDispatchVfoxCmd(harness.VfoxExePath, harness.FixturesDir, harness.ArgsLogPath);

        var vfoxService = new VfoxService(harness.PathResolver, harness.CommandRunner, harness.SettingsStore);
        var generator = new VfoxTomlGenerator(vfoxService, AtomicFileWriter.Default, harness.LockManager);

        var tomlPath = Path.Combine(projectDir, ".vfox.toml");
        const string initialToml =
            "# Header comment\n" +
            "[env]\n" +
            "NODE_ENV = \"development\" # env comment\n\n" +
            "[tools]\n" +
            "\"nodejs \" = \"18.0.0\"\n" +
            "\"nodejs\" = \"18.0.0\" # inline keep\n" +
            "java = { version = \"17.0.9\", vendor = \"openjdk\" }\n" +
            "# final comment without trailing newline";
        await File.WriteAllTextAsync(tomlPath, initialToml, new UTF8Encoding(false), ct);

        // IncrementalMerge: preserves `"nodejs "` untouched while updating exact `"nodejs"`, updates java inline table version preserving vendor, appends python safely on new line after EOF comment!
        var mergeResult = await generator.GenerateAsync(
            projectDir,
            [
                new VfoxTomlSelection("nodejs", "lts"),
                new VfoxTomlSelection("java", "21.0.2+13"),
                new VfoxTomlSelection("python", "3.12.2"),
            ],
            VfoxTomlWriteMode.IncrementalMerge,
            ct);

        Assert.True(mergeResult.TryGetSuccess(out var merged));
        Assert.Equal("20.11.0", merged.ResolvedTools["nodejs"]);
        Assert.Equal("21.0.2+13", merged.ResolvedTools["java"]);
        Assert.Equal("3.12.2", merged.ResolvedTools["python"]);
        Assert.DoesNotContain("\"lts\"", merged.Content, StringComparison.Ordinal);
        Assert.Contains("NODE_ENV = \"development\" # env comment", merged.Content, StringComparison.Ordinal);
        Assert.Contains("\"nodejs \" = \"18.0.0\"", merged.Content, StringComparison.Ordinal);
        Assert.Contains("\"nodejs\" = \"20.11.0\" # inline keep", merged.Content, StringComparison.Ordinal);
        Assert.Contains("java = { version = \"21.0.2+13\", vendor = \"openjdk\" }", merged.Content, StringComparison.Ordinal);
        Assert.Contains("# final comment without trailing newline\npython = \"3.12.2\"", merged.Content, StringComparison.Ordinal);

        // Concurrent incremental exports for distinct SDKs must both persist without overwriting each other!
        await File.WriteAllTextAsync(tomlPath, "[tools]\ngo = \"1.22.0\"\n", new UTF8Encoding(false), ct);
        var t1 = Task.Run(async () => await generator.GenerateAsync(projectDir, [new VfoxTomlSelection("nodejs", "20.11.0")], VfoxTomlWriteMode.IncrementalMerge, ct), ct);
        var t2 = Task.Run(async () => await generator.GenerateAsync(projectDir, [new VfoxTomlSelection("python", "3.12.2")], VfoxTomlWriteMode.IncrementalMerge, ct), ct);
        var concurrentResults = await Task.WhenAll(t1, t2);
        Assert.All(concurrentResults, static r => Assert.True(r.IsSuccess));
        var combinedContent = await File.ReadAllTextAsync(tomlPath, ct);
        Assert.Contains("go = \"1.22.0\"", combinedContent, StringComparison.Ordinal);
        Assert.Contains("nodejs = \"20.11.0\"", combinedContent, StringComparison.Ordinal);
        Assert.Contains("python = \"3.12.2\"", combinedContent, StringComparison.Ordinal);

        // Reject undefined write mode, non-installed typos, unresolved aliases, duplicate SDKs, unsafe dirs, empty selections, malformed TOML, and deep nesting TomlException.
        Assert.True((await generator.GenerateAsync(projectDir, [new VfoxTomlSelection("nodejs", "20.11.0")], (VfoxTomlWriteMode)99, ct)).IsFailure);
        Assert.True((await generator.GenerateAsync(projectDir, [new VfoxTomlSelection("nodejs", "20.11.typo")], VfoxTomlWriteMode.IncrementalMerge, ct)).IsFailure);
        Assert.True((await generator.GenerateAsync(projectDir, [new VfoxTomlSelection("nodejs", "unknownalias")], VfoxTomlWriteMode.IncrementalMerge, ct)).IsFailure);
        Assert.True((await generator.GenerateAsync(projectDir, [], VfoxTomlWriteMode.IncrementalMerge, ct)).IsFailure);
        Assert.True((await generator.GenerateAsync(projectDir, [new VfoxTomlSelection("nodejs", "20.11.0"), new VfoxTomlSelection("nodejs", "22.12.0")], VfoxTomlWriteMode.IncrementalMerge, ct)).IsFailure);
        Assert.True((await generator.GenerateAsync(@"\\unc\bad", [new VfoxTomlSelection("nodejs", "20.11.0")], VfoxTomlWriteMode.IncrementalMerge, ct)).IsFailure);

        // Existing `.vfox.toml` without `[tools]` adds `[tools]` section cleanly after root keys and `[env]`.
        await File.WriteAllTextAsync(tomlPath, "min_version = \"1.1.0\"", new UTF8Encoding(false), ct);
        var rootMerge = await generator.GenerateAsync(projectDir, [new VfoxTomlSelection("nodejs", "20.11.0")], VfoxTomlWriteMode.IncrementalMerge, ct);
        Assert.True(rootMerge.TryGetSuccess(out var rootMergedDoc));
        Assert.Contains("[tools]\nnodejs = \"20.11.0\"", rootMergedDoc.Content, StringComparison.Ordinal);

        await File.WriteAllTextAsync(tomlPath, "[tools]\n", new UTF8Encoding(false), ct);
        Assert.True((await generator.GenerateAsync(projectDir, [new VfoxTomlSelection("python", "3.12.2")], VfoxTomlWriteMode.IncrementalMerge, ct)).IsSuccess);

        await File.WriteAllTextAsync(tomlPath, "[tools\nbad", new UTF8Encoding(false), ct);
        var badTomlRes = await generator.GenerateAsync(projectDir, [new VfoxTomlSelection("nodejs", "20.11.0")], VfoxTomlWriteMode.IncrementalMerge, ct);
        Assert.True(badTomlRes.TryGetFailure(out var badTomlFailure));
        Assert.Equal(WinRackErrorCode.ConfigCorrupted, badTomlFailure.Code);

        var deepArrays = new string('[', 80) + "1" + new string(']', 80);
        await File.WriteAllTextAsync(tomlPath, $"deep = {deepArrays}\n", new UTF8Encoding(false), ct);
        var deepRes = await generator.GenerateAsync(projectDir, [new VfoxTomlSelection("nodejs", "20.11.0")], VfoxTomlWriteMode.IncrementalMerge, ct);
        Assert.True(deepRes.TryGetFailure(out var deepFailure));
        Assert.Equal(WinRackErrorCode.ConfigCorrupted, deepFailure.Code);

        // Whitespace-only existing `.vfox.toml` and empty non-tools section without trailing newline (`[env]`).
        await File.WriteAllTextAsync(tomlPath, "   \n", new UTF8Encoding(false), ct);
        Assert.True((await generator.GenerateAsync(projectDir, [new VfoxTomlSelection("nodejs", "20.11.0")], VfoxTomlWriteMode.IncrementalMerge, ct)).IsSuccess);

        await File.WriteAllTextAsync(tomlPath, "[env]", new UTF8Encoding(false), ct);
        var afterEmptyTable = await generator.GenerateAsync(projectDir, [new VfoxTomlSelection("nodejs", "20.11.0")], VfoxTomlWriteMode.IncrementalMerge, ct);
        Assert.True(afterEmptyTable.TryGetSuccess(out var afterEmptyDoc));
        Assert.Contains("[tools]\nnodejs = \"20.11.0\"", afterEmptyDoc.Content, StringComparison.Ordinal);

        // Oversized existing `.vfox.toml` (> 1 MiB) and generated `.vfox.toml` crossing 1 MiB cap both fail cleanly.
        await File.WriteAllTextAsync(tomlPath, new string('#', (1024 * 1024) + 16), new UTF8Encoding(false), ct);
        Assert.True((await generator.GenerateAsync(projectDir, [new VfoxTomlSelection("nodejs", "20.11.0")], VfoxTomlWriteMode.IncrementalMerge, ct)).IsFailure);

        await File.WriteAllTextAsync(tomlPath, "#" + new string('a', (1024 * 1024) - 8) + "\n", new UTF8Encoding(false), ct);
        Assert.True((await generator.GenerateAsync(projectDir, [new VfoxTomlSelection("nodejs", "20.11.0")], VfoxTomlWriteMode.IncrementalMerge, ct)).IsFailure);

        // Lock contention during `.vfox.toml` merge propagates LockBusy.
        var tomlHold = await harness.LockManager.AcquireAsync(LockDomain.Vfox, "hold.toml", TimeSpan.FromSeconds(5), ct);
        Assert.True(tomlHold.TryGetSuccess(out var tomlHoldLease));
        await using (tomlHoldLease)
        {
            var busyGenerator = new VfoxTomlGenerator(
                vfoxService,
                AtomicFileWriter.Default,
                new FileCrossProcessLockManager(harness.PathProvider, ProcessRole.Cli));
            Task<WinRackResult<VfoxTomlGenerationResult>> busyGenTask;
            using (ExecutionContext.SuppressFlow())
            {
                busyGenTask = Task.Run(
                    async () => await busyGenerator.GenerateAsync(projectDir, [new VfoxTomlSelection("nodejs", "20.11.0")], VfoxTomlWriteMode.IncrementalMerge, ct),
                    ct);
            }

            var busyGenRes = await busyGenTask;
            Assert.True(busyGenRes.TryGetFailure(out var busyGenFailure));
            Assert.Equal(WinRackErrorCode.LockBusy, busyGenFailure.Code);
        }

        // Read-only preview (`RenderPreviewAsync`) inverts aliases without writing `.vfox.toml` or acquiring LockDomain.Vfox.
        var previewDir = Path.Combine(sandbox.RootDirectory, "preview-only");
        Directory.CreateDirectory(previewDir);
        var previewTomlPath = Path.Combine(previewDir, ".vfox.toml");
        var previewHold = await harness.LockManager.AcquireAsync(LockDomain.Vfox, "hold.preview", TimeSpan.FromSeconds(5), ct);
        Assert.True(previewHold.TryGetSuccess(out var previewHoldLease));
        await using (previewHoldLease)
        {
            var previewRes = await generator.RenderPreviewAsync(
                [
                    new VfoxTomlSelection("nodejs", "lts"),
                    new VfoxTomlSelection("python", "3.12.2"),
                ],
                ct);
            Assert.True(previewRes.TryGetSuccess(out var previewDoc));
            Assert.Equal(string.Empty, previewDoc.TargetFilePath);
            Assert.False(previewDoc.FileExistedBefore);
            Assert.Equal("20.11.0", previewDoc.ResolvedTools["nodejs"]);
            Assert.Equal("3.12.2", previewDoc.ResolvedTools["python"]);
            Assert.Contains("[tools]\nnodejs = \"20.11.0\"\npython = \"3.12.2\"", previewDoc.Content, StringComparison.Ordinal);
            Assert.False(File.Exists(previewTomlPath));

            Assert.True((await generator.RenderPreviewAsync([], ct)).IsFailure);
            Assert.True((await generator.RenderPreviewAsync([new VfoxTomlSelection("nodejs", "missingalias")], ct)).IsFailure);
        }

        // Fresh creation when `.vfox.toml` is absent.
        File.Delete(tomlPath);
        var freshRes = await generator.GenerateAsync(projectDir, [new VfoxTomlSelection("nodejs", "20.11.0")], VfoxTomlWriteMode.IncrementalMerge, ct);
        Assert.True(freshRes.TryGetSuccess(out var freshDoc));
        Assert.False(freshDoc.FileExistedBefore);

        // Full overwrite discards existing unrelated `[env]` section and verifies disk output directly.
        await File.WriteAllTextAsync(tomlPath, "[env]\nREMOVE_ME = \"yes\"\n[tools]\npython = \"3.12.2\"\n", new UTF8Encoding(false), ct);
        var overwriteRes = await generator.GenerateAsync(projectDir, [new VfoxTomlSelection("nodejs", "lts")], VfoxTomlWriteMode.FullOverwrite, ct);
        Assert.True(overwriteRes.TryGetSuccess(out var overwritten));
        Assert.True(overwritten.FileExistedBefore);
        var onDiskAfterOverwrite = await File.ReadAllTextAsync(tomlPath, ct);
        Assert.DoesNotContain("[env]", onDiskAfterOverwrite, StringComparison.Ordinal);
        Assert.DoesNotContain("REMOVE_ME", onDiskAfterOverwrite, StringComparison.Ordinal);
        Assert.DoesNotContain("python", onDiskAfterOverwrite, StringComparison.Ordinal);
        Assert.Contains("nodejs = \"20.11.0\"", onDiskAfterOverwrite, StringComparison.Ordinal);

        // Settings-aware generator preview leaves corrupt settings.json untouched with zero backup files,
        // and CreateNewOnly succeeds when absent and fails under LockDomain.Vfox when .vfox.toml already exists.
        var settingsAwareGenerator = new VfoxTomlGenerator(
            vfoxService,
            AtomicFileWriter.Default,
            harness.LockManager,
            harness.SettingsStore);
        const string corruptSettingsJson = "{bad-settings-json";
        await File.WriteAllTextAsync(harness.PathProvider.SettingsFilePath, corruptSettingsJson, new UTF8Encoding(false), ct);
        var corruptPreviewRes = await settingsAwareGenerator.RenderPreviewAsync(
            [new VfoxTomlSelection("nodejs", "lts")],
            ct);
        Assert.True(corruptPreviewRes.TryGetSuccess(out var corruptPreviewDoc));
        Assert.Equal("20.11.0", corruptPreviewDoc.ResolvedTools["nodejs"]);
        Assert.Equal(corruptSettingsJson, await File.ReadAllTextAsync(harness.PathProvider.SettingsFilePath, ct));
        Assert.Empty(Directory.EnumerateFiles(harness.PathProvider.DataRoot, "*.corrupt-*.bak"));

        await File.WriteAllTextAsync(harness.PathProvider.SettingsFilePath, "{}", new UTF8Encoding(false), ct);
        File.Delete(tomlPath);
        var createNewSuccess = await settingsAwareGenerator.GenerateAsync(
            projectDir,
            [new VfoxTomlSelection("nodejs", "lts")],
            VfoxTomlWriteMode.CreateNewOnly,
            ct);
        Assert.True(createNewSuccess.TryGetSuccess(out var createNewDoc));
        Assert.False(createNewDoc.FileExistedBefore);

        var createNewConflict = await settingsAwareGenerator.GenerateAsync(
            projectDir,
            [new VfoxTomlSelection("python", "3.12.2")],
            VfoxTomlWriteMode.CreateNewOnly,
            ct);
        Assert.True(createNewConflict.TryGetFailure(out var createNewConflictFailure));
        Assert.Equal(WinRackErrorCode.ValidationFailed, createNewConflictFailure.Code);

        var aliasesWithSettings = await vfoxService.ListAliasesWithSettingsAsync(WinRackSettings.CreateDefault(), "nodejs", ct);
        Assert.True(aliasesWithSettings.TryGetSuccess(out var loadedAliases));
        Assert.Contains(loadedAliases, static a => a.AliasName == "lts" && a.ResolvedVersion == "20.11.0");

        var detectedWithSettings = await vfoxService.DetectExternalSdksWithSettingsAsync(WinRackSettings.CreateDefault(), "java", ct);
        Assert.True(detectedWithSettings.TryGetSuccess(out var detectedCandidates));
        var detectedCandidate = Assert.Single(detectedCandidates);
        Assert.Equal(@"C:\ExternalJava", detectedCandidate.DirectoryPath);
    }

    [Fact]
    public void ShellHookSnippetProviderLocalizesNotesAndDiWiresVfox()
    {
        var snippets = new ShellHookSnippetProvider();
        var enAll = snippets.GetSnippets(new CultureInfo("en-US"));
        var zhCnCmd = snippets.GetSnippet(ShellHookKind.Cmd, new CultureInfo("zh-CN"));
        var zhTwPwsh = snippets.GetSnippet(ShellHookKind.PowerShell, new CultureInfo("zh-TW"));

        Assert.Equal(5, enAll.Count);
        Assert.True(enAll[0].SupportsNativeHook);
        Assert.Contains("vfox activate pwsh", enAll[0].SnippetCommand, StringComparison.Ordinal);
        Assert.Contains("vfox activate bash", snippets.GetSnippet(ShellHookKind.GitBash, new CultureInfo("en-US")).SnippetCommand, StringComparison.Ordinal);
        var nuSnippet = snippets.GetSnippet(ShellHookKind.Nushell, new CultureInfo("zh-CN"));
        Assert.True(nuSnippet.SupportsNativeHook);
        Assert.Contains("vfox activate nu", nuSnippet.SnippetCommand, StringComparison.Ordinal);
        Assert.Contains("config.nu", nuSnippet.Notes, StringComparison.Ordinal);
        var clinkSnippet = snippets.GetSnippet(ShellHookKind.CmdClink, new CultureInfo("zh-TW"));
        Assert.True(clinkSnippet.SupportsNativeHook);
        Assert.Contains("vfox activate clink", clinkSnippet.SnippetCommand, StringComparison.Ordinal);
        Assert.Contains("clink_vfox.lua", clinkSnippet.Notes, StringComparison.Ordinal);
        Assert.False(zhCnCmd.SupportsNativeHook);
        Assert.Null(zhCnCmd.SnippetCommand);
        Assert.Contains("全局模式", zhCnCmd.Notes, StringComparison.Ordinal);
        Assert.Contains("加入 $PROFILE", zhTwPwsh.Notes, StringComparison.Ordinal);

        using var sandbox = new IsolatedWinRackSandbox();
        var services = new ServiceCollection();
        services.AddSingleton<IWinRackPathProvider>(sandbox.CreatePathProvider());
        services.AddWinRackCoreFoundation(ProcessRole.Gui);
        services.AddWinRackCoreVfox();

        using var provider = services.BuildServiceProvider();
        Assert.NotNull(provider.GetRequiredService<IVfoxPathResolver>());
        Assert.NotNull(provider.GetRequiredService<VfoxCommandRunner>());
        Assert.NotNull(provider.GetRequiredService<IVfoxService>());
        Assert.NotNull(provider.GetRequiredService<VfoxConfigStore>());
        Assert.NotNull(provider.GetRequiredService<IVfoxTomlGenerator>());
        Assert.NotNull(provider.GetRequiredService<ShellHookSnippetProvider>());
    }

    private static TestHarness CreateHarness(IsolatedWinRackSandbox sandbox)
    {
        var pathProvider = sandbox.CreatePathProvider();
        pathProvider.EnsureDirectoriesExist();

        var userVfoxHome = Path.Combine(sandbox.UserProfileDirectory, ".vfox");
        var vfoxHome = Path.Combine(sandbox.RootDirectory, "vfox-home");
        var vfoxBinDir = Path.Combine(sandbox.RootDirectory, "vfox-bin");
        var fixturesDir = Path.Combine(vfoxBinDir, "fixtures");
        Directory.CreateDirectory(userVfoxHome);
        Directory.CreateDirectory(vfoxHome);
        Directory.CreateDirectory(fixturesDir);

        var envVars = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["VFOX_HOME"] = vfoxHome,
            ["PATH"] = vfoxBinDir,
        };

        var processRunner = new CliWrapProcessRunner(new Win32FreshEnvironmentProvider());
        var lockManager = new FileCrossProcessLockManager(pathProvider, ProcessRole.Gui);
        var auditWriter = new JsonlAuditLogWriter(pathProvider, ProcessRole.Gui, sandbox.TimeProvider);
        var changeJournal = new FileChangeJournal(pathProvider, lockManager: lockManager);
        var settingsStore = new WinRackSettingsStore(pathProvider, lockManager, changeJournal: changeJournal);
        var pathResolver = new VfoxPathResolver(
            processRunner,
            environmentVariableReader: name => envVars.TryGetValue(name, out var val) ? val : null,
            userProfileDirectory: sandbox.UserProfileDirectory,
            programDataDirectory: sandbox.RootDirectory,
            executableFileName: "vfox.cmd",
            useFreshEnvironment: false);
        var commandRunner = new VfoxCommandRunner(
            pathResolver,
            processRunner,
            lockManager,
            settingsStore,
            auditWriter,
            sandbox.TimeProvider,
            useFreshEnvironment: false);
        var configStore = new VfoxConfigStore(
            pathResolver,
            commandRunner,
            lockManager,
            AtomicFileWriter.Default,
            settingsStore,
            changeJournal,
            auditWriter,
            sandbox.TimeProvider);

        return new TestHarness(
            pathProvider,
            pathResolver,
            commandRunner,
            configStore,
            lockManager,
            settingsStore,
            changeJournal,
            auditWriter,
            Path.Combine(vfoxBinDir, "vfox.cmd"),
            fixturesDir,
            Path.Combine(vfoxBinDir, "args.log"),
            vfoxHome,
            userVfoxHome,
            Path.Combine(userVfoxHome, "config.yaml"),
            Path.Combine(vfoxHome, "config.yaml"));
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }

    private static void WriteVfoxCmd(
        string scriptPath,
        string versionOutput,
        string? errorText = null,
        int exitCodeOnCommands = 0)
    {
        var sb = new StringBuilder();
        sb.AppendLine("@echo off");
        sb.AppendLine("if \"%~1\"==\"--version\" (");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  echo {versionOutput}");
        sb.AppendLine("  exit /b 0");
        sb.AppendLine(")");
        if (!string.IsNullOrEmpty(errorText))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"echo {errorText} 1>&2");
        }

        sb.AppendLine(CultureInfo.InvariantCulture, $"exit /b {exitCodeOnCommands}");
        File.WriteAllText(scriptPath, sb.ToString().Replace("\r\n", "\n", StringComparison.Ordinal), new UTF8Encoding(false));
    }

    private static void WriteDispatchVfoxCmd(
        string scriptPath,
        string fixturesDir,
        string argsLogPath,
        int linkDetectExitCode = 0,
        int doctorExitCode = 0)
    {
        var content = $$"""
            @echo off
            if "%~1"=="--version" (
              echo vfox version 1.1.0
              exit /b 0
            )
            echo %* >> "{{argsLogPath}}"
            if "%~1"=="stdin-probe" (
              find /c /v ""
              exit /b 0
            )
            if "%~1"=="list" (
              if exist "{{fixturesDir}}\list.txt" type "{{fixturesDir}}\list.txt"
              exit /b 0
            )
            if "%~1"=="current" (
              if exist "{{fixturesDir}}\current.txt" type "{{fixturesDir}}\current.txt"
              exit /b 0
            )
            if "%~1"=="available" (
              if exist "{{fixturesDir}}\available.txt" type "{{fixturesDir}}\available.txt"
              exit /b 0
            )
            if "%~1"=="search" (
              if exist "{{fixturesDir}}\search.txt" type "{{fixturesDir}}\search.txt"
              exit /b 0
            )
            if "%~1"=="update" if "%~2"=="--all" (
              if exist "{{fixturesDir}}\updateall.txt" type "{{fixturesDir}}\updateall.txt"
              exit /b 0
            )
            if "%~1"=="alias" if "%~2"=="list" (
              if exist "{{fixturesDir}}\alias.txt" type "{{fixturesDir}}\alias.txt"
              exit /b 0
            )
            if "%~1"=="link" if "%~2"=="--detect" (
              if exist "{{fixturesDir}}\linkdetect.txt" type "{{fixturesDir}}\linkdetect.txt"
              exit /b {{linkDetectExitCode}}
            )
            if "%~1"=="doctor" if "%~2"=="--json" (
              if exist "{{fixturesDir}}\doctor.txt" type "{{fixturesDir}}\doctor.txt"
              exit /b {{doctorExitCode}}
            )
            if "%~1"=="info" (
              if exist "{{fixturesDir}}\info.txt" type "{{fixturesDir}}\info.txt"
              exit /b 0
            )
            if "%~1"=="migrate" (
              exit /b 0
            )
            exit /b 0
            """;

        File.WriteAllText(scriptPath, content.Replace("\r\n", "\n", StringComparison.Ordinal), new UTF8Encoding(false));
    }

    private static void WriteFixture(string fixturesDir, string name, string content)
        => File.WriteAllText(
            Path.Combine(fixturesDir, name),
            content.Replace("\r\n", "\n", StringComparison.Ordinal),
            new UTF8Encoding(false));

    [Fact]
    public async Task VfoxConfigStoreHandlesMutationOutcomesSizeCapQuotedScalarsAndDirectProxyRollback()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var ct = TestContext.Current.CancellationToken;
        var harness = CreateHarness(sandbox);
        WriteDispatchVfoxCmd(harness.VfoxExePath, harness.FixturesDir, harness.ArgsLogPath);
        var utf8NoBom = new UTF8Encoding(false);

        // 1. Direct proxy write pre-binds PostChangeHash so normal non-force rollback restores cleanly and rejects external edits.
        const string originalYaml = "path:\n  mode: baseline\n";
        await File.WriteAllTextAsync(harness.UserConfigFilePath, originalYaml, utf8NoBom, ct);
        var directProxyRes = await harness.ConfigStore.SyncProxyAsync(true, "http://bob:Secret1@127.0.0.1:9000", ct);
        Assert.True(directProxyRes.TryGetSuccess(out var directMutation));
        Assert.True(directMutation.Committed);
        Assert.True(directMutation.SnapshotFinalized);
        Assert.NotNull(directMutation.Document);
        Assert.Null(directMutation.ReloadFailure);

        var snapshotsAfterDirect = await harness.ChangeJournal.ListSnapshotsAsync(ct);
        Assert.True(snapshotsAfterDirect.TryGetSuccess(out var directSnapList));
        var directSnap = directSnapList[0];
        Assert.False(string.IsNullOrEmpty(directSnap.Entries[0].PostChangeHash));
        Assert.True((await harness.ChangeJournal.RollbackAsync(directSnap.SnapshotId, forceOnConflict: false, ct)).IsSuccess);
        Assert.Equal(originalYaml, await File.ReadAllTextAsync(harness.UserConfigFilePath, ct));

        var reappliedRes = await harness.ConfigStore.SyncProxyAsync(true, "http://bob:Secret2@127.0.0.1:9001", ct);
        Assert.True(reappliedRes.IsSuccess);
        var latestSnapId = (await harness.ChangeJournal.ListSnapshotsAsync(ct)).TryGetSuccess(out var snapsAfterReapply) ? snapsAfterReapply[0].SnapshotId : string.Empty;
        await File.WriteAllTextAsync(harness.UserConfigFilePath, "path:\n  mode: legacy\n", utf8NoBom, ct);
        var conflictRollback = await harness.ChangeJournal.RollbackAsync(latestSnapId, forceOnConflict: false, ct);
        Assert.True(conflictRollback.TryGetFailure(out var conflictFailure));
        Assert.Equal(WinRackErrorCode.SnapshotConflict, conflictFailure.Code);

        // 2. Output size guard rejects output > 1 MiB before snapshot/write while allowing exact 1 MiB boundary output.
        const int maxBytes = 1024 * 1024;
        await File.WriteAllTextAsync(harness.UserConfigFilePath, "# " + new string('a', maxBytes - 12) + "\n", utf8NoBom, ct);
        var snapCountBeforeCap = (await harness.ChangeJournal.ListSnapshotsAsync(ct)).TryGetSuccess(out var beforeCapList) ? beforeCapList.Count : 0;
        var capFailRes = await harness.ConfigStore.SyncProxyAsync(true, "http://127.0.0.1:8080", ct);
        Assert.True(capFailRes.TryGetFailure(out var capFailure));
        Assert.Equal(WinRackErrorCode.ValidationFailed, capFailure.Code);
        var snapCountAfterCap = (await harness.ChangeJournal.ListSnapshotsAsync(ct)).TryGetSuccess(out var afterCapList) ? afterCapList.Count : 0;
        Assert.Equal(snapCountBeforeCap, snapCountAfterCap);

        const string boundaryProxyTail = "proxy:\n  enable: true\n  url: \"http://127.0.0.1:8080\"\n";
        var prefixPad = "# " + new string('b', maxBytes - Encoding.UTF8.GetByteCount(boundaryProxyTail) - 3) + "\n";
        var exactCapYaml = prefixPad + boundaryProxyTail;
        Assert.Equal(maxBytes, Encoding.UTF8.GetByteCount(exactCapYaml));
        await File.WriteAllTextAsync(harness.UserConfigFilePath, exactCapYaml, utf8NoBom, ct);
        var exactCapRes = await harness.ConfigStore.SyncProxyAsync(true, "http://127.0.0.1:8080", ct);
        Assert.True(exactCapRes.TryGetSuccess(out var exactCapMutation));
        Assert.True(exactCapMutation.Committed);

        // 3. Multi-line double-quoted, single-quoted, and backslash-escaped inline/closing-quote comment preservation.
        const string doubleQuotedYaml =
            "proxy:\n" +
            "  enable: true\n" +
            "  url: \"http://old.example/path\\\n" +
            "    #frag\\\n" +
            "    ment\" # keep closing dq comment\n" +
            "    # keep deeper double-quoted trailing comment\n";
        await File.WriteAllTextAsync(harness.UserConfigFilePath, doubleQuotedYaml, utf8NoBom, ct);
        var dqRes = await harness.ConfigStore.SetValueAsync("proxy.url", "http://alice:DqPass1@127.0.0.1:7001", ct);
        Assert.True(dqRes.TryGetSuccess(out var dqMutation));
        Assert.Equal("http://alice:DqPass1@127.0.0.1:7001", dqMutation.Document!.ProxyUrl);
        var dqAfter = await File.ReadAllTextAsync(harness.UserConfigFilePath, ct);
        Assert.Contains("# keep closing dq comment", dqAfter, StringComparison.Ordinal);
        Assert.Contains("# keep deeper double-quoted trailing comment", dqAfter, StringComparison.Ordinal);
        Assert.DoesNotContain("#frag", dqAfter, StringComparison.Ordinal);
        Assert.DoesNotContain("ment\"", dqAfter, StringComparison.Ordinal);

        const string singleQuotedYaml =
            "proxy:\n" +
            "  enable: false\n" +
            "  url: 'http://old.example/''single''\n" +
            "    #single-frag\n" +
            "    end' # keep closing sq comment\n" +
            "    # keep deeper single-quoted trailing comment\n" +
            "path:\n" +
            "  mode: baseline # path note\n";
        await File.WriteAllTextAsync(harness.UserConfigFilePath, singleQuotedYaml, utf8NoBom, ct);
        var sqRes = await harness.ConfigStore.SetValueAsync("proxy.url", "http://alice:SqPass1@127.0.0.1:7002", ct);
        Assert.True(sqRes.TryGetSuccess(out var sqMutation));
        Assert.Equal("http://alice:SqPass1@127.0.0.1:7002", sqMutation.Document!.ProxyUrl);
        var sqAfter = await File.ReadAllTextAsync(harness.UserConfigFilePath, ct);
        Assert.Contains("# keep closing sq comment", sqAfter, StringComparison.Ordinal);
        Assert.Contains("# keep deeper single-quoted trailing comment", sqAfter, StringComparison.Ordinal);
        Assert.DoesNotContain("#single-frag", sqAfter, StringComparison.Ordinal);
        Assert.DoesNotContain("end'", sqAfter, StringComparison.Ordinal);

        const string escapedBackslashYaml =
            "proxy:\n" +
            "  enable: true\n" +
            "  url: \"http://escaped.example\\\\\" # keep escaped inline comment\n";
        await File.WriteAllTextAsync(harness.UserConfigFilePath, escapedBackslashYaml, utf8NoBom, ct);
        var ebRes = await harness.ConfigStore.SetValueAsync("proxy.url", "http://alice:EbPass1@127.0.0.1:7003", ct);
        Assert.True(ebRes.IsSuccess);
        var ebAfter = await File.ReadAllTextAsync(harness.UserConfigFilePath, ct);
        Assert.Contains("# keep escaped inline comment", ebAfter, StringComparison.Ordinal);

        // 4. Write failure while file handle holds read lock without FileShare.Delete must not re-bind the pre-bound snapshot to current disk content.
        const string heldYaml = "path:\n  mode: baseline\n";
        await File.WriteAllTextAsync(harness.UserConfigFilePath, heldYaml, utf8NoBom, ct);
        using (new FileStream(harness.UserConfigFilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var writeBlockedRes = await harness.ConfigStore.SyncProxyAsync(true, "http://alice:Held1@127.0.0.1:7009", ct);
            Assert.True(writeBlockedRes.IsFailure);
        }

        var latestAfterBlocked = (await harness.ChangeJournal.ListSnapshotsAsync(ct)).TryGetSuccess(out var blockedSnaps) ? blockedSnaps[0] : null;
        Assert.NotNull(latestAfterBlocked);
        Assert.NotEqual(FileChangeJournal.ComputeSha256Hex(utf8NoBom.GetBytes(heldYaml)), latestAfterBlocked.Entries[0].PostChangeHash);
        await File.WriteAllTextAsync(harness.UserConfigFilePath, "path:\n  mode: external\n", utf8NoBom, ct);
        var conflictAfterBlocked = await harness.ChangeJournal.RollbackAsync(latestAfterBlocked.SnapshotId, forceOnConflict: false, ct);
        Assert.True(conflictAfterBlocked.TryGetFailure(out var conflictBlockedFailure));
        Assert.Equal(WinRackErrorCode.SnapshotConflict, conflictBlockedFailure.Code);

        // 5. Post-commit reload failure/cancellation preserves Committed = true, ReloadFailure, and PendingSnapshotId (when finalization fails or cancels).
        await File.WriteAllTextAsync(harness.UserConfigFilePath, "path:\n  mode: aggressive\n", utf8NoBom, ct);
        await File.WriteAllTextAsync(harness.SharedConfigFilePath, "path: [\n", utf8NoBom, ct);

        var committedBadReload = await harness.ConfigStore.SyncProxyAsync(true, "http://alice:ReloadFail@127.0.0.1:7004", ct);
        Assert.True(committedBadReload.TryGetSuccess(out var committedBadMutation));
        Assert.True(committedBadMutation.Committed);
        Assert.True(committedBadMutation.SnapshotFinalized);
        Assert.Null(committedBadMutation.Document);
        Assert.True(committedBadMutation.ReloadFailure.HasValue);
        Assert.Equal(WinRackErrorCode.ConfigCorrupted, committedBadMutation.ReloadFailure.Value.Code);
        Assert.Contains("127.0.0.1:7004", await File.ReadAllTextAsync(harness.UserConfigFilePath, ct), StringComparison.Ordinal);

        var throwJournal = new HookedFinalizeChangeJournal(
            harness.ChangeJournal,
            static (_, _) => throw new IOException("Simulated journal sharing violation during finalization."));
        var throwStore = new VfoxConfigStore(
            harness.PathResolver,
            harness.CommandRunner,
            harness.LockManager,
            AtomicFileWriter.Default,
            harness.SettingsStore,
            throwJournal,
            harness.AuditLogWriter,
            sandbox.TimeProvider);
        var throwSetRes = await throwStore.SetValueAsync("path.mode", "baseline", ct);
        Assert.True(throwSetRes.TryGetSuccess(out var throwMutation));
        Assert.True(throwMutation.Committed);
        Assert.False(throwMutation.SnapshotFinalized);
        Assert.False(string.IsNullOrWhiteSpace(throwMutation.PendingSnapshotId));
        Assert.Null(throwMutation.Document);
        Assert.True(throwMutation.ReloadFailure.HasValue);
        Assert.Equal(WinRackErrorCode.ConfigCorrupted, throwMutation.ReloadFailure.Value.Code);

        // Cancellation triggered after commit (during journal finalization and post-commit reload) preserves Committed = true and ReloadFailure.Code = Cancelled.
        File.Delete(harness.SharedConfigFilePath);
        using var postCommitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var cancelJournal = new HookedFinalizeChangeJournal(
            harness.ChangeJournal,
            (_, _) =>
            {
                postCommitCts.Cancel();
                throw new OperationCanceledException(postCommitCts.Token);
            });
        var cancelStore = new VfoxConfigStore(
            harness.PathResolver,
            harness.CommandRunner,
            harness.LockManager,
            AtomicFileWriter.Default,
            harness.SettingsStore,
            cancelJournal,
            harness.AuditLogWriter,
            sandbox.TimeProvider);
        var cancelAfterCommitRes = await cancelStore.SetValueAsync("path.mode", "baseline", postCommitCts.Token);
        Assert.True(cancelAfterCommitRes.TryGetSuccess(out var cancelAfterMutation));
        Assert.True(cancelAfterMutation.Committed);
        Assert.False(cancelAfterMutation.SnapshotFinalized);
        Assert.False(string.IsNullOrWhiteSpace(cancelAfterMutation.PendingSnapshotId));
        Assert.Null(cancelAfterMutation.Document);
        Assert.True(cancelAfterMutation.ReloadFailure.HasValue);
        Assert.Equal(WinRackErrorCode.Cancelled, cancelAfterMutation.ReloadFailure.Value.Code);

        // Pre-commit cancellation remains uncaught and does not report Committed.
        using var preCancelCts = new CancellationTokenSource();
        await preCancelCts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await cancelStore.SetValueAsync("path.mode", "baseline", preCancelCts.Token));

        // Pre-commit validation error still fails cleanly without reporting Committed.
        Assert.True((await throwStore.SetValueAsync("unknown.key", "val", ct)).IsFailure);
    }

    [Fact]
    public async Task VfoxServiceParsesStandaloneLeafPluginsAndConfigStoreUpdatesListsRegistryResetAndProxyEnableOnly()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var ct = TestContext.Current.CancellationToken;
        var harness = CreateHarness(sandbox);
        WriteFixture(harness.FixturesDir, "list.txt",
            "All installed sdk versions\n" +
            "├─┬nodejs\n" +
            "│ └──20.11.0\n" +
            "├──python\n" +
            "└──golang\n");
        WriteDispatchVfoxCmd(harness.VfoxExePath, harness.FixturesDir, harness.ArgsLogPath);

        var service = new VfoxService(harness.PathResolver, harness.CommandRunner, harness.SettingsStore);
        var installedRes = await service.ListInstalledSdksAsync(ct);
        Assert.True(installedRes.TryGetSuccess(out var sdks));
        Assert.Equal(3, sdks.Count);
        var pythonLeaf = Assert.Single(sdks, static s => s.SdkName == "python");
        Assert.Empty(pythonLeaf.Versions);
        var golangLeaf = Assert.Single(sdks, static s => s.SdkName == "golang");
        Assert.Empty(golangLeaf.Versions);

        const string seedYaml =
            "# Keep file comment\n" +
            "path:\n" +
            "  mode: baseline # keep mode comment\n" +
            "  preserve:\n" +
            "    - C:\\old\n" +
            "registry:\n" +
            "  # keep registry note\n" +
            "  address: https://mirror.example.com/vfox\n" +
            "diagnostics:\n" +
            "  ignore:\n" +
            "    - path.shadowed\n" +
            "proxy:\n" +
            "  enable: false\n" +
            "  url: http://bob:KeepSecret@127.0.0.1:8888\n";
        await File.WriteAllTextAsync(harness.UserConfigFilePath, seedYaml, new UTF8Encoding(false), ct);

        Assert.True((await harness.ConfigStore.SetStringListAsync("path.preserve", [@"\\unc\bad"], ct)).IsFailure);
        Assert.True((await harness.ConfigStore.SetStringListAsync("diagnostics.ignore", ["bad space"], ct)).IsFailure);

        var toolDir1 = Path.Combine(sandbox.RootDirectory, "tools-a");
        var toolDir2 = Path.Combine(sandbox.RootDirectory, "tools-b");
        var preserveSave = await harness.ConfigStore.SetStringListAsync("path.preserve", [toolDir1, toolDir2], ct);
        Assert.True(preserveSave.TryGetSuccess(out var preserveMutation));
        Assert.NotNull(preserveMutation.Document);
        Assert.Equal([toolDir1, toolDir2], preserveMutation.Document.PathPreserve);

        var ignoreSave = await harness.ConfigStore.SetStringListAsync("diagnostics.ignore", ["path.shadowed", "sdk.drift"], ct);
        Assert.True(ignoreSave.TryGetSuccess(out var ignoreMutation));
        Assert.Equal(["path.shadowed", "sdk.drift"], ignoreMutation.Document!.DiagnosticsIgnore);

        var clearPreserve = await harness.ConfigStore.SetValueAsync("path.preserve", string.Empty, ct);
        Assert.True(clearPreserve.TryGetSuccess(out var clearPreserveMutation));
        Assert.Empty(clearPreserveMutation.Document!.PathPreserve);

        var resetReg = await harness.ConfigStore.ResetRegistryAddressAsync(ct);
        Assert.True(resetReg.TryGetSuccess(out var resetRegMutation));
        Assert.Null(resetRegMutation.Document!.RegistryAddress);

        var enableProxyOnly = await harness.ConfigStore.SetProxyEnabledAsync(true, ct);
        Assert.True(enableProxyOnly.TryGetSuccess(out var proxyMutation));
        Assert.True(proxyMutation.Document!.ProxyEnable);
        Assert.Equal("http://bob:KeepSecret@127.0.0.1:8888", proxyMutation.Document.ProxyUrl);

        var reloadAfter = await harness.ConfigStore.LoadAsync(ct);
        Assert.True(reloadAfter.TryGetSuccess(out var reloadedDoc));
        Assert.Equal("baseline", reloadedDoc.PathMode.ToString().ToLowerInvariant());
        Assert.Null(reloadedDoc.RegistryAddress);
        Assert.True(reloadedDoc.ProxyEnable);

        var rawYaml = await File.ReadAllTextAsync(harness.UserConfigFilePath, ct);
        Assert.Contains("# Keep file comment", rawYaml, StringComparison.Ordinal);
        Assert.Contains("# keep mode comment", rawYaml, StringComparison.Ordinal);
        Assert.Contains("# keep registry note", rawYaml, StringComparison.Ordinal);

        var argsLog = File.Exists(harness.ArgsLogPath) ? await File.ReadAllTextAsync(harness.ArgsLogPath, ct) : string.Empty;
        Assert.DoesNotContain("path.preserve", argsLog, StringComparison.Ordinal);
        Assert.DoesNotContain("diagnostics.ignore", argsLog, StringComparison.Ordinal);

        // Flow-mapping sections preserve sibling fields on list/enable/reset edits, and interstitial sequence comments survive cleanly.
        const string flowAndCommentYaml =
            "path: {\"mode\":\"aggressive\", \"preserve\":[\"C:\\\\old\"]}\n" +
            "registry: {address: 'https://mirror.example/vfox', custom:key: value}\n" +
            "proxy: {enable: false, url: 'http://bob:FlowPass@127.0.0.1:8890'}\n" +
            "diagnostics:\n" +
            "  ignore:\n" +
            "    - sdk.drift\n" +
            "  # note between sequence items\n" +
            "    - path.shadowed\n";
        await File.WriteAllTextAsync(harness.UserConfigFilePath, flowAndCommentYaml, new UTF8Encoding(false), ct);

        var flowPathRes = await harness.ConfigStore.SetStringListAsync("path.preserve", [toolDir1], ct);
        Assert.True(flowPathRes.TryGetSuccess(out var flowPathDoc));
        Assert.Equal(VfoxPathMode.Aggressive, flowPathDoc.Document!.PathMode);
        Assert.Equal([toolDir1], flowPathDoc.Document.PathPreserve);

        var flowProxyRes = await harness.ConfigStore.SetProxyEnabledAsync(true, ct);
        Assert.True(flowProxyRes.TryGetSuccess(out var flowProxyDoc));
        Assert.True(flowProxyDoc.Document!.ProxyEnable);
        Assert.Equal("http://bob:FlowPass@127.0.0.1:8890", flowProxyDoc.Document.ProxyUrl);

        var flowResetRes = await harness.ConfigStore.ResetRegistryAddressAsync(ct);
        Assert.True(flowResetRes.TryGetSuccess(out var flowResetDoc));
        Assert.Null(flowResetDoc.Document!.RegistryAddress);

        var clearInterstitialRes = await harness.ConfigStore.SetStringListAsync("diagnostics.ignore", [], ct);
        Assert.True(clearInterstitialRes.TryGetSuccess(out var clearInterstitialDoc));
        var afterClearYaml = await File.ReadAllTextAsync(harness.UserConfigFilePath, ct);
        Assert.True(clearInterstitialDoc.Document is not null, $"{clearInterstitialDoc.ReloadFailure?.Code}: {clearInterstitialDoc.ReloadFailure?.Detail}\nYAML:\n{afterClearYaml}");
        Assert.Empty(clearInterstitialDoc.Document.DiagnosticsIgnore);
        Assert.Contains("# note between sequence items", afterClearYaml, StringComparison.Ordinal);
        Assert.Contains("custom:key: value", afterClearYaml, StringComparison.Ordinal);
        Assert.DoesNotContain("path.shadowed", afterClearYaml, StringComparison.Ordinal);
    }

    [Fact]
    public void VfoxCommandRunnerClassifiesNetworkErrorsSanitizesLuaTracebackAndPreservesDeveloperModePrecedence()
    {
        const string mavenTlsError =
            "plugin [Available] method error: plugin [Available] method error: C:\\Users\\Test\\.vfox\\plugin\\maven\\lib\\util.lua:84: " +
            "parsing release info failed for https://archive.apache.org/dist/maven/maven-1/: " +
            "Get \"https://archive.apache.org/dist/maven/maven-1/\": net/http: TLS handshake timeout\n" +
            "stack traceback:\n" +
            "\t[G]: in function 'error'\n" +
            "\tC:\\Users\\Test\\.vfox\\plugin\\maven\\lib\\util.lua:84: in function 'parseVersion'\n" +
            "\t[G]: ?";

        var tlsFailure = VfoxCommandRunner.MapNonZeroExitFailure(1, string.Empty, mavenTlsError);
        Assert.Equal(WinRackErrorCode.NetworkError, tlsFailure.Code);
        Assert.NotNull(tlsFailure.Detail);
        Assert.StartsWith("plugin [Available] method error: C:\\Users\\Test", tlsFailure.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("method error: plugin [Available]", tlsFailure.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("stack traceback:", tlsFailure.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("TLS handshake timeout", tlsFailure.Detail, StringComparison.Ordinal);

        var eofFailure = VfoxCommandRunner.MapNonZeroExitFailure(
            1,
            string.Empty,
            "failed to download java@8.0.342+7 via http://bob:SecretPass@127.0.0.1:7890, err:unexpected EOF");
        Assert.Equal(WinRackErrorCode.NetworkError, eofFailure.Code);
        Assert.DoesNotContain("SecretPass", eofFailure.Detail ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("***:***", eofFailure.Detail ?? string.Empty, StringComparison.Ordinal);

        Assert.Equal(
            WinRackErrorCode.NetworkError,
            VfoxCommandRunner.MapNonZeroExitFailure(1, string.Empty, "dial tcp 1.2.3.4:443: i/o timeout").Code);
        Assert.Equal(
            WinRackErrorCode.NetworkError,
            VfoxCommandRunner.MapNonZeroExitFailure(1, string.Empty, "proxyconnect tcp: connection refused").Code);

        // DeveloperModeDisabled takes precedence over NetworkError if both signals appear.
        var devModeFailure = VfoxCommandRunner.MapNonZeroExitFailure(
            1,
            string.Empty,
            "A required privilege is not held by the client (0x80070522) after net/http: fetch");
        Assert.Equal(WinRackErrorCode.DeveloperModeDisabled, devModeFailure.Code);

        // Non-network plugin error remains GeneralError while still removing Lua stack traceback.
        var generalFailure = VfoxCommandRunner.MapNonZeroExitFailure(
            1,
            string.Empty,
            "plugin [PreInstall] method error: invalid checksum\r\nstack traceback:\r\n\t[G]: in function 'error'");
        Assert.Equal(WinRackErrorCode.GeneralError, generalFailure.Code);
        Assert.Equal("plugin [PreInstall] method error: invalid checksum", generalFailure.Detail);

        // Empty output yields deterministic exit-code message.
        var emptyFailure = VfoxCommandRunner.MapNonZeroExitFailure(2, string.Empty, "   ");
        Assert.Equal(WinRackErrorCode.GeneralError, emptyFailure.Code);
        Assert.Equal("vfox exited with code 2.", emptyFailure.Detail);
    }

    [Fact]
    public async Task VfoxV111ConfigKeysInstallFlagsMigrateAndVersionHomePathWorkEndToEnd()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var ct = TestContext.Current.CancellationToken;
        var harness = CreateHarness(sandbox);
        WriteDispatchVfoxCmd(harness.VfoxExePath, harness.FixturesDir, harness.ArgsLogPath);

        // Shared and user config.yaml merge for the 4 new vfox v1.1.1 keys.
        await File.WriteAllTextAsync(
            harness.SharedConfigFilePath,
            """
            cache:
              availableHookDuration: 12h
            gitignore:
              enable: true
            diagnostics:
              onUse: true
            github:
              baseUrl: https://mirror.shared.example
            """,
            new UTF8Encoding(false),
            ct);

        await File.WriteAllTextAsync(
            harness.UserConfigFilePath,
            """
            # User comment must survive
            cache:
              availableHookDuration: 24h
            github:
              baseUrl: https://mirror.user.example
            """,
            new UTF8Encoding(false),
            ct);

        var loadedRes = await harness.ConfigStore.LoadAsync(ct);
        Assert.True(loadedRes.TryGetSuccess(out var loadedDoc));
        Assert.Equal("24h", loadedDoc.CacheAvailableHookDuration);
        Assert.True(loadedDoc.GitignoreEnable);
        Assert.True(loadedDoc.DiagnosticsOnUse);
        Assert.Equal("https://mirror.user.example", loadedDoc.GithubBaseUrl);

        // Validate and set all 4 new keys via SetValueAsync, plus clearing github.baseUrl via empty string.
        Assert.True((await harness.ConfigStore.SetValueAsync("cache.availableHookDuration", "24h", ct)).IsSuccess);
        Assert.True((await harness.ConfigStore.SetValueAsync("cache.availableHookDuration", "-1", ct)).IsSuccess);
        Assert.True((await harness.ConfigStore.SetValueAsync("cache.availableHookDuration", "bad-duration", ct)).IsFailure);

        Assert.True((await harness.ConfigStore.SetValueAsync("gitignore.enable", "true", ct)).IsSuccess);
        Assert.True((await harness.ConfigStore.SetValueAsync("gitignore.enable", "not-bool", ct)).IsFailure);

        Assert.True((await harness.ConfigStore.SetValueAsync("diagnostics.onUse", "false", ct)).IsSuccess);

        Assert.True((await harness.ConfigStore.SetValueAsync("github.baseUrl", "https://ghproxy.example.com/", ct)).IsSuccess);
        Assert.True((await harness.ConfigStore.SetValueAsync("github.baseUrl", "http://insecure.example.com", ct)).IsFailure);
        Assert.True((await harness.ConfigStore.SetValueAsync("github.baseUrl", "https://user:pass@mirror.example.com", ct)).IsFailure);
        Assert.True((await harness.ConfigStore.SetValueAsync("github.baseUrl", "https://mirror.example.com?token=1", ct)).IsFailure);

        var clearGithubRes = await harness.ConfigStore.SetValueAsync("github.baseUrl", string.Empty, ct);
        Assert.True(clearGithubRes.IsSuccess);
        var userYamlAfterClear = await File.ReadAllTextAsync(harness.UserConfigFilePath, ct);
        Assert.Contains("# User comment must survive", userYamlAfterClear, StringComparison.Ordinal);
        Assert.DoesNotContain("mirror.user.example", userYamlAfterClear, StringComparison.Ordinal);

        // VfoxService: InstallVersionAsync with --use and --as, MigrateStorageAsync with journal snapshot, and GetVersionHomePathAsync.
        var broadcastCount = 0;
        var service = new VfoxService(
            harness.PathResolver,
            harness.CommandRunner,
            harness.SettingsStore,
            broadcastEnvironmentChange: () =>
            {
                broadcastCount++;
                return true;
            },
            changeJournal: harness.ChangeJournal);

        var installUseAlias = await service.InstallVersionAsync("nodejs", "22.12.0", reinstall: false, useAfterInstall: true, aliasName: "lts", cancellationToken: ct);
        Assert.True(installUseAlias.TryGetSuccess(out var installCmd));
        Assert.True(installCmd.EnvironmentBroadcastSucceeded);
        Assert.Equal(1, broadcastCount);

        Assert.True((await service.InstallVersionAsync("nodejs", "22.12.0", reinstall: true, useAfterInstall: false, aliasName: "lts", cancellationToken: ct)).IsFailure);
        Assert.True((await service.InstallVersionAsync("nodejs", "22.12.0", reinstall: false, useAfterInstall: false, aliasName: "-bad", cancellationToken: ct)).IsFailure);

        var targetSdkDir = Path.Combine(sandbox.RootDirectory, "migrated-sdks");
        var migrateRes = await service.MigrateStorageAsync(targetSdkDir, cancellationToken: ct);
        Assert.True(migrateRes.TryGetSuccess(out var migrateCmd));
        Assert.True(migrateCmd.SnapshotFinalized);
        Assert.True((await service.MigrateStorageAsync(@"\\unc\share\sdks", cancellationToken: ct)).IsFailure);

        var expectedHome = Path.Combine(sandbox.RootDirectory, "vfox-sdks", "java", "v-21.0.5-tem");
        WriteFixture(harness.FixturesDir, "info.txt", $$"""{"Home":"{{expectedHome.Replace("\\", "\\\\", StringComparison.Ordinal)}}"}""");
        var homeRes = await service.GetVersionHomePathAsync("java", "21.0.5-tem", ct);
        Assert.True(homeRes.TryGetSuccess(out var resolvedHome));
        Assert.Equal(expectedHome, resolvedHome);

        // Plain text fallback & rejection of UNC / malformed info output.
        WriteFixture(harness.FixturesDir, "info.txt", $"Name: java\nHome: {expectedHome}\n");
        var textHomeRes = await service.GetVersionHomePathAsync("java", "21.0.5-tem", ct);
        Assert.True(textHomeRes.TryGetSuccess(out var textHome));
        Assert.Equal(expectedHome, textHome);

        WriteFixture(harness.FixturesDir, "info.txt", """{"Home":"\\\\unc\\server\\jdk"}""");
        Assert.True((await service.GetVersionHomePathAsync("java", "21.0.5-tem", ct)).IsFailure);
        Assert.True((await service.GetVersionHomePathAsync("-bad", "21.0.5", ct)).IsFailure);

        var loggedArgs = await File.ReadAllTextAsync(harness.ArgsLogPath, ct);
        Assert.Contains("install --yes --use --as lts nodejs@22.12.0", loggedArgs, StringComparison.Ordinal);
        Assert.Contains($"migrate {targetSdkDir}", loggedArgs, StringComparison.Ordinal);
        Assert.Contains("info --json java@21.0.5-tem", loggedArgs, StringComparison.Ordinal);
        Assert.Contains("config cache.availableHookDuration 24h", loggedArgs, StringComparison.Ordinal);
        Assert.Contains("config gitignore.enable true", loggedArgs, StringComparison.Ordinal);
        Assert.Contains("config diagnostics.onUse false", loggedArgs, StringComparison.Ordinal);
        Assert.Contains("config github.baseUrl https://ghproxy.example.com", loggedArgs, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VfoxServiceParsesNestedNotesCommaVersionsNamedCopiesAndReconcilesGlobalUseTimeout()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var ct = TestContext.Current.CancellationToken;
        var harness = CreateHarness(sandbox);
        var envLogPath = Path.Combine(Path.GetDirectoryName(harness.VfoxExePath)!, "use-env.log");

        // Write a dispatch script that logs __VFOX_SHELL on `use` calls.
        var script = $$"""
            @echo off
            if "%~1"=="--version" (
              echo vfox version 1.1.1
              exit /b 0
            )
            echo %* >> "{{harness.ArgsLogPath}}"
            if "%~1"=="use" (
              echo SHELL=%__VFOX_SHELL% >> "{{envLogPath}}"
              exit /b 0
            )
            if "%~1"=="list" (
              if exist "{{harness.FixturesDir}}\list.txt" type "{{harness.FixturesDir}}\list.txt"
              exit /b 0
            )
            if "%~1"=="current" (
              if exist "{{harness.FixturesDir}}\current.txt" type "{{harness.FixturesDir}}\current.txt"
              exit /b 0
            )
            if "%~1"=="search" (
              if exist "{{harness.FixturesDir}}\search.txt" type "{{harness.FixturesDir}}\search.txt"
              exit /b 0
            )
            exit /b 0
            """;
        await File.WriteAllTextAsync(harness.VfoxExePath, script.Replace("\r\n", "\n", StringComparison.Ordinal), new UTF8Encoding(false), ct);

        var broadcastCount = 0;
        var service = new VfoxService(
            harness.PathResolver,
            harness.CommandRunner,
            harness.SettingsStore,
            broadcastEnvironmentChange: () =>
            {
                broadcastCount++;
                return true;
            });

        // 1. Nested parenthesized notes, affirmative vs negated LTS, and comma-separated fallback versions.
        WriteFixture(
            harness.FixturesDir,
            "search.txt",
            """
            - 20.11.0 (LTS (Iron)) [npm 10.2.4] (installed)
            - 21.6.0 (non-LTS)
            - 19.9.0 (not LTS)
            20.10.0,18.20.4 (LTS)
            """);
        var searchRes = await service.SearchVersionsAsync("nodejs", ct);
        Assert.True(searchRes.TryGetSuccess(out var versions));
        var iron = Assert.Single(versions, static v => v.Version == "20.11.0");
        Assert.Equal("LTS (Iron)", iron.Note);
        Assert.True(iron.IsLts);
        Assert.True(iron.IsInstalled);
        Assert.Equal(["npm 10.2.4"], iron.Additions);

        var nonLts = Assert.Single(versions, static v => v.Version == "21.6.0");
        Assert.Equal("non-LTS", nonLts.Note);
        Assert.False(nonLts.IsLts);
        Assert.True(nonLts.MatchesQuery("non-LTS"));

        var notLts = Assert.Single(versions, static v => v.Version == "19.9.0");
        Assert.False(notLts.IsLts);

        Assert.Contains(versions, static v => v.Version == "20.10.0");
        Assert.Contains(versions, static v => v.Version == "18.20.4");
        Assert.DoesNotContain(versions, static v => v.Version.Contains(',', StringComparison.Ordinal));

        // 2. Named copy inventory entry `3.12-db (3.12.7)` keeps `3.12-db` as Version and preserves full RawLabel.
        WriteFixture(
            harness.FixturesDir,
            "list.txt",
            """
            python:
              ├─ 3.12-db (3.12.7) <- current
              └─ 3.11-ext (linked -> C:\ExtPython)
            """);
        var listRes = await service.ListInstalledSdksAsync(ct);
        Assert.True(listRes.TryGetSuccess(out var installed));
        var py = Assert.Single(installed, static s => s.SdkName == "python");
        var namedCopy = Assert.Single(py.Versions, static v => v.Version == "3.12-db");
        Assert.True(namedCopy.IsCurrentGlobal);
        Assert.Contains("3.12-db (3.12.7)", namedCopy.RawLabel, StringComparison.Ordinal);
        var linked = Assert.Single(py.Versions, static v => v.Version == "3.11-ext");
        Assert.True(linked.IsLinkedExternal);

        // 3. UseGlobalVersionAsync injects __VFOX_SHELL=pwsh and runs environment broadcast.
        var useRes = await service.UseGlobalVersionAsync("python", "3.12-db", cancellationToken: ct);
        Assert.True(useRes.TryGetSuccess(out var useCmd));
        Assert.True(useCmd.EnvironmentBroadcastSucceeded);
        Assert.Equal(1, broadcastCount);
        Assert.Contains("SHELL=pwsh", await File.ReadAllTextAsync(envLogPath, ct), StringComparison.Ordinal);

        // 4. Timeout reconciliation: if an external/legacy vfox times out after committing the global selection,
        //    UseGlobalVersionAsync verifies disk state, runs environment broadcast, and reports success.
        var timeoutBroadcasts = 0;
        var timeoutProcessRunner = new StubVfoxTimeoutProcessRunner(
            listOutput: "python:\n  └─ 3.12-db (3.12.7) <- current\n",
            currentOutput: "python@3.12-db\n");
        var timeoutCmdRunner = new VfoxCommandRunner(
            harness.PathResolver,
            timeoutProcessRunner,
            harness.LockManager,
            harness.SettingsStore,
            harness.AuditLogWriter,
            sandbox.TimeProvider,
            useFreshEnvironment: false);
        var timeoutService = new VfoxService(
            harness.PathResolver,
            timeoutCmdRunner,
            harness.SettingsStore,
            broadcastEnvironmentChange: () =>
            {
                timeoutBroadcasts++;
                return true;
            });

        var reconciledRes = await timeoutService.UseGlobalVersionAsync("python", "3.12-db", cancellationToken: ct);
        Assert.True(reconciledRes.TryGetSuccess(out var reconciledCmd));
        Assert.True(reconciledCmd.EnvironmentBroadcastSucceeded);
        Assert.Equal(1, timeoutBroadcasts);

        // Uncommitted version timeout still propagates ProcessTimeout without broadcasting.
        var uncommittedRes = await timeoutService.UseGlobalVersionAsync("python", "3.10.0", cancellationToken: ct);
        Assert.True(uncommittedRes.TryGetFailure(out var timeoutFail));
        Assert.Equal(WinRackErrorCode.ProcessTimeout, timeoutFail.Code);
        Assert.Equal(1, timeoutBroadcasts);

        // 5. Public VfoxConfigStore validators cover scalar & list validation without touching disk.
        Assert.True(VfoxConfigStore.ValidateConfigValue("cache.availableHookDuration", "30m").TryGetSuccess(out var validDuration));
        Assert.Equal("30m", validDuration);
        Assert.True(VfoxConfigStore.ValidateConfigValue("cache.availableHookDuration", "invalid").IsFailure);
        Assert.True(VfoxConfigStore.ValidateConfigValue("registry.address", "https://mirror.example.com/index.json").IsSuccess);
        Assert.True(VfoxConfigStore.ValidateConfigValue("registry.address", "-bad").IsFailure);
        Assert.True(VfoxConfigStore.ValidateConfigValue("github.baseUrl", string.Empty).IsSuccess);
        Assert.True(VfoxConfigStore.ValidateConfigValue("proxy.url", "default").IsFailure);
        Assert.True(VfoxConfigStore.ValidateConfigValue("unknown.key", "x").IsFailure);
        Assert.True(VfoxConfigStore.ValidateStringList("path.preserve", [@"C:\Tools"]).IsSuccess);
        Assert.True(VfoxConfigStore.ValidateStringList("path.preserve", [@"\\unc\share"]).IsFailure);
        Assert.True(VfoxConfigStore.ValidateStringList("diagnostics.ignore", ["sdk.drift"]).IsSuccess);
        Assert.True(VfoxConfigStore.ValidateStringList("diagnostics.ignore", ["bad token"]).IsFailure);
        Assert.True(VfoxConfigStore.ValidateStringList("path.mode", ["baseline"]).IsFailure);
    }

    [Fact]
    public async Task VfoxConfigStoreSupportsPluginHttpTimeoutsAndDoctorIgnoreFilters()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var ct = TestContext.Current.CancellationToken;
        var harness = CreateHarness(sandbox);
        var utf8NoBom = new UTF8Encoding(false);

        WriteFixture(harness.FixturesDir, "doctor.txt", """{"ok":true,"findings":[]}""");
        WriteDispatchVfoxCmd(harness.VfoxExePath, harness.FixturesDir, harness.ArgsLogPath);

        // Validate plugin.http.timeout and plugin.http.downloadTimeout duration rules.
        Assert.True(VfoxConfigStore.ValidateConfigValue("plugin.http.timeout", string.Empty).IsSuccess);
        Assert.True(VfoxConfigStore.ValidateConfigValue("plugin.http.timeout", "0").IsSuccess);
        Assert.True(VfoxConfigStore.ValidateConfigValue("plugin.http.timeout", "0s").IsSuccess);
        Assert.True(VfoxConfigStore.ValidateConfigValue("plugin.http.timeout", "30s").IsSuccess);
        Assert.True(VfoxConfigStore.ValidateConfigValue("plugin.http.timeout", "500ms").IsSuccess);
        Assert.True(VfoxConfigStore.ValidateConfigValue("plugin.http.downloadTimeout", "5m0s").IsSuccess);
        Assert.True(VfoxConfigStore.ValidateConfigValue("plugin.http.downloadTimeout", "1h30m").IsSuccess);
        Assert.True(VfoxConfigStore.ValidateConfigValue("plugin.http.downloadTimeout", string.Empty).IsSuccess);

        Assert.True(VfoxConfigStore.ValidateConfigValue("plugin.http.timeout", "-1").IsFailure);
        Assert.True(VfoxConfigStore.ValidateConfigValue("plugin.http.timeout", "-5s").IsFailure);
        Assert.True(VfoxConfigStore.ValidateConfigValue("plugin.http.timeout", "30").IsFailure);
        Assert.True(VfoxConfigStore.ValidateConfigValue("plugin.http.downloadTimeout", "invalid").IsFailure);
        Assert.True(VfoxConfigStore.ValidateConfigValue("plugin.http.downloadTimeout", "--flag").IsFailure);

        // Shared + user config.yaml merge preserves shared defaults and lets user overrides win.
        await File.WriteAllTextAsync(
            harness.SharedConfigFilePath,
            "plugin:\n  http:\n    timeout: 15s\n    downloadTimeout: 3m\n",
            utf8NoBom,
            ct);
        await File.WriteAllTextAsync(
            harness.UserConfigFilePath,
            "plugin:\n  http:\n    timeout: 45s\n",
            utf8NoBom,
            ct);

        var mergedRes = await harness.ConfigStore.LoadAsync(ct);
        Assert.True(mergedRes.TryGetSuccess(out var mergedDoc));
        Assert.Equal("45s", mergedDoc.PluginHttpTimeout);
        Assert.Equal("3m", mergedDoc.PluginHttpDownloadTimeout);

        // SetValueAsync delegates non-empty values to `vfox config` and empty values to `vfox config --unset`.
        var setTimeoutRes = await harness.ConfigStore.SetValueAsync("plugin.http.timeout", "30s", ct);
        Assert.True(setTimeoutRes.IsSuccess);
        var setDownloadRes = await harness.ConfigStore.SetValueAsync("plugin.http.downloadTimeout", "5m", ct);
        Assert.True(setDownloadRes.IsSuccess);
        var unsetTimeoutRes = await harness.ConfigStore.SetValueAsync("plugin.http.timeout", string.Empty, ct);
        Assert.True(unsetTimeoutRes.IsSuccess);
        var unsetDownloadRes = await harness.ConfigStore.SetValueAsync("plugin.http.downloadTimeout", "   ", ct);
        Assert.True(unsetDownloadRes.IsSuccess);

        // RunDoctorAsync with repeatable --ignore filters passes each validated selector and rejects bad tokens.
        var service = new VfoxService(harness.PathResolver, harness.CommandRunner, harness.SettingsStore);
        var doctorIgnoredRes = await service.RunDoctorAsync(
            ["sdk.drift:nodejs@20.11.0", "  ", "path.shadowed"],
            ct);
        Assert.True(doctorIgnoredRes.TryGetSuccess(out var doctorReport));
        Assert.True(doctorReport.Healthy);

        var invalidIgnoreWhitespace = await service.RunDoctorAsync(["bad selector"], ct);
        Assert.True(invalidIgnoreWhitespace.TryGetFailure(out var badWsFailure));
        Assert.Equal(WinRackErrorCode.ValidationFailed, badWsFailure.Code);

        var invalidIgnoreFlag = await service.RunDoctorAsync(["--inject"], ct);
        Assert.True(invalidIgnoreFlag.TryGetFailure(out var badFlagFailure));
        Assert.Equal(WinRackErrorCode.ValidationFailed, badFlagFailure.Code);

        var argsLog = await File.ReadAllTextAsync(harness.ArgsLogPath, ct);
        Assert.Contains("config plugin.http.timeout 30s", argsLog, StringComparison.Ordinal);
        Assert.Contains("config plugin.http.downloadTimeout 5m", argsLog, StringComparison.Ordinal);
        Assert.Contains("config --unset plugin.http.timeout", argsLog, StringComparison.Ordinal);
        Assert.Contains("config --unset plugin.http.downloadTimeout", argsLog, StringComparison.Ordinal);
        Assert.Contains("doctor --json --ignore sdk.drift:nodejs@20.11.0 --ignore path.shadowed", argsLog, StringComparison.Ordinal);
    }

    private sealed class StubVfoxTimeoutProcessRunner(string listOutput, string currentOutput) : IProcessRunner
    {
        public ValueTask<WinRackResult<ProcessExecutionResult>> RunAsync(
            ProcessExecutionRequest request,
            CancellationToken cancellationToken = default)
        {
            var verb = request.Arguments.Count > 0 ? request.Arguments[0] : string.Empty;
            if (verb.Equals("use", StringComparison.OrdinalIgnoreCase))
            {
                return ValueTask.FromResult(WinRackResult.Fail<ProcessExecutionResult>(
                    WinRackErrorCode.ProcessTimeout,
                    "Simulated hookless subshell timeout."));
            }

            if (verb.Equals("list", StringComparison.OrdinalIgnoreCase))
            {
                return ValueTask.FromResult(WinRackResult.Ok(new ProcessExecutionResult(0, listOutput, string.Empty, TimeSpan.Zero)));
            }

            if (verb.Equals("current", StringComparison.OrdinalIgnoreCase))
            {
                return ValueTask.FromResult(WinRackResult.Ok(new ProcessExecutionResult(0, currentOutput, string.Empty, TimeSpan.Zero)));
            }

            return ValueTask.FromResult(WinRackResult.Ok(new ProcessExecutionResult(0, "vfox version 1.1.1", string.Empty, TimeSpan.Zero)));
        }
    }

    private sealed class HookedFinalizeChangeJournal(
        IChangeJournal inner,
        Func<string, CancellationToken, ValueTask<WinRackResult<ChangeSnapshot>>> onFinalize) : IChangeJournal
    {
        public ValueTask<WinRackResult<ChangeSnapshot>> RecordSnapshotAsync(
            ChangeTrigger trigger,
            string sourceSummary,
            IReadOnlyList<ChangeSnapshotEntry> entries,
            string? snapshotId = null,
            CancellationToken cancellationToken = default)
            => inner.RecordSnapshotAsync(trigger, sourceSummary, entries, snapshotId, cancellationToken);

        public ValueTask<WinRackResult<ChangeSnapshot>> FinalizePostChangeStateAsync(
            string snapshotId,
            CancellationToken cancellationToken = default)
            => onFinalize(snapshotId, cancellationToken);

        public ValueTask<WinRackResult<IReadOnlyList<ChangeSnapshot>>> ListSnapshotsAsync(CancellationToken cancellationToken = default)
            => inner.ListSnapshotsAsync(cancellationToken);

        public ValueTask<WinRackResult<ChangeSnapshot>> GetSnapshotAsync(string snapshotId, CancellationToken cancellationToken = default)
            => inner.GetSnapshotAsync(snapshotId, cancellationToken);

        public ValueTask<WinRackResult<IReadOnlyList<RollbackConflict>>> CheckRollbackConflictsAsync(string snapshotId, CancellationToken cancellationToken = default)
            => inner.CheckRollbackConflictsAsync(snapshotId, cancellationToken);

        public ValueTask<WinRackResult> RollbackAsync(string snapshotId, bool forceOnConflict = false, CancellationToken cancellationToken = default)
            => inner.RollbackAsync(snapshotId, forceOnConflict, cancellationToken);
    }

    private sealed class StaticFreshEnvProvider(IReadOnlyDictionary<string, string> env) : IFreshEnvironmentProvider
    {
        public IReadOnlyDictionary<string, string> GetFreshEnvironment() => env;

        public IReadOnlyDictionary<string, string?> BuildChildEnvironmentOverrides()
            => env.ToDictionary(static kv => kv.Key, static kv => (string?)kv.Value, StringComparer.OrdinalIgnoreCase);
    }

    private sealed record TestHarness(
        IWinRackPathProvider PathProvider,
        IVfoxPathResolver PathResolver,
        VfoxCommandRunner CommandRunner,
        VfoxConfigStore ConfigStore,
        FileCrossProcessLockManager LockManager,
        WinRackSettingsStore SettingsStore,
        FileChangeJournal ChangeJournal,
        JsonlAuditLogWriter AuditLogWriter,
        string VfoxExePath,
        string FixturesDir,
        string ArgsLogPath,
        string VfoxHome,
        string UserVfoxHome,
        string UserConfigFilePath,
        string SharedConfigFilePath);
}
