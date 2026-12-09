using System.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Localization;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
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

    [Fact]
    public async Task RunPageAndHelperEdgeCasesCoverAllTargetKindsValidationHealthAndBatchShadowBlocking()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        var localization = new FakeLocalizationService { CurrentLanguage = WinRackLanguage.EnUs };
        var localizer = new ErrorCodeLocalizer(localization);
        var dialog = new FakeDialogService { NextConfirmationResult = true };
        var picker = new FakeFilePickerService();
        var shellLauncher = new FakeShellLauncher();
        var dispatcher = new InlineUiDispatcher();
        var taskDrawer = new TaskDrawerViewModel(dispatcher, new FakeClipboardService(), localizer, sandbox.TimeProvider);

        // 1. Metadata clearing across consecutive .lnk imports + rejected .lnk sticky across alias edits.
        var appAExe = Path.Combine(sandbox.RootDirectory, "alpha.exe");
        var appBExe = Path.Combine(sandbox.RootDirectory, "beta.exe");
        var appIcon = Path.Combine(sandbox.RootDirectory, "alpha.ico");
        await File.WriteAllBytesAsync(appAExe, [0x4D, 0x5A], ct);
        await File.WriteAllBytesAsync(appBExe, [0x4D, 0x5A], ct);
        await File.WriteAllBytesAsync(appIcon, [0x00, 0x00, 0x01, 0x00], ct);

        var lnkWithMeta = Path.Combine(sandbox.RootDirectory, "WithMeta.lnk");
        var lnkNoMeta = Path.Combine(sandbox.RootDirectory, "NoMeta.lnk");
        var corruptLnk = Path.Combine(sandbox.RootDirectory, "CorruptShortcut.lnk");
        Assert.True(sandbox.ShortcutFileService.CreateOrUpdateShortcut(
            lnkWithMeta,
            ShortcutTargetKind.Executable,
            appAExe,
            arguments: "--verbose",
            workingDirectory: sandbox.RootDirectory,
            iconPath: appIcon).IsSuccess);
        Assert.True(sandbox.ShortcutFileService.CreateOrUpdateShortcut(
            lnkNoMeta,
            ShortcutTargetKind.Executable,
            appBExe).IsSuccess);
        await File.WriteAllTextAsync(corruptLnk, "not a shell link", ct);

        var dialogVm = new AddShortcutDialogViewModel(
            sandbox.CollisionDetector,
            localizer,
            picker,
            dispatcher,
            [],
            prefillTargetPath: lnkWithMeta);
        Assert.Equal("--verbose", dialogVm.Arguments);
        Assert.Equal(sandbox.RootDirectory, dialogVm.WorkingDirectory);
        Assert.Equal(appIcon, dialogVm.IconPath);
        Assert.NotEmpty(dialogVm.DialogTitle);
        Assert.Equal(3, dialogVm.AvailableKinds.Count);

        // Importing lnkNoMeta clears all previous shortcut metadata fields.
        dialogVm.ApplyTargetInput(lnkNoMeta, overwriteAliasIfEmpty: false);
        Assert.Equal(appBExe, dialogVm.TargetPath);
        Assert.Equal(string.Empty, dialogVm.Arguments);
        Assert.Equal(string.Empty, dialogVm.WorkingDirectory);
        Assert.Equal(string.Empty, dialogVm.IconPath);

        // Corrupt/unreadable .lnk keeps existing manually-entered metadata intact and rejects quoted re-pastes.
        dialogVm.Arguments = "--manual-arg";
        dialogVm.WorkingDirectory = sandbox.RootDirectory;
        dialogVm.IconPath = appIcon;
        dialogVm.ApplyTargetInput(corruptLnk, overwriteAliasIfEmpty: false);
        Assert.True(dialogVm.HasTargetValidationMessage);
        Assert.False(dialogVm.CanConfirm);
        Assert.Equal("--manual-arg", dialogVm.Arguments);
        Assert.Equal(sandbox.RootDirectory, dialogVm.WorkingDirectory);
        Assert.Equal(appIcon, dialogVm.IconPath);

        dialogVm.Alias = "new-alias";
        Assert.True(dialogVm.HasTargetValidationMessage);
        Assert.False(dialogVm.CanConfirm);

        dialogVm.TargetPath = $"\"{corruptLnk}\"";
        Assert.True(dialogVm.HasTargetValidationMessage);
        Assert.False(dialogVm.CanConfirm);

        // Replacing target with a valid path clears rejection, and URL / Directory modes validate properly.
        dialogVm.TargetPath = "https://www.example.com/guide";
        dialogVm.Kind = ShortcutTargetKind.Url;
        Assert.False(dialogVm.CanBrowseTarget);
        await dialogVm.BrowseTargetCommand.ExecuteAsync(null);
        Assert.True(dialogVm.CanConfirm);
        var urlRequest = dialogVm.BuildRequest();
        Assert.Equal(ShortcutTargetKind.Url, urlRequest.Kind);
        Assert.Equal("https://www.example.com/guide", urlRequest.TargetPath);

        dialogVm.TargetPath = "ftp://invalid.local";
        Assert.False(dialogVm.CanConfirm);
        Assert.True(dialogVm.HasTargetValidationMessage);

        // SaveErrorMessage flag notification & executable field errors.
        dialogVm.SaveErrorMessage = "Save blocked by unmanaged file.";
        Assert.True(dialogVm.HasSaveError);
        dialogVm.Kind = ShortcutTargetKind.Executable;
        dialogVm.ApplyTargetInput(appBExe, overwriteAliasIfEmpty: false);
        Assert.False(dialogVm.HasSaveError);
        dialogVm.WorkingDirectory = @"relative\path";
        Assert.False(dialogVm.CanConfirm);
        dialogVm.WorkingDirectory = string.Empty;
        dialogVm.IconPath = @"\\server\share\icon.ico";
        Assert.False(dialogVm.CanConfirm);
        dialogVm.IconPath = string.Empty;
        Assert.True(dialogVm.CanConfirm);

        // Directory pick + drive root / punctuation / >32-char alias suggestions.
        dialogVm.Kind = ShortcutTargetKind.Directory;
        picker.NextFolder = sandbox.RootDirectory;
        await dialogVm.BrowseTargetCommand.ExecuteAsync(null);
        Assert.Equal(ShortcutTargetKind.Directory, dialogVm.Kind);
        Assert.Equal(sandbox.RootDirectory, dialogVm.TargetPath);
        var sandboxDriveRoot = Path.GetPathRoot(sandbox.RootDirectory)!;
        var expectedDriveAlias = $"drive-{char.ToLowerInvariant(sandboxDriveRoot[0])}";
        Assert.Equal(expectedDriveAlias, new AddShortcutDialogViewModel(
            sandbox.CollisionDetector, localizer, picker, dispatcher, [], prefillTargetPath: sandboxDriveRoot).Alias);
        Assert.Equal("example", new AddShortcutDialogViewModel(
            sandbox.CollisionDetector, localizer, picker, dispatcher, [], prefillTargetPath: "https://www.example.com/docs").Alias);
        Assert.Equal("tool", new AddShortcutDialogViewModel(
            sandbox.CollisionDetector, localizer, picker, dispatcher, [], prefillTargetPath: Path.Combine(sandbox.RootDirectory, "---.exe")).Alias);
        Assert.Equal(32, new AddShortcutDialogViewModel(
            sandbox.CollisionDetector, localizer, picker, dispatcher, [], prefillTargetPath: Path.Combine(sandbox.RootDirectory, new string('a', 40) + ".exe")).Alias.Length);
        var invalidInputDialog = new AddShortcutDialogViewModel(
            sandbox.CollisionDetector, localizer, picker, dispatcher, []);
        invalidInputDialog.ApplyTargetInput(string.Empty, overwriteAliasIfEmpty: false);
        Assert.False(invalidInputDialog.CanConfirm);
        invalidInputDialog.ApplyTargetInput(@"::{CLSID}", overwriteAliasIfEmpty: false);
        Assert.False(invalidInputDialog.CanConfirm);
        invalidInputDialog.ApplyTargetInput(@"relative\foo.exe", overwriteAliasIfEmpty: false);
        Assert.False(invalidInputDialog.CanConfirm);

        // 2. Batch duplicates must hard-block even when the shared alias is PATH-shadowed.
        var shadowExe = Path.Combine(sandbox.FakePathBinDirectory, "dup-shadow.exe");
        await File.WriteAllBytesAsync(shadowExe, [0x4D, 0x5A], ct);
        var subOne = Path.Combine(sandbox.RootDirectory, "s1");
        var subTwo = Path.Combine(sandbox.RootDirectory, "s2");
        Directory.CreateDirectory(subOne);
        Directory.CreateDirectory(subTwo);
        var shadowCandidate1 = Path.Combine(subOne, "dup-shadow.exe");
        var shadowCandidate2 = Path.Combine(subTwo, "dup-shadow.exe");
        await File.WriteAllBytesAsync(shadowCandidate1, [0x4D, 0x5A], ct);
        await File.WriteAllBytesAsync(shadowCandidate2, [0x4D, 0x5A], ct);

        var shadowBatch = new BatchAddShortcutViewModel(
            [shadowCandidate1, shadowCandidate2],
            sandbox.CollisionDetector,
            localizer,
            []);
        shadowBatch.Items[1].Alias = shadowBatch.Items[0].Alias;
        shadowBatch.Items[0].AllowShadowedAlias = true;
        shadowBatch.Items[1].AllowShadowedAlias = true;
        Assert.True(shadowBatch.Items[0].HasHardError);
        Assert.True(shadowBatch.Items[1].HasHardError);
        Assert.False(shadowBatch.CanConfirm);

        // Distinct shadowed aliases remain overridable.
        shadowBatch.Items[1].Alias = "dup-shadow-alt";
        Assert.False(shadowBatch.Items[0].HasHardError);
        Assert.False(shadowBatch.Items[1].HasHardError);
        Assert.True(shadowBatch.CanConfirm);

        // 3. RunViewModel health variants (Healthy, Url, Directory, ShortcutFileMissing, TargetMismatch) + failure paths.
        var folderTarget = Path.Combine(sandbox.RootDirectory, "workspace-dir");
        Directory.CreateDirectory(folderTarget);
        var fileMissingExe = Path.Combine(sandbox.RootDirectory, "missingfile.exe");
        var mismatchExe = Path.Combine(sandbox.RootDirectory, "mismatch.exe");
        await File.WriteAllBytesAsync(fileMissingExe, [0x4D, 0x5A], ct);
        await File.WriteAllBytesAsync(mismatchExe, [0x4D, 0x5A], ct);

        Assert.True((await sandbox.ShortcutCatalogService.AddAsync(
            new ShortcutUpsertRequest("webdocs", ShortcutTargetKind.Url, "https://example.com/winrack"), ct)).IsSuccess);
        Assert.True((await sandbox.ShortcutCatalogService.AddAsync(
            new ShortcutUpsertRequest("work", ShortcutTargetKind.Directory, folderTarget), ct)).IsSuccess);
        Assert.True((await sandbox.ShortcutCatalogService.AddAsync(
            new ShortcutUpsertRequest("nofile", ShortcutTargetKind.Executable, fileMissingExe), ct)).IsSuccess);
        Assert.True((await sandbox.ShortcutCatalogService.AddAsync(
            new ShortcutUpsertRequest("tampered", ShortcutTargetKind.Executable, mismatchExe), ct)).IsSuccess);

        // Delete nofile.lnk & tamper tampered.lnk on disk to exercise health badges via real FS.
        File.Delete(Path.Combine(sandbox.PathProvider.RunDirectory, "nofile.lnk"));
        Assert.True(sandbox.ShortcutFileService.CreateOrUpdateShortcut(
            Path.Combine(sandbox.PathProvider.RunDirectory, "tampered.lnk"),
            ShortcutTargetKind.Executable,
            appAExe).IsSuccess);

        var runVm = new RunViewModel(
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
            taskDrawer: taskDrawer);

        await runVm.LoadCommand.ExecuteAsync(null);
        Assert.Equal(4, runVm.TotalCount);
        Assert.Equal(2, runVm.BrokenUserCount);
        Assert.True(runVm.HasBrokenUserShortcuts);
        Assert.True(runVm.HasSelectedShortcut);
        Assert.False(runVm.IsFilteredEmpty);

        var webRow = runVm.FilteredShortcuts.Single(static i => i.Alias == "webdocs");
        Assert.Equal(ShortcutTargetKind.Url, webRow.Kind);
        Assert.True(webRow.IsHealthy);
        Assert.True(webRow.IsUserCustom);
        Assert.False(webRow.IsScoopManaged);
        Assert.False(webRow.HasArguments);
        Assert.False(webRow.HasWorkingDirectory);
        Assert.False(webRow.HasIconPath);
        Assert.False(webRow.HasHealthDetail);
        Assert.False(webRow.HasScoopSource);
        Assert.NotEmpty(webRow.CreatedAtDisplay);
        Assert.NotEmpty(webRow.ShortcutFilePath);
        runVm.OpenTargetLocationCommand.Execute(webRow);
        Assert.Contains("https://example.com/winrack", shellLauncher.OpenedUrls);

        Assert.Contains(runVm.FilteredShortcuts, static i => i.Alias == "nofile" && i.HealthStatus == ShortcutHealthStatus.ShortcutFileMissing);
        Assert.Contains(runVm.FilteredShortcuts, static i => i.Alias == "tampered" && i.HealthStatus == ShortcutHealthStatus.TargetMismatch);

        // UserCustom filter + unmanaged file blocking CommitAddOrEditAsync & partial CommitBatchAddAsync.
        runVm.OwnerFilter = RunOwnerFilter.UserCustom;
        Assert.Equal(4, runVm.FilteredShortcuts.Count);

        var blockedAlias = "unmanaged-clash";
        await File.WriteAllTextAsync(Path.Combine(sandbox.PathProvider.RunDirectory, $"{blockedAlias}.lnk"), "clash", ct);
        var blockedVm = runVm.CreateAddDialogViewModel(appAExe);
        blockedVm.Alias = blockedAlias;
        Assert.False(await runVm.CommitAddOrEditAsync(blockedVm, ct));
        Assert.True(runVm.HasErrorBanner);
        Assert.True(blockedVm.HasSaveError);
        Assert.Equal(runVm.ErrorBanner, blockedVm.SaveErrorMessage);

        var partialBatch = runVm.CreateBatchAddDialogViewModel([appBExe]);
        partialBatch.Items[0].Alias = blockedAlias;
        var partialResult = await runVm.CommitBatchAddAsync(partialBatch, ct);
        Assert.Equal(0, partialResult.AddedCount);
        Assert.Single(partialResult.Failures);
        Assert.True(runVm.HasErrorBanner);

        // Cancelled reset keeps corrupt state.
        dialog.NextConfirmationResult = false;
        await runVm.ResetCorruptCatalogCommand.ExecuteAsync(null);
    }

    [Fact]
    public async Task RunViewModelAndSettingsViewModelHandleHealthFailuresAndUnsavedPreferencePreservation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        var localization = new FakeLocalizationService { CurrentLanguage = WinRackLanguage.EnUs };
        var localizer = new ErrorCodeLocalizer(localization);
        var dialog = new FakeDialogService { NextConfirmationResult = true };
        var picker = new FakeFilePickerService();
        var shellLauncher = new FakeShellLauncher();
        var dispatcher = new InlineUiDispatcher();
        var taskDrawer = new TaskDrawerViewModel(dispatcher, new FakeClipboardService(), localizer, sandbox.TimeProvider);
        var updateChecker = new StubManualUpdateChecker((_, _) =>
            Task.FromResult(WinRackResult.Ok(new UpdateCheckResult(
                false,
                "1.0.0",
                "1.0.0",
                new Uri("https://github.com/liusxml/WinRack/releases/latest"),
                sandbox.TimeProvider.GetUtcNow()))));

        var appExe = Path.Combine(sandbox.AppDirectory, "WinRack.App.exe");
        var toolExe = Path.Combine(sandbox.RootDirectory, "tool.exe");
        await File.WriteAllBytesAsync(appExe, [0x4D, 0x5A], ct);
        await File.WriteAllBytesAsync(toolExe, [0x4D, 0x5A], ct);
        Assert.True((await sandbox.ShortcutCatalogService.AddAsync(
            new ShortcutUpsertRequest("mytool", ShortcutTargetKind.Executable, toolExe), ct)).IsSuccess);

        // Failed InspectHealthAsync surfaces unknown health + ErrorBanner without counting unverified items as broken.
        var failingCatalog = new FailingHealthCatalogDecorator(sandbox.ShortcutCatalogService);
        var runVm = new RunViewModel(
            failingCatalog,
            sandbox.ShortcutReconciler,
            sandbox.UserPathRegistrar,
            sandbox.CollisionDetector,
            sandbox.PathProvider,
            dialog,
            picker,
            shellLauncher,
            localizer,
            dispatcher,
            taskDrawer: taskDrawer);

        await runVm.LoadCommand.ExecuteAsync(null);
        Assert.True(runVm.HasErrorBanner);
        var degradedHealthRow = Assert.Single(runVm.FilteredShortcuts);
        Assert.True(degradedHealthRow.IsHealthUnknown);
        Assert.False(degradedHealthRow.IsHealthy);
        Assert.False(degradedHealthRow.IsBroken);
        Assert.Equal("Unknown", degradedHealthRow.HealthDisplay);
        Assert.Equal(0, runVm.BrokenUserCount);

        // Shutdown cancellation mid-batch preserves completed additions in BatchCommitResult.
        var secondBatchExe = Path.Combine(sandbox.RootDirectory, "batch-two.exe");
        await File.WriteAllBytesAsync(secondBatchExe, [0x4D, 0x5A], ct);
        var cancelAfterFirstCatalog = new CancellingSecondAddCatalogDecorator(sandbox.ShortcutCatalogService);
        var batchShutdownVm = new RunViewModel(
            cancelAfterFirstCatalog,
            sandbox.ShortcutReconciler,
            sandbox.UserPathRegistrar,
            sandbox.CollisionDetector,
            sandbox.PathProvider,
            dialog,
            picker,
            shellLauncher,
            localizer,
            dispatcher,
            taskDrawer: taskDrawer);
        Task<bool>? shutdownDrainTask = null;
        cancelAfterFirstCatalog.OnFirstAddCompleted = () =>
            shutdownDrainTask = taskDrawer.CancelAndWaitForShutdownAsync(TimeSpan.FromSeconds(5));

        var shutdownBatchVm = batchShutdownVm.CreateBatchAddDialogViewModel([appExe, secondBatchExe]);
        shutdownBatchVm.Items[0].Alias = "batch-one";
        shutdownBatchVm.Items[1].Alias = "batch-two";
        var shutdownBatchResult = await batchShutdownVm.CommitBatchAddAsync(shutdownBatchVm, ct);
        Assert.Equal(1, shutdownBatchResult.AddedCount);
        Assert.Empty(shutdownBatchResult.Failures);
        Assert.NotNull(shutdownDrainTask);
        Assert.True(await shutdownDrainTask);
        Assert.False(taskDrawer.HasActiveBlockingOperation);

        // SettingsViewModel preserves unsaved Theme/Language/CustomScoopRoot edits across host toggles & cleanup.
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
            taskDrawer: taskDrawer,
            contextMenuRegistrar: sandbox.ContextMenuRegistrar,
            userPathRegistrar: sandbox.UserPathRegistrar,
            appExecutablePath: appExe,
            isProcessElevated: () => true);

        await settingsVm.LoadCommand.ExecuteAsync(null);
        Assert.True(settingsVm.IsRunningElevated);
        Assert.Contains("not", settingsVm.ClassicContextMenuStatusText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("not", settingsVm.RunPathStatusText, StringComparison.OrdinalIgnoreCase);

        var unsavedScoopRoot = Path.Combine(sandbox.RootDirectory, "unsaved-scoop");
        settingsVm.SelectedTheme = WinRackTheme.Dark;
        settingsVm.SelectedLanguage = WinRackLanguage.ZhTw;
        settingsVm.CustomScoopRoot = unsavedScoopRoot;

        await settingsVm.SetClassicContextMenuCommand.ExecuteAsync(true);
        Assert.True(settingsVm.IsContextMenuRegistered);
        Assert.Equal(WinRackTheme.Dark, settingsVm.SelectedTheme);
        Assert.Equal(WinRackLanguage.ZhTw, settingsVm.SelectedLanguage);
        Assert.Equal(unsavedScoopRoot, settingsVm.CustomScoopRoot);

        await settingsVm.CleanupHostEnvironmentCommand.ExecuteAsync(null);
        Assert.False(settingsVm.IsContextMenuRegistered);
        Assert.Equal(WinRackTheme.Dark, settingsVm.SelectedTheme);
        Assert.Equal(WinRackLanguage.ZhTw, settingsVm.SelectedLanguage);
        Assert.Equal(unsavedScoopRoot, settingsVm.CustomScoopRoot);

        // LockBusy failure from registrar resets state cleanly without crashing.
        var lockBusyVm = new SettingsViewModel(
            sandbox.SettingsStore,
            sandbox.ChangeJournal,
            updateChecker,
            sandbox.PathProvider,
            sandbox.ScoopPathResolver,
            dialog,
            shellLauncher,
            localizer,
            dispatcher,
            contextMenuRegistrar: new FailingContextMenuRegistrar(),
            userPathRegistrar: sandbox.UserPathRegistrar,
            appExecutablePath: appExe);
        await lockBusyVm.LoadCommand.ExecuteAsync(null);
        await lockBusyVm.SetClassicContextMenuCommand.ExecuteAsync(true);
        Assert.False(lockBusyVm.IsContextMenuRegistered);
        Assert.False(string.IsNullOrWhiteSpace(lockBusyVm.ErrorBanner));
    }

    private sealed class FailingHealthCatalogDecorator(
        ChonkyBird.WinRack.Core.Launcher.Services.IShortcutCatalogService inner)
        : ChonkyBird.WinRack.Core.Launcher.Services.IShortcutCatalogService
    {
        public ValueTask<WinRackResult<ShortcutCatalogLoadResult>> LoadAsync(CancellationToken cancellationToken = default)
            => inner.LoadAsync(cancellationToken);

        public ValueTask<WinRackResult<ShortcutEntry>> AddAsync(ShortcutUpsertRequest request, CancellationToken cancellationToken = default)
            => inner.AddAsync(request, cancellationToken);

        public ValueTask<WinRackResult<ShortcutEntry>> UpdateAsync(string aliasId, ShortcutUpsertRequest request, CancellationToken cancellationToken = default)
            => inner.UpdateAsync(aliasId, request, cancellationToken);

        public ValueTask<WinRackResult<ShortcutEntry>> RemoveAsync(string aliasId, bool requireScoopManaged = false, CancellationToken cancellationToken = default)
            => inner.RemoveAsync(aliasId, requireScoopManaged, cancellationToken);

        public ValueTask<WinRackResult<IReadOnlyList<ShortcutEntry>>> RemoveByScoopAppAsync(string scoopAppName, ShortcutScoopScope? scoopScope = null, CancellationToken cancellationToken = default)
            => inner.RemoveByScoopAppAsync(scoopAppName, scoopScope, cancellationToken);

        public ValueTask<WinRackResult<IReadOnlyList<ShortcutDiagnosticItem>>> InspectHealthAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Fail<IReadOnlyList<ShortcutDiagnosticItem>>(
                WinRackErrorCode.LockBusy,
                "Simulated concurrent handle during health inspection."));

        public ValueTask<WinRackResult<ShortcutsDocument>> ResetCorruptCatalogAsync(CancellationToken cancellationToken = default)
            => inner.ResetCorruptCatalogAsync(cancellationToken);
    }

    private sealed class CancellingSecondAddCatalogDecorator(
        ChonkyBird.WinRack.Core.Launcher.Services.IShortcutCatalogService inner)
        : ChonkyBird.WinRack.Core.Launcher.Services.IShortcutCatalogService
    {
        private int _addCount;

        public Action? OnFirstAddCompleted { get; set; }

        public ValueTask<WinRackResult<ShortcutCatalogLoadResult>> LoadAsync(CancellationToken cancellationToken = default)
            => inner.LoadAsync(cancellationToken);

        public async ValueTask<WinRackResult<ShortcutEntry>> AddAsync(
            ShortcutUpsertRequest request,
            CancellationToken cancellationToken = default)
        {
            var result = await inner.AddAsync(request, cancellationToken).ConfigureAwait(false);
            if (++_addCount == 1)
            {
                OnFirstAddCompleted?.Invoke();
            }

            return result;
        }

        public ValueTask<WinRackResult<ShortcutEntry>> UpdateAsync(string aliasId, ShortcutUpsertRequest request, CancellationToken cancellationToken = default)
            => inner.UpdateAsync(aliasId, request, cancellationToken);

        public ValueTask<WinRackResult<ShortcutEntry>> RemoveAsync(string aliasId, bool requireScoopManaged = false, CancellationToken cancellationToken = default)
            => inner.RemoveAsync(aliasId, requireScoopManaged, cancellationToken);

        public ValueTask<WinRackResult<IReadOnlyList<ShortcutEntry>>> RemoveByScoopAppAsync(string scoopAppName, ShortcutScoopScope? scoopScope = null, CancellationToken cancellationToken = default)
            => inner.RemoveByScoopAppAsync(scoopAppName, scoopScope, cancellationToken);

        public ValueTask<WinRackResult<IReadOnlyList<ShortcutDiagnosticItem>>> InspectHealthAsync(CancellationToken cancellationToken = default)
            => inner.InspectHealthAsync(cancellationToken);

        public ValueTask<WinRackResult<ShortcutsDocument>> ResetCorruptCatalogAsync(CancellationToken cancellationToken = default)
            => inner.ResetCorruptCatalogAsync(cancellationToken);
    }

    private sealed class FailingContextMenuRegistrar
        : ChonkyBird.WinRack.Core.Launcher.Registry.IContextMenuRegistrar
    {
        public ValueTask<WinRackResult<bool>> IsRegisteredAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(false));

        public ValueTask<WinRackResult<ChonkyBird.WinRack.Core.Launcher.Registry.ContextMenuMutationResult>> RegisterAsync(
            string appExecutablePath,
            string? menuLabel = null,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Fail<ChonkyBird.WinRack.Core.Launcher.Registry.ContextMenuMutationResult>(
                WinRackErrorCode.LockBusy,
                "Simulated LockBusy during context menu registration."));

        public ValueTask<WinRackResult<ChonkyBird.WinRack.Core.Launcher.Registry.ContextMenuMutationResult>> UnregisterAsync(
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(
                new ChonkyBird.WinRack.Core.Launcher.Registry.ContextMenuMutationResult(false, null)));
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
