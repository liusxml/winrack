using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Orchestration.Diagnostics;
using ChonkyBird.WinRack.Core.Orchestration.Proxy;
using ChonkyBird.WinRack.Core.Orchestration.Terminal;
using ChonkyBird.WinRack.Core.Scoop.Config;
using ChonkyBird.WinRack.Core.Vfox.Abstractions;
using ChonkyBird.WinRack.Core.Vfox.Config;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Core.Vfox.Paths;
using ChonkyBird.WinRack.Core.Vfox.ProjectExport;
using ChonkyBird.WinRack.Core.Vfox.Runner;
using ChonkyBird.WinRack.Core.Vfox.ShellHooks;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.Tests.Infrastructure;
using ChonkyBird.WinRack.Presentation.ViewModels.Sdks;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;
using Xunit;

namespace ChonkyBird.WinRack.Presentation.Tests;

public sealed class SdksWorkbenchRedesignTests
{
    [Fact]
    public async Task SdksOverviewViewModelRunsPathConflictsRoutesActionsSelectsByNameAndEmitsInventoryChanged()
    {
        using var sandbox = new PresentationSandbox();
        var localization = new FakeLocalizationService();
        var localizer = new ErrorCodeLocalizer(localization);
        var dialog = new FakeDialogService { NextConfirmationResult = true };
        var picker = new FakeFilePickerService();
        var navigation = new FakeNavigationService();
        var dispatcher = new InlineUiDispatcher();
        var clipboard = new FakeClipboardService();
        using var drawer = new TaskDrawerViewModel(dispatcher, clipboard, localizer, sandbox.TimeProvider);

        var vfoxService = new StubSdksWorkbenchVfoxService(
            [
                new VfoxInstalledSdk("nodejs", "20.11.0", [new VfoxSdkVersionInfo("nodejs", "20.11.0", true)]),
                new VfoxInstalledSdk("python", null, [new VfoxSdkVersionInfo("python", "3.12.4", false)]),
            ],
            doctorReport: new VfoxDoctorReport(
                false,
                [
                    new VfoxDoctorIssue(
                        "sdk.receipt.missing",
                        VfoxDoctorSeverity.Warning,
                        "Missing receipt",
                        SuggestedAction: "Run adopt",
                        RequiresAdopt: true),
                ],
                string.Empty,
                true));

        var runConflict = new PathShadowConflict(
            "rg",
            new PathExecutableCandidate("rg", @"C:\winrack\run\rg.lnk", @"C:\winrack\run", PathEntryOrigin.WinRackRun, 0),
            [new PathExecutableCandidate("rg", @"C:\scoop\shims\rg.exe", @"C:\scoop\shims", PathEntryOrigin.ScoopShims, 1)],
            InvolvesVfox: false,
            InvolvesScoop: true,
            InvolvesWinRackRun: true,
            IsIgnoredByVfox: false,
            Summary: "rg shadowed");

        var scoopConflict = new PathShadowConflict(
            "git",
            new PathExecutableCandidate("git", @"C:\Program Files\Git\cmd\git.exe", @"C:\Program Files\Git\cmd", PathEntryOrigin.SystemOrUser, 0),
            [new PathExecutableCandidate("git", @"C:\scoop\shims\git.exe", @"C:\scoop\shims", PathEntryOrigin.ScoopShims, 1)],
            InvolvesVfox: false,
            InvolvesScoop: true,
            InvolvesWinRackRun: false,
            IsIgnoredByVfox: false,
            Summary: "git shadowed");

        var mutedVfoxConflict = new PathShadowConflict(
            "node",
            new PathExecutableCandidate("node", @"C:\Program Files\nodejs\node.exe", @"C:\Program Files\nodejs", PathEntryOrigin.SystemOrUser, 0),
            [new PathExecutableCandidate("node", @"C:\vfox\sdks\nodejs\node.exe", @"C:\vfox\sdks\nodejs", PathEntryOrigin.VfoxManaged, 1)],
            InvolvesVfox: true,
            InvolvesScoop: false,
            InvolvesWinRackRun: false,
            IsIgnoredByVfox: true,
            Summary: "node muted");

        var conflictAnalyzer = new StubSdksPathConflictAnalyzer(new PathConflictAnalysisReport(
            sandbox.TimeProvider.GetUtcNow(),
            [
                new EffectivePathDirectory(0, @"C:\Users\Dev\.winrack\run", PathEntryOrigin.WinRackRun, Exists: true),
                new EffectivePathDirectory(1, @"C:\scoop\shims", PathEntryOrigin.ScoopShims, Exists: true),
            ],
            [runConflict, scoopConflict, mutedVfoxConflict],
            null,
            [],
            null));

        var tomlGenerator = new VfoxTomlGenerator(vfoxService, AtomicFileWriter.Default, sandbox.LockManager);
        using var vm = new SdksOverviewViewModel(
            vfoxService,
            tomlGenerator,
            drawer,
            dialog,
            picker,
            localizer,
            dispatcher,
            conflictAnalyzer,
            navigation);

        vm.SelectSdkByName("python");
        await vm.LoadCommand.ExecuteAsync(null);
        Assert.NotNull(vm.SelectedSdk);
        Assert.Equal("python", vm.SelectedSdk.SdkName);

        await vm.RunDoctorCommand.ExecuteAsync(null);
        Assert.True(vm.HasDoctorReport);
        Assert.Equal(1, vm.DoctorIssueCount);
        Assert.Equal(2, vm.PathConflictCount);
        Assert.Equal(3, vm.TotalDiagnosticsCount);
        Assert.Contains("(3)", vm.DiagnosticsTabLabel, StringComparison.Ordinal);
        Assert.Equal(2, vm.EffectivePathEntryCount);
        Assert.True(vm.HasEffectivePathEntries);
        Assert.Equal(2, vm.EffectivePathEntries.Count);
        Assert.Equal(3, vm.PathConflicts.Count);
        Assert.True(vm.HasPathConflicts);
        Assert.False(vm.IsDoctorHealthy);
        Assert.True(vm.HasAdoptableReceipts);

        // Verify contextual deep-link routing for Run, Scoop, and vfox PATH conflicts.
        vm.OpenConflictTargetCommand.Execute(runConflict);
        Assert.Equal(AppPageKey.Run, navigation.CurrentPage);
        var runParam = Assert.IsType<RunNavigationRequest>(navigation.CurrentParameter);
        Assert.Equal("rg", runParam.SearchQuery);

        vm.OpenConflictTargetCommand.Execute(scoopConflict);
        Assert.Equal(AppPageKey.Apps, navigation.CurrentPage);
        var appsParam = Assert.IsType<AppsNavigationRequest>(navigation.CurrentParameter);
        Assert.Equal("git", appsParam.SearchQuery);

        vm.OpenConflictTargetCommand.Execute(mutedVfoxConflict);
        Assert.Equal(AppPageKey.Sdks, navigation.CurrentPage);
        var sdksParam = Assert.IsType<SdksNavigationRequest>(navigation.CurrentParameter);
        Assert.Equal(SdksSubTab.Settings, sdksParam.Tab);

        // Verify global switch emits InventoryChanged and logs redacted command line.
        var inventoryChangedCount = 0;
        vm.InventoryChanged += (_, _) => inventoryChangedCount++;
        await vm.UseGlobalVersionCommand.ExecuteAsync(new VfoxSdkVersionInfo("python", "3.12.4", false));
        Assert.Equal(1, inventoryChangedCount);
        Assert.Equal("vfox use -g python@3.12.4", drawer.ActiveCommandLine);
    }

    [Fact]
    public async Task SdkPluginsAndVersionsViewModelFiltersRailAndRemoteVersionsAndInstallsSpecificVersion()
    {
        using var sandbox = new PresentationSandbox();
        var localization = new FakeLocalizationService();
        var localizer = new ErrorCodeLocalizer(localization);
        var dialog = new FakeDialogService { NextConfirmationResult = true };
        var picker = new FakeFilePickerService();
        var dispatcher = new InlineUiDispatcher();
        var clipboard = new FakeClipboardService();
        using var drawer = new TaskDrawerViewModel(dispatcher, clipboard, localizer, sandbox.TimeProvider);

        var vfoxService = new StubSdksWorkbenchVfoxService(
            [
                new VfoxInstalledSdk("nodejs", "20.11.0", [new VfoxSdkVersionInfo("nodejs", "20.11.0", true)]),
                new VfoxInstalledSdk("java", "21.0.2", [new VfoxSdkVersionInfo("java", "21.0.2", true)]),
            ],
            remoteVersions:
            [
                new VfoxRemoteVersionInfo("25.0.2", Note: "LTS", Additions: ["jre 25.0.2+10"]),
                new VfoxRemoteVersionInfo("21.0.2", Note: "LTS"),
                new VfoxRemoteVersionInfo("17.0.12", Note: "stable", Additions: ["jre 17.0.12+7"]),
            ]);

        using var vm = new SdkPluginsAndVersionsViewModel(
            vfoxService,
            drawer,
            dialog,
            picker,
            localizer,
            dispatcher);

        vm.SelectSdkByName("java");
        await vm.LoadCommand.ExecuteAsync(null);
        Assert.NotNull(vm.SelectedInstalledSdk);
        Assert.Equal("java", vm.SelectedInstalledSdk.SdkName);
        Assert.Equal(2, vm.FilteredInstalledSdks.Count);
        Assert.False(vm.IsEmptyInstalledSdks);

        vm.InstalledSdkSearchQuery = "nonexistent";
        Assert.Empty(vm.FilteredInstalledSdks);
        Assert.True(vm.IsEmptyInstalledSdks);

        vm.InstalledSdkSearchQuery = "java";
        var filteredSdk = Assert.Single(vm.FilteredInstalledSdks);
        Assert.Equal("java", filteredSdk.SdkName);

        await vm.SearchVersionsCommand.ExecuteAsync(null);
        Assert.Equal(3, vm.FilteredAvailableVersions.Count);
        Assert.True(vm.HasAvailableVersions);
        Assert.True(vm.HasLtsAvailableVersions);
        Assert.Contains("3", vm.AvailableVersionsSummaryText, StringComparison.Ordinal);
        Assert.True(Assert.Single(vm.AvailableVersions, static v => v.Version == "21.0.2").IsInstalled);

        // Quick LTS toggle narrows to LTS-only versions.
        vm.ShowLtsOnly = true;
        Assert.Equal(2, vm.FilteredAvailableVersions.Count);
        Assert.All(vm.FilteredAvailableVersions, static v => Assert.True(v.IsLts));
        vm.ShowLtsOnly = false;

        // Filter query matches across version, note, and additions metadata.
        vm.VersionSearchQuery = "lts";
        Assert.Equal(2, vm.FilteredAvailableVersions.Count);

        vm.VersionSearchQuery = "jre 17.0.12";
        var matchedVersion = Assert.Single(vm.FilteredAvailableVersions);
        Assert.Equal("17.0.12", matchedVersion.Version);

        vm.ManualVersionInput = "keep-manual-draft";
        vm.InstallAliasName = "work";
        var inventoryChangedCount = 0;
        vm.InventoryChanged += (_, _) => inventoryChangedCount++;
        vfoxService.OnInstallAddInstalledVersion = true;
        await vm.InstallSpecificVersionCommand.ExecuteAsync("17.0.12");

        Assert.Equal(1, inventoryChangedCount);
        Assert.Equal("vfox install --yes java@17.0.12", drawer.ActiveCommandLine);
        Assert.Equal("keep-manual-draft", vm.ManualVersionInput);
        Assert.Equal("work", vm.InstallAliasName);
        var remoteInstallCall = Assert.Single(vfoxService.InstallCalls);
        Assert.Equal("17.0.12", remoteInstallCall.Version);
        Assert.Null(remoteInstallCall.AliasName);
        Assert.False(remoteInstallCall.Reinstall);
        // Same-SDK refresh keeps remote search results and updates IsInstalled live.
        Assert.Equal(3, vm.AvailableVersions.Count);
        Assert.True(Assert.Single(vm.AvailableVersions, static v => v.Version == "17.0.12").IsInstalled);

        // InstallAndUseGlobal chains `vfox use -g` after `vfox install` inside ONE drawer operation.
        vm.InstallAndUseGlobal = true;
        await vm.InstallSpecificVersionCommand.ExecuteAsync("25.0.2");
        Assert.Equal("java@25.0.2", vfoxService.LastUsedGlobalSpecifier);
        Assert.Equal("vfox install --yes java@25.0.2 && vfox use -g java@25.0.2", drawer.ActiveCommandLine);
        Assert.True(vm.HasStatusMessage);
        Assert.False(vm.HasErrorBanner);

        // Manual install of `latest` resolves the newly installed concrete version instead of forwarding `latest` twice.
        vm.ManualVersionInput = "latest";
        vm.InstallAliasName = string.Empty;
        vfoxService.LatestConcreteVersion = "26.0.1";
        await vm.InstallVersionCommand.ExecuteAsync(null);
        Assert.Equal("java@26.0.1", vfoxService.LastUsedGlobalSpecifier);
        Assert.Equal(string.Empty, vm.ManualVersionInput);

        // Installed version rows surface bound aliases, summary text, and single-version reinstall.
        vfoxService.AliasesToReturn = [new VfoxAliasEntry("java", "j21", "21.0.2")];
        await vm.LoadCommand.ExecuteAsync(null);
        var j21Row = Assert.Single(vm.SelectedInstalledVersionRows, static r => r.Version == "21.0.2");
        Assert.True(j21Row.HasAliases);
        Assert.Equal("j21", j21Row.AliasesDisplay);
        Assert.Contains("1", vm.SelectedSdkSummaryText, StringComparison.Ordinal);

        // Leading-v remote token matches normalized inventory version on same-SDK refresh.
        vfoxService.RemoteVersionsOverride = [new VfoxRemoteVersionInfo("v21.0.2", "LTS", IsInstalled: true)];
        await vm.SearchVersionsCommand.ExecuteAsync(null);
        Assert.True(Assert.Single(vm.AvailableVersions).IsInstalled);
        await vm.LoadCommand.ExecuteAsync(null);
        Assert.True(Assert.Single(vm.AvailableVersions).IsInstalled);

        // Linked external version refuses reinstall; managed version reinstalls on confirmation with reinstall == true.
        var installCountBeforeReinstall = vfoxService.InstallCalls.Count;
        var linkedVer = new VfoxSdkVersionInfo("java", "21-ext", IsCurrentGlobal: false, IsLinkedExternal: true);
        dialog.NextConfirmationResult = true;
        await vm.ReinstallVersionCommand.ExecuteAsync(linkedVer);
        Assert.Equal(installCountBeforeReinstall, vfoxService.InstallCalls.Count);

        dialog.NextConfirmationResult = false;
        await vm.ReinstallVersionCommand.ExecuteAsync(j21Row.VersionInfo);
        Assert.Equal(installCountBeforeReinstall, vfoxService.InstallCalls.Count);

        dialog.NextConfirmationResult = true;
        await vm.ReinstallVersionCommand.ExecuteAsync(j21Row.VersionInfo);
        Assert.Equal(installCountBeforeReinstall + 1, vfoxService.InstallCalls.Count);
        var reinstallCall = vfoxService.InstallCalls[^1];
        Assert.Equal("java", reinstallCall.SdkName);
        Assert.Equal("21.0.2", reinstallCall.Version);
        Assert.True(reinstallCall.Reinstall);
        Assert.Equal("vfox install --yes --reinstall java@21.0.2", drawer.ActiveCommandLine);
        Assert.True(vm.HasStatusMessage);
    }

    [Fact]
    public async Task VfoxSettingsViewModelLoadsReadOnlyUnifiedProxySummaryAndNavigatesToSettings()
    {
        using var sandbox = new PresentationSandbox();
        var localization = new FakeLocalizationService();
        var localizer = new ErrorCodeLocalizer(localization);
        var picker = new FakeFilePickerService();
        var navigation = new FakeNavigationService();
        var dispatcher = new InlineUiDispatcher();
        var clipboard = new FakeClipboardService();
        using var drawer = new TaskDrawerViewModel(dispatcher, clipboard, localizer, sandbox.TimeProvider);

        var vfoxHome = Path.Combine(sandbox.UserProfileDirectory, ".vfox");
        Directory.CreateDirectory(vfoxHome);
        var resolver = new StubSdksVfoxPathResolver(new VfoxEnvironmentInfo(
            VfoxHome: vfoxHome,
            HomeSource: VfoxHomeSource.DefaultDotVfox,
            HasBothDotVfoxAndLegacyHome: false,
            ExecutablePath: @"C:\tools\vfox.exe",
            ExecutableSource: VfoxExecutableSource.Path,
            Version: new VfoxSemVer(1, 1, 0),
            IsVersionSupported: true,
            IsScoopManaged: true,
            ConfigFilePath: Path.Combine(vfoxHome, "config.yaml")));
        var runner = new VfoxCommandRunner(
            resolver,
            sandbox.ProcessRunner,
            sandbox.LockManager,
            sandbox.SettingsStore,
            timeProvider: sandbox.TimeProvider,
            useFreshEnvironment: false);
        var configStore = new VfoxConfigStore(
            resolver,
            runner,
            sandbox.LockManager,
            AtomicFileWriter.Default,
            sandbox.SettingsStore,
            sandbox.ChangeJournal,
            timeProvider: sandbox.TimeProvider);
        var scoopConfigStore = new ScoopConfigStore(sandbox.ScoopPathResolver, sandbox.LockManager, AtomicFileWriter.Default, sandbox.ChangeJournal);
        var proxyService = new StubSdksUnifiedProxyService(new UnifiedProxySnapshot(
            ScoopDetected: true,
            ScoopConfigPath: sandbox.ScoopPathResolver.GetScoopConfigFilePath(),
            ScoopProxyEnabled: true,
            ScoopProxyDisplay: "127.0.0.1:7890",
            ScoopUsesSystemSentinel: false,
            VfoxDetected: true,
            VfoxConfigPath: Path.Combine(vfoxHome, "config.yaml"),
            VfoxProxyEnabled: false,
            VfoxProxyDisplay: null,
            IsAligned: false,
            EffectiveEndpointDisplay: "127.0.0.1:7890"));

        using var vm = new VfoxSettingsViewModel(
            configStore,
            resolver,
            new ShellHookSnippetProvider(),
            sandbox.SettingsStore,
            scoopConfigStore,
            drawer,
            picker,
            clipboard,
            localizer,
            dispatcher,
            proxyService,
            navigation);

        await vm.LoadCommand.ExecuteAsync(null);
        Assert.True(vm.IsUnifiedProxyEnabled);
        Assert.False(vm.IsUnifiedProxyAligned);
        Assert.Equal("127.0.0.1:7890", vm.UnifiedProxyEndpointDisplay);
        Assert.Contains("out of sync", vm.UnifiedProxyStatusSummary, StringComparison.OrdinalIgnoreCase);

        vm.OpenUnifiedProxySettingsCommand.Execute(null);
        Assert.Equal(AppPageKey.Settings, navigation.CurrentPage);
        var settingsParam = Assert.IsType<SettingsNavigationRequest>(navigation.CurrentParameter);
        Assert.Equal("proxy", settingsParam.FocusSection);
    }

    [Fact]
    public async Task VfoxSettingsViewModelManagesVfoxProfileHookPreservingTerminalHooksAndSwitchesShellTabs()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        var localization = new FakeLocalizationService();
        var localizer = new ErrorCodeLocalizer(localization);
        var picker = new FakeFilePickerService();
        var navigation = new FakeNavigationService();
        var dispatcher = new InlineUiDispatcher();
        var clipboard = new FakeClipboardService();
        var launcher = new FakeShellLauncher();
        var dialog = new FakeDialogService
        {
            NextConfirmationResult = true,
            CustomDialogHandler = (_, _) => Task.FromResult<object?>(true),
        };
        using var drawer = new TaskDrawerViewModel(dispatcher, clipboard, localizer, sandbox.TimeProvider);

        var vfoxHome = Path.Combine(sandbox.UserProfileDirectory, ".vfox");
        var defaultSdksDir = Path.Combine(vfoxHome, "sdks");
        Directory.CreateDirectory(defaultSdksDir);
        var resolver = new StubSdksVfoxPathResolver(new VfoxEnvironmentInfo(
            VfoxHome: vfoxHome,
            HomeSource: VfoxHomeSource.DefaultDotVfox,
            HasBothDotVfoxAndLegacyHome: false,
            ExecutablePath: @"C:\tools\vfox.exe",
            ExecutableSource: VfoxExecutableSource.Path,
            Version: new VfoxSemVer(1, 1, 0),
            IsVersionSupported: true,
            IsScoopManaged: true,
            ConfigFilePath: Path.Combine(vfoxHome, "config.yaml")));
        var runner = new VfoxCommandRunner(
            resolver,
            sandbox.ProcessRunner,
            sandbox.LockManager,
            sandbox.SettingsStore,
            timeProvider: sandbox.TimeProvider,
            useFreshEnvironment: false);
        var configStore = new VfoxConfigStore(
            resolver,
            runner,
            sandbox.LockManager,
            AtomicFileWriter.Default,
            sandbox.SettingsStore,
            sandbox.ChangeJournal,
            timeProvider: sandbox.TimeProvider);
        var scoopConfigStore = new ScoopConfigStore(sandbox.ScoopPathResolver, sandbox.LockManager, AtomicFileWriter.Default, sandbox.ChangeJournal);

        var profilePath = Path.Combine(sandbox.UserProfileDirectory, "Documents", "PowerShell", "Microsoft.PowerShell_profile.ps1");
        Directory.CreateDirectory(Path.GetDirectoryName(profilePath)!);
        var initialBlock = CompositeProfileSnippetGenerator.GenerateManagedBlock(
            new ProfileSnippetSelection(IncludePsReadLine: true, IncludeStarship: false, IncludeVfox: false, IncludeZoxide: true));
        await File.WriteAllTextAsync(profilePath, initialBlock + "\n", ct);

        var policyProcessRunner = new StubPolicyProcessRunner(
            "MachinePolicy=Undefined\nUserPolicy=Undefined\nCurrentUser=RemoteSigned\n");

        var profileWriter = new ManagedProfileWriter(
            policyProcessRunner,
            AtomicFileWriter.Default,
            sandbox.ChangeJournal,
            timeProvider: sandbox.TimeProvider,
            profilePathResolverOverride: _ => ValueTask.FromResult(WinRackResult.Ok(profilePath)));

        using var vm = new VfoxSettingsViewModel(
            configStore,
            resolver,
            new ShellHookSnippetProvider(),
            sandbox.SettingsStore,
            scoopConfigStore,
            drawer,
            picker,
            clipboard,
            localizer,
            dispatcher,
            unifiedProxyService: null,
            navigationService: navigation,
            vfoxService: null,
            dialogService: dialog,
            profileWriter: profileWriter,
            shellLauncher: launcher);

        await vm.LoadCommand.ExecuteAsync(null);
        Assert.True(vm.ProfilePathResolved);
        Assert.False(vm.HasVfoxManagedHook);
        Assert.True(vm.CanWriteVfoxProfile);
        Assert.False(vm.CanRemoveVfoxProfile);

        // Effective SDK directory resolves to <vfoxHome>\sdks when storage.sdkPath is unset, with copy/open actions.
        Assert.Equal(defaultSdksDir, vm.EffectiveStorageSdkPath);
        Assert.True(vm.HasEffectiveStorageSdkFolder);
        Assert.True(vm.CopyEffectiveStorageSdkPathCommand.CanExecute(null));
        Assert.True(vm.OpenEffectiveStorageSdkPathCommand.CanExecute(null));
        vm.CopyEffectiveStorageSdkPathCommand.Execute(null);
        Assert.Equal(defaultSdksDir, clipboard.LastCopiedText);
        vm.OpenEffectiveStorageSdkPathCommand.Execute(null);
        Assert.Contains(defaultSdksDir, launcher.RevealedPaths);

        // Write vfox hook -> preserves PSReadLine and zoxide in strict order.
        await vm.WriteVfoxProfileCommand.ExecuteAsync(null);
        Assert.True(vm.HasVfoxManagedHook);
        Assert.True(vm.CanRemoveVfoxProfile);
        var contentAfterWrite = await File.ReadAllTextAsync(profilePath, ct);
        Assert.Contains("Set-PSReadLineOption", contentAfterWrite, StringComparison.Ordinal);
        Assert.Contains("vfox activate pwsh", contentAfterWrite, StringComparison.Ordinal);
        Assert.Contains("zoxide init powershell", contentAfterWrite, StringComparison.Ordinal);

        // Switch to Git Bash, Nushell, and CMD tabs -> read-only snippet preview and copy.
        vm.SelectShellTabCommand.Execute(ShellHookKind.GitBash);
        Assert.False(vm.IsPowerShellTabSelected);
        Assert.Contains("vfox activate", vm.ActiveShellSnippetPreview, StringComparison.OrdinalIgnoreCase);
        vm.CopyActiveShellSnippetCommand.Execute(null);
        Assert.Equal(vm.ActiveShellSnippetPreview, clipboard.LastCopiedText);

        vm.SelectShellTabCommand.Execute(ShellHookKind.Nushell);
        Assert.False(string.IsNullOrWhiteSpace(vm.ActiveShellSnippetPreview));
        vm.SelectShellTabCommand.Execute(ShellHookKind.CmdClink);
        Assert.False(string.IsNullOrWhiteSpace(vm.ActiveShellNotes));

        // Reveal existing profile file in Explorer.
        vm.RevealProfileFileCommand.Execute(null);
        Assert.Contains(profilePath, launcher.RevealedPaths);

        // Switch back to PowerShell and cancel removal first -> keeps vfox hook.
        vm.SelectShellTabCommand.Execute(ShellHookKind.PowerShell);
        dialog.NextConfirmationResult = false;
        await vm.RemoveVfoxProfileCommand.ExecuteAsync(null);
        Assert.True(vm.HasVfoxManagedHook);

        // Confirm removal -> PSReadLine + zoxide stay intact.
        dialog.NextConfirmationResult = true;
        await vm.RemoveVfoxProfileCommand.ExecuteAsync(null);
        Assert.False(vm.HasVfoxManagedHook);
        var contentAfterRemove = await File.ReadAllTextAsync(profilePath, ct);
        Assert.Contains("Set-PSReadLineOption", contentAfterRemove, StringComparison.Ordinal);
        Assert.DoesNotContain("vfox activate pwsh", contentAfterRemove, StringComparison.Ordinal);
        Assert.Contains("zoxide init powershell", contentAfterRemove, StringComparison.Ordinal);

        // Cancel write confirmation -> stays absent.
        dialog.CustomDialogHandler = null;
        dialog.NextCustomResult = false;
        await vm.WriteVfoxProfileCommand.ExecuteAsync(null);
        Assert.False(vm.HasVfoxManagedHook);

        // Exercise external vfox status, GPO/Updated/Pending execution policy badges, parent-dir reveal, duplicate/warning write, and writer failures.
        var missingProfilePath = Path.Combine(sandbox.RootDirectory, "missing-dir-parent", "Microsoft.PowerShell_profile.ps1");
        Directory.CreateDirectory(Path.GetDirectoryName(missingProfilePath)!);
        var stubProfileWriter = new StubVfoxProfileWriter(missingProfilePath)
        {
            NextStatus = new ManagedProfileStatus(
                ProfilePathResolved: true,
                ProfilePath: missingProfilePath,
                FileExists: false,
                HasManagedBlock: false,
                DetectedExternalComponents: [CompositeProfileSnippetGenerator.ComponentVfox],
                ExecutionPolicyStatus: PowerShellExecutionPolicyStatus.LockedByGroupPolicy,
                ManagedComponents: []),
        };
        using var edgeVm = new VfoxSettingsViewModel(
            configStore,
            resolver,
            new ShellHookSnippetProvider(),
            sandbox.SettingsStore,
            scoopConfigStore,
            drawer,
            picker,
            clipboard,
            localizer,
            dispatcher,
            unifiedProxyService: null,
            navigationService: navigation,
            vfoxService: null,
            dialogService: dialog,
            profileWriter: stubProfileWriter,
            shellLauncher: launcher);

        await edgeVm.LoadCommand.ExecuteAsync(null);
        Assert.False(edgeVm.HasVfoxManagedHook);
        Assert.Contains("externally", edgeVm.VfoxProfileBadgeText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Group Policy", edgeVm.ExecutionPolicyBadgeText, StringComparison.OrdinalIgnoreCase);

        // Parent directory reveal when profile file does not exist yet.
        edgeVm.RevealProfileFileCommand.Execute(null);
        Assert.Contains(Path.GetDirectoryName(missingProfilePath)!, launcher.RevealedPaths);

        // Write with skipped duplicate + warning message + UpdatedCurrentUser status.
        dialog.NextCustomResult = true;
        stubProfileWriter.NextWriteResult = WinRackResult.Ok(new ManagedProfileWriteResult(
            missingProfilePath,
            FileCreated: true,
            BlockInserted: true,
            BlockUpdated: false,
            SkippedDuplicateComponents: [CompositeProfileSnippetGenerator.ComponentVfox],
            ExecutionPolicyStatus: PowerShellExecutionPolicyStatus.UpdatedCurrentUser,
            SnapshotId: "snap-dup",
            WarningMessage: "GPO notice"));
        stubProfileWriter.NextStatus = stubProfileWriter.NextStatus with
        {
            HasManagedBlock = true,
            ExecutionPolicyStatus = PowerShellExecutionPolicyStatus.UpdatedCurrentUser,
            ManagedComponents = [CompositeProfileSnippetGenerator.ComponentPsReadLine, CompositeProfileSnippetGenerator.ComponentStarship, CompositeProfileSnippetGenerator.ComponentVfox, CompositeProfileSnippetGenerator.ComponentZoxide],
        };
        await edgeVm.WriteVfoxProfileCommand.ExecuteAsync(null);
        Assert.Contains("GPO notice", edgeVm.StatusMessage, StringComparison.Ordinal);
        Assert.Contains("RemoteSigned", edgeVm.ExecutionPolicyBadgeText, StringComparison.Ordinal);

        // Writer failure on write and remove surfaces ErrorBanner.
        stubProfileWriter.NextWriteResult = WinRackResult.Fail<ManagedProfileWriteResult>(WinRackErrorCode.GeneralError, "disk error");
        await edgeVm.WriteVfoxProfileCommand.ExecuteAsync(null);
        Assert.True(edgeVm.HasErrorBanner);

        dialog.NextConfirmationResult = true;
        await edgeVm.RemoveVfoxProfileCommand.ExecuteAsync(null);
        Assert.True(edgeVm.HasErrorBanner);

        // Unknown policy badge fallback.
        stubProfileWriter.NextStatus = stubProfileWriter.NextStatus with
        {
            ExecutionPolicyStatus = PowerShellExecutionPolicyStatus.Unknown,
        };
        await edgeVm.LoadCommand.ExecuteAsync(null);
        Assert.Contains("no admin", edgeVm.ExecutionPolicyBadgeText, StringComparison.OrdinalIgnoreCase);

        // Profile inspection failure surfaces ErrorBanner and invalidates stale capabilities, then recovers on next load.
        stubProfileWriter.NextInspectFailure = new WinRackFailure(WinRackErrorCode.ValidationFailed, "profile exceeds 1 MiB");
        await edgeVm.LoadCommand.ExecuteAsync(null);
        Assert.True(edgeVm.HasErrorBanner);
        Assert.False(edgeVm.ProfilePathResolved);
        Assert.False(edgeVm.HasVfoxManagedHook);

        stubProfileWriter.NextInspectFailure = null;
        await edgeVm.LoadCommand.ExecuteAsync(null);
        Assert.True(edgeVm.ProfilePathResolved);
        Assert.True(edgeVm.HasVfoxManagedHook);
    }

    [Fact]
    public async Task VfoxSettingsViewModelPreValidatesCoreSaveHandlesCustomCacheDurationAndInvalidatesStorageOnHomeChange()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        var localizer = new ErrorCodeLocalizer(new FakeLocalizationService());
        var picker = new FakeFilePickerService();
        var dispatcher = new InlineUiDispatcher();
        var clipboard = new FakeClipboardService();
        var shellLauncher = new FakeShellLauncher();
        using var drawer = new TaskDrawerViewModel(dispatcher, clipboard, localizer, sandbox.TimeProvider);

        var homeA = Path.Combine(sandbox.RootDirectory, "vfox-home-a");
        var homeB = Path.Combine(sandbox.RootDirectory, "vfox-home-b");
        var customSdkDirA = Path.Combine(sandbox.RootDirectory, "custom-sdks-a");
        Directory.CreateDirectory(homeA);
        Directory.CreateDirectory(homeB);
        var configA = Path.Combine(homeA, "config.yaml");
        var configB = Path.Combine(homeB, "config.yaml");
        await File.WriteAllTextAsync(
            configA,
            $"storage:\n  sdkPath: \"{customSdkDirA.Replace("\\", "\\\\", StringComparison.Ordinal)}\"\npath:\n  mode: baseline\ncache:\n  availableHookDuration: 12h\n",
            ct);
        await File.WriteAllTextAsync(configB, "path: [\n", ct);

        var activeEnv = new VfoxEnvironmentInfo(
            VfoxHome: homeA,
            HomeSource: VfoxHomeSource.CustomSettings,
            HasBothDotVfoxAndLegacyHome: false,
            ExecutablePath: @"C:\tools\vfox.exe",
            ExecutableSource: VfoxExecutableSource.Path,
            Version: new VfoxSemVer(1, 1, 1),
            IsVersionSupported: true,
            IsScoopManaged: false,
            ConfigFilePath: configA);
        var switchableResolver = new MutableSdksVfoxPathResolver(() => activeEnv);
        var processStub = new StubPolicyProcessRunner(string.Empty);
        var runner = new VfoxCommandRunner(
            switchableResolver,
            processStub,
            sandbox.LockManager,
            sandbox.SettingsStore,
            timeProvider: sandbox.TimeProvider,
            useFreshEnvironment: false);
        var configStore = new VfoxConfigStore(
            switchableResolver,
            runner,
            sandbox.LockManager,
            AtomicFileWriter.Default,
            sandbox.SettingsStore,
            sandbox.ChangeJournal,
            timeProvider: sandbox.TimeProvider);
        var scoopConfigStore = new ScoopConfigStore(sandbox.ScoopPathResolver, sandbox.LockManager, AtomicFileWriter.Default, sandbox.ChangeJournal);

        using var vm = new VfoxSettingsViewModel(
            configStore,
            switchableResolver,
            new ShellHookSnippetProvider(),
            sandbox.SettingsStore,
            scoopConfigStore,
            drawer,
            picker,
            clipboard,
            localizer,
            dispatcher,
            shellLauncher: shellLauncher);

        await vm.LoadCommand.ExecuteAsync(null);
        Assert.True(vm.HasLoadedConfig);
        Assert.Equal(customSdkDirA, vm.EffectiveStorageSdkPath);
        Assert.False(vm.HasEffectiveStorageSdkFolder);
        Assert.False(vm.OpenEffectiveStorageSdkPathCommand.CanExecute(null));

        // RefreshEffectiveStorageSdkFolderAvailability detects newly created directory without full reload.
        Directory.CreateDirectory(customSdkDirA);
        vm.RefreshEffectiveStorageSdkFolderAvailability();
        Assert.True(vm.HasEffectiveStorageSdkFolder);
        Assert.True(vm.OpenEffectiveStorageSdkPathCommand.CanExecute(null));

        // Custom cache duration input validates via VfoxConfigStore.ValidateConfigValue.
        Assert.True(vm.ApplyCustomCacheDurationInput("30m"));
        Assert.Equal("30m", vm.CacheAvailableHookDuration);
        Assert.Null(vm.ErrorBanner);
        Assert.False(vm.ApplyCustomCacheDurationInput("not-a-duration"));
        Assert.NotNull(vm.ErrorBanner);

        // SaveCoreConfigCommand pre-validates the whole batch before writing and preserves unsaved edits.
        vm.PathMode = VfoxPathMode.Aggressive;
        vm.RegistryAddress = "-invalid-flag";
        vm.CacheAvailableHookDuration = "24h";
        var yamlBeforeFailedSave = await File.ReadAllTextAsync(configA, ct);
        await vm.SaveCoreConfigCommand.ExecuteAsync(null);
        Assert.NotNull(vm.ErrorBanner);
        Assert.Equal("24h", vm.CacheAvailableHookDuration);
        Assert.Equal(VfoxPathMode.Aggressive, vm.PathMode);
        Assert.Equal("-invalid-flag", vm.RegistryAddress);
        Assert.Equal(yamlBeforeFailedSave, await File.ReadAllTextAsync(configA, ct));

        // Partial runtime failure after earlier steps commit must still preserve unattempted/failed field edits.
        vm.RegistryAddress = "https://mirror.example.com/index.json";
        vm.CacheAvailableHookDuration = "24h";
        processStub.FailOnArgumentContaining = "registry.address";
        await vm.SaveCoreConfigCommand.ExecuteAsync(null);
        processStub.FailOnArgumentContaining = null;
        Assert.NotNull(vm.ErrorBanner);
        Assert.Equal("24h", vm.CacheAvailableHookDuration);
        Assert.Equal("https://mirror.example.com/index.json", vm.RegistryAddress);

        // Switching to a new home whose config.yaml fails to load invalidates prior home's storage override.
        activeEnv = activeEnv with
        {
            VfoxHome = homeB,
            ConfigFilePath = configB,
        };
        await vm.LoadCommand.ExecuteAsync(null);
        Assert.False(vm.HasLoadedConfig);
        Assert.Equal(string.Empty, vm.EffectiveStorageSdkPath);
        Assert.False(vm.HasEffectiveStorageSdkFolder);
        Assert.False(vm.CopyEffectiveStorageSdkPathCommand.CanExecute(null));
        Assert.False(vm.OpenEffectiveStorageSdkPathCommand.CanExecute(null));
    }

    [Fact]
    public async Task VfoxSettingsAndOverviewSupportPluginHttpTimeoutsAndDoctorSessionIgnore()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        await sandbox.SeedScoopWorkspaceAsync(ct);

        var vfoxHome = Path.Combine(sandbox.RootDirectory, "vfox-http-home");
        Directory.CreateDirectory(vfoxHome);
        var configPath = Path.Combine(vfoxHome, "config.yaml");
        await File.WriteAllTextAsync(
            configPath,
            "path:\n  mode: baseline\nplugin:\n  http:\n    timeout: 30s\n    downloadTimeout: 5m0s\n",
            ct);

        var fakeExe = Path.Combine(vfoxHome, "vfox.exe");
        await File.WriteAllTextAsync(fakeExe, string.Empty, ct);
        var env = new VfoxEnvironmentInfo(
            vfoxHome,
            VfoxHomeSource.CustomSettings,
            HasBothDotVfoxAndLegacyHome: false,
            fakeExe,
            VfoxExecutableSource.CustomVfoxHome,
            new VfoxSemVer(1, 1, 1),
            IsVersionSupported: true,
            IsScoopManaged: false,
            ConfigFilePath: configPath);

        var resolver = new MutableSdksVfoxPathResolver(() => env);
        var processStub = new StubPolicyProcessRunner("vfox version 1.1.1");
        var runner = new VfoxCommandRunner(
            resolver,
            processStub,
            sandbox.LockManager,
            sandbox.SettingsStore,
            timeProvider: sandbox.TimeProvider,
            useFreshEnvironment: false);
        var configStore = new VfoxConfigStore(
            resolver,
            runner,
            sandbox.LockManager,
            AtomicFileWriter.Default,
            sandbox.SettingsStore,
            sandbox.ChangeJournal,
            timeProvider: sandbox.TimeProvider);
        var scoopConfigStore = new ScoopConfigStore(sandbox.ScoopPathResolver, sandbox.LockManager, AtomicFileWriter.Default, sandbox.ChangeJournal);

        var localization = new FakeLocalizationService();
        var localizer = new ErrorCodeLocalizer(localization);
        var dispatcher = new InlineUiDispatcher();
        var clipboard = new FakeClipboardService();
        var picker = new FakeFilePickerService();
        var dialog = new FakeDialogService();
        using var drawer = new TaskDrawerViewModel(dispatcher, clipboard, localizer, sandbox.TimeProvider);

        using var settingsVm = new VfoxSettingsViewModel(
            configStore,
            resolver,
            new ShellHookSnippetProvider(),
            sandbox.SettingsStore,
            scoopConfigStore,
            drawer,
            picker,
            clipboard,
            localizer,
            dispatcher);

        await settingsVm.LoadCommand.ExecuteAsync(null);
        Assert.True(settingsVm.HasLoadedConfig);
        Assert.Equal("30s", settingsVm.PluginHttpTimeout);
        Assert.Equal("5m0s", settingsVm.PluginHttpDownloadTimeout);

        // Invalid timeout fails pre-validation cleanly without invoking vfox CLI.
        settingsVm.PluginHttpTimeout = "-1";
        await settingsVm.SavePluginHttpTimeoutsCommand.ExecuteAsync(null);
        Assert.NotNull(settingsVm.ErrorBanner);
        Assert.Empty(processStub.RecordedCalls);

        // Valid update + empty unset execute `vfox config` and `vfox config --unset`.
        settingsVm.PluginHttpTimeout = "45s";
        settingsVm.PluginHttpDownloadTimeout = string.Empty;
        await settingsVm.SavePluginHttpTimeoutsCommand.ExecuteAsync(null);
        Assert.Null(settingsVm.ErrorBanner);
        Assert.NotNull(settingsVm.StatusMessage);
        Assert.Contains(processStub.RecordedCalls, static args => args.SequenceEqual(["config", "plugin.http.timeout", "45s"]));
        Assert.Contains(processStub.RecordedCalls, static args => args.SequenceEqual(["config", "--unset", "plugin.http.downloadTimeout"]));

        // Verify SdksOverviewViewModel session-scoped doctor --ignore muting and clearing.
        var issueWithSdk = new VfoxDoctorIssue(
            "sdk.drift",
            VfoxDoctorSeverity.Warning,
            "Drifted files",
            SdkName: "nodejs",
            Version: "20.11.0");
        var issueGlobal = new VfoxDoctorIssue("path.shadowed", VfoxDoctorSeverity.Warning, "Shadowed");
        Assert.Equal("sdk.drift:nodejs@20.11.0", SdksOverviewViewModel.BuildDoctorIgnoreSelector(issueWithSdk));
        Assert.Equal("path.shadowed", SdksOverviewViewModel.BuildDoctorIgnoreSelector(issueGlobal));
        Assert.Null(SdksOverviewViewModel.BuildDoctorIgnoreSelector(null));

        var fakeVfoxService = new StubSdksWorkbenchVfoxService(
            [],
            doctorReport: new VfoxDoctorReport(false, [issueWithSdk, issueGlobal], string.Empty, true));
        using var overviewVm = new SdksOverviewViewModel(
            fakeVfoxService,
            new VfoxTomlGenerator(fakeVfoxService, AtomicFileWriter.Default, sandbox.LockManager, sandbox.SettingsStore),
            drawer,
            dialog,
            picker,
            localizer,
            dispatcher);

        await overviewVm.LoadCommand.ExecuteAsync(null);
        Assert.False(overviewVm.HasSessionIgnoredDoctorFindings);

        await overviewVm.MuteDoctorFindingForRunCommand.ExecuteAsync(issueWithSdk);
        Assert.Equal(1, overviewVm.SessionIgnoredDoctorFindingCount);
        Assert.True(overviewVm.HasSessionIgnoredDoctorFindings);
        Assert.Equal(["sdk.drift:nodejs@20.11.0"], fakeVfoxService.LastIgnoredDoctorFindings);

        // Muting the same finding twice does not duplicate the selector.
        await overviewVm.MuteDoctorFindingForRunCommand.ExecuteAsync(issueWithSdk);
        Assert.Equal(1, overviewVm.SessionIgnoredDoctorFindingCount);

        await overviewVm.ClearSessionIgnoredDoctorFindingsCommand.ExecuteAsync(null);
        Assert.Equal(0, overviewVm.SessionIgnoredDoctorFindingCount);
        Assert.False(overviewVm.HasSessionIgnoredDoctorFindings);
        Assert.Null(fakeVfoxService.LastIgnoredDoctorFindings);
    }

    private sealed class MutableSdksVfoxPathResolver(Func<VfoxEnvironmentInfo> envFactory) : IVfoxPathResolver
    {
        public WinRackResult<VfoxEnvironmentInfo> ResolvePaths(WinRackSettings? settings = null)
            => WinRackResult.Ok(envFactory());

        public ValueTask<WinRackResult<VfoxEnvironmentInfo>> ProbeAsync(WinRackSettings? settings = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(envFactory()));

        public ValueTask<WinRackResult<VfoxEnvironmentInfo>> ResolveVerifiedAsync(WinRackSettings? settings = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(envFactory()));
    }

    private sealed class StubVfoxProfileWriter(string profilePath) : IManagedProfileWriter
    {
        public WinRackFailure? NextInspectFailure { get; set; }

        public ManagedProfileStatus NextStatus { get; set; } = new(
            ProfilePathResolved: true,
            ProfilePath: profilePath,
            FileExists: false,
            HasManagedBlock: false,
            DetectedExternalComponents: [],
            ExecutionPolicyStatus: PowerShellExecutionPolicyStatus.AlreadyReady,
            ManagedComponents: []);

        public WinRackResult<ManagedProfileWriteResult> NextWriteResult { get; set; } = WinRackResult.Ok(
            new ManagedProfileWriteResult(
                profilePath,
                FileCreated: true,
                BlockInserted: true,
                BlockUpdated: false,
                SkippedDuplicateComponents: [],
                ExecutionPolicyStatus: PowerShellExecutionPolicyStatus.AlreadyReady,
                SnapshotId: "snap-1"));

        public ValueTask<WinRackResult<ManagedProfileStatus>> InspectAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(NextInspectFailure is { } fail
                ? WinRackResult.Fail<ManagedProfileStatus>(fail.Code, fail.Detail, fail.Parameters)
                : WinRackResult.Ok(NextStatus));

        public ValueTask<WinRackResult<ManagedProfileWriteResult>> WriteManagedBlockAsync(
            ProfileSnippetSelection selection,
            bool ensureExecutionPolicy = true,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(NextWriteResult);

        public ValueTask<WinRackResult<ManagedProfileWriteResult>> UpdateManagedComponentsAsync(
            ProfileSnippetPatch patch,
            bool ensureExecutionPolicy = true,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(NextWriteResult);

        public ValueTask<WinRackResult<ManagedProfileRemoveResult>> RemoveManagedBlockAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new ManagedProfileRemoveResult(profilePath, true, "snap-rm")));
    }

    private sealed class StubPolicyProcessRunner(string stdout) : IProcessRunner
    {
        public string? FailOnArgumentContaining { get; set; }

        public List<IReadOnlyList<string>> RecordedCalls { get; } = [];

        public ValueTask<WinRackResult<ProcessExecutionResult>> RunAsync(
            ProcessExecutionRequest request,
            CancellationToken cancellationToken = default)
        {
            RecordedCalls.Add([.. request.Arguments]);
            if (!string.IsNullOrEmpty(FailOnArgumentContaining) &&
                request.Arguments.Any(a => a.Contains(FailOnArgumentContaining, StringComparison.OrdinalIgnoreCase)))
            {
                return ValueTask.FromResult(WinRackResult.Fail<ProcessExecutionResult>(
                    WinRackErrorCode.GeneralError,
                    $"Simulated CLI failure for {FailOnArgumentContaining}"));
            }

            return ValueTask.FromResult(WinRackResult.Ok(new ProcessExecutionResult(
                0,
                stdout,
                string.Empty,
                TimeSpan.FromMilliseconds(5))));
        }
    }

    private sealed class StubSdksVfoxPathResolver(VfoxEnvironmentInfo env) : IVfoxPathResolver
    {
        public WinRackResult<VfoxEnvironmentInfo> ResolvePaths(WinRackSettings? settings = null)
            => WinRackResult.Ok(env);

        public ValueTask<WinRackResult<VfoxEnvironmentInfo>> ProbeAsync(WinRackSettings? settings = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(env));

        public ValueTask<WinRackResult<VfoxEnvironmentInfo>> ResolveVerifiedAsync(WinRackSettings? settings = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(env));
    }

    private sealed class StubSdksPathConflictAnalyzer(PathConflictAnalysisReport report) : IPathConflictAnalyzer
    {
        public ValueTask<WinRackResult<PathConflictAnalysisReport>> AnalyzeAsync(IReadOnlyCollection<string>? additionalCommands = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(report));

        public ValueTask<WinRackResult<PathConflictAnalysisReport>> AnalyzeWithSettingsAsync(WinRackSettings? settings, IReadOnlyCollection<string>? additionalCommands = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(report));
    }

    private sealed class StubSdksUnifiedProxyService(UnifiedProxySnapshot snapshot) : IUnifiedProxyService
    {
        public ValueTask<WinRackResult<UnifiedProxySnapshot>> ReadStateAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(snapshot));

        public ValueTask<WinRackResult<UnifiedProxyApplyResult>> ApplyAsync(UnifiedProxyApplyRequest request, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new UnifiedProxyApplyResult(snapshot, false, false, null, null)));
    }

    private sealed class StubSdksWorkbenchVfoxService(
        IReadOnlyList<VfoxInstalledSdk> sdks,
        VfoxDoctorReport? doctorReport = null,
        IReadOnlyList<VfoxRemoteVersionInfo>? remoteVersions = null) : IVfoxService
    {
        private readonly List<VfoxInstalledSdk> _sdks = [.. sdks];
        private readonly VfoxEnvironmentInfo _env = new(
            VfoxHome: @"C:\vfox",
            HomeSource: VfoxHomeSource.DefaultDotVfox,
            HasBothDotVfoxAndLegacyHome: false,
            ExecutablePath: @"C:\scoop\apps\vfox\current\vfox.exe",
            ExecutableSource: VfoxExecutableSource.ScoopCurrent,
            Version: new VfoxSemVer(1, 1, 0),
            IsVersionSupported: true,
            IsScoopManaged: true,
            ConfigFilePath: @"C:\vfox\config.yaml");

        public bool OnInstallAddInstalledVersion { get; set; }

        public string? LatestConcreteVersion { get; set; }

        public string? LastUsedGlobalSpecifier { get; private set; }

        public List<(string SdkName, string Version, bool Reinstall, bool UseAfterInstall, string? AliasName)> InstallCalls { get; } = [];

        public IReadOnlyList<VfoxRemoteVersionInfo>? RemoteVersionsOverride { get; set; }

        public IReadOnlyList<VfoxAliasEntry> AliasesToReturn { get; set; } = [];

        public ValueTask<WinRackResult<VfoxEnvironmentInfo>> ProbeEnvironmentAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(_env));

        public ValueTask<WinRackResult<IReadOnlyList<VfoxInstalledSdk>>> ListInstalledSdksAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok<IReadOnlyList<VfoxInstalledSdk>>(_sdks.ToList()));

        public ValueTask<WinRackResult<IReadOnlyList<VfoxPluginInfo>>> ListAvailablePluginsAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok<IReadOnlyList<VfoxPluginInfo>>([]));

        public ValueTask<WinRackResult<IReadOnlyList<VfoxRemoteVersionInfo>>> SearchVersionsAsync(string sdkName, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(RemoteVersionsOverride ?? remoteVersions ?? []));

        public ValueTask<WinRackResult<VfoxCommandResult>> AddPluginAsync(string pluginName, string? sourceUrl = null, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));

        public ValueTask<WinRackResult<VfoxCommandResult>> UpdatePluginAsync(string pluginName, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));

        public ValueTask<WinRackResult<VfoxCommandResult>> UpdateAllPluginsAsync(Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));

        public ValueTask<WinRackResult<VfoxCommandResult>> RemovePluginAsync(string pluginName, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));

        public ValueTask<WinRackResult<VfoxCommandResult>> InstallVersionAsync(string sdkName, string version, bool reinstall = false, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => InstallVersionAsync(sdkName, version, reinstall, useAfterInstall: false, aliasName: null, onOutputLine, cancellationToken);

        public ValueTask<WinRackResult<VfoxCommandResult>> InstallVersionAsync(
            string sdkName,
            string version,
            bool reinstall,
            bool useAfterInstall,
            string? aliasName,
            Action<ProcessOutputLine>? onOutputLine = null,
            CancellationToken cancellationToken = default)
        {
            InstallCalls.Add((sdkName, version, reinstall, useAfterInstall, aliasName));
            var resolvedVersion = version.Equals("latest", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(LatestConcreteVersion)
                ? LatestConcreteVersion
                : aliasName ?? version;
            if (OnInstallAddInstalledVersion)
            {
                var idx = _sdks.FindIndex(s => string.Equals(s.SdkName, sdkName, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0 && !_sdks[idx].Versions.Any(v => string.Equals(v.Version, resolvedVersion, StringComparison.OrdinalIgnoreCase)))
                {
                    var current = _sdks[idx];
                    _sdks[idx] = current with
                    {
                        Versions = [.. current.Versions, new VfoxSdkVersionInfo(sdkName, resolvedVersion, IsCurrentGlobal: false)],
                    };
                }
            }

            return ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));
        }

        public ValueTask<WinRackResult<VfoxCommandResult>> UninstallVersionAsync(string sdkName, string version, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));

        public ValueTask<WinRackResult<VfoxCommandResult>> UseGlobalVersionAsync(string sdkName, string version, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
        {
            LastUsedGlobalSpecifier = $"{sdkName}@{version}";
            return ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty, EnvironmentBroadcastSucceeded: true)));
        }

        public ValueTask<WinRackResult<VfoxCommandResult>> UnuseGlobalVersionAsync(string sdkName, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));

        public ValueTask<WinRackResult<IReadOnlyList<VfoxAliasEntry>>> ListAliasesAsync(string? sdkName = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(AliasesToReturn));

        public ValueTask<WinRackResult<VfoxCommandResult>> SetAliasAsync(string sdkName, string aliasName, string version, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));

        public ValueTask<WinRackResult<VfoxCommandResult>> UnsetAliasAsync(string sdkName, string aliasName, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));

        public ValueTask<WinRackResult<IReadOnlyList<VfoxLinkCandidate>>> DetectExternalSdksAsync(string sdkName, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok<IReadOnlyList<VfoxLinkCandidate>>([]));

        public ValueTask<WinRackResult<VfoxCommandResult>> LinkExternalSdkAsync(string sdkName, string versionLabel, string directoryPath, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));

        public ValueTask<WinRackResult<VfoxDoctorReport>> RunDoctorAsync(CancellationToken cancellationToken = default)
        {
            LastIgnoredDoctorFindings = null;
            return ValueTask.FromResult(WinRackResult.Ok(doctorReport ?? new VfoxDoctorReport(true, [], string.Empty, true)));
        }

        public ValueTask<WinRackResult<VfoxDoctorReport>> RunDoctorAsync(
            IReadOnlyList<string>? ignoredFindings,
            CancellationToken cancellationToken = default)
        {
            LastIgnoredDoctorFindings = ignoredFindings is null ? null : [.. ignoredFindings];
            return ValueTask.FromResult(WinRackResult.Ok(doctorReport ?? new VfoxDoctorReport(true, [], string.Empty, true)));
        }

        public IReadOnlyList<string>? LastIgnoredDoctorFindings { get; private set; }

        public ValueTask<WinRackResult<VfoxCommandResult>> AdoptDoctorReceiptsAsync(Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));
    }
}
