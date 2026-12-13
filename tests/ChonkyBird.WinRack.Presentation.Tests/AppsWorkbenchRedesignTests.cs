using ChonkyBird.WinRack.Core.Foundation.Elevation;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Launcher.Models;
using ChonkyBird.WinRack.Core.Orchestration.Proxy;
using ChonkyBird.WinRack.Core.Scoop.Checkup;
using ChonkyBird.WinRack.Core.Scoop.Config;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.Tests.Infrastructure;
using ChonkyBird.WinRack.Presentation.ViewModels.Apps;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;
using Xunit;

namespace ChonkyBird.WinRack.Presentation.Tests;

public sealed class AppsWorkbenchRedesignTests
{
    [Fact]
    public async Task AppsInstalledViewModelFiltersByStatusCountsTracksShortcutLinkageAndPurgesPersistData()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        await sandbox.SeedScoopWorkspaceAsync(ct);

        // Bump ripgrep catalog version to 14.2.0 so ripgrep reports HasUpdate=true (git is held, scoop is broken).
        var mainBucket = Path.Combine(sandbox.ScoopUserRoot, "buckets", "main", "bucket");
        await File.WriteAllTextAsync(
            Path.Combine(mainBucket, "ripgrep.json"),
            """{"version":"14.2.0","description":"Fast regex search tool"}""",
            ct);

        var persistDir = Path.Combine(sandbox.ScoopUserRoot, "persist", "ripgrep");
        Directory.CreateDirectory(persistDir);

        var rgExe = Path.Combine(sandbox.ScoopUserRoot, "apps", "ripgrep", "current", "rg.exe");
        await File.WriteAllTextAsync(rgExe, string.Empty, ct);
        var addShortcut = await sandbox.ShortcutCatalogService.AddAsync(
            new ShortcutUpsertRequest(
                Alias: "rg",
                Kind: ShortcutTargetKind.Executable,
                TargetPath: rgExe,
                Owner: ShortcutOwner.ScoopManaged,
                ScoopScope: ShortcutScoopScope.User,
                ScoopAppName: "ripgrep"),
            ct);
        Assert.True(addShortcut.IsSuccess);
        Assert.True(addShortcut.TryGetSuccess(out var savedEntry));

        var localization = new FakeLocalizationService();
        var localizer = new ErrorCodeLocalizer(localization);
        var dialog = new FakeDialogService { NextConfirmationResult = true };
        var shellLauncher = new FakeShellLauncher();
        var navigation = new FakeNavigationService();
        var dispatcher = new InlineUiDispatcher();
        var clipboard = new FakeClipboardService();
        using var drawer = new TaskDrawerViewModel(dispatcher, clipboard, localizer, sandbox.TimeProvider);

        using var vm = new AppsInstalledViewModel(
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
            navigation);

        // Create a genuinely broken user app directory; Scoop's own core `apps\scoop` repo is excluded cleanly.
        Directory.CreateDirectory(Path.Combine(sandbox.ScoopUserRoot, "apps", "broken-demo"));

        await vm.RefreshCommand.ExecuteAsync(null);

        Assert.Equal(3, vm.TotalAppsCount);
        Assert.Equal(1, vm.UpdatableAppsCount);
        Assert.Equal(1, vm.HeldAppsCount);
        Assert.Equal(1, vm.BrokenAppsCount);

        vm.StatusFilter = AppsInstalledStatusFilter.Updates;
        var updatable = Assert.Single(vm.FilteredApps);
        Assert.Equal("ripgrep", updatable.Name);
        Assert.Equal("14.2.0", updatable.LatestVersion);

        vm.StatusFilter = AppsInstalledStatusFilter.Held;
        var held = Assert.Single(vm.FilteredApps);
        Assert.Equal("git", held.Name);

        vm.StatusFilter = AppsInstalledStatusFilter.Broken;
        var broken = Assert.Single(vm.FilteredApps);
        Assert.Equal("broken-demo", broken.Name);

        vm.ApplyNavigationRequest(new AppsNavigationRequest(
            AppsSubTab.Installed,
            FilterUpdatesOnly: true,
            SelectedPackageName: "ripgrep"));
        Assert.Equal(AppsInstalledStatusFilter.Updates, vm.StatusFilter);
        Assert.NotNull(vm.SelectedApp);
        Assert.Equal("ripgrep", vm.SelectedApp.Name);
        Assert.True(vm.HasSelectedAppShortcut);
        Assert.Equal("rg", vm.SelectedAppShortcutAlias);
        Assert.Equal(savedEntry.AliasId, vm.SelectedAppShortcutAliasId);

        vm.ManageShortcutCommand.Execute(vm.SelectedApp);
        Assert.Equal(AppPageKey.Run, navigation.CurrentPage);
        var runNav = Assert.IsType<RunNavigationRequest>(navigation.CurrentParameter);
        Assert.Equal(savedEntry.AliasId, runNav.SelectedAliasId);

        // Scoop reset runs directly without a modal confirmation dialog and emits `reset <app>` without `--global`.
        var dialogsBeforeReset = dialog.ConfirmationPromptsShown.Count;
        await vm.ResetAppCommand.ExecuteAsync(vm.SelectedApp);
        Assert.Equal(dialogsBeforeReset, dialog.ConfirmationPromptsShown.Count);
        Assert.Contains(
            sandbox.ReadCapturedScoopCommands(),
            c => c == $"{sandbox.ScoopUserRoot}|reset ripgrep");

        vm.OpenAppPersistDirectoryCommand.Execute(vm.SelectedApp);
        var revealedPersist = Assert.Single(shellLauncher.RevealedPaths);
        Assert.Equal(persistDir, revealedPersist, StringComparer.OrdinalIgnoreCase);

        await vm.PurgeUninstallAppCommand.ExecuteAsync(vm.SelectedApp);
        Assert.Contains(sandbox.ReadCapturedScoopCommands(), c => c == $"{sandbox.ScoopUserRoot}|uninstall ripgrep --purge");
        Assert.Equal("scoop uninstall ripgrep --purge", drawer.ActiveCommandLine);

        await vm.CheckUpdatesCommand.ExecuteAsync(null);
        Assert.Contains(sandbox.ReadCapturedScoopCommands(), c => c == $"{sandbox.ScoopUserRoot}|update");
        Assert.Equal("scoop update", drawer.ActiveCommandLine);
    }

    [Fact]
    public async Task AppsExploreViewModelHandlesAdvancedFlagsRuntimeHandoffPostInstallPromptAndDeepLink()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        await sandbox.SeedScoopWorkspaceAsync(ct);

        var localization = new FakeLocalizationService();
        var localizer = new ErrorCodeLocalizer(localization);
        var dialog = new FakeDialogService { NextConfirmationResult = true };
        var shellLauncher = new FakeShellLauncher();
        var navigation = new FakeNavigationService();
        var dispatcher = new InlineUiDispatcher();
        var clipboard = new FakeClipboardService();
        using var drawer = new TaskDrawerViewModel(dispatcher, clipboard, localizer, sandbox.TimeProvider);

        using var vm = new AppsExploreViewModel(
            sandbox.WorkspaceStore,
            sandbox.ScoopCommandExecutor,
            sandbox.SettingsStore,
            drawer,
            dialog,
            shellLauncher,
            localizer,
            dispatcher,
            navigation);

        await vm.RefreshCatalogCommand.ExecuteAsync(null);
        Assert.Equal(2, vm.ResultCount);

        vm.ApplyNavigationRequest(new AppsNavigationRequest(
            AppsSubTab.Explore,
            SelectedPackageName: "openjdk21"));
        Assert.NotNull(vm.SelectedEntry);
        Assert.Equal("openjdk21", vm.SelectedEntry.PackageName);
        Assert.True(vm.IsSelectedEntryRuntime);
        Assert.False(vm.IsSelectedEntryInstalled);

        vm.OpenSdksForRuntimeCommand.Execute(null);
        Assert.Equal(AppPageKey.Sdks, navigation.CurrentPage);
        var sdkNav = Assert.IsType<SdksNavigationRequest>(navigation.CurrentParameter);
        Assert.Equal(SdksSubTab.Workbench, sdkNav.Tab);

        var ripgrep = vm.SearchResults.Single(static e => e.PackageName == "ripgrep");
        vm.SelectedEntry = ripgrep;
        Assert.False(vm.IsSelectedEntryRuntime);
        Assert.True(vm.IsSelectedEntryInstalled);
        Assert.Equal("ripgrep", vm.SelectedRow?.Entry.PackageName);
        Assert.True(vm.SelectedRow?.IsInstalled);

        var openjdkRow = vm.SearchResultRows.Single(static r => r.Entry.PackageName == "openjdk21");
        Assert.False(openjdkRow.IsInstalled);
        vm.SelectedRow = openjdkRow;
        Assert.Equal("openjdk21", vm.SelectedEntry?.PackageName);
        vm.SelectedRow = null;
        Assert.Null(vm.SelectedEntry);

        // Install with advanced flags (--global --skip-hash-check --arch 64bit) and verify post-install Win+R prompt.
        vm.SelectedEntry = vm.SearchResults.Single(static e => e.PackageName == "openjdk21");
        vm.AllowRuntimePackageOverride = true;
        vm.InstallGlobal = true;
        vm.InstallArchitecture = "64bit";
        vm.InstallSkipHashCheck = true;

        await vm.InstallPackageCommand.ExecuteAsync(null);
        Assert.Contains(
            sandbox.ReadCapturedScoopCommands(),
            c => c == $"{sandbox.ScoopUserRoot}|install main/openjdk21 --global --skip-hash-check --arch 64bit");
        Assert.True(vm.HasPostInstallPrompt);
        Assert.Equal("openjdk21", vm.LastInstalledPackageName);

        vm.BindLastInstalledToRunCommand.Execute(null);
        Assert.False(vm.HasPostInstallPrompt);
        Assert.Equal(AppPageKey.Run, navigation.CurrentPage);
        var runNav = Assert.IsType<RunNavigationRequest>(navigation.CurrentParameter);
        Assert.Equal("openjdk21", runNav.SearchQuery);

        vm.DismissPostInstallPromptCommand.Execute(null);
        Assert.Null(vm.LastInstalledPackageName);
        Assert.False(vm.HasPostInstallPrompt);
    }

    [Fact]
    public async Task AppsBucketsViewModelTracksKnownBucketStatusAndManifestTotals()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        await sandbox.SeedScoopWorkspaceAsync(ct);

        var localization = new FakeLocalizationService();
        var localizer = new ErrorCodeLocalizer(localization);
        var dialog = new FakeDialogService();
        var dispatcher = new InlineUiDispatcher();
        var clipboard = new FakeClipboardService();
        using var drawer = new TaskDrawerViewModel(dispatcher, clipboard, localizer, sandbox.TimeProvider);

        using var vm = new AppsBucketsViewModel(
            sandbox.WorkspaceStore,
            sandbox.ScoopCommandExecutor,
            sandbox.SettingsStore,
            drawer,
            dialog,
            localizer,
            dispatcher);

        // Create a genuinely broken user app directory; Scoop's own core `apps\scoop` repo is excluded cleanly.
        Directory.CreateDirectory(Path.Combine(sandbox.ScoopUserRoot, "apps", "broken-demo"));

        await vm.RefreshCommand.ExecuteAsync(null);

        Assert.Equal(1, vm.LocalBucketCount);
        Assert.Equal(2, vm.TotalManifestCount);
        Assert.Equal(8, vm.KnownBuckets.Count);

        var mainKnown = Assert.Single(vm.KnownBuckets, static b => b.Name == "main");
        Assert.True(mainKnown.IsInstalled);

        var extrasKnown = Assert.Single(vm.KnownBuckets, static b => b.Name == "extras");
        Assert.False(extrasKnown.IsInstalled);
    }

    [Fact]
    public async Task AppsMaintenanceViewModelLoadsStorageMetricsSavesScoopConfigAndLinksUnifiedProxy()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        await sandbox.SeedScoopWorkspaceAsync(ct);

        // Seed 4 KB Scoop download cache and 1 old ripgrep version directory.
        var cacheDir = Path.Combine(sandbox.ScoopUserRoot, "cache");
        Directory.CreateDirectory(cacheDir);
        await File.WriteAllBytesAsync(Path.Combine(cacheDir, "ripgrep#14.1.0#archive.zip"), new byte[4096], ct);
        Directory.CreateDirectory(Path.Combine(sandbox.ScoopUserRoot, "apps", "ripgrep", "14.0.0"));

        var scoopConfigStore = new ScoopConfigStore(
            sandbox.ScoopPathResolver,
            sandbox.LockManager,
            AtomicFileWriter.Default,
            sandbox.ChangeJournal);

        var localization = new FakeLocalizationService();
        var localizer = new ErrorCodeLocalizer(localization);
        var dialog = new FakeDialogService();
        var navigation = new FakeNavigationService();
        var dispatcher = new InlineUiDispatcher();
        var clipboard = new FakeClipboardService();
        using var drawer = new TaskDrawerViewModel(dispatcher, clipboard, localizer, sandbox.TimeProvider);

        var checkupEngine = new StubCheckupEngine
        {
            NextRunResult = WinRackResult.Ok(new CheckupReport(
                sandbox.TimeProvider.GetUtcNow(),
                new CheckupContext(
                    new ScoopRootResolution(sandbox.ScoopUserRoot, ScoopRootSource.EnvironmentVariable, true, sandbox.ScoopGlobalRoot, false),
                    new WinRackSettings(),
                    null,
                    [],
                    [],
                    sandbox.PathProvider.DataRoot),
                [],
                [],
                PassCount: 0,
                WarningCount: 0,
                ErrorCount: 0,
                DismissedCount: 0)),
        };

        var elevationHelper = new StubElevationHelper((_, _) => ValueTask.FromResult(
            WinRackResult.Ok(new ElevatedActionResponse(Success: true))));

        var proxyService = new StubAppsProxyService(new UnifiedProxySnapshot(
            ScoopDetected: true,
            ScoopConfigPath: sandbox.ScoopPathResolver.GetScoopConfigFilePath(),
            ScoopProxyEnabled: true,
            ScoopProxyDisplay: "127.0.0.1:7890",
            ScoopUsesSystemSentinel: false,
            VfoxDetected: true,
            VfoxConfigPath: Path.Combine(sandbox.UserProfileDirectory, ".vfox", "config.yaml"),
            VfoxProxyEnabled: true,
            VfoxProxyDisplay: "http://127.0.0.1:7890",
            IsAligned: true,
            EffectiveEndpointDisplay: "127.0.0.1:7890"));

        var shellLauncher = new FakeShellLauncher();
        var vm = new AppsMaintenanceViewModel(
            checkupEngine,
            sandbox.ScoopCommandExecutor,
            sandbox.SettingsStore,
            sandbox.ScoopPathResolver,
            elevationHelper,
            drawer,
            dialog,
            localizer,
            dispatcher,
            sandbox.WorkspaceStore,
            scoopConfigStore,
            proxyService,
            navigation,
            clipboard,
            shellLauncher);

        await vm.RunCheckupCommand.ExecuteAsync(null);

        Assert.Equal("4.0 KB", vm.CacheSizeDisplay);
        Assert.Equal(1, vm.CacheFileCount);
        Assert.Equal(1, vm.OldVersionDirectoryCount);
        Assert.Equal(1, vm.AppsWithOldVersionsCount);
        Assert.Equal("127.0.0.1:7890", vm.ProxyEndpointDisplay);
        Assert.Contains("synced", vm.ProxyStatusSummary, StringComparison.OrdinalIgnoreCase);

        // Verify Scoop user and global directory displays plus copy/open actions.
        Assert.True(vm.HasScoopDirectories);
        Assert.Equal(sandbox.ScoopUserRoot, vm.ScoopUserRootDisplay);
        Assert.True(vm.HasScoopUserRootFolder);
        Assert.Equal(sandbox.ScoopGlobalRoot, vm.ScoopGlobalRootDisplay);
        Assert.True(vm.HasScoopGlobalRootFolder);
        Assert.False(vm.ShowScoopGlobalNotCreatedBadge);
        Assert.True(vm.CopyScoopUserRootCommand.CanExecute(null));
        Assert.True(vm.OpenScoopUserRootCommand.CanExecute(null));
        Assert.True(vm.CopyScoopGlobalRootCommand.CanExecute(null));
        Assert.True(vm.OpenScoopGlobalRootCommand.CanExecute(null));

        vm.CopyScoopUserRootCommand.Execute(null);
        Assert.Equal(sandbox.ScoopUserRoot, clipboard.LastCopiedText);
        vm.OpenScoopUserRootCommand.Execute(null);
        Assert.Contains(sandbox.ScoopUserRoot, shellLauncher.RevealedPaths);
        vm.CopyScoopGlobalRootCommand.Execute(null);
        Assert.Equal(sandbox.ScoopGlobalRoot, clipboard.LastCopiedText);
        vm.OpenScoopGlobalRootCommand.Execute(null);
        Assert.Contains(sandbox.ScoopGlobalRoot, shellLauncher.RevealedPaths);

        // When config.json specifies a distinct global_path (e.g. overridden by SCOOP_GLOBAL), expose and copy it separately.
        var configuredGlobalOverride = Path.Combine(sandbox.RootDirectory, "custom-config-global");
        var cfgPath = sandbox.ScoopPathResolver.GetScoopConfigFilePath();
        Directory.CreateDirectory(Path.GetDirectoryName(cfgPath)!);
        await File.WriteAllTextAsync(
            cfgPath,
            $$"""{"global_path":"{{configuredGlobalOverride.Replace("\\", "\\\\", StringComparison.Ordinal)}}"}""",
            TestContext.Current.CancellationToken);
        await vm.RunCheckupCommand.ExecuteAsync(null);
        Assert.True(vm.HasDistinctConfiguredGlobalPath);
        Assert.Equal(configuredGlobalOverride, vm.ConfiguredGlobalPathOverrideDisplay);
        Assert.True(vm.CopyConfiguredGlobalPathCommand.CanExecute(null));
        vm.CopyConfiguredGlobalPathCommand.Execute(null);
        Assert.Equal(configuredGlobalOverride, clipboard.LastCopiedText);

        // Save Scoop core settings (including Scoop v0.6.0 use_git_history & aria2-fallback-enabled) to real config.json and verify round-trip.
        Assert.True(vm.Aria2FallbackEnabled);
        Assert.True(vm.UseGitHistory);
        vm.Aria2Enabled = true;
        vm.Aria2FallbackEnabled = false;
        vm.UseLessMsi = true;
        vm.UseExternal7Zip = true;
        vm.UseGitHistory = false;
        await vm.SaveScoopConfigCommand.ExecuteAsync(null);
        Assert.Null(vm.ErrorBanner);
        Assert.NotNull(vm.StatusMessage);

        var readBack = scoopConfigStore.ReadConfig();
        Assert.True(readBack.TryGetSuccess(out var savedCfg));
        Assert.True(savedCfg.Aria2Enabled);
        Assert.False(savedCfg.Aria2FallbackEnabled);
        Assert.True(savedCfg.UseLessMsi);
        Assert.True(savedCfg.UseExternal7Zip);
        Assert.False(savedCfg.UseGitHistory);

        // Reloading RunCheckupCommand preserves false Scoop v0.6.0 toggle values from disk.
        vm.Aria2FallbackEnabled = true;
        vm.UseGitHistory = true;
        await vm.RunCheckupCommand.ExecuteAsync(null);
        Assert.False(vm.Aria2FallbackEnabled);
        Assert.False(vm.UseGitHistory);

        // Verify read-only proxy card deep-links straight to Settings proxy section.
        vm.OpenProxySettingsCommand.Execute(null);
        Assert.Equal(AppPageKey.Settings, navigation.CurrentPage);
        var settingsNav = Assert.IsType<SettingsNavigationRequest>(navigation.CurrentParameter);
        Assert.Equal("proxy", settingsNav.FocusSection);
    }

    private sealed class StubAppsProxyService(UnifiedProxySnapshot snapshot) : IUnifiedProxyService
    {
        public ValueTask<WinRackResult<UnifiedProxySnapshot>> ReadStateAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(snapshot));

        public ValueTask<WinRackResult<UnifiedProxyApplyResult>> ApplyAsync(UnifiedProxyApplyRequest request, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new UnifiedProxyApplyResult(snapshot, false, false, null, null)));
    }
}
