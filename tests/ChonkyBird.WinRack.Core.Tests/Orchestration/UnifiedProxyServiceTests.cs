using System.Text;
using ChonkyBird.WinRack.Core.DependencyInjection;
using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Interop;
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

    [Fact]
    public async Task SaveAndSyncSupportsThreeModesDpapiStorageLockOrderSocksWarningAndSingleDomainSync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new IsolatedWinRackSandbox();
        var lockOrder = new List<LockDomain>();
        var harness = CreateHarness(sandbox, lockOrder);

        // Save custom credential-bearing HTTP proxy -> Settings -> Scoop -> Vfox lock order, DPAPI ciphertext only in settings.json.
        var customSaveRes = await harness.Service.SaveAndSyncAsync(
            new UnifiedProxySaveRequest(
                WinRackProxyMode.Custom,
                "http://alice:TopSecret99@127.0.0.1:7890/",
                SyncToScoop: true,
                SyncToVfox: true),
            ct);
        Assert.True(customSaveRes.TryGetSuccess(out var customSave));
        Assert.True(customSave.IsFullySucceeded);
        Assert.True(customSave.SettingsUpdated);
        Assert.True(customSave.ScoopUpdated);
        Assert.True(customSave.VfoxUpdated);
        Assert.False(customSave.HasScoopSocksCompatibilityWarning);
        Assert.Equal(WinRackProxyMode.Custom, customSave.Snapshot.WinRackMode);
        Assert.True(customSave.Snapshot.ScoopSyncedWithWinRack);
        Assert.True(customSave.Snapshot.VfoxSyncedWithWinRack);
        Assert.Equal("http://***:***@127.0.0.1:7890", customSave.Snapshot.WinRackProxyDisplay);
        Assert.DoesNotContain("TopSecret99", customSave.Snapshot.WinRackProxyDisplay ?? string.Empty, StringComparison.Ordinal);

        // Verify exact non-nested lock acquisition order: Settings -> Scoop -> Vfox.
        Assert.Equal([LockDomain.Settings, LockDomain.Scoop, LockDomain.Vfox], lockOrder);

        // settings.json stores DPAPI ciphertext only (zero plaintext password) and decrypts back to the exact endpoint.
        var settingsJson = await File.ReadAllTextAsync(harness.SettingsFilePath, ct);
        Assert.DoesNotContain("TopSecret99", settingsJson, StringComparison.Ordinal);
        Assert.Contains("\"protectedUrlBase64\"", settingsJson, StringComparison.Ordinal);

        var loadedSettingsRes = await harness.SettingsStore.LoadAsync(ct);
        Assert.True(loadedSettingsRes.TryGetSuccess(out var loadedSettings));
        Assert.NotNull(loadedSettings.Settings.UnifiedProxy);
        Assert.Equal(WinRackProxyMode.Custom, loadedSettings.Settings.UnifiedProxy.Mode);
        Assert.True(Win32DataProtectionInterop.TryUnprotectBase64ToUtf8(
            loadedSettings.Settings.UnifiedProxy.ProtectedUrlBase64,
            out var decryptedUrl));
        Assert.Equal("http://alice:TopSecret99@127.0.0.1:7890", decryptedUrl);

        // ChangeJournal and audit log contain zero plaintext credentials and tag snapshots as UnifiedProxySync.
        var snapshotsRes = await harness.ChangeJournal.ListSnapshotsAsync(ct);
        Assert.True(snapshotsRes.TryGetSuccess(out var snapshots));
        Assert.Contains(snapshots, static s => s.Trigger == ChangeTrigger.UnifiedProxySync);
        Assert.DoesNotContain(snapshots, static s => s.SourceSummary.Contains("TopSecret99", StringComparison.Ordinal));
        var auditFiles = Directory.GetFiles(harness.AuditDirectory, "audit-*.jsonl");
        Assert.NotEmpty(auditFiles);
        var auditContent = await File.ReadAllTextAsync(auditFiles[0], ct);
        Assert.Contains("proxy.save-and-sync", auditContent, StringComparison.Ordinal);
        Assert.DoesNotContain("TopSecret99", auditContent, StringComparison.Ordinal);

        // Drift Scoop and vfox independently -> verify per-engine sync status & single-domain sync methods.
        await File.WriteAllTextAsync(harness.ScoopConfigPath, """{"proxy":"none"}""", Utf8NoBom, ct);
        var driftedScoopRes = await harness.Service.ReadStateAsync(ct);
        Assert.True(driftedScoopRes.TryGetSuccess(out var driftedScoop));
        Assert.False(driftedScoop.ScoopSyncedWithWinRack);
        Assert.True(driftedScoop.VfoxSyncedWithWinRack);
        Assert.True(driftedScoop.ScoopUsesExplicitNone);

        var syncScoopRes = await harness.Service.SyncScoopFromWinRackAsync(ct);
        Assert.True(syncScoopRes.TryGetSuccess(out var syncScoop));
        Assert.True(syncScoop.ScoopUpdated);
        Assert.False(syncScoop.VfoxUpdated);
        Assert.True(syncScoop.Snapshot.ScoopSyncedWithWinRack);

        await File.WriteAllTextAsync(harness.VfoxConfigPath, "proxy:\n  enable: false\n  url: \"\"\n", Utf8NoBom, ct);
        var driftedVfoxRes = await harness.Service.ReadStateAsync(ct);
        Assert.True(driftedVfoxRes.TryGetSuccess(out var driftedVfox));
        Assert.True(driftedVfox.ScoopSyncedWithWinRack);
        Assert.False(driftedVfox.VfoxSyncedWithWinRack);

        var syncVfoxRes = await harness.Service.SyncVfoxFromWinRackAsync(ct);
        Assert.True(syncVfoxRes.TryGetSuccess(out var syncVfox));
        Assert.False(syncVfox.ScoopUpdated);
        Assert.True(syncVfox.VfoxUpdated);
        Assert.True(syncVfox.Snapshot.VfoxSyncedWithWinRack);

        // SOCKS5 custom proxy flags HasScoopSocksCompatibilityWarning on both result and snapshot.
        var socksSaveRes = await harness.Service.SaveAndSyncAsync(
            new UnifiedProxySaveRequest(WinRackProxyMode.Custom, "socks5://127.0.0.1:1080", SyncToScoop: true, SyncToVfox: true),
            ct);
        Assert.True(socksSaveRes.TryGetSuccess(out var socksSave));
        Assert.True(socksSave.HasScoopSocksCompatibilityWarning);
        Assert.True(socksSave.Snapshot.HasScoopSocksCompatibilityWarning);
        Assert.Equal("socks5://127.0.0.1:1080", socksSave.Snapshot.ScoopProxyDisplay);
        Assert.Equal("socks5://127.0.0.1:1080", socksSave.Snapshot.VfoxProxyDisplay);

        // Direct (None) mode writes Scoop "none" and vfox proxy.enable=false while preserving saved DPAPI endpoint.
        var noneSaveRes = await harness.Service.SaveAndSyncAsync(
            new UnifiedProxySaveRequest(WinRackProxyMode.None, SyncToScoop: true, SyncToVfox: true),
            ct);
        Assert.True(noneSaveRes.TryGetSuccess(out var noneSave));
        Assert.True(noneSave.IsFullySucceeded);
        Assert.Equal(WinRackProxyMode.None, noneSave.Snapshot.WinRackMode);
        Assert.True(noneSave.Snapshot.ScoopUsesExplicitNone);
        Assert.False(noneSave.Snapshot.ScoopProxyEnabled);
        Assert.False(noneSave.Snapshot.VfoxProxyEnabled);
        Assert.True(noneSave.Snapshot.ScoopSyncedWithWinRack);
        Assert.True(noneSave.Snapshot.VfoxSyncedWithWinRack);

        // System mode writes Scoop "default" and vfox proxy.enable=false.
        var systemSaveRes = await harness.Service.SaveAndSyncAsync(
            new UnifiedProxySaveRequest(WinRackProxyMode.System, SyncToScoop: true, SyncToVfox: true),
            ct);
        Assert.True(systemSaveRes.TryGetSuccess(out var systemSave));
        Assert.True(systemSave.IsFullySucceeded);
        Assert.Equal(WinRackProxyMode.System, systemSave.Snapshot.WinRackMode);
        Assert.True(systemSave.Snapshot.ScoopUsesSystemSentinel);
        Assert.False(systemSave.Snapshot.VfoxProxyEnabled);
        Assert.True(systemSave.Snapshot.ScoopSyncedWithWinRack);
        Assert.True(systemSave.Snapshot.VfoxSyncedWithWinRack);

        // Re-enabling Custom with blank CustomProxyUrl reuses previously saved DPAPI-protected URL.
        var reuseRes = await harness.Service.SaveAndSyncAsync(
            new UnifiedProxySaveRequest(WinRackProxyMode.Custom, CustomProxyUrl: null, SyncToScoop: true, SyncToVfox: true),
            ct);
        Assert.True(reuseRes.TryGetSuccess(out var reused));
        Assert.True(reused.IsFullySucceeded);
        Assert.Equal("socks5://127.0.0.1:1080", reused.Snapshot.WinRackProxyDisplay);

        // Direct (None) with ClearSavedUrlWhenDisabled wipes DPAPI ciphertext and vfox proxy.url.
        var clearRes = await harness.Service.SaveAndSyncAsync(
            new UnifiedProxySaveRequest(WinRackProxyMode.None, SyncToScoop: true, SyncToVfox: true, ClearSavedUrlWhenDisabled: true),
            ct);
        Assert.True(clearRes.TryGetSuccess(out var cleared));
        Assert.Null(cleared.Snapshot.WinRackProxyDisplay);
        Assert.Null(cleared.Snapshot.VfoxProxyDisplay);

        // Invalid custom inputs fail validation BEFORE touching settings.json.
        var invalidKeyword = await harness.Service.SaveAndSyncAsync(
            new UnifiedProxySaveRequest(WinRackProxyMode.Custom, "default"),
            ct);
        Assert.True(invalidKeyword.TryGetFailure(out var kwFailure));
        Assert.Equal(WinRackErrorCode.ValidationFailed, kwFailure.Code);

        var invalidUrl = await harness.Service.SaveAndSyncAsync(
            new UnifiedProxySaveRequest(WinRackProxyMode.Custom, "not-a-proxy"),
            ct);
        Assert.True(invalidUrl.TryGetFailure(out var urlFailure));
        Assert.Equal(WinRackErrorCode.ValidationFailed, urlFailure.Code);

        var missingSavedUrl = await harness.Service.SaveAndSyncAsync(
            new UnifiedProxySaveRequest(WinRackProxyMode.Custom, CustomProxyUrl: null),
            ct);
        Assert.True(missingSavedUrl.TryGetFailure(out var missingFailure));
        Assert.Equal(WinRackErrorCode.ValidationFailed, missingFailure.Code);

        // Corrupted DPAPI ciphertext in settings.json fails SyncAllFromWinRackAsync cleanly with ConfigCorrupted.
        await harness.SettingsStore.UpdateUnifiedProxyAsync(
            new UnifiedProxySettingsRecord(WinRackProxyMode.Custom, "bm90LWRwYXBp", "http://127.0.0.1:7890"),
            cancellationToken: ct);
        var corruptSyncRes = await harness.Service.SyncAllFromWinRackAsync(ct);
        Assert.True(corruptSyncRes.TryGetFailure(out var corruptFailure));
        Assert.Equal(WinRackErrorCode.ConfigCorrupted, corruptFailure.Code);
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

    private static ProxyTestHarness CreateHarness(IsolatedWinRackSandbox sandbox, List<LockDomain>? recordedLockOrder = null)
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

        ICrossProcessLockManager innerLockManager = new FileCrossProcessLockManager(paths, ProcessRole.Gui, sandbox.TimeProvider);
        ICrossProcessLockManager lockManager = recordedLockOrder is null
            ? innerLockManager
            : new RecordingLockManager(innerLockManager, recordedLockOrder);
        var changeJournal = new FileChangeJournal(paths, AtomicFileWriter.Default, sandbox.TimeProvider, lockManager: lockManager);
        var settingsStore = new WinRackSettingsStore(paths, lockManager, AtomicFileWriter.Default, changeJournal, sandbox.TimeProvider);
        var auditLogWriter = new JsonlAuditLogWriter(paths, ProcessRole.Gui, sandbox.TimeProvider);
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
            settingsStore,
            auditLogWriter,
            sandbox.TimeProvider,
            ProcessRole.Gui);

        return new ProxyTestHarness(
            service,
            changeJournal,
            settingsStore,
            paths.AuditDirectory,
            paths.SettingsFilePath,
            scoopConfigPath,
            vfoxConfigPath,
            vfoxArgsLogPath);
    }

    private sealed class RecordingLockManager(ICrossProcessLockManager inner, List<LockDomain> acquired) : ICrossProcessLockManager
    {
        public ProcessRole ProcessRole => inner.ProcessRole;

        public LockLeaseInfo? TryReadLease(LockDomain domain) => inner.TryReadLease(domain);

        public ValueTask<WinRackResult<ICrossProcessLockLease>> AcquireAsync(
            LockDomain domain,
            string operation,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default)
        {
            acquired.Add(domain);
            return inner.AcquireAsync(domain, operation, timeout, cancellationToken);
        }

        public ValueTask<WinRackResult<ICrossProcessLockLease>> AcquireManyAsync(
            IEnumerable<LockDomain> domains,
            string operation,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default)
        {
            var list = domains.ToArray();
            acquired.AddRange(list);
            return inner.AcquireManyAsync(list, operation, timeout, cancellationToken);
        }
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
        WinRackSettingsStore SettingsStore,
        string AuditDirectory,
        string SettingsFilePath,
        string ScoopConfigPath,
        string VfoxConfigPath,
        string VfoxArgsLogPath);
}
