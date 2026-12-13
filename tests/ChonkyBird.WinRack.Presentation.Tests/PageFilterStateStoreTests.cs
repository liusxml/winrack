using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Launcher.Models;
using ChonkyBird.WinRack.Core.Vfox.Abstractions;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.Tests.Infrastructure;
using ChonkyBird.WinRack.Presentation.ViewModels.Apps;
using ChonkyBird.WinRack.Presentation.ViewModels.Run;
using ChonkyBird.WinRack.Presentation.ViewModels.Sdks;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;
using Xunit;

namespace ChonkyBird.WinRack.Presentation.Tests;

public sealed class PageFilterStateStoreTests
{
    [Fact]
    public void StoreSavesReadsClearsAndValidatesNullSnapshots()
    {
        var store = new PageFilterStateStore();

        Assert.Null(store.GetAppsInstalled());
        Assert.Null(store.GetAppsExplore());
        Assert.Null(store.GetRun());
        Assert.Null(store.GetSdksWorkbench());

        Assert.Throws<ArgumentNullException>(() => store.SaveAppsInstalled(null!));
        Assert.Throws<ArgumentNullException>(() => store.SaveAppsExplore(null!));
        Assert.Throws<ArgumentNullException>(() => store.SaveRun(null!));
        Assert.Throws<ArgumentNullException>(() => store.SaveSdksWorkbench(null!));

        var installed = new AppsInstalledFilterState("rg", ScoopScopeFilter.User, AppsInstalledStatusFilter.Updates, "ripgrep");
        var explore = new AppsExploreFilterState("fd", "main", "fd");
        var run = new RunFilterState("code", RunOwnerFilter.UserCustom, "alias-1");
        var sdks = new SdksWorkbenchFilterState("py", "python");

        store.SaveAppsInstalled(installed);
        store.SaveAppsExplore(explore);
        store.SaveRun(run);
        store.SaveSdksWorkbench(sdks);

        Assert.Equal(installed, store.GetAppsInstalled());
        Assert.Equal(explore, store.GetAppsExplore());
        Assert.Equal(run, store.GetRun());
        Assert.Equal(sdks, store.GetSdksWorkbench());

        store.Clear();

        Assert.Null(store.GetAppsInstalled());
        Assert.Null(store.GetAppsExplore());
        Assert.Null(store.GetRun());
        Assert.Null(store.GetSdksWorkbench());
    }

    [Fact]
    public async Task AppsInstalledAndExploreViewModelsRestoreSessionFiltersClearFiltersAndRespectDeepLinks()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        await sandbox.SeedScoopWorkspaceAsync(ct);

        var mainBucket = Path.Combine(sandbox.ScoopUserRoot, "buckets", "main", "bucket");
        await File.WriteAllTextAsync(
            Path.Combine(mainBucket, "ripgrep.json"),
            """{"version":"14.2.0","description":"Fast regex search tool"}""",
            ct);

        var localization = new FakeLocalizationService();
        var localizer = new ErrorCodeLocalizer(localization);
        var dialog = new FakeDialogService { NextConfirmationResult = true };
        var shellLauncher = new FakeShellLauncher();
        var navigation = new FakeNavigationService();
        var dispatcher = new InlineUiDispatcher();
        var clipboard = new FakeClipboardService();
        var filterStore = new PageFilterStateStore();
        using var drawer = new TaskDrawerViewModel(dispatcher, clipboard, localizer, sandbox.TimeProvider);

        using (var firstInstalled = new AppsInstalledViewModel(
                   sandbox.WorkspaceStore,
                   sandbox.ScoopCommandExecutor,
                   sandbox.SettingsStore,
                   sandbox.ScoopPathResolver,
                   drawer,
                   dialog,
                   shellLauncher,
                   localizer,
                   dispatcher,
                   static () => false,
                   sandbox.ShortcutCatalogService,
                   navigation,
                   filterStateStore: filterStore))
        {
            await firstInstalled.RefreshCommand.ExecuteAsync(null);
            firstInstalled.SearchQuery = "git";
            firstInstalled.ScopeFilter = ScoopScopeFilter.Global;
            firstInstalled.StatusFilter = AppsInstalledStatusFilter.Held;
            Assert.Single(firstInstalled.FilteredApps);
            Assert.Equal("git", firstInstalled.SelectedApp?.Name);
        }

        // Re-creating the ViewModel restores previous search, scope, status, and selection.
        using (var secondInstalled = new AppsInstalledViewModel(
                   sandbox.WorkspaceStore,
                   sandbox.ScoopCommandExecutor,
                   sandbox.SettingsStore,
                   sandbox.ScoopPathResolver,
                   drawer,
                   dialog,
                   shellLauncher,
                   localizer,
                   dispatcher,
                   static () => false,
                   sandbox.ShortcutCatalogService,
                   navigation,
                   filterStateStore: filterStore))
        {
            Assert.Equal("git", secondInstalled.SearchQuery);
            Assert.Equal(ScoopScopeFilter.Global, secondInstalled.ScopeFilter);
            Assert.Equal(AppsInstalledStatusFilter.Held, secondInstalled.StatusFilter);
            Assert.Equal("git", secondInstalled.SelectedApp?.Name);

            // Deep link overrides remembered search/scope/status cleanly.
            secondInstalled.ApplyNavigationRequest(new AppsNavigationRequest(FilterUpdatesOnly: true));
            Assert.Equal(string.Empty, secondInstalled.SearchQuery);
            Assert.Equal(ScoopScopeFilter.All, secondInstalled.ScopeFilter);
            Assert.Equal(AppsInstalledStatusFilter.Updates, secondInstalled.StatusFilter);
            Assert.Equal("ripgrep", Assert.Single(secondInstalled.FilteredApps).Name);

            // ClearFiltersCommand resets all filters cleanly.
            secondInstalled.SearchQuery = "nonexistent";
            Assert.Empty(secondInstalled.FilteredApps);
            secondInstalled.ClearFiltersCommand.Execute(null);
            Assert.Equal(string.Empty, secondInstalled.SearchQuery);
            Assert.Equal(ScoopScopeFilter.All, secondInstalled.ScopeFilter);
            Assert.Equal(AppsInstalledStatusFilter.All, secondInstalled.StatusFilter);
            Assert.NotEmpty(secondInstalled.FilteredApps);
        }

        // Explore ViewModel session filter/selection persistence + deep-link override + ClearFiltersCommand.
        using (var firstExplore = new AppsExploreViewModel(
                   sandbox.WorkspaceStore,
                   sandbox.ScoopCommandExecutor,
                   sandbox.SettingsStore,
                   drawer,
                   dialog,
                   shellLauncher,
                   localizer,
                   dispatcher,
                   navigation,
                   filterStore))
        {
            firstExplore.SearchQuery = "ripgrep";
            firstExplore.SelectedBucketFilter = "main";
            Assert.Equal("ripgrep", firstExplore.SelectedEntry?.PackageName);
        }

        using (var secondExplore = new AppsExploreViewModel(
                   sandbox.WorkspaceStore,
                   sandbox.ScoopCommandExecutor,
                   sandbox.SettingsStore,
                   drawer,
                   dialog,
                   shellLauncher,
                   localizer,
                   dispatcher,
                   navigation,
                   filterStore))
        {
            Assert.Equal("ripgrep", secondExplore.SearchQuery);
            Assert.Equal("main", secondExplore.SelectedBucketFilter);
            Assert.Equal("ripgrep", secondExplore.SelectedEntry?.PackageName);

            secondExplore.ApplyNavigationRequest(new AppsNavigationRequest(SelectedPackageName: "openjdk21"));
            Assert.Equal(string.Empty, secondExplore.SearchQuery);
            Assert.Null(secondExplore.SelectedBucketFilter);
            Assert.Equal("openjdk21", secondExplore.SelectedEntry?.PackageName);

            secondExplore.SearchQuery = "does-not-exist";
            Assert.Empty(secondExplore.SearchResultRows);
            secondExplore.ClearFiltersCommand.Execute(null);
            Assert.Equal(string.Empty, secondExplore.SearchQuery);
            Assert.Null(secondExplore.SelectedBucketFilter);
            Assert.NotEmpty(secondExplore.SearchResultRows);
        }
    }

    [Fact]
    public async Task RunAndSdksWorkbenchViewModelsRestoreSessionFiltersAndRespectDeepLinks()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        var targetA = Path.Combine(sandbox.RootDirectory, "alpha.exe");
        var targetB = Path.Combine(sandbox.RootDirectory, "beta.exe");
        await File.WriteAllBytesAsync(targetA, [0x4D, 0x5A], ct);
        await File.WriteAllBytesAsync(targetB, [0x4D, 0x5A], ct);

        var addA = await sandbox.ShortcutCatalogService.AddAsync(
            new ShortcutUpsertRequest("alpha", ShortcutTargetKind.Executable, targetA, Owner: ShortcutOwner.UserCustom),
            ct);
        var addB = await sandbox.ShortcutCatalogService.AddAsync(
            new ShortcutUpsertRequest("beta", ShortcutTargetKind.Executable, targetB, Owner: ShortcutOwner.ScoopManaged, ScoopScope: ShortcutScoopScope.User, ScoopAppName: "beta"),
            ct);
        Assert.True(addA.TryGetSuccess(out var entryA));
        Assert.True(addB.TryGetSuccess(out var entryB));

        var localization = new FakeLocalizationService();
        var localizer = new ErrorCodeLocalizer(localization);
        var dialog = new FakeDialogService { NextConfirmationResult = true };
        var picker = new FakeFilePickerService();
        var shellLauncher = new FakeShellLauncher();
        var dispatcher = new InlineUiDispatcher();
        var clipboard = new FakeClipboardService();
        var filterStore = new PageFilterStateStore();
        using var drawer = new TaskDrawerViewModel(dispatcher, clipboard, localizer, sandbox.TimeProvider);

        var firstRun = new RunViewModel(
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
            drawer,
            clipboard,
            filterStateStore: filterStore);
        await firstRun.LoadCommand.ExecuteAsync(null);
        firstRun.OwnerFilter = RunOwnerFilter.UserCustom;
        firstRun.SearchQuery = "alp";
        Assert.Equal(entryA.AliasId, firstRun.SelectedShortcut?.AliasId);

        var secondRun = new RunViewModel(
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
            drawer,
            clipboard,
            filterStateStore: filterStore);
        await secondRun.LoadCommand.ExecuteAsync(null);
        Assert.Equal(RunOwnerFilter.UserCustom, secondRun.OwnerFilter);
        Assert.Equal("alp", secondRun.SearchQuery);
        Assert.Equal(entryA.AliasId, secondRun.SelectedShortcut?.AliasId);

        secondRun.ApplyNavigationRequest(new RunNavigationRequest(SelectedAliasId: entryB.AliasId));
        Assert.Equal(RunOwnerFilter.All, secondRun.OwnerFilter);
        Assert.Equal(string.Empty, secondRun.SearchQuery);
        Assert.Equal(entryB.AliasId, secondRun.SelectedShortcut?.AliasId);

        var vfoxStub = new StubFilterStateVfoxService(
        [
            new VfoxInstalledSdk("nodejs", "20.11.0", [new VfoxSdkVersionInfo("nodejs", "20.11.0", true)]),
            new VfoxInstalledSdk("python", "3.12.4", [new VfoxSdkVersionInfo("python", "3.12.4", true)]),
        ]);

        using (var firstSdks = new SdkPluginsAndVersionsViewModel(
                   vfoxStub,
                   drawer,
                   dialog,
                   picker,
                   localizer,
                   dispatcher,
                   clipboard,
                   filterStore))
        {
            await firstSdks.LoadCommand.ExecuteAsync(null);
            firstSdks.InstalledSdkSearchQuery = "py";
            Assert.Equal("python", firstSdks.SelectedInstalledSdk?.SdkName);
        }

        using (var secondSdks = new SdkPluginsAndVersionsViewModel(
                   vfoxStub,
                   drawer,
                   dialog,
                   picker,
                   localizer,
                   dispatcher,
                   clipboard,
                   filterStore))
        {
            await secondSdks.LoadCommand.ExecuteAsync(null);
            Assert.Equal("py", secondSdks.InstalledSdkSearchQuery);
            Assert.Equal("python", secondSdks.SelectedInstalledSdk?.SdkName);

            secondSdks.SelectSdkByName("nodejs");
            Assert.Equal(string.Empty, secondSdks.InstalledSdkSearchQuery);
            Assert.Equal("nodejs", secondSdks.SelectedInstalledSdk?.SdkName);
        }
    }

    private sealed class StubFilterStateVfoxService(IReadOnlyList<VfoxInstalledSdk> installedSdks) : IVfoxService
    {
        private readonly VfoxEnvironmentInfo _env = new(
            VfoxHome: @"C:\vfox",
            HomeSource: VfoxHomeSource.DefaultDotVfox,
            HasBothDotVfoxAndLegacyHome: false,
            ExecutablePath: @"C:\scoop\apps\vfox\current\vfox.exe",
            ExecutableSource: VfoxExecutableSource.ScoopCurrent,
            Version: new VfoxSemVer(1, 1, 1),
            IsVersionSupported: true,
            IsScoopManaged: true,
            ConfigFilePath: @"C:\vfox\config.yaml");

        public ValueTask<WinRackResult<VfoxEnvironmentInfo>> ProbeEnvironmentAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(_env));

        public ValueTask<WinRackResult<IReadOnlyList<VfoxInstalledSdk>>> ListInstalledSdksAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(installedSdks));

        public ValueTask<WinRackResult<IReadOnlyList<VfoxPluginInfo>>> ListAvailablePluginsAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok<IReadOnlyList<VfoxPluginInfo>>([]));

        public ValueTask<WinRackResult<IReadOnlyList<VfoxRemoteVersionInfo>>> SearchVersionsAsync(string sdkName, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok<IReadOnlyList<VfoxRemoteVersionInfo>>([]));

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

        public ValueTask<WinRackResult<VfoxCommandResult>> InstallVersionAsync(string sdkName, string version, bool reinstall, bool useAfterInstall, string? aliasName, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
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
}
