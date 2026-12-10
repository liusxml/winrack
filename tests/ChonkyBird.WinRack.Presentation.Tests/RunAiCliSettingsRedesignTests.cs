using System.Text;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Foundation.Updates;
using ChonkyBird.WinRack.Core.Launcher.Models;
using ChonkyBird.WinRack.Core.Orchestration.Launching;
using ChonkyBird.WinRack.Core.Orchestration.Proxy;
using ChonkyBird.WinRack.Core.Scoop.Config;
using ChonkyBird.WinRack.Core.Vfox.Config;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Core.Vfox.Paths;
using ChonkyBird.WinRack.Core.Vfox.Runner;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.Tests.Infrastructure;
using ChonkyBird.WinRack.Presentation.ViewModels.Run;
using ChonkyBird.WinRack.Presentation.ViewModels.Settings;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;
using Xunit;

namespace ChonkyBird.WinRack.Presentation.Tests;

public sealed class RunAiCliSettingsRedesignTests
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    [Fact]
    public async Task RunViewModelFiltersBrokenShortcutsHandlesDeepLinksCopiesCliAndLaunches()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        await sandbox.SeedScoopWorkspaceAsync(ct);

        var scoopExe = Path.Combine(sandbox.ScoopUserRoot, "apps", "ripgrep", "current", "rg.exe");
        await File.WriteAllTextAsync(scoopExe, string.Empty, ct);
        var scoopAdd = await sandbox.ShortcutCatalogService.AddAsync(
            new ShortcutUpsertRequest(
                Alias: "rg",
                Kind: ShortcutTargetKind.Executable,
                TargetPath: scoopExe,
                Owner: ShortcutOwner.ScoopManaged,
                ScoopScope: ShortcutScoopScope.User,
                ScoopAppName: "ripgrep"),
            ct);
        Assert.True(scoopAdd.TryGetSuccess(out var scoopEntry));

        var userExe = Path.Combine(sandbox.RootDirectory, "notes.exe");
        await File.WriteAllTextAsync(userExe, string.Empty, ct);
        var userAdd = await sandbox.ShortcutCatalogService.AddAsync(
            new ShortcutUpsertRequest("notes", ShortcutTargetKind.Executable, userExe),
            ct);
        Assert.True(userAdd.IsSuccess);

        var brokenExe = Path.Combine(sandbox.RootDirectory, "deleted-app.exe");
        await File.WriteAllTextAsync(brokenExe, string.Empty, ct);
        var brokenAdd = await sandbox.ShortcutCatalogService.AddAsync(
            new ShortcutUpsertRequest("deadtool", ShortcutTargetKind.Executable, brokenExe),
            ct);
        Assert.True(brokenAdd.IsSuccess);
        File.Delete(brokenExe);

        var localization = new FakeLocalizationService();
        var localizer = new ErrorCodeLocalizer(localization);
        var dialog = new FakeDialogService();
        var picker = new FakeFilePickerService();
        var shellLauncher = new FakeShellLauncher();
        var clipboard = new FakeClipboardService();
        var dispatcher = new InlineUiDispatcher();
        var shortcutLauncher = new StubShortcutLauncher();

        var vm = new RunViewModel(
            sandbox.ShortcutCatalogService,
            sandbox.ShortcutReconciler,
            sandbox.UserPathRegistrar,
            sandbox.CollisionDetector,
            sandbox.PathProvider,
            dialog,
            picker,
            shellLauncher,
            localizer,
            dispatcher,
            static () => false,
            static () => [],
            taskDrawer: null,
            clipboardService: clipboard,
            shortcutLauncher: shortcutLauncher);

        await vm.LoadCommand.ExecuteAsync(null);

        Assert.Equal(3, vm.TotalCount);
        Assert.Equal(1, vm.ScoopManagedCount);
        Assert.Equal(2, vm.UserCustomCount);
        Assert.Equal(1, vm.BrokenCount);

        vm.OwnerFilter = RunOwnerFilter.Broken;
        var brokenItem = Assert.Single(vm.FilteredShortcuts);
        Assert.Equal("deadtool", brokenItem.Alias);

        vm.ApplyNavigationRequest(new RunNavigationRequest(SelectedAliasId: scoopEntry.AliasId));
        Assert.Equal(RunOwnerFilter.All, vm.OwnerFilter);
        Assert.NotNull(vm.SelectedShortcut);
        Assert.Equal(scoopEntry.AliasId, vm.SelectedShortcut.AliasId);
        Assert.Equal($"winrack launch {scoopEntry.AliasId}", vm.SelectedShortcut.CliLaunchCommand);

        vm.CopyCliLaunchCommand.Execute(vm.SelectedShortcut);
        Assert.Equal($"winrack launch {scoopEntry.AliasId}", clipboard.LastCopiedText);
        Assert.NotNull(vm.StatusMessage);

        await vm.LaunchShortcutCommand.ExecuteAsync(vm.SelectedShortcut);
        var launchedId = Assert.Single(shortcutLauncher.LaunchedAliasIds);
        Assert.Equal(scoopEntry.AliasId, launchedId);
        Assert.Null(vm.ErrorBanner);
        Assert.NotNull(vm.StatusMessage);

        shortcutLauncher.NextResult = WinRackResult.Fail<ShortcutLaunchResult>(WinRackErrorCode.GeneralError, "Missing target");
        await vm.LaunchShortcutCommand.ExecuteAsync(vm.SelectedShortcut);
        Assert.NotNull(vm.ErrorBanner);
    }

    [Fact]
    public async Task SettingsViewModelManagesUnifiedProxyWithRealScoopAndVfoxStoresWithoutLeakingCredentials()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        await sandbox.SeedScoopWorkspaceAsync(ct);

        var vfoxHome = Path.Combine(sandbox.UserProfileDirectory, ".vfox");
        Directory.CreateDirectory(vfoxHome);
        var vfoxConfigPath = Path.Combine(vfoxHome, "config.yaml");
        await File.WriteAllTextAsync(vfoxConfigPath, "# preserve comment\nproxy:\n  enable: false\n", Utf8NoBom, ct);

        var scoopConfigStore = new ScoopConfigStore(
            sandbox.ScoopPathResolver,
            sandbox.LockManager,
            AtomicFileWriter.Default,
            sandbox.ChangeJournal);

        var vfoxResolver = new StubSettingsVfoxPathResolver(new VfoxEnvironmentInfo(
            VfoxHome: vfoxHome,
            HomeSource: VfoxHomeSource.DefaultDotVfox,
            HasBothDotVfoxAndLegacyHome: false,
            ExecutablePath: @"C:\tools\vfox.exe",
            ExecutableSource: VfoxExecutableSource.Path,
            Version: new VfoxSemVer(1, 1, 0),
            IsVersionSupported: true,
            IsScoopManaged: true,
            ConfigFilePath: vfoxConfigPath));

        var vfoxRunner = new VfoxCommandRunner(
            vfoxResolver,
            sandbox.ProcessRunner,
            sandbox.LockManager,
            sandbox.SettingsStore,
            timeProvider: sandbox.TimeProvider,
            useFreshEnvironment: false);

        var vfoxConfigStore = new VfoxConfigStore(
            vfoxResolver,
            vfoxRunner,
            sandbox.LockManager,
            AtomicFileWriter.Default,
            sandbox.SettingsStore,
            sandbox.ChangeJournal,
            timeProvider: sandbox.TimeProvider);

        var unifiedProxyService = new UnifiedProxyService(
            sandbox.ScoopPathResolver,
            scoopConfigStore,
            vfoxResolver,
            vfoxConfigStore,
            sandbox.SettingsStore);

        var localization = new FakeLocalizationService();
        var localizer = new ErrorCodeLocalizer(localization);
        var dialog = new FakeDialogService();
        var shellLauncher = new FakeShellLauncher();
        var dispatcher = new InlineUiDispatcher();
        var clipboard = new FakeClipboardService();
        var updateChecker = new StubManualUpdateChecker((_, _) => Task.FromResult(
            WinRackResult.Fail<UpdateCheckResult>(WinRackErrorCode.NetworkError)));
        using var drawer = new TaskDrawerViewModel(dispatcher, clipboard, localizer, sandbox.TimeProvider);

        var vm = new SettingsViewModel(
            sandbox.SettingsStore,
            sandbox.ChangeJournal,
            updateChecker,
            sandbox.PathProvider,
            sandbox.ScoopPathResolver,
            dialog,
            shellLauncher,
            localizer,
            dispatcher,
            appVersion: "1.0.0",
            taskDrawer: drawer,
            unifiedProxyService: unifiedProxyService);

        await vm.LoadCommand.ExecuteAsync(null);
        Assert.True(vm.CanManageUnifiedProxy);
        Assert.False(vm.IsUnifiedProxyEnabled);
        Assert.True(vm.IsUnifiedProxyAligned);

        // Reject when neither target engine is selected.
        vm.ApplyProxyToScoop = false;
        vm.ApplyProxyToVfox = false;
        await vm.ApplyUnifiedProxyCommand.ExecuteAsync(null);
        Assert.NotNull(vm.ErrorBanner);

        // Apply unified proxy with credentials across BOTH Scoop and vfox; verify redaction and input clearing.
        vm.ApplyProxyToScoop = true;
        vm.ApplyProxyToVfox = true;
        vm.IsUnifiedProxyEnabled = true;
        vm.UnifiedProxyUrlInput = "http://alice:TopSecret99@127.0.0.1:7890";
        await vm.ApplyUnifiedProxyCommand.ExecuteAsync(null);

        Assert.Null(vm.ErrorBanner);
        Assert.NotNull(vm.StatusMessage);
        Assert.Equal(string.Empty, vm.UnifiedProxyUrlInput);
        Assert.True(vm.IsUnifiedProxyEnabled);
        Assert.True(vm.IsUnifiedProxyAligned);
        Assert.True(vm.ScoopProxyEnabled);
        Assert.True(vm.VfoxProxyEnabled);
        Assert.Contains("127.0.0.1:7890", vm.ScoopProxyDisplay, StringComparison.Ordinal);
        Assert.Contains("127.0.0.1:7890", vm.VfoxProxyDisplay, StringComparison.Ordinal);
        Assert.DoesNotContain("TopSecret99", vm.ScoopProxyDisplay, StringComparison.Ordinal);
        Assert.DoesNotContain("TopSecret99", vm.VfoxProxyDisplay, StringComparison.Ordinal);

        // Verify real config files updated on disk while preserving vfox comments.
        var scoopSnap = scoopConfigStore.ReadConfig();
        Assert.True(scoopSnap.TryGetSuccess(out var savedScoop));
        Assert.Equal("alice:TopSecret99@127.0.0.1:7890", savedScoop.Proxy);
        var vfoxYaml = await File.ReadAllTextAsync(vfoxConfigPath, ct);
        Assert.Contains("# preserve comment", vfoxYaml, StringComparison.Ordinal);
        Assert.Contains("http://alice:TopSecret99@127.0.0.1:7890", vfoxYaml, StringComparison.Ordinal);

        // Disable & clear saved URL cleanly across both engines.
        await vm.ClearUnifiedProxyCommand.ExecuteAsync(null);
        Assert.Null(vm.ErrorBanner);
        Assert.False(vm.IsUnifiedProxyEnabled);
        Assert.True(vm.IsUnifiedProxyAligned);
        Assert.False(vm.ScoopProxyEnabled);
        Assert.False(vm.VfoxProxyEnabled);

        // Partial engine failure surfaces engine-specific diagnostics clearly.
        var partialProxyService = new StubPartialFailureProxyService(new UnifiedProxySnapshot(
            ScoopDetected: true,
            ScoopConfigPath: sandbox.ScoopPathResolver.GetScoopConfigFilePath(),
            ScoopProxyEnabled: false,
            ScoopProxyDisplay: null,
            ScoopUsesSystemSentinel: false,
            VfoxDetected: true,
            VfoxConfigPath: vfoxConfigPath,
            VfoxProxyEnabled: true,
            VfoxProxyDisplay: "http://127.0.0.1:7890",
            IsAligned: false,
            EffectiveEndpointDisplay: "http://127.0.0.1:7890"));

        var partialVm = new SettingsViewModel(
            sandbox.SettingsStore,
            sandbox.ChangeJournal,
            updateChecker,
            sandbox.PathProvider,
            sandbox.ScoopPathResolver,
            dialog,
            shellLauncher,
            localizer,
            dispatcher,
            unifiedProxyService: partialProxyService);

        partialVm.IsUnifiedProxyEnabled = true;
        partialVm.UnifiedProxyUrlInput = "http://127.0.0.1:7890";
        await partialVm.ApplyUnifiedProxyCommand.ExecuteAsync(null);
        Assert.NotNull(partialVm.ErrorBanner);
        Assert.Contains("Scoop:", partialVm.ErrorBanner, StringComparison.Ordinal);
        Assert.False(partialVm.IsUnifiedProxyAligned);
    }

    private sealed class StubShortcutLauncher : IFreshEnvironmentLauncher
    {
        public List<string> LaunchedAliasIds { get; } = [];

        public WinRackResult<ShortcutLaunchResult>? NextResult { get; set; }

        public ValueTask<WinRackResult<ShortcutLaunchResult>> LaunchByAliasIdAsync(
            string aliasId,
            CancellationToken cancellationToken = default)
        {
            LaunchedAliasIds.Add(aliasId);
            return ValueTask.FromResult(NextResult ?? WinRackResult.Ok(
                new ShortcutLaunchResult(aliasId, "rg", ShortcutTargetKind.Executable, @"C:\rg.exe", 4242, true)));
        }
    }

    private sealed class StubSettingsVfoxPathResolver(VfoxEnvironmentInfo env) : IVfoxPathResolver
    {
        public WinRackResult<VfoxEnvironmentInfo> ResolvePaths(WinRackSettings? settings = null)
            => WinRackResult.Ok(env);

        public ValueTask<WinRackResult<VfoxEnvironmentInfo>> ProbeAsync(WinRackSettings? settings = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(env));

        public ValueTask<WinRackResult<VfoxEnvironmentInfo>> ResolveVerifiedAsync(WinRackSettings? settings = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(env));
    }

    private sealed class StubPartialFailureProxyService(UnifiedProxySnapshot snapshot) : IUnifiedProxyService
    {
        public ValueTask<WinRackResult<UnifiedProxySnapshot>> ReadStateAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(snapshot));

        public ValueTask<WinRackResult<UnifiedProxyApplyResult>> ApplyAsync(UnifiedProxyApplyRequest request, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new UnifiedProxyApplyResult(
                snapshot,
                ScoopUpdated: false,
                VfoxUpdated: true,
                ScoopFailure: new WinRackFailure(WinRackErrorCode.LockBusy, "disk locked"),
                VfoxFailure: null)));
    }
}
