using System.Text;
using ChonkyBird.WinRack.Core.DependencyInjection;
using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Orchestration.Proxy;
using ChonkyBird.WinRack.Core.Scoop.Config;
using ChonkyBird.WinRack.Core.Scoop.Paths;
using ChonkyBird.WinRack.Core.Tests.Infrastructure;
using ChonkyBird.WinRack.Core.Vfox.Config;
using ChonkyBird.WinRack.Core.Vfox.Paths;
using ChonkyBird.WinRack.Core.Vfox.Runner;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ChonkyBird.WinRack.Core.Tests.Orchestration;

public sealed class UnifiedProxyServiceTests
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    [Fact]
    public async Task UnifiedProxyServiceAppliesAlignsRedactsReusesAndDisablesAcrossScoopAndVfox()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new IsolatedWinRackSandbox();
        var harness = CreateHarness(sandbox);

        // Initial clean state: both engines detected, disabled, aligned.
        var initialRes = await harness.Service.ReadStateAsync(ct);
        Assert.True(initialRes.TryGetSuccess(out var initial));
        Assert.True(initial.ScoopDetected);
        Assert.True(initial.VfoxDetected);
        Assert.False(initial.ScoopProxyEnabled);
        Assert.False(initial.VfoxProxyEnabled);
        Assert.True(initial.IsAligned);
        Assert.Null(initial.EffectiveEndpointDisplay);

        // Validation guards reject invalid inputs before touching files.
        await AssertValidationFailureAsync(harness.Service, new UnifiedProxyApplyRequest(true, "http://127.0.0.1:7890", false, false), ct);
        await AssertValidationFailureAsync(harness.Service, new UnifiedProxyApplyRequest(true, "none", true, true), ct);
        await AssertValidationFailureAsync(harness.Service, new UnifiedProxyApplyRequest(true, "default", true, true), ct);
        await AssertValidationFailureAsync(harness.Service, new UnifiedProxyApplyRequest(true, "ftp://127.0.0.1:21", true, true), ct);
        await AssertValidationFailureAsync(harness.Service, new UnifiedProxyApplyRequest(true, "not-a-proxy", true, true), ct);
        await AssertValidationFailureAsync(harness.Service, new UnifiedProxyApplyRequest(true, "http://bad host:7890", true, true), ct);
        await AssertValidationFailureAsync(harness.Service, new UnifiedProxyApplyRequest(true, null, true, true), ct);

        // Apply unified HTTP proxy with trailing slash -> Scoop gets bare host:port, vfox gets http://host:port, comments & unknown keys preserved.
        await File.WriteAllTextAsync(
            harness.ScoopConfigPath,
            """{"custom_key":"keep-me","aria2-enabled":true}""",
            Utf8NoBom,
            ct);
        await File.WriteAllTextAsync(
            harness.VfoxConfigPath,
            "# keep header comment\npath:\n  mode: baseline # keep inline\n",
            Utf8NoBom,
            ct);

        var applyHttpRes = await harness.Service.ApplyAsync(
            new UnifiedProxyApplyRequest(true, "HTTP://127.0.0.1:7890/", ApplyToScoop: true, ApplyToVfox: true),
            ct);
        Assert.True(applyHttpRes.TryGetSuccess(out var applyHttp));
        Assert.True(applyHttp.IsFullySucceeded);
        Assert.True(applyHttp.ScoopUpdated);
        Assert.True(applyHttp.VfoxUpdated);
        Assert.True(applyHttp.Snapshot.ScoopProxyEnabled);
        Assert.True(applyHttp.Snapshot.VfoxProxyEnabled);
        Assert.True(applyHttp.Snapshot.IsAligned);
        Assert.Equal("127.0.0.1:7890", applyHttp.Snapshot.ScoopProxyDisplay);
        Assert.Equal("http://127.0.0.1:7890", applyHttp.Snapshot.VfoxProxyDisplay);
        Assert.Equal("http://127.0.0.1:7890", applyHttp.Snapshot.EffectiveEndpointDisplay);

        var scoopJsonAfterHttp = await File.ReadAllTextAsync(harness.ScoopConfigPath, ct);
        Assert.Contains("\"custom_key\": \"keep-me\"", scoopJsonAfterHttp, StringComparison.Ordinal);
        Assert.Contains("\"proxy\": \"127.0.0.1:7890\"", scoopJsonAfterHttp, StringComparison.Ordinal);
        var vfoxYamlAfterHttp = await File.ReadAllTextAsync(harness.VfoxConfigPath, ct);
        Assert.Contains("# keep header comment", vfoxYamlAfterHttp, StringComparison.Ordinal);
        Assert.Contains("# keep inline", vfoxYamlAfterHttp, StringComparison.Ordinal);

        // Apply credential-bearing bare proxy -> both aligned, secrets redacted from snapshot, ChangeJournal, and never in CLI args.
        var applyCredRes = await harness.Service.ApplyAsync(
            new UnifiedProxyApplyRequest(true, "alice:TopSecret123@127.0.0.1:7890", ApplyToScoop: true, ApplyToVfox: true),
            ct);
        Assert.True(applyCredRes.TryGetSuccess(out var applyCred));
        Assert.True(applyCred.IsFullySucceeded);
        Assert.True(applyCred.Snapshot.IsAligned);
        Assert.DoesNotContain("TopSecret123", applyCred.Snapshot.ScoopProxyDisplay ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("TopSecret123", applyCred.Snapshot.VfoxProxyDisplay ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("TopSecret123", applyCred.Snapshot.EffectiveEndpointDisplay ?? string.Empty, StringComparison.Ordinal);

        var snapshotsRes = await harness.ChangeJournal.ListSnapshotsAsync(ct);
        Assert.True(snapshotsRes.TryGetSuccess(out var snapshots));
        Assert.DoesNotContain(snapshots, static s => s.SourceSummary.Contains("TopSecret123", StringComparison.Ordinal));
        Assert.False(File.Exists(harness.VfoxArgsLogPath));

        // Credential mismatch detects out-of-sync even when masked host:port matches.
        await File.WriteAllTextAsync(
            harness.ScoopConfigPath,
            """{"proxy":"alice:DifferentPass@127.0.0.1:7890"}""",
            Utf8NoBom,
            ct);
        var credMismatch = await harness.Service.ReadStateAsync(ct);
        Assert.True(credMismatch.TryGetSuccess(out var credMismatchSnap));
        Assert.False(credMismatchSnap.IsAligned);

        // Apply SOCKS5 and IPv6 endpoints cleanly.
        var socksRes = await harness.Service.ApplyAsync(
            new UnifiedProxyApplyRequest(true, "socks5://127.0.0.1:1080", ApplyToScoop: true, ApplyToVfox: true),
            ct);
        Assert.True(socksRes.TryGetSuccess(out var socksApply));
        Assert.True(socksApply.IsFullySucceeded);
        Assert.True(socksApply.Snapshot.IsAligned);
        Assert.Equal("socks5://127.0.0.1:1080", socksApply.Snapshot.ScoopProxyDisplay);
        Assert.Equal("socks5://127.0.0.1:1080", socksApply.Snapshot.VfoxProxyDisplay);

        var ipv6Res = await harness.Service.ApplyAsync(
            new UnifiedProxyApplyRequest(true, "[::1]:7890", ApplyToScoop: true, ApplyToVfox: true),
            ct);
        Assert.True(ipv6Res.TryGetSuccess(out var ipv6Apply));
        Assert.True(ipv6Apply.IsFullySucceeded);
        Assert.True(ipv6Apply.Snapshot.IsAligned);
        Assert.Equal("[::1]:7890", ipv6Apply.Snapshot.ScoopProxyDisplay);
        Assert.Equal("http://[::1]:7890", ipv6Apply.Snapshot.VfoxProxyDisplay);

        // Scoop-only sentinel ('default') succeeds when vfox is not targeted, and reports ScoopUsesSystemSentinel & !IsAligned.
        var sentinelRes = await harness.Service.ApplyAsync(
            new UnifiedProxyApplyRequest(true, "DEFAULT", ApplyToScoop: true, ApplyToVfox: false),
            ct);
        Assert.True(sentinelRes.TryGetSuccess(out var sentinelApply));
        Assert.True(sentinelApply.IsFullySucceeded);
        Assert.True(sentinelApply.ScoopUpdated);
        Assert.False(sentinelApply.VfoxUpdated);
        Assert.True(sentinelApply.Snapshot.ScoopUsesSystemSentinel);
        Assert.Equal("default", sentinelApply.Snapshot.ScoopProxyDisplay);
        Assert.False(sentinelApply.Snapshot.IsAligned);

        // Disable both while preserving vfox saved URL -> aligned disabled, vfox URL remains displayable.
        var disablePreserveRes = await harness.Service.ApplyAsync(
            new UnifiedProxyApplyRequest(false, null, ApplyToScoop: true, ApplyToVfox: true, ClearSavedUrl: false),
            ct);
        Assert.True(disablePreserveRes.TryGetSuccess(out var disablePreserve));
        Assert.True(disablePreserve.IsFullySucceeded);
        Assert.False(disablePreserve.Snapshot.ScoopProxyEnabled);
        Assert.False(disablePreserve.Snapshot.VfoxProxyEnabled);
        Assert.True(disablePreserve.Snapshot.IsAligned);
        Assert.Equal("http://[::1]:7890", disablePreserve.Snapshot.VfoxProxyDisplay);

        // Re-enable both with blank ProxyUrl -> reuses saved vfox URL across both Scoop and vfox!
        var reenableRes = await harness.Service.ApplyAsync(
            new UnifiedProxyApplyRequest(true, null, ApplyToScoop: true, ApplyToVfox: true),
            ct);
        Assert.True(reenableRes.TryGetSuccess(out var reenable));
        Assert.True(reenable.IsFullySucceeded);
        Assert.True(reenable.ScoopUpdated);
        Assert.True(reenable.VfoxUpdated);
        Assert.True(reenable.Snapshot.ScoopProxyEnabled);
        Assert.True(reenable.Snapshot.VfoxProxyEnabled);
        Assert.True(reenable.Snapshot.IsAligned);

        // Disable & clear saved URL -> wipes vfox proxy.url and removes Scoop proxy.
        var disableClearRes = await harness.Service.ApplyAsync(
            new UnifiedProxyApplyRequest(false, null, ApplyToScoop: true, ApplyToVfox: true, ClearSavedUrl: true),
            ct);
        Assert.True(disableClearRes.TryGetSuccess(out var disableClear));
        Assert.True(disableClear.IsFullySucceeded);
        Assert.Null(disableClear.Snapshot.ScoopProxyDisplay);
        Assert.Null(disableClear.Snapshot.VfoxProxyDisplay);
        Assert.Null(disableClear.Snapshot.EffectiveEndpointDisplay);

        // Reuse existing Scoop endpoint when enabling vfox with blank URL.
        await File.WriteAllTextAsync(harness.ScoopConfigPath, """{"proxy":"127.0.0.1:7892"}""", Utf8NoBom, ct);
        var reuseScoopRes = await harness.Service.ApplyAsync(
            new UnifiedProxyApplyRequest(true, null, ApplyToScoop: false, ApplyToVfox: true),
            ct);
        Assert.True(reuseScoopRes.TryGetSuccess(out var reuseScoop));
        Assert.True(reuseScoop.IsFullySucceeded);
        Assert.False(reuseScoop.ScoopUpdated);
        Assert.True(reuseScoop.VfoxUpdated);
        Assert.True(reuseScoop.Snapshot.IsAligned);
        Assert.Equal("http://127.0.0.1:7892", reuseScoop.Snapshot.VfoxProxyDisplay);
    }

    [Fact]
    public async Task UnifiedProxyServiceSurfacesPartialFailureAndResolvesFromDi()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new IsolatedWinRackSandbox();
        var harness = CreateHarness(sandbox);

        // Corrupt Scoop config.json: ReadState fails with ConfigCorrupted, while explicit Apply updates vfox and surfaces ScoopFailure.
        await File.WriteAllTextAsync(harness.ScoopConfigPath, "{ invalid json", Utf8NoBom, ct);

        var corruptedRead = await harness.Service.ReadStateAsync(ct);
        Assert.True(corruptedRead.TryGetFailure(out var readFailure));
        Assert.Equal(WinRackErrorCode.ConfigCorrupted, readFailure.Code);

        var partialApplyRes = await harness.Service.ApplyAsync(
            new UnifiedProxyApplyRequest(true, "http://127.0.0.1:7890", ApplyToScoop: true, ApplyToVfox: true),
            ct);
        Assert.True(partialApplyRes.TryGetSuccess(out var partialApply));
        Assert.False(partialApply.IsFullySucceeded);
        Assert.False(partialApply.ScoopUpdated);
        Assert.True(partialApply.VfoxUpdated);
        Assert.NotNull(partialApply.ScoopFailure);
        Assert.Equal(WinRackErrorCode.ConfigCorrupted, partialApply.ScoopFailure.Value.Code);
        Assert.Null(partialApply.VfoxFailure);

        // Verify DI registration resolves IUnifiedProxyService cleanly.
        var services = new ServiceCollection();
        services
            .AddWinRackCoreFoundation(ProcessRole.Gui)
            .AddWinRackCoreScoop()
            .AddWinRackCoreLauncher()
            .AddWinRackCoreVfox()
            .AddWinRackCoreOrchestration();
        using var provider = services.BuildServiceProvider();
        Assert.IsType<UnifiedProxyService>(provider.GetRequiredService<IUnifiedProxyService>());
    }

    private static async Task AssertValidationFailureAsync(
        UnifiedProxyService service,
        UnifiedProxyApplyRequest request,
        CancellationToken ct)
    {
        var result = await service.ApplyAsync(request, ct);
        Assert.True(result.TryGetFailure(out var failure));
        Assert.Equal(WinRackErrorCode.ValidationFailed, failure.Code);
    }

    private static ProxyTestHarness CreateHarness(IsolatedWinRackSandbox sandbox)
    {
        var paths = sandbox.CreatePathProvider(allowCustomHome: true);
        paths.EnsureDirectoriesExist();

        var scoopUserRoot = Path.Combine(sandbox.RootDirectory, "scoop-user");
        Directory.CreateDirectory(Path.Combine(scoopUserRoot, "apps", "scoop", "current"));
        var scoopConfigDir = Path.Combine(sandbox.UserProfileDirectory, ".config", "scoop");
        Directory.CreateDirectory(scoopConfigDir);
        var scoopConfigPath = Path.Combine(scoopConfigDir, "config.json");

        var vfoxHome = Path.Combine(sandbox.UserProfileDirectory, ".vfox");
        Directory.CreateDirectory(vfoxHome);
        var vfoxConfigPath = Path.Combine(vfoxHome, "config.yaml");

        var vfoxBinDir = Path.Combine(sandbox.RootDirectory, "vfox-bin");
        Directory.CreateDirectory(vfoxBinDir);
        var vfoxArgsLogPath = Path.Combine(vfoxBinDir, "args.log");
        var vfoxCmdPath = Path.Combine(vfoxBinDir, "vfox.cmd");
        var vfoxScript = $"@echo off\necho %* >> \"{vfoxArgsLogPath}\"\nexit /b 0\n";
        File.WriteAllText(vfoxCmdPath, vfoxScript, Utf8NoBom);

        var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["SCOOP"] = scoopUserRoot,
            ["USERPROFILE"] = sandbox.UserProfileDirectory,
            ["XDG_CONFIG_HOME"] = Path.Combine(sandbox.UserProfileDirectory, ".config"),
            ["PATH"] = vfoxBinDir,
        };

        string? ReadEnv(string name) => env.TryGetValue(name, out var val) ? val : null;

        var lockManager = new FileCrossProcessLockManager(paths, ProcessRole.Gui, sandbox.TimeProvider);
        var changeJournal = new FileChangeJournal(paths, AtomicFileWriter.Default, sandbox.TimeProvider, lockManager: lockManager);
        var settingsStore = new WinRackSettingsStore(paths, lockManager, AtomicFileWriter.Default, changeJournal, sandbox.TimeProvider);
        var processRunner = new CliWrapProcessRunner(new StaticFreshEnvProvider(env), sandbox.TimeProvider);

        var scoopPathResolver = new ScoopPathResolver(ReadEnv, sandbox.UserProfileDirectory, sandbox.RootDirectory);
        var scoopConfigStore = new ScoopConfigStore(scoopPathResolver, lockManager, AtomicFileWriter.Default, changeJournal);

        var vfoxPathResolver = new VfoxPathResolver(
            processRunner,
            environmentVariableReader: ReadEnv,
            userProfileDirectory: sandbox.UserProfileDirectory,
            executableFileName: "vfox.cmd",
            useFreshEnvironment: false);
        var vfoxRunner = new VfoxCommandRunner(
            vfoxPathResolver,
            processRunner,
            lockManager,
            settingsStore,
            timeProvider: sandbox.TimeProvider,
            useFreshEnvironment: false);
        var vfoxConfigStore = new VfoxConfigStore(
            vfoxPathResolver,
            vfoxRunner,
            lockManager,
            AtomicFileWriter.Default,
            settingsStore,
            changeJournal,
            timeProvider: sandbox.TimeProvider);

        var service = new UnifiedProxyService(
            scoopPathResolver,
            scoopConfigStore,
            vfoxPathResolver,
            vfoxConfigStore,
            settingsStore);

        return new ProxyTestHarness(service, changeJournal, scoopConfigPath, vfoxConfigPath, vfoxArgsLogPath);
    }

    private sealed class StaticFreshEnvProvider(IReadOnlyDictionary<string, string?> env) : IFreshEnvironmentProvider
    {
        public IReadOnlyDictionary<string, string> GetFreshEnvironment()
            => env.Where(static kv => kv.Value is not null)
                  .ToDictionary(static kv => kv.Key, static kv => kv.Value!, StringComparer.OrdinalIgnoreCase);

        public IReadOnlyDictionary<string, string?> BuildChildEnvironmentOverrides() => env;
    }

    private sealed record ProxyTestHarness(
        UnifiedProxyService Service,
        FileChangeJournal ChangeJournal,
        string ScoopConfigPath,
        string VfoxConfigPath,
        string VfoxArgsLogPath);
}
