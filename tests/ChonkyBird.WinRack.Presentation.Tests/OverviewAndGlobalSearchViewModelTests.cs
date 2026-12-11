using ChonkyBird.WinRack.Core.DependencyInjection;
using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Launcher.Models;
using ChonkyBird.WinRack.Core.Launcher.Services;
using ChonkyBird.WinRack.Core.Orchestration.Diagnostics;
using ChonkyBird.WinRack.Core.Orchestration.Proxy;
using ChonkyBird.WinRack.Core.Scoop.Checkup;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Core.Vfox.Abstractions;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Core.Vfox.Paths;
using ChonkyBird.WinRack.Presentation.DependencyInjection;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.Tests.Infrastructure;
using ChonkyBird.WinRack.Presentation.ViewModels.Overview;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ChonkyBird.WinRack.Presentation.Tests;

public sealed class OverviewAndGlobalSearchViewModelTests
{
    [Fact]
    public async Task OverviewViewModelAggregatesOfflineDomainsBuildsAttentionItemsAndDeepLinks()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        await sandbox.SeedScoopWorkspaceAsync(ct);

        // Bump seeded installed app 'ripgrep' catalog version to 14.2.0 and add cache bytes to exercise update & storage metrics.
        var mainBucket = Path.Combine(sandbox.ScoopUserRoot, "buckets", "main", "bucket");
        await File.WriteAllTextAsync(
            Path.Combine(mainBucket, "ripgrep.json"),
            """{"version":"14.2.0","description":"Fast regex search tool"}""",
            ct);
        var cacheDir = Path.Combine(sandbox.ScoopUserRoot, "cache");
        Directory.CreateDirectory(cacheDir);
        await File.WriteAllBytesAsync(Path.Combine(cacheDir, "ripgrep#14.1.0#pkg.zip"), new byte[2048], ct);

        // Register one healthy shortcut and one broken shortcut.
        var validExe = Path.Combine(sandbox.RootDirectory, "valid-tool.exe");
        await File.WriteAllTextAsync(validExe, string.Empty, ct);
        var addOk = await sandbox.ShortcutCatalogService.AddAsync(
            new ShortcutUpsertRequest("validtool", ShortcutTargetKind.Executable, validExe),
            ct);
        Assert.True(addOk.IsSuccess);

        var brokenExe = Path.Combine(sandbox.RootDirectory, "will-delete.exe");
        await File.WriteAllTextAsync(brokenExe, string.Empty, ct);
        var addBroken = await sandbox.ShortcutCatalogService.AddAsync(
            new ShortcutUpsertRequest("brokentool", ShortcutTargetKind.Executable, brokenExe),
            ct);
        Assert.True(addBroken.IsSuccess);
        File.Delete(brokenExe);

        var localization = new FakeLocalizationService();
        var localizer = new ErrorCodeLocalizer(localization);
        var navigation = new FakeNavigationService();
        var dispatcher = new InlineUiDispatcher();
        var clipboard = new FakeClipboardService();
        using var drawer = new TaskDrawerViewModel(dispatcher, clipboard, localizer, sandbox.TimeProvider);

        var vfoxResolver = new StubVfoxPathResolver(new VfoxEnvironmentInfo(
            VfoxHome: Path.Combine(sandbox.UserProfileDirectory, ".vfox"),
            HomeSource: VfoxHomeSource.DefaultDotVfox,
            HasBothDotVfoxAndLegacyHome: false,
            ExecutablePath: @"C:\tools\vfox.exe",
            ExecutableSource: VfoxExecutableSource.Path,
            Version: new VfoxSemVer(1, 1, 0),
            IsVersionSupported: true,
            IsScoopManaged: true,
            ConfigFilePath: Path.Combine(sandbox.UserProfileDirectory, ".vfox", "config.yaml")));

        var vfoxService = new StubOverviewVfoxService(
        [
            new VfoxInstalledSdk("nodejs", "20.11.0", [new VfoxSdkVersionInfo("nodejs", "20.11.0", true), new VfoxSdkVersionInfo("nodejs", "18.20.4", false)]),
            new VfoxInstalledSdk("java", null, [new VfoxSdkVersionInfo("java", "21.0.2", false)]),
        ]);

        var checkupEngine = new StubCheckupEngine
        {
            NextRunResult = WinRackResult.Ok(new CheckupReport(
                sandbox.TimeProvider.GetUtcNow(),
                new CheckupContext(
                    new ScoopRootResolution(sandbox.ScoopUserRoot, ScoopRootSource.EnvironmentVariable, true, sandbox.ScoopGlobalRoot, false),
                    new WinRackSettings(),
                    ScoopConfig: null,
                    InstalledApps: [],
                    Buckets: [],
                    WinRackDataDirectory: sandbox.DataHomeDirectory),
                [
                    new CheckupItemResult("baseline.aria2", CheckupRuleCategory.Baseline, "aria2", "ok", CheckupSeverity.Pass, false, false),
                    new CheckupItemResult("baseline.long-paths", CheckupRuleCategory.Baseline, "Long Paths", "warn", CheckupSeverity.Warning, true, true),
                ],
                [],
                PassCount: 1,
                WarningCount: 1,
                ErrorCount: 0,
                DismissedCount: 0)),
        };

        var conflictAnalyzer = new StubPathConflictAnalyzer(new PathConflictAnalysisReport(
            sandbox.TimeProvider.GetUtcNow(),
            [],
            [
                new PathShadowConflict(
                    "node",
                    new PathExecutableCandidate("node", @"C:\Program Files\nodejs\node.exe", @"C:\Program Files\nodejs", PathEntryOrigin.SystemOrUser, 0),
                    [new PathExecutableCandidate("node", @"C:\Users\u\.vfox\sdks\nodejs\node.exe", @"C:\Users\u\.vfox\sdks\nodejs", PathEntryOrigin.VfoxManaged, 1)],
                    InvolvesVfox: true,
                    InvolvesScoop: false,
                    InvolvesWinRackRun: false,
                    IsIgnoredByVfox: false,
                    Summary: "node.exe shadowed"),
            ],
            VfoxDoctorReport: null,
            VfoxDoctorIssues: [],
            VfoxUnavailableReason: null));

        var proxyService = new StubUnifiedProxyService(new UnifiedProxySnapshot(
            ScoopDetected: true,
            ScoopConfigPath: Path.Combine(sandbox.UserProfileDirectory, ".config", "scoop", "config.json"),
            ScoopProxyEnabled: true,
            ScoopProxyDisplay: "127.0.0.1:7890",
            ScoopUsesSystemSentinel: false,
            VfoxDetected: true,
            VfoxConfigPath: Path.Combine(sandbox.UserProfileDirectory, ".vfox", "config.yaml"),
            VfoxProxyEnabled: false,
            VfoxProxyDisplay: null,
            IsAligned: false,
            EffectiveEndpointDisplay: "127.0.0.1:7890"));

        using var shell = new MainShellViewModel(
            navigation,
            localization,
            drawer,
            sandbox.SettingsStore,
            dispatcher,
            sandbox.WorkspaceStore);

        using var vm = new OverviewViewModel(
            sandbox.WorkspaceStore,
            vfoxResolver,
            vfoxService,
            sandbox.ShortcutCatalogService,
            checkupEngine,
            conflictAnalyzer,
            proxyService,
            sandbox.SettingsStore,
            navigation,
            localizer,
            dispatcher);

        await vm.LoadCommand.ExecuteAsync(null);

        Assert.True(vm.ScoopDetected);
        Assert.True(vm.InstalledAppsCount >= 1);
        Assert.Equal(1, vm.UpdatableAppsCount);
        Assert.Equal(1, shell.AppsUpdateBadgeCount);
        Assert.True(vm.VfoxDetected);
        Assert.Equal("v1.1.0", vm.VfoxVersionDisplay);
        Assert.Equal(2, vm.InstalledSdksCount);
        Assert.Equal(3, vm.InstalledSdkVersionsCount);
        Assert.True(vm.HasActiveRuntimes);
        Assert.Equal(2, vm.ActiveRuntimes.Count);
        Assert.Equal(2, vm.ShortcutsCount);
        Assert.Equal(1, vm.HealthyShortcutsCount);
        Assert.Equal(1, vm.BrokenShortcutsCount);
        Assert.Equal(1, vm.CheckupPassedCount);
        Assert.Equal(2, vm.CheckupTotalCount);
        Assert.Equal(1, vm.PathConflictsCount);
        Assert.Equal(2, vm.HealthIssuesCount);
        Assert.False(vm.IsHealthy);
        Assert.True(vm.IsProxyEnabled);
        Assert.False(vm.IsProxyAligned);
        Assert.Equal("127.0.0.1:7890", vm.ProxyEndpointDisplay);
        Assert.True(vm.HasAttentionItems);

        // Verify attention items include proxy mismatch, checkup, PATH conflicts, broken shortcuts, and updates.
        Assert.Contains(vm.AttentionItems, static a => a.TargetPage == AppPageKey.Settings);
        Assert.Contains(vm.AttentionItems, static a => a.TargetPage == AppPageKey.Sdks);
        Assert.Contains(vm.AttentionItems, static a => a.TargetPage == AppPageKey.Run);
        Assert.Contains(vm.AttentionItems, static a => a.TargetPage == AppPageKey.Apps);

        // Verify navigation commands emit expected typed deep-link payloads.
        vm.OpenProxySettingsCommand.Execute(null);
        Assert.Equal(AppPageKey.Settings, navigation.CurrentPage);
        var settingsParam = Assert.IsType<SettingsNavigationRequest>(navigation.CurrentParameter);
        Assert.Equal("proxy", settingsParam.FocusSection);

        vm.OpenAppsUpdatesCommand.Execute(null);
        Assert.Equal(AppPageKey.Apps, navigation.CurrentPage);
        var updatesParam = Assert.IsType<AppsNavigationRequest>(navigation.CurrentParameter);
        Assert.Equal(AppsSubTab.Installed, updatesParam.Tab);
        Assert.True(updatesParam.FilterUpdatesOnly);

        vm.OpenRuntimeChipCommand.Execute(vm.ActiveRuntimes[0]);
        Assert.Equal(AppPageKey.Sdks, navigation.CurrentPage);
        var sdkParam = Assert.IsType<SdksNavigationRequest>(navigation.CurrentParameter);
        Assert.Equal("nodejs", sdkParam.SelectedSdkName);

        vm.InvokeAttentionItemCommand.Execute(vm.AttentionItems[0]);
        Assert.Equal(vm.AttentionItems[0].TargetPage, navigation.CurrentPage);

        // Verify byte-size formatter across scales.
        Assert.Equal("512 B", OverviewViewModel.FormatByteSize(512));
        Assert.Equal("2.0 KB", OverviewViewModel.FormatByteSize(2048));
        Assert.Equal("1.5 MB", OverviewViewModel.FormatByteSize(1572864));
        Assert.Equal("1.00 GB", OverviewViewModel.FormatByteSize(1073741824));
    }

    [Fact]
    public async Task GlobalSearchViewModelFiltersOfflineSourcesExecutesActionsAndResolvesFromDi()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        await sandbox.SeedScoopWorkspaceAsync(ct);

        var mainBucket = Path.Combine(sandbox.ScoopUserRoot, "buckets", "main", "bucket");
        await File.WriteAllTextAsync(
            Path.Combine(mainBucket, "fd.json"),
            """{"version":"10.2.0","description":"Simple, fast and user-friendly alternative to find"}""",
            ct);

        var exePath = Path.Combine(sandbox.RootDirectory, "editor.exe");
        await File.WriteAllTextAsync(exePath, string.Empty, ct);
        Assert.True((await sandbox.ShortcutCatalogService.AddAsync(
            new ShortcutUpsertRequest("ed", ShortcutTargetKind.Executable, exePath),
            ct)).IsSuccess);

        var localization = new FakeLocalizationService();
        var localizer = new ErrorCodeLocalizer(localization);
        var navigation = new FakeNavigationService();
        var dispatcher = new InlineUiDispatcher();
        var clipboard = new FakeClipboardService();
        using var drawer = new TaskDrawerViewModel(dispatcher, clipboard, localizer, sandbox.TimeProvider);

        var vfoxResolver = new StubVfoxPathResolver(new VfoxEnvironmentInfo(
            VfoxHome: Path.Combine(sandbox.UserProfileDirectory, ".vfox"),
            HomeSource: VfoxHomeSource.DefaultDotVfox,
            HasBothDotVfoxAndLegacyHome: false,
            ExecutablePath: @"C:\tools\vfox.exe",
            ExecutableSource: VfoxExecutableSource.Path,
            Version: new VfoxSemVer(1, 1, 0),
            IsVersionSupported: true,
            IsScoopManaged: true,
            ConfigFilePath: Path.Combine(sandbox.UserProfileDirectory, ".vfox", "config.yaml")));

        var vfoxService = new StubOverviewVfoxService(
        [
            new VfoxInstalledSdk("python", "3.12.4", [new VfoxSdkVersionInfo("python", "3.12.4", true)]),
        ]);

        var vm = new GlobalSearchViewModel(
            sandbox.WorkspaceStore,
            vfoxResolver,
            vfoxService,
            sandbox.ShortcutCatalogService,
            sandbox.SettingsStore,
            navigation,
            drawer,
            localizer,
            dispatcher);

        await vm.PrepareAsync(ct);

        // Empty query shows built-in quick navigation commands.
        Assert.True(vm.HasResults);
        Assert.All(vm.Results, static r => Assert.Equal(GlobalSearchCategory.Command, r.Category));

        // Search installed Scoop app ('ripgrep' seeded by sandbox).
        vm.Query = "ripgrep";
        var installedMatch = Assert.Single(vm.Results, static r => r.Category == GlobalSearchCategory.InstalledApp && r.Title == "ripgrep");
        Assert.DoesNotContain(vm.Results, static r => r.Category == GlobalSearchCategory.CatalogPackage && r.Title == "ripgrep");
        vm.ExecuteResultCommand.Execute(installedMatch);
        Assert.Equal(AppPageKey.Apps, navigation.CurrentPage);
        var installedNav = Assert.IsType<AppsNavigationRequest>(navigation.CurrentParameter);
        Assert.Equal("ripgrep", installedNav.SelectedPackageName);

        // Search offline cached catalog package (not installed).
        vm.Query = "fd";
        var catalogMatch = Assert.Single(vm.Results, static r => r.Category == GlobalSearchCategory.CatalogPackage && r.Title == "fd");
        vm.ExecuteResultCommand.Execute(catalogMatch);
        var exploreNav = Assert.IsType<AppsNavigationRequest>(navigation.CurrentParameter);
        Assert.Equal(AppsSubTab.Explore, exploreNav.Tab);
        Assert.Equal("fd", exploreNav.SelectedPackageName);

        // Search installed SDK.
        vm.Query = "python";
        var sdkMatch = Assert.Single(vm.Results, static r => r.Category == GlobalSearchCategory.Sdk && r.Title == "python");
        vm.ExecuteResultCommand.Execute(sdkMatch);
        Assert.Equal(AppPageKey.Sdks, navigation.CurrentPage);

        // Search Win+R shortcut.
        vm.Query = "ed";
        var shortcutMatch = Assert.Single(vm.Results, static r => r.Category == GlobalSearchCategory.Shortcut && r.Title == "ed");
        vm.ExecuteResultCommand.Execute(shortcutMatch);
        Assert.Equal(AppPageKey.Run, navigation.CurrentPage);

        // Search "Terminal" prioritizes Terminal Tools ahead of onboarding description matches.
        vm.Query = "Terminal";
        Assert.NotEmpty(vm.Results);
        Assert.Equal(AppPageKey.Terminal, vm.Results[0].TargetPage);

        // Execute Onboarding quick command -> navigates in non-full-screen rerun mode.
        vm.Query = "Setup";
        var onboardingCmd = Assert.Single(vm.Results, static r => r.Category == GlobalSearchCategory.Command && r.TargetPage == AppPageKey.Onboarding);
        vm.ExecuteResultCommand.Execute(onboardingCmd);
        Assert.Equal(AppPageKey.Onboarding, navigation.CurrentPage);
        var onboardingParam = Assert.IsType<OnboardingNavigationRequest>(navigation.CurrentParameter);
        Assert.False(onboardingParam.IsFullScreenColdStart);

        // Execute Toggle Console quick command.
        vm.Query = "Console";
        var consoleCmd = Assert.Single(vm.Results, static r => r.ToggleTaskDrawer);
        vm.ExecuteResultCommand.Execute(consoleCmd);
        Assert.True(drawer.IsVisible);
        Assert.True(drawer.IsExpanded);

        // Verify DI registration resolves OverviewViewModel, GlobalSearchViewModel, and MainShellViewModel cleanly.
        var services = new ServiceCollection();
        services
            .AddWinRackCoreFoundation(ProcessRole.Gui)
            .AddWinRackCoreScoop()
            .AddWinRackCoreLauncher()
            .AddWinRackCoreVfox()
            .AddWinRackCoreOrchestration()
            .AddWinRackPresentation();
        services.AddSingleton<ILocalizationService>(localization);
        services.AddSingleton<INavigationService>(navigation);
        services.AddSingleton<IDialogService>(new FakeDialogService());
        services.AddSingleton<IUiDispatcher>(dispatcher);
        services.AddSingleton<IClipboardService>(clipboard);
        services.AddSingleton<IFilePickerService>(new FakeFilePickerService());
        services.AddSingleton<IShellLauncher>(new FakeShellLauncher());

        using var provider = services.BuildServiceProvider();
        Assert.NotNull(provider.GetRequiredService<OverviewViewModel>());
        Assert.NotNull(provider.GetRequiredService<GlobalSearchViewModel>());
        Assert.NotNull(provider.GetRequiredService<MainShellViewModel>());
    }

    private sealed class StubVfoxPathResolver(VfoxEnvironmentInfo env) : IVfoxPathResolver
    {
        public WinRackResult<VfoxEnvironmentInfo> ResolvePaths(WinRackSettings? settings = null)
            => WinRackResult.Ok(env);

        public ValueTask<WinRackResult<VfoxEnvironmentInfo>> ProbeAsync(WinRackSettings? settings = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(env));

        public ValueTask<WinRackResult<VfoxEnvironmentInfo>> ResolveVerifiedAsync(WinRackSettings? settings = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(env));
    }

    private sealed class StubOverviewVfoxService(IReadOnlyList<VfoxInstalledSdk> sdks) : IVfoxService
    {
        public ValueTask<WinRackResult<VfoxEnvironmentInfo>> ProbeEnvironmentAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Fail<VfoxEnvironmentInfo>(WinRackErrorCode.GeneralError));

        public ValueTask<WinRackResult<IReadOnlyList<VfoxInstalledSdk>>> ListInstalledSdksAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(sdks));

        public ValueTask<WinRackResult<IReadOnlyList<VfoxPluginInfo>>> ListAvailablePluginsAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok<IReadOnlyList<VfoxPluginInfo>>([]));

        public ValueTask<WinRackResult<IReadOnlyList<string>>> SearchVersionsAsync(string sdkName, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok<IReadOnlyList<string>>([]));

        public ValueTask<WinRackResult<VfoxCommandResult>> AddPluginAsync(string pluginName, string? sourceUrl = null, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));

        public ValueTask<WinRackResult<VfoxCommandResult>> UpdatePluginAsync(string pluginName, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));

        public ValueTask<WinRackResult<VfoxCommandResult>> UpdateAllPluginsAsync(Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));

        public ValueTask<WinRackResult<VfoxCommandResult>> RemovePluginAsync(string pluginName, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));

        public ValueTask<WinRackResult<VfoxCommandResult>> InstallVersionAsync(string sdkName, string version, bool reinstall = false, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));

        public ValueTask<WinRackResult<VfoxCommandResult>> UninstallVersionAsync(string sdkName, string version, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));

        public ValueTask<WinRackResult<VfoxCommandResult>> UseGlobalVersionAsync(string sdkName, string version, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));

        public ValueTask<WinRackResult<VfoxCommandResult>> UnuseGlobalVersionAsync(string sdkName, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));

        public ValueTask<WinRackResult<IReadOnlyList<VfoxAliasEntry>>> ListAliasesAsync(string? sdkName = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok<IReadOnlyList<VfoxAliasEntry>>([]));

        public ValueTask<WinRackResult<VfoxCommandResult>> SetAliasAsync(string sdkName, string aliasName, string version, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));

        public ValueTask<WinRackResult<VfoxCommandResult>> UnsetAliasAsync(string sdkName, string aliasName, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));

        public ValueTask<WinRackResult<IReadOnlyList<VfoxLinkCandidate>>> DetectExternalSdksAsync(string sdkName, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok<IReadOnlyList<VfoxLinkCandidate>>([]));

        public ValueTask<WinRackResult<VfoxCommandResult>> LinkExternalSdkAsync(string sdkName, string versionLabel, string directoryPath, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));

        public ValueTask<WinRackResult<VfoxDoctorReport>> RunDoctorAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxDoctorReport(true, [], string.Empty, true)));

        public ValueTask<WinRackResult<VfoxCommandResult>> AdoptDoctorReceiptsAsync(Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));
    }

    private sealed class StubPathConflictAnalyzer(PathConflictAnalysisReport report) : IPathConflictAnalyzer
    {
        public ValueTask<WinRackResult<PathConflictAnalysisReport>> AnalyzeAsync(IReadOnlyCollection<string>? additionalCommands = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(report));

        public ValueTask<WinRackResult<PathConflictAnalysisReport>> AnalyzeWithSettingsAsync(WinRackSettings? settings, IReadOnlyCollection<string>? additionalCommands = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(report));
    }

    private sealed class StubUnifiedProxyService(UnifiedProxySnapshot snapshot) : IUnifiedProxyService
    {
        public ValueTask<WinRackResult<UnifiedProxySnapshot>> ReadStateAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(snapshot));

        public ValueTask<WinRackResult<UnifiedProxyApplyResult>> ApplyAsync(UnifiedProxyApplyRequest request, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new UnifiedProxyApplyResult(snapshot, false, false, null, null)));
    }
}
