using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Interop;
using ChonkyBird.WinRack.Core.Foundation.Localization;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Tests.Infrastructure;
using Microsoft.Win32;
using Xunit;

namespace ChonkyBird.WinRack.Core.Tests.Foundation;

public sealed class AtomicFileWriterAndJournalTests
{
    private static readonly string[] InitialMultiString = ["a", "b"];
    private static readonly string[] ModifiedMultiString = ["x", "y"];
    private static readonly byte[] InitialBinary = [1, 2, 3, 4];
    private static readonly byte[] ModifiedBinary = [9, 8, 7];

    [Fact]
    public async Task AtomicFileWriterRetriesTransientContentionAndLeavesNoTempFiles()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var dir = Path.Combine(sandbox.RootDirectory, "atomic");
        Directory.CreateDirectory(dir);
        var target = Path.Combine(dir, "config.json");
        await File.WriteAllTextAsync(target, "initial", TestContext.Current.CancellationToken);

        var retryObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = new FileStream(target, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        try
        {
            var writer = new AtomicFileWriter(
                [
                    TimeSpan.FromMilliseconds(20),
                    TimeSpan.FromMilliseconds(40),
                    TimeSpan.FromMilliseconds(80),
                    TimeSpan.FromMilliseconds(120),
                    TimeSpan.FromMilliseconds(160),
                ],
                onMoveRetry: _ => retryObserved.TrySetResult());

            var writeTask = writer.WriteAllTextAsync(target, "{\"ok\":true}", TestContext.Current.CancellationToken);
            await Task.WhenAny(retryObserved.Task, writeTask);
            await holder.DisposeAsync();
            await writeTask;
        }
        finally
        {
            await holder.DisposeAsync();
        }

        Assert.Equal("{\"ok\":true}", await AtomicFileWriter.ReadAllTextSharedAsync(target, TestContext.Current.CancellationToken));
        Assert.Empty(Directory.EnumerateFiles(dir, "*.tmp", SearchOption.TopDirectoryOnly));
    }

    [Fact]
    public void AtomicFileWriterSyncRoundTripAndSharedReadSucceeds()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var dir = Path.Combine(sandbox.RootDirectory, "atomic-sync");
        Directory.CreateDirectory(dir);
        var syncTarget = Path.Combine(dir, "sync.txt");

        AtomicFileWriter.Default.WriteAllTextSync(syncTarget, "sync-content");
        Assert.Equal("sync-content", AtomicFileWriter.ReadAllTextShared(syncTarget));
        Assert.Equal("sync-content"u8.ToArray(), AtomicFileWriter.ReadAllBytesShared(syncTarget));
    }

    [Fact]
    public async Task AtomicFileWriterThrowsAndCleansTempFileWhenContentionNeverClears()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var dir = Path.Combine(sandbox.RootDirectory, "atomic-fail");
        Directory.CreateDirectory(dir);
        var target = Path.Combine(dir, "locked.json");
        await File.WriteAllTextAsync(target, "locked", TestContext.Current.CancellationToken);

        using var permanentLock = new FileStream(target, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var fastWriter = new AtomicFileWriter([TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(5)]);

        var lockError = await Assert.ThrowsAnyAsync<Exception>(() =>
            fastWriter.WriteAllTextAsync(target, "new-value", TestContext.Current.CancellationToken));
        Assert.True(lockError is IOException or UnauthorizedAccessException);

        Assert.Empty(Directory.EnumerateFiles(dir, "*.tmp", SearchOption.TopDirectoryOnly));
    }

    [Fact]
    public async Task SettingsStoreLoadsDefaultsWhenMissingRoundTripsSchemaAndRecordsSnapshot()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider();
        var locks = new FileCrossProcessLockManager(paths, ProcessRole.Gui, sandbox.TimeProvider);
        var journal = new FileChangeJournal(paths, AtomicFileWriter.Default, sandbox.TimeProvider);
        var store = new WinRackSettingsStore(paths, locks, AtomicFileWriter.Default, journal, sandbox.TimeProvider);

        var initialLoad = store.LoadSync();
        Assert.True(initialLoad.TryGetSuccess(out var initialState));
        Assert.False(initialState.RecoveredFromCorruption);
        Assert.Equal(WinRackSettings.CurrentSchemaVersion, initialState.Settings.SchemaVersion);
        Assert.Equal(WinRackTheme.System, initialState.Settings.Theme);

        var updated = new WinRackSettings
        {
            HasCompletedOnboarding = true,
            Theme = WinRackTheme.Dark,
            Language = WinRackLanguage.ZhCn,
            EnableClassicContextMenu = true,
            DismissedCheckupRuleIds = ["BaselineAria2"],
            CustomScoopRoot = @"D:\Scoop",
            CustomVfoxHome = @"D:\Vfox",
            WindowPlacement = new WindowPlacementRecord(120, 80, 1280, 840, false),
        };

        var saveResult = await store.SaveAsync(updated, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(saveResult.IsSuccess);

        var rawJson = await AtomicFileWriter.ReadAllTextSharedAsync(paths.SettingsFilePath, TestContext.Current.CancellationToken);
        Assert.Contains("\"theme\": \"dark\"", rawJson, StringComparison.Ordinal);
        Assert.Contains("\"language\": \"zh-CN\"", rawJson, StringComparison.Ordinal);
        Assert.Contains("\"schemaVersion\": 1", rawJson, StringComparison.Ordinal);

        var reloadedResult = await store.LoadAsync(TestContext.Current.CancellationToken);
        Assert.True(reloadedResult.TryGetSuccess(out var reloaded));
        Assert.True(reloaded.Settings.HasCompletedOnboarding);
        Assert.Equal(WinRackTheme.Dark, reloaded.Settings.Theme);
        Assert.Equal(WinRackLanguage.ZhCn, reloaded.Settings.Language);
        Assert.Equal(["BaselineAria2"], reloaded.Settings.DismissedCheckupRuleIds);
        Assert.Equal(new WindowPlacementRecord(120, 80, 1280, 840, false), reloaded.Settings.WindowPlacement);

        var snapshotsResult = await journal.ListSnapshotsAsync(TestContext.Current.CancellationToken);
        Assert.True(snapshotsResult.TryGetSuccess(out var snapshots));
        Assert.Single(snapshots);
        Assert.Equal(ChangeTrigger.Settings, snapshots[0].Trigger);
        Assert.False(snapshots[0].Entries[0].ExistedBefore);
    }

    [Fact]
    public async Task SettingsStoreSaveWindowPlacementBypassesChangeJournal()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider();
        var locks = new FileCrossProcessLockManager(paths, ProcessRole.Gui, sandbox.TimeProvider);
        var journal = new FileChangeJournal(paths, AtomicFileWriter.Default, sandbox.TimeProvider);
        var store = new WinRackSettingsStore(paths, locks, AtomicFileWriter.Default, journal, sandbox.TimeProvider);

        var placement = new WindowPlacementRecord(50, 60, 1440, 900, true);
        var savePlacement = await store.SaveWindowPlacementAsync(placement, TestContext.Current.CancellationToken);
        Assert.True(savePlacement.TryGetSuccess(out var savedSettings));
        Assert.Equal(placement, savedSettings.WindowPlacement);

        var reloaded = await store.LoadAsync(TestContext.Current.CancellationToken);
        Assert.True(reloaded.TryGetSuccess(out var loadedState));
        Assert.Equal(placement, loadedState.Settings.WindowPlacement);

        var snapshotsResult = await journal.ListSnapshotsAsync(TestContext.Current.CancellationToken);
        Assert.True(snapshotsResult.TryGetSuccess(out var snapshots));
        Assert.Empty(snapshots);
    }

    [Fact]
    public async Task SettingsStoreBacksUpMalformedSettingsAndRecoversDefaults()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider();
        paths.EnsureDirectoriesExist();

        var corruptPayload = "{ malformed-json: [";
        await File.WriteAllTextAsync(paths.SettingsFilePath, corruptPayload, TestContext.Current.CancellationToken);

        var locks = new FileCrossProcessLockManager(paths, ProcessRole.Cli, sandbox.TimeProvider);
        var store = new WinRackSettingsStore(paths, locks, AtomicFileWriter.Default, timeProvider: sandbox.TimeProvider);

        var loadResult = await store.LoadAsync(TestContext.Current.CancellationToken);
        Assert.True(loadResult.TryGetSuccess(out var state));
        Assert.True(state.RecoveredFromCorruption);
        Assert.NotNull(state.CorruptBackupPath);
        Assert.EndsWith(".bak", state.CorruptBackupPath, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(state.CorruptBackupPath));
        Assert.False(File.Exists(paths.SettingsFilePath));
        Assert.Equal(corruptPayload, await File.ReadAllTextAsync(state.CorruptBackupPath, TestContext.Current.CancellationToken));
        Assert.Equal(WinRackSettings.CurrentSchemaVersion, state.Settings.SchemaVersion);
    }

    [Fact]
    public async Task SettingsStoreBlocksFutureSchemaVersionOnLoadSaveAndWindowPlacement()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider();
        paths.EnsureDirectoriesExist();

        const string futureJson = "{\"schemaVersion\":2,\"theme\":\"light\"}";
        await File.WriteAllTextAsync(paths.SettingsFilePath, futureJson, TestContext.Current.CancellationToken);

        var locks = new FileCrossProcessLockManager(paths, ProcessRole.Gui, sandbox.TimeProvider);
        var store = new WinRackSettingsStore(paths, locks, AtomicFileWriter.Default, timeProvider: sandbox.TimeProvider);

        var syncLoad = store.LoadSync();
        Assert.True(syncLoad.TryGetFailure(out var syncFailure));
        Assert.Equal(WinRackErrorCode.UnsupportedSchemaVersion, syncFailure.Code);

        var asyncLoad = await store.LoadAsync(TestContext.Current.CancellationToken);
        Assert.True(asyncLoad.TryGetFailure(out var asyncFailure));
        Assert.Equal(WinRackErrorCode.UnsupportedSchemaVersion, asyncFailure.Code);

        var saveResult = await store.SaveAsync(WinRackSettings.CreateDefault(), cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(saveResult.TryGetFailure(out var saveFailure));
        Assert.Equal(WinRackErrorCode.UnsupportedSchemaVersion, saveFailure.Code);

        var placementResult = await store.SaveWindowPlacementAsync(
            new WindowPlacementRecord(0, 0, 1000, 700, false),
            TestContext.Current.CancellationToken);
        Assert.True(placementResult.TryGetFailure(out var placementFailure));
        Assert.Equal(WinRackErrorCode.UnsupportedSchemaVersion, placementFailure.Code);

        Assert.Equal(futureJson, await File.ReadAllTextAsync(paths.SettingsFilePath, TestContext.Current.CancellationToken));
        Assert.Empty(Directory.EnumerateFiles(paths.DataRoot, "settings.corrupt-*.bak", SearchOption.TopDirectoryOnly));
    }

    [Fact]
    public async Task ChangeJournalEnforcesFifoLimitOfThirtySnapshots()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider();
        var journal = new FileChangeJournal(paths, AtomicFileWriter.Default, sandbox.TimeProvider);
        var samplePath = Path.Combine(paths.DataRoot, "sample.yaml");

        for (var i = 0; i < 35; i++)
        {
            sandbox.TimeProvider.Advance(TimeSpan.FromSeconds(1));
            var entry = new ChangeSnapshotEntry(
                SnapshotTargetKind.YamlFile,
                samplePath,
                RegistryKey: null,
                ValueName: null,
                ValueKind: null,
                ExistedBefore: false,
                PreviousContent: null,
                PreviousHash: null);

            var recordResult = await journal.RecordSnapshotAsync(
                ChangeTrigger.VfoxConfig,
                $"Snapshot {i}",
                [entry],
                $"snap-{i:D2}",
                TestContext.Current.CancellationToken);
            Assert.True(recordResult.IsSuccess);
        }

        var files = Directory.GetFiles(paths.SnapshotsDirectory, "*.json", SearchOption.TopDirectoryOnly);
        Assert.Equal(FileChangeJournal.MaxSnapshotCount, files.Length);

        var listResult = await journal.ListSnapshotsAsync(TestContext.Current.CancellationToken);
        Assert.True(listResult.TryGetSuccess(out var list));
        Assert.Equal(30, list.Count);
        Assert.Equal("snap-34", list[0].SnapshotId);
        Assert.Equal("snap-05", list[^1].SnapshotId);
    }

    [Fact]
    public async Task ChangeJournalRollbackDeletesNewlyCreatedFileAndDetectsExternalConflicts()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider();
        var journal = new FileChangeJournal(paths, AtomicFileWriter.Default, sandbox.TimeProvider);

        var createdFilePath = Path.Combine(paths.DataRoot, "created.yaml");
        var newFileSnapshot = await journal.RecordSnapshotAsync(
            ChangeTrigger.VfoxConfig,
            "Create vfox yaml",
            [
                new ChangeSnapshotEntry(
                    SnapshotTargetKind.YamlFile,
                    createdFilePath,
                    null,
                    null,
                    null,
                    ExistedBefore: false,
                    PreviousContent: null,
                    PreviousHash: null),
            ],
            "new-file",
            TestContext.Current.CancellationToken);
        Assert.True(newFileSnapshot.IsSuccess);

        await File.WriteAllTextAsync(createdFilePath, "created: true", TestContext.Current.CancellationToken);

        var unfinalizedConflict = await journal.RollbackAsync("new-file", cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(unfinalizedConflict.TryGetFailure(out var unfinalizedFailure));
        Assert.Equal(WinRackErrorCode.SnapshotConflict, unfinalizedFailure.Code);
        Assert.True(File.Exists(createdFilePath));

        var finalizeNew = await journal.FinalizePostChangeStateAsync("new-file", TestContext.Current.CancellationToken);
        Assert.True(finalizeNew.IsSuccess);

        var deleteRollback = await journal.RollbackAsync("new-file", cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(deleteRollback.IsSuccess);
        Assert.False(File.Exists(createdFilePath));

        sandbox.TimeProvider.Advance(TimeSpan.FromSeconds(2));
        var trackedFilePath = Path.Combine(paths.DataRoot, "tracked.json");
        const string initialText = "{\"version\":1}";
        await File.WriteAllTextAsync(trackedFilePath, initialText, TestContext.Current.CancellationToken);

        var trackedSnapshot = await journal.RecordSnapshotAsync(
            ChangeTrigger.Settings,
            "Modify tracked json",
            [
                new ChangeSnapshotEntry(
                    SnapshotTargetKind.JsonFile,
                    trackedFilePath,
                    null,
                    null,
                    null,
                    ExistedBefore: true,
                    PreviousContent: initialText,
                    PreviousHash: FileChangeJournal.ComputeSha256Hex(initialText)),
            ],
            "mod-file",
            TestContext.Current.CancellationToken);
        Assert.True(trackedSnapshot.IsSuccess);

        await File.WriteAllTextAsync(trackedFilePath, "{\"version\":2}", TestContext.Current.CancellationToken);
        var finalized = await journal.FinalizePostChangeStateAsync("mod-file", TestContext.Current.CancellationToken);
        Assert.True(finalized.IsSuccess);

        await File.WriteAllTextAsync(trackedFilePath, "{\"version\":999}", TestContext.Current.CancellationToken);
        var conflictsResult = await journal.CheckRollbackConflictsAsync("mod-file", TestContext.Current.CancellationToken);
        Assert.True(conflictsResult.TryGetSuccess(out var conflicts));
        Assert.Single(conflicts);
        Assert.Equal(trackedFilePath, conflicts[0].TargetDisplay);

        var blockedRollback = await journal.RollbackAsync("mod-file", forceOnConflict: false, TestContext.Current.CancellationToken);
        Assert.True(blockedRollback.TryGetFailure(out var conflictFailure));
        Assert.Equal(WinRackErrorCode.SnapshotConflict, conflictFailure.Code);
        Assert.Equal("{\"version\":999}", await File.ReadAllTextAsync(trackedFilePath, TestContext.Current.CancellationToken));

        var forcedRollback = await journal.RollbackAsync("mod-file", forceOnConflict: true, TestContext.Current.CancellationToken);
        Assert.True(forcedRollback.IsSuccess);
        Assert.Equal(initialText, await File.ReadAllTextAsync(trackedFilePath, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ChangeJournalRollsBackIsolatedHkcuRegistryValuesAndDetectsDrift()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider();
        var journal = new FileChangeJournal(paths, AtomicFileWriter.Default, sandbox.TimeProvider);

        var testSubKey = $@"Software\ChonkyBird\WinRackTests\{Guid.NewGuid():N}";
        var fullRegPath = $@"HKCU\{testSubKey}";

        try
        {
            using (var key = Registry.CurrentUser.CreateSubKey(testSubKey, writable: true))
            {
                key.SetValue("ExistingDword", 1, RegistryValueKind.DWord);
                key.SetValue("ExistingMulti", InitialMultiString, RegistryValueKind.MultiString);
            }

            const string multiSerialized = "[\"a\",\"b\"]";
            var entries = new[]
            {
                new ChangeSnapshotEntry(
                    SnapshotTargetKind.RegistryValue,
                    TargetPath: null,
                    fullRegPath,
                    "ExistingDword",
                    nameof(RegistryValueKind.DWord),
                    ExistedBefore: true,
                    PreviousContent: "1",
                    PreviousHash: FileChangeJournal.ComputeRegistryValueHash(RegistryValueKind.DWord, "1")),
                new ChangeSnapshotEntry(
                    SnapshotTargetKind.RegistryValue,
                    TargetPath: null,
                    fullRegPath,
                    "ExistingMulti",
                    nameof(RegistryValueKind.MultiString),
                    ExistedBefore: true,
                    PreviousContent: multiSerialized,
                    PreviousHash: FileChangeJournal.ComputeRegistryValueHash(RegistryValueKind.MultiString, multiSerialized)),
                new ChangeSnapshotEntry(
                    SnapshotTargetKind.RegistryValue,
                    TargetPath: null,
                    fullRegPath,
                    "AddedValue",
                    nameof(RegistryValueKind.String),
                    ExistedBefore: false,
                    PreviousContent: null,
                    PreviousHash: null),
            };

            var snapshotResult = await journal.RecordSnapshotAsync(
                ChangeTrigger.LauncherRegistry,
                "Modify isolated HKCU test values",
                entries,
                "reg-test",
                TestContext.Current.CancellationToken);
            Assert.True(snapshotResult.IsSuccess);

            using (var key = Registry.CurrentUser.CreateSubKey(testSubKey, writable: true))
            {
                key.SetValue("ExistingDword", 2, RegistryValueKind.DWord);
                key.SetValue("ExistingMulti", ModifiedMultiString, RegistryValueKind.MultiString);
                key.SetValue("AddedValue", "temp-added", RegistryValueKind.String);
            }

            var finalized = await journal.FinalizePostChangeStateAsync("reg-test", TestContext.Current.CancellationToken);
            Assert.True(finalized.IsSuccess);

            using (var key = Registry.CurrentUser.CreateSubKey(testSubKey, writable: true))
            {
                key.SetValue("ExistingDword", 99, RegistryValueKind.DWord);
            }

            var conflictsResult = await journal.CheckRollbackConflictsAsync("reg-test", TestContext.Current.CancellationToken);
            Assert.True(conflictsResult.TryGetSuccess(out var conflicts));
            Assert.Single(conflicts);
            Assert.Contains("ExistingDword", conflicts[0].TargetDisplay, StringComparison.Ordinal);

            var forcedRollback = await journal.RollbackAsync("reg-test", forceOnConflict: true, TestContext.Current.CancellationToken);
            Assert.True(forcedRollback.IsSuccess);

            using (var verifyKey = Registry.CurrentUser.OpenSubKey(testSubKey, writable: false))
            {
                Assert.NotNull(verifyKey);
                Assert.Equal(1, verifyKey.GetValue("ExistingDword"));
                var restoredMulti = Assert.IsType<string[]>(verifyKey.GetValue("ExistingMulti"));
                Assert.Equal(InitialMultiString, restoredMulti);
                Assert.Null(verifyKey.GetValue("AddedValue"));
            }
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(testSubKey, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public async Task ChangeJournalEnforcesHklmAllowlistAndDelegationAndBlocksPathTraversal()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider();
        var journalNoHklm = new FileChangeJournal(paths, AtomicFileWriter.Default, sandbox.TimeProvider);

        var traversalResult = await journalNoHklm.RecordSnapshotAsync(
            ChangeTrigger.Settings,
            "Invalid traversal",
            [
                new ChangeSnapshotEntry(
                    SnapshotTargetKind.JsonFile,
                    Path.Combine(paths.DataRoot, "a.json"),
                    null,
                    null,
                    null,
                    false,
                    null,
                    null),
            ],
            "../escape",
            TestContext.Current.CancellationToken);
        Assert.True(traversalResult.TryGetFailure(out var traversalFailure));
        Assert.Equal(WinRackErrorCode.ValidationFailed, traversalFailure.Code);

        var unauthorizedHklm = await journalNoHklm.RecordSnapshotAsync(
            ChangeTrigger.LauncherRegistry,
            "Forbidden HKLM",
            [
                new ChangeSnapshotEntry(
                    SnapshotTargetKind.RegistryValue,
                    null,
                    @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run",
                    "Malicious",
                    nameof(RegistryValueKind.String),
                    ExistedBefore: false,
                    PreviousContent: null,
                    PreviousHash: null),
            ],
            "bad-hklm",
            TestContext.Current.CancellationToken);
        Assert.True(unauthorizedHklm.TryGetFailure(out var unauthorizedFailure));
        Assert.Equal(WinRackErrorCode.ValidationFailed, unauthorizedFailure.Code);

        var longPathsEntry = new ChangeSnapshotEntry(
            SnapshotTargetKind.RegistryValue,
            null,
            @"HKLM\SYSTEM\CurrentControlSet\Control\FileSystem",
            "LongPathsEnabled",
            nameof(RegistryValueKind.DWord),
            ExistedBefore: true,
            PreviousContent: "0",
            PreviousHash: FileChangeJournal.ComputeRegistryValueHash(RegistryValueKind.DWord, "0"),
            PostChangeHash: FileChangeJournal.ComputeRegistryValueHash(RegistryValueKind.DWord, "1"));

        var allowlistedSnap = await journalNoHklm.RecordSnapshotAsync(
            ChangeTrigger.CheckupBaseline,
            "LongPaths snapshot",
            [longPathsEntry],
            "hklm-longpaths",
            TestContext.Current.CancellationToken);
        Assert.True(allowlistedSnap.IsSuccess);

        var needsGuiResult = await journalNoHklm.RollbackAsync("hklm-longpaths", forceOnConflict: true, TestContext.Current.CancellationToken);
        Assert.True(needsGuiResult.TryGetFailure(out var guiFailure));
        Assert.Equal(WinRackErrorCode.RequiresInteractiveGui, guiFailure.Code);

        var stubHandler = new StubHklmRollbackHandler();
        var journalWithHandler = new FileChangeJournal(
            paths,
            AtomicFileWriter.Default,
            sandbox.TimeProvider,
            stubHandler);

        var delegatedRollback = await journalWithHandler.RollbackAsync(
            "hklm-longpaths",
            forceOnConflict: true,
            TestContext.Current.CancellationToken);
        Assert.True(delegatedRollback.IsSuccess);
        Assert.Single(stubHandler.HandledEntries);
        Assert.Equal("LongPathsEnabled", stubHandler.HandledEntries[0].ValueName);
    }

    [Fact]
    public async Task SettingsStoreHandlesExistingUpdatesCorruptionSuffixInvalidSchemasAndLockBusy()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new AtomicFileWriter([TimeSpan.FromMilliseconds(-1)]));

        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider();
        var locks = new FileCrossProcessLockManager(paths, ProcessRole.Cli, sandbox.TimeProvider);
        var journal = new FileChangeJournal(paths, AtomicFileWriter.Default, sandbox.TimeProvider);
        var store = new WinRackSettingsStore(paths, locks, AtomicFileWriter.Default, journal, sandbox.TimeProvider);

        // Save initial then update existing settings file to exercise ExistedBefore=true snapshot capture.
        var initialSave = await store.SaveAsync(
            new WinRackSettings { Theme = WinRackTheme.Light, Language = WinRackLanguage.EnUs },
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(initialSave.IsSuccess);

        sandbox.TimeProvider.Advance(TimeSpan.FromSeconds(1));
        var updateSave = await store.SaveAsync(
            new WinRackSettings { Theme = WinRackTheme.Dark, Language = WinRackLanguage.EnUs, HasCompletedOnboarding = true },
            sourceSummary: "Switch theme to dark",
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(updateSave.IsSuccess);

        var snapshotsResult = await journal.ListSnapshotsAsync(TestContext.Current.CancellationToken);
        Assert.True(snapshotsResult.TryGetSuccess(out var snapshots));
        Assert.Equal(2, snapshots.Count);
        Assert.True(snapshots[0].Entries[0].ExistedBefore);

        // Existing settings preserved when SaveWindowPlacementAsync updates bounds.
        var placementResult = await store.SaveWindowPlacementAsync(
            new WindowPlacementRecord(10, 20, 1200, 760, true),
            TestContext.Current.CancellationToken);
        Assert.True(placementResult.TryGetSuccess(out var withPlacement));
        Assert.Equal(WinRackTheme.Dark, withPlacement.Theme);
        Assert.Equal(new WindowPlacementRecord(10, 20, 1200, 760, true), withPlacement.WindowPlacement);

        // Empty file, JSON array, and schemaVersion <= 0 trigger .corrupt-*.bak with colliding suffix under frozen time.
        await File.WriteAllTextAsync(paths.SettingsFilePath, string.Empty, TestContext.Current.CancellationToken);
        var emptyRecovery = await store.LoadAsync(TestContext.Current.CancellationToken);
        Assert.True(emptyRecovery.TryGetSuccess(out var emptyState));
        Assert.True(emptyState.RecoveredFromCorruption);

        await File.WriteAllTextAsync(paths.SettingsFilePath, "[]", TestContext.Current.CancellationToken);
        var arrayRecovery = store.LoadSync();
        Assert.True(arrayRecovery.TryGetSuccess(out var arrayState));
        Assert.True(arrayState.RecoveredFromCorruption);
        Assert.Contains("-1.bak", arrayState.CorruptBackupPath, StringComparison.OrdinalIgnoreCase);

        await File.WriteAllTextAsync(paths.SettingsFilePath, "{\"schemaVersion\":0}", TestContext.Current.CancellationToken);
        var placementAfterCorrupt = await store.SaveWindowPlacementAsync(
            new WindowPlacementRecord(1, 2, 960, 640, false),
            TestContext.Current.CancellationToken);
        Assert.True(placementAfterCorrupt.TryGetSuccess(out var recoveredPlacement));
        Assert.Equal(WinRackTheme.System, recoveredPlacement.Theme);
        Assert.NotNull(recoveredPlacement.WindowPlacement);

        // Validate schema bounds checks on SaveAsync.
        var zeroSchemaSave = await store.SaveAsync(
            new WinRackSettings { SchemaVersion = 0 },
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(zeroSchemaSave.TryGetFailure(out var zeroSchemaFailure));
        Assert.Equal(WinRackErrorCode.ValidationFailed, zeroSchemaFailure.Code);

        var futureSchemaSave = await store.SaveAsync(
            new WinRackSettings { SchemaVersion = 2 },
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(futureSchemaSave.TryGetFailure(out var futureSchemaFailure));
        Assert.Equal(WinRackErrorCode.UnsupportedSchemaVersion, futureSchemaFailure.Code);

        // Contend LockDomain.Settings in parallel across two isolated sandboxes using CLI 2s timeout.
        using var sandboxBusyA = new IsolatedWinRackSandbox();
        using var sandboxBusyB = new IsolatedWinRackSandbox();
        var busyPathsA = sandboxBusyA.CreatePathProvider();
        var busyPathsB = sandboxBusyB.CreatePathProvider();
        busyPathsA.EnsureDirectoriesExist();
        busyPathsB.EnsureDirectoriesExist();

        using var lockStreamA = new FileStream(busyPathsA.GetLockFilePath(LockDomain.Settings), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        using var lockStreamB = new FileStream(busyPathsB.GetLockFilePath(LockDomain.Settings), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);

        var storeA = new WinRackSettingsStore(busyPathsA, new FileCrossProcessLockManager(busyPathsA, ProcessRole.Cli, sandboxBusyA.TimeProvider));
        var storeB = new WinRackSettingsStore(busyPathsB, new FileCrossProcessLockManager(busyPathsB, ProcessRole.Cli, sandboxBusyB.TimeProvider));

        var taskA = storeA.SaveAsync(WinRackSettings.CreateDefault(), cancellationToken: TestContext.Current.CancellationToken).AsTask();
        var taskB = storeB.SaveWindowPlacementAsync(new WindowPlacementRecord(0, 0, 960, 640, false), TestContext.Current.CancellationToken).AsTask();
        var results = await Task.WhenAll(taskA, taskB);

        Assert.True(results[0].TryGetFailure(out var busySaveFailure));
        Assert.Equal(WinRackErrorCode.LockBusy, busySaveFailure.Code);
        Assert.True(results[1].TryGetFailure(out var busyPlacementFailure));
        Assert.Equal(WinRackErrorCode.LockBusy, busyPlacementFailure.Code);
    }

    [Fact]
    public async Task ChangeJournalHandlesExactIdsMissingCorruptAndUnsupportedSnapshotFiles()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider();
        var journal = new FileChangeJournal(paths, AtomicFileWriter.Default, sandbox.TimeProvider);

        var entry = new ChangeSnapshotEntry(
            SnapshotTargetKind.JsonFile,
            Path.Combine(paths.DataRoot, "target.json"),
            null,
            null,
            null,
            ExistedBefore: false,
            PreviousContent: null,
            PreviousHash: null);

        Assert.True((await journal.RecordSnapshotAsync(
            ChangeTrigger.Settings,
            "Compound id",
            [entry],
            "foo-bar",
            TestContext.Current.CancellationToken)).IsSuccess);

        // Exact snapshot ID check: querying "bar" must NOT match "*-foo-bar.json".
        var suffixCollisionResult = await journal.GetSnapshotAsync("bar", TestContext.Current.CancellationToken);
        Assert.True(suffixCollisionResult.TryGetFailure(out var suffixMissing));
        Assert.Equal(WinRackErrorCode.ValidationFailed, suffixMissing.Code);

        sandbox.TimeProvider.Advance(TimeSpan.FromSeconds(1));
        Assert.True((await journal.RecordSnapshotAsync(
            ChangeTrigger.Settings,
            "Exact suffix id",
            [entry],
            "bar",
            TestContext.Current.CancellationToken)).IsSuccess);

        var dupResult = await journal.RecordSnapshotAsync(
            ChangeTrigger.Settings,
            "Duplicate id",
            [entry],
            "bar",
            TestContext.Current.CancellationToken);
        Assert.True(dupResult.TryGetFailure(out var dupFailure));
        Assert.Equal(WinRackErrorCode.ValidationFailed, dupFailure.Code);

        Assert.True((await journal.FinalizePostChangeStateAsync("missing-id", TestContext.Current.CancellationToken)).TryGetFailure(out var missFinalize));
        Assert.Equal(WinRackErrorCode.ValidationFailed, missFinalize.Code);
        Assert.True((await journal.CheckRollbackConflictsAsync("missing-id", TestContext.Current.CancellationToken)).TryGetFailure(out var missCheck));
        Assert.Equal(WinRackErrorCode.ValidationFailed, missCheck.Code);
        Assert.True((await journal.RollbackAsync("missing-id", cancellationToken: TestContext.Current.CancellationToken)).TryGetFailure(out var missRollback));
        Assert.Equal(WinRackErrorCode.ValidationFailed, missRollback.Code);

        // Write edge-case snapshot files directly to snapshots/.
        var prefix = sandbox.TimeProvider.GetUtcNow().ToUniversalTime().ToString("yyyyMMdd'T'HHmmssfff'Z'", System.Globalization.CultureInfo.InvariantCulture);
        await File.WriteAllTextAsync(Path.Combine(paths.SnapshotsDirectory, $"{prefix}-empty.json"), string.Empty, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(paths.SnapshotsDirectory, $"{prefix}-badjson.json"), "{bad", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(paths.SnapshotsDirectory, $"{prefix}-v0.json"),
            "{\"schemaVersion\":0,\"snapshotId\":\"v0\",\"createdAtUtc\":\"2026-12-08T12:00:00Z\",\"trigger\":\"Settings\",\"sourceSummary\":\"x\",\"entries\":[]}",
            TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(paths.SnapshotsDirectory, $"{prefix}-v2.json"),
            "{\"schemaVersion\":2,\"snapshotId\":\"v2\",\"createdAtUtc\":\"2026-12-08T12:00:00Z\",\"trigger\":\"Settings\",\"sourceSummary\":\"x\",\"entries\":[]}",
            TestContext.Current.CancellationToken);

        Assert.True((await journal.GetSnapshotAsync("empty", TestContext.Current.CancellationToken)).TryGetFailure(out var emptyFail));
        Assert.Equal(WinRackErrorCode.ConfigCorrupted, emptyFail.Code);
        Assert.True((await journal.GetSnapshotAsync("badjson", TestContext.Current.CancellationToken)).TryGetFailure(out var badJsonFail));
        Assert.Equal(WinRackErrorCode.ConfigCorrupted, badJsonFail.Code);
        Assert.True((await journal.GetSnapshotAsync("v0", TestContext.Current.CancellationToken)).TryGetFailure(out var v0Fail));
        Assert.Equal(WinRackErrorCode.ConfigCorrupted, v0Fail.Code);
        Assert.True((await journal.GetSnapshotAsync("v2", TestContext.Current.CancellationToken)).TryGetFailure(out var v2Fail));
        Assert.Equal(WinRackErrorCode.UnsupportedSchemaVersion, v2Fail.Code);

        var listedResult = await journal.ListSnapshotsAsync(TestContext.Current.CancellationToken);
        Assert.True(listedResult.TryGetSuccess(out var listed));
        Assert.Equal(2, listed.Count);
        Assert.Equal(["bar", "foo-bar"], [listed[0].SnapshotId, listed[1].SnapshotId]);
    }

    [Fact]
    public async Task ChangeJournalValidatesArgumentsRegistryKindsAbsentDriftAndDeveloperModeHklm()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider();
        var failingHandler = new StubHklmRollbackHandler { FailureToReturn = WinRackErrorCode.ElevationDenied };
        var journal = new FileChangeJournal(paths, AtomicFileWriter.Default, sandbox.TimeProvider, failingHandler);

        var validFileEntry = new ChangeSnapshotEntry(
            SnapshotTargetKind.JsonFile,
            Path.Combine(paths.DataRoot, "valid.json"),
            null,
            null,
            null,
            ExistedBefore: false,
            PreviousContent: null,
            PreviousHash: null);

        Assert.True((await journal.RecordSnapshotAsync((ChangeTrigger)99, "bad", [validFileEntry], "v1", TestContext.Current.CancellationToken)).IsFailure);
        Assert.True((await journal.RecordSnapshotAsync(ChangeTrigger.Settings, "   ", [validFileEntry], "v2", TestContext.Current.CancellationToken)).IsFailure);
        Assert.True((await journal.RecordSnapshotAsync(ChangeTrigger.Settings, "empty", [], "v3", TestContext.Current.CancellationToken)).IsFailure);

        var badEntries = new[]
        {
            new ChangeSnapshotEntry(SnapshotTargetKind.JsonFile, "   ", null, null, null, false, null, null),
            new ChangeSnapshotEntry(SnapshotTargetKind.RegistryValue, null, @"HKCR\Software\Invalid", "Val", "String", true, "x", null),
            new ChangeSnapshotEntry(SnapshotTargetKind.RegistryValue, null, @"HKCU\Software\Test", "Val", "UnknownKind", true, "x", null),
            new ChangeSnapshotEntry(SnapshotTargetKind.RegistryValue, null, @"HKCU\Software\Test", "Val", nameof(RegistryValueKind.DWord), true, "not-int", null),
            new ChangeSnapshotEntry(SnapshotTargetKind.RegistryValue, null, @"HKCU\Software\Test", "Val", nameof(RegistryValueKind.QWord), true, "not-long", null),
            new ChangeSnapshotEntry(SnapshotTargetKind.RegistryValue, null, @"HKCU\Software\Test", "Val", nameof(RegistryValueKind.Binary), true, "%%%notbase64", null),
            new ChangeSnapshotEntry(SnapshotTargetKind.RegistryValue, null, @"HKCU\Software\Test", "Val", nameof(RegistryValueKind.MultiString), true, "{}", null),
        };

        for (var i = 0; i < badEntries.Length; i++)
        {
            var invalidRes = await journal.RecordSnapshotAsync(
                ChangeTrigger.Settings,
                "Invalid entry",
                [badEntries[i]],
                $"bad-entry-{i}",
                TestContext.Current.CancellationToken);
            Assert.True(invalidRes.TryGetFailure(out var badEntryFailure));
            Assert.Equal(WinRackErrorCode.ValidationFailed, badEntryFailure.Code);
        }

        // Absent post-change conflict test (PostChangeHash == "").
        var absentTarget = Path.Combine(paths.DataRoot, "should-stay-deleted.yaml");
        var absentRecord = await journal.RecordSnapshotAsync(
            ChangeTrigger.VfoxConfig,
            "Expect file absent after action",
            [
                new ChangeSnapshotEntry(
                    SnapshotTargetKind.YamlFile,
                    absentTarget,
                    null,
                    null,
                    null,
                    ExistedBefore: true,
                    PreviousContent: "old: true",
                    PreviousHash: FileChangeJournal.ComputeSha256Hex("old: true"),
                    PostChangeHash: string.Empty),
            ],
            "absent-drift",
            TestContext.Current.CancellationToken);
        Assert.True(absentRecord.IsSuccess);

        await File.WriteAllTextAsync(absentTarget, "recreated-externally: true", TestContext.Current.CancellationToken);
        var absentConflicts = await journal.CheckRollbackConflictsAsync("absent-drift", TestContext.Current.CancellationToken);
        Assert.True(absentConflicts.TryGetSuccess(out var driftList));
        Assert.Single(driftList);
        Assert.Equal(string.Empty, driftList[0].ExpectedHash);

        // Test String, ExpandString, QWord, Binary in isolated HKCU subkey.
        var testSubKey = $@"Software\ChonkyBird\WinRackTests\{Guid.NewGuid():N}";
        var fullRegPath = $@"HKCU\{testSubKey}";
        try
        {
            using (var key = Registry.CurrentUser.CreateSubKey(testSubKey, writable: true))
            {
                key.SetValue("StrVal", "alpha", RegistryValueKind.String);
                key.SetValue("ExpVal", "%TEMP%\\winrack", RegistryValueKind.ExpandString);
                key.SetValue("QwordVal", 42L, RegistryValueKind.QWord);
                key.SetValue("BinVal", InitialBinary, RegistryValueKind.Binary);
            }

            var binBase64 = Convert.ToBase64String(InitialBinary);
            var regEntries = new[]
            {
                new ChangeSnapshotEntry(SnapshotTargetKind.RegistryValue, null, fullRegPath, "StrVal", nameof(RegistryValueKind.String), true, "alpha", FileChangeJournal.ComputeRegistryValueHash(RegistryValueKind.String, "alpha")),
                new ChangeSnapshotEntry(SnapshotTargetKind.RegistryValue, null, fullRegPath, "ExpVal", nameof(RegistryValueKind.ExpandString), true, "%TEMP%\\winrack", FileChangeJournal.ComputeRegistryValueHash(RegistryValueKind.ExpandString, "%TEMP%\\winrack")),
                new ChangeSnapshotEntry(SnapshotTargetKind.RegistryValue, null, fullRegPath, "QwordVal", nameof(RegistryValueKind.QWord), true, "42", FileChangeJournal.ComputeRegistryValueHash(RegistryValueKind.QWord, "42")),
                new ChangeSnapshotEntry(SnapshotTargetKind.RegistryValue, null, fullRegPath, "BinVal", nameof(RegistryValueKind.Binary), true, binBase64, FileChangeJournal.ComputeRegistryValueHash(RegistryValueKind.Binary, binBase64)),
            };

            Assert.True((await journal.RecordSnapshotAsync(ChangeTrigger.LauncherRegistry, "More reg kinds", regEntries, "reg-kinds", TestContext.Current.CancellationToken)).IsSuccess);

            using (var key = Registry.CurrentUser.CreateSubKey(testSubKey, writable: true))
            {
                key.SetValue("StrVal", "beta", RegistryValueKind.String);
                key.SetValue("ExpVal", "changed", RegistryValueKind.ExpandString);
                key.SetValue("QwordVal", 999L, RegistryValueKind.QWord);
                key.SetValue("BinVal", ModifiedBinary, RegistryValueKind.Binary);
            }

            Assert.True((await journal.FinalizePostChangeStateAsync("reg-kinds", TestContext.Current.CancellationToken)).IsSuccess);
            Assert.True((await journal.RollbackAsync("reg-kinds", cancellationToken: TestContext.Current.CancellationToken)).IsSuccess);

            using (var verifyKey = Registry.CurrentUser.OpenSubKey(testSubKey, writable: false))
            {
                Assert.NotNull(verifyKey);
                Assert.Equal("alpha", verifyKey.GetValue("StrVal"));
                Assert.Equal("%TEMP%\\winrack", verifyKey.GetValue("ExpVal", null, RegistryValueOptions.DoNotExpandEnvironmentNames));
                Assert.Equal(42L, verifyKey.GetValue("QwordVal"));
                Assert.Equal(InitialBinary, Assert.IsType<byte[]>(verifyKey.GetValue("BinVal")));
            }
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(testSubKey, throwOnMissingSubKey: false);
        }

        // Verify DeveloperMode HKLM allowlist and propagated failure from handler.
        Assert.True(FileChangeJournal.IsAllowedHklmTarget(@"SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock", "AllowDevelopmentWithoutDevLicense"));
        Assert.True((await journal.RecordSnapshotAsync(
            ChangeTrigger.CheckupBaseline,
            "DevMode HKLM",
            [
                new ChangeSnapshotEntry(
                    SnapshotTargetKind.RegistryValue,
                    null,
                    @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock",
                    "AllowDevelopmentWithoutDevLicense",
                    nameof(RegistryValueKind.DWord),
                    ExistedBefore: true,
                    PreviousContent: "0",
                    PreviousHash: FileChangeJournal.ComputeRegistryValueHash(RegistryValueKind.DWord, "0")),
            ],
            "hklm-devmode",
            TestContext.Current.CancellationToken)).IsSuccess);

        var hklmFailResult = await journal.RollbackAsync("hklm-devmode", forceOnConflict: true, TestContext.Current.CancellationToken);
        Assert.True(hklmFailResult.TryGetFailure(out var hklmFailure));
        Assert.Equal(WinRackErrorCode.ElevationDenied, hklmFailure.Code);
    }

    [Fact]
    public async Task AtomicFileWriterSupportsLongFilenamesAndLeavesNoTempFiles()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var dir = Path.Combine(sandbox.RootDirectory, "long-names");
        Directory.CreateDirectory(dir);
        var target = Path.Combine(dir, new string('a', 205) + ".json");

        await AtomicFileWriter.Default.WriteAllTextAsync(target, "{\"long\":1}", TestContext.Current.CancellationToken);
        Assert.Equal("{\"long\":1}", await AtomicFileWriter.ReadAllTextSharedAsync(target, TestContext.Current.CancellationToken));
        Assert.Empty(Directory.EnumerateFiles(dir, "*.tmp", SearchOption.TopDirectoryOnly));
    }

    [Fact]
    public void AtomicFileWriterSyncSupportsLongFilenamesAndLeavesNoTempFiles()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var dir = Path.Combine(sandbox.RootDirectory, "long-names-sync");
        Directory.CreateDirectory(dir);
        var target = Path.Combine(dir, new string('b', 205) + ".json");

        AtomicFileWriter.Default.WriteAllTextSync(target, "{\"long\":2}");
        Assert.Equal("{\"long\":2}", AtomicFileWriter.ReadAllTextShared(target));
        Assert.Empty(Directory.EnumerateFiles(dir, "*.tmp", SearchOption.TopDirectoryOnly));
    }

    [Fact]
    public async Task ChangeJournalRejectsNullEntriesSnapshotAsCorrupted()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider();
        paths.EnsureDirectoriesExist();
        var journal = new FileChangeJournal(paths, AtomicFileWriter.Default, sandbox.TimeProvider);

        var prefix = sandbox.TimeProvider.GetUtcNow().ToUniversalTime().ToString("yyyyMMdd'T'HHmmssfff'Z'", System.Globalization.CultureInfo.InvariantCulture);
        await File.WriteAllTextAsync(
            Path.Combine(paths.SnapshotsDirectory, $"{prefix}-nullentries.json"),
            "{\"schemaVersion\":1,\"snapshotId\":\"nullentries\",\"createdAtUtc\":\"2026-12-08T12:00:00Z\",\"trigger\":\"Settings\",\"sourceSummary\":\"corrupt\",\"entries\":null}",
            TestContext.Current.CancellationToken);

        var result = await journal.GetSnapshotAsync("nullentries", TestContext.Current.CancellationToken);
        Assert.True(result.TryGetFailure(out var failure));
        Assert.Equal(WinRackErrorCode.ConfigCorrupted, failure.Code);
    }

    [Fact]
    public async Task ChangeJournalAllowsRetryableRollbackWhenOneEntryAlreadyReverted()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider();
        paths.EnsureDirectoriesExist();
        var journal = new FileChangeJournal(paths, AtomicFileWriter.Default, sandbox.TimeProvider);

        var fileA = Path.Combine(paths.DataRoot, "part-a.json");
        var fileB = Path.Combine(paths.DataRoot, "part-b.json");
        const string initialA = "{\"a\":1}";
        const string initialB = "{\"b\":1}";
        await File.WriteAllTextAsync(fileA, initialA, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(fileB, initialB, TestContext.Current.CancellationToken);

        var recordResult = await journal.RecordSnapshotAsync(
            ChangeTrigger.VfoxConfig,
            "Multi-file retryable update",
            [
                new ChangeSnapshotEntry(
                    SnapshotTargetKind.JsonFile,
                    fileA,
                    null,
                    null,
                    null,
                    ExistedBefore: true,
                    PreviousContent: initialA,
                    PreviousHash: FileChangeJournal.ComputeSha256Hex(initialA)),
                new ChangeSnapshotEntry(
                    SnapshotTargetKind.JsonFile,
                    fileB,
                    null,
                    null,
                    null,
                    ExistedBefore: true,
                    PreviousContent: initialB,
                    PreviousHash: FileChangeJournal.ComputeSha256Hex(initialB)),
            ],
            "retry-multi",
            TestContext.Current.CancellationToken);
        Assert.True(recordResult.IsSuccess);

        await File.WriteAllTextAsync(fileA, "{\"a\":2}", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(fileB, "{\"b\":2}", TestContext.Current.CancellationToken);
        Assert.True((await journal.FinalizePostChangeStateAsync("retry-multi", TestContext.Current.CancellationToken)).IsSuccess);

        // Simulate partial prior rollback: fileA is already back to PreviousContent while fileB still holds PostChangeHash.
        await File.WriteAllTextAsync(fileA, initialA, TestContext.Current.CancellationToken);

        var checkResult = await journal.CheckRollbackConflictsAsync("retry-multi", TestContext.Current.CancellationToken);
        Assert.True(checkResult.TryGetSuccess(out var checkConflicts));
        Assert.Single(checkConflicts);
        Assert.Equal(fileA, checkConflicts[0].TargetDisplay);

        var rollbackResult = await journal.RollbackAsync("retry-multi", forceOnConflict: false, TestContext.Current.CancellationToken);
        Assert.True(rollbackResult.IsSuccess);
        Assert.Equal(initialA, await File.ReadAllTextAsync(fileA, TestContext.Current.CancellationToken));
        Assert.Equal(initialB, await File.ReadAllTextAsync(fileB, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ChangeJournalAcquiresSettingsLockWhenRollingBackSettingsTarget()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider();
        paths.EnsureDirectoriesExist();

        var journalLocks = new FileCrossProcessLockManager(paths, ProcessRole.Cli, sandbox.TimeProvider, pollInterval: TimeSpan.FromMilliseconds(10));
        var holderLocks = new FileCrossProcessLockManager(paths, ProcessRole.Gui, sandbox.TimeProvider, pollInterval: TimeSpan.FromMilliseconds(10));
        var journal = new FileChangeJournal(paths, AtomicFileWriter.Default, sandbox.TimeProvider, lockManager: journalLocks);

        const string initialSettings = "{\"schemaVersion\":1,\"theme\":\"light\"}";
        await File.WriteAllTextAsync(paths.SettingsFilePath, initialSettings, TestContext.Current.CancellationToken);
        Assert.True((await journal.RecordSnapshotAsync(
            ChangeTrigger.Settings,
            "Mutate settings",
            [
                new ChangeSnapshotEntry(
                    SnapshotTargetKind.JsonFile,
                    paths.SettingsFilePath,
                    null,
                    null,
                    null,
                    ExistedBefore: true,
                    PreviousContent: initialSettings,
                    PreviousHash: FileChangeJournal.ComputeSha256Hex(initialSettings)),
            ],
            "settings-snap",
            TestContext.Current.CancellationToken)).IsSuccess);
        await File.WriteAllTextAsync(paths.SettingsFilePath, "{\"schemaVersion\":1,\"theme\":\"dark\"}", TestContext.Current.CancellationToken);
        Assert.True((await journal.FinalizePostChangeStateAsync("settings-snap", TestContext.Current.CancellationToken)).IsSuccess);

        sandbox.TimeProvider.Advance(TimeSpan.FromSeconds(1));
        var otherFile = Path.Combine(paths.DataRoot, "other.yaml");
        await File.WriteAllTextAsync(otherFile, "v: 1", TestContext.Current.CancellationToken);
        Assert.True((await journal.RecordSnapshotAsync(
            ChangeTrigger.VfoxConfig,
            "Mutate non-settings",
            [
                new ChangeSnapshotEntry(
                    SnapshotTargetKind.YamlFile,
                    otherFile,
                    null,
                    null,
                    null,
                    ExistedBefore: true,
                    PreviousContent: "v: 1",
                    PreviousHash: FileChangeJournal.ComputeSha256Hex("v: 1")),
            ],
            "other-snap",
            TestContext.Current.CancellationToken)).IsSuccess);
        await File.WriteAllTextAsync(otherFile, "v: 2", TestContext.Current.CancellationToken);
        Assert.True((await journal.FinalizePostChangeStateAsync("other-snap", TestContext.Current.CancellationToken)).IsSuccess);

        var settingsLocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSettings = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holderTask = Task.Run(
            async () =>
            {
                try
                {
                    var leaseResult = await holderLocks.AcquireAsync(
                        LockDomain.Settings,
                        "external-settings-hold",
                        cancellationToken: TestContext.Current.CancellationToken);
                    Assert.True(leaseResult.TryGetSuccess(out var lease));
                    await using (lease)
                    {
                        settingsLocked.TrySetResult();
                        await releaseSettings.Task.WaitAsync(TestContext.Current.CancellationToken);
                    }
                }
                catch (Exception ex)
                {
                    settingsLocked.TrySetException(ex);
                    throw;
                }
            },
            TestContext.Current.CancellationToken);

        try
        {
            await Task.WhenAny(settingsLocked.Task, holderTask).WaitAsync(TestContext.Current.CancellationToken);
            if (!settingsLocked.Task.IsCompletedSuccessfully)
            {
                await holderTask;
            }

            var conflictWhileLocked = await journal.CheckRollbackConflictsAsync("settings-snap", TestContext.Current.CancellationToken);
            Assert.True(conflictWhileLocked.TryGetFailure(out var conflictLockFailure));
            Assert.Equal(WinRackErrorCode.LockBusy, conflictLockFailure.Code);

            var rollbackWhileLocked = await journal.RollbackAsync("settings-snap", cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(rollbackWhileLocked.TryGetFailure(out var rollbackLockFailure));
            Assert.Equal(WinRackErrorCode.LockBusy, rollbackLockFailure.Code);

            // Non-settings rollback must not wait on LockDomain.Settings.
            var nonSettingsRollback = await journal.RollbackAsync("other-snap", cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(nonSettingsRollback.IsSuccess);
            Assert.Equal("v: 1", await File.ReadAllTextAsync(otherFile, TestContext.Current.CancellationToken));
        }
        finally
        {
            releaseSettings.TrySetResult();
            await holderTask;
        }

        Assert.True((await journal.CheckRollbackConflictsAsync("settings-snap", TestContext.Current.CancellationToken)).TryGetSuccess(out var unlockedConflicts));
        Assert.Empty(unlockedConflicts);
        Assert.True((await journal.RollbackAsync("settings-snap", cancellationToken: TestContext.Current.CancellationToken)).IsSuccess);
        Assert.Equal(initialSettings, await File.ReadAllTextAsync(paths.SettingsFilePath, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SettingsStoreBacksUpCorruptFileBeforeSaveAndRejectsOversizedPayloads()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider();
        paths.EnsureDirectoriesExist();
        var locks = new FileCrossProcessLockManager(paths, ProcessRole.Gui, sandbox.TimeProvider);
        var journal = new FileChangeJournal(paths, AtomicFileWriter.Default, sandbox.TimeProvider, lockManager: locks);
        var store = new WinRackSettingsStore(paths, locks, AtomicFileWriter.Default, journal, sandbox.TimeProvider);

        // SaveAsync keeps the live corrupt settings.json untouched when journal snapshot recording fails.
        const string corruptContent = "{not-valid-json";
        await File.WriteAllTextAsync(paths.SettingsFilePath, corruptContent, TestContext.Current.CancellationToken);
        var failedCorruptSave = await store.SaveAsync(
            new WinRackSettings { Theme = WinRackTheme.Dark, Language = WinRackLanguage.EnUs },
            sourceSummary: "   ",
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(failedCorruptSave.TryGetFailure(out var failedSummary));
        Assert.Equal(WinRackErrorCode.ValidationFailed, failedSummary.Code);
        Assert.Equal(corruptContent, await File.ReadAllTextAsync(paths.SettingsFilePath, TestContext.Current.CancellationToken));
        Assert.Empty(Directory.GetFiles(paths.DataRoot, "settings.corrupt-*.bak", SearchOption.TopDirectoryOnly));

        // SaveAsync backs up pre-existing corrupt settings instead of silently discarding them.
        var saveOverCorrupt = await store.SaveAsync(
            new WinRackSettings { Theme = WinRackTheme.Dark, Language = WinRackLanguage.EnUs },
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(saveOverCorrupt.IsSuccess);

        var backupsAfterSave = Directory.GetFiles(paths.DataRoot, "settings.corrupt-*.bak", SearchOption.TopDirectoryOnly);
        Assert.Single(backupsAfterSave);
        Assert.Equal(corruptContent, await File.ReadAllTextAsync(backupsAfterSave[0], TestContext.Current.CancellationToken));

        // Oversized serialized settings are rejected on SaveAsync without mutating settings.json.
        var baselineText = await File.ReadAllTextAsync(paths.SettingsFilePath, TestContext.Current.CancellationToken);
        var oversizedSave = await store.SaveAsync(
            new WinRackSettings { DismissedCheckupRuleIds = [new string('x', 2_200_000)] },
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(oversizedSave.TryGetFailure(out var saveOversizedFailure));
        Assert.Equal(WinRackErrorCode.ValidationFailed, saveOversizedFailure.Code);
        Assert.Equal(baselineText, await File.ReadAllTextAsync(paths.SettingsFilePath, TestContext.Current.CancellationToken));

        // Oversized settings.json on disk is rejected non-destructively on LoadSync and LoadAsync.
        var oversizedBytes = new byte[(2 * 1024 * 1024) + 128];
        Array.Fill(oversizedBytes, (byte)' ');
        await File.WriteAllBytesAsync(paths.SettingsFilePath, oversizedBytes, TestContext.Current.CancellationToken);

        var syncOversized = store.LoadSync();
        Assert.True(syncOversized.TryGetFailure(out var syncOversizedFailure));
        Assert.Equal(WinRackErrorCode.ValidationFailed, syncOversizedFailure.Code);

        var asyncOversized = await store.LoadAsync(TestContext.Current.CancellationToken);
        Assert.True(asyncOversized.TryGetFailure(out var asyncOversizedFailure));
        Assert.Equal(WinRackErrorCode.ValidationFailed, asyncOversizedFailure.Code);
        Assert.True(File.Exists(paths.SettingsFilePath));
        Assert.Single(Directory.GetFiles(paths.DataRoot, "settings.corrupt-*.bak", SearchOption.TopDirectoryOnly));
    }

    [Fact]
    public async Task ChangeJournalReservesPostChangeHashBudgetDuringRecordSnapshotAsync()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider();
        paths.EnsureDirectoriesExist();
        var journal = new FileChangeJournal(paths, AtomicFileWriter.Default, sandbox.TimeProvider);

        var targetPath = Path.Combine(paths.DataRoot, "sized.json");
        var probeResult = await journal.RecordSnapshotAsync(
            ChangeTrigger.Settings,
            "Sizing probe snapshot",
            [
                new ChangeSnapshotEntry(
                    SnapshotTargetKind.JsonFile,
                    targetPath,
                    null,
                    null,
                    null,
                    ExistedBefore: true,
                    PreviousContent: "x",
                    PreviousHash: FileChangeJournal.ComputeSha256Hex("x")),
            ],
            "size-probe01",
            TestContext.Current.CancellationToken);
        Assert.True(probeResult.IsSuccess);

        var probeFile = Assert.Single(Directory.GetFiles(paths.SnapshotsDirectory, "*-size-probe01.json", SearchOption.TopDirectoryOnly));
        var baseByteCount = new FileInfo(probeFile).Length;

        // Adding paddingLength - 1 chars to PreviousContent keeps raw JSON below 8 MiB for both null and "",
        // while reserving the 64-char PostChangeHash placeholder pushes both serialized snapshots above 8 MiB.
        var paddingLength = (8 * 1024 * 1024) - (int)baseByteCount - 20;
        var nearLimitContent = new string('x', paddingLength);
        Assert.True(baseByteCount + nearLimitContent.Length - 1 <= 8 * 1024 * 1024);
        sandbox.TimeProvider.Advance(TimeSpan.FromSeconds(1));

        var rejected = await journal.RecordSnapshotAsync(
            ChangeTrigger.Settings,
            "Sizing probe snapshot",
            [
                new ChangeSnapshotEntry(
                    SnapshotTargetKind.JsonFile,
                    targetPath,
                    null,
                    null,
                    null,
                    ExistedBefore: true,
                    PreviousContent: nearLimitContent,
                    PreviousHash: FileChangeJournal.ComputeSha256Hex(nearLimitContent)),
            ],
            "size-reject1",
            TestContext.Current.CancellationToken);
        Assert.True(rejected.TryGetFailure(out var sizeFailure));
        Assert.Equal(WinRackErrorCode.ValidationFailed, sizeFailure.Code);
        Assert.Empty(Directory.GetFiles(paths.SnapshotsDirectory, "*-size-reject1.json", SearchOption.TopDirectoryOnly));

        var rejectedEmptyPostHash = await journal.RecordSnapshotAsync(
            ChangeTrigger.Settings,
            "Sizing probe snapshot",
            [
                new ChangeSnapshotEntry(
                    SnapshotTargetKind.JsonFile,
                    targetPath,
                    null,
                    null,
                    null,
                    ExistedBefore: true,
                    PreviousContent: nearLimitContent,
                    PreviousHash: FileChangeJournal.ComputeSha256Hex(nearLimitContent),
                    PostChangeHash: string.Empty),
            ],
            "size-reject2",
            TestContext.Current.CancellationToken);
        Assert.True(rejectedEmptyPostHash.TryGetFailure(out var emptySizeFailure));
        Assert.Equal(WinRackErrorCode.ValidationFailed, emptySizeFailure.Code);
        Assert.Empty(Directory.GetFiles(paths.SnapshotsDirectory, "*-size-reject2.json", SearchOption.TopDirectoryOnly));
    }

    [Fact]
    public async Task ChangeJournalForcedRollbackBlocksDowngradingFutureSettingsSchema()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider();
        paths.EnsureDirectoriesExist();
        var locks = new FileCrossProcessLockManager(paths, ProcessRole.Gui, sandbox.TimeProvider);
        var journal = new FileChangeJournal(paths, AtomicFileWriter.Default, sandbox.TimeProvider, lockManager: locks);

        const string schemaV1 = "{\"schemaVersion\":1,\"theme\":\"light\"}";
        await File.WriteAllTextAsync(paths.SettingsFilePath, schemaV1, TestContext.Current.CancellationToken);
        Assert.True((await journal.RecordSnapshotAsync(
            ChangeTrigger.Settings,
            "Settings v1 snapshot",
            [
                new ChangeSnapshotEntry(
                    SnapshotTargetKind.JsonFile,
                    paths.SettingsFilePath,
                    null,
                    null,
                    null,
                    ExistedBefore: true,
                    PreviousContent: schemaV1,
                    PreviousHash: FileChangeJournal.ComputeSha256Hex(schemaV1)),
            ],
            "v1-settings",
            TestContext.Current.CancellationToken)).IsSuccess);

        const string schemaV2 = "{\"schemaVersion\":2,\"theme\":\"dark\"}";
        await File.WriteAllTextAsync(paths.SettingsFilePath, schemaV2, TestContext.Current.CancellationToken);

        var forcedRollback = await journal.RollbackAsync("v1-settings", forceOnConflict: true, TestContext.Current.CancellationToken);
        Assert.True(forcedRollback.TryGetFailure(out var failure));
        Assert.Equal(WinRackErrorCode.UnsupportedSchemaVersion, failure.Code);
        Assert.Equal(schemaV2, await File.ReadAllTextAsync(paths.SettingsFilePath, TestContext.Current.CancellationToken));

        var oversizedSettingsLength = (2 * 1024 * 1024) + 128;
        await File.WriteAllTextAsync(paths.SettingsFilePath, new string(' ', oversizedSettingsLength), TestContext.Current.CancellationToken);
        var forcedOversizedRollback = await journal.RollbackAsync("v1-settings", forceOnConflict: true, TestContext.Current.CancellationToken);
        Assert.True(forcedOversizedRollback.TryGetFailure(out var oversizedFailure));
        Assert.Equal(WinRackErrorCode.ValidationFailed, oversizedFailure.Code);
        Assert.Equal(oversizedSettingsLength, new FileInfo(paths.SettingsFilePath).Length);
    }

    [Fact]
    public async Task ChangeJournalRetryableRollbackSkipsAlreadyRestoredReadLockedTarget()
    {
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider();
        paths.EnsureDirectoriesExist();
        var journal = new FileChangeJournal(paths, new AtomicFileWriter([TimeSpan.FromMilliseconds(5)]), sandbox.TimeProvider);

        var fileA = Path.Combine(paths.DataRoot, "locked-skip-a.json");
        var fileB = Path.Combine(paths.DataRoot, "locked-skip-b.json");
        const string initialA = "{\"a\":\"before\"}";
        const string initialB = "{\"b\":\"before\"}";
        await File.WriteAllTextAsync(fileA, initialA, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(fileB, initialB, TestContext.Current.CancellationToken);

        Assert.True((await journal.RecordSnapshotAsync(
            ChangeTrigger.VfoxConfig,
            "Skip already restored read-locked target",
            [
                new ChangeSnapshotEntry(
                    SnapshotTargetKind.JsonFile,
                    fileA,
                    null,
                    null,
                    null,
                    ExistedBefore: true,
                    PreviousContent: initialA,
                    PreviousHash: FileChangeJournal.ComputeSha256Hex(initialA)),
                new ChangeSnapshotEntry(
                    SnapshotTargetKind.JsonFile,
                    fileB,
                    null,
                    null,
                    null,
                    ExistedBefore: true,
                    PreviousContent: initialB,
                    PreviousHash: FileChangeJournal.ComputeSha256Hex(initialB)),
            ],
            "skip-locked-b",
            TestContext.Current.CancellationToken)).IsSuccess);

        await File.WriteAllTextAsync(fileA, "{\"a\":\"after\"}", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(fileB, "{\"b\":\"after\"}", TestContext.Current.CancellationToken);
        Assert.True((await journal.FinalizePostChangeStateAsync("skip-locked-b", TestContext.Current.CancellationToken)).IsSuccess);

        // Simulate partial retry: fileB is already back at initialB and held by a shared reader that blocks overwrite.
        await File.WriteAllTextAsync(fileB, initialB, TestContext.Current.CancellationToken);
        await using var readOnlyLockOnB = new FileStream(fileB, FileMode.Open, FileAccess.Read, FileShare.Read);

        var retryRollback = await journal.RollbackAsync("skip-locked-b", forceOnConflict: false, TestContext.Current.CancellationToken);
        Assert.True(retryRollback.IsSuccess);
        Assert.Equal(initialA, await File.ReadAllTextAsync(fileA, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SettingsStoreUpdatePreferencesPreservesDismissalsAndWindowPlacement()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider(allowCustomHome: true);
        paths.EnsureDirectoriesExist();

        var lockManager = new FileCrossProcessLockManager(paths, ProcessRole.Gui, sandbox.TimeProvider);
        var journal = new FileChangeJournal(paths, AtomicFileWriter.Default, sandbox.TimeProvider, lockManager: lockManager);
        var store = new WinRackSettingsStore(paths, lockManager, AtomicFileWriter.Default, journal, sandbox.TimeProvider);

        var placement = new WindowPlacementRecord(120, 80, 1280, 820, false);
        Assert.True((await store.SaveWindowPlacementAsync(placement, ct)).IsSuccess);
        Assert.True((await store.SetCheckupRuleDismissedAsync("baseline.aria2", true, ct)).IsSuccess);

        var customScoop = Path.Combine(sandbox.RootDirectory, "custom-scoop");
        Directory.CreateDirectory(Path.Combine(customScoop, "apps", "scoop", "current"));
        var updateResult = await store.UpdatePreferencesAsync(
            WinRackTheme.Dark,
            WinRackLanguage.ZhCn,
            $"  {customScoop}  ",
            "Update desktop prefs",
            ct);

        Assert.True(updateResult.TryGetSuccess(out var saved));
        Assert.Equal(WinRackTheme.Dark, saved.Theme);
        Assert.Equal(WinRackLanguage.ZhCn, saved.Language);
        Assert.Equal(customScoop, saved.CustomScoopRoot);
        Assert.Equal(["baseline.aria2"], saved.DismissedCheckupRuleIds);
        Assert.Equal(placement, saved.WindowPlacement);

        var snapshotsResult = await journal.ListSnapshotsAsync(ct);
        Assert.True(snapshotsResult.TryGetSuccess(out var snapshots));
        Assert.Contains(snapshots, static s => s.SourceSummary == "Update desktop prefs");

        // Recovering corrupt settings.json during UpdatePreferencesAsync backs it up and clears corrupt bytes from snapshot.
        await File.WriteAllBytesAsync(paths.SettingsFilePath, [0x00, 0x01, 0x7B, 0xFF], ct);
        sandbox.TimeProvider.Advance(TimeSpan.FromSeconds(1));
        var recoverUpdate = await store.UpdatePreferencesAsync(
            WinRackTheme.Light,
            WinRackLanguage.EnUs,
            null,
            "Recover corrupt during prefs save",
            ct);
        Assert.True(recoverUpdate.TryGetSuccess(out var recoveredSaved));
        Assert.Equal(WinRackTheme.Light, recoveredSaved.Theme);
        Assert.NotEmpty(Directory.GetFiles(paths.DataRoot, "settings.corrupt-*.bak"));

        var postRecoverSnapshotsResult = await journal.ListSnapshotsAsync(ct);
        Assert.True(postRecoverSnapshotsResult.TryGetSuccess(out var postRecoverSnapshots));
        var recoverSnapshot = postRecoverSnapshots.Single(static s => s.SourceSummary == "Recover corrupt during prefs save");
        var recoverEntry = Assert.Single(recoverSnapshot.Entries);
        Assert.False(recoverEntry.ExistedBefore);
        Assert.Null(recoverEntry.PreviousContent);

        // UpdateCustomVfoxHomeAsync updates only CustomVfoxHome while preserving placement, theme, and CustomScoopRoot.
        var placementAfter = new WindowPlacementRecord(120, 140, 1280, 840, false);
        Assert.True((await store.SaveWindowPlacementAsync(placementAfter, ct)).IsSuccess);
        var customVfoxDir = Path.Combine(sandbox.RootDirectory, "custom-vfox");
        Directory.CreateDirectory(customVfoxDir);

        var setVfoxRes = await store.UpdateCustomVfoxHomeAsync($"  {customVfoxDir}  ", "Set custom vfox home", ct);
        Assert.True(setVfoxRes.TryGetSuccess(out var withVfox));
        Assert.Equal(customVfoxDir, withVfox.CustomVfoxHome);
        Assert.Equal(WinRackTheme.Light, withVfox.Theme);
        Assert.Equal(placementAfter, withVfox.WindowPlacement);

        var clearVfoxRes = await store.UpdateCustomVfoxHomeAsync("   ", "Clear custom vfox home", ct);
        Assert.True(clearVfoxRes.TryGetSuccess(out var clearedVfox));
        Assert.Null(clearedVfox.CustomVfoxHome);
        Assert.Equal(placementAfter, clearedVfox.WindowPlacement);
    }

    [Fact]
    public async Task SaveWindowPlacementAsyncSkipsWriteWhenPersistedPlacementIsUnchangedAndRewritesAfterChange()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider(allowCustomHome: true);
        paths.EnsureDirectoriesExist();

        var lockManager = new FileCrossProcessLockManager(paths, ProcessRole.Gui, sandbox.TimeProvider);
        var store = new WinRackSettingsStore(paths, lockManager, AtomicFileWriter.Default, timeProvider: sandbox.TimeProvider);

        var placementA = new WindowPlacementRecord(40, 60, 1200, 760, false);
        Assert.True((await store.SaveWindowPlacementAsync(placementA, ct)).IsSuccess);
        Assert.True(File.Exists(paths.SettingsFilePath));

        var bytesAfterFirstWrite = await File.ReadAllBytesAsync(paths.SettingsFilePath, ct);
        Assert.True((await store.SaveWindowPlacementAsync(placementA, ct)).IsSuccess);
        var bytesAfterNoOpWrite = await File.ReadAllBytesAsync(paths.SettingsFilePath, ct);
        Assert.Equal(bytesAfterFirstWrite, bytesAfterNoOpWrite);

        var placementB = new WindowPlacementRecord(120, 100, 1440, 900, true);
        Assert.True((await store.SaveWindowPlacementAsync(placementB, ct)).IsSuccess);

        var loadedAfterChange = await store.LoadAsync(ct);
        Assert.True(loadedAfterChange.TryGetSuccess(out var updated));
        Assert.Equal(placementB, updated.Settings.WindowPlacement);

        // Rewriting placementA after external change (e.g. rollback back to placementA) updates again cleanly.
        await File.WriteAllBytesAsync(paths.SettingsFilePath, bytesAfterFirstWrite, ct);
        Assert.True((await store.SaveWindowPlacementAsync(placementB, ct)).IsSuccess);
        var loadedAfterRevert = await store.LoadAsync(ct);
        Assert.True(loadedAfterRevert.TryGetSuccess(out var reverted));
        Assert.Equal(placementB, reverted.Settings.WindowPlacement);
    }

    [Fact]
    public async Task SetClassicContextMenuEnabledAsyncPersistsAndRecordsJournalSnapshot()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider(allowCustomHome: true);
        paths.EnsureDirectoriesExist();

        var lockManager = new FileCrossProcessLockManager(paths, ProcessRole.Gui, sandbox.TimeProvider);
        var journal = new FileChangeJournal(paths, AtomicFileWriter.Default, sandbox.TimeProvider, lockManager: lockManager);
        var store = new WinRackSettingsStore(paths, lockManager, AtomicFileWriter.Default, journal, sandbox.TimeProvider);

        var enableResult = await store.SetClassicContextMenuEnabledAsync(true, ct);
        Assert.True(enableResult.TryGetSuccess(out var enabledSettings));
        Assert.True(enabledSettings.EnableClassicContextMenu);

        var disableResult = await store.SetClassicContextMenuEnabledAsync(false, ct);
        Assert.True(disableResult.TryGetSuccess(out var disabledSettings));
        Assert.False(disabledSettings.EnableClassicContextMenu);

        var loaded = await store.LoadAsync(ct);
        Assert.True(loaded.TryGetSuccess(out var loadedState));
        Assert.False(loadedState.Settings.EnableClassicContextMenu);

        var snapshotsResult = await journal.ListSnapshotsAsync(ct);
        Assert.True(snapshotsResult.TryGetSuccess(out var snapshots));
        Assert.Contains(snapshots, static s => s.SourceSummary == "Enable classic Explorer context menu preference");
        Assert.Contains(snapshots, static s => s.SourceSummary == "Disable classic Explorer context menu preference");
    }

    [Fact]
    public void Win32DataProtectionInteropRoundTripsUtf8AndRejectsInvalidCiphertext()
    {
        var secret = "http://user_中文:P@ssw0rd!#2026@127.0.0.1:7890";
        var cipher = Win32DataProtectionInterop.ProtectUtf8ToBase64(secret);
        Assert.False(string.IsNullOrWhiteSpace(cipher));
        Assert.DoesNotContain("P@ssw0rd", cipher, StringComparison.Ordinal);

        Assert.True(Win32DataProtectionInterop.TryUnprotectBase64ToUtf8(cipher, out var decrypted));
        Assert.Equal(secret, decrypted);

        // Empty string round-trip.
        var emptyCipher = Win32DataProtectionInterop.ProtectUtf8ToBase64(string.Empty);
        Assert.True(Win32DataProtectionInterop.TryUnprotectBase64ToUtf8(emptyCipher, out var emptyDecrypted));
        Assert.Equal(string.Empty, emptyDecrypted);

        // Custom entropy mismatch fails cleanly without throwing.
        Assert.False(Win32DataProtectionInterop.TryUnprotectBase64ToUtf8(cipher, out var wrongEntropy, "wrong-entropy"u8));
        Assert.Null(wrongEntropy);

        // Blank, malformed, tampered, or oversized inputs fail cleanly.
        Assert.False(Win32DataProtectionInterop.TryUnprotectBase64ToUtf8(null, out _));
        Assert.False(Win32DataProtectionInterop.TryUnprotectBase64ToUtf8("   ", out _));
        Assert.False(Win32DataProtectionInterop.TryUnprotectBase64ToUtf8("not-valid-base64!!!", out _));
        Assert.False(Win32DataProtectionInterop.TryUnprotectBase64ToUtf8("AQIDBA==", out _));
        Assert.False(Win32DataProtectionInterop.TryUnprotectBase64ToUtf8(new string('A', 70_000), out _));

        // Redactor masks protectedUrlBase64 values in JSON and key=value text.
        var redactedJson = SensitiveDataRedactor.Redact($$"""{"protectedUrlBase64":"{{cipher}}"}""");
        Assert.DoesNotContain(cipher, redactedJson, StringComparison.Ordinal);
        Assert.Contains("\"protectedUrlBase64\":\"***\"", redactedJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ChangeJournalTextFileSupportsExistingRollbackConflictCheckNewFileDeletionAndSchema1BackCompat()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider(allowCustomHome: true);
        paths.EnsureDirectoriesExist();

        var lockManager = new FileCrossProcessLockManager(paths, ProcessRole.Gui, sandbox.TimeProvider);
        var journal = new FileChangeJournal(paths, AtomicFileWriter.Default, sandbox.TimeProvider, lockManager: lockManager);
        var store = new WinRackSettingsStore(paths, lockManager, AtomicFileWriter.Default, journal, sandbox.TimeProvider);

        // Legacy schemaVersion=1 settings.json without unifiedProxy loads cleanly with UnifiedProxy == null.
        await File.WriteAllTextAsync(paths.SettingsFilePath, """{"schemaVersion":1,"theme":"dark"}""", ct);
        var legacyLoad = await store.LoadAsync(ct);
        Assert.True(legacyLoad.TryGetSuccess(out var legacy));
        Assert.Equal(WinRackTheme.Dark, legacy.Settings.Theme);
        Assert.Null(legacy.Settings.UnifiedProxy);

        // Existing TextFile (.ps1): backup -> modify -> external drift conflict -> force rollback restores exact content.
        var profilePath = Path.Combine(sandbox.RootDirectory, "Microsoft.PowerShell_profile.ps1");
        const string originalProfile = "# user profile\nWrite-Host 'hello'\n";
        const string managedProfile = "# user profile\nWrite-Host 'hello'\n# >>> WinRack managed block >>>\nInvoke-Expression \"$(vfox activate pwsh)\"\n# <<< WinRack managed block <<<\n";
        await File.WriteAllTextAsync(profilePath, originalProfile, ct);

        var profileSnapRes = await journal.RecordSnapshotAsync(
            ChangeTrigger.PowerShellProfile,
            "Write PowerShell managed profile block",
            [
                new ChangeSnapshotEntry(
                    SnapshotTargetKind.TextFile,
                    profilePath,
                    RegistryKey: null,
                    ValueName: null,
                    ValueKind: null,
                    ExistedBefore: true,
                    PreviousContent: originalProfile,
                    PreviousHash: FileChangeJournal.ComputeSha256Hex(originalProfile),
                    PostChangeHash: FileChangeJournal.ComputeSha256Hex(managedProfile)),
            ],
            cancellationToken: ct);
        Assert.True(profileSnapRes.TryGetSuccess(out var profileSnap));

        // Simulate external drift on disk -> conflict preview detects drift.
        await File.WriteAllTextAsync(profilePath, managedProfile + "# manual edit\n", ct);
        var conflictsRes = await journal.CheckRollbackConflictsAsync(profileSnap.SnapshotId, ct);
        Assert.True(conflictsRes.TryGetSuccess(out var conflicts));
        var conflict = Assert.Single(conflicts);
        Assert.Equal(SnapshotTargetKind.TextFile, conflict.TargetKind);
        Assert.Equal(profilePath, conflict.TargetDisplay);

        var rollbackExisting = await journal.RollbackAsync(profileSnap.SnapshotId, forceOnConflict: true, ct);
        Assert.True(rollbackExisting.IsSuccess);
        Assert.Equal(originalProfile, await File.ReadAllTextAsync(profilePath, ct));

        // New TextFile (.toml with ExistedBefore=false): create -> rollback cleanly deletes the file.
        var starshipPath = Path.Combine(sandbox.RootDirectory, "starship.toml");
        const string presetContent = "add_newline = false\n";
        var starshipSnapRes = await journal.RecordSnapshotAsync(
            ChangeTrigger.TerminalConfig,
            "Apply Starship preset",
            [
                new ChangeSnapshotEntry(
                    SnapshotTargetKind.TextFile,
                    starshipPath,
                    RegistryKey: null,
                    ValueName: null,
                    ValueKind: null,
                    ExistedBefore: false,
                    PreviousContent: null,
                    PreviousHash: null,
                    PostChangeHash: FileChangeJournal.ComputeSha256Hex(presetContent)),
            ],
            cancellationToken: ct);
        Assert.True(starshipSnapRes.TryGetSuccess(out var starshipSnap));
        await File.WriteAllTextAsync(starshipPath, presetContent, ct);
        Assert.True(File.Exists(starshipPath));

        var rollbackNew = await journal.RollbackAsync(starshipSnap.SnapshotId, forceOnConflict: false, ct);
        Assert.True(rollbackNew.IsSuccess);
        Assert.False(File.Exists(starshipPath));

        // UnifiedProxySync snapshot covering settings.json + vfox config.yaml rolls back cleanly under Settings + Vfox locks.
        var vfoxConfigPath = Path.Combine(sandbox.RootDirectory, "config.yaml");
        const string oldYaml = "proxy:\n  enable: false\n";
        const string newYaml = "proxy:\n  enable: true\n";
        await File.WriteAllTextAsync(vfoxConfigPath, newYaml, ct);
        var proxySyncSnapRes = await journal.RecordSnapshotAsync(
            ChangeTrigger.UnifiedProxySync,
            "Unified proxy sync snapshot",
            [
                new ChangeSnapshotEntry(
                    SnapshotTargetKind.YamlFile,
                    vfoxConfigPath,
                    RegistryKey: null,
                    ValueName: null,
                    ValueKind: null,
                    ExistedBefore: true,
                    PreviousContent: oldYaml,
                    PreviousHash: FileChangeJournal.ComputeSha256Hex(oldYaml),
                    PostChangeHash: FileChangeJournal.ComputeSha256Hex(newYaml)),
            ],
            cancellationToken: ct);
        Assert.True(proxySyncSnapRes.TryGetSuccess(out var proxySyncSnap));
        var rollbackProxySync = await journal.RollbackAsync(proxySyncSnap.SnapshotId, forceOnConflict: false, ct);
        Assert.True(rollbackProxySync.IsSuccess);
        Assert.Equal(oldYaml, await File.ReadAllTextAsync(vfoxConfigPath, ct));
    }

    public sealed class StubHklmRollbackHandler : IHklmRegistryRollbackHandler
    {
        public WinRackErrorCode? FailureToReturn { get; set; }

        public List<ChangeSnapshotEntry> HandledEntries { get; } = [];

        public ValueTask<WinRackResult> ApplyHklmRollbackAsync(
            ChangeSnapshotEntry entry,
            CancellationToken cancellationToken = default)
        {
            HandledEntries.Add(entry);
            return FailureToReturn is { } code
                ? ValueTask.FromResult(WinRackResult.Fail(code, "Simulated HKLM failure"))
                : ValueTask.FromResult(WinRackResult.Ok());
        }
    }
}
