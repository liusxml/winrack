using System.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Localization;
using ChonkyBird.WinRack.Core.Foundation.Updates;
using ChonkyBird.WinRack.Core.Launcher.Models;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.Tests.Infrastructure;
using ChonkyBird.WinRack.Presentation.ViewModels.Run;
using ChonkyBird.WinRack.Presentation.ViewModels.Settings;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;
using Xunit;

namespace ChonkyBird.WinRack.Presentation.Tests;

public sealed class RunViewModelTests
{
    private sealed class RecordingUiDispatcher : IUiDispatcher
    {
        public int EnqueueCount { get; private set; }

        public Task EnqueueAsync(Action action)
        {
            EnqueueCount++;
            action();
            return Task.CompletedTask;
        }

        public Task<T> EnqueueAsync<T>(Func<T> func)
        {
            EnqueueCount++;
            return Task.FromResult(func());
        }
    }

    [Fact]
    public async Task AddShortcutDialogViewModelValidatesCollisionsNormalizesScoopAndMarshalsPickerUpdates()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        var localization = new FakeLocalizationService { CurrentLanguage = WinRackLanguage.EnUs };
        var localizer = new ErrorCodeLocalizer(localization);
        var picker = new FakeFilePickerService();
        var dispatcher = new RecordingUiDispatcher();

        // Prepare Scoop versioned executable with an accompanying 'current' NTFS junction target.
        var scoopVerDir = Path.Combine(sandbox.ScoopUserRoot, "apps", "mytool", "2.1.0");
        var scoopCurDir = Path.Combine(sandbox.ScoopUserRoot, "apps", "mytool", "current");
        Directory.CreateDirectory(scoopVerDir);
        var scoopVerExe = Path.Combine(scoopVerDir, "mytool.exe");
        var scoopCurExe = Path.Combine(scoopCurDir, "mytool.exe");
        await File.WriteAllBytesAsync(scoopVerExe, [0x4D, 0x5A], ct);
        CreateDirectoryJunction(scoopCurDir, scoopVerDir);

        // Prepare a real Windows .lnk pointing to the Scoop versioned exe and seed a PATH shadow exe.
        var desktopLnkPath = Path.Combine(sandbox.RootDirectory, "My Tool.lnk");
        var createLnkResult = sandbox.ShortcutFileService.CreateOrUpdateShortcut(
            desktopLnkPath,
            ShortcutTargetKind.Executable,
            scoopVerExe,
            arguments: "--serve",
            workingDirectory: sandbox.RootDirectory);
        Assert.True(createLnkResult.IsSuccess);

        var shadowExe = Path.Combine(sandbox.FakePathBinDirectory, "myshadow.exe");
        await File.WriteAllBytesAsync(shadowExe, [0x4D, 0x5A], ct);

        ShortcutEntry existingEntry = new(
            AliasId: "11111111111111111111111111111111",
            Alias: "existing",
            Owner: ShortcutOwner.UserCustom,
            ScoopScope: null,
            ScoopAppName: null,
            Kind: ShortcutTargetKind.Executable,
            TargetPath: scoopCurExe,
            Arguments: null,
            WorkingDirectory: null,
            IconPath: null,
            CreatedAtUtc: sandbox.TimeProvider.GetUtcNow());

        // Pre-fill via --add-launch from a .lnk parses arguments, working dir, and normalizes Scoop current path.
        var dialogVm = new AddShortcutDialogViewModel(
            sandbox.CollisionDetector,
            localizer,
            picker,
            dispatcher,
            [existingEntry],
            editingEntry: null,
            prefillTargetPath: desktopLnkPath);

        Assert.False(dialogVm.IsEditMode);
        Assert.Equal("my-tool", dialogVm.Alias);
        Assert.Equal(ShortcutTargetKind.Executable, dialogVm.Kind);
        Assert.Equal(scoopCurExe, dialogVm.TargetPath);
        Assert.Equal("--serve", dialogVm.Arguments);
        Assert.Equal(sandbox.RootDirectory, dialogVm.WorkingDirectory);
        Assert.True(dialogVm.HasNormalizationNotice);
        Assert.True(dialogVm.CanConfirm);

        // Hard blocks: reserved Windows command and duplicate catalog alias cannot override.
        dialogVm.Alias = "cmd";
        Assert.True(dialogVm.HasHardAliasError);
        Assert.False(dialogVm.CanConfirm);
        dialogVm.ForceShadowedOverride = true;
        Assert.False(dialogVm.CanConfirm);

        dialogVm.Alias = "existing";
        Assert.True(dialogVm.HasHardAliasError);
        Assert.False(dialogVm.CanConfirm);

        // Soft warning: PATH shadow blocks until ForceShadowedOverride is explicitly checked.
        dialogVm.Alias = "myshadow";
        Assert.False(dialogVm.HasHardAliasError);
        Assert.True(dialogVm.IsShadowedByPathWarning);
        Assert.Contains("myshadow.exe", dialogVm.ShadowingPathsDisplay, StringComparison.OrdinalIgnoreCase);
        Assert.False(dialogVm.CanConfirm);

        dialogVm.ForceShadowedOverride = true;
        Assert.True(dialogVm.CanConfirm);

        // Unsupported shell:AppsFolder target rejects saving.
        dialogVm.ApplyTargetInput("shell:AppsFolder\\Microsoft.WindowsCalculator_8wekyb3d8bbwe!App", overwriteAliasIfEmpty: false);
        Assert.True(dialogVm.HasTargetValidationMessage);
        Assert.False(dialogVm.CanConfirm);

        // Browse commands dispatch back through IUiDispatcher.
        var directExe = Path.Combine(sandbox.RootDirectory, "custom.exe");
        await File.WriteAllBytesAsync(directExe, [0x4D, 0x5A], ct);
        picker.NextFile = directExe;
        await dialogVm.BrowseTargetCommand.ExecuteAsync(null);

        picker.NextFolder = sandbox.RootDirectory;
        await dialogVm.BrowseWorkingDirectoryCommand.ExecuteAsync(null);

        var icoPath = Path.Combine(sandbox.RootDirectory, "app.ico");
        await File.WriteAllBytesAsync(icoPath, [0x00, 0x00, 0x01, 0x00], ct);
        picker.NextFile = icoPath;
        await dialogVm.BrowseIconCommand.ExecuteAsync(null);

        Assert.Equal(3, dispatcher.EnqueueCount);
        Assert.Equal(directExe, dialogVm.TargetPath);
        Assert.Equal(icoPath, dialogVm.IconPath);

        // Edit mode preserves AliasId, Owner, and Scoop metadata.
        var scoopEntry = existingEntry with
        {
            AliasId = "22222222222222222222222222222222",
            Alias = "rg",
            Owner = ShortcutOwner.ScoopManaged,
            ScoopScope = ShortcutScoopScope.User,
            ScoopAppName = "ripgrep",
        };
        var editVm = new AddShortcutDialogViewModel(
            sandbox.CollisionDetector,
            localizer,
            picker,
            dispatcher,
            [existingEntry, scoopEntry],
            editingEntry: scoopEntry);
        Assert.True(editVm.IsEditMode);
        Assert.True(editVm.CanConfirm);
        var built = editVm.BuildRequest();
        Assert.Equal(ShortcutOwner.ScoopManaged, built.Owner);
        Assert.Equal(ShortcutScoopScope.User, built.ScoopScope);
        Assert.Equal("ripgrep", built.ScoopAppName);
    }

    [Fact]
    public async Task BatchAddShortcutViewModelDisambiguatesAliasesFiltersUnsupportedAndDetectsBatchDuplicates()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        var localization = new FakeLocalizationService { CurrentLanguage = WinRackLanguage.EnUs };
        var localizer = new ErrorCodeLocalizer(localization);

        var dirOne = Path.Combine(sandbox.RootDirectory, "a");
        var dirTwo = Path.Combine(sandbox.RootDirectory, "b");
        Directory.CreateDirectory(dirOne);
        Directory.CreateDirectory(dirTwo);

        var exeOne = Path.Combine(dirOne, "runner.exe");
        var exeTwo = Path.Combine(dirTwo, "runner.exe");
        await File.WriteAllBytesAsync(exeOne, [0x4D, 0x5A], ct);
        await File.WriteAllBytesAsync(exeTwo, [0x4D, 0x5A], ct);

        var ignoredTxt = Path.Combine(sandbox.RootDirectory, "notes.txt");
        await File.WriteAllTextAsync(ignoredTxt, "ignore", ct);

        var urlShortcut = Path.Combine(sandbox.RootDirectory, "Docs Portal.url");
        var createUrl = sandbox.ShortcutFileService.CreateOrUpdateShortcut(
            urlShortcut,
            ShortcutTargetKind.Url,
            "https://example.com/docs");
        Assert.True(createUrl.IsSuccess);

        var batchVm = new BatchAddShortcutViewModel(
            [exeOne, exeTwo, urlShortcut, ignoredTxt, dirOne],
            sandbox.CollisionDetector,
            localizer,
            [],
            isDesktopImport: true);

        Assert.True(batchVm.IsDesktopImport);
        Assert.False(batchVm.IsEmpty);
        Assert.Equal(4, batchVm.Items.Count);
        Assert.Equal(4, batchVm.SelectedCount);
        Assert.True(batchVm.CanConfirm);

        // Two runner.exe files received distinct aliases ('runner' and 'runner-2').
        Assert.Equal("runner", batchVm.Items[0].Alias);
        Assert.Equal("runner-2", batchVm.Items[1].Alias);

        // Renaming second candidate to match first triggers live hard duplicate error.
        batchVm.Items[1].Alias = "runner";
        Assert.True(batchVm.Items[0].HasHardError);
        Assert.True(batchVm.Items[1].HasHardError);
        Assert.False(batchVm.CanConfirm);

        // Unchecking the duplicate clears the collision on the active row.
        batchVm.Items[1].IsSelected = false;
        Assert.False(batchVm.Items[0].HasHardError);
        Assert.True(batchVm.CanConfirm);

        var requests = batchVm.BuildRequests();
        Assert.Equal(3, requests.Count);
        Assert.Contains(requests, static r => r.Kind == ShortcutTargetKind.Url && r.TargetPath == "https://example.com/docs");
        Assert.Contains(requests, static r => r.Kind == ShortcutTargetKind.Directory);
    }

    [Fact]
    public async Task RunViewModelHandlesCrudSearchReconcilePathRegistrationDegradedResetAndUipiGuidance()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        var localization = new FakeLocalizationService { CurrentLanguage = WinRackLanguage.EnUs };
        var localizer = new ErrorCodeLocalizer(localization);
        var dialog = new FakeDialogService { NextConfirmationResult = false };
        var picker = new FakeFilePickerService();
        var shellLauncher = new FakeShellLauncher();
        var dispatcher = new InlineUiDispatcher();

        var customExe = Path.Combine(sandbox.RootDirectory, "custom-cli.exe");
        var missingScoopExe = Path.Combine(sandbox.RootDirectory, "scoop-dead.exe");
        var brokenUserExe = Path.Combine(sandbox.RootDirectory, "user-dead.exe");
        await File.WriteAllBytesAsync(customExe, [0x4D, 0x5A], ct);
        await File.WriteAllBytesAsync(missingScoopExe, [0x4D, 0x5A], ct);
        await File.WriteAllBytesAsync(brokenUserExe, [0x4D, 0x5A], ct);

        Assert.True((await sandbox.ShortcutCatalogService.AddAsync(
            new ShortcutUpsertRequest("scoopdead", ShortcutTargetKind.Executable, missingScoopExe, ShortcutOwner.ScoopManaged, ShortcutScoopScope.User, "deadpkg"),
            ct)).IsSuccess);
        Assert.True((await sandbox.ShortcutCatalogService.AddAsync(
            new ShortcutUpsertRequest("userdead", ShortcutTargetKind.Executable, brokenUserExe, ShortcutOwner.UserCustom),
            ct)).IsSuccess);

        // Delete backing targets after registration to simulate broken shortcuts on disk.
        File.Delete(missingScoopExe);
        File.Delete(brokenUserExe);

        var desktopExe = Path.Combine(sandbox.RootDirectory, "desktop-app.exe");
        await File.WriteAllBytesAsync(desktopExe, [0x4D, 0x5A], ct);

        var elevatedState = false;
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
            isProcessElevated: () => elevatedState,
            desktopCandidateEnumerator: () => [desktopExe]);

        await vm.LoadCommand.ExecuteAsync(null);
        Assert.False(vm.IsRunDirectoryOnPath);
        Assert.True(vm.NeedsRunPathRegistration);
        Assert.Equal(2, vm.TotalCount);
        Assert.Equal(1, vm.BrokenUserCount);
        var standardHint = vm.UipiGuidanceText;

        elevatedState = true;
        await vm.LoadCommand.ExecuteAsync(null);
        Assert.True(vm.IsRunningElevated);
        Assert.NotEqual(standardHint, vm.UipiGuidanceText);

        // Register User PATH integration.
        await vm.RegisterRunPathCommand.ExecuteAsync(null);
        Assert.True(vm.IsRunDirectoryOnPath);
        var pathRegCheck = await sandbox.UserPathRegistrar.IsRunDirectoryRegisteredAsync(ct);
        Assert.True(pathRegCheck.TryGetSuccess(out var pathRegValue) && pathRegValue);

        // Add shortcut via modal workflow.
        var addVm = vm.CreateAddDialogViewModel(customExe);
        Assert.True(addVm.CanConfirm);
        Assert.True(await vm.CommitAddOrEditAsync(addVm, ct));
        Assert.Equal(3, vm.TotalCount);
        Assert.Equal("custom-cli", vm.SelectedShortcut?.Alias);

        // Edit selected shortcut -> convert URL or update arguments.
        var editVm = vm.CreateEditDialogViewModel(vm.SelectedShortcut!);
        editVm.Arguments = "--version";
        Assert.True(await vm.CommitAddOrEditAsync(editVm, ct));
        Assert.Equal("--version", vm.SelectedShortcut?.Arguments);

        // Batch Desktop import.
        var batchVm = vm.CreateBatchAddDialogViewModel();
        var batchResult = await vm.CommitBatchAddAsync(batchVm, ct);
        Assert.Equal(1, batchResult.AddedCount);
        Assert.Empty(batchResult.Failures);
        Assert.Equal(4, vm.TotalCount);

        // Filtering by owner & search query.
        vm.OwnerFilter = RunOwnerFilter.ScoopManaged;
        var scoopOnly = Assert.Single(vm.FilteredShortcuts);
        Assert.Equal("scoopdead", scoopOnly.Alias);

        vm.OwnerFilter = RunOwnerFilter.All;
        vm.SearchQuery = "custom-cli";
        Assert.Single(vm.FilteredShortcuts);
        vm.SearchQuery = string.Empty;

        // OpenTargetLocation & OpenRunDirectory invoke IShellLauncher safely.
        vm.OpenTargetLocationCommand.Execute(vm.SelectedShortcut);
        vm.OpenRunDirectoryCommand.Execute(null);
        Assert.Contains(customExe, shellLauncher.RevealedPaths);
        Assert.Contains(sandbox.PathProvider.RunDirectory, shellLauncher.RevealedPaths);

        // Reconcile removes broken Scoop entry while preserving broken user shortcut.
        await vm.ReconcileCommand.ExecuteAsync(null);
        Assert.Equal(3, vm.TotalCount);
        Assert.DoesNotContain(vm.FilteredShortcuts, static item => item.Alias == "scoopdead");
        Assert.Contains(vm.FilteredShortcuts, static item => item.Alias == "userdead" && item.IsBroken);

        // Cancel delete leaves catalog unchanged; confirming removes selected alias.
        var deleteTarget = vm.FilteredShortcuts.Single(static i => i.Alias == "custom-cli");
        dialog.NextConfirmationResult = false;
        await vm.DeleteShortcutCommand.ExecuteAsync(deleteTarget);
        Assert.Equal(3, vm.TotalCount);

        dialog.NextConfirmationResult = true;
        await vm.DeleteShortcutCommand.ExecuteAsync(deleteTarget);
        Assert.Equal(2, vm.TotalCount);

        // Corrupt shortcuts.json triggers read-only degraded mode until explicitly reset.
        await File.WriteAllBytesAsync(sandbox.PathProvider.ShortcutsFilePath, [0x00, 0xFF, 0x7B], ct);
        await vm.LoadCommand.ExecuteAsync(null);
        Assert.True(vm.IsReadOnlyDegraded);
        Assert.False(await vm.CommitAddOrEditAsync(vm.CreateAddDialogViewModel(customExe), ct));

        dialog.NextConfirmationResult = true;
        await vm.ResetCorruptCatalogCommand.ExecuteAsync(null);
        Assert.False(vm.IsReadOnlyDegraded);
        Assert.Equal(0, vm.TotalCount);
    }

    [Fact]
    public async Task SettingsViewModelManagesClassicContextMenuAndHostCleanupWithJournalRollback()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        var localization = new FakeLocalizationService { CurrentLanguage = WinRackLanguage.EnUs };
        var localizer = new ErrorCodeLocalizer(localization);
        var dialog = new FakeDialogService { NextConfirmationResult = false };
        var dispatcher = new InlineUiDispatcher();
        var shellLauncher = new FakeShellLauncher();
        var taskDrawer = new TaskDrawerViewModel(dispatcher, new FakeClipboardService(), localizer, sandbox.TimeProvider);
        var updateChecker = new StubManualUpdateChecker((_, _) =>
            Task.FromResult(WinRackResult.Ok(new UpdateCheckResult(
                false,
                "1.0.0",
                "1.0.0",
                new Uri("https://github.com/liusxml/WinRack/releases/latest"),
                sandbox.TimeProvider.GetUtcNow()))));

        var appExePath = Path.Combine(sandbox.AppDirectory, "WinRack.App.exe");
        await File.WriteAllBytesAsync(appExePath, [0x4D, 0x5A], ct);

        Assert.True((await sandbox.UserPathRegistrar.EnsureRunDirectoryRegisteredAsync(ct)).IsSuccess);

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
            taskDrawer: taskDrawer,
            contextMenuRegistrar: sandbox.ContextMenuRegistrar,
            userPathRegistrar: sandbox.UserPathRegistrar,
            appExecutablePath: appExePath,
            isProcessElevated: () => false);

        await vm.LoadCommand.ExecuteAsync(null);
        Assert.True(vm.CanManageHostIntegration);
        Assert.True(vm.IsRunDirectoryOnPath);
        Assert.False(vm.IsContextMenuRegistered);
        Assert.False(vm.EnableClassicContextMenu);

        // Enabling registers HKCU verbs, saves settings.json, and adds a ChangeJournal snapshot.
        await vm.SetClassicContextMenuCommand.ExecuteAsync(true);
        Assert.True(vm.IsContextMenuRegistered);
        Assert.True(vm.EnableClassicContextMenu);
        var ctxRegCheck = await sandbox.ContextMenuRegistrar.IsRegisteredAsync(ct);
        Assert.True(ctxRegCheck.TryGetSuccess(out var ctxRegValue) && ctxRegValue);

        var loadedAfterEnable = await sandbox.SettingsStore.LoadAsync(ct);
        Assert.True(loadedAfterEnable.TryGetSuccess(out var loadedSettings));
        Assert.True(loadedSettings.Settings.EnableClassicContextMenu);

        // Cancelled host cleanup keeps PATH & context menu intact.
        dialog.NextConfirmationResult = false;
        await vm.CleanupHostEnvironmentCommand.ExecuteAsync(null);
        Assert.True(vm.IsRunDirectoryOnPath);
        Assert.True(vm.IsContextMenuRegistered);

        // Confirmed host cleanup removes User PATH entry + Explorer context menu and updates settings.json.
        dialog.NextConfirmationResult = true;
        await vm.CleanupHostEnvironmentCommand.ExecuteAsync(null);
        Assert.False(vm.IsRunDirectoryOnPath);
        Assert.False(vm.IsContextMenuRegistered);
        Assert.False(vm.EnableClassicContextMenu);
        var postCleanupPath = await sandbox.UserPathRegistrar.IsRunDirectoryRegisteredAsync(ct);
        var postCleanupCtx = await sandbox.ContextMenuRegistrar.IsRegisteredAsync(ct);
        Assert.True(postCleanupPath.TryGetSuccess(out var pathPresentAfter) && !pathPresentAfter);
        Assert.True(postCleanupCtx.TryGetSuccess(out var ctxPresentAfter) && !ctxPresentAfter);

        var loadedAfterCleanup = await sandbox.SettingsStore.LoadAsync(ct);
        Assert.True(loadedAfterCleanup.TryGetSuccess(out var cleanedSettings));
        Assert.False(cleanedSettings.Settings.EnableClassicContextMenu);
    }

    private static void CreateDirectoryJunction(string linkPath, string targetPath)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using var process = Process.Start(startInfo);
        Assert.NotNull(process);
        Assert.True(process.WaitForExit(10_000));
        Assert.Equal(0, process.ExitCode);
    }
}
