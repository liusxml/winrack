using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Orchestration.Diagnostics;
using ChonkyBird.WinRack.Core.Orchestration.Proxy;
using ChonkyBird.WinRack.Core.Orchestration.Terminal;
using ChonkyBird.WinRack.Core.Scoop.Checkup;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.Tests.Infrastructure;
using ChonkyBird.WinRack.Presentation.ViewModels.Onboarding;
using ChonkyBird.WinRack.Presentation.ViewModels.Overview;
using ChonkyBird.WinRack.Presentation.ViewModels.Sdks;
using ChonkyBird.WinRack.Presentation.ViewModels.Settings;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;
using ChonkyBird.WinRack.Presentation.ViewModels.Terminal;
using Xunit;

namespace ChonkyBird.WinRack.Presentation.Tests;

public sealed class PresentationViewModelHelperTests
{
    [Fact]
    public void ManagedProfileEditorHelperFormatsComponentsBadgesAndRevealsProfileOrParent()
    {
        var loc = new FakeLocalizationService();
        var all = new ProfileSnippetSelection(true, true, true, true);
        Assert.Equal("PSReadLine → Starship → vfox → zoxide", ManagedProfileEditorHelper.DescribeComponents(all));
        Assert.Equal("PSReadLine · Starship · vfox · zoxide", ManagedProfileEditorHelper.DescribeComponents(all, " · "));
        Assert.True(ManagedProfileEditorHelper.HasAnySelection(all));
        Assert.False(ManagedProfileEditorHelper.HasAnySelection(new ProfileSnippetSelection(false, false, false, false)));

        var first = new ProfileSnippetSelection(true, false, false, false);
        var added = new ProfileSnippetSelection(false, true, true, false);
        Assert.Equal(added, ManagedProfileEditorHelper.MergeWrittenSelection(null, added));
        var merged = ManagedProfileEditorHelper.MergeWrittenSelection(first, added);
        Assert.True(merged.IncludePsReadLine);
        Assert.True(merged.IncludeStarship);
        Assert.True(merged.IncludeVfox);
        Assert.False(merged.IncludeZoxide);

        Assert.Contains("Ready", ManagedProfileEditorHelper.FormatExecutionPolicyBadge(PowerShellExecutionPolicyStatus.AlreadyReady, loc), StringComparison.Ordinal);
        Assert.Contains("RemoteSigned", ManagedProfileEditorHelper.FormatExecutionPolicyBadge(PowerShellExecutionPolicyStatus.UpdatedCurrentUser, loc), StringComparison.Ordinal);
        Assert.Contains("Group Policy", ManagedProfileEditorHelper.FormatExecutionPolicyBadge(PowerShellExecutionPolicyStatus.LockedByGroupPolicy, loc), StringComparison.Ordinal);
        Assert.Contains("no admin", ManagedProfileEditorHelper.FormatExecutionPolicyBadge(PowerShellExecutionPolicyStatus.Unknown, loc), StringComparison.Ordinal);
        Assert.Equal(@"D:\profile.ps1", ManagedProfileEditorHelper.ResolveProfilePathDisplay(@"D:\profile.ps1", loc));
        Assert.Contains("$PROFILE", ManagedProfileEditorHelper.ResolveProfilePathDisplay(null, loc), StringComparison.Ordinal);
        Assert.Contains("Read-only", ManagedProfileEditorHelper.ResolveOtherShellNotes(loc), StringComparison.Ordinal);
        Assert.Equal("https://apps.microsoft.com/detail/9N0DX20HK701", ManagedProfileEditorHelper.BuildMicrosoftStoreUrl("9N0DX20HK701"));

        using var sandbox = new PresentationSandbox();
        var launcher = new FakeShellLauncher();
        ManagedProfileEditorHelper.RevealProfileOrParentDirectory(null, true, sandbox.RootDirectory);
        ManagedProfileEditorHelper.RevealProfileOrParentDirectory(launcher, false, sandbox.RootDirectory);
        ManagedProfileEditorHelper.RevealProfileOrParentDirectory(launcher, true, @"\\server\share\profile.ps1");
        Assert.Empty(launcher.RevealedPaths);

        var profileDir = Path.Combine(sandbox.RootDirectory, "PowerShell");
        Directory.CreateDirectory(profileDir);
        var missingProfile = Path.Combine(profileDir, "Microsoft.PowerShell_profile.ps1");
        ManagedProfileEditorHelper.RevealProfileOrParentDirectory(launcher, true, missingProfile);
        Assert.Single(launcher.RevealedPaths, profileDir);

        File.WriteAllText(missingProfile, "# profile");
        ManagedProfileEditorHelper.RevealProfileOrParentDirectory(launcher, true, missingProfile);
        Assert.Equal(missingProfile, launcher.RevealedPaths[^1]);
    }

    [Fact]
    public async Task ManagedProfileEditorHelperExecutesTrackedWriteAndHandlesCancellation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        var loc = new FakeLocalizationService();
        var localizer = new ErrorCodeLocalizer(loc);
        var dispatcher = new InlineUiDispatcher();
        using var drawer = new TaskDrawerViewModel(dispatcher, new FakeClipboardService(), localizer, sandbox.TimeProvider);

        var busyStates = new List<bool>();
        var clearedCount = 0;
        var executed = false;

        await ManagedProfileEditorHelper.ExecuteTrackedWriteAsync(
            dispatcher,
            drawer,
            () => false,
            busy => busyStates.Add(busy),
            () => clearedCount++,
            _ =>
            {
                executed = true;
                return Task.CompletedTask;
            },
            ct);

        Assert.True(executed);
        Assert.Equal(1, clearedCount);
        Assert.Equal([true, false], busyStates);

        busyStates.Clear();
        await ManagedProfileEditorHelper.ExecuteTrackedWriteAsync(
            dispatcher,
            drawer,
            () => false,
            busy => busyStates.Add(busy),
            () => clearedCount++,
            _ => throw new OperationCanceledException(),
            ct);

        Assert.Equal([true, false], busyStates);

        busyStates.Clear();
        await ManagedProfileEditorHelper.ExecuteTrackedWriteAsync(
            dispatcher,
            null,
            () => true,
            busy => busyStates.Add(busy),
            () => clearedCount++,
            _ => Task.CompletedTask,
            ct);
        Assert.Empty(busyStates);
    }

    [Fact]
    public void UnifiedProxyStatusHelperFormatsSummariesPreviewsSafeDisplaysAndErrors()
    {
        var loc = new FakeLocalizationService();
        var localizer = new ErrorCodeLocalizer(loc);

        Assert.Contains("off", UnifiedProxyStatusHelper.FormatSimpleProxySummary(false, true, loc), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("out of sync", UnifiedProxyStatusHelper.FormatSimpleProxySummary(true, false, loc), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("aligned", UnifiedProxyStatusHelper.FormatSimpleProxySummary(true, true, loc), StringComparison.OrdinalIgnoreCase);

        var disabledSnapshot = new UnifiedProxySnapshot(
            ScoopDetected: true,
            ScoopConfigPath: @"D:\scoop\config.json",
            ScoopProxyEnabled: false,
            ScoopProxyDisplay: null,
            ScoopUsesSystemSentinel: false,
            VfoxDetected: true,
            VfoxConfigPath: @"D:\vfox\config.yaml",
            VfoxProxyEnabled: false,
            VfoxProxyDisplay: null,
            IsAligned: true,
            EffectiveEndpointDisplay: null,
            WinRackMode: WinRackProxyMode.None,
            WinRackProxyDisplay: null,
            ScoopSyncedWithWinRack: true,
            VfoxSyncedWithWinRack: true);
        Assert.Contains("off", UnifiedProxyStatusHelper.FormatSettingsAlignmentSummary(disabledSnapshot, loc), StringComparison.OrdinalIgnoreCase);

        var outOfSyncSnapshot = disabledSnapshot with { ScoopProxyEnabled = true, IsAligned = false, WinRackMode = WinRackProxyMode.Custom };
        Assert.Contains("out of sync", UnifiedProxyStatusHelper.FormatSettingsAlignmentSummary(outOfSyncSnapshot, loc), StringComparison.OrdinalIgnoreCase);

        var systemSnapshot = disabledSnapshot with { WinRackMode = WinRackProxyMode.System };
        Assert.Contains("system proxy", UnifiedProxyStatusHelper.FormatSettingsAlignmentSummary(systemSnapshot, loc), StringComparison.OrdinalIgnoreCase);

        var customAlignedSnapshot = disabledSnapshot with { ScoopProxyEnabled = true, VfoxProxyEnabled = true, WinRackMode = WinRackProxyMode.Custom };
        Assert.Contains("aligned", UnifiedProxyStatusHelper.FormatSettingsAlignmentSummary(customAlignedSnapshot, loc), StringComparison.OrdinalIgnoreCase);

        Assert.Equal("Not detected", UnifiedProxyStatusHelper.ResolveEngineProxyDisplay(false, false, null, "Off", "Not detected"));
        Assert.Equal("On", UnifiedProxyStatusHelper.ResolveEngineProxyDisplay(true, true, null, "Off", "Not detected"));
        Assert.Equal("127.0.0.1:7890", UnifiedProxyStatusHelper.ResolveEngineProxyDisplay(true, true, "127.0.0.1:7890", "Off", "Not detected"));
        Assert.Equal("Off", UnifiedProxyStatusHelper.ResolveEngineProxyDisplay(true, false, null, "Off", "Not detected"));
        Assert.Equal("Off (127.0.0.1:7890)", UnifiedProxyStatusHelper.ResolveEngineProxyDisplay(true, false, "127.0.0.1:7890", "Off", "Not detected"));

        var sysPreview = UnifiedProxyStatusHelper.BuildProxyPreviews(WinRackProxyMode.System, null, null, false);
        Assert.Equal("default", sysPreview.ScoopPreviewDisplay);
        Assert.False(sysPreview.HasScoopSocksWarning);

        var nonePreview = UnifiedProxyStatusHelper.BuildProxyPreviews(WinRackProxyMode.None, null, null, false);
        Assert.Equal("none", nonePreview.ScoopPreviewDisplay);

        var emptyCustom = UnifiedProxyStatusHelper.BuildProxyPreviews(WinRackProxyMode.Custom, null, null, true);
        Assert.Equal("(enter proxy URL)", emptyCustom.ScoopPreviewDisplay);
        Assert.True(emptyCustom.HasScoopSocksWarning);

        var httpPreview = UnifiedProxyStatusHelper.BuildProxyPreviews(WinRackProxyMode.Custom, "http://user:pass@127.0.0.1:7890", null, false);
        Assert.Equal("***@127.0.0.1:7890", httpPreview.ScoopPreviewDisplay);
        Assert.Equal("enable: true · http://***@127.0.0.1:7890", httpPreview.VfoxPreviewDisplay);
        Assert.False(httpPreview.HasScoopSocksWarning);

        var socksPreview = UnifiedProxyStatusHelper.BuildProxyPreviews(WinRackProxyMode.Custom, "socks5://[::1]:1080", null, false);
        Assert.Equal("socks5://[::1]:1080", socksPreview.ScoopPreviewDisplay);
        Assert.True(socksPreview.HasScoopSocksWarning);

        var invalidFallback = UnifiedProxyStatusHelper.BuildProxyPreviews(WinRackProxyMode.Custom, "socks5://bad host", null, false);
        Assert.True(invalidFallback.HasScoopSocksWarning);

        Assert.Equal("Not configured", UnifiedProxyStatusHelper.FormatSafeProxyDisplay(null, loc));
        Assert.Equal("http://***@127.0.0.1:7890", UnifiedProxyStatusHelper.FormatSafeProxyDisplay("http://alice:secret@127.0.0.1:7890", loc));
        Assert.Equal("[::1]:8080", UnifiedProxyStatusHelper.FormatSafeProxyDisplay("[::1]:8080", loc));
        Assert.Contains("hidden", UnifiedProxyStatusHelper.FormatSafeProxyDisplay("://not-a-uri", loc), StringComparison.OrdinalIgnoreCase);

        var partialResult = new UnifiedProxyApplyResult(
            customAlignedSnapshot,
            ScoopUpdated: false,
            VfoxUpdated: false,
            ScoopFailure: new WinRackFailure(WinRackErrorCode.GeneralError, "scoop"),
            VfoxFailure: new WinRackFailure(WinRackErrorCode.GeneralError, "vfox"),
            SettingsUpdated: false,
            SettingsFailure: new WinRackFailure(WinRackErrorCode.GeneralError, "settings"));
        var formatted = UnifiedProxyStatusHelper.FormatPartialApplyErrors(partialResult, localizer);
        Assert.Contains("WinRack:", formatted, StringComparison.Ordinal);
        Assert.Contains("Scoop:", formatted, StringComparison.Ordinal);
        Assert.Contains("vfox:", formatted, StringComparison.Ordinal);
    }

    [Fact]
    public void OverviewAttentionBuilderBuildsAttentionItemsQuickSwitchersAndEnvironmentPills()
    {
        var loc = new FakeLocalizationService();
        var localizer = new ErrorCodeLocalizer(loc);

        var conflicts = new List<PathShadowConflict>
        {
            new(
                "node",
                new PathExecutableCandidate("node", @"C:\Program Files\nodejs\node.exe", @"C:\Program Files\nodejs", PathEntryOrigin.SystemOrUser, 0),
                [new PathExecutableCandidate("node", @"D:\vfox\node.exe", @"D:\vfox", PathEntryOrigin.VfoxManaged, 1)],
                InvolvesVfox: true,
                InvolvesScoop: false,
                InvolvesWinRackRun: false,
                IsIgnoredByVfox: false,
                Summary: "Shadowed"),
        };

        var checkupReport = new CheckupReport(
            DateTimeOffset.UnixEpoch,
            new CheckupContext(null, new WinRackSettings(), null, [], [], @"D:\data"),
            [
                new CheckupItemResult("baseline.aria2", CheckupRuleCategory.Baseline, "aria2", "Missing aria2", CheckupSeverity.Warning, RequiresElevation: false, CanAutoFix: true, IsDismissed: false, RemediationHint: "Install aria2"),
                new CheckupItemResult("system.devmode", CheckupRuleCategory.SystemHealth, "DevMode", "Disabled", CheckupSeverity.Error, RequiresElevation: true, CanAutoFix: false, IsDismissed: false, RemediationHint: "Enable"),
                new CheckupItemResult("baseline.dismissed", CheckupRuleCategory.Baseline, "Dismissed", "Ignored", CheckupSeverity.Warning, RequiresElevation: false, CanAutoFix: false, IsDismissed: true, RemediationHint: "None"),
            ],
            [],
            PassCount: 0,
            WarningCount: 1,
            ErrorCount: 1,
            DismissedCount: 1);

        var terminalSnapshot = new TerminalInfraSnapshot(
            WindowsTerminalInstalled: false,
            WindowsTerminalPath: null,
            IsDefaultTerminalConfigured: false,
            PowerShell7Installed: false,
            PowerShell7Path: null,
            PowerShell7Version: null,
            IsPowerShell7ScoopManaged: false,
            WinGetAvailable: true,
            WinGetPath: @"C:\Windows\System32\winget.exe",
            KitComponents:
            [
                new TerminalKitComponentStatus("starship", "main", "Starship", true, "1.24.0"),
                new TerminalKitComponentStatus("zoxide", "main", "zoxide", false),
            ],
            EnvironmentSettings: new PowerShellEnvironmentSettings(false, false));

        var storage = new ScoopStorageMetrics(150L * 1024 * 1024, 12, 6, 3);
        var items = OverviewAttentionBuilder.BuildAttentionItems(
            conflicts,
            checkupReport,
            brokenShortcuts: 2,
            proxyAligned: false,
            storage,
            terminalSnapshot,
            localizer);

        Assert.Equal(7, items.Count);
        Assert.Contains(items, i => i.TargetPage == AppPageKey.Sdks && i.Severity == OverviewAttentionSeverity.Warning);
        Assert.Contains(items, i => i.TargetPage == AppPageKey.Run && i.Severity == OverviewAttentionSeverity.Error);
        Assert.Contains(items, i => i.TargetPage == AppPageKey.Settings);
        Assert.Contains(items, i => i.TargetPage == AppPageKey.Terminal);
        Assert.Contains(items, i => i.RequiresElevation);

        var sdks = new List<VfoxInstalledSdk>
        {
            new("nodejs", "22.12.0",
            [
                new VfoxSdkVersionInfo("nodejs", "22.12.0", IsCurrentGlobal: true, IsLinkedExternal: false),
                new VfoxSdkVersionInfo("nodejs", "20.18.0", IsCurrentGlobal: false, IsLinkedExternal: true),
            ]),
            new("python", null, []),
        };
        var switchers = OverviewAttentionBuilder.BuildSdkQuickSwitchItems(sdks, loc);
        Assert.Equal(2, switchers.Count);
        Assert.Equal("v22.12.0", switchers[0].ActiveBadgeText);
        Assert.Equal("22.12.0", switchers[0].SelectedOption.VersionValue);
        Assert.Contains("(linked)", switchers[0].VersionOptions[2].DisplayLabel, StringComparison.Ordinal);
        Assert.Equal("Inactive", switchers[1].ActiveBadgeText);

        Assert.Contains("Unset", OverviewAttentionBuilder.FormatGlobalSwitchStatus("nodejs", null, false, loc), StringComparison.Ordinal);
        Assert.Contains("broadcasted", OverviewAttentionBuilder.FormatGlobalSwitchStatus("nodejs", "22.12.0", true, loc), StringComparison.Ordinal);
        Assert.Contains("22.12.0", OverviewAttentionBuilder.FormatGlobalSwitchStatus("nodejs", "22.12.0", false, loc), StringComparison.Ordinal);

        Assert.Equal("path.mode: baseline", OverviewAttentionBuilder.FormatVfoxPathModeBadge(VfoxPathMode.Baseline));
        Assert.Equal("path.mode: aggressive", OverviewAttentionBuilder.FormatVfoxPathModeBadge(VfoxPathMode.Aggressive));
        Assert.Equal("path.mode: legacy", OverviewAttentionBuilder.FormatVfoxPathModeBadge(VfoxPathMode.Legacy));
        Assert.Equal(string.Empty, OverviewAttentionBuilder.FormatVfoxPathModeBadge(null));

        Assert.False(OverviewAttentionBuilder.FormatWtPill(null, loc).Ready);
        Assert.False(OverviewAttentionBuilder.FormatWtPill(terminalSnapshot, loc).Ready);
        Assert.True(OverviewAttentionBuilder.FormatWtPill(terminalSnapshot with { WindowsTerminalInstalled = true, IsDefaultTerminalConfigured = false }, loc).Ready);
        Assert.True(OverviewAttentionBuilder.FormatWtPill(terminalSnapshot with { WindowsTerminalInstalled = true, IsDefaultTerminalConfigured = true }, loc).Ready);

        Assert.False(OverviewAttentionBuilder.FormatPwshPill(null, loc).Ready);
        Assert.False(OverviewAttentionBuilder.FormatPwshPill(terminalSnapshot, loc).Ready);
        Assert.Equal(("PowerShell v7.5.0 (Scoop)", true), OverviewAttentionBuilder.FormatPwshPill(terminalSnapshot with { PowerShell7Installed = true, PowerShell7Version = "7.5.0", IsPowerShell7ScoopManaged = true }, loc));
        Assert.Equal(("PowerShell 7+", true), OverviewAttentionBuilder.FormatPwshPill(terminalSnapshot with { PowerShell7Installed = true, PowerShell7Version = null, IsPowerShell7ScoopManaged = false }, loc));

        var vfoxEnv = new VfoxEnvironmentInfo(
            @"D:\vfox",
            VfoxHomeSource.EnvironmentVariable,
            HasBothDotVfoxAndLegacyHome: false,
            @"D:\scoop\shims\vfox.exe",
            VfoxExecutableSource.CustomVfoxHome,
            new VfoxSemVer(1, 1, 1),
            IsVersionSupported: true,
            IsScoopManaged: true,
            @"D:\vfox\config.yaml");
        Assert.Contains("Not detected", OverviewAttentionBuilder.FormatVfoxPill(null, false, string.Empty, loc), StringComparison.Ordinal);
        Assert.Equal("vfox v1.1.1", OverviewAttentionBuilder.FormatVfoxPill(vfoxEnv, true, "v1.1.1", loc));

        var scoopRoots = new ScoopRootResolution(@"D:\scoop", ScoopRootSource.EnvironmentVariable, true, @"C:\ProgramData\scoop", false);
        var installedApps = new List<ScoopInstalledApp>
        {
            new("vfox", ScoopScope.User, "1.1.1", @"D:\scoop\apps\vfox", @"D:\scoop\apps\vfox\current", @"D:\scoop\persist\vfox", "main", "64bit", null, null, null, [], new ScoopPrimaryExecutableResolution(null, [], false), false, null),
        };
        Assert.Equal("1.1.1", OverviewAttentionBuilder.ResolveMatchingScoopVfoxVersion(vfoxEnv, scoopRoots, installedApps));
        Assert.Equal("v1.1.1", OverviewAttentionBuilder.ResolveVfoxStatusLabel(vfoxEnv, true, null, loc));
        Assert.Equal("v1.1.0", OverviewAttentionBuilder.ResolveVfoxStatusLabel(vfoxEnv with { Version = null }, true, "v1.1.0", loc));
        Assert.Equal("Installed", OverviewAttentionBuilder.ResolveVfoxStatusLabel(vfoxEnv with { Version = null }, true, null, loc));
        Assert.Equal("Not detected", OverviewAttentionBuilder.ResolveVfoxStatusLabel(null, false, null, loc));

        Assert.Contains("clean", OverviewAttentionBuilder.FormatStorageSummary(null, loc), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("150.0 MB", OverviewAttentionBuilder.FormatStorageSummary(storage, loc), StringComparison.Ordinal);
        Assert.Equal(string.Empty, OverviewAttentionBuilder.FormatTerminalSummary(null, loc));
        Assert.Contains("1/2", OverviewAttentionBuilder.FormatTerminalSummary(terminalSnapshot, loc), StringComparison.Ordinal);
        Assert.Contains("v7.5.0", OverviewAttentionBuilder.FormatTerminalSummary(terminalSnapshot with { PowerShell7Installed = true, PowerShell7Version = "7.5.0" }, loc), StringComparison.Ordinal);
        Assert.Contains("ready", OverviewAttentionBuilder.FormatTerminalSummary(terminalSnapshot with { WindowsTerminalInstalled = true, PowerShell7Installed = true, PowerShell7Version = null }, loc), StringComparison.Ordinal);

        Assert.Equal("512 B", OverviewAttentionBuilder.FormatByteSize(512));
        Assert.Equal("2.0 KB", OverviewAttentionBuilder.FormatByteSize(2048));
        Assert.Equal("3.0 MB", OverviewAttentionBuilder.FormatByteSize(3L * 1024 * 1024));
        Assert.Equal("1.50 GB", OverviewAttentionBuilder.FormatByteSize((long)(1.5 * 1024 * 1024 * 1024)));
    }

    [Fact]
    public void SdkVersionCatalogHelperFiltersNormalizesAndSyncsCatalogCollections()
    {
        var loc = new FakeLocalizationService();

        Assert.Equal("22.12.0", SdkVersionCatalogHelper.NormalizeVersionKey("v22.12.0"));
        Assert.Equal("22.12.0", SdkVersionCatalogHelper.NormalizeVersionKey(" V22.12.0 "));
        Assert.Equal("lts", SdkVersionCatalogHelper.NormalizeVersionKey("lts"));

        var sdks = new List<VfoxInstalledSdk>
        {
            new("nodejs", "22.12.0", [new VfoxSdkVersionInfo("nodejs", "22.12.0", true, false)]),
            new("python", "3.13.1", [new VfoxSdkVersionInfo("python", "3.13.1", true, false)]),
        };
        Assert.Equal(2, SdkVersionCatalogHelper.FilterInstalledSdks(sdks, null).Count());
        Assert.Single(SdkVersionCatalogHelper.FilterInstalledSdks(sdks, "3.13"));

        var aliases = new List<VfoxAliasEntry>
        {
            new("nodejs", "lts", "22.12.0"),
            new("nodejs", "work", "22.12.0"),
        };
        var rows = SdkVersionCatalogHelper.BuildInstalledVersionRows(sdks[0].Versions, aliases);
        var row = Assert.Single(rows);
        Assert.Equal("lts · work", row.AliasesDisplay);

        var remote = new List<VfoxRemoteVersionInfo>
        {
            new("v22.12.0", "LTS", IsInstalled: false),
            new("v23.5.0", null, IsInstalled: false),
        };
        Assert.False(SdkVersionCatalogHelper.TrySyncRemoteVersionInstalledFlags([], sdks[0], out _));
        Assert.True(SdkVersionCatalogHelper.TrySyncRemoteVersionInstalledFlags(remote, sdks[0], out var syncedRemote));
        Assert.True(syncedRemote[0].IsInstalled);
        Assert.False(syncedRemote[1].IsInstalled);
        Assert.False(SdkVersionCatalogHelper.TrySyncRemoteVersionInstalledFlags(syncedRemote, sdks[0], out _));

        Assert.Single(SdkVersionCatalogHelper.FilterAvailableVersions(syncedRemote, null, ltsOnly: true));
        Assert.Single(SdkVersionCatalogHelper.FilterAvailableVersions(syncedRemote, "23.5", ltsOnly: false));
        Assert.Equal(string.Empty, SdkVersionCatalogHelper.FormatAvailableVersionsSummary(0, 0, loc));
        Assert.Equal("2 versions", SdkVersionCatalogHelper.FormatAvailableVersionsSummary(2, 2, loc));
        Assert.Equal("1 / 2 versions", SdkVersionCatalogHelper.FormatAvailableVersionsSummary(1, 2, loc));

        var plugins = new List<VfoxPluginInfo>
        {
            new("nodejs", "Runtime", "https://example.com/nodejs", IsInstalled: false),
            new("golang", "Compiled", "https://example.com/go", IsInstalled: false),
        };
        Assert.True(SdkVersionCatalogHelper.TrySyncPluginInstalledFlags(plugins, sdks, out var syncedPlugins));
        Assert.True(syncedPlugins[0].IsInstalled);
        Assert.False(syncedPlugins[1].IsInstalled);
        Assert.False(SdkVersionCatalogHelper.TrySyncPluginInstalledFlags(syncedPlugins, sdks, out _));
        Assert.Single(SdkVersionCatalogHelper.FilterPlugins(syncedPlugins, "Compiled"));
        Assert.Equal(2, SdkVersionCatalogHelper.FilterPlugins(syncedPlugins, "  ").Count());
    }

    [Fact]
    public void OnboardingBootstrapPlanHelperBuildsSelectionsRuleIdsAndKitLists()
    {
        Assert.True(OnboardingBootstrapPlanHelper.IsInspectorFixedNtfs(_ => (true, "NTFS"), @"D:\"));
        Assert.False(OnboardingBootstrapPlanHelper.IsInspectorFixedNtfs(_ => (true, "FAT32"), @"D:\"));
        Assert.False(OnboardingBootstrapPlanHelper.IsInspectorFixedNtfs(_ => (false, "NTFS"), @"D:\"));

        var profileSelection = OnboardingBootstrapPlanHelper.BuildProfileSnippetSelection(
            autoWriteTerminalProfile: true,
            installKitStarship: true,
            enableVfox: true,
            autoWriteVfoxProfile: true,
            installKitZoxide: false);
        Assert.True(profileSelection.IncludePsReadLine);
        Assert.True(profileSelection.IncludeStarship);
        Assert.True(profileSelection.IncludeVfox);
        Assert.False(profileSelection.IncludeZoxide);

        var fallback = OnboardingBootstrapPlanHelper.BuildManualFallbackProfileSelection(true, false, true);
        Assert.True(fallback.IncludePsReadLine);
        Assert.True(fallback.IncludeStarship);
        Assert.False(fallback.IncludeVfox);
        Assert.True(fallback.IncludeZoxide);

        var unwritten = OnboardingBootstrapPlanHelper.BuildUnwrittenManualProfileSelection(
            appliedManagedProfileBlock: null,
            detectedExternalComponents: [CompositeProfileSnippetGenerator.ComponentStarship],
            managedProfileWritten: false,
            lastWrittenProfileSelection: null,
            profileManagedBlockExists: false,
            installKitStarship: true,
            enableVfox: true,
            installKitZoxide: true);
        Assert.True(unwritten.IncludePsReadLine);
        Assert.False(unwritten.IncludeStarship);
        Assert.True(unwritten.IncludeVfox);
        Assert.True(unwritten.IncludeZoxide);

        var rules = OnboardingBootstrapPlanHelper.BuildSelectedBaselineRuleIds(true, true, true, true);
        Assert.Equal(4, rules.Length);
        Assert.Empty(OnboardingBootstrapPlanHelper.BuildSelectedBaselineRuleIds(false, false, false, false));

        var kit = OnboardingBootstrapPlanHelper.BuildSelectedTerminalKitPackages(true, true, true, true, true);
        Assert.Equal(["starship", "zoxide", "fzf", "bat", "JetBrainsMono-NF"], kit);
        Assert.Empty(OnboardingBootstrapPlanHelper.BuildSelectedTerminalKitPackages(false, false, false, false, false));
    }
}
