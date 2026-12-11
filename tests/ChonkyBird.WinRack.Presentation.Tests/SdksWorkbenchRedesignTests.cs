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
            [],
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
            remoteVersions: ["21.0.5", "21.0.2", "17.0.12"]);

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

        vm.VersionSearchQuery = "17.";
        var matchedVersion = Assert.Single(vm.FilteredAvailableVersions);
        Assert.Equal("17.0.12", matchedVersion);

        vm.ManualVersionInput = "keep-manual-draft";
        var inventoryChangedCount = 0;
        vm.InventoryChanged += (_, _) => inventoryChangedCount++;
        await vm.InstallSpecificVersionCommand.ExecuteAsync("17.0.12");

        Assert.Equal(1, inventoryChangedCount);
        Assert.Equal("vfox install java@17.0.12", drawer.ActiveCommandLine);
        Assert.Equal("keep-manual-draft", vm.ManualVersionInput);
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
        public ValueTask<WinRackResult<ProcessExecutionResult>> RunAsync(
            ProcessExecutionRequest request,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new ProcessExecutionResult(
                0,
                stdout,
                string.Empty,
                TimeSpan.FromMilliseconds(5))));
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
        IReadOnlyList<string>? remoteVersions = null) : IVfoxService
    {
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

        public ValueTask<WinRackResult<VfoxEnvironmentInfo>> ProbeEnvironmentAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(_env));

        public ValueTask<WinRackResult<IReadOnlyList<VfoxInstalledSdk>>> ListInstalledSdksAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(sdks));

        public ValueTask<WinRackResult<IReadOnlyList<VfoxPluginInfo>>> ListAvailablePluginsAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok<IReadOnlyList<VfoxPluginInfo>>([]));

        public ValueTask<WinRackResult<IReadOnlyList<string>>> SearchVersionsAsync(string sdkName, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(remoteVersions ?? []));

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
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty, EnvironmentBroadcastSucceeded: true)));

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
            => ValueTask.FromResult(WinRackResult.Ok(doctorReport ?? new VfoxDoctorReport(true, [], string.Empty, true)));

        public ValueTask<WinRackResult<VfoxCommandResult>> AdoptDoctorReceiptsAsync(Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty)));
    }
}
