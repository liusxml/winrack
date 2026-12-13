using System.Text;
using ChonkyBird.WinRack.Core.DependencyInjection;
using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Localization;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Scoop.Config;
using ChonkyBird.WinRack.Core.Scoop.Paths;
using ChonkyBird.WinRack.Core.Vfox.Abstractions;
using ChonkyBird.WinRack.Core.Vfox.Config;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Core.Vfox.Paths;
using ChonkyBird.WinRack.Core.Vfox.ProjectExport;
using ChonkyBird.WinRack.Core.Vfox.Runner;
using ChonkyBird.WinRack.Core.Vfox.ShellHooks;
using ChonkyBird.WinRack.Presentation.DependencyInjection;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.Tests.Infrastructure;
using ChonkyBird.WinRack.Presentation.ViewModels.Sdks;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace ChonkyBird.WinRack.Presentation.Tests;

public sealed class SdksViewModelTests
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private sealed class StubVfoxService : IVfoxService
    {
        public Func<CancellationToken, WinRackResult<VfoxEnvironmentInfo>> OnProbe { get; set; } =
            static _ => WinRackResult.Ok(new VfoxEnvironmentInfo(
                VfoxHome: @"C:\vfox",
                HomeSource: VfoxHomeSource.DefaultDotVfox,
                HasBothDotVfoxAndLegacyHome: true,
                ExecutablePath: @"C:\scoop\apps\vfox\current\vfox.exe",
                ExecutableSource: VfoxExecutableSource.ScoopCurrent,
                Version: new VfoxSemVer(1, 1, 0),
                IsVersionSupported: true,
                IsScoopManaged: true,
                ConfigFilePath: @"C:\vfox\config.yaml"));

        public Func<CancellationToken, WinRackResult<IReadOnlyList<VfoxInstalledSdk>>> OnListInstalled { get; set; } =
            static _ => WinRackResult.Ok<IReadOnlyList<VfoxInstalledSdk>>([]);

        public Func<CancellationToken, WinRackResult<IReadOnlyList<VfoxPluginInfo>>> OnListAvailable { get; set; } =
            static _ => WinRackResult.Ok<IReadOnlyList<VfoxPluginInfo>>([]);

        public Func<string, CancellationToken, WinRackResult<IReadOnlyList<VfoxRemoteVersionInfo>>> OnSearchVersions { get; set; } =
            static (_, _) => WinRackResult.Ok<IReadOnlyList<VfoxRemoteVersionInfo>>([]);

        public Func<string?, CancellationToken, WinRackResult<IReadOnlyList<VfoxAliasEntry>>> OnListAliases { get; set; } =
            static (_, _) => WinRackResult.Ok<IReadOnlyList<VfoxAliasEntry>>([]);

        public Func<string, CancellationToken, WinRackResult<IReadOnlyList<VfoxLinkCandidate>>> OnDetectExternal { get; set; } =
            static (_, _) => WinRackResult.Ok<IReadOnlyList<VfoxLinkCandidate>>([]);

        public Func<CancellationToken, WinRackResult<VfoxDoctorReport>> OnDoctor { get; set; } =
            static _ => WinRackResult.Ok(new VfoxDoctorReport(true, [], string.Empty, true));

        public Func<string, Action<ProcessOutputLine>?, CancellationToken, WinRackResult<VfoxCommandResult>> OnMutation { get; set; } =
            static (_, onLine, _) =>
            {
                onLine?.Invoke(new ProcessOutputLine("ok", IsStandardError: false));
                return WinRackResult.Ok(new VfoxCommandResult(0, "ok", string.Empty, EnvironmentBroadcastSucceeded: true));
            };

        public int AvailablePluginsCallCount { get; private set; }

        public List<string> Invocations { get; } = [];

        public ValueTask<WinRackResult<VfoxEnvironmentInfo>> ProbeEnvironmentAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Invocations.Add("probe");
            return ValueTask.FromResult(OnProbe(cancellationToken));
        }

        public ValueTask<WinRackResult<IReadOnlyList<VfoxInstalledSdk>>> ListInstalledSdksAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Invocations.Add("list");
            return ValueTask.FromResult(OnListInstalled(cancellationToken));
        }

        public ValueTask<WinRackResult<IReadOnlyList<VfoxPluginInfo>>> ListAvailablePluginsAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AvailablePluginsCallCount++;
            Invocations.Add("available");
            return ValueTask.FromResult(OnListAvailable(cancellationToken));
        }

        public ValueTask<WinRackResult<IReadOnlyList<VfoxRemoteVersionInfo>>> SearchVersionsAsync(string sdkName, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Invocations.Add($"search:{sdkName}");
            return ValueTask.FromResult(OnSearchVersions(sdkName, cancellationToken));
        }

        public ValueTask<WinRackResult<VfoxCommandResult>> AddPluginAsync(
            string pluginName,
            string? sourceUrl = null,
            Action<ProcessOutputLine>? onOutputLine = null,
            CancellationToken cancellationToken = default)
        {
            var tag = $"add:{pluginName}:{sourceUrl}";
            Invocations.Add(tag);
            return ValueTask.FromResult(OnMutation(tag, onOutputLine, cancellationToken));
        }

        public ValueTask<WinRackResult<VfoxCommandResult>> RemovePluginAsync(
            string pluginName,
            Action<ProcessOutputLine>? onOutputLine = null,
            CancellationToken cancellationToken = default)
        {
            var tag = $"remove:{pluginName}";
            Invocations.Add(tag);
            return ValueTask.FromResult(OnMutation(tag, onOutputLine, cancellationToken));
        }

        public ValueTask<WinRackResult<VfoxCommandResult>> UpdatePluginAsync(
            string pluginName,
            Action<ProcessOutputLine>? onOutputLine = null,
            CancellationToken cancellationToken = default)
        {
            var tag = $"update:{pluginName}";
            Invocations.Add(tag);
            return ValueTask.FromResult(OnMutation(tag, onOutputLine, cancellationToken));
        }

        public ValueTask<WinRackResult<VfoxCommandResult>> UpdateAllPluginsAsync(
            Action<ProcessOutputLine>? onOutputLine = null,
            CancellationToken cancellationToken = default)
        {
            const string tag = "update-all";
            Invocations.Add(tag);
            return ValueTask.FromResult(OnMutation(tag, onOutputLine, cancellationToken));
        }

        public ValueTask<WinRackResult<VfoxCommandResult>> InstallVersionAsync(
            string sdkName,
            string version,
            bool reinstall = false,
            Action<ProcessOutputLine>? onOutputLine = null,
            CancellationToken cancellationToken = default)
        {
            var tag = $"install:{sdkName}@{version}:reinstall={reinstall}";
            Invocations.Add(tag);
            return ValueTask.FromResult(OnMutation(tag, onOutputLine, cancellationToken));
        }

        public ValueTask<WinRackResult<VfoxCommandResult>> UninstallVersionAsync(
            string sdkName,
            string version,
            Action<ProcessOutputLine>? onOutputLine = null,
            CancellationToken cancellationToken = default)
        {
            var tag = $"uninstall:{sdkName}@{version}";
            Invocations.Add(tag);
            return ValueTask.FromResult(OnMutation(tag, onOutputLine, cancellationToken));
        }

        public ValueTask<WinRackResult<VfoxCommandResult>> UseGlobalVersionAsync(
            string sdkName,
            string version,
            Action<ProcessOutputLine>? onOutputLine = null,
            CancellationToken cancellationToken = default)
        {
            var tag = $"use:{sdkName}@{version}";
            Invocations.Add(tag);
            return ValueTask.FromResult(OnMutation(tag, onOutputLine, cancellationToken));
        }

        public ValueTask<WinRackResult<VfoxCommandResult>> UnuseGlobalVersionAsync(
            string sdkName,
            Action<ProcessOutputLine>? onOutputLine = null,
            CancellationToken cancellationToken = default)
        {
            var tag = $"unuse:{sdkName}";
            Invocations.Add(tag);
            return ValueTask.FromResult(OnMutation(tag, onOutputLine, cancellationToken));
        }

        public ValueTask<WinRackResult<IReadOnlyList<VfoxAliasEntry>>> ListAliasesAsync(string? sdkName = null, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Invocations.Add($"alias-list:{sdkName}");
            return ValueTask.FromResult(OnListAliases(sdkName, cancellationToken));
        }

        public ValueTask<WinRackResult<VfoxCommandResult>> SetAliasAsync(
            string sdkName,
            string aliasName,
            string version,
            Action<ProcessOutputLine>? onOutputLine = null,
            CancellationToken cancellationToken = default)
        {
            var tag = $"alias-set:{sdkName}@{aliasName}={version}";
            Invocations.Add(tag);
            return ValueTask.FromResult(OnMutation(tag, onOutputLine, cancellationToken));
        }

        public ValueTask<WinRackResult<VfoxCommandResult>> UnsetAliasAsync(
            string sdkName,
            string aliasName,
            Action<ProcessOutputLine>? onOutputLine = null,
            CancellationToken cancellationToken = default)
        {
            var tag = $"alias-unset:{sdkName}@{aliasName}";
            Invocations.Add(tag);
            return ValueTask.FromResult(OnMutation(tag, onOutputLine, cancellationToken));
        }

        public ValueTask<WinRackResult<IReadOnlyList<VfoxLinkCandidate>>> DetectExternalSdksAsync(string sdkName, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Invocations.Add($"link-detect:{sdkName}");
            return ValueTask.FromResult(OnDetectExternal(sdkName, cancellationToken));
        }

        public ValueTask<WinRackResult<VfoxCommandResult>> LinkExternalSdkAsync(
            string sdkName,
            string versionLabel,
            string directoryPath,
            Action<ProcessOutputLine>? onOutputLine = null,
            CancellationToken cancellationToken = default)
        {
            var tag = $"link:{sdkName}@{versionLabel}={directoryPath}";
            Invocations.Add(tag);
            return ValueTask.FromResult(OnMutation(tag, onOutputLine, cancellationToken));
        }

        public ValueTask<WinRackResult<VfoxDoctorReport>> RunDoctorAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Invocations.Add("doctor");
            return ValueTask.FromResult(OnDoctor(cancellationToken));
        }

        public ValueTask<WinRackResult<VfoxCommandResult>> AdoptDoctorReceiptsAsync(
            Action<ProcessOutputLine>? onOutputLine = null,
            CancellationToken cancellationToken = default)
        {
            const string tag = "doctor-adopt";
            Invocations.Add(tag);
            return ValueTask.FromResult(OnMutation(tag, onOutputLine, cancellationToken));
        }
    }

    private sealed class StubTomlGenerator : IVfoxTomlGenerator
    {
        public ValueTask<WinRackResult<VfoxTomlGenerationResult>> GenerateAsync(
            string projectDirectory,
            IReadOnlyList<VfoxTomlSelection> selections,
            VfoxTomlWriteMode writeMode = VfoxTomlWriteMode.IncrementalMerge,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxTomlGenerationResult(
                Path.Combine(projectDirectory, ".vfox.toml"),
                writeMode,
                FileExistedBefore: false,
                ResolvedTools: selections.ToDictionary(static s => s.SdkName, static s => s.SelectedVersionOrAlias, StringComparer.OrdinalIgnoreCase),
                Content: "[tools]\n")));

        public ValueTask<WinRackResult<VfoxTomlGenerationResult>> RenderPreviewAsync(
            IReadOnlyList<VfoxTomlSelection> selections,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxTomlGenerationResult(
                string.Empty,
                VfoxTomlWriteMode.FullOverwrite,
                FileExistedBefore: false,
                ResolvedTools: selections.ToDictionary(static s => s.SdkName, static s => s.SelectedVersionOrAlias, StringComparer.OrdinalIgnoreCase),
                Content: "[tools]\n")));
    }

    [Fact]
    public async Task SdksOverviewViewModelProbesEnvironmentFiltersGlobalSwitchesRunsDoctorAndReportsExport()
    {
        var localization = new FakeLocalizationService { CurrentLanguage = WinRackLanguage.EnUs };
        var localizer = new ErrorCodeLocalizer(localization);
        var dispatcher = new InlineUiDispatcher();
        var clipboard = new FakeClipboardService();
        var dialog = new FakeDialogService();
        var picker = new FakeFilePickerService();
        using var taskDrawer = new TaskDrawerViewModel(dispatcher, clipboard, localizer);
        var service = new StubVfoxService();

        using var vm = new SdksOverviewViewModel(service, new StubTomlGenerator(), taskDrawer, dialog, picker, localizer, dispatcher);

        // 1. Missing vfox state.
        service.OnProbe = static _ => WinRackResult.Ok(new VfoxEnvironmentInfo(
            null,
            VfoxHomeSource.None,
            false,
            null,
            VfoxExecutableSource.None,
            null,
            false,
            false,
            null));
        await vm.LoadCommand.ExecuteAsync(null);
        Assert.True(vm.IsVfoxMissing);
        Assert.False(vm.IsVfoxAvailable);
        Assert.False(vm.IsVfoxTooOld);
        Assert.Equal("Not configured", vm.VfoxHomeDisplay);

        // 2. Unreadable vfox version vs outdated vfox (< 1.1.0).
        service.OnProbe = static _ => WinRackResult.Ok(new VfoxEnvironmentInfo(
            @"C:\vfox",
            VfoxHomeSource.EnvironmentVariable,
            false,
            @"C:\tools\vfox.exe",
            VfoxExecutableSource.Path,
            null,
            false,
            false,
            @"C:\vfox\config.yaml"));
        await vm.LoadCommand.ExecuteAsync(null);
        Assert.True(vm.IsVfoxVersionUnreadable);
        Assert.False(vm.IsVfoxTooOld);
        Assert.False(vm.IsVfoxAvailable);
        Assert.DoesNotContain("unknown", vm.EnvironmentSummaryText, StringComparison.OrdinalIgnoreCase);

        service.OnProbe = static _ => WinRackResult.Ok(new VfoxEnvironmentInfo(
            @"C:\vfox",
            VfoxHomeSource.EnvironmentVariable,
            false,
            @"C:\tools\vfox.exe",
            VfoxExecutableSource.Path,
            new VfoxSemVer(1, 0, 9),
            false,
            false,
            @"C:\vfox\config.yaml"));
        await vm.LoadCommand.ExecuteAsync(null);
        Assert.False(vm.IsVfoxVersionUnreadable);
        Assert.True(vm.IsVfoxTooOld);
        Assert.False(vm.IsVfoxAvailable);

        // 3. Probe error propagates to ErrorBanner.
        service.OnProbe = static _ => WinRackResult.Fail<VfoxEnvironmentInfo>(WinRackErrorCode.GeneralError, "probe-err");
        await vm.LoadCommand.ExecuteAsync(null);
        Assert.True(vm.HasErrorBanner);

        // 4. Healthy vfox with dual-home warning, SDK inventory, filtering & selection preservation.
        service.OnProbe = static _ => WinRackResult.Ok(new VfoxEnvironmentInfo(
            @"C:\Users\dev\.vfox",
            VfoxHomeSource.DefaultDotVfox,
            HasBothDotVfoxAndLegacyHome: true,
            @"C:\scoop\apps\vfox\current\vfox.exe",
            VfoxExecutableSource.ScoopCurrent,
            new VfoxSemVer(1, 1, 0),
            IsVersionSupported: true,
            IsScoopManaged: true,
            ConfigFilePath: @"C:\Users\dev\.vfox\config.yaml"));

        var nodeGlobal = new VfoxSdkVersionInfo("nodejs", "20.11.0", IsCurrentGlobal: true);
        var nodeOther = new VfoxSdkVersionInfo("nodejs", "18.20.4", IsCurrentGlobal: false);
        var javaLinked = new VfoxSdkVersionInfo("java", "21.0.2", IsCurrentGlobal: false, IsLinkedExternal: true, RawLabel: "21.0.2 (linked)");
        service.OnListInstalled = _ => WinRackResult.Ok<IReadOnlyList<VfoxInstalledSdk>>(
        [
            new VfoxInstalledSdk("nodejs", "20.11.0", [nodeGlobal, nodeOther]),
            new VfoxInstalledSdk("java", null, [javaLinked]),
        ]);
        service.OnListAliases = static (_, _) => WinRackResult.Ok<IReadOnlyList<VfoxAliasEntry>>(
            [new VfoxAliasEntry("nodejs", "lts", "20.11.0")]);

        await vm.LoadCommand.ExecuteAsync(null);
        Assert.True(vm.IsVfoxAvailable);
        Assert.True(vm.IsScoopManaged);
        Assert.True(vm.HasDualHomeNotice);
        Assert.True(vm.HasInstalledSdks);
        Assert.Equal(2, vm.FilteredSdks.Count);
        Assert.Equal("nodejs", vm.SelectedSdk?.SdkName);
        Assert.Equal(2, vm.SelectedSdkVersions.Count);

        vm.SearchQuery = "21.0.2";
        var filteredJava = Assert.Single(vm.FilteredSdks);
        Assert.Equal("java", filteredJava.SdkName);
        Assert.Equal("java", vm.SelectedSdk?.SdkName);

        vm.SearchQuery = string.Empty;
        Assert.Equal(2, vm.FilteredSdks.Count);
        vm.SelectedSdk = vm.FilteredSdks[0];

        // 5. Global switch (broadcast true & false) + Unuse executes directly without modal confirmation (Plan A).
        await vm.UseGlobalVersionCommand.ExecuteAsync(nodeOther);
        Assert.Contains("use:nodejs@18.20.4", service.Invocations);
        Assert.Contains("WM_SETTINGCHANGE", vm.StatusMessage, StringComparison.Ordinal);

        service.OnMutation = static (_, _, _) => WinRackResult.Ok(
            new VfoxCommandResult(0, "ok", string.Empty, EnvironmentBroadcastSucceeded: false));
        await vm.UseGlobalVersionCommand.ExecuteAsync(nodeGlobal);
        Assert.Contains("Restart existing shells", vm.StatusMessage, StringComparison.Ordinal);

        var confirmationsBeforeUnuse = dialog.ConfirmationsShown.Count;
        dialog.NextConfirmationResult = false;
        await vm.UnuseGlobalVersionCommand.ExecuteAsync(vm.FilteredSdks[0]);
        Assert.Equal(confirmationsBeforeUnuse, dialog.ConfirmationsShown.Count);
        Assert.Contains("unuse:nodejs", service.Invocations);
        Assert.True(vm.HasStatusMessage);

        // 6. Doctor report -> Drift reinstall (action-verb confirmation) -> Adopt receipts (direct execution, Plan A).
        var driftIssue = new VfoxDoctorIssue("sdk.drift", VfoxDoctorSeverity.Warning, "Drift detected", "flutter", "3.24.0", "vfox install --reinstall flutter@3.24.0", IsSdkDrift: true, RequiresAdopt: true);
        var badDriftIssue = new VfoxDoctorIssue("sdk.drift", VfoxDoctorSeverity.Warning, "Incomplete", null, null, IsSdkDrift: true);
        service.OnDoctor = _ => WinRackResult.Ok(new VfoxDoctorReport(false, [driftIssue], "raw", true));

        await vm.RunDoctorCommand.ExecuteAsync(null);
        Assert.True(vm.HasDoctorReport);
        Assert.False(vm.IsDoctorHealthy);
        Assert.True(vm.HasAdoptableReceipts);
        Assert.Single(vm.DoctorIssues);

        await vm.ReinstallDriftedSdkCommand.ExecuteAsync(badDriftIssue);
        Assert.True(vm.HasErrorBanner);

        dialog.NextConfirmationResult = true;
        await vm.ReinstallDriftedSdkCommand.ExecuteAsync(driftIssue);
        Assert.Contains("install:flutter@3.24.0:reinstall=True", service.Invocations);
        Assert.Equal("Reinstall", dialog.ConfirmationPromptsShown[^1].PrimaryActionText);

        var confirmationsBeforeAdopt = dialog.ConfirmationsShown.Count;
        dialog.NextConfirmationResult = false;
        await vm.AdoptReceiptsCommand.ExecuteAsync(null);
        Assert.Equal(confirmationsBeforeAdopt, dialog.ConfirmationsShown.Count);
        Assert.Contains("doctor-adopt", service.Invocations);
        Assert.True(vm.HasStatusMessage);

        // 7. Export dialog factory + completion notice.
        using var exportDialogVm = vm.CreateExportDialogViewModel();
        Assert.Equal(2, exportDialogVm.Items.Count);
        vm.ReportExportSuccess(new VfoxTomlGenerationResult(@"C:\repo\.vfox.toml", VfoxTomlWriteMode.IncrementalMerge, false, new Dictionary<string, string> { ["nodejs"] = "20.11.0" }, "[tools]\n"));
        Assert.Contains(@"C:\repo\.vfox.toml", vm.StatusMessage, StringComparison.Ordinal);

        // 8. Inventory failure branch after healthy probe.
        service.OnListInstalled = static _ => WinRackResult.Fail<IReadOnlyList<VfoxInstalledSdk>>(WinRackErrorCode.GeneralError, "list-err");
        await vm.LoadCommand.ExecuteAsync(null);
        Assert.True(vm.HasErrorBanner);
    }

    [Fact]
    public async Task SdkPluginsAndVersionsViewModelFetchesCatalogManagesPluginsVersionsAliasesAndLinks()
    {
        var localization = new FakeLocalizationService { CurrentLanguage = WinRackLanguage.EnUs };
        var localizer = new ErrorCodeLocalizer(localization);
        var dispatcher = new InlineUiDispatcher();
        var clipboard = new FakeClipboardService();
        var dialog = new FakeDialogService();
        var picker = new FakeFilePickerService();
        using var taskDrawer = new TaskDrawerViewModel(dispatcher, clipboard, localizer);
        var service = new StubVfoxService();

        var nodeVer = new VfoxSdkVersionInfo("nodejs", "20.11.0", IsCurrentGlobal: false);
        service.OnListInstalled = _ => WinRackResult.Ok<IReadOnlyList<VfoxInstalledSdk>>(
            [new VfoxInstalledSdk("nodejs", null, [nodeVer])]);
        service.OnListAvailable = static _ => WinRackResult.Ok<IReadOnlyList<VfoxPluginInfo>>(
        [
            new VfoxPluginInfo("nodejs", "JavaScript", "https://github.com/version-fox/vfox-nodejs", IsInstalled: false),
            new VfoxPluginInfo("go", "Go", "https://github.com/version-fox/vfox-go", IsInstalled: false),
        ]);
        service.OnSearchVersions = static (_, _) => WinRackResult.Ok<IReadOnlyList<VfoxRemoteVersionInfo>>(
        [
            new VfoxRemoteVersionInfo("22.0.0", Note: "LTS", Additions: ["npm 10.9.0"]),
            new VfoxRemoteVersionInfo("20.11.0", Note: "LTS", IsInstalled: true),
        ]);
        service.OnListAliases = static (_, _) => WinRackResult.Ok<IReadOnlyList<VfoxAliasEntry>>(
            [new VfoxAliasEntry("nodejs", "lts", "20.11.0")]);
        service.OnDetectExternal = static (_, _) => WinRackResult.Ok<IReadOnlyList<VfoxLinkCandidate>>(
            [new VfoxLinkCandidate("nodejs", @"C:\sdks\node20", "20.10.0")]);

        using var vm = new SdkPluginsAndVersionsViewModel(service, taskDrawer, dialog, picker, localizer, dispatcher);
        var inventoryChangedCount = 0;
        vm.InventoryChanged += (_, _) => inventoryChangedCount++;

        // Local load never triggers remote plugin catalog fetch.
        await vm.LoadCommand.ExecuteAsync(null);
        Assert.Equal(0, service.AvailablePluginsCallCount);
        Assert.Single(vm.InstalledSdks);
        Assert.Equal("nodejs", vm.SelectedInstalledSdk?.SdkName);
        var initialAlias = Assert.Single(vm.SelectedSdkAliases);

        // Explicit catalog fetch updates IsInstalled flag & search filter.
        await vm.FetchAvailablePluginsCommand.ExecuteAsync(null);
        Assert.Equal(1, service.AvailablePluginsCallCount);
        Assert.Equal(2, vm.FilteredPlugins.Count);
        Assert.True(Assert.Single(vm.FilteredPlugins, static p => p.Name == "nodejs").IsInstalled);

        vm.SearchQuery = "Go";
        var filteredGo = Assert.Single(vm.FilteredPlugins);
        await vm.AddPluginCommand.ExecuteAsync(filteredGo);
        Assert.Contains("add:go:", service.Invocations);
        Assert.True(inventoryChangedCount > 0);

        // Custom plugin validation & addition.
        await vm.AddCustomPluginCommand.ExecuteAsync(null);
        Assert.True(vm.HasErrorBanner);
        vm.CustomPluginName = "python";
        vm.CustomPluginSourceUrl = "https://github.com/version-fox/vfox-python/releases/download/v0.1.0/vfox-python_0.1.0.zip";
        await vm.AddCustomPluginCommand.ExecuteAsync(null);
        Assert.Contains("add:python:https://github.com/version-fox/vfox-python/releases/download/v0.1.0/vfox-python_0.1.0.zip", service.Invocations);
        Assert.Equal(string.Empty, vm.CustomPluginName);

        // Update / UpdateAll / Remove (confirm/cancel).
        await vm.UpdatePluginCommand.ExecuteAsync(vm.SelectedInstalledSdk);
        await vm.UpdateAllPluginsCommand.ExecuteAsync(null);
        Assert.Contains("update:nodejs", service.Invocations);
        Assert.Contains("update-all", service.Invocations);

        dialog.NextConfirmationResult = false;
        await vm.RemovePluginCommand.ExecuteAsync(vm.SelectedInstalledSdk);
        Assert.DoesNotContain("remove:nodejs", service.Invocations);

        dialog.NextConfirmationResult = true;
        await vm.RemovePluginCommand.ExecuteAsync(vm.SelectedInstalledSdk);
        Assert.Contains("remove:nodejs", service.Invocations);

        // Version search, install, uninstall.
        await vm.SearchVersionsCommand.ExecuteAsync(null);
        Assert.Equal("22.0.0", vm.SelectedAvailableVersion?.Version);

        await vm.InstallVersionCommand.ExecuteAsync(null);
        Assert.Contains("install:nodejs@22.0.0:reinstall=False", service.Invocations);

        vm.ManualVersionInput = "20.11.0";
        await vm.InstallVersionCommand.ExecuteAsync(null);
        Assert.Contains("install:nodejs@20.11.0:reinstall=False", service.Invocations);
        Assert.Equal(string.Empty, vm.ManualVersionInput);

        dialog.NextConfirmationResult = true;
        await vm.UninstallVersionCommand.ExecuteAsync(nodeVer);
        Assert.Contains("uninstall:nodejs@20.11.0", service.Invocations);
        Assert.Equal("Uninstall version", dialog.ConfirmationPromptsShown[^1].PrimaryActionText);

        // Aliases set & unset (UnsetAlias executes directly without modal confirmation under Plan A).
        vm.NewAliasName = "work";
        vm.NewAliasTargetVersion = "20.11.0";
        await vm.SetAliasCommand.ExecuteAsync(null);
        Assert.Contains("alias-set:nodejs@work=20.11.0", service.Invocations);
        Assert.Equal(string.Empty, vm.NewAliasName);

        var confirmationsBeforeUnset = dialog.ConfirmationsShown.Count;
        dialog.NextConfirmationResult = false;
        await vm.UnsetAliasCommand.ExecuteAsync(initialAlias);
        Assert.Equal(confirmationsBeforeUnset, dialog.ConfirmationsShown.Count);
        Assert.Contains("alias-unset:nodejs@lts", service.Invocations);
        Assert.True(vm.HasStatusMessage);

        // External link detection + browse + explicit link.
        await vm.DetectExternalSdksCommand.ExecuteAsync(null);
        var detectedCandidate = Assert.Single(vm.DetectedCandidates);
        vm.SelectDetectedCandidateCommand.Execute(detectedCandidate);
        Assert.Equal(@"C:\sdks\node20", vm.ManualLinkDirectoryPath);
        Assert.Equal("20.10.0", vm.ManualLinkVersionLabel);

        picker.NextFolder = @"C:\custom\node21";
        await vm.BrowseLinkDirectoryCommand.ExecuteAsync(null);
        Assert.Equal(@"C:\custom\node21", vm.ManualLinkDirectoryPath);

        await vm.LinkExternalSdkCommand.ExecuteAsync(null);
        Assert.Contains(@"link:nodejs@20.10.0=C:\custom\node21", service.Invocations);
        Assert.Equal(string.Empty, vm.ManualLinkDirectoryPath);

        // Selection change clears aliases/detected/link drafts and rejects stale search/detect results.
        var javaSdk = new VfoxInstalledSdk("java", "21.0.2", [new VfoxSdkVersionInfo("java", "21.0.2", true)]);
        service.OnListInstalled = _ => WinRackResult.Ok<IReadOnlyList<VfoxInstalledSdk>>(
        [
            new VfoxInstalledSdk("nodejs", null, [nodeVer]),
            javaSdk,
        ]);
        service.OnListAliases = static (sdkName, _) => WinRackResult.Ok<IReadOnlyList<VfoxAliasEntry>>(
            string.Equals(sdkName, "nodejs", StringComparison.OrdinalIgnoreCase)
                ? [new VfoxAliasEntry("nodejs", "lts", "20.11.0")]
                : []);
        await vm.LoadCommand.ExecuteAsync(null);
        vm.ManualLinkVersionLabel = "20.10.0";
        vm.ManualLinkDirectoryPath = @"C:\stale\node";
        service.OnSearchVersions = (sdkName, _) =>
        {
            vm.SelectedInstalledSdk = javaSdk;
            return WinRackResult.Ok<IReadOnlyList<VfoxRemoteVersionInfo>>(
                sdkName == "nodejs" ? [new VfoxRemoteVersionInfo("22.9.9")] : []);
        };
        await vm.SearchVersionsCommand.ExecuteAsync(null);
        Assert.False(vm.IsSearchingVersions);
        Assert.False(vm.IsDetectingExternal);
        Assert.True(vm.SearchVersionsCommand.CanExecute(null));
        Assert.True(vm.DetectExternalSdksCommand.CanExecute(null));
        Assert.Empty(vm.AvailableVersions);
        Assert.Empty(vm.SelectedSdkAliases);
        Assert.Equal(string.Empty, vm.ManualLinkDirectoryPath);
        Assert.Equal(string.Empty, vm.ManualLinkVersionLabel);

        // Catalog, read & mutation error branches surface cleanly on ErrorBanner.
        service.OnMutation = static (_, _, _) => WinRackResult.Fail<VfoxCommandResult>(WinRackErrorCode.GeneralError, "cmd-err");
        await vm.UpdateAllPluginsCommand.ExecuteAsync(null);
        Assert.True(vm.HasErrorBanner);

        dialog.NextConfirmationResult = false;
        await vm.UninstallVersionCommand.ExecuteAsync(nodeVer);
        await vm.UnsetAliasCommand.ExecuteAsync(initialAlias);

        service.OnListAvailable = static _ => WinRackResult.Fail<IReadOnlyList<VfoxPluginInfo>>(WinRackErrorCode.GeneralError, "cat-err");
        await vm.FetchAvailablePluginsCommand.ExecuteAsync(null);
        Assert.True(vm.HasErrorBanner);
        Assert.False(vm.HasStatusMessage);

        // A successful plugin add sets StatusMessage; a subsequent search failure must clear the stale green StatusMessage.
        service.OnMutation = static (_, _, _) => WinRackResult.Ok(new VfoxCommandResult(0, string.Empty, string.Empty));
        await vm.AddPluginCommand.ExecuteAsync(new VfoxPluginInfo("maven", "Build", "https://github.com/version-fox/vfox-maven"));
        Assert.True(vm.HasStatusMessage);

        service.OnSearchVersions = static (_, _) => WinRackResult.Fail<IReadOnlyList<VfoxRemoteVersionInfo>>(WinRackErrorCode.NetworkError, "net/http: TLS handshake timeout");
        await vm.SearchVersionsCommand.ExecuteAsync(null);
        Assert.True(vm.HasErrorBanner);
        Assert.False(vm.HasStatusMessage);

        service.OnDetectExternal = static (_, _) => WinRackResult.Fail<IReadOnlyList<VfoxLinkCandidate>>(WinRackErrorCode.GeneralError, "det-err");
        await vm.DetectExternalSdksCommand.ExecuteAsync(null);
        Assert.True(vm.HasErrorBanner);
        Assert.False(vm.HasStatusMessage);

        service.OnListInstalled = static _ => WinRackResult.Ok<IReadOnlyList<VfoxInstalledSdk>>(
            [new VfoxInstalledSdk("nodejs", null, [])]);
        service.OnListAliases = static (_, _) => WinRackResult.Fail<IReadOnlyList<VfoxAliasEntry>>(WinRackErrorCode.GeneralError, "alias-err");
        await vm.LoadCommand.ExecuteAsync(null);
        Assert.Empty(vm.SelectedSdkAliases);
        Assert.True(vm.HasErrorBanner);

        service.OnListInstalled = static _ => WinRackResult.Ok<IReadOnlyList<VfoxInstalledSdk>>([]);
        await vm.LoadCommand.ExecuteAsync(null);
        Assert.Null(vm.SelectedInstalledSdk);
        Assert.Empty(vm.SelectedSdkAliases);

        service.OnListInstalled = static _ => WinRackResult.Fail<IReadOnlyList<VfoxInstalledSdk>>(WinRackErrorCode.GeneralError, "list-err");
        await vm.LoadCommand.ExecuteAsync(null);
        Assert.True(vm.HasErrorBanner);
    }

    [Fact]
    public async Task VfoxSettingsViewModelLoadsAndSavesRealYamlConfigProtectsProxyCredentialsAndSyncsScoopProxy()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        var localization = new FakeLocalizationService { CurrentLanguage = WinRackLanguage.EnUs };
        var localizer = new ErrorCodeLocalizer(localization);
        var dispatcher = new InlineUiDispatcher();
        var clipboard = new FakeClipboardService();
        var picker = new FakeFilePickerService();
        using var taskDrawer = new TaskDrawerViewModel(dispatcher, clipboard, localizer);

        var binDir = Path.Combine(sandbox.RootDirectory, "vfox-bin");
        var vfoxHome = Path.Combine(sandbox.UserProfileDirectory, ".vfox");
        var sharedVfoxHome = Path.Combine(sandbox.RootDirectory, "vfox-shared");
        Directory.CreateDirectory(binDir);
        Directory.CreateDirectory(vfoxHome);
        Directory.CreateDirectory(sharedVfoxHome);

        var argsLogPath = Path.Combine(sandbox.RootDirectory, "vfox-args.log");
        var userConfigPath = Path.Combine(vfoxHome, "config.yaml");
        var vfoxCmdPath = Path.Combine(binDir, "vfox.cmd");
        var escapedConfigYaml = userConfigPath.Replace("'", "''", StringComparison.Ordinal);

        var cmdScript = $$"""
            @echo off
            setlocal EnableDelayedExpansion
            echo %*>> "{{argsLogPath}}"
            if "%~1"=="--version" (
              echo vfox version 1.1.0
              exit /b 0
            )
            if "%~1"=="config" (
              powershell -NoProfile -Command "$k='%~2'; $v='%~3'; $p='{{escapedConfigYaml}}'; $txt = if (Test-Path $p) { Get-Content $p -Raw } else { '' }; [System.IO.File]::AppendAllText($p, \"# set $k=$v`n\")"
              exit /b 0
            )
            exit /b 0
            """;
        await File.WriteAllTextAsync(vfoxCmdPath, cmdScript.Replace("\r\n", "\n", StringComparison.Ordinal), Utf8NoBom, ct);

        await File.WriteAllTextAsync(
            userConfigPath,
            "# keep header comment\npath:\n  mode: baseline\n",
            Utf8NoBom,
            ct);

        var scoopConfigDir = Path.Combine(sandbox.UserProfileDirectory, ".config", "scoop");
        Directory.CreateDirectory(scoopConfigDir);
        var scoopConfigPath = Path.Combine(scoopConfigDir, "config.json");
        await File.WriteAllTextAsync(scoopConfigPath, "{}", Utf8NoBom, ct);

        string? ReadEnv(string name) => name.ToUpperInvariant() switch
        {
            "PATH" => $"{binDir};{sandbox.FakePathBinDirectory}",
            "USERPROFILE" => sandbox.UserProfileDirectory,
            "XDG_CONFIG_HOME" => Path.Combine(sandbox.UserProfileDirectory, ".config"),
            "VFOX_HOME" => sharedVfoxHome,
            _ => null,
        };

        var resolver = new VfoxPathResolver(
            sandbox.ProcessRunner,
            environmentVariableReader: ReadEnv,
            userProfileDirectory: sandbox.UserProfileDirectory,
            executableFileName: "vfox.cmd",
            useFreshEnvironment: false);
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
        var snippetsProvider = new ShellHookSnippetProvider();

        using var vm = new VfoxSettingsViewModel(
            configStore,
            resolver,
            snippetsProvider,
            sandbox.SettingsStore,
            scoopConfigStore,
            taskDrawer,
            picker,
            clipboard,
            localizer,
            dispatcher);

        Assert.False(vm.HasLoadedConfig);
        Assert.False(vm.SavePathSettingsCommand.CanExecute(null));
        await vm.LoadCommand.ExecuteAsync(null);
        Assert.True(vm.HasLoadedConfig);
        Assert.True(vm.SavePathSettingsCommand.CanExecute(null));
        Assert.Equal(userConfigPath, vm.ConfigFilePathDisplay);
        Assert.Equal(5, vm.ShellHooks.Count);

        // Copy snippet honors SupportsNativeHook and skips CMD.
        vm.CopyShellSnippetCommand.Execute(Assert.Single(vm.ShellHooks, static h => h.Kind == ShellHookKind.PowerShell));
        Assert.Contains("vfox activate pwsh", clipboard.LastCopiedText, StringComparison.Ordinal);
        var prevClipboard = clipboard.LastCopiedText;
        vm.CopyShellSnippetCommand.Execute(Assert.Single(vm.ShellHooks, static h => h.Kind == ShellHookKind.Cmd));
        Assert.Equal(prevClipboard, clipboard.LastCopiedText);

        // Custom vfox home validation, save, and clear.
        picker.NextFolder = @"\\unc\invalid";
        await vm.BrowseCustomVfoxHomeCommand.ExecuteAsync(null);
        Assert.True(vm.HasErrorBanner);

        var customHomeDir = Path.Combine(sandbox.RootDirectory, "custom-vfox-home");
        Directory.CreateDirectory(customHomeDir);
        picker.NextFolder = customHomeDir;
        await vm.BrowseCustomVfoxHomeCommand.ExecuteAsync(null);
        Assert.Equal(customHomeDir, vm.CustomVfoxHome);

        await vm.ClearCustomVfoxHomeCommand.ExecuteAsync(null);
        Assert.Null(vm.CustomVfoxHome);

        // Storage, PATH, Legacy & Registry/Diagnostics saves.
        var sdkStoreDir = Path.Combine(sandbox.RootDirectory, "sdk-store");
        picker.NextFolder = sdkStoreDir;
        await vm.BrowseStorageSdkPathCommand.ExecuteAsync(null);
        await vm.SaveStorageSdkPathCommand.ExecuteAsync(null);

        vm.PathMode = VfoxPathMode.Aggressive;
        vm.PathPreserveText = @"C:\tools\bin, D:\work\bin";
        await vm.SavePathSettingsCommand.ExecuteAsync(null);
        Assert.False(vm.HasErrorBanner);

        // Preserves unsaved proxy draft across Legacy settings save.
        vm.ProxyUrlInput = "http://unsaved-draft.local:9999";
        vm.LegacyVersionFileEnable = false;
        vm.LegacyVersionFileStrategy = VfoxLegacyVersionStrategy.Specified;
        await vm.SaveLegacyVersionFileCommand.ExecuteAsync(null);
        Assert.Equal("http://unsaved-draft.local:9999", vm.ProxyUrlInput);

        vm.DiagnosticsIgnoreText = "bad space";
        await vm.SaveRegistryAndDiagnosticsCommand.ExecuteAsync(null);
        Assert.True(vm.HasErrorBanner);

        vm.RegistryAddress = "https://mirror.example.com/vfox";
        vm.DiagnosticsIgnoreText = "path.shadowed:python";
        await vm.SaveRegistryAndDiagnosticsCommand.ExecuteAsync(null);
        Assert.False(vm.HasErrorBanner);

        await vm.ResetRegistryAddressCommand.ExecuteAsync(null);
        Assert.False(vm.HasErrorBanner);
        Assert.Equal(string.Empty, vm.RegistryAddress);

        // Token-only userInfo is scrubbed from CurrentProxyDisplay (CWE-200).
        vm.ProxyEnable = true;
        vm.ProxyUrlInput = string.Empty;
        await vm.SaveProxyCommand.ExecuteAsync(null);
        Assert.True(vm.HasErrorBanner);

        vm.ProxyUrlInput = "http://SecretBearerToken@127.0.0.1:7891";
        await vm.SaveProxyCommand.ExecuteAsync(null);
        Assert.False(vm.HasErrorBanner);
        Assert.DoesNotContain("SecretBearerToken", vm.CurrentProxyDisplay, StringComparison.Ordinal);
        Assert.Equal("http://***@127.0.0.1:7891", vm.CurrentProxyDisplay);

        vm.ProxyUrlInput = "http://alice:TopSecretPass@127.0.0.1:7890";
        await vm.SaveProxyCommand.ExecuteAsync(null);
        Assert.False(vm.HasErrorBanner);
        Assert.Equal(string.Empty, vm.ProxyUrlInput);
        Assert.DoesNotContain("TopSecretPass", vm.CurrentProxyDisplay, StringComparison.Ordinal);
        Assert.Contains("***", vm.CurrentProxyDisplay, StringComparison.Ordinal);

        // Enable-only toggle preserves externally edited proxy.url on disk.
        var externallyUpdated = (await File.ReadAllTextAsync(userConfigPath, ct)).Replace("alice:TopSecretPass@127.0.0.1:7890", "charlie:ExternalPass@127.0.0.1:7895", StringComparison.Ordinal);
        await File.WriteAllTextAsync(userConfigPath, externallyUpdated, Utf8NoBom, ct);
        vm.ProxyEnable = false;
        await vm.SaveProxyCommand.ExecuteAsync(null);
        Assert.False(vm.HasErrorBanner);
        Assert.Equal("http://***@127.0.0.1:7895", vm.CurrentProxyDisplay);

        await vm.ClearProxyCommand.ExecuteAsync(null);
        Assert.Equal("Not configured", vm.CurrentProxyDisplay);

        // SyncProxyFromScoop rejects absent/'none' & 'default', accepts scheme-less user:pass@host:port, preserves comments!
        await vm.SyncProxyFromScoopCommand.ExecuteAsync(null);
        Assert.Contains("No explicit proxy", vm.ErrorBanner, StringComparison.Ordinal);

        var customScoopDir = Path.Combine(sandbox.UserProfileDirectory, ".config", "scoop");
        Directory.CreateDirectory(customScoopDir);
        var envWithScoopConfig = new ScoopPathResolver(_ => null, sandbox.UserProfileDirectory, sandbox.RootDirectory);
        var scoopRealStore = new ScoopConfigStore(envWithScoopConfig, sandbox.LockManager, AtomicFileWriter.Default, sandbox.ChangeJournal);
        using var scoopVm = new VfoxSettingsViewModel(
            configStore,
            resolver,
            snippetsProvider,
            sandbox.SettingsStore,
            scoopRealStore,
            taskDrawer,
            picker,
            clipboard,
            localizer,
            dispatcher);
        await scoopVm.LoadCommand.ExecuteAsync(null);

        await File.WriteAllTextAsync(scoopConfigPath, """{"proxy":"default"}""", Utf8NoBom, ct);
        await scoopVm.SyncProxyFromScoopCommand.ExecuteAsync(null);
        Assert.True(scoopVm.HasErrorBanner);

        await File.WriteAllTextAsync(scoopConfigPath, """{"proxy":"bob:ScoopSecret@127.0.0.1:7899"}""", Utf8NoBom, ct);
        await scoopVm.SyncProxyFromScoopCommand.ExecuteAsync(null);
        Assert.False(scoopVm.HasErrorBanner);
        Assert.Equal(string.Empty, scoopVm.ProxyUrlInput);
        Assert.DoesNotContain("ScoopSecret", scoopVm.CurrentProxyDisplay, StringComparison.Ordinal);

        var yamlContent = await File.ReadAllTextAsync(userConfigPath, ct);
        Assert.Contains("# keep header comment", yamlContent, StringComparison.Ordinal);
        Assert.Contains("127.0.0.1:7899", yamlContent, StringComparison.Ordinal);

        Assert.True(File.Exists(argsLogPath));
        var cliLog = await File.ReadAllTextAsync(argsLogPath, ct);
        Assert.Contains("--version", cliLog, StringComparison.Ordinal);
        Assert.DoesNotContain("TopSecretPass", cliLog, StringComparison.Ordinal);
        Assert.DoesNotContain("ExternalPass", cliLog, StringComparison.Ordinal);
        Assert.DoesNotContain("SecretBearerToken", cliLog, StringComparison.Ordinal);
        Assert.DoesNotContain("ScoopSecret", cliLog, StringComparison.Ordinal);
        Assert.DoesNotContain("proxy.url", cliLog, StringComparison.Ordinal);
        Assert.DoesNotContain("path.preserve", cliLog, StringComparison.Ordinal);
        Assert.DoesNotContain("diagnostics.ignore", cliLog, StringComparison.Ordinal);

        // Post-commit reload warning when shared config.yaml is malformed.
        await File.WriteAllTextAsync(Path.Combine(sharedVfoxHome, "config.yaml"), "path: [\n", Utf8NoBom, ct);
        vm.ProxyEnable = true;
        vm.ProxyUrlInput = "http://127.0.0.1:8085";
        await vm.SaveProxyCommand.ExecuteAsync(null);
        Assert.Contains("reloading failed", vm.StatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExportVfoxTomlViewModelPreviewsAliasesDetectsExistingTomlAndExportsViaTomlyn()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        var localization = new FakeLocalizationService { CurrentLanguage = WinRackLanguage.EnUs };
        var localizer = new ErrorCodeLocalizer(localization);
        var dispatcher = new InlineUiDispatcher();
        var clipboard = new FakeClipboardService();
        var picker = new FakeFilePickerService();
        using var taskDrawer = new TaskDrawerViewModel(dispatcher, clipboard, localizer);

        var projectDir = Path.Combine(sandbox.RootDirectory, "sample-project");
        Directory.CreateDirectory(projectDir);
        var tomlPath = Path.Combine(projectDir, ".vfox.toml");
        await File.WriteAllTextAsync(
            tomlPath,
            "# keep header\n[env]\nAPP_ENV = \"dev\"\n[tools]\npython = \"3.12.0\"\n",
            Utf8NoBom,
            ct);

        var service = new StubVfoxService
        {
            OnListInstalled = static _ => WinRackResult.Ok<IReadOnlyList<VfoxInstalledSdk>>(
            [
                new VfoxInstalledSdk("nodejs", "20.11.0", [new VfoxSdkVersionInfo("nodejs", "20.11.0", true), new VfoxSdkVersionInfo("nodejs", "18.20.4", false)]),
                new VfoxInstalledSdk("empty", null, []),
            ]),
            OnListAliases = static (_, _) => WinRackResult.Ok<IReadOnlyList<VfoxAliasEntry>>(
                [new VfoxAliasEntry("nodejs", "lts", "20.11.0")]),
        };

        var realGenerator = new VfoxTomlGenerator(service, AtomicFileWriter.Default, sandbox.LockManager);

        IReadOnlyList<VfoxInstalledSdk> sdks =
        [
            new VfoxInstalledSdk("nodejs", "20.11.0", [new VfoxSdkVersionInfo("nodejs", "20.11.0", true), new VfoxSdkVersionInfo("nodejs", "18.20.4", false)]),
            new VfoxInstalledSdk("empty", null, []),
        ];
        IReadOnlyList<VfoxAliasEntry> aliases = [new VfoxAliasEntry("nodejs", "lts", "20.11.0")];

        using var exportVm = new ExportVfoxTomlViewModel(sdks, aliases, realGenerator, picker, localizer, dispatcher, taskDrawer);
        var nodeItem = Assert.Single(exportVm.Items);
        Assert.True(nodeItem.IsSelected);
        Assert.Contains("Exact SemVer", nodeItem.ResolvedSemVerPreview, StringComparison.Ordinal);

        nodeItem.SelectedVersionOrAlias = "lts";
        Assert.Contains("Alias 'lts' -> 20.11.0", nodeItem.ResolvedSemVerPreview, StringComparison.Ordinal);

        // UNC path rejected & does not mark ExistingTomlDetected.
        exportVm.ProjectDirectory = @"\\unc\share";
        Assert.False(exportVm.ExistingTomlDetected);
        Assert.False(exportVm.CanExport);

        // Directory required / selection required validation branches.
        exportVm.ProjectDirectory = string.Empty;
        Assert.False(await exportVm.ExportAsync(ct));
        Assert.True(exportVm.HasErrorMessage);

        picker.NextFolder = projectDir;
        await exportVm.BrowseProjectDirectoryCommand.ExecuteAsync(null);
        Assert.True(exportVm.ExistingTomlDetected);
        Assert.True(exportVm.CanExport);

        nodeItem.IsSelected = false;
        Assert.False(exportVm.CanExport);
        Assert.False(await exportVm.ExportAsync(ct));
        Assert.True(exportVm.HasErrorMessage);

        // IncrementalMerge preserves [env], comments & existing python entry while inverting alias 'lts' -> '20.11.0'.
        nodeItem.IsSelected = true;
        exportVm.WriteMode = VfoxTomlWriteMode.IncrementalMerge;
        Assert.True(await exportVm.ExportAsync(ct));
        var merged = await File.ReadAllTextAsync(tomlPath, ct);
        Assert.Contains("APP_ENV = \"dev\"", merged, StringComparison.Ordinal);
        Assert.Contains("python = \"3.12.0\"", merged, StringComparison.Ordinal);
        Assert.Contains("nodejs = \"20.11.0\"", merged, StringComparison.Ordinal);

        // FullOverwrite replaces existing manifest cleanly.
        exportVm.WriteMode = VfoxTomlWriteMode.FullOverwrite;
        Assert.True(await exportVm.ExportAsync(ct));
        var overwritten = await File.ReadAllTextAsync(tomlPath, ct);
        Assert.DoesNotContain("APP_ENV", overwritten, StringComparison.Ordinal);
        Assert.Contains("nodejs = \"20.11.0\"", overwritten, StringComparison.Ordinal);
    }

    [Fact]
    public void DiContainerResolvesAllSlice32SdksViewModels()
    {
        using var sandbox = new PresentationSandbox();
        var services = new ServiceCollection();
        services.AddWinRackCoreFoundation(ProcessRole.Gui, sandbox.AppDirectory);
        services.AddWinRackCoreScoop();
        services.AddWinRackCoreLauncher();
        services.AddWinRackCoreVfox();
        services.AddWinRackPresentation();

        services.TryAddSingleton<ILocalizationService>(new FakeLocalizationService());
        services.TryAddSingleton<INavigationService>(new FakeNavigationService());
        services.TryAddSingleton<IDialogService>(new FakeDialogService());
        services.TryAddSingleton<IUiDispatcher>(new InlineUiDispatcher());
        services.TryAddSingleton<IClipboardService>(new FakeClipboardService());
        services.TryAddSingleton<IFilePickerService>(new FakeFilePickerService());
        services.TryAddSingleton<IShellLauncher>(new FakeShellLauncher());

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        Assert.NotNull(scope.ServiceProvider.GetRequiredService<SdksOverviewViewModel>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<SdkPluginsAndVersionsViewModel>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<VfoxSettingsViewModel>());
    }
}
