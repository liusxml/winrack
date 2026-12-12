using System.Text;
using ChonkyBird.WinRack.Core.DependencyInjection;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Elevation;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Foundation.Updates;
using ChonkyBird.WinRack.Core.Launcher.Models;
using ChonkyBird.WinRack.Core.Orchestration.Diagnostics;
using ChonkyBird.WinRack.Core.Orchestration.Proxy;
using ChonkyBird.WinRack.Core.Orchestration.Terminal;
using ChonkyBird.WinRack.Core.Scoop.Config;
using ChonkyBird.WinRack.Core.Vfox.Abstractions;
using ChonkyBird.WinRack.Core.Vfox.Config;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Core.Vfox.Paths;
using ChonkyBird.WinRack.Core.Vfox.Runner;
using ChonkyBird.WinRack.Core.Vfox.ShellHooks;
using ChonkyBird.WinRack.Presentation.DependencyInjection;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.Tests.Infrastructure;
using ChonkyBird.WinRack.Presentation.ViewModels.Apps;
using ChonkyBird.WinRack.Presentation.ViewModels.Overview;
using ChonkyBird.WinRack.Presentation.ViewModels.Sdks;
using ChonkyBird.WinRack.Presentation.ViewModels.Settings;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;
using ChonkyBird.WinRack.Presentation.ViewModels.Terminal;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ChonkyBird.WinRack.Presentation.Tests;

public sealed class TerminalToolsAndProxyViewModelTests
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    [Fact]
    public async Task TerminalToolsViewModelCoversInfraBootstrapKitStarshipPresetAndManagedProfileFlow()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        var profilePath = Path.Combine(sandbox.RootDirectory, "Documents", "PowerShell", "Microsoft.PowerShell_profile.ps1");
        Directory.CreateDirectory(Path.GetDirectoryName(profilePath)!);
        await File.WriteAllTextAsync(profilePath, "# custom user line\n", Utf8NoBom, ct);

        var localization = new FakeLocalizationService();
        var localizer = new ErrorCodeLocalizer(localization);
        var dispatcher = new InlineUiDispatcher();
        var clipboard = new FakeClipboardService();
        var shellLauncher = new FakeShellLauncher();
        var dialog = new FakeDialogService { NextConfirmationResult = true, NextCustomResult = true };
        using var drawer = new TaskDrawerViewModel(dispatcher, clipboard, localizer, sandbox.TimeProvider);

        var infra = new StubTerminalInfraInspector(new TerminalInfraSnapshot(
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
                new TerminalKitComponentStatus("starship", "main", "Starship", IsInstalled: true, "1.24.0"),
                new TerminalKitComponentStatus("zoxide", "main", "zoxide", IsInstalled: false),
                new TerminalKitComponentStatus("fzf", "main", "fzf", IsInstalled: false),
                new TerminalKitComponentStatus("bat", "main", "bat", IsInstalled: true, "0.25.0"),
                new TerminalKitComponentStatus("JetBrainsMono-NF", "nerd-fonts", "JetBrainsMono Nerd Font", IsInstalled: false),
            ],
            EnvironmentSettings: new PowerShellEnvironmentSettings(TelemetryOptOutEnabled: false, UpdateCheckLtsEnabled: false)));

        var profileWriter = new StubManagedProfileWriter(profilePath);
        var starshipApplier = new StubStarshipPresetApplier(Path.Combine(sandbox.RootDirectory, ".config", "starship.toml"));

        using var vm = new TerminalToolsViewModel(
            infra,
            profileWriter,
            starshipApplier,
            new ShellHookSnippetProvider(),
            drawer,
            dialog,
            clipboard,
            shellLauncher,
            localizer,
            dispatcher);

        await vm.LoadCommand.ExecuteAsync(null);
        Assert.False(vm.WindowsTerminalInstalled);
        Assert.False(vm.PowerShell7Installed);
        Assert.True(vm.WinGetAvailable);
        Assert.Equal(3, vm.MissingKitCount);
        Assert.True(vm.HasMissingKit);
        Assert.True(vm.StarshipInstalled);
        Assert.True(vm.IncludePsReadLine);
        Assert.True(vm.IncludeStarship);
        Assert.False(vm.IncludeZoxide);
        Assert.Contains(CompositeProfileSnippetGenerator.ManagedBlockStartMarker, vm.ActiveSnippetPreview, StringComparison.Ordinal);

        // WinGet allowlisted bootstrap, Store links, and command copy.
        await vm.BootstrapWindowsTerminalCommand.ExecuteAsync(null);
        await vm.BootstrapPowerShell7Command.ExecuteAsync(null);
        Assert.Equal([TerminalWinGetBootstrapTarget.WindowsTerminal, TerminalWinGetBootstrapTarget.PowerShell7], infra.BootstrappedTargets);

        vm.OpenWindowsTerminalStoreCommand.Execute(null);
        vm.OpenPowerShell7StoreCommand.Execute(null);
        Assert.Contains(TerminalToolsViewModel.WindowsTerminalStoreUrl, shellLauncher.OpenedUrls);
        Assert.Contains(TerminalToolsViewModel.PowerShell7StoreUrl, shellLauncher.OpenedUrls);

        vm.CopyWinGetWindowsTerminalCommand.Execute(null);
        Assert.Equal(TerminalToolsViewModel.WinGetWindowsTerminalCommand, clipboard.LastCopiedText);
        vm.CopyWinGetPowerShellCommand.Execute(null);
        Assert.Equal(TerminalToolsViewModel.WinGetPowerShellCommand, clipboard.LastCopiedText);

        // Read-only WT settings.json snippet modal.
        await vm.OpenWtSnippetDialogCommand.ExecuteAsync(null);
        var wtDialogVm = Assert.IsType<WtSettingsSnippetDialogViewModel>(Assert.Single(dialog.CustomDialogsShown));
        wtDialogVm.CopySnippetCommand.Execute(null);
        Assert.Equal(WtSettingsSnippetDialogViewModel.DefaultRecommendedJson, clipboard.LastCopiedText);
        Assert.True(wtDialogVm.HasCopiedFeedback);

        // Save PowerShell env vars.
        vm.TelemetryOptOutEnabled = true;
        vm.UpdateCheckLtsEnabled = true;
        await vm.SavePowerShellEnvSettingsCommand.ExecuteAsync(null);
        Assert.Equal(new PowerShellEnvironmentSettings(true, true), infra.LastSavedEnv);

        // Install single kit item + batch install missing items.
        var missingZoxide = vm.KitItems.First(static item => item.PackageName == "zoxide");
        await vm.InstallKitItemCommand.ExecuteAsync(missingZoxide);
        await vm.InstallMissingKitCommand.ExecuteAsync(null);
        Assert.Contains(infra.InstalledKitBatches, static batch => batch.SequenceEqual(["zoxide"]));
        Assert.True(infra.InstalledKitBatches.Count >= 2);

        // Apply official Starship preset.
        vm.SelectedStarshipPreset = "tokyo-night";
        await vm.ApplyStarshipPresetCommand.ExecuteAsync(null);
        Assert.Equal("tokyo-night", starshipApplier.LastAppliedPreset);
        Assert.NotNull(vm.StatusMessage);

        // Write managed PowerShell $PROFILE block after confirm modal, then remove.
        vm.IncludeZoxide = true;
        await vm.WriteManagedProfileCommand.ExecuteAsync(null);
        Assert.Contains(dialog.CustomDialogsShown, static d => d is ProfileWriteConfirmDialogViewModel);
        Assert.True(profileWriter.HasManagedBlock);
        Assert.True(vm.HasManagedBlock);
        Assert.NotNull(vm.StatusMessage);

        vm.RevealProfileFileCommand.Execute(null);
        Assert.Contains(profilePath, shellLauncher.RevealedPaths);

        await vm.RemoveManagedProfileCommand.ExecuteAsync(null);
        Assert.False(profileWriter.HasManagedBlock);
        Assert.False(vm.HasManagedBlock);

        // Switch multi-shell tabs and copy read-only snippet.
        vm.SelectShellTabCommand.Execute(ShellHookKind.Nushell);
        Assert.False(vm.IsPowerShellTabSelected);
        Assert.Contains("vfox activate nu", vm.ActiveSnippetPreview, StringComparison.Ordinal);
        vm.CopyActiveSnippetCommand.Execute(null);
        Assert.Equal(vm.ActiveSnippetPreview, clipboard.LastCopiedText);
    }

    [Fact]
    public async Task WorkbenchViewModelsAlignOverviewMaintenanceSdksMigrateCopyPathAndThreeModeProxy()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        await sandbox.SeedScoopWorkspaceAsync(ct);

        var vfoxHome = Path.Combine(sandbox.UserProfileDirectory, ".vfox");
        Directory.CreateDirectory(vfoxHome);
        var vfoxConfigPath = Path.Combine(vfoxHome, "config.yaml");
        await File.WriteAllTextAsync(vfoxConfigPath, "proxy:\n  enable: false\n", Utf8NoBom, ct);
        var vfoxBinDir = Path.Combine(sandbox.RootDirectory, "vfox-bin");
        Directory.CreateDirectory(vfoxBinDir);
        var vfoxCmdPath = Path.Combine(vfoxBinDir, "vfox.cmd");
        var vfoxArgsLogPath = Path.Combine(sandbox.RootDirectory, "vfox-config-args.log");
        var vfoxCmdScript =
            "@echo off\n" +
            $"echo %*>> \"{vfoxArgsLogPath}\"\n" +
            "if \"%~1\"==\"--version\" (\n" +
            "  echo vfox version 1.1.1\n" +
            "  exit /b 0\n" +
            ")\n" +
            "exit /b 0\n";
        await File.WriteAllTextAsync(vfoxCmdPath, vfoxCmdScript, Utf8NoBom, ct);

        var localization = new FakeLocalizationService();
        var localizer = new ErrorCodeLocalizer(localization);
        var dispatcher = new InlineUiDispatcher();
        var clipboard = new FakeClipboardService();
        var navigation = new FakeNavigationService();
        var dialog = new FakeDialogService { NextConfirmationResult = true };
        var picker = new FakeFilePickerService();
        var shellLauncher = new FakeShellLauncher();
        using var drawer = new TaskDrawerViewModel(dispatcher, clipboard, localizer, sandbox.TimeProvider);

        var scoopConfigStore = new ScoopConfigStore(
            sandbox.ScoopPathResolver,
            sandbox.LockManager,
            AtomicFileWriter.Default,
            sandbox.ChangeJournal);
        var vfoxResolver = new StubTerminalVfoxPathResolver(new VfoxEnvironmentInfo(
            VfoxHome: vfoxHome,
            HomeSource: VfoxHomeSource.DefaultDotVfox,
            HasBothDotVfoxAndLegacyHome: false,
            ExecutablePath: vfoxCmdPath,
            ExecutableSource: VfoxExecutableSource.Path,
            Version: new VfoxSemVer(1, 1, 1),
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
            sandbox.SettingsStore,
            auditLogWriter: null,
            timeProvider: sandbox.TimeProvider);

        // 1. SettingsViewModel 3-mode unified proxy + live preview + SOCKS warning + SaveAndSync + SyncAll.
        var updateChecker = new StubManualUpdateChecker((_, _) => Task.FromResult(
            WinRackResult.Fail<UpdateCheckResult>(WinRackErrorCode.NetworkError)));
        var settingsVm = new SettingsViewModel(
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

        await settingsVm.LoadCommand.ExecuteAsync(null);
        Assert.Equal(WinRackProxyMode.System, settingsVm.SelectedProxyMode);
        Assert.Equal("default", settingsVm.ScoopProxyPreviewDisplay);

        settingsVm.SelectedProxyMode = WinRackProxyMode.Custom;
        Assert.True(settingsVm.IsCustomProxyMode);
        settingsVm.UnifiedProxyUrlInput = "socks5://127.0.0.1:1080";
        Assert.True(settingsVm.HasScoopSocksWarning);

        settingsVm.UnifiedProxyUrlInput = "http://user:pw@127.0.0.1:7890";
        Assert.False(settingsVm.HasScoopSocksWarning);
        Assert.Equal("***@127.0.0.1:7890", settingsVm.ScoopProxyPreviewDisplay);
        Assert.Contains("http://***@127.0.0.1:7890", settingsVm.VfoxProxyPreviewDisplay, StringComparison.Ordinal);

        await settingsVm.SaveAndSyncUnifiedProxyCommand.ExecuteAsync(null);
        Assert.Null(settingsVm.ErrorBanner);
        Assert.True(settingsVm.ScoopProxySyncedWithWinRack);
        Assert.True(settingsVm.VfoxProxySyncedWithWinRack);
        await settingsVm.SyncAllProxyFromWinRackCommand.ExecuteAsync(null);
        Assert.Null(settingsVm.ErrorBanner);

        // 2. AppsMaintenanceViewModel: 5 new Scoop config toggles + aria2-split + SyncProxyFromWinRack.
        var elevationHelper = new StubElevationHelper((_, _) => ValueTask.FromResult(
            WinRackResult.Ok(new ElevatedActionResponse(Success: true, WinRackErrorCode.None, Detail: null))));
        var maintenanceVm = new AppsMaintenanceViewModel(
            new StubCheckupEngine(),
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
            unifiedProxyService,
            navigation);

        await maintenanceVm.RunCheckupCommand.ExecuteAsync(null);
        maintenanceVm.Aria2Enabled = true;
        maintenanceVm.Aria2SplitCount = 16;
        maintenanceVm.UseIsolatedPath = true;
        maintenanceVm.UseSqliteCache = true;
        maintenanceVm.ShowUpdateLog = false;
        maintenanceVm.AutostashOnConflict = true;
        maintenanceVm.CatStyleFull = true;
        await maintenanceVm.SaveScoopConfigCommand.ExecuteAsync(null);
        Assert.Null(maintenanceVm.ErrorBanner);

        var savedScoopCfg = scoopConfigStore.ReadConfig();
        Assert.True(savedScoopCfg.TryGetSuccess(out var scoopCfg));
        Assert.Equal(16, scoopCfg.Aria2Split);
        Assert.True(scoopCfg.UseIsolatedPath);
        Assert.True(scoopCfg.UseSqliteCache);
        Assert.False(scoopCfg.ShowUpdateLog);
        Assert.True(scoopCfg.AutostashOnConflict);
        Assert.Equal("full", scoopCfg.CatStyle);

        await maintenanceVm.SyncProxyFromWinRackCommand.ExecuteAsync(null);
        Assert.Null(maintenanceVm.ErrorBanner);
        Assert.True(maintenanceVm.IsScoopProxySyncedWithWinRack);

        // 3. SdkPluginsAndVersionsViewModel: single-version CopyVersionPath + install with --use and --as.
        var vfoxStub = new StubSlice5VfoxService(
            Path.Combine(sandbox.RootDirectory, "vfox-sdks", "nodejs", "22.14.0"));
        using var pluginsVm = new SdkPluginsAndVersionsViewModel(
            vfoxStub,
            drawer,
            dialog,
            picker,
            localizer,
            dispatcher,
            clipboard);

        await pluginsVm.LoadCommand.ExecuteAsync(null);
        var sdk = Assert.Single(pluginsVm.InstalledSdks);
        var ver = Assert.Single(sdk.Versions);

        await pluginsVm.CopyVersionPathCommand.ExecuteAsync(ver);
        Assert.Equal(vfoxStub.VersionHomePath, clipboard.LastCopiedText);

        pluginsVm.ManualVersionInput = "22.14.0";
        pluginsVm.InstallAndUseGlobal = true;
        pluginsVm.InstallAliasName = "22-copy";
        await pluginsVm.InstallVersionCommand.ExecuteAsync(null);
        Assert.False(vfoxStub.LastInstallUseAfter);
        Assert.Equal("22-copy", vfoxStub.LastInstallAlias);
        Assert.Equal("nodejs@22-copy", vfoxStub.LastUsedGlobalSpecifier);
        Assert.Equal(string.Empty, pluginsVm.InstallAliasName);
        Assert.True(pluginsVm.HasStatusMessage);
        Assert.False(pluginsVm.HasErrorBanner);

        // Partial failure: install succeeds, chained `vfox use -g` fails -> ErrorBanner surfaces clearly.
        vfoxStub.FailNextUseGlobal = true;
        pluginsVm.ManualVersionInput = "22.15.0";
        await pluginsVm.InstallVersionCommand.ExecuteAsync(null);
        Assert.True(pluginsVm.HasErrorBanner);
        Assert.False(pluginsVm.HasStatusMessage);
        vfoxStub.FailNextUseGlobal = false;

        // 4. VfoxSettingsViewModel: vfox migrate modal, 4 new v1.1.1 config keys, SyncProxyFromWinRack, OpenTerminalTools.
        using var vfoxSettingsVm = new VfoxSettingsViewModel(
            vfoxConfigStore,
            vfoxResolver,
            new ShellHookSnippetProvider(),
            sandbox.SettingsStore,
            scoopConfigStore,
            drawer,
            picker,
            clipboard,
            localizer,
            dispatcher,
            unifiedProxyService,
            navigation,
            vfoxStub,
            dialog);

        await vfoxSettingsVm.LoadCommand.ExecuteAsync(null);
        var newStorageDir = Path.Combine(sandbox.RootDirectory, "moved-vfox-sdks");
        vfoxSettingsVm.StorageSdkPath = newStorageDir;
        dialog.NextCustomResult = VfoxStorageChangeDecision.Cancel;
        await vfoxSettingsVm.SaveStorageSdkPathCommand.ExecuteAsync(null);
        Assert.Null(vfoxStub.LastMigratedTarget);

        dialog.NextCustomResult = VfoxStorageChangeDecision.MigrateWithVfox;
        await vfoxSettingsVm.SaveStorageSdkPathCommand.ExecuteAsync(null);
        Assert.Equal(newStorageDir, vfoxStub.LastMigratedTarget);

        var configOnlyDir = Path.Combine(sandbox.RootDirectory, "config-only-sdks");
        vfoxSettingsVm.StorageSdkPath = configOnlyDir;
        dialog.NextCustomResult = VfoxStorageChangeDecision.UpdateConfigOnly;
        await vfoxSettingsVm.SaveStorageSdkPathCommand.ExecuteAsync(null);
        Assert.Null(vfoxSettingsVm.ErrorBanner);

        vfoxSettingsVm.StorageSdkPath = @"\\server\share\invalid";
        await vfoxSettingsVm.SaveStorageSdkPathCommand.ExecuteAsync(null);
        Assert.NotNull(vfoxSettingsVm.ErrorBanner);

        vfoxSettingsVm.CacheAvailableHookDuration = "24h";
        vfoxSettingsVm.GitignoreEnable = true;
        vfoxSettingsVm.DiagnosticsOnUse = true;
        vfoxSettingsVm.GithubBaseUrl = "https://mirror.example.org";
        await vfoxSettingsVm.SaveRegistryAndDiagnosticsCommand.ExecuteAsync(null);
        Assert.Null(vfoxSettingsVm.ErrorBanner);

        // Unified core config save + dedicated GitHub mirror save/clear commands.
        vfoxSettingsVm.PathMode = VfoxPathMode.Aggressive;
        vfoxSettingsVm.LegacyVersionFileEnable = false;
        vfoxSettingsVm.CacheAvailableHookDuration = "-1";
        await vfoxSettingsVm.SaveCoreConfigCommand.ExecuteAsync(null);
        Assert.Null(vfoxSettingsVm.ErrorBanner);

        vfoxSettingsVm.GithubBaseUrl = "https://trusted-mirror.example.org";
        await vfoxSettingsVm.SaveGithubBaseUrlCommand.ExecuteAsync(null);
        Assert.Null(vfoxSettingsVm.ErrorBanner);

        vfoxSettingsVm.GithubBaseUrl = string.Empty;
        await vfoxSettingsVm.SaveGithubBaseUrlCommand.ExecuteAsync(null);
        Assert.Null(vfoxSettingsVm.ErrorBanner);

        var recordedVfoxArgs = await File.ReadAllTextAsync(vfoxArgsLogPath, ct);
        Assert.Contains("cache.availableHookDuration 24h", recordedVfoxArgs, StringComparison.Ordinal);
        Assert.Contains("cache.availableHookDuration -1", recordedVfoxArgs, StringComparison.Ordinal);
        Assert.Contains("path.mode aggressive", recordedVfoxArgs, StringComparison.Ordinal);
        Assert.Contains("legacyVersionFile.enable false", recordedVfoxArgs, StringComparison.Ordinal);
        Assert.Contains("gitignore.enable true", recordedVfoxArgs, StringComparison.Ordinal);
        Assert.Contains("diagnostics.onUse true", recordedVfoxArgs, StringComparison.Ordinal);
        Assert.Contains("github.baseUrl https://mirror.example.org", recordedVfoxArgs, StringComparison.Ordinal);
        Assert.Contains("github.baseUrl https://trusted-mirror.example.org", recordedVfoxArgs, StringComparison.Ordinal);

        await vfoxSettingsVm.SyncProxyFromWinRackCommand.ExecuteAsync(null);
        Assert.Null(vfoxSettingsVm.ErrorBanner);
        Assert.True(vfoxSettingsVm.IsVfoxProxySyncedWithWinRack);

        vfoxSettingsVm.OpenTerminalToolsCommand.Execute(null);
        Assert.Equal(AppPageKey.Terminal, navigation.CurrentPage);

        // Also cover Direct (None) mode preview and save in SettingsViewModel.
        settingsVm.SelectedProxyMode = WinRackProxyMode.None;
        Assert.Equal("none", settingsVm.ScoopProxyPreviewDisplay);
        await settingsVm.SaveAndSyncUnifiedProxyCommand.ExecuteAsync(null);
        Assert.Null(settingsVm.ErrorBanner);

        // 5. OverviewViewModel terminal readiness strip + GlobalSearchViewModel Terminal jump.
        var infraStub = new StubTerminalInfraInspector(new TerminalInfraSnapshot(
            WindowsTerminalInstalled: true,
            WindowsTerminalPath: @"C:\Windows\System32\wt.exe",
            IsDefaultTerminalConfigured: true,
            PowerShell7Installed: false,
            PowerShell7Path: null,
            PowerShell7Version: null,
            IsPowerShell7ScoopManaged: false,
            WinGetAvailable: true,
            WinGetPath: @"C:\Windows\System32\winget.exe",
            KitComponents: [new TerminalKitComponentStatus("starship", "main", "Starship", IsInstalled: true)],
            EnvironmentSettings: new PowerShellEnvironmentSettings(false, false)));

        using var overviewVm = new OverviewViewModel(
            sandbox.WorkspaceStore,
            vfoxResolver,
            vfoxStub,
            sandbox.ShortcutCatalogService,
            new StubCheckupEngine(),
            new StubPathConflictAnalyzer(sandbox.TimeProvider.GetUtcNow()),
            unifiedProxyService,
            sandbox.SettingsStore,
            navigation,
            localizer,
            dispatcher,
            infraStub);

        await overviewVm.LoadCommand.ExecuteAsync(null);
        Assert.True(overviewVm.HasTerminalStatus);
        Assert.False(overviewVm.IsTerminalReady);
        Assert.Contains(overviewVm.AttentionItems, static item => item.TargetPage == AppPageKey.Terminal);
        overviewVm.OpenTerminalToolsCommand.Execute(null);
        Assert.Equal(AppPageKey.Terminal, navigation.CurrentPage);

        var searchVm = new GlobalSearchViewModel(
            sandbox.WorkspaceStore,
            vfoxResolver,
            vfoxStub,
            sandbox.ShortcutCatalogService,
            sandbox.SettingsStore,
            navigation,
            drawer,
            localizer,
            dispatcher);
        await searchVm.PrepareAsync(ct);
        searchVm.Query = "Terminal";
        var terminalHit = Assert.Single(searchVm.Results, static item => item.TargetPage == AppPageKey.Terminal);
        searchVm.ExecuteResultCommand.Execute(terminalHit);
        Assert.Equal(AppPageKey.Terminal, navigation.CurrentPage);
    }

    [Fact]
    public void PresentationDiContainerResolvesTerminalToolsViewModelForGuiProcessRole()
    {
        var services = new ServiceCollection();
        services.AddWinRackCoreFoundation(ProcessRole.Gui);
        services.AddWinRackCoreScoop();
        services.AddWinRackCoreLauncher();
        services.AddWinRackCoreVfox();
        services.AddWinRackCoreOrchestration();
        services.AddSingleton<ILocalizationService, FakeLocalizationService>();
        services.AddSingleton<INavigationService, FakeNavigationService>();
        services.AddSingleton<IDialogService, FakeDialogService>();
        services.AddSingleton<IUiDispatcher, InlineUiDispatcher>();
        services.AddSingleton<IClipboardService, FakeClipboardService>();
        services.AddSingleton<IFilePickerService, FakeFilePickerService>();
        services.AddSingleton<IShellLauncher, FakeShellLauncher>();
        services.AddWinRackPresentation();

        using var provider = services.BuildServiceProvider();
        using var terminalVm = provider.GetRequiredService<TerminalToolsViewModel>();
        using var overviewVm = provider.GetRequiredService<OverviewViewModel>();
        Assert.NotNull(terminalVm);
        Assert.NotNull(overviewVm);
    }

    [Fact]
    public async Task TerminalToolsAndDialogViewModelsCoverErrorPathsInstalledStatesAndAllBranches()
    {
        using var sandbox = new PresentationSandbox();
        var missingProfilePath = Path.Combine(sandbox.RootDirectory, "Documents", "PowerShell", "Microsoft.PowerShell_profile.ps1");
        Directory.CreateDirectory(Path.GetDirectoryName(missingProfilePath)!);

        var localization = new FakeLocalizationService();
        var localizer = new ErrorCodeLocalizer(localization);
        var dispatcher = new InlineUiDispatcher();
        var clipboard = new FakeClipboardService();
        var shellLauncher = new FakeShellLauncher();
        var dialog = new FakeDialogService { NextConfirmationResult = false, NextCustomResult = false };
        using var drawer = new TaskDrawerViewModel(dispatcher, clipboard, localizer, sandbox.TimeProvider);

        var infra = new StubTerminalInfraInspector(new TerminalInfraSnapshot(
            WindowsTerminalInstalled: true,
            WindowsTerminalPath: @"C:\Windows\System32\wt.exe",
            IsDefaultTerminalConfigured: true,
            PowerShell7Installed: true,
            PowerShell7Path: @"C:\scoop\apps\pwsh\current\pwsh.exe",
            PowerShell7Version: "7.5.1",
            IsPowerShell7ScoopManaged: true,
            WinGetAvailable: false,
            WinGetPath: null,
            KitComponents:
            [
                new TerminalKitComponentStatus("starship", "main", "Starship", IsInstalled: true, "1.24.0"),
                new TerminalKitComponentStatus("zoxide", "main", "zoxide", IsInstalled: true),
                new TerminalKitComponentStatus("fzf", "main", "fzf", IsInstalled: true, "0.60.0"),
                new TerminalKitComponentStatus("bat", "main", "bat", IsInstalled: true, "0.25.0"),
                new TerminalKitComponentStatus("JetBrainsMono-NF", "nerd-fonts", "JetBrainsMono Nerd Font", IsInstalled: true, "3.3.0"),
                new TerminalKitComponentStatus("custom-tool", "main", "Custom", IsInstalled: false),
            ],
            EnvironmentSettings: new PowerShellEnvironmentSettings(TelemetryOptOutEnabled: true, UpdateCheckLtsEnabled: true)));

        var profileWriter = new StubManagedProfileWriter(missingProfilePath)
        {
            NextPolicyStatus = PowerShellExecutionPolicyStatus.LockedByGroupPolicy,
            NextSkippedDuplicates = ["vfox"],
            NextWarningMessage = "Group Policy restricted.",
        };
        var starshipApplier = new StubStarshipPresetApplier(Path.Combine(sandbox.RootDirectory, ".config", "starship.toml"));

        using var vm = new TerminalToolsViewModel(
            infra,
            profileWriter,
            starshipApplier,
            new ShellHookSnippetProvider(),
            drawer,
            dialog,
            clipboard,
            shellLauncher,
            localizer,
            dispatcher);

        await vm.LoadCommand.ExecuteAsync(null);
        Assert.True(vm.WindowsTerminalInstalled);
        Assert.True(vm.IsDefaultTerminalConfigured);
        Assert.True(vm.PowerShell7Installed);
        Assert.True(vm.IsPowerShell7ScoopManaged);
        Assert.Contains("Scoop", vm.PowerShell7StatusBadge, StringComparison.Ordinal);

        // Reveal parent directory when $PROFILE does not exist yet.
        vm.RevealProfileFileCommand.Execute(null);
        Assert.Contains(Path.GetDirectoryName(missingProfilePath)!, shellLauncher.RevealedPaths);

        // Cancel dialogs -> no writes executed.
        vm.IncludeVfox = true;
        await vm.ApplyStarshipPresetCommand.ExecuteAsync(null);
        Assert.Null(starshipApplier.LastAppliedPreset);
        await vm.WriteManagedProfileCommand.ExecuteAsync(null);
        Assert.False(profileWriter.HasManagedBlock);

        // Inspect ProfileWriteConfirmDialogViewModel branches directly.
        var confirmVm = Assert.IsType<ProfileWriteConfirmDialogViewModel>(Assert.Single(dialog.CustomDialogsShown));
        Assert.True(confirmVm.IsExecutionPolicyGroupPolicyLocked);
        Assert.False(confirmVm.WillUpdateExecutionPolicy);
        Assert.False(confirmVm.HasDetectedExternalComponents);
        Assert.False(confirmVm.IsExistingManagedBlock);
        Assert.NotNull(confirmVm.Selection);

        var confirmWithExternal = new ProfileWriteConfirmDialogViewModel(
            missingProfilePath,
            new ProfileSnippetSelection(true, true, true, true),
            "# >>> WinRack managed block >>>\n# <<< WinRack managed block <<<",
            "PSReadLine → Starship → vfox → zoxide",
            ["vfox"],
            PowerShellExecutionPolicyStatus.Unknown,
            isExistingManagedBlock: true);
        Assert.True(confirmWithExternal.HasDetectedExternalComponents);
        Assert.Equal("vfox", confirmWithExternal.DetectedExternalSummary);
        Assert.True(confirmWithExternal.WillUpdateExecutionPolicy);
        Assert.True(confirmWithExternal.IsExistingManagedBlock);

        // Exercise failure paths across infra, env, kit, starship, and profile writer.
        dialog.NextConfirmationResult = true;
        dialog.NextCustomResult = true;
        infra.ShouldFail = true;
        starshipApplier.ShouldFail = true;
        profileWriter.ShouldFail = true;

        await vm.SavePowerShellEnvSettingsCommand.ExecuteAsync(null);
        Assert.NotNull(vm.ErrorBanner);
        await vm.InstallMissingKitCommand.ExecuteAsync(null);
        Assert.NotNull(vm.ErrorBanner);
        await vm.ApplyStarshipPresetCommand.ExecuteAsync(null);
        Assert.NotNull(vm.ErrorBanner);
        await vm.WriteManagedProfileCommand.ExecuteAsync(null);
        Assert.NotNull(vm.ErrorBanner);
        await vm.RefreshCommand.ExecuteAsync(null);
        Assert.NotNull(vm.ErrorBanner);

        // Succeed profile write with skipped duplicates + warning, then update existing block, then remove failure + BlockRemoved=false.
        infra.ShouldFail = false;
        profileWriter.ShouldFail = false;
        await vm.RefreshCommand.ExecuteAsync(null);
        await vm.WriteManagedProfileCommand.ExecuteAsync(null);
        Assert.Contains("vfox", vm.StatusMessage!, StringComparison.Ordinal);
        Assert.Contains("Group Policy restricted.", vm.StatusMessage!, StringComparison.Ordinal);
        await vm.WriteManagedProfileCommand.ExecuteAsync(null);
        Assert.True(vm.HasManagedBlock);

        profileWriter.ShouldFail = true;
        await vm.RemoveManagedProfileCommand.ExecuteAsync(null);
        Assert.NotNull(vm.ErrorBanner);

        profileWriter.ShouldFail = false;
        profileWriter.ForceBlockNotFoundOnRemove = true;
        await vm.RemoveManagedProfileCommand.ExecuteAsync(null);
        Assert.NotNull(vm.StatusMessage);

        // Uncheck all components -> empty preview -> CopyActiveSnippet no-op.
        vm.IncludePsReadLine = false;
        vm.IncludeStarship = false;
        vm.IncludeVfox = false;
        vm.IncludeZoxide = false;
        Assert.False(vm.HasAnyProfileComponentSelected);
        Assert.Equal(string.Empty, vm.ActiveSnippetPreview);
        vm.CopyActiveSnippetCommand.Execute(null);
    }

    [Fact]
    public async Task TerminalToolsViewModelCopiesDetectedWindowsTerminalAndPowerShell7Paths()
    {
        using var sandbox = new PresentationSandbox();
        var localizer = new ErrorCodeLocalizer(new FakeLocalizationService());
        var dispatcher = new InlineUiDispatcher();
        var clipboard = new FakeClipboardService();
        var dialog = new FakeDialogService();
        var launcher = new FakeShellLauncher();
        using var drawer = new TaskDrawerViewModel(dispatcher, clipboard, localizer, sandbox.TimeProvider);

        const string wtPath = @"C:\Users\demo\AppData\Local\Microsoft\WindowsApps\wt.exe";
        const string pwshPath = @"C:\Program Files\PowerShell\7\pwsh.exe";
        var snapshot = new TerminalInfraSnapshot(
            WindowsTerminalInstalled: true,
            WindowsTerminalPath: wtPath,
            IsDefaultTerminalConfigured: true,
            PowerShell7Installed: true,
            PowerShell7Path: pwshPath,
            PowerShell7Version: "7.6.11",
            IsPowerShell7ScoopManaged: false,
            WinGetAvailable: true,
            WinGetPath: @"C:\Windows\System32\winget.exe",
            KitComponents: [],
            EnvironmentSettings: new PowerShellEnvironmentSettings(false, false));

        var profilePath = Path.Combine(sandbox.RootDirectory, "Microsoft.PowerShell_profile.ps1");
        using var vm = new TerminalToolsViewModel(
            new StubTerminalInfraInspector(snapshot),
            new StubManagedProfileWriter(profilePath),
            new StubStarshipPresetApplier(Path.Combine(sandbox.RootDirectory, "starship.toml")),
            new ShellHookSnippetProvider(),
            drawer,
            dialog,
            clipboard,
            launcher,
            localizer,
            dispatcher);

        await vm.LoadCommand.ExecuteAsync(null);
        Assert.Equal(wtPath, vm.WindowsTerminalPath);
        Assert.Equal(pwshPath, vm.PowerShell7Path);

        vm.CopyWindowsTerminalPathCommand.Execute(null);
        Assert.Equal(wtPath, clipboard.LastCopiedText);

        vm.CopyPowerShell7PathCommand.Execute(null);
        Assert.Equal(pwshPath, clipboard.LastCopiedText);

        // Removing terminal hooks when vfox is also present uses partial merge, preserves vfox, never calls RemoveManagedBlockAsync, and uses terminal-hook wording.
        var stubWriter = new StubManagedProfileWriter(profilePath);
        stubWriter.SeedManagedComponents([CompositeProfileSnippetGenerator.ComponentPsReadLine, CompositeProfileSnippetGenerator.ComponentVfox]);
        var partialClipboard = new FakeClipboardService();
        using var partialVm = new TerminalToolsViewModel(
            new StubTerminalInfraInspector(snapshot with { WindowsTerminalPath = null, PowerShell7Path = null }),
            stubWriter,
            new StubStarshipPresetApplier(Path.Combine(sandbox.RootDirectory, "starship.toml")),
            new ShellHookSnippetProvider(),
            drawer,
            dialog,
            partialClipboard,
            launcher,
            localizer,
            dispatcher);

        await partialVm.LoadCommand.ExecuteAsync(null);
        Assert.Null(partialVm.WindowsTerminalPath);
        Assert.Null(partialVm.PowerShell7Path);
        Assert.True(partialVm.HasManagedBlock);
        partialVm.CopyWindowsTerminalPathCommand.Execute(null);
        partialVm.CopyPowerShell7PathCommand.Execute(null);
        Assert.Null(partialClipboard.LastCopiedText);

        dialog.NextConfirmationResult = true;
        await partialVm.RemoveManagedProfileCommand.ExecuteAsync(null);
        Assert.False(stubWriter.RemoveManagedBlockCalled);
        Assert.Equal([CompositeProfileSnippetGenerator.ComponentVfox], stubWriter.ManagedComponents);
        Assert.False(partialVm.HasManagedBlock);
        Assert.Contains("terminal tool hooks", partialVm.StatusMessage, StringComparison.OrdinalIgnoreCase);

        // Removing terminal hooks when NO vfox is present clears the whole block via partial merge and reports whole-block removal.
        stubWriter.SeedManagedComponents([CompositeProfileSnippetGenerator.ComponentStarship]);
        await partialVm.LoadCommand.ExecuteAsync(null);
        await partialVm.RemoveManagedProfileCommand.ExecuteAsync(null);
        Assert.False(stubWriter.RemoveManagedBlockCalled);
        Assert.Empty(stubWriter.ManagedComponents);
        Assert.False(partialVm.HasManagedBlock);
        Assert.Contains("managed block", partialVm.StatusMessage, StringComparison.OrdinalIgnoreCase);

        // Failure path surfaces ErrorBanner.
        stubWriter.SeedManagedComponents([CompositeProfileSnippetGenerator.ComponentStarship, CompositeProfileSnippetGenerator.ComponentVfox]);
        await partialVm.LoadCommand.ExecuteAsync(null);
        stubWriter.ShouldFail = true;
        await partialVm.RemoveManagedProfileCommand.ExecuteAsync(null);
        Assert.True(partialVm.HasErrorBanner);
    }

    [Fact]
    public void ErrorCodeLocalizerLocalizesStandardCheckupRuleSummaries()
    {
        var localization = new FakeLocalizationService();
        localization.SetResource("CheckupSummary_Aria2_Pass", "aria2 pass");
        localization.SetResource("CheckupSummary_ExtractTools_Pass", "extract pass");
        localization.SetResource("CheckupSummary_ScoopPolish_Pass", "polish pass");
        localization.SetResource("CheckupSummary_ExtrasBucket_Pass", "extras pass");
        localization.SetResource("CheckupSummary_LongPaths_Pass", "longpaths pass");
        localization.SetResource("CheckupSummary_DeveloperMode_Pass", "devmode pass");
        localization.SetResource("CheckupSummary_CoreTools_Pass", "core pass");
        localization.SetResource("CheckupSummary_WindowsTerminal_Pass", "wt pass");
        localization.SetResource("CheckupSummary_ScoopUnavailable", "scoop unavailable");
        localization.SetResource("CheckupSummary_Aria2_Attention", "aria2 attention");
        localization.SetResource("CheckupSummary_Aria2_ParamsAttention", "aria2 params attention");
        localization.SetResource("CheckupSummary_ExtractTools_ConfigAttention", "extract config attention");
        localization.SetResource("CheckupSummary_ExtractTools_AttentionFormat", "extract missing: {0}");
        localization.SetResource("CheckupSummary_ExtractTools_UseLessMsiDisabled", "lessmsi disabled");
        localization.SetResource("CheckupSummary_ExtractTools_External7ZipOverride", "external 7zip override");
        localization.SetResource("CheckupSummary_ScoopPolish_AttentionFormat", "polish attention: {0}");
        localization.SetResource("CheckupSummary_ExtrasBucket_Missing", "extras missing");
        localization.SetResource("CheckupSummary_LongPaths_Disabled", "longpaths disabled");
        localization.SetResource("CheckupSummary_DeveloperMode_Disabled", "devmode disabled");
        localization.SetResource("CheckupSummary_DeveloperMode_PolicyLocked", "devmode locked");
        localization.SetResource("CheckupSummary_MissingTools_Format", "missing tools: {0}");
        localization.SetResource("CheckupSummary_WindowsTerminal_Missing", "wt missing");
        localization.SetResource("CheckupSummary_WindowsTerminal_NotDefault", "wt not default");

        var localizer = new ErrorCodeLocalizer(localization);
        const Core.Scoop.Checkup.CheckupSeverity pass = Core.Scoop.Checkup.CheckupSeverity.Pass;
        const Core.Scoop.Checkup.CheckupSeverity warn = Core.Scoop.Checkup.CheckupSeverity.Warning;

        // Guard & Pass mappings
        Assert.Equal("raw", localizer.GetCheckupRuleSummary(string.Empty, pass, "raw"));
        Assert.Equal(string.Empty, localizer.GetCheckupRuleSummary("baseline.aria2", pass, string.Empty));
        Assert.Equal("aria2 pass", localizer.GetCheckupRuleSummary("baseline.aria2", pass, "ok"));
        Assert.Equal("extract pass", localizer.GetCheckupRuleSummary("baseline.extract-tools", pass, "ok"));
        Assert.Equal("polish pass", localizer.GetCheckupRuleSummary("baseline.scoop-polish", pass, "ok"));
        Assert.Equal("extras pass", localizer.GetCheckupRuleSummary("baseline.extras-bucket", pass, "ok"));
        Assert.Equal("longpaths pass", localizer.GetCheckupRuleSummary("baseline.long-paths", pass, "ok"));
        Assert.Equal("devmode pass", localizer.GetCheckupRuleSummary("baseline.developer-mode", pass, "ok"));
        Assert.Equal("core pass", localizer.GetCheckupRuleSummary("health.core-tools", pass, "ok"));
        Assert.Equal("wt pass", localizer.GetCheckupRuleSummary("health.windows-terminal", pass, "ok"));
        Assert.Equal("fallback pass", localizer.GetCheckupRuleSummary("health.unknown", pass, "fallback pass"));

        // Non-Pass mappings
        Assert.Equal("devmode locked", localizer.GetCheckupRuleSummary("baseline.developer-mode", Core.Scoop.Checkup.CheckupSeverity.PolicyLocked, "locked"));
        Assert.Equal("missing tools: lessmsi, dark", localizer.GetCheckupRuleSummary("health.core-tools", warn, "Missing core tools: lessmsi, dark."));
        Assert.Equal("polish attention: show_update_log=false", localizer.GetCheckupRuleSummary("baseline.scoop-polish", warn, "Scoop usability polish keys need attention: show_update_log=false."));
        Assert.Equal(
            "extract missing: lessmsi lessmsi disabled external 7zip override",
            localizer.GetCheckupRuleSummary("baseline.extract-tools", warn, "Missing tools: lessmsi. use_lessmsi is not enabled. use_external_7zip=true overrides Scoop-managed 7zip."));
        Assert.Equal("extract missing: dark", localizer.GetCheckupRuleSummary("baseline.extract-tools", warn, "Missing tools: dark"));
        Assert.Equal("scoop unavailable", localizer.GetCheckupRuleSummary("baseline.aria2", warn, "Scoop is unavailable."));
        Assert.Equal("aria2 attention", localizer.GetCheckupRuleSummary("baseline.aria2", warn, "aria2 is not installed; downloads run single-threaded."));
        Assert.Equal("aria2 params attention", localizer.GetCheckupRuleSummary("baseline.aria2", warn, "aria2 download parameters differ from WinRack's recommended 8-connection 1M split baseline."));
        Assert.Equal("config could not be parsed", localizer.GetCheckupRuleSummary("baseline.aria2", warn, "config could not be parsed"));
        Assert.Equal("scoop unavailable", localizer.GetCheckupRuleSummary("baseline.extract-tools", warn, "Scoop is unavailable."));
        Assert.Equal("extract config attention", localizer.GetCheckupRuleSummary("baseline.extract-tools", warn, "extractor baseline mismatch."));
        Assert.Equal("config could not be parsed", localizer.GetCheckupRuleSummary("baseline.extract-tools", warn, "config could not be parsed"));
        Assert.Equal("extras missing", localizer.GetCheckupRuleSummary("baseline.extras-bucket", warn, "extras bucket is not added yet."));
        Assert.Equal("longpaths disabled", localizer.GetCheckupRuleSummary("baseline.long-paths", warn, "NTFS LongPathsEnabled is disabled."));
        Assert.Equal("devmode disabled", localizer.GetCheckupRuleSummary("baseline.developer-mode", warn, "Developer Mode is disabled."));
        Assert.Equal("wt missing", localizer.GetCheckupRuleSummary("health.windows-terminal", warn, "Windows Terminal was not found."));
        Assert.Equal("wt not default", localizer.GetCheckupRuleSummary("health.windows-terminal", warn, "Default terminal delegates to another host."));
        Assert.Equal("unmapped warn", localizer.GetCheckupRuleSummary("health.disk-health", warn, "unmapped warn"));
    }

    private sealed class StubTerminalInfraInspector(TerminalInfraSnapshot initialSnapshot) : ITerminalInfraInspector
    {
        private TerminalInfraSnapshot _snapshot = initialSnapshot;

        public List<TerminalWinGetBootstrapTarget> BootstrappedTargets { get; } = [];

        public List<IReadOnlyList<string>> InstalledKitBatches { get; } = [];

        public PowerShellEnvironmentSettings? LastSavedEnv { get; private set; }

        public bool ShouldFail { get; set; }

        public ValueTask<WinRackResult<TerminalInfraSnapshot>> InspectAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(ShouldFail
                ? WinRackResult.Fail<TerminalInfraSnapshot>(WinRackErrorCode.GeneralError, "inspect failed")
                : WinRackResult.Ok(_snapshot));

        public ValueTask<WinRackResult<PowerShellEnvironmentSettings>> SetPowerShellEnvironmentSettingsAsync(
            PowerShellEnvironmentSettings settings,
            CancellationToken cancellationToken = default)
        {
            if (ShouldFail)
            {
                return ValueTask.FromResult(WinRackResult.Fail<PowerShellEnvironmentSettings>(WinRackErrorCode.GeneralError, "env failed"));
            }

            LastSavedEnv = settings;
            _snapshot = _snapshot with { EnvironmentSettings = settings };
            return ValueTask.FromResult(WinRackResult.Ok(settings));
        }

        public ValueTask<WinRackResult<ProcessExecutionResult>> BootstrapWithWinGetAsync(
            TerminalWinGetBootstrapTarget target,
            Action<ProcessOutputLine>? onOutputLine = null,
            CancellationToken cancellationToken = default)
        {
            if (ShouldFail)
            {
                return ValueTask.FromResult(WinRackResult.Fail<ProcessExecutionResult>(WinRackErrorCode.GeneralError, "winget failed"));
            }

            BootstrappedTargets.Add(target);
            onOutputLine?.Invoke(new ProcessOutputLine($"installed {target}", IsStandardError: false));
            return ValueTask.FromResult(WinRackResult.Ok(new ProcessExecutionResult(0, "ok", string.Empty, TimeSpan.FromMilliseconds(5))));
        }

        public ValueTask<WinRackResult> InstallKitPackagesAsync(
            IReadOnlyList<string> packageNames,
            Action<ProcessOutputLine>? onOutputLine = null,
            CancellationToken cancellationToken = default)
        {
            if (ShouldFail)
            {
                return ValueTask.FromResult(WinRackResult.Fail(WinRackErrorCode.GeneralError, "kit failed"));
            }

            InstalledKitBatches.Add(packageNames);
            onOutputLine?.Invoke(new ProcessOutputLine("kit installed", IsStandardError: false));
            return ValueTask.FromResult(WinRackResult.Ok());
        }
    }

    private sealed class StubManagedProfileWriter(string profilePath) : IManagedProfileWriter
    {
        private ProfileSnippetSelection _managedSelection = new(IncludePsReadLine: false);

        public bool HasManagedBlock { get; set; }

        public List<string> ManagedComponents { get; private set; } = [];

        public bool RemoveManagedBlockCalled { get; private set; }

        public bool ShouldFail { get; set; }

        public bool ForceBlockNotFoundOnRemove { get; set; }

        public PowerShellExecutionPolicyStatus NextPolicyStatus { get; set; } = PowerShellExecutionPolicyStatus.AlreadyReady;

        public IReadOnlyList<string> NextSkippedDuplicates { get; set; } = [];

        public string? NextWarningMessage { get; set; }

        public void SeedManagedComponents(IReadOnlyList<string> components)
        {
            _managedSelection = new ProfileSnippetSelection(
                IncludePsReadLine: components.Contains(CompositeProfileSnippetGenerator.ComponentPsReadLine, StringComparer.OrdinalIgnoreCase),
                IncludeStarship: components.Contains(CompositeProfileSnippetGenerator.ComponentStarship, StringComparer.OrdinalIgnoreCase),
                IncludeVfox: components.Contains(CompositeProfileSnippetGenerator.ComponentVfox, StringComparer.OrdinalIgnoreCase),
                IncludeZoxide: components.Contains(CompositeProfileSnippetGenerator.ComponentZoxide, StringComparer.OrdinalIgnoreCase));
            ManagedComponents = BuildComponentList(_managedSelection);
            HasManagedBlock = ManagedComponents.Count > 0;
        }

        public ValueTask<WinRackResult<ManagedProfileStatus>> InspectAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(ShouldFail
                ? WinRackResult.Fail<ManagedProfileStatus>(WinRackErrorCode.GeneralError, "profile inspect failed")
                : WinRackResult.Ok(new ManagedProfileStatus(
                    ProfilePathResolved: true,
                    ProfilePath: profilePath,
                    FileExists: File.Exists(profilePath),
                    HasManagedBlock: HasManagedBlock,
                    DetectedExternalComponents: [],
                    ExecutionPolicyStatus: NextPolicyStatus,
                    ManagedComponents: ManagedComponents)));

        public ValueTask<WinRackResult<ManagedProfileWriteResult>> WriteManagedBlockAsync(
            ProfileSnippetSelection selection,
            bool ensureExecutionPolicy = true,
            CancellationToken cancellationToken = default)
        {
            if (ShouldFail)
            {
                return ValueTask.FromResult(WinRackResult.Fail<ManagedProfileWriteResult>(WinRackErrorCode.GeneralError, "profile write failed"));
            }

            var hadBlock = HasManagedBlock;
            _managedSelection = selection;
            ManagedComponents = BuildComponentList(selection);
            var hasAny = ManagedComponents.Count > 0;
            if (!hasAny && !hadBlock)
            {
                return ValueTask.FromResult(WinRackResult.Ok(new ManagedProfileWriteResult(
                    profilePath,
                    FileCreated: false,
                    BlockInserted: false,
                    BlockUpdated: false,
                    SkippedDuplicateComponents: NextSkippedDuplicates,
                    ExecutionPolicyStatus: PowerShellExecutionPolicyStatus.UpdatedCurrentUser,
                    SnapshotId: null,
                    WarningMessage: NextWarningMessage,
                    BlockRemoved: false)));
            }

            var blockRemoved = !hasAny && hadBlock && !ForceBlockNotFoundOnRemove;
            HasManagedBlock = hasAny;
            var blockUpdated = !ForceBlockNotFoundOnRemove && hadBlock;
            var blockInserted = !hadBlock && hasAny;
            return ValueTask.FromResult(WinRackResult.Ok(new ManagedProfileWriteResult(
                profilePath,
                FileCreated: false,
                BlockInserted: blockInserted,
                BlockUpdated: blockUpdated,
                SkippedDuplicateComponents: NextSkippedDuplicates,
                ExecutionPolicyStatus: PowerShellExecutionPolicyStatus.UpdatedCurrentUser,
                SnapshotId: "snap-1",
                WarningMessage: NextWarningMessage,
                BlockRemoved: blockRemoved)));
        }

        public ValueTask<WinRackResult<ManagedProfileWriteResult>> UpdateManagedComponentsAsync(
            ProfileSnippetPatch patch,
            bool ensureExecutionPolicy = true,
            CancellationToken cancellationToken = default)
        {
            var merged = CompositeProfileSnippetGenerator.MergeSelection(_managedSelection, patch);
            return WriteManagedBlockAsync(merged, ensureExecutionPolicy, cancellationToken);
        }

        public ValueTask<WinRackResult<ManagedProfileRemoveResult>> RemoveManagedBlockAsync(CancellationToken cancellationToken = default)
        {
            RemoveManagedBlockCalled = true;
            if (ShouldFail)
            {
                return ValueTask.FromResult(WinRackResult.Fail<ManagedProfileRemoveResult>(WinRackErrorCode.GeneralError, "profile remove failed"));
            }

            var removed = !ForceBlockNotFoundOnRemove && HasManagedBlock;
            HasManagedBlock = false;
            _managedSelection = new ProfileSnippetSelection(IncludePsReadLine: false);
            ManagedComponents = [];
            return ValueTask.FromResult(WinRackResult.Ok(new ManagedProfileRemoveResult(profilePath, removed, "snap-2")));
        }

        private static List<string> BuildComponentList(ProfileSnippetSelection selection)
        {
            var list = new List<string>(4);
            if (selection.IncludePsReadLine)
            {
                list.Add(CompositeProfileSnippetGenerator.ComponentPsReadLine);
            }

            if (selection.IncludeStarship)
            {
                list.Add(CompositeProfileSnippetGenerator.ComponentStarship);
            }

            if (selection.IncludeVfox)
            {
                list.Add(CompositeProfileSnippetGenerator.ComponentVfox);
            }

            if (selection.IncludeZoxide)
            {
                list.Add(CompositeProfileSnippetGenerator.ComponentZoxide);
            }

            return list;
        }
    }

    private sealed class StubStarshipPresetApplier(string configPath) : IStarshipPresetApplier
    {
        public string? LastAppliedPreset { get; private set; }

        public bool ShouldFail { get; set; }

        public ValueTask<WinRackResult<StarshipPresetApplyResult>> ApplyPresetAsync(
            string presetName,
            CancellationToken cancellationToken = default)
        {
            if (ShouldFail)
            {
                return ValueTask.FromResult(WinRackResult.Fail<StarshipPresetApplyResult>(WinRackErrorCode.GeneralError, "starship failed"));
            }

            LastAppliedPreset = presetName;
            return ValueTask.FromResult(WinRackResult.Ok(new StarshipPresetApplyResult(presetName, configPath, "snap-starship")));
        }
    }

    private sealed class StubTerminalVfoxPathResolver(VfoxEnvironmentInfo info) : IVfoxPathResolver
    {
        public WinRackResult<VfoxEnvironmentInfo> ResolvePaths(WinRackSettings? settings = null)
            => WinRackResult.Ok(info);

        public ValueTask<WinRackResult<VfoxEnvironmentInfo>> ProbeAsync(
            WinRackSettings? settings = null,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(info));

        public ValueTask<WinRackResult<VfoxEnvironmentInfo>> ResolveVerifiedAsync(
            WinRackSettings? settings = null,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(info));
    }

    private sealed class StubPathConflictAnalyzer(DateTimeOffset analyzedAtUtc) : IPathConflictAnalyzer
    {
        public ValueTask<WinRackResult<PathConflictAnalysisReport>> AnalyzeAsync(
            IReadOnlyCollection<string>? additionalCommands = null,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new PathConflictAnalysisReport(analyzedAtUtc, [], [], null, [], null)));

        public ValueTask<WinRackResult<PathConflictAnalysisReport>> AnalyzeWithSettingsAsync(
            WinRackSettings? settings,
            IReadOnlyCollection<string>? additionalCommands = null,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new PathConflictAnalysisReport(analyzedAtUtc, [], [], null, [], null)));
    }

    private sealed class StubSlice5VfoxService(string versionHomePath) : IVfoxService
    {
        public string VersionHomePath { get; } = versionHomePath;

        public bool LastInstallUseAfter { get; private set; }

        public string? LastInstallAlias { get; private set; }

        public string? LastUsedGlobalSpecifier { get; private set; }

        public bool FailNextUseGlobal { get; set; }

        public string? LastMigratedTarget { get; private set; }

        public ValueTask<WinRackResult<VfoxEnvironmentInfo>> ProbeEnvironmentAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxEnvironmentInfo(null, VfoxHomeSource.None, false, @"C:\tools\vfox.exe", VfoxExecutableSource.Path, new VfoxSemVer(1, 1, 1), true, true, null)));

        public ValueTask<WinRackResult<IReadOnlyList<VfoxInstalledSdk>>> ListInstalledSdksAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok<IReadOnlyList<VfoxInstalledSdk>>(
            [
                new VfoxInstalledSdk("nodejs", "22.14.0", [new VfoxSdkVersionInfo("nodejs", "22.14.0", IsCurrentGlobal: true)]),
            ]));

        public ValueTask<WinRackResult<IReadOnlyList<VfoxPluginInfo>>> ListAvailablePluginsAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok<IReadOnlyList<VfoxPluginInfo>>([]));

        public ValueTask<WinRackResult<IReadOnlyList<VfoxRemoteVersionInfo>>> SearchVersionsAsync(string sdkName, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok<IReadOnlyList<VfoxRemoteVersionInfo>>([new VfoxRemoteVersionInfo("22.14.0", Note: "LTS")]));

        public ValueTask<WinRackResult<VfoxCommandResult>> AddPluginAsync(string pluginName, string? sourceUrl = null, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => OkCmd();

        public ValueTask<WinRackResult<VfoxCommandResult>> RemovePluginAsync(string pluginName, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => OkCmd();

        public ValueTask<WinRackResult<VfoxCommandResult>> UpdatePluginAsync(string pluginName, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => OkCmd();

        public ValueTask<WinRackResult<VfoxCommandResult>> UpdateAllPluginsAsync(Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => OkCmd();

        public ValueTask<WinRackResult<VfoxCommandResult>> InstallVersionAsync(string sdkName, string version, bool reinstall = false, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => OkCmd();

        public ValueTask<WinRackResult<VfoxCommandResult>> InstallVersionAsync(string sdkName, string version, bool reinstall, bool useAfterInstall, string? aliasName, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
        {
            LastInstallUseAfter = useAfterInstall;
            LastInstallAlias = aliasName;
            return OkCmd();
        }

        public ValueTask<WinRackResult<VfoxCommandResult>> MigrateStorageAsync(string targetSdkPath, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
        {
            LastMigratedTarget = targetSdkPath;
            return OkCmd();
        }

        public ValueTask<WinRackResult<string>> GetVersionHomePathAsync(string sdkName, string version, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(VersionHomePath));

        public ValueTask<WinRackResult<VfoxCommandResult>> UninstallVersionAsync(string sdkName, string version, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => OkCmd();

        public ValueTask<WinRackResult<VfoxCommandResult>> UseGlobalVersionAsync(string sdkName, string version, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
        {
            LastUsedGlobalSpecifier = $"{sdkName}@{version}";
            if (FailNextUseGlobal)
            {
                return ValueTask.FromResult(WinRackResult.Fail<VfoxCommandResult>(WinRackErrorCode.GeneralError, "use-global-failed"));
            }

            return ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, "ok", string.Empty, EnvironmentBroadcastSucceeded: true)));
        }

        public ValueTask<WinRackResult<VfoxCommandResult>> UnuseGlobalVersionAsync(string sdkName, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => OkCmd();

        public ValueTask<WinRackResult<IReadOnlyList<VfoxAliasEntry>>> ListAliasesAsync(string? sdkName = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok<IReadOnlyList<VfoxAliasEntry>>([]));

        public ValueTask<WinRackResult<VfoxCommandResult>> SetAliasAsync(string sdkName, string aliasName, string version, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => OkCmd();

        public ValueTask<WinRackResult<VfoxCommandResult>> UnsetAliasAsync(string sdkName, string aliasName, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => OkCmd();

        public ValueTask<WinRackResult<IReadOnlyList<VfoxLinkCandidate>>> DetectExternalSdksAsync(string sdkName, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok<IReadOnlyList<VfoxLinkCandidate>>([]));

        public ValueTask<WinRackResult<VfoxCommandResult>> LinkExternalSdkAsync(string sdkName, string versionLabel, string directoryPath, Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => OkCmd();

        public ValueTask<WinRackResult<VfoxDoctorReport>> RunDoctorAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxDoctorReport(true, [], string.Empty, false)));

        public ValueTask<WinRackResult<VfoxCommandResult>> AdoptDoctorReceiptsAsync(Action<ProcessOutputLine>? onOutputLine = null, CancellationToken cancellationToken = default)
            => OkCmd();

        private static ValueTask<WinRackResult<VfoxCommandResult>> OkCmd()
            => ValueTask.FromResult(WinRackResult.Ok(new VfoxCommandResult(0, "ok", string.Empty)));
    }
}
