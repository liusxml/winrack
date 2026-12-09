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
    public async Task VfoxPathResolverFollowsFourTierHomePriorityAndValidatesSemVer()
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

        // Tier 3 (.vfox) wins over .version-fox and flags dual presence without modifying disk.
        var bothResult = resolver.ResolvePaths();
        Assert.True(bothResult.TryGetSuccess(out var bothInfo));
        Assert.Equal(dotVfox, bothInfo.VfoxHome);
        Assert.Equal(VfoxHomeSource.DefaultDotVfox, bothInfo.HomeSource);
        Assert.True(bothInfo.HasBothDotVfoxAndLegacyHome);
        Assert.Null(bothInfo.ExecutablePath);

        // Tier 4 fallback when .vfox is absent.
        Directory.Delete(dotVfox);
        var legacyResult = resolver.ResolvePaths();
        Assert.True(legacyResult.TryGetSuccess(out var legacyInfo));
        Assert.Equal(legacyHome, legacyInfo.VfoxHome);
        Assert.Equal(VfoxHomeSource.LegacyDotVersionFox, legacyInfo.HomeSource);
        Assert.False(legacyInfo.HasBothDotVfoxAndLegacyHome);

        // Missing executable check via ResolveVerifiedAsync -> VfoxNotFound.
        var notFound = await resolver.ResolveVerifiedAsync(cancellationToken: ct);
        Assert.True(notFound.TryGetFailure(out var notFoundFailure));
        Assert.Equal(WinRackErrorCode.VfoxNotFound, notFoundFailure.Code);

        // Tier 2: VFOX_HOME + Scoop shims discovery + version < 1.1.0 rejected.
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

        // Scoop current takes precedence over Scoop shims and reports IsScoopManaged=true.
        var scoopCurrentDir = Path.Combine(scoopAppDir, "current");
        Directory.CreateDirectory(scoopCurrentDir);
        WriteVfoxCmd(Path.Combine(scoopCurrentDir, "vfox.cmd"), versionOutput: "vfox version 1.1.0");

        var verifiedResult = await resolver.ResolveVerifiedAsync(cancellationToken: ct);
        Assert.True(verifiedResult.TryGetSuccess(out var verifiedInfo));
        Assert.Equal(envHome, verifiedInfo.VfoxHome);
        Assert.Equal(VfoxHomeSource.EnvironmentVariable, verifiedInfo.HomeSource);
        Assert.Equal(VfoxExecutableSource.ScoopCurrent, verifiedInfo.ExecutableSource);
        Assert.True(verifiedInfo.IsScoopManaged);
        Assert.True(verifiedInfo.IsVersionSupported);
        Assert.Equal(new VfoxSemVer(1, 1, 0), verifiedInfo.Version);

        // Tier 1: customVfoxHome in WinRackSettings overrides VFOX_HOME, and unsafe UNC is rejected.
        var customExe = Path.Combine(customHome, "vfox.cmd");
        WriteVfoxCmd(customExe, versionOutput: "vfox 1.2.3-beta.1");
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
    public void VfoxSemVerParsesAndComparesCorrectly()
    {
        Assert.True(VfoxSemVer.TryParse("vfox version 1.1.0", out var v110));
        Assert.NotNull(v110);
        Assert.True(v110.IsSupported);
        Assert.Equal("1.1.0", v110.ToString());

        Assert.True(VfoxSemVer.TryParse("v1.0.9-rc1", out var v109));
        Assert.NotNull(v109);
        Assert.False(v109.IsSupported);
        Assert.Equal("1.0.9-rc1", v109.ToString());

        Assert.True(VfoxSemVer.TryParse("1.1.0-alpha.1", out var v110Pre));
        Assert.True(VfoxSemVer.TryParse("1.1.0-beta.1", out var v110Beta));
        Assert.NotNull(v110Pre);
        Assert.NotNull(v110Beta);

        Assert.True(v110 > v109);
        Assert.True(v110 >= v109);
        Assert.True(v109 < v110);
        Assert.True(v109 <= v110);
        Assert.True(v110 > v110Pre);
        Assert.True(v110Pre < v110);
        Assert.True(v110Pre < v110Beta);
        Assert.True(v110 >= new VfoxSemVer(1, 1, 0));
        Assert.True(v110 <= new VfoxSemVer(1, 1, 0));
        Assert.False(VfoxSemVer.TryParse("no version here", out _));
        Assert.False(VfoxSemVer.TryParse(null, out _));
    }

    [Fact]
    public async Task VfoxCommandRunnerEnforcesLockOrderBroadcastPostLockAndRedactsAuditAndDevMode()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var ct = TestContext.Current.CancellationToken;
        var harness = CreateHarness(sandbox, ct);
        WriteVfoxCmd(harness.VfoxExePath, versionOutput: "vfox version 1.1.0");

        var broadcastCalledWithReleasedLock = false;
        var runOk = await harness.CommandRunner.RunWriteAsync(
            "vfox.test.write",
            ["use", "-g", "nodejs@20.11.0"],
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

        Assert.True(runOk.TryGetSuccess(out var result));
        Assert.True(result.EnvironmentBroadcastSucceeded);
        Assert.True(broadcastCalledWithReleasedLock);

        // Simulate generic failure containing a secret URL -> GeneralError with redacted detail.
        WriteVfoxCmd(
            harness.VfoxExePath,
            versionOutput: "vfox version 1.1.0",
            errorText: "failed connecting to http://bob:TopSecret99@proxy.local:8080",
            exitCodeOnCommands: 2);

        var genericFail = await harness.CommandRunner.RunReadAsync(["doctor", "--json"], cancellationToken: ct);
        Assert.True(genericFail.TryGetFailure(out var genericFailure));
        Assert.Equal(WinRackErrorCode.GeneralError, genericFailure.Code);
        Assert.DoesNotContain("TopSecret99", genericFailure.Detail, StringComparison.Ordinal);

        // Simulate Developer Mode symlink privilege error (0x80070522).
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

        // Lock busy contention test via isolated execution flow (mirrors cross-process/cross-worker lock ownership).
        var outerLease = await harness.LockManager.AcquireAsync(LockDomain.Vfox, "outer.hold", TimeSpan.FromSeconds(5), ct);
        Assert.True(outerLease.TryGetSuccess(out var held));
        await using (held)
        {
            var busyLockManager = new FileCrossProcessLockManager(sandbox.CreatePathProvider(), ProcessRole.Cli);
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
                    () => busyRunner.RunWriteAsync("vfox.test.busy", ["list"], cancellationToken: ct).AsTask(),
                    ct);
            }

            var busyRes = await busyTask;
            Assert.True(busyRes.TryGetFailure(out var busyFailure));
            Assert.Equal(WinRackErrorCode.LockBusy, busyFailure.Code);
        }

        var auditRead = await harness.AuditLogWriter.ReadMergedAsync(cancellationToken: ct);
        Assert.True(auditRead.TryGetSuccess(out var auditEntries));
        Assert.Equal(2, auditEntries.Count);
        Assert.Contains(auditEntries, static e => e.Operation == "vfox.test.write" && e.Outcome == AuditOutcome.Success);
        Assert.Contains(auditEntries, static e => e.Operation == "vfox.test.devmode" && e.ErrorCode == WinRackErrorCode.DeveloperModeDisabled);

        Assert.False(VfoxCommandRunner.TryValidateIdentifier("-bad", out _));
        Assert.False(VfoxCommandRunner.TryValidateIdentifier("bad name", out _));
        Assert.False(VfoxCommandRunner.TryValidateToken("bad\nline", out _));
        Assert.False(VfoxCommandRunner.TryValidateToken(null, out _));
    }

    [Fact]
    public async Task VfoxServiceHandlesLifecycleGlobalBroadcastDoctorDriftAdoptAndLinking()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var ct = TestContext.Current.CancellationToken;
        var externalNodeDir = Path.Combine(sandbox.RootDirectory, "external-node");
        Directory.CreateDirectory(externalNodeDir);

        var harness = CreateHarness(sandbox, ct);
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

        WriteFixture(harness.FixturesDir, "list.txt",
            "nodejs:\n" +
            "  \u001b[32m-> 20.11.0\u001b[0m (global)\n" +
            "  18.20.4\n" +
            "python:\n" +
            "  3.12.2 (linked)\n");
        WriteFixture(harness.FixturesDir, "current.txt", "python 3.12.2\n");
        WriteFixture(harness.FixturesDir, "available.txt",
            "NAME | CATEGORY | URL\n" +
            "nodejs | runtime | https://github.com/version-fox/vfox-nodejs (installed)\n" +
            "flutter | mobile | https://github.com/version-fox/vfox-flutter\n");
        WriteFixture(harness.FixturesDir, "search.txt", "22.12.0, 20.11.0, 18.20.4\n");
        WriteFixture(harness.FixturesDir, "alias.txt",
            "nodejs | lts | 20.11.0\n" +
            "nodejs | work | 22.12.0\n");
        WriteFixture(harness.FixturesDir, "linkdetect.txt", $"nodejs 20.10.0 {externalNodeDir}\n");
        WriteFixture(
            harness.FixturesDir,
            "doctor.txt",
            """
            {
              "healthy": false,
              "issues": [
                {
                  "code": "sdk.drift",
                  "severity": "warning",
                  "message": "Flutter SDK files modified in place; run vfox install --reinstall flutter@3.24.0",
                  "sdkName": "flutter",
                  "version": "3.24.0",
                  "suggestedAction": "vfox install --reinstall flutter@3.24.0"
                },
                {
                  "code": "sdk.receipt.missing",
                  "severity": "warning",
                  "message": "Run vfox doctor --adopt to adopt pre-receipt SDK installs"
                }
              ]
            }
            """);

        WriteDispatchVfoxCmd(harness.VfoxExePath, harness.FixturesDir, harness.ArgsLogPath);

        var envProbe = await service.ProbeEnvironmentAsync(ct);
        Assert.True(envProbe.TryGetSuccess(out var envInfo));
        Assert.True(envInfo.IsVersionSupported);

        var installed = await service.ListInstalledSdksAsync(ct);
        Assert.True(installed.TryGetSuccess(out var sdks));
        Assert.Equal(2, sdks.Count);
        var nodeSdk = Assert.Single(sdks, static s => s.SdkName == "nodejs");
        Assert.Equal("20.11.0", nodeSdk.ActiveGlobalVersion);
        var pythonSdk = Assert.Single(sdks, static s => s.SdkName == "python");
        Assert.Equal("3.12.2", pythonSdk.ActiveGlobalVersion);
        Assert.True(pythonSdk.Versions[0].IsLinkedExternal);

        var avail = await service.ListAvailablePluginsAsync(ct);
        Assert.True(avail.TryGetSuccess(out var plugins));
        Assert.Equal(2, plugins.Count);
        Assert.True(plugins[0].IsInstalled);
        Assert.Equal("https://github.com/version-fox/vfox-nodejs", plugins[0].SourceUrl);

        var versions = await service.SearchVersionsAsync("nodejs", ct);
        Assert.True(versions.TryGetSuccess(out var verList));
        Assert.Equal(["22.12.0", "20.11.0", "18.20.4"], verList);

        var doctorRes = await service.RunDoctorAsync(ct);
        Assert.True(doctorRes.TryGetSuccess(out var report));
        Assert.True(report.ParsedFromJson);
        Assert.False(report.Healthy);
        Assert.Contains(report.Issues, static i => i.IsSdkDrift && i.SdkName == "flutter" && i.Version == "3.24.0");
        Assert.Contains(report.Issues, static i => i.RequiresAdopt);

        // Mutations + WM_SETTINGCHANGE verification.
        Assert.True((await service.AddPluginAsync("nodejs", "https://github.com/version-fox/vfox-nodejs", cancellationToken: ct)).IsSuccess);
        Assert.True((await service.UpdatePluginAsync("nodejs", cancellationToken: ct)).IsSuccess);
        Assert.True((await service.UpdateAllPluginsAsync(cancellationToken: ct)).IsSuccess);
        Assert.True((await service.InstallVersionAsync("flutter", "3.24.0", reinstall: true, cancellationToken: ct)).IsSuccess);
        Assert.True((await service.UseGlobalVersionAsync("nodejs", "20.11.0", cancellationToken: ct)).IsSuccess);
        Assert.True((await service.UnuseGlobalVersionAsync("nodejs", cancellationToken: ct)).IsSuccess);
        Assert.True((await service.SetAliasAsync("nodejs", "lts", "20.11.0", cancellationToken: ct)).IsSuccess);
        Assert.True((await service.UnsetAliasAsync("nodejs", "lts", cancellationToken: ct)).IsSuccess);
        Assert.True((await service.UninstallVersionAsync("nodejs", "18.20.4", cancellationToken: ct)).IsSuccess);
        Assert.True((await service.RemovePluginAsync("nodejs", cancellationToken: ct)).IsSuccess);
        Assert.True((await service.AdoptDoctorReceiptsAsync(cancellationToken: ct)).IsSuccess);

        var detected = await service.DetectExternalSdksAsync(ct);
        Assert.True(detected.TryGetSuccess(out var linkCandidates));
        Assert.Single(linkCandidates);
        Assert.Equal(externalNodeDir, linkCandidates[0].DirectoryPath);

        Assert.True((await service.LinkExternalSdkAsync("nodejs", externalNodeDir, cancellationToken: ct)).IsSuccess);
        Assert.True((await service.LinkExternalSdkAsync("nodejs", @"\\unc\bad", cancellationToken: ct)).IsFailure);

        Assert.Equal(2, broadcastCount);
        Assert.False(lockHeldDuringBroadcast);

        var loggedArgs = await File.ReadAllTextAsync(harness.ArgsLogPath, ct);
        Assert.Contains("add -s https://github.com/version-fox/vfox-nodejs nodejs", loggedArgs, StringComparison.Ordinal);
        Assert.Contains("install --reinstall flutter@3.24.0", loggedArgs, StringComparison.Ordinal);
        Assert.Contains("use -g nodejs@20.11.0", loggedArgs, StringComparison.Ordinal);
        Assert.Contains("unuse -g nodejs", loggedArgs, StringComparison.Ordinal);
        Assert.Contains("doctor --adopt", loggedArgs, StringComparison.Ordinal);

        // Text-fallback vfox doctor parsing & validation rejection branches.
        WriteFixture(
            harness.FixturesDir,
            "doctor.txt",
            "[WARN] sdk.drift detected in flutter; run vfox install --reinstall\n" +
            "[WARN] legacy install missing receipt; run vfox doctor --adopt\n" +
            "[ERROR] shadowed binary on PATH\n" +
            "[OK] registry reachable\n");
        var textDoctor = await service.RunDoctorAsync(ct);
        Assert.True(textDoctor.TryGetSuccess(out var textReport));
        Assert.False(textReport.ParsedFromJson);
        Assert.False(textReport.Healthy);
        Assert.Contains(textReport.Issues, static i => i.IsSdkDrift && i.Severity == VfoxDoctorSeverity.Warning);
        Assert.Contains(textReport.Issues, static i => i.RequiresAdopt);
        Assert.Contains(textReport.Issues, static i => i.Severity == VfoxDoctorSeverity.Error);
        Assert.Contains(textReport.Issues, static i => i.Severity == VfoxDoctorSeverity.Ok);

        Assert.True((await service.SearchVersionsAsync("-bad", ct)).IsFailure);
        Assert.True((await service.AddPluginAsync("nodejs", "ftp://invalid.local/plug", cancellationToken: ct)).IsFailure);
        Assert.True((await service.InstallVersionAsync("bad name", "1.0.0", cancellationToken: ct)).IsFailure);
        Assert.True((await service.UseGlobalVersionAsync("nodejs", "bad\nver", cancellationToken: ct)).IsFailure);
        Assert.True((await service.UnuseGlobalVersionAsync("-bad", cancellationToken: ct)).IsFailure);
        Assert.True((await service.SetAliasAsync("-bad", "lts", "1.0.0", cancellationToken: ct)).IsFailure);
        Assert.True((await service.UnsetAliasAsync("-bad", "lts", cancellationToken: ct)).IsFailure);
    }

    [Fact]
    public async Task VfoxConfigStoreReadsYamlDelegatesCliWritesAndSyncsCredentialProxyWithoutLeaking()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var ct = TestContext.Current.CancellationToken;
        var harness = CreateHarness(sandbox, ct);
        WriteDispatchVfoxCmd(harness.VfoxExePath, harness.FixturesDir, harness.ArgsLogPath);

        // Absent config.yaml -> returns default v1.1.0 document.
        var initialLoad = await harness.ConfigStore.LoadAsync(ct);
        Assert.True(initialLoad.TryGetSuccess(out var initialDoc));
        Assert.False(initialDoc.ConfigFileExists);
        Assert.Equal(VfoxPathMode.Baseline, initialDoc.PathMode);
        Assert.True(initialDoc.LegacyVersionFileEnable);
        Assert.Equal(VfoxLegacyVersionStrategy.LatestInstalled, initialDoc.LegacyVersionFileStrategy);

        // Pre-populate YAML with UTF-8 BOM and comments to verify BOM stripping, VYaml read, and comment preservation.
        const string initialYaml =
            "# Top config comment\n" +
            "storage:\n" +
            "  sdkPath: \"C:\\\\vfox-sdks\"\n" +
            "proxy:\n" +
            "  # Keep proxy note\n" +
            "  enable: false # old proxy toggle\n" +
            "path:\n" +
            "  mode: legacy\n" +
            "  preserve:\n" +
            "    - \"C:\\\\tools\\\\python\"\n" +
            "legacyVersionFile:\n" +
            "  enable: false\n" +
            "  strategy: specified\n" +
            "registry:\n" +
            "  address: https://mirror.example.com/vfox\n" +
            "diagnostics:\n" +
            "  ignore:\n" +
            "    - path.shadowed\n";

        var bomBytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(initialYaml)).ToArray();
        await File.WriteAllBytesAsync(harness.ConfigFilePath, bomBytes, ct);

        var loadedRes = await harness.ConfigStore.LoadAsync(ct);
        Assert.True(loadedRes.TryGetSuccess(out var loaded));
        Assert.True(loaded.ConfigFileExists);
        Assert.Equal(VfoxPathMode.Legacy, loaded.PathMode);
        Assert.False(loaded.LegacyVersionFileEnable);
        Assert.Equal(VfoxLegacyVersionStrategy.Specified, loaded.LegacyVersionFileStrategy);
        Assert.Equal(["C:\\tools\\python"], loaded.PathPreserve);
        Assert.Equal(["path.shadowed"], loaded.DiagnosticsIgnore);
        Assert.Equal("https://mirror.example.com/vfox", loaded.RegistryAddress);

        // Scoop proxy sentinels must be rejected.
        Assert.True((await harness.ConfigStore.SyncProxyAsync(true, "default", ct)).IsFailure);
        Assert.True((await harness.ConfigStore.SetValueAsync("proxy.url", "currentuser", ct)).IsFailure);

        // Non-allowlisted key and non-local sdkPath must fail.
        Assert.True((await harness.ConfigStore.SetValueAsync("unknown.key", "x", ct)).IsFailure);
        Assert.True((await harness.ConfigStore.SetValueAsync("storage.sdkPath", @"\\remote\share", ct)).IsFailure);

        // Non-sensitive setting goes through native `vfox config` and snapshots in ChangeJournal.
        var customSdkDir = Path.Combine(sandbox.RootDirectory, "custom-sdks");
        Assert.True((await harness.ConfigStore.SetValueAsync("storage.sdkPath", customSdkDir, ct)).IsSuccess);
        Assert.True((await harness.ConfigStore.SetValueAsync("legacyVersionFile.enable", "true", ct)).IsSuccess);
        Assert.True((await harness.ConfigStore.SetValueAsync("legacyVersionFile.strategy", "latest_available", ct)).IsSuccess);
        Assert.True((await harness.ConfigStore.SetValueAsync("legacyVersionFile.strategy", "bogus", ct)).IsFailure);
        Assert.True((await harness.ConfigStore.SetValueAsync("path.mode", "bogus", ct)).IsFailure);
        Assert.True((await harness.ConfigStore.SetValueAsync("proxy.enable", "notbool", ct)).IsFailure);
        var setModeRes = await harness.ConfigStore.SetValueAsync("path.mode", "aggressive", ct);
        Assert.True(setModeRes.IsSuccess);
        var argsBeforeSecret = await File.ReadAllTextAsync(harness.ArgsLogPath, ct);
        Assert.Contains("config path.mode aggressive", argsBeforeSecret, StringComparison.Ordinal);

        // Test comment-only and malformed YAML loading + inserting missing proxy section + clearing proxy.
        var tempYamlBackup = await File.ReadAllBytesAsync(harness.ConfigFilePath, ct);
        await File.WriteAllTextAsync(harness.ConfigFilePath, "# only comments\n\n", ct);
        var commentOnlyLoad = await harness.ConfigStore.LoadAsync(ct);
        Assert.True(commentOnlyLoad.TryGetSuccess(out var commentOnlyDoc));
        Assert.True(commentOnlyDoc.ConfigFileExists);

        await File.WriteAllTextAsync(harness.ConfigFilePath, "path: [\n", ct);
        var corruptLoad = await harness.ConfigStore.LoadAsync(ct);
        Assert.True(corruptLoad.TryGetFailure(out var corruptFailure));
        Assert.Equal(WinRackErrorCode.ConfigCorrupted, corruptFailure.Code);

        // Missing proxy section insertion + `proxy: {}` normalization + clearing URL.
        await File.WriteAllTextAsync(harness.ConfigFilePath, "path:\n  mode: baseline\n", ct);
        Assert.True((await harness.ConfigStore.SyncProxyAsync(false, null, ct)).IsSuccess);
        var afterInsert = await File.ReadAllTextAsync(harness.ConfigFilePath, ct);
        Assert.Contains("proxy:\n  enable: false\n  url: \"\"", afterInsert.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);

        await File.WriteAllTextAsync(harness.ConfigFilePath, "proxy: {}\n", ct);
        Assert.True((await harness.ConfigStore.SyncProxyAsync(true, "http://127.0.0.1:8888", ct)).IsSuccess);

        // Restore original commented YAML for credential-bearing proxy test.
        await File.WriteAllBytesAsync(harness.ConfigFilePath, tempYamlBackup, ct);

        // Credential-bearing proxy via SetValueAsync bypasses vfox CLI completely and preserves comments!
        const string secretProxy = "http://alice:S3cr3tPass@127.0.0.1:7890";
        var syncRes = await harness.ConfigStore.SetValueAsync("proxy.url", secretProxy, ct);
        Assert.True(syncRes.TryGetSuccess(out var syncedDoc));
        Assert.Equal(secretProxy, syncedDoc.ProxyUrl);
        Assert.NotNull(syncedDoc.RedactedProxyUrl);
        Assert.DoesNotContain("S3cr3tPass", syncedDoc.RedactedProxyUrl, StringComparison.Ordinal);

        var rawYamlAfter = await File.ReadAllTextAsync(harness.ConfigFilePath, ct);
        Assert.Contains("# Top config comment", rawYamlAfter, StringComparison.Ordinal);
        Assert.Contains("# Keep proxy note", rawYamlAfter, StringComparison.Ordinal);
        Assert.Contains("# old proxy toggle", rawYamlAfter, StringComparison.Ordinal);
        Assert.Contains("url: \"http://alice:S3cr3tPass@127.0.0.1:7890\"", rawYamlAfter, StringComparison.Ordinal);

        // Secret must NEVER appear in vfox CLI args or ChangeJournal snapshot summaries/audit logs.
        var allCliArgs = await File.ReadAllTextAsync(harness.ArgsLogPath, ct);
        Assert.DoesNotContain("S3cr3tPass", allCliArgs, StringComparison.Ordinal);
        Assert.DoesNotContain("proxy.url", allCliArgs, StringComparison.Ordinal);

        var snapshots = await harness.ChangeJournal.ListSnapshotsAsync(ct);
        Assert.True(snapshots.TryGetSuccess(out var snapList));
        Assert.True(snapList.Count >= 2);
        Assert.All(snapList, s =>
        {
            Assert.Equal(ChangeTrigger.VfoxConfig, s.Trigger);
            Assert.DoesNotContain("S3cr3tPass", s.SourceSummary, StringComparison.Ordinal);
        });

        var auditEntries = await harness.AuditLogWriter.ReadMergedAsync(cancellationToken: ct);
        Assert.True(auditEntries.TryGetSuccess(out var logs));
        Assert.DoesNotContain(logs, static e => (e.Target ?? string.Empty).Contains("S3cr3tPass", StringComparison.Ordinal));
    }

    [Fact]
    public async Task VfoxTomlGeneratorInvertsAliasesPreservesCommentsAndSupportsOverwrite()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var ct = TestContext.Current.CancellationToken;
        var projectDir = Path.Combine(sandbox.RootDirectory, "my-app");
        Directory.CreateDirectory(projectDir);

        var harness = CreateHarness(sandbox, ct);
        WriteFixture(harness.FixturesDir, "list.txt",
            "nodejs:\n" +
            "  20.11.0\n" +
            "  22.12.0\n" +
            "python:\n" +
            "  3.12.2\n");
        WriteFixture(harness.FixturesDir, "alias.txt",
            "nodejs | lts | 20.11.0\n");
        WriteDispatchVfoxCmd(harness.VfoxExePath, harness.FixturesDir, harness.ArgsLogPath);

        var vfoxService = new VfoxService(harness.PathResolver, harness.CommandRunner, harness.SettingsStore);
        var generator = new VfoxTomlGenerator(vfoxService);

        var tomlPath = Path.Combine(projectDir, ".vfox.toml");
        const string initialToml =
            "# Header comment\n" +
            "[env]\n" +
            "NODE_ENV = \"development\" # env comment\n\n" +
            "[tools]\n" +
            "# Keep tools header\n" +
            "nodejs = \"18.0.0\" # inline keep\n" +
            "go = \"1.22.0\"\n\n" +
            "[hooks]\n" +
            "pre_install = \"echo hi\"\n";
        await File.WriteAllTextAsync(tomlPath, initialToml, new UTF8Encoding(false), ct);

        // Select alias "lts" -> must invert to exact "20.11.0" cleanly while adding python.
        var mergeResult = await generator.GenerateAsync(
            projectDir,
            [
                new VfoxTomlSelection("nodejs", "lts"),
                new VfoxTomlSelection("python", "3.12.2"),
            ],
            VfoxTomlWriteMode.IncrementalMerge,
            ct);

        Assert.True(mergeResult.TryGetSuccess(out var merged));
        Assert.True(merged.FileExistedBefore);
        Assert.Equal("20.11.0", merged.ResolvedTools["nodejs"]);
        Assert.Equal("3.12.2", merged.ResolvedTools["python"]);
        Assert.DoesNotContain("\"lts\"", merged.Content, StringComparison.Ordinal);
        Assert.Contains("# Header comment", merged.Content, StringComparison.Ordinal);
        Assert.Contains("NODE_ENV = \"development\" # env comment", merged.Content, StringComparison.Ordinal);
        Assert.Contains("nodejs = \"20.11.0\" # inline keep", merged.Content, StringComparison.Ordinal);
        Assert.Contains("go = \"1.22.0\"", merged.Content, StringComparison.Ordinal);
        Assert.Contains("python = \"3.12.2\"", merged.Content, StringComparison.Ordinal);
        Assert.Contains("[hooks]", merged.Content, StringComparison.Ordinal);

        // Unresolved non-version alias must fail cleanly.
        var badAlias = await generator.GenerateAsync(
            projectDir,
            [new VfoxTomlSelection("nodejs", "unknownalias")],
            VfoxTomlWriteMode.IncrementalMerge,
            ct);
        Assert.True(badAlias.TryGetFailure(out var badAliasFailure));
        Assert.Equal(WinRackErrorCode.ValidationFailed, badAliasFailure.Code);

        // Duplicate SDKs and unsafe project path must fail cleanly.
        var dup = await generator.GenerateAsync(
            projectDir,
            [
                new VfoxTomlSelection("nodejs", "20.11.0"),
                new VfoxTomlSelection("nodejs", "22.12.0"),
            ],
            cancellationToken: ct);
        Assert.True(dup.IsFailure);
        Assert.True((await generator.GenerateAsync(@"\\bad\share", [new VfoxTomlSelection("nodejs", "20.11.0")], cancellationToken: ct)).IsFailure);

        // Full overwrite replaces document cleanly.
        var overwriteResult = await generator.GenerateAsync(
            projectDir,
            [new VfoxTomlSelection("nodejs", "lts")],
            VfoxTomlWriteMode.FullOverwrite,
            ct);
        Assert.True(overwriteResult.TryGetSuccess(out var overwritten));
        Assert.DoesNotContain("[env]", overwritten.Content, StringComparison.Ordinal);
        Assert.Contains("nodejs = \"20.11.0\"", overwritten.Content, StringComparison.Ordinal);

        // Incremental merge when `.vfox.toml` exists with `[env]` only (no `[tools]` yet).
        await File.WriteAllTextAsync(tomlPath, "[env]\nFOO = \"bar\"", new UTF8Encoding(false), ct);
        var addToolsSection = await generator.GenerateAsync(
            projectDir,
            [new VfoxTomlSelection("python", "3.12.2")],
            VfoxTomlWriteMode.IncrementalMerge,
            ct);
        Assert.True(addToolsSection.TryGetSuccess(out var addedTools));
        Assert.Contains("[env]\nFOO = \"bar\"", addedTools.Content, StringComparison.Ordinal);
        Assert.Contains("[tools]\npython = \"3.12.2\"", addedTools.Content, StringComparison.Ordinal);

        // Malformed existing `.vfox.toml` triggers ConfigCorrupted.
        await File.WriteAllTextAsync(tomlPath, "[tools\nbad", new UTF8Encoding(false), ct);
        var corruptToml = await generator.GenerateAsync(
            projectDir,
            [new VfoxTomlSelection("nodejs", "20.11.0")],
            VfoxTomlWriteMode.IncrementalMerge,
            ct);
        Assert.True(corruptToml.TryGetFailure(out var corruptTomlFailure));
        Assert.Equal(WinRackErrorCode.ConfigCorrupted, corruptTomlFailure.Code);

        // Brand-new `.vfox.toml` creation & empty batch rejection.
        File.Delete(tomlPath);
        var freshCreation = await generator.GenerateAsync(
            projectDir,
            [new VfoxTomlSelection("nodejs", "20.11.0")],
            VfoxTomlWriteMode.IncrementalMerge,
            ct);
        Assert.True(freshCreation.TryGetSuccess(out var createdFresh));
        Assert.False(createdFresh.FileExistedBefore);
        Assert.True((await generator.GenerateAsync(projectDir, [], cancellationToken: ct)).IsFailure);

        // Incremental merge with root key-value only (no tables yet) and then empty `[tools]` section.
        await File.WriteAllTextAsync(tomlPath, "min_version = \"1.1.0\"", new UTF8Encoding(false), ct);
        var rootKvMerge = await generator.GenerateAsync(
            projectDir,
            [new VfoxTomlSelection("nodejs", "20.11.0")],
            VfoxTomlWriteMode.IncrementalMerge,
            ct);
        Assert.True(rootKvMerge.TryGetSuccess(out var rootKvMerged));
        Assert.Contains("min_version = \"1.1.0\"", rootKvMerged.Content, StringComparison.Ordinal);
        Assert.Contains("[tools]\nnodejs = \"20.11.0\"", rootKvMerged.Content, StringComparison.Ordinal);

        await File.WriteAllTextAsync(tomlPath, "[tools]\n", new UTF8Encoding(false), ct);
        var emptyToolsMerge = await generator.GenerateAsync(
            projectDir,
            [new VfoxTomlSelection("python", "3.12.2")],
            VfoxTomlWriteMode.IncrementalMerge,
            ct);
        Assert.True(emptyToolsMerge.TryGetSuccess(out var emptyToolsMerged));
        Assert.Contains("python = \"3.12.2\"", emptyToolsMerged.Content, StringComparison.Ordinal);
    }

    [Fact]
    public void ShellHookSnippetProviderReturnsReadOnlyGuidanceAndDiWiresVfox()
    {
        var snippets = new ShellHookSnippetProvider();
        var all = snippets.GetSnippets();
        Assert.Equal(3, all.Count);
        Assert.True(snippets.GetSnippet(ShellHookKind.PowerShell).SupportsNativeHook);
        Assert.Contains("vfox activate pwsh", snippets.GetSnippet(ShellHookKind.PowerShell).SnippetCommand, StringComparison.Ordinal);
        Assert.Contains("vfox activate bash", snippets.GetSnippet(ShellHookKind.GitBash).SnippetCommand, StringComparison.Ordinal);
        Assert.False(snippets.GetSnippet(ShellHookKind.Cmd).SupportsNativeHook);
        Assert.Null(snippets.GetSnippet(ShellHookKind.Cmd).SnippetCommand);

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

    private static TestHarness CreateHarness(IsolatedWinRackSandbox sandbox, CancellationToken ct)
    {
        var pathProvider = sandbox.CreatePathProvider();
        pathProvider.EnsureDirectoriesExist();

        var vfoxHome = Path.Combine(sandbox.RootDirectory, "vfox-home");
        var vfoxBinDir = Path.Combine(sandbox.RootDirectory, "vfox-bin");
        var fixturesDir = Path.Combine(vfoxBinDir, "fixtures");
        Directory.CreateDirectory(vfoxHome);
        Directory.CreateDirectory(fixturesDir);

        var envVars = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["VFOX_HOME"] = vfoxHome,
            ["PATH"] = vfoxBinDir,
        };

        var processRunner = new CliWrapProcessRunner(new Win32FreshEnvironmentProvider());
        var lockManager = new FileCrossProcessLockManager(pathProvider, ProcessRole.Gui);
        var auditWriter = new JsonlAuditLogWriter(pathProvider, ProcessRole.Gui);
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

        _ = ct;
        return new TestHarness(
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
            Path.Combine(vfoxHome, "config.yaml"));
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

    private static void WriteDispatchVfoxCmd(string scriptPath, string fixturesDir, string argsLogPath)
    {
        var content = $$"""
            @echo off
            if "%~1"=="--version" (
              echo vfox version 1.1.0
              exit /b 0
            )
            echo %* >> "{{argsLogPath}}"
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
            if "%~1"=="alias" if "%~2"=="list" (
              if exist "{{fixturesDir}}\alias.txt" type "{{fixturesDir}}\alias.txt"
              exit /b 0
            )
            if "%~1"=="link" if "%~2"=="--detect" (
              if exist "{{fixturesDir}}\linkdetect.txt" type "{{fixturesDir}}\linkdetect.txt"
              exit /b 0
            )
            if "%~1"=="doctor" if "%~2"=="--json" (
              if exist "{{fixturesDir}}\doctor.txt" type "{{fixturesDir}}\doctor.txt"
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

    private sealed record TestHarness(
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
        string ConfigFilePath);
}
