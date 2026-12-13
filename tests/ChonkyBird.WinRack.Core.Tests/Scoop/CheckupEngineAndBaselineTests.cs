using System.Collections.Concurrent;
using System.Security;
using System.Text;
using System.Text.Json;
using ChonkyBird.WinRack.Core.DependencyInjection;
using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Elevation;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Scoop.Checkup;
using ChonkyBird.WinRack.Core.Scoop.Checkup.Rules;
using ChonkyBird.WinRack.Core.Scoop.Config;
using ChonkyBird.WinRack.Core.Scoop.Execution;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Core.Scoop.Paths;
using ChonkyBird.WinRack.Core.Scoop.Scanner;
using ChonkyBird.WinRack.Core.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ChonkyBird.WinRack.Core.Tests.Scoop;

public sealed class CheckupEngineAndBaselineTests
{
    [Fact]
    public void ScoopCommandBuilderValidatesArgumentsAndResolvesHosts()
    {
        using var sandbox = new IsolatedWinRackSandbox();

        Assert.True(ScoopCommandBuilder.IsValidPackageSpec("main/ripgrep"));
        Assert.True(ScoopCommandBuilder.IsValidPackageSpec("vscode-insiders"));
        Assert.True(ScoopCommandBuilder.IsValidPackageSpec("*", allowWildcard: true));
        Assert.False(ScoopCommandBuilder.IsValidPackageSpec("*", allowWildcard: false));
        Assert.False(ScoopCommandBuilder.IsValidPackageSpec("--global"));
        Assert.False(ScoopCommandBuilder.IsValidPackageSpec("a/b/c"));
        Assert.False(ScoopCommandBuilder.IsValidPackageSpec("bad spec"));

        Assert.True(ScoopCommandBuilder.BuildInstallArgs("main/7zip", global: true, skipHashCheck: true, architecture: "64bit").TryGetSuccess(out var installArgs));
        Assert.Equal(["install", "main/7zip", "--global", "--skip-hash-check", "--arch", "64bit"], installArgs);

        Assert.True(ScoopCommandBuilder.BuildInstallArgs("git", architecture: "x99").TryGetFailure(out var archFail));
        Assert.Equal(WinRackErrorCode.ValidationFailed, archFail.Code);

        Assert.True(ScoopCommandBuilder.BuildUninstallArgs("git", global: true, purge: true).TryGetSuccess(out var uninstallArgs));
        Assert.Equal(["uninstall", "git", "--global", "--purge"], uninstallArgs);
        Assert.True(ScoopCommandBuilder.BuildUninstallArgs("main/git").IsFailure);

        Assert.True(ScoopCommandBuilder.BuildUpdateArgs(updateAll: true, global: true).TryGetSuccess(out var updateAllArgs));
        Assert.Equal(["update", "*", "--global"], updateAllArgs);
        Assert.True(ScoopCommandBuilder.BuildUpdateArgs("bad;cmd").IsFailure);

        Assert.True(ScoopCommandBuilder.BuildHoldArgs("node", hold: true, global: true).TryGetSuccess(out var holdArgs));
        Assert.Equal(["hold", "node", "--global"], holdArgs);
        Assert.True(ScoopCommandBuilder.BuildHoldArgs("node", hold: false).TryGetSuccess(out var unholdArgs));
        Assert.Equal(["unhold", "node"], unholdArgs);

        Assert.True(ScoopCommandBuilder.BuildResetArgs("ripgrep").TryGetSuccess(out var resetArgs));
        Assert.Equal(["reset", "ripgrep"], resetArgs);
        Assert.True(ScoopCommandBuilder.BuildResetArgs("bad;cmd").IsFailure);
        Assert.True(ScoopCommandBuilder.BuildResetArgs("--all").IsFailure);
        Assert.True(ScoopCommandBuilder.BuildResetArgs(string.Empty).IsFailure);

        Assert.True(ScoopCommandBuilder.BuildCleanupArgs(clearCache: true, global: true).TryGetSuccess(out var cleanupArgs));
        Assert.Equal(["cleanup", "*", "--global", "--cache"], cleanupArgs);

        Assert.True(ScoopCommandBuilder.BuildBucketAddArgs("extras", "https://github.com/ScoopInstaller/Extras").TryGetSuccess(out var bucketAddArgs));
        Assert.Equal(["bucket", "add", "extras", "https://github.com/ScoopInstaller/Extras"], bucketAddArgs);
        Assert.True(ScoopCommandBuilder.BuildBucketAddArgs("bad", "ftp://example.org/repo").IsFailure);
        Assert.True(ScoopCommandBuilder.BuildBucketAddArgs("bad", "https://example.org/repo --inject").IsFailure);
        Assert.True(ScoopCommandBuilder.BuildBucketAddArgs("extras", "https://user:pass@github.com/ScoopInstaller/Extras").IsFailure);
        Assert.True(ScoopCommandBuilder.BuildBucketAddArgs("extras", "https://github.com/ScoopInstaller/Extras?token=abc").IsFailure);
        Assert.True(ScoopCommandBuilder.BuildBucketAddArgs("extras", "https://github.com/ScoopInstaller/Extras#frag").IsFailure);

        Assert.True(ScoopCommandBuilder.BuildBucketRemoveArgs("extras").TryGetSuccess(out var bucketRmArgs));
        Assert.Equal(["bucket", "rm", "extras"], bucketRmArgs);
        Assert.Equal(["checkup"], ScoopCommandBuilder.BuildCheckupArgs());

        var scoopRoot = Path.Combine(sandbox.RootDirectory, "scoop-user");
        var binDir = Path.Combine(scoopRoot, "apps", "scoop", "current", "bin");
        Directory.CreateDirectory(binDir);
        var binScript = Path.Combine(binDir, "scoop.ps1");
        File.WriteAllText(binScript, "exit 0\n");

        var roots = new ScoopRootResolution(scoopRoot, ScoopRootSource.CustomSetting, true, null, false);
        Assert.Equal(binScript, ScoopCommandBuilder.ResolveScoopScriptPath(roots));

        File.Delete(binScript);
        var shimsDir = Path.Combine(scoopRoot, "shims");
        Directory.CreateDirectory(shimsDir);
        var shimScript = Path.Combine(shimsDir, "scoop.ps1");
        File.WriteAllText(shimScript, "exit 0\n");
        Assert.Equal(shimScript, ScoopCommandBuilder.ResolveScoopScriptPath(roots));

        Assert.True(ScoopCommandBuilder.BuildPowerShellFileArguments(shimScript, ["checkup"]).TryGetSuccess(out var psArgs));
        Assert.Equal(["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", shimScript, "checkup"], psArgs);
        Assert.True(ScoopCommandBuilder.BuildPowerShellFileArguments(@"\\unc\share\scoop.ps1", ["checkup"]).IsFailure);
        Assert.True(ScoopCommandBuilder.BuildPowerShellFileArguments(shimScript, ["bad\narg"]).IsFailure);

        var psExe = ScoopCommandBuilder.ResolvePowerShellExecutable(_ => null);
        Assert.NotNull(psExe);
        Assert.True(File.Exists(psExe));
    }

    [Fact]
    public void NotesExtractorExpandsSingleStringAndArrayNotesInSinglePass()
    {
        using var doc = JsonDocument.Parse("""
            {
              "notes": [
                "Installed $app ($architecture) v$version into $dir",
                "Config saved at $persist_dir\\config.ini"
              ]
            }
            """);

        // Intentional $version inside CurrentDirectory proves single-pass expansion does not double-substitute.
        var ctx = new ScoopNotesContext(
            "demo",
            @"C:\scoop\apps\demo\$version\current",
            @"C:\scoop\persist\demo",
            "1.4.2",
            "64bit");

        var lines = NotesExtractor.Extract(doc.RootElement, ctx);
        Assert.Equal(2, lines.Count);
        Assert.Equal(@"Installed demo (64bit) v1.4.2 into C:\scoop\apps\demo\$version\current", lines[0]);
        Assert.Equal(@"Config saved at C:\scoop\persist\demo\config.ini", lines[1]);

        using var singleDoc = JsonDocument.Parse("""{"notes":"Run $app from $dir"}""");
        var singleLines = NotesExtractor.Extract(singleDoc.RootElement, ctx);
        var single = Assert.Single(singleLines);
        Assert.Equal(@"Run demo from C:\scoop\apps\demo\$version\current", single);
    }

    [Fact]
    public async Task ScoopPowerShellAdapterExecutesRealProcessEnforcesLocksWatcherAndSelfUpdateGuard()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider(allowCustomHome: true);
        paths.EnsureDirectoriesExist();

        var scoopUser = Path.Combine(sandbox.RootDirectory, "scoop-user");
        var scoopBin = Path.Combine(scoopUser, "apps", "scoop", "current", "bin");
        Directory.CreateDirectory(scoopBin);
        var argsCaptureFile = Path.Combine(sandbox.RootDirectory, "captured-args.txt");
        var scoopScript = Path.Combine(scoopBin, "scoop.ps1");

        // Real PowerShell script verifying arguments, closed stdin, and SCOOP env propagation.
        await File.WriteAllTextAsync(
            scoopScript,
            """
            param([Parameter(ValueFromRemainingArguments=$true)][string[]]$Rest)
            $line = ($Rest -join ' ') + "|SCOOP=" + $env:SCOOP
            [System.IO.File]::WriteAllText($env:WINRACK_TEST_CAPTURE, $line)
            if ($Rest[0] -eq 'install' -and $Rest[1] -eq 'main/ripgrep') {
                [System.IO.File]::WriteAllText((Join-Path $env:SCOOP 'suppressed-write.tmp'), 'ok')
            }
            if ($Rest[0] -eq 'checkup') {
                Write-Output "WARN Windows Defender may slow down Scoop"
            }
            if ($Rest[0] -eq 'install' -and $Rest[1] -eq 'failpkg') {
                [Console]::Error.WriteLine("ERROR proxy https://alice:s3cr3t@proxy.local failed")
                exit 2
            }
            if ($Rest[0] -eq 'uninstall' -and $Rest[1] -eq 'stdoutfail') {
                Write-Output "stdout failure output"
                exit 3
            }
            exit 0
            """,
            TestContext.Current.CancellationToken);

        var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["SCOOP"] = scoopUser,
        };
        var pathResolver = new ScoopPathResolver(k => env.TryGetValue(k, out var v) ? v : null, sandbox.UserProfileDirectory, sandbox.RootDirectory);
        var lockManager = new FileCrossProcessLockManager(paths, ProcessRole.Gui, sandbox.TimeProvider);
        var freshEnvProvider = new Win32FreshEnvironmentProvider();
        var processRunner = new CliWrapProcessRunner(freshEnvProvider, sandbox.TimeProvider);
        var auditWriter = new JsonlAuditLogWriter(paths, ProcessRole.Gui, sandbox.TimeProvider);
        using var watcher = new ScoopFileWatcher(TimeSpan.FromMilliseconds(40), sandbox.TimeProvider);
        var externalEvents = new ConcurrentQueue<string>();
        watcher.ExternalChangeDetected += (_, args) => externalEvents.Enqueue(args.ChangedPath);

        // Flush NTFS deferred creation metadata on apps\scoop\current before activating watcher.
        Assert.True(File.Exists(scoopScript));
        Assert.True(pathResolver.Resolve().IsSuccess);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        watcher.Start(scoopUser);

        var adapter = new ScoopPowerShellAdapter(
            pathResolver,
            processRunner,
            lockManager,
            watcher,
            auditWriter,
            sandbox.TimeProvider);

        var options = new ScoopCommandExecutionOptions
        {
            AdditionalEnvironmentVariables = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["WINRACK_TEST_CAPTURE"] = argsCaptureFile,
            },
        };

        var installResult = await adapter.InstallAsync("main/ripgrep", options: options, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(installResult.IsSuccess);
        Assert.True(File.Exists(Path.Combine(scoopUser, "suppressed-write.tmp")));
        await Task.Delay(100, TestContext.Current.CancellationToken);
        if (!externalEvents.IsEmpty)
        {
            Assert.Fail("Unexpected watcher events: " + string.Join(" | ", externalEvents));
        }

        var captured = await File.ReadAllTextAsync(argsCaptureFile, TestContext.Current.CancellationToken);
        Assert.Equal($"install main/ripgrep|SCOOP={scoopUser}", captured.Trim());

        var uninstallRes = await adapter.UninstallAsync("ripgrep", global: true, purge: true, options: options, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(uninstallRes.IsSuccess);
        Assert.Equal($"uninstall ripgrep --global --purge|SCOOP={scoopUser}", (await File.ReadAllTextAsync(argsCaptureFile, TestContext.Current.CancellationToken)).Trim());

        var updatePkgRes = await adapter.UpdateAsync("main/ripgrep", options: options, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(updatePkgRes.IsSuccess);
        Assert.Equal($"update main/ripgrep|SCOOP={scoopUser}", (await File.ReadAllTextAsync(argsCaptureFile, TestContext.Current.CancellationToken)).Trim());

        var holdRes = await adapter.SetHoldAsync("ripgrep", hold: true, options: options, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(holdRes.IsSuccess);
        var unholdRes = await adapter.SetHoldAsync("ripgrep", hold: false, global: true, options: options, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(unholdRes.IsSuccess);

        var addBucketRes = await adapter.AddBucketAsync("extras", "https://github.com/ScoopInstaller/Extras", options: options, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(addBucketRes.IsSuccess);
        var rejectedSignedBucketRes = await adapter.AddBucketAsync("extras", "https://github.com/ScoopInstaller/Extras?sig=signedtoken999", options: options, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(rejectedSignedBucketRes.TryGetFailure(out var signedBucketFail));
        Assert.Equal(WinRackErrorCode.ValidationFailed, signedBucketFail.Code);
        var rmBucketRes = await adapter.RemoveBucketAsync("extras", options: options, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(rmBucketRes.IsSuccess);

        // Mutating verbs must still enforce write locking/auditing even when IsWriteOperation=false.
        var forcedWriteInstall = await adapter.ExecuteAsync(
            ["install", "main/ripgrep"],
            options with { IsWriteOperation = false },
            TestContext.Current.CancellationToken);
        Assert.True(forcedWriteInstall.IsSuccess);

        var invalidInstall = await adapter.InstallAsync("bad package!", cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(invalidInstall.TryGetFailure(out var invalidInstallFail));
        Assert.Equal(WinRackErrorCode.ValidationFailed, invalidInstallFail.Code);

        Assert.True((await adapter.ExecuteAsync([], cancellationToken: TestContext.Current.CancellationToken)).IsFailure);
        Assert.True((await adapter.ExecuteAsync(["checkup", "bad\narg"], cancellationToken: TestContext.Current.CancellationToken)).IsFailure);
        Assert.True((await adapter.ExecuteAsync(
            ["checkup"],
            new ScoopCommandExecutionOptions { Settings = new WinRackSettings { CustomScoopRoot = @"\\unc\invalid" } },
            TestContext.Current.CancellationToken)).IsFailure);

        var failResult = await adapter.InstallAsync("failpkg", options: options, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(failResult.TryGetFailure(out var installFail));
        Assert.Equal(WinRackErrorCode.GeneralError, installFail.Code);
        Assert.DoesNotContain("s3cr3t", installFail.Detail ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        var stdoutFailResult = await adapter.UninstallAsync("stdoutfail", options: options, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(stdoutFailResult.TryGetFailure(out var stdoutFail));
        Assert.Equal(WinRackErrorCode.GeneralError, stdoutFail.Code);

        var checkupRes = await adapter.RunCheckupAsync(
            options with { Timeout = TimeSpan.FromSeconds(10) },
            TestContext.Current.CancellationToken);
        Assert.True(checkupRes.TryGetSuccess(out var checkupExec));
        Assert.Contains("Windows Defender", checkupExec.StandardOutput, StringComparison.OrdinalIgnoreCase);

        // Missing scoop.ps1 returns ValidationFailed cleanly.
        var noScriptRoot = Path.Combine(sandbox.RootDirectory, "scoop-noscript");
        Directory.CreateDirectory(noScriptRoot);
        var noScriptRes = await adapter.RunCheckupAsync(
            new ScoopCommandExecutionOptions { Settings = new WinRackSettings { CustomScoopRoot = noScriptRoot } },
            TestContext.Current.CancellationToken);
        Assert.True(noScriptRes.TryGetFailure(out var noScriptFail));
        Assert.Equal(WinRackErrorCode.ValidationFailed, noScriptFail.Code);

        // Verify self-update guard blocks winrack / * when running inside Scoop's WinRack directory (including updateAll).
        var selfExe = Path.Combine(scoopUser, "apps", "winrack", "current", "WinRack.App.exe");
        var selfGuardedAdapter = new ScoopPowerShellAdapter(
            pathResolver,
            processRunner,
            lockManager,
            currentExecutablePath: selfExe);
        var selfUpdateBlocked = await selfGuardedAdapter.UpdateAsync("main/winrack", cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(selfUpdateBlocked.TryGetFailure(out var selfFail));
        Assert.Equal(WinRackErrorCode.SelfUpdateRequiresExternalShell, selfFail.Code);

        var updateAllBlocked = await selfGuardedAdapter.UpdateAsync(updateAll: true, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(updateAllBlocked.TryGetFailure(out var allFail));
        Assert.Equal(WinRackErrorCode.SelfUpdateRequiresExternalShell, allFail.Code);

        var dashAllBlocked = await selfGuardedAdapter.ExecuteAsync(["update", "--all"], cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(dashAllBlocked.TryGetFailure(out var dashAllFail));
        Assert.Equal(WinRackErrorCode.SelfUpdateRequiresExternalShell, dashAllFail.Code);

        var dashABlocked = await selfGuardedAdapter.ExecuteAsync(["update", "-a"], cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(dashABlocked.TryGetFailure(out var dashAFail));
        Assert.Equal(WinRackErrorCode.SelfUpdateRequiresExternalShell, dashAFail.Code);

        // Verify caller cannot spoof SCOOP or XDG_CONFIG_HOME env overrides, and mutating caller args during streaming does not corrupt audit logs.
        var otherRoot = Path.Combine(sandbox.RootDirectory, "other-scoop");
        Directory.CreateDirectory(Path.Combine(otherRoot, "apps", "scoop", "current", "bin"));
        await File.WriteAllTextAsync(
            Path.Combine(otherRoot, "apps", "scoop", "current", "bin", "scoop.ps1"),
            "param([Parameter(ValueFromRemainingArguments=$true)][string[]]$Rest)\nWrite-Output 'line-1'\n[System.IO.File]::WriteAllText($env:WINRACK_TEST_CAPTURE, \"$($env:SCOOP)|$($env:XDG_CONFIG_HOME)\")\nexit 0\n",
            TestContext.Current.CancellationToken);
        var spoofXdg = Path.Combine(sandbox.RootDirectory, "spoof-xdg");
        var mutableArgs = new List<string> { "install", "main/ripgrep" };
        var overrideBlocked = await selfGuardedAdapter.ExecuteAsync(
            mutableArgs,
            new ScoopCommandExecutionOptions
            {
                Settings = new WinRackSettings { CustomScoopRoot = otherRoot },
                OnOutputLine = _ => mutableArgs.Clear(),
                AdditionalEnvironmentVariables = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["WINRACK_TEST_CAPTURE"] = argsCaptureFile,
                    ["SCOOP"] = scoopUser,
                    ["XDG_CONFIG_HOME"] = spoofXdg,
                },
            },
            TestContext.Current.CancellationToken);
        Assert.True(overrideBlocked.IsSuccess);
        Assert.Empty(mutableArgs);
        var capturedOverride = (await File.ReadAllTextAsync(argsCaptureFile, TestContext.Current.CancellationToken)).Trim();
        Assert.StartsWith($"{otherRoot}|", capturedOverride, StringComparison.Ordinal);
        Assert.DoesNotContain(spoofXdg, capturedOverride, StringComparison.OrdinalIgnoreCase);

        var otherResolvedConfigParent = Path.GetDirectoryName(Path.GetDirectoryName(pathResolver.GetScoopConfigFilePath()));
        Assert.Equal($"{otherRoot}|{otherResolvedConfigParent}", capturedOverride);

        // Verify cross-process Scoop lock contention returns LockBusy (via real OS lock file handle, no AsyncLocal stack pollution).
        await using (new FileStream(
            paths.GetLockFilePath(LockDomain.Scoop),
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.Read))
        {
            var busyLockManager = new FileCrossProcessLockManager(paths, ProcessRole.Cli, sandbox.TimeProvider);
            var adapterWithBusyTimeout = new ScoopPowerShellAdapter(
                pathResolver,
                processRunner,
                new ShortTimeoutLockManager(busyLockManager, TimeSpan.FromMilliseconds(60)));
            var busyResult = await adapterWithBusyTimeout.CleanupAsync(cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(busyResult.TryGetFailure(out var busyFail));
            Assert.Equal(WinRackErrorCode.LockBusy, busyFail.Code);
        }

        // Verify redacted audit entries were recorded cleanly without leaking bucket remote URLs or failing after arg list mutation.
        var auditRead = await auditWriter.ReadMergedAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(auditRead.TryGetSuccess(out var auditEntries));
        Assert.Contains(auditEntries, e => e.Operation == "scoop.install" && e.Outcome == AuditOutcome.Success);
        Assert.Contains(auditEntries, e => e.Operation == "scoop.install" && e.Outcome == AuditOutcome.Failed);
        Assert.Contains(auditEntries, e => e.Operation == "scoop.bucket" && string.Equals(e.Target, "add extras", StringComparison.Ordinal));
        Assert.DoesNotContain(auditEntries, e => e.Operation == "scoop.bucket" && (e.Target ?? string.Empty).Contains("Extras", StringComparison.Ordinal));
        Assert.DoesNotContain(auditEntries, e => (e.Target ?? string.Empty).Contains("signedtoken999", StringComparison.OrdinalIgnoreCase));

        watcher.Stop();
    }

    [Fact]
    public async Task ScoopConfigStorePreservesUnknownKeysHandlesBomAndRecordsChangeJournal()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider(allowCustomHome: true);
        paths.EnsureDirectoriesExist();

        var scoopUser = Path.Combine(sandbox.RootDirectory, "scoop-user");
        Directory.CreateDirectory(Path.Combine(scoopUser, "apps", "scoop", "current"));
        var configPath = Path.Combine(sandbox.UserProfileDirectory, ".config", "scoop", "config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);

        var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["SCOOP"] = scoopUser,
        };
        var pathResolver = new ScoopPathResolver(k => env.TryGetValue(k, out var v) ? v : null, sandbox.UserProfileDirectory, sandbox.RootDirectory);
        var lockManager = new FileCrossProcessLockManager(paths, ProcessRole.Gui, sandbox.TimeProvider);
        var changeJournal = new FileChangeJournal(paths, AtomicFileWriter.Default, sandbox.TimeProvider, lockManager: lockManager);
        var store = new ScoopConfigStore(pathResolver, lockManager, AtomicFileWriter.Default, changeJournal);

        // Non-existent config returns empty snapshot cleanly.
        var missingRes = store.ReadConfig();
        Assert.True(missingRes.TryGetSuccess(out var emptyCfg));
        Assert.False(emptyCfg.FileExists);

        // Reject root_path and global_path updates to protect upstream config.
        var rootPathBlock = await store.UpdateValuesAsync(
            new Dictionary<string, ScoopConfigValue> { ["root_path"] = ScoopConfigValue.FromString(@"D:\other") },
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(rootPathBlock.TryGetFailure(out var rootPathFail));
        Assert.Equal(WinRackErrorCode.ValidationFailed, rootPathFail.Code);

        var globalPathBlock = await store.UpdateValuesAsync(
            new Dictionary<string, ScoopConfigValue> { ["global_path"] = ScoopConfigValue.FromString(@"D:\other-global") },
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(globalPathBlock.TryGetFailure(out var globalPathFail));
        Assert.Equal(WinRackErrorCode.ValidationFailed, globalPathFail.Code);

        // Reject unsupported aria2 split tiers.
        var invalidSplitRes = await store.ApplyAria2BaselineAsync(4, TestContext.Current.CancellationToken);
        Assert.True(invalidSplitRes.TryGetFailure(out var invalidSplitFail));
        Assert.Equal(WinRackErrorCode.ValidationFailed, invalidSplitFail.Code);

        // Write UTF-8 BOM config with unrelated keys including case-distinct pairs and global_path.
        var originalJson = """
            {
              "last_update": "2026-12-01T00:00:00Z",
              "scoop_repo": "https://github.com/ScoopInstaller/Scoop",
              "proxy": "127.0.0.1:7890",
              "global_path": "D:\\Applications\\ScoopGlobal",
              "use_isolated_path": "SCOOP_ISOLATED_PATH",
              "cat_style": "changes",
              "VendorKey": 1,
              "vendorkey": 2,
              "aria2-split": 2,
            }
            """;
        var bom = new byte[] { 0xEF, 0xBB, 0xBF };
        var originalBomBytes = (byte[])[.. bom, .. Encoding.UTF8.GetBytes(originalJson)];
        await File.WriteAllBytesAsync(configPath, originalBomBytes, TestContext.Current.CancellationToken);

        var baselineRes = await store.ApplyAria2BaselineAsync(TestContext.Current.CancellationToken);
        Assert.True(baselineRes.TryGetSuccess(out var baselineCfg));
        Assert.True(baselineCfg.FileExists);
        Assert.True(baselineCfg.Aria2Enabled);
        Assert.False(baselineCfg.Aria2WarningEnabled);
        Assert.Equal(ScoopConfigStore.DefaultAria2Split, baselineCfg.Aria2Split);
        Assert.Equal(ScoopConfigStore.DefaultAria2Split, baselineCfg.Aria2MaxConnectionPerServer);
        Assert.Equal("1M", baselineCfg.Aria2MinSplitSize);
        Assert.Equal("127.0.0.1:7890", baselineCfg.Proxy);
        Assert.Equal(@"D:\Applications\ScoopGlobal", baselineCfg.GlobalPath);
        Assert.True(baselineCfg.UseIsolatedPath);
        Assert.Equal("changes", baselineCfg.CatStyle);

        // Advance fake clock before second mutation so FileChangeJournal orders newest snapshot unambiguously first.
        sandbox.TimeProvider.Advance(TimeSpan.FromSeconds(1));

        var extractRes = await store.ApplyExtractToolsConfigAsync(useLessMsi: true, useExternal7Zip: false, TestContext.Current.CancellationToken);
        Assert.True(extractRes.TryGetSuccess(out var extractCfg));
        Assert.True(extractCfg.UseLessMsi);
        Assert.False(extractCfg.UseExternal7Zip);
        Assert.Null(extractCfg.UseGitHistory);
        Assert.Null(extractCfg.Aria2FallbackEnabled);

        sandbox.TimeProvider.Advance(TimeSpan.FromSeconds(1));
        var v060Res = await store.UpdateValuesAsync(
            new Dictionary<string, ScoopConfigValue>
            {
                ["use_git_history"] = ScoopConfigValue.FromBoolean(false),
                ["aria2-fallback-enabled"] = ScoopConfigValue.FromBoolean(false),
            },
            "Configure Scoop v0.6.0 options",
            TestContext.Current.CancellationToken);
        Assert.True(v060Res.TryGetSuccess(out var v060Cfg));
        Assert.False(v060Cfg.UseGitHistory);
        Assert.False(v060Cfg.Aria2FallbackEnabled);

        // Confirm unrelated upstream fields and case-distinct keys survived intact on disk.
        var updatedRaw = await File.ReadAllTextAsync(configPath, TestContext.Current.CancellationToken);
        Assert.Contains("last_update", updatedRaw, StringComparison.Ordinal);
        Assert.Contains("scoop_repo", updatedRaw, StringComparison.Ordinal);
        Assert.Contains("\"VendorKey\": 1", updatedRaw, StringComparison.Ordinal);
        Assert.Contains("\"vendorkey\": 2", updatedRaw, StringComparison.Ordinal);
        Assert.Contains("\"use_git_history\": false", updatedRaw, StringComparison.Ordinal);
        Assert.Contains("\"aria2-fallback-enabled\": false", updatedRaw, StringComparison.Ordinal);

        // Reject serialized config updates exceeding 1 MiB MaxConfigBytes limit.
        var oversizedRes = await store.UpdateValuesAsync(
            new Dictionary<string, ScoopConfigValue> { ["huge"] = ScoopConfigValue.FromString(new string('x', 1024 * 1024 + 64)) },
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(oversizedRes.TryGetFailure(out var oversizedFail));
        Assert.Equal(WinRackErrorCode.ValidationFailed, oversizedFail.Code);

        // Verify FileChangeJournal rollback acquires LockDomain.Scoop for Scoop config snapshots.
        var snapsRes = await changeJournal.ListSnapshotsAsync(TestContext.Current.CancellationToken);
        Assert.True(snapsRes.TryGetSuccess(out var snaps));
        Assert.Equal(3, snaps.Count);

        var shortJournal = new FileChangeJournal(
            paths,
            AtomicFileWriter.Default,
            sandbox.TimeProvider,
            lockManager: new ShortTimeoutLockManager(lockManager, TimeSpan.FromMilliseconds(50)));
        await using (new FileStream(paths.GetLockFilePath(LockDomain.Scoop), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read))
        {
            var busyRollback = await shortJournal.RollbackAsync(snaps[0].SnapshotId, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(busyRollback.TryGetFailure(out var busyRbFail));
            Assert.Equal(WinRackErrorCode.LockBusy, busyRbFail.Code);
        }

        // Verify multi-step ChangeJournal rollback restores original UTF-8 BOM bytes matching PreviousHash cleanly (even on retry).
        Assert.True((await changeJournal.RollbackAsync(snaps[0].SnapshotId, cancellationToken: TestContext.Current.CancellationToken)).IsSuccess);
        Assert.True((await changeJournal.RollbackAsync(snaps[1].SnapshotId, cancellationToken: TestContext.Current.CancellationToken)).IsSuccess);
        Assert.True((await changeJournal.RollbackAsync(snaps[2].SnapshotId, cancellationToken: TestContext.Current.CancellationToken)).IsSuccess);
        Assert.Equal(originalBomBytes, await File.ReadAllBytesAsync(configPath, TestContext.Current.CancellationToken));
        Assert.True((await changeJournal.RollbackAsync(snaps[2].SnapshotId, cancellationToken: TestContext.Current.CancellationToken)).IsSuccess);

        // Malformed JSON or invalid UTF-8 bytes inside comments triggers ConfigCorrupted without overwriting user file.
        await File.WriteAllTextAsync(configPath, "{not valid json", TestContext.Current.CancellationToken);
        var corruptRead = store.ReadConfig();
        Assert.True(corruptRead.TryGetFailure(out var corruptFail));
        Assert.Equal(WinRackErrorCode.ConfigCorrupted, corruptFail.Code);
        Assert.Equal("{not valid json", await File.ReadAllTextAsync(configPath, TestContext.Current.CancellationToken));

        byte[] invalidUtf8Comment = [0x2F, 0x2F, 0x20, 0xFF, 0xFE, 0x0A, 0x7B, 0x7D];
        await File.WriteAllBytesAsync(configPath, invalidUtf8Comment, TestContext.Current.CancellationToken);
        var invalidUtf8Read = store.ReadConfig();
        Assert.True(invalidUtf8Read.TryGetFailure(out var invalidUtf8Fail));
        Assert.Equal(WinRackErrorCode.ConfigCorrupted, invalidUtf8Fail.Code);
        Assert.Equal(invalidUtf8Comment, await File.ReadAllBytesAsync(configPath, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CheckupOutputParserRulesEngineAndDiRegistrationWorkEndToEnd()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider(allowCustomHome: true);
        paths.EnsureDirectoriesExist();

        // 1. CheckupOutputParser strips ANSI and redacts secrets across all known categories and severities.
        Assert.Empty(CheckupOutputParser.Parse(null));
        Assert.Empty(CheckupOutputParser.Parse("INFO everything ok\n\n"));

        var rawOutput = string.Join(
            '\n',
            "\x1B[33mWARN  Windows Defender exclusion recommended\x1B[0m",
            "WARN LongPathsEnabled is not enabled (https://alice:pw123@proxy.corp)",
            "WARN Developer Mode is not enabled for symlinks",
            "WARN missing 7zip and aria2",
            "WARN lessmsi is not installed",
            "WARN innounp is missing",
            "WARN dark is not installed",
            "ERR drive is not NTFS filesystem",
            "WARN git recommended",
            "WARN misc setting recommended");
        var notices = CheckupOutputParser.Parse(rawOutput, "ERR fatal checkup failure");
        Assert.Equal(11, notices.Count);
        Assert.Equal("defender", notices[0].CategoryKey);
        Assert.Equal("long_paths", notices[1].CategoryKey);
        Assert.Equal("developer_mode", notices[2].CategoryKey);
        Assert.Equal("7zip", notices[3].CategoryKey);
        Assert.Equal("lessmsi", notices[4].CategoryKey);
        Assert.Equal("innounp", notices[5].CategoryKey);
        Assert.Equal("dark", notices[6].CategoryKey);
        Assert.Equal("filesystem", notices[7].CategoryKey);
        Assert.Equal(CheckupSeverity.Error, notices[7].Severity);
        Assert.Equal("git", notices[8].CategoryKey);
        Assert.Equal("general", notices[9].CategoryKey);
        Assert.Equal(CheckupSeverity.Error, notices[10].Severity);
        Assert.DoesNotContain("pw123", notices[1].Message, StringComparison.Ordinal);
        Assert.DoesNotContain("\x1B", notices[0].Message, StringComparison.Ordinal);

        // 2. Setup Scoop sandbox + settings + fake HKLM elevation / volume seams for deterministic testing.
        var scoopUser = Path.Combine(sandbox.RootDirectory, "scoop-user");
        Directory.CreateDirectory(Path.Combine(scoopUser, "apps", "scoop", "current", "bin"));
        Directory.CreateDirectory(Path.Combine(scoopUser, "cache"));
        var scoopPs1 = Path.Combine(scoopUser, "apps", "scoop", "current", "bin", "scoop.ps1");
        await File.WriteAllTextAsync(
            scoopPs1,
            """
            param([Parameter(ValueFromRemainingArguments=$true)][string[]]$Rest)
            if ($Rest[0] -eq 'checkup') { Write-Output "WARN Windows Defender may slow down Scoop" }
            exit 0
            """,
            TestContext.Current.CancellationToken);

        // External 7z.exe directory on PATH.
        var externalBin = Path.Combine(sandbox.RootDirectory, "external-tools");
        Directory.CreateDirectory(externalBin);
        await File.WriteAllTextAsync(Path.Combine(externalBin, "7z.exe"), string.Empty, TestContext.Current.CancellationToken);

        var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["SCOOP"] = scoopUser,
            ["PATH"] = externalBin,
        };

        var pathResolver = new ScoopPathResolver(k => env.TryGetValue(k, out var v) ? v : null, sandbox.UserProfileDirectory, sandbox.RootDirectory);
        var catalogStore = new CatalogIndexStore(paths, timeProvider: sandbox.TimeProvider);
        var scanner = new ScoopScanner(pathResolver, catalogStore, sandbox.TimeProvider);
        var lockManager = new FileCrossProcessLockManager(paths, ProcessRole.Gui, sandbox.TimeProvider);
        var processRunner = new CliWrapProcessRunner(new Win32FreshEnvironmentProvider(), sandbox.TimeProvider);
        var journal = new FileChangeJournal(paths, AtomicFileWriter.Default, sandbox.TimeProvider, lockManager: lockManager);
        var configStore = new ScoopConfigStore(pathResolver, lockManager, AtomicFileWriter.Default, journal);
        var settingsStore = new WinRackSettingsStore(paths, lockManager, AtomicFileWriter.Default, journal, sandbox.TimeProvider);
        var executor = new ScoopPowerShellAdapter(pathResolver, processRunner, lockManager);

        var longPathsValue = 0;
        var devModeValue = 0;
        int? devPolicyValue = null;
        var stubElevation = new StubElevationHelper(req =>
        {
            if (req.Kind == ElevatedActionKind.SetLongPaths && req.Enabled == true)
            {
                longPathsValue = 1;
            }
            else if (req.Kind == ElevatedActionKind.SetDeveloperMode && req.Enabled == true)
            {
                devModeValue = 1;
            }
        });

        var wtAppData = Path.Combine(sandbox.RootDirectory, "wt-localappdata");
        var wtAppsDir = Path.Combine(wtAppData, "Microsoft", "WindowsApps");
        Directory.CreateDirectory(wtAppsDir);
        await File.WriteAllTextAsync(Path.Combine(wtAppsDir, "wt.exe"), string.Empty, TestContext.Current.CancellationToken);

        ICheckupRule[] rules =
        [
            new BaselineAria2Rule(executor, configStore),
            new BaselineExtractToolsRule(executor, configStore, k => env.TryGetValue(k, out var v) ? v : null),
            new BaselineScoopPolishRule(configStore),
            new BaselineExtrasBucketRule(executor),
            new BaselineLongPathsRule(stubElevation, journal, () => longPathsValue),
            new BaselineDeveloperModeRule(stubElevation, journal, () => devModeValue, () => devPolicyValue),
            new CoreToolsRule(k => env.TryGetValue(k, out var v) ? v : null),
            new DiskHealthRule(),
            new PowerShellVersionRule(processRunner, k => env.TryGetValue(k, out var v) ? v : null),
            new WindowsTerminalRule(k => env.TryGetValue(k, out var v) ? v : null, wtAppData, () => true),
        ];

        var engine = new CheckupEngine(
            rules,
            pathResolver,
            scanner,
            configStore,
            settingsStore,
            paths,
            executor,
            sandbox.TimeProvider);

        var report1Res = await engine.RunAsync(includeExternalScoopCheckup: true, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(report1Res.TryGetSuccess(out var report1));
        Assert.Equal(10, report1.Items.Count);
        Assert.DoesNotContain(report1.Items, i => i.RuleId.Contains("defender", StringComparison.OrdinalIgnoreCase));
        Assert.Single(report1.ExternalCheckupNotices);

        var extractItem = Assert.Single(report1.Items, i => i.RuleId == BaselineExtractToolsRule.CanonicalRuleId);
        Assert.Contains("7z.exe on PATH", extractItem.RemediationHint ?? string.Empty, StringComparison.Ordinal);

        // Real NTFS disk probe passes; Windows PowerShell 5.1 fallback warns non-blockingly and guides to Microsoft Store / WinGet.
        var diskItem = Assert.Single(report1.Items, i => i.RuleId == DiskHealthRule.CanonicalRuleId);
        Assert.Equal(CheckupSeverity.Pass, diskItem.Severity);
        var psItem = Assert.Single(report1.Items, i => i.RuleId == PowerShellVersionRule.CanonicalRuleId);
        Assert.Equal(CheckupSeverity.Warning, psItem.Severity);
        Assert.DoesNotContain("scoop install main/pwsh", psItem.RemediationHint ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Microsoft.PowerShell", psItem.RemediationHint ?? string.Empty, StringComparison.Ordinal);
        var wtItem = Assert.Single(report1.Items, i => i.RuleId == WindowsTerminalRule.CanonicalRuleId);
        Assert.Equal(CheckupSeverity.Pass, wtItem.Severity);

        var placement = new WindowPlacementRecord(120, 80, 1280, 720, false);
        Assert.True((await settingsStore.SaveWindowPlacementAsync(placement, TestContext.Current.CancellationToken)).IsSuccess);

        // Dismiss baseline.aria2 and verify report marks it Dismissed while preserving WindowPlacement.
        Assert.True((await engine.SetRuleDismissedAsync(BaselineAria2Rule.CanonicalRuleId, true, TestContext.Current.CancellationToken)).IsSuccess);
        var loadedAfterDismiss = await settingsStore.LoadAsync(TestContext.Current.CancellationToken);
        Assert.True(loadedAfterDismiss.TryGetSuccess(out var settingsAfterDismiss));
        Assert.Equal(placement, settingsAfterDismiss.Settings.WindowPlacement);
        var reportDismissedRes = await engine.RunAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(reportDismissedRes.TryGetSuccess(out var reportDismissed));
        Assert.Equal(1, reportDismissed.DismissedCount);
        var dismissedAria = Assert.Single(reportDismissed.Items, i => i.RuleId == BaselineAria2Rule.CanonicalRuleId);
        Assert.Equal(CheckupSeverity.Dismissed, dismissedAria.Severity);
        Assert.True(dismissedAria.IsDismissed);

        // Dismissing a SystemHealth rule fails validation.
        var badDismiss = await engine.SetRuleDismissedAsync(DiskHealthRule.CanonicalRuleId, true, TestContext.Current.CancellationToken);
        Assert.True(badDismiss.IsFailure);

        // Apply baseline fixes (Aria2, ExtractTools, ScoopPolish, ExtrasBucket, LongPaths, DeveloperMode).
        Assert.True((await engine.ApplyFixAsync(BaselineAria2Rule.CanonicalRuleId, TestContext.Current.CancellationToken)).IsSuccess);
        Assert.True((await engine.ApplyFixAsync(BaselineExtractToolsRule.CanonicalRuleId, TestContext.Current.CancellationToken)).IsSuccess);
        Assert.True((await engine.ApplyFixAsync(BaselineScoopPolishRule.CanonicalRuleId, TestContext.Current.CancellationToken)).IsSuccess);
        Assert.True((await engine.ApplyFixAsync(BaselineExtrasBucketRule.CanonicalRuleId, TestContext.Current.CancellationToken)).IsSuccess);
        Assert.True((await engine.ApplyFixAsync(BaselineLongPathsRule.CanonicalRuleId, TestContext.Current.CancellationToken)).IsSuccess);
        Assert.True((await engine.ApplyFixAsync(BaselineDeveloperModeRule.CanonicalRuleId, TestContext.Current.CancellationToken)).IsSuccess);
        Assert.Equal(1, longPathsValue);
        Assert.Equal(1, devModeValue);

        // Simulate installed apps & extras bucket + restored aria2 rule -> verify passing evaluations.
        foreach (var pkg in new[] { "git", "7zip", "lessmsi", "aria2", "innounp", "dark" })
        {
            var pkgDir = Path.Combine(scoopUser, "apps", pkg, "current");
            Directory.CreateDirectory(pkgDir);
            await File.WriteAllTextAsync(Path.Combine(pkgDir, "manifest.json"), """{"version":"1.0.0"}""", TestContext.Current.CancellationToken);
        }

        Directory.CreateDirectory(Path.Combine(scoopUser, "buckets", "extras", "bucket"));
        var extrasGitDir = Path.Combine(scoopUser, "buckets", "extras", ".git");
        Directory.CreateDirectory(extrasGitDir);
        await File.WriteAllTextAsync(
            Path.Combine(extrasGitDir, "config"),
            "[remote \"origin\"]\n\turl = https://github.com/ScoopInstaller/Extras.git\n",
            TestContext.Current.CancellationToken);
        Assert.True((await engine.SetRuleDismissedAsync(BaselineAria2Rule.CanonicalRuleId, false, TestContext.Current.CancellationToken)).IsSuccess);

        var finalReportRes = await engine.RunAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(finalReportRes.TryGetSuccess(out var finalReport));
        Assert.Equal(9, finalReport.PassCount);
        Assert.Equal(0, finalReport.ErrorCount);
        Assert.Equal(1, finalReport.WarningCount);

        // GPO lock behavior on BaselineDeveloperModeRule.
        devPolicyValue = 0;
        var gpoEval = await new BaselineDeveloperModeRule(stubElevation, journal, () => 0, () => devPolicyValue)
            .EvaluateAsync(finalReport.Context, TestContext.Current.CancellationToken);
        Assert.Equal(CheckupSeverity.PolicyLocked, gpoEval.Severity);
        Assert.False(gpoEval.CanAutoFix);
        Assert.True((await engine.ApplyFixAsync(BaselineDeveloperModeRule.CanonicalRuleId, TestContext.Current.CancellationToken)).IsFailure);

        // DiskHealthRule non-NTFS error and low space warning via seam.
        var fatRule = new DiskHealthRule(r => new VolumeHealthSnapshot(r, "FAT32", DiskHealthRule.MinimumFreeSpaceBytes * 2));
        var fatResult = await fatRule.EvaluateAsync(finalReport.Context, TestContext.Current.CancellationToken);
        Assert.Equal(CheckupSeverity.Error, fatResult.Severity);

        var lowRule = new DiskHealthRule(r => new VolumeHealthSnapshot(r, "NTFS", 512L * 1024 * 1024));
        var lowResult = await lowRule.EvaluateAsync(finalReport.Context, TestContext.Current.CancellationToken);
        Assert.Equal(CheckupSeverity.Warning, lowResult.Severity);

        // PowerShellVersionRule parser checks.
        Assert.Equal(new Version(7, 5, 0), PowerShellVersionRule.TryParseVersion("PowerShell 7.5.0"));
        Assert.Null(PowerShellVersionRule.TryParseVersion("no-version-here"));

        // Additional rule failure, missing-root, cache-blocked, and elevation-error branches.
        await VerifyCheckupEdgeBranchesAsync(
            sandbox.RootDirectory,
            executor,
            configStore,
            journal,
            engine,
            scoopUser,
            sandbox.TimeProvider);

        // DI registration verification.
        var services = new ServiceCollection();
        services.AddWinRackCoreFoundation(ProcessRole.Gui, @"C:\dummy\WinRack.App.exe");
        services.AddWinRackCoreScoop();
        using var provider = services.BuildServiceProvider();
        Assert.NotNull(provider.GetRequiredService<IScoopPathResolver>());
        Assert.NotNull(provider.GetRequiredService<IScoopScanner>());
        Assert.NotNull(provider.GetRequiredService<ScoopWorkspaceStore>());
        Assert.NotNull(provider.GetRequiredService<ScoopFileWatcher>());
        Assert.NotNull(provider.GetRequiredService<IScoopCommandExecutor>());
        Assert.NotNull(provider.GetRequiredService<ScoopConfigStore>());
        Assert.NotNull(provider.GetRequiredService<ICheckupEngine>());
        Assert.Equal(10, provider.GetServices<ICheckupRule>().Count());
    }

    [Fact]
    public async Task ScoopPwshSelfLockRoutingAndNewCheckupRulesWorkEndToEnd()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var ct = TestContext.Current.CancellationToken;
        var paths = sandbox.CreatePathProvider(allowCustomHome: true);
        paths.EnsureDirectoriesExist();

        var scoopUser = Path.Combine(sandbox.RootDirectory, "scoop-p0");
        var scoopGlobal = Path.Combine(sandbox.RootDirectory, "scoop-global-p0");
        var scoopBin = Path.Combine(scoopUser, "apps", "scoop", "current", "bin");
        var scoopShims = Path.Combine(scoopUser, "shims");
        var externalPwshDir = Path.Combine(sandbox.RootDirectory, "msix-pwsh");
        Directory.CreateDirectory(scoopBin);
        Directory.CreateDirectory(scoopShims);
        Directory.CreateDirectory(externalPwshDir);

        var scoopPwshShim = Path.Combine(scoopShims, "pwsh.exe");
        var externalPwshExe = Path.Combine(externalPwshDir, "pwsh.exe");
        await File.WriteAllTextAsync(scoopPwshShim, string.Empty, ct);
        await File.WriteAllTextAsync(externalPwshExe, string.Empty, ct);

        var roots = new ScoopRootResolution(scoopUser, ScoopRootSource.EnvironmentVariable, true, scoopGlobal, false);
        Assert.True(ScoopCommandBuilder.IsScoopManagedPwshTarget(["update", "main/pwsh"], roots, scoopPwshShim));
        Assert.True(ScoopCommandBuilder.IsScoopManagedPwshTarget(["update", "*"], roots, scoopPwshShim));
        Assert.True(ScoopCommandBuilder.IsScoopManagedPwshTarget(["update", "--all"], roots, scoopPwshShim));
        Assert.True(ScoopCommandBuilder.IsScoopManagedPwshTarget(["update", "-a"], roots, scoopPwshShim));
        Assert.True(ScoopCommandBuilder.IsScoopManagedPwshTarget(["uninstall", "pwsh"], roots, scoopPwshShim));
        Assert.True(ScoopCommandBuilder.IsScoopManagedPwshTarget(["reset", "pwsh-beta"], roots, scoopPwshShim));
        Assert.True(ScoopCommandBuilder.IsScoopManagedPwshTarget(["cleanup"], roots, scoopPwshShim));
        Assert.False(ScoopCommandBuilder.IsScoopManagedPwshTarget(["update", "ripgrep"], roots, scoopPwshShim));
        Assert.False(ScoopCommandBuilder.IsScoopManagedPwshTarget(["install", "main/pwsh"], roots, scoopPwshShim));
        Assert.False(ScoopCommandBuilder.IsScoopManagedPwshTarget(["update", "main/pwsh"], roots, externalPwshExe));
        Assert.False(ScoopCommandBuilder.IsScoopManagedPwshTarget(["update", "main/pwsh"], roots, ScoopCommandBuilder.ResolveWindowsPowerShellExecutable()));
        Assert.Null(ScoopCommandBuilder.ResolveWindowsPowerShellExecutable(@"\\unc\invalid"));

        // Real P0 execution test: PATH points to non-executable sentinel pwsh.exe inside Scoop shims;
        // running `update main/pwsh` must bypass it and execute real System32 Windows PowerShell (`Desktop`).
        var editionCapture = Path.Combine(sandbox.RootDirectory, "p0-edition.txt");
        await File.WriteAllTextAsync(
            Path.Combine(scoopBin, "scoop.ps1"),
            """
            param([Parameter(ValueFromRemainingArguments=$true)][string[]]$Rest)
            [System.IO.File]::WriteAllText($env:WINRACK_P0_CAPTURE, ($PSVersionTable.PSEdition + "|" + ($Rest -join ' ')))
            exit 0
            """,
            ct);

        var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["SCOOP"] = scoopUser,
            ["PATH"] = scoopShims,
        };
        var pathResolver = new ScoopPathResolver(k => env.TryGetValue(k, out var v) ? v : null, sandbox.UserProfileDirectory, sandbox.RootDirectory);
        var lockManager = new FileCrossProcessLockManager(paths, ProcessRole.Gui, sandbox.TimeProvider);
        var processRunner = new CliWrapProcessRunner(new Win32FreshEnvironmentProvider(), sandbox.TimeProvider);
        var adapter = new ScoopPowerShellAdapter(
            pathResolver,
            processRunner,
            lockManager,
            timeProvider: sandbox.TimeProvider,
            environmentReader: k => env.TryGetValue(k, out var v) ? v : null);

        var p0Result = await adapter.UpdateAsync(
            "main/pwsh",
            options: new ScoopCommandExecutionOptions
            {
                AdditionalEnvironmentVariables = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["WINRACK_P0_CAPTURE"] = editionCapture,
                },
            },
            cancellationToken: ct);
        Assert.True(p0Result.IsSuccess);
        Assert.Equal("Desktop|update main/pwsh", (await File.ReadAllTextAsync(editionCapture, ct)).Trim());

        // BaselineAria2Rule accepts 5, 8, and 16 split tiers cleanly.
        var configStore = new ScoopConfigStore(pathResolver, lockManager, AtomicFileWriter.Default);
        var aria2Rule = new BaselineAria2Rule(adapter, configStore);
        var aria2Apps = new[]
        {
            new ScoopInstalledApp(
                Name: "aria2",
                Scope: ScoopScope.User,
                Version: "1.37.0",
                AppDirectory: Path.Combine(scoopUser, "apps", "aria2"),
                CurrentDirectory: Path.Combine(scoopUser, "apps", "aria2", "current"),
                PersistDirectory: Path.Combine(scoopUser, "persist", "aria2"),
                Bucket: "main",
                Architecture: "64bit",
                Description: "aria2 downloader",
                Homepage: null,
                License: null,
                Notes: [],
                PrimaryExecutable: new ScoopPrimaryExecutableResolution(null, [], false),
                IsBroken: false,
                BrokenReason: null),
        };
        foreach (var tier in new[] { 5, 8, 16 })
        {
            var tierRes = await configStore.ApplyAria2BaselineAsync(tier, ct);
            Assert.True(tierRes.TryGetSuccess(out var tierSnap));
            var evalCtx = new CheckupContext(roots, WinRackSettings.CreateDefault(), tierSnap, aria2Apps, [], paths.DataRoot);
            var evalRes = await aria2Rule.EvaluateAsync(evalCtx, ct);
            Assert.Equal(CheckupSeverity.Pass, evalRes.Severity);
        }

        // BaselineScoopPolishRule edge branches: missing roots, corrupt config, partial config, fix & pass.
        var polishRule = new BaselineScoopPolishRule(configStore);
        var missingRootCtx = new CheckupContext(null, WinRackSettings.CreateDefault(), null, [], [], paths.DataRoot);
        Assert.Equal(CheckupSeverity.Warning, (await polishRule.EvaluateAsync(missingRootCtx, ct)).Severity);
        Assert.True((await polishRule.ApplyFixAsync(missingRootCtx, ct)).IsFailure);

        var corruptCtx = missingRootCtx with
        {
            Roots = roots,
            ScoopConfigLoadFailure = new WinRackFailure(WinRackErrorCode.ConfigCorrupted, "broken"),
        };
        Assert.Equal(CheckupSeverity.Error, (await polishRule.EvaluateAsync(corruptCtx, ct)).Severity);
        Assert.True((await polishRule.ApplyFixAsync(corruptCtx, ct)).IsFailure);

        var partialCtx = missingRootCtx with
        {
            Roots = roots,
            ScoopConfig = new ScoopConfigSnapshot(pathResolver.GetScoopConfigFilePath(), true, true, false, 8, 8, "1M", true, false, null, null, UseIsolatedPath: true, UseSqliteCache: false, ShowUpdateLog: true, AutostashOnConflict: false),
        };
        var partialEval = await polishRule.EvaluateAsync(partialCtx, ct);
        Assert.Equal(CheckupSeverity.Warning, partialEval.Severity);
        Assert.True(partialEval.CanAutoFix);
        Assert.True((await polishRule.ApplyFixAsync(partialCtx, ct)).IsSuccess);
        Assert.True(configStore.ReadConfig().TryGetSuccess(out var polishedSnap));
        Assert.Equal(CheckupSeverity.Pass, (await polishRule.EvaluateAsync(partialCtx with { ScoopConfig = polishedSnap }, ct)).Severity);

        // WindowsTerminalRule branches: absent, PATH present + non-default (Info), WindowsApps + default (Pass), GUID validation, ApplyFixAsync rejected.
        var missingWtAppData = Path.Combine(sandbox.RootDirectory, "empty-localappdata");
        Directory.CreateDirectory(missingWtAppData);
        var absentWtRule = new WindowsTerminalRule(_ => null, missingWtAppData, () => false);
        var absentWtEval = await absentWtRule.EvaluateAsync(missingRootCtx, ct);
        Assert.Equal(CheckupSeverity.Warning, absentWtEval.Severity);
        Assert.Contains("Microsoft.WindowsTerminal", absentWtEval.RemediationHint ?? string.Empty, StringComparison.Ordinal);
        Assert.True((await absentWtRule.ApplyFixAsync(missingRootCtx, ct)).IsFailure);

        var pathWtDir = Path.Combine(sandbox.RootDirectory, "wt-path");
        Directory.CreateDirectory(pathWtDir);
        await File.WriteAllTextAsync(Path.Combine(pathWtDir, "wt.exe"), string.Empty, ct);
        var nonDefaultWtRule = new WindowsTerminalRule(k => string.Equals(k, "PATH", StringComparison.OrdinalIgnoreCase) ? pathWtDir : null, missingWtAppData, () => false);
        Assert.Equal(CheckupSeverity.Info, (await nonDefaultWtRule.EvaluateAsync(missingRootCtx, ct)).Severity);
        var defaultWtRule = new WindowsTerminalRule(k => string.Equals(k, "PATH", StringComparison.OrdinalIgnoreCase) ? pathWtDir : null, missingWtAppData, () => true);
        Assert.Equal(CheckupSeverity.Pass, (await defaultWtRule.EvaluateAsync(missingRootCtx, ct)).Severity);

        Assert.True(WindowsTerminalRule.IsModernDefaultTerminalGuid("{2EACA947-7F5F-4CFA-BA87-8F7FBEEFBE69}"));
        Assert.False(WindowsTerminalRule.IsModernDefaultTerminalGuid("{00000000-0000-0000-0000-000000000000}"));
        Assert.False(WindowsTerminalRule.IsModernDefaultTerminalGuid("{B23D10C0-E52E-411E-9D5B-C09FDF709C7D}"));
        Assert.False(WindowsTerminalRule.IsModernDefaultTerminalGuid("not-a-guid"));

        // PowerShellVersionRule: pwsh 7.5 passes; Windows PowerShell 5.1 warns non-blockingly; 4.0 errors.
        var pwshPassRule = new PowerShellVersionRule(
            new StubProcessRunner(_ => WinRackResult.Ok(new ProcessExecutionResult(0, "PowerShell 7.5.1", string.Empty, TimeSpan.FromMilliseconds(1)))),
            k => string.Equals(k, "PATH", StringComparison.OrdinalIgnoreCase) ? externalPwshDir : null);
        Assert.Equal(CheckupSeverity.Pass, (await pwshPassRule.EvaluateAsync(missingRootCtx, ct)).Severity);

        var winPsOldRule = new PowerShellVersionRule(
            new StubProcessRunner(_ => WinRackResult.Ok(new ProcessExecutionResult(0, "4.0", string.Empty, TimeSpan.FromMilliseconds(1)))),
            _ => null);
        Assert.Equal(CheckupSeverity.Error, (await winPsOldRule.EvaluateAsync(missingRootCtx, ct)).Severity);
    }

    private sealed class ShortTimeoutLockManager(
        ICrossProcessLockManager inner,
        TimeSpan fixedTimeout) : ICrossProcessLockManager
    {
        public ProcessRole ProcessRole => inner.ProcessRole;

        public ValueTask<WinRackResult<ICrossProcessLockLease>> AcquireAsync(
            LockDomain domain,
            string operation,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default)
            => inner.AcquireAsync(domain, operation, fixedTimeout, cancellationToken);

        public ValueTask<WinRackResult<ICrossProcessLockLease>> AcquireManyAsync(
            IEnumerable<LockDomain> domains,
            string operation,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default)
            => inner.AcquireManyAsync(domains, operation, fixedTimeout, cancellationToken);

        public LockLeaseInfo? TryReadLease(LockDomain domain)
            => inner.TryReadLease(domain);
    }

    private sealed class StubElevationHelper(Action<ElevatedActionRequest> onExecute) : IElevationHelper
    {
        public ValueTask<WinRackResult<ElevatedActionResponse>> ExecuteAsync(
            ElevatedActionRequest request,
            CancellationToken cancellationToken = default)
        {
            onExecute(request);
            return ValueTask.FromResult(WinRackResult.Ok(new ElevatedActionResponse(Success: true)));
        }
    }

    private sealed class FailingElevationHelper(Func<WinRackResult<ElevatedActionResponse>> responseFactory) : IElevationHelper
    {
        public ValueTask<WinRackResult<ElevatedActionResponse>> ExecuteAsync(
            ElevatedActionRequest request,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(responseFactory());
    }

    private sealed class StubProcessRunner(Func<ProcessExecutionRequest, WinRackResult<ProcessExecutionResult>> handler) : IProcessRunner
    {
        public ValueTask<WinRackResult<ProcessExecutionResult>> RunAsync(
            ProcessExecutionRequest request,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(handler(request));
    }

    private static async Task VerifyCheckupEdgeBranchesAsync(
        string sandboxRoot,
        ScoopPowerShellAdapter workingExecutor,
        ScoopConfigStore configStore,
        IChangeJournal journal,
        CheckupEngine engine,
        string scoopUser,
        TimeProvider timeProvider)
    {
        var ct = TestContext.Current.CancellationToken;
        var emptyContext = new CheckupContext(
            null,
            new WinRackSettings(),
            ScoopConfig: null,
            [],
            [],
            sandboxRoot);

        var extrasRule = new BaselineExtrasBucketRule(workingExecutor);
        Assert.Equal(CheckupSeverity.Warning, (await extrasRule.EvaluateAsync(emptyContext, ct)).Severity);
        Assert.True((await extrasRule.ApplyFixAsync(emptyContext, ct)).IsFailure);

        var extrasPresentContext = emptyContext with
        {
            Roots = new ScoopRootResolution(scoopUser, ScoopRootSource.EnvironmentVariable, true, null, false),
            Buckets =
            [
                new ScoopBucketInfo(
                    "extras",
                    Path.Combine(scoopUser, "buckets", "extras"),
                    Path.Combine(scoopUser, "buckets", "extras", "bucket"),
                    "https://github.com/ScoopInstaller/Extras.git",
                    "dir:0:0",
                    0,
                    timeProvider.GetUtcNow(),
                    IsGitRepository: true),
            ],
        };
        Assert.True((await extrasRule.ApplyFixAsync(extrasPresentContext, ct)).IsSuccess);

        var sshOfficialContext = extrasPresentContext with
        {
            Buckets =
            [
                new ScoopBucketInfo(
                    "extras",
                    Path.Combine(scoopUser, "buckets", "extras"),
                    Path.Combine(scoopUser, "buckets", "extras", "bucket"),
                    "git@github.com:ScoopInstaller/Extras.git",
                    "dir:0:0",
                    0,
                    timeProvider.GetUtcNow(),
                    IsGitRepository: true),
            ],
        };
        var sshOfficialEval = await extrasRule.EvaluateAsync(sshOfficialContext, ct);
        Assert.Equal(CheckupSeverity.Pass, sshOfficialEval.Severity);

        var customOriginExtrasContext = extrasPresentContext with
        {
            Buckets =
            [
                new ScoopBucketInfo(
                    "extras",
                    Path.Combine(scoopUser, "buckets", "extras"),
                    Path.Combine(scoopUser, "buckets", "extras", "bucket"),
                    "https://alice:topsecret@evil.example/CustomExtras.git",
                    "dir:0:0",
                    0,
                    timeProvider.GetUtcNow(),
                    IsGitRepository: true),
            ],
        };
        var mismatchEval = await extrasRule.EvaluateAsync(customOriginExtrasContext, ct);
        Assert.Equal(CheckupSeverity.Warning, mismatchEval.Severity);
        Assert.False(mismatchEval.CanAutoFix);
        Assert.DoesNotContain("topsecret", mismatchEval.Summary, StringComparison.Ordinal);
        var mismatchFix = await extrasRule.ApplyFixAsync(customOriginExtrasContext, ct);
        Assert.True(mismatchFix.TryGetFailure(out var mismatchFail));
        Assert.DoesNotContain("topsecret", mismatchFail.Detail ?? string.Empty, StringComparison.Ordinal);

        // Corrupt Scoop config.json prevents BaselineAria2Rule / BaselineExtractToolsRule autofixes cleanly.
        var corruptConfigContext = emptyContext with
        {
            Roots = new ScoopRootResolution(scoopUser, ScoopRootSource.EnvironmentVariable, true, null, false),
            ScoopConfigLoadFailure = new WinRackFailure(WinRackErrorCode.ConfigCorrupted, "malformed config.json"),
        };
        var ariaCorruptEval = await new BaselineAria2Rule(workingExecutor, configStore).EvaluateAsync(corruptConfigContext, ct);
        Assert.Equal(CheckupSeverity.Error, ariaCorruptEval.Severity);
        Assert.False(ariaCorruptEval.CanAutoFix);
        Assert.True((await new BaselineAria2Rule(workingExecutor, configStore).ApplyFixAsync(corruptConfigContext, ct)).IsFailure);
        var extractCorruptEval = await new BaselineExtractToolsRule(workingExecutor, configStore).EvaluateAsync(corruptConfigContext, ct);
        Assert.Equal(CheckupSeverity.Error, extractCorruptEval.Severity);
        Assert.True((await new BaselineExtractToolsRule(workingExecutor, configStore).ApplyFixAsync(corruptConfigContext, ct)).IsFailure);

        // CoreToolsRule does not create a missing cache directory on disk during read-only evaluation.
        var noCacheRoot = Path.Combine(sandboxRoot, "no-cache-scoop");
        Directory.CreateDirectory(noCacheRoot);
        var noCacheEval = await new CoreToolsRule(_ => null).EvaluateAsync(
            emptyContext with { Roots = new ScoopRootResolution(noCacheRoot, ScoopRootSource.CustomSetting, true, null, false) },
            ct);
        Assert.Equal(CheckupSeverity.Error, noCacheEval.Severity);
        Assert.False(Directory.Exists(Path.Combine(noCacheRoot, "cache")));

        // DiskHealthRule does not report Pass when global root probe fails.
        var virtualGlobalRoot = Path.Combine(sandboxRoot, "virtual-global-scoop");
        var partialFailRule = new DiskHealthRule(
            root => string.Equals(root, @"Z:\", StringComparison.OrdinalIgnoreCase)
                ? null
                : new VolumeHealthSnapshot(root, "NTFS", DiskHealthRule.MinimumFreeSpaceBytes * 2),
            path => path.Contains("virtual-global-scoop", StringComparison.OrdinalIgnoreCase) ? @"Z:\" : @"C:\");
        var partialFailRes = await partialFailRule.EvaluateAsync(
            emptyContext with { Roots = new ScoopRootResolution(scoopUser, ScoopRootSource.CustomSetting, true, virtualGlobalRoot, true) },
            ct);
        Assert.Equal(CheckupSeverity.Warning, partialFailRes.Severity);

        // Force BaselineExtrasBucketRule.ApplyFixAsync command failure (missing script -> ValidationFailed and exit!=0 -> GeneralError).
        var noScriptSettings = new WinRackSettings { CustomScoopRoot = Path.Combine(sandboxRoot, "missing-script-dir") };
        Directory.CreateDirectory(noScriptSettings.CustomScoopRoot);
        var failingBucketContext = emptyContext with
        {
            Roots = new ScoopRootResolution(noScriptSettings.CustomScoopRoot, ScoopRootSource.CustomSetting, true, null, false),
            Settings = noScriptSettings,
        };
        Assert.True((await extrasRule.ApplyFixAsync(failingBucketContext, ct)).IsFailure);

        // Failing bucket add exit code via custom scoop.ps1 returning exit 2.
        var errRoot = Path.Combine(sandboxRoot, "err-bucket-root");
        var errBin = Path.Combine(errRoot, "apps", "scoop", "current", "bin");
        Directory.CreateDirectory(errBin);
        await File.WriteAllTextAsync(Path.Combine(errBin, "scoop.ps1"), "[Console]::Error.WriteLine('bucket add err')\nexit 2\n", ct);
        var errCtx = emptyContext with
        {
            Roots = new ScoopRootResolution(errRoot, ScoopRootSource.CustomSetting, true, null, false),
            Settings = new WinRackSettings { CustomScoopRoot = errRoot },
        };
        Assert.True((await extrasRule.ApplyFixAsync(errCtx, ct)).IsFailure);
        Assert.True((await new BaselineAria2Rule(workingExecutor, configStore).ApplyFixAsync(errCtx, ct)).IsFailure);
        Assert.True((await new BaselineExtractToolsRule(workingExecutor, configStore).ApplyFixAsync(errCtx, ct)).IsFailure);

        // CoreToolsRule: missing roots w/ and w/o git.exe, missing git Error, and blocked cache file Error.
        var noGitRule = new CoreToolsRule(_ => @"\\unc\ignored;relative\path");
        Assert.Equal(CheckupSeverity.Warning, (await noGitRule.EvaluateAsync(emptyContext, ct)).Severity);

        var gitDir = Path.Combine(sandboxRoot, "git-bin");
        Directory.CreateDirectory(gitDir);
        await File.WriteAllTextAsync(Path.Combine(gitDir, "git.exe"), string.Empty, ct);
        var withGitRule = new CoreToolsRule(k => string.Equals(k, "PATH", StringComparison.OrdinalIgnoreCase) ? gitDir : null);
        Assert.Equal(CheckupSeverity.Info, (await withGitRule.EvaluateAsync(emptyContext, ct)).Severity);
        Assert.True((await noGitRule.ApplyFixAsync(emptyContext, ct)).IsFailure);

        var blockedCacheRoot = Path.Combine(sandboxRoot, "blocked-cache-scoop");
        Directory.CreateDirectory(blockedCacheRoot);
        await File.WriteAllTextAsync(Path.Combine(blockedCacheRoot, "cache"), "lock-blocker", ct);
        var blockedCacheCtx = emptyContext with
        {
            Roots = new ScoopRootResolution(blockedCacheRoot, ScoopRootSource.CustomSetting, true, null, false),
        };
        var blockedRes = await noGitRule.EvaluateAsync(blockedCacheCtx, ct);
        Assert.Equal(CheckupSeverity.Error, blockedRes.Severity);

        var healthyCacheRoot = Path.Combine(sandboxRoot, "healthy-cache-scoop");
        Directory.CreateDirectory(Path.Combine(healthyCacheRoot, "cache"));
        var missingGitCtx = emptyContext with
        {
            Roots = new ScoopRootResolution(healthyCacheRoot, ScoopRootSource.CustomSetting, true, null, false),
        };
        var missingGitRes = await noGitRule.EvaluateAsync(missingGitCtx, ct);
        Assert.Equal(CheckupSeverity.Error, missingGitRes.Severity);

        // Elevation failure paths and read-only HKLM probing in CheckupRuleHelpers via BaselineLongPathsRule & BaselineDeveloperModeRule.
        var failResultHelper = new FailingElevationHelper(() => WinRackResult.Fail<ElevatedActionResponse>(WinRackErrorCode.ElevationDenied, "Cancelled"));
        var deniedResponseHelper = new FailingElevationHelper(() => WinRackResult.Ok(new ElevatedActionResponse(Success: false, WinRackErrorCode.GeneralError, "Denied https://u:p@h")));
        var nullDetailHelper = new FailingElevationHelper(() => WinRackResult.Ok(new ElevatedActionResponse(Success: false, WinRackErrorCode.None, Detail: null)));

        var longPathsContext = emptyContext with { Roots = new ScoopRootResolution(scoopUser, ScoopRootSource.EnvironmentVariable, true, null, false) };
        Assert.True((await new BaselineLongPathsRule(failResultHelper, null, () => null).ApplyFixAsync(longPathsContext, ct)).IsFailure);
        Assert.True((await new BaselineLongPathsRule(deniedResponseHelper, journal, () => 0).ApplyFixAsync(longPathsContext, ct)).IsFailure);
        Assert.True((await new BaselineLongPathsRule(nullDetailHelper, null, () => 0).ApplyFixAsync(longPathsContext, ct)).IsFailure);

        // Unsupported/unreadable HKLM value kind prevents autofix instead of treating state as missing.
        var unreadableLongPaths = new BaselineLongPathsRule(failResultHelper, null, () => new HklmDwordReadResult(RegistryDwordReadStatus.UnsupportedOrUnreadable, null));
        var unreadableEval = await unreadableLongPaths.EvaluateAsync(corruptConfigContext, ct);
        Assert.Equal(CheckupSeverity.Warning, unreadableEval.Severity);
        Assert.False(unreadableEval.CanAutoFix);
        Assert.True((await unreadableLongPaths.ApplyFixAsync(corruptConfigContext, ct)).IsFailure);

        var hklmLongPaths = await new BaselineLongPathsRule(failResultHelper).EvaluateAsync(longPathsContext, ct);
        Assert.Equal(BaselineLongPathsRule.CanonicalRuleId, hklmLongPaths.RuleId);
        var hklmDevMode = await new BaselineDeveloperModeRule(failResultHelper).EvaluateAsync(longPathsContext, ct);
        Assert.Equal(BaselineDeveloperModeRule.CanonicalRuleId, hklmDevMode.RuleId);

        // PowerShellVersionRule: pwsh failure, unparseable output, below-minimum version, and ApplyFixAsync validation error.
        var pwshDir = Path.Combine(sandboxRoot, "pwsh-bin");
        Directory.CreateDirectory(pwshDir);
        await File.WriteAllTextAsync(Path.Combine(pwshDir, "pwsh.exe"), string.Empty, ct);

        var failingPsRule = new PowerShellVersionRule(
            new StubProcessRunner(_ => WinRackResult.Ok(new ProcessExecutionResult(1, string.Empty, "boom", TimeSpan.FromMilliseconds(1)))),
            k => string.Equals(k, "PATH", StringComparison.OrdinalIgnoreCase) ? pwshDir : null);
        Assert.Equal(CheckupSeverity.Error, (await failingPsRule.EvaluateAsync(emptyContext, ct)).Severity);

        var unparseablePsRule = new PowerShellVersionRule(
            new StubProcessRunner(_ => WinRackResult.Ok(new ProcessExecutionResult(0, "bad-output", string.Empty, TimeSpan.FromMilliseconds(1)))),
            k => string.Equals(k, "PATH", StringComparison.OrdinalIgnoreCase) ? pwshDir : null);
        Assert.Equal(CheckupSeverity.Warning, (await unparseablePsRule.EvaluateAsync(emptyContext, ct)).Severity);

        var oldPwshRule = new PowerShellVersionRule(
            new StubProcessRunner(_ => WinRackResult.Ok(new ProcessExecutionResult(0, "PowerShell 7.0.0", string.Empty, TimeSpan.FromMilliseconds(1)))),
            k => string.Equals(k, "PATH", StringComparison.OrdinalIgnoreCase) ? pwshDir : null);
        Assert.Equal(CheckupSeverity.Warning, (await oldPwshRule.EvaluateAsync(emptyContext, ct)).Severity);
        Assert.True((await oldPwshRule.ApplyFixAsync(emptyContext, ct)).IsFailure);

        // CheckupEngine unknown rule handling and external checkup failure notice surfacing.
        Assert.True((await engine.ApplyFixAsync("nonexistent.rule", ct)).IsFailure);
        Assert.True((await engine.SetRuleDismissedAsync("nonexistent.rule", true, ct)).IsFailure);

        using var extSandbox = new IsolatedWinRackSandbox();
        var extPaths = extSandbox.CreatePathProvider();
        extPaths.EnsureDirectoriesExist();
        var extResolver = new ScoopPathResolver(
            k => string.Equals(k, "SCOOP", StringComparison.OrdinalIgnoreCase) ? scoopUser : null,
            sandboxRoot,
            sandboxRoot);
        var extLocks = new FileCrossProcessLockManager(extPaths, ProcessRole.Gui, timeProvider);
        var brokenExecAdapter = new ScoopPowerShellAdapter(
            new ScoopPathResolver(
                k => string.Equals(k, "SCOOP", StringComparison.OrdinalIgnoreCase) ? errRoot : null,
                Path.Combine(sandboxRoot, "missing-prof"),
                sandboxRoot),
            new StubProcessRunner(_ => WinRackResult.Fail<ProcessExecutionResult>(WinRackErrorCode.ProcessTimeout, "probe timed out")),
            extLocks);
        var failingExtEngine = new CheckupEngine(
            [new CoreToolsRule(_ => null)],
            extResolver,
            new ScoopScanner(extResolver, new CatalogIndexStore(extPaths, timeProvider: timeProvider), timeProvider),
            configStore,
            new WinRackSettingsStore(extPaths, extLocks, AtomicFileWriter.Default, null, timeProvider),
            extPaths,
            brokenExecAdapter,
            timeProvider);
        var extFailReport = await failingExtEngine.RunAsync(includeExternalScoopCheckup: true, cancellationToken: ct);
        Assert.True(extFailReport.TryGetSuccess(out var extReportVal));
        var extNotice = Assert.Single(extReportVal.ExternalCheckupNotices);
        Assert.Equal(CheckupSeverity.Warning, extNotice.Severity);
        Assert.Contains("ProcessTimeout", extNotice.Message, StringComparison.Ordinal);
    }
}
