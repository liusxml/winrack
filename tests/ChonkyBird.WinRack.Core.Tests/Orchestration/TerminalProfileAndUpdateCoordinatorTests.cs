using System.Diagnostics;
using System.Text;
using ChonkyBird.WinRack.Core.DependencyInjection;
using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Interop;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Orchestration.Terminal;
using ChonkyBird.WinRack.Core.Orchestration.Updates;
using ChonkyBird.WinRack.Core.Scoop.Execution;
using ChonkyBird.WinRack.Core.Scoop.Paths;
using ChonkyBird.WinRack.Core.Scoop.Scanner;
using ChonkyBird.WinRack.Core.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;
using Xunit;

namespace ChonkyBird.WinRack.Core.Tests.Orchestration;

public sealed class TerminalProfileAndUpdateCoordinatorTests
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    [Fact]
    public void CompositeProfileSnippetGeneratorEnforcesStrictOrderDeduplicatesAndRemovesCleanly()
    {
        var all = new ProfileSnippetSelection(
            IncludePsReadLine: true,
            IncludeStarship: true,
            IncludeVfox: true,
            IncludeZoxide: true);

        var block = CompositeProfileSnippetGenerator.GenerateManagedBlock(all);
        Assert.StartsWith(CompositeProfileSnippetGenerator.ManagedBlockStartMarker, block, StringComparison.Ordinal);
        Assert.EndsWith(CompositeProfileSnippetGenerator.ManagedBlockEndMarker, block, StringComparison.Ordinal);

        var idxPsReadLine = block.IndexOf("Set-PSReadLineOption", StringComparison.Ordinal);
        var idxStarship = block.IndexOf("starship init powershell", StringComparison.Ordinal);
        var idxVfox = block.IndexOf("vfox activate pwsh", StringComparison.Ordinal);
        var idxZoxide = block.IndexOf("zoxide init powershell", StringComparison.Ordinal);
        Assert.True(idxPsReadLine > 0 && idxPsReadLine < idxStarship && idxStarship < idxVfox && idxVfox < idxZoxide);

        // External detection ignores comments and lines inside WinRack fence, while catching manual lines outside.
        var existingWithManual =
            "# starship init powershell (commented out)\n" +
            "Set-Alias ll Get-ChildItem\n" +
            "Invoke-Expression \"$(vfox activate pwsh)\"\n\n" +
            block + "\n";

        var external = CompositeProfileSnippetGenerator.DetectExternalComponents(existingWithManual);
        var detected = Assert.Single(external);
        Assert.Equal(CompositeProfileSnippetGenerator.ComponentVfox, detected);
        Assert.True(CompositeProfileSnippetGenerator.ContainsManagedBlock(existingWithManual));

        // Idempotent upsert replaces existing block in-place while preserving surrounding lines.
        var smallerBlock = CompositeProfileSnippetGenerator.GenerateManagedBlock(
            new ProfileSnippetSelection(IncludePsReadLine: false, IncludeStarship: true, IncludeVfox: false, IncludeZoxide: true));
        var updated = CompositeProfileSnippetGenerator.UpsertManagedBlock(existingWithManual, smallerBlock, out var wasUpdated);
        Assert.True(wasUpdated);
        Assert.Contains("Set-Alias ll Get-ChildItem", updated, StringComparison.Ordinal);
        Assert.Contains("starship init powershell", updated, StringComparison.Ordinal);
        Assert.DoesNotContain("Set-PSReadLineOption", updated, StringComparison.Ordinal);

        // Removal strips only WinRack fence and keeps surrounding user script untouched.
        Assert.True(CompositeProfileSnippetGenerator.TryRemoveManagedBlock(updated, out var afterRemove));
        Assert.False(CompositeProfileSnippetGenerator.ContainsManagedBlock(afterRemove));
        Assert.Contains("Set-Alias ll Get-ChildItem", afterRemove, StringComparison.Ordinal);
        Assert.Contains("vfox activate pwsh", afterRemove, StringComparison.Ordinal);
        Assert.False(CompositeProfileSnippetGenerator.TryRemoveManagedBlock(afterRemove, out _));
    }

    [Fact]
    public async Task ManagedProfileWriterWritesDeduplicatesHandlesGpoRemovesAndRollsBack()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider(allowCustomHome: true);
        paths.EnsureDirectoriesExist();

        var lockManager = new FileCrossProcessLockManager(paths, ProcessRole.Gui, sandbox.TimeProvider);
        var journal = new FileChangeJournal(paths, AtomicFileWriter.Default, sandbox.TimeProvider, lockManager: lockManager);
        var audit = new JsonlAuditLogWriter(paths, ProcessRole.Gui, sandbox.TimeProvider);
        var profilePath = Path.Combine(sandbox.RootDirectory, "Documents", "PowerShell", "Microsoft.PowerShell_profile.ps1");

        var policyOutput = "MachinePolicy=Undefined\nUserPolicy=Undefined\nProcess=Undefined\nCurrentUser=Restricted\nLocalMachine=Undefined\n";
        var setPolicyCalls = 0;

        var runner = new DelegateProcessRunner(req =>
        {
            var cmd = req.Arguments.Count > 0 ? req.Arguments[^1] : string.Empty;
            if (cmd.Contains("Get-ExecutionPolicy", StringComparison.Ordinal))
            {
                return new ProcessExecutionResult(0, policyOutput, string.Empty, TimeSpan.FromMilliseconds(5));
            }

            if (cmd.Contains("Set-ExecutionPolicy", StringComparison.Ordinal))
            {
                setPolicyCalls++;
                policyOutput = "MachinePolicy=Undefined\nUserPolicy=Undefined\nProcess=Undefined\nCurrentUser=RemoteSigned\nLocalMachine=Undefined\n";
                return new ProcessExecutionResult(0, string.Empty, string.Empty, TimeSpan.FromMilliseconds(5));
            }

            return new ProcessExecutionResult(0, profilePath, string.Empty, TimeSpan.FromMilliseconds(5));
        });

        using var writer = new ManagedProfileWriter(
            runner,
            AtomicFileWriter.Default,
            journal,
            audit,
            sandbox.TimeProvider,
            profilePathResolverOverride: _ => ValueTask.FromResult(WinRackResult.Ok(profilePath)));

        // Inspect absent profile.
        var initialInspect = await writer.InspectAsync(ct);
        Assert.True(initialInspect.TryGetSuccess(out var initialStatus));
        Assert.True(initialStatus.ProfilePathResolved);
        Assert.False(initialStatus.FileExists);
        Assert.False(initialStatus.HasManagedBlock);
        Assert.Null(initialStatus.ManagedBlockContent);

        // Write new profile -> creates file, updates CurrentUser execution policy, records TextFile snapshot (ExistedBefore=false).
        var firstWrite = await writer.WriteManagedBlockAsync(
            new ProfileSnippetSelection(IncludePsReadLine: true, IncludeStarship: true, IncludeVfox: true, IncludeZoxide: true),
            ensureExecutionPolicy: true,
            cancellationToken: ct);
        Assert.True(firstWrite.TryGetSuccess(out var firstResult));
        Assert.True(firstResult.FileCreated);
        Assert.True(firstResult.BlockInserted);
        Assert.False(firstResult.BlockUpdated);
        Assert.Equal(PowerShellExecutionPolicyStatus.UpdatedCurrentUser, firstResult.ExecutionPolicyStatus);
        Assert.Equal(1, setPolicyCalls);
        Assert.NotNull(firstResult.SnapshotId);
        Assert.True(File.Exists(profilePath));

        // Rollback first snapshot cleanly deletes newly created $PROFILE.
        Assert.True((await journal.RollbackAsync(firstResult.SnapshotId, forceOnConflict: false, ct)).IsSuccess);
        Assert.False(File.Exists(profilePath));

        // Seed existing user profile containing manual vfox activation -> deduplicates vfox, preserves user lines.
        Directory.CreateDirectory(Path.GetDirectoryName(profilePath)!);
        const string userSeed = "# My custom profile\nInvoke-Expression \"$(vfox activate pwsh)\"\n";
        await File.WriteAllTextAsync(profilePath, userSeed, Utf8NoBom, ct);

        var secondWrite = await writer.WriteManagedBlockAsync(
            new ProfileSnippetSelection(IncludePsReadLine: false, IncludeStarship: true, IncludeVfox: true, IncludeZoxide: false),
            ensureExecutionPolicy: true,
            cancellationToken: ct);
        Assert.True(secondWrite.TryGetSuccess(out var secondResult));
        Assert.False(secondResult.FileCreated);
        Assert.True(secondResult.BlockInserted);
        Assert.Equal(PowerShellExecutionPolicyStatus.AlreadyReady, secondResult.ExecutionPolicyStatus);
        var skipped = Assert.Single(secondResult.SkippedDuplicateComponents);
        Assert.Equal(CompositeProfileSnippetGenerator.ComponentVfox, skipped);

        var writtenText = await File.ReadAllTextAsync(profilePath, ct);
        Assert.Contains("# My custom profile", writtenText, StringComparison.Ordinal);
        Assert.Contains("starship init powershell", writtenText, StringComparison.Ordinal);

        // Re-inspecting extracts only WinRack's actual fenced block (omitting deduplicated external vfox hook).
        var inspectAfterWrite = await writer.InspectAsync(ct);
        Assert.True(inspectAfterWrite.TryGetSuccess(out var postWriteStatus));
        Assert.True(postWriteStatus.HasManagedBlock);
        Assert.NotNull(postWriteStatus.ManagedBlockContent);
        Assert.StartsWith(CompositeProfileSnippetGenerator.ManagedBlockStartMarker, postWriteStatus.ManagedBlockContent, StringComparison.Ordinal);
        Assert.Contains("starship init powershell", postWriteStatus.ManagedBlockContent, StringComparison.Ordinal);
        Assert.DoesNotContain("vfox activate pwsh", postWriteStatus.ManagedBlockContent, StringComparison.Ordinal);

        // Remove managed block -> keeps user lines intact, records snapshot, rollback restores managed block.
        var removeRes = await writer.RemoveManagedBlockAsync(ct);
        Assert.True(removeRes.TryGetSuccess(out var removeOutcome));
        Assert.True(removeOutcome.BlockRemoved);
        Assert.NotNull(removeOutcome.SnapshotId);
        var textAfterRemove = await File.ReadAllTextAsync(profilePath, ct);
        Assert.Contains("# My custom profile", textAfterRemove, StringComparison.Ordinal);
        Assert.DoesNotContain(CompositeProfileSnippetGenerator.ManagedBlockStartMarker, textAfterRemove, StringComparison.Ordinal);

        Assert.True((await journal.RollbackAsync(removeOutcome.SnapshotId, forceOnConflict: false, ct)).IsSuccess);
        Assert.Contains(
            CompositeProfileSnippetGenerator.ManagedBlockStartMarker,
            await File.ReadAllTextAsync(profilePath, ct),
            StringComparison.Ordinal);

        // GPO lock degrades gracefully without calling Set-ExecutionPolicy.
        policyOutput = "MachinePolicy=AllSigned\nUserPolicy=Undefined\nCurrentUser=RemoteSigned\n";
        var setCallsBeforeGpo = setPolicyCalls;
        var gpoWrite = await writer.WriteManagedBlockAsync(
            new ProfileSnippetSelection(IncludePsReadLine: true),
            ensureExecutionPolicy: true,
            cancellationToken: ct);
        Assert.True(gpoWrite.TryGetSuccess(out var gpoResult));
        Assert.Equal(PowerShellExecutionPolicyStatus.LockedByGroupPolicy, gpoResult.ExecutionPolicyStatus);
        Assert.False(string.IsNullOrWhiteSpace(gpoResult.WarningMessage));
        Assert.Equal(setCallsBeforeGpo, setPolicyCalls);

        // Rejects UNC $PROFILE paths.
        var uncWriter = new ManagedProfileWriter(
            runner,
            profilePathResolverOverride: _ => ValueTask.FromResult(WinRackResult.Ok(@"\\server\share\profile.ps1")));
        var uncRes = await uncWriter.WriteManagedBlockAsync(new ProfileSnippetSelection(IncludePsReadLine: true), cancellationToken: ct);
        Assert.True(uncRes.TryGetFailure(out var uncFail));
        Assert.Equal(WinRackErrorCode.ValidationFailed, uncFail.Code);
    }

    [Fact]
    public async Task ManagedProfileWriterPartialUpdatesPreserveOtherDomainHooksAndOrder()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider(allowCustomHome: true);
        paths.EnsureDirectoriesExist();

        var lockManager = new FileCrossProcessLockManager(paths, ProcessRole.Gui, sandbox.TimeProvider);
        var journal = new FileChangeJournal(paths, AtomicFileWriter.Default, sandbox.TimeProvider, lockManager: lockManager);
        var audit = new JsonlAuditLogWriter(paths, ProcessRole.Gui, sandbox.TimeProvider);
        var profilePath = Path.Combine(sandbox.UserProfileDirectory, "Documents", "PowerShell", "Microsoft.PowerShell_profile.ps1");

        var runner = new DelegateProcessRunner(_ => new ProcessExecutionResult(
            0,
            "MachinePolicy=Undefined\nUserPolicy=Undefined\nCurrentUser=RemoteSigned\n",
            string.Empty,
            TimeSpan.FromMilliseconds(5)));

        using var writer = new ManagedProfileWriter(
            runner,
            AtomicFileWriter.Default,
            journal,
            audit,
            sandbox.TimeProvider,
            profilePathResolverOverride: _ => ValueTask.FromResult(WinRackResult.Ok(profilePath)));

        // 1. Terminal Tools writes PSReadLine + zoxide (leaving vfox untouched).
        var termWrite = await writer.UpdateManagedComponentsAsync(
            new ProfileSnippetPatch(IncludePsReadLine: true, IncludeStarship: false, IncludeZoxide: true),
            ensureExecutionPolicy: true,
            cancellationToken: ct);
        Assert.True(termWrite.TryGetSuccess(out var termOutcome));
        Assert.True(termOutcome.BlockInserted);
        Assert.False(termOutcome.BlockRemoved);

        // 2. SDK settings enables vfox -> preserves PSReadLine + zoxide and inserts vfox strictly before zoxide.
        var vfoxEnable = await writer.UpdateManagedComponentsAsync(
            new ProfileSnippetPatch(IncludeVfox: true),
            ensureExecutionPolicy: true,
            cancellationToken: ct);
        Assert.True(vfoxEnable.TryGetSuccess(out var vfoxEnableOutcome));
        Assert.True(vfoxEnableOutcome.BlockUpdated);
        Assert.False(vfoxEnableOutcome.BlockRemoved);

        var textWithVfox = await File.ReadAllTextAsync(profilePath, ct);
        var idxPs = textWithVfox.IndexOf("Set-PSReadLineOption", StringComparison.Ordinal);
        var idxVfox = textWithVfox.IndexOf("vfox activate pwsh", StringComparison.Ordinal);
        var idxZox = textWithVfox.IndexOf("zoxide init powershell", StringComparison.Ordinal);
        Assert.True(idxPs >= 0 && idxVfox > idxPs && idxZox > idxVfox);

        var inspectMid = await writer.InspectAsync(ct);
        Assert.True(inspectMid.TryGetSuccess(out var midStatus));
        Assert.Equal(["psreadline", "vfox", "zoxide"], midStatus.ManagedComponents);

        // 3. Terminal Tools toggles Starship on and zoxide off -> preserves vfox inside the fence!
        var termUpdate = await writer.UpdateManagedComponentsAsync(
            new ProfileSnippetPatch(IncludePsReadLine: true, IncludeStarship: true, IncludeZoxide: false),
            ensureExecutionPolicy: true,
            cancellationToken: ct);
        Assert.True(termUpdate.TryGetSuccess(out var termUpdateOutcome));
        Assert.True(termUpdateOutcome.BlockUpdated);

        var textAfterTermUpdate = await File.ReadAllTextAsync(profilePath, ct);
        Assert.Contains("starship init powershell", textAfterTermUpdate, StringComparison.Ordinal);
        Assert.Contains("vfox activate pwsh", textAfterTermUpdate, StringComparison.Ordinal);
        Assert.DoesNotContain("zoxide init powershell", textAfterTermUpdate, StringComparison.Ordinal);

        // 4. SDK settings removes vfox -> preserves PSReadLine + Starship.
        var vfoxDisable = await writer.UpdateManagedComponentsAsync(
            new ProfileSnippetPatch(IncludeVfox: false),
            ensureExecutionPolicy: false,
            cancellationToken: ct);
        Assert.True(vfoxDisable.TryGetSuccess(out var vfoxDisableOutcome));
        Assert.True(vfoxDisableOutcome.BlockUpdated);
        Assert.False(vfoxDisableOutcome.BlockRemoved);

        var textAfterVfoxDisable = await File.ReadAllTextAsync(profilePath, ct);
        Assert.Contains("Set-PSReadLineOption", textAfterVfoxDisable, StringComparison.Ordinal);
        Assert.Contains("starship init powershell", textAfterVfoxDisable, StringComparison.Ordinal);
        Assert.DoesNotContain("vfox activate pwsh", textAfterVfoxDisable, StringComparison.Ordinal);

        // 5. Terminal Tools clears remaining terminal hooks -> removes entire managed block cleanly.
        var clearAll = await writer.UpdateManagedComponentsAsync(
            new ProfileSnippetPatch(IncludePsReadLine: false, IncludeStarship: false, IncludeZoxide: false),
            ensureExecutionPolicy: false,
            cancellationToken: ct);
        Assert.True(clearAll.TryGetSuccess(out var clearAllOutcome));
        Assert.True(clearAllOutcome.BlockRemoved);
        Assert.NotNull(clearAllOutcome.SnapshotId);
        // 6. Overlapping concurrent updates serialize via _writeGate and preserve both Starship and vfox hooks.
        var firstPolicyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstPolicy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callCount = 0;
        var gatedRunner = new AsyncDelegateProcessRunner(async (_, token) =>
        {
            if (Interlocked.Increment(ref callCount) == 1)
            {
                firstPolicyStarted.TrySetResult();
                await releaseFirstPolicy.Task.WaitAsync(token);
            }

            return new ProcessExecutionResult(
                0,
                "MachinePolicy=Undefined\nUserPolicy=Undefined\nCurrentUser=RemoteSigned\n",
                string.Empty,
                TimeSpan.FromMilliseconds(5));
        });

        using var concurrentWriter = new ManagedProfileWriter(
            gatedRunner,
            AtomicFileWriter.Default,
            journal,
            audit,
            sandbox.TimeProvider,
            profilePathResolverOverride: _ => ValueTask.FromResult(WinRackResult.Ok(profilePath)));

        var firstWrite = Task.Run(
            async () => await concurrentWriter.UpdateManagedComponentsAsync(
                new ProfileSnippetPatch(IncludeStarship: true),
                ensureExecutionPolicy: true,
                cancellationToken: ct),
            ct);
        await firstPolicyStarted.Task.WaitAsync(ct);

        var secondWrite = Task.Run(
            async () => await concurrentWriter.UpdateManagedComponentsAsync(
                new ProfileSnippetPatch(IncludeVfox: true),
                ensureExecutionPolicy: true,
                cancellationToken: ct),
            ct);
        releaseFirstPolicy.TrySetResult();

        var firstResult = await firstWrite;
        var secondResult = await secondWrite;
        Assert.True(firstResult.IsSuccess);
        Assert.True(secondResult.IsSuccess);

        var mergedText = await File.ReadAllTextAsync(profilePath, ct);
        Assert.Contains("starship init powershell", mergedText, StringComparison.Ordinal);
        Assert.Contains("vfox activate pwsh", mergedText, StringComparison.Ordinal);
    }

    private sealed class AsyncDelegateProcessRunner(
        Func<ProcessExecutionRequest, CancellationToken, Task<ProcessExecutionResult>> handler) : IProcessRunner
    {
        public async ValueTask<WinRackResult<ProcessExecutionResult>> RunAsync(
            ProcessExecutionRequest request,
            CancellationToken cancellationToken = default)
            => WinRackResult.Ok(await handler(request, cancellationToken).ConfigureAwait(false));
    }

    [Fact]
    public async Task StarshipPresetApplierValidatesAppliesRecordsSnapshotAndRollsBack()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider(allowCustomHome: true);
        paths.EnsureDirectoriesExist();

        var lockManager = new FileCrossProcessLockManager(paths, ProcessRole.Gui, sandbox.TimeProvider);
        var journal = new FileChangeJournal(paths, AtomicFileWriter.Default, sandbox.TimeProvider, lockManager: lockManager);
        var audit = new JsonlAuditLogWriter(paths, ProcessRole.Gui, sandbox.TimeProvider);

        var binDir = Path.Combine(sandbox.RootDirectory, "bin");
        Directory.CreateDirectory(binDir);
        var starshipExe = Path.Combine(binDir, "starship.exe");
        await File.WriteAllTextAsync(starshipExe, "stub", Utf8NoBom, ct);
        var starshipConfig = Path.Combine(sandbox.UserProfileDirectory, ".config", "starship.toml");

        var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["PATH"] = binDir,
            ["STARSHIP_CONFIG"] = starshipConfig,
        };

        var runner = new DelegateProcessRunner(req =>
        {
            Assert.Equal(["preset", "nerd-font-symbols"], req.Arguments);
            return new ProcessExecutionResult(0, "add_newline = false\n[git_branch]\nsymbol = \"git \"\n", string.Empty, TimeSpan.FromMilliseconds(5));
        });

        var applier = new StarshipPresetApplier(
            runner,
            AtomicFileWriter.Default,
            journal,
            audit,
            sandbox.TimeProvider,
            name => env.TryGetValue(name, out var val) ? val : null,
            sandbox.UserProfileDirectory);

        // Invalid preset names rejected before running starship.
        var badPreset = await applier.ApplyPresetAsync("../evil", ct);
        Assert.True(badPreset.TryGetFailure(out var badFail));
        Assert.Equal(WinRackErrorCode.ValidationFailed, badFail.Code);

        // Seed existing starship.toml -> apply overwrites atomically & rollback restores original.
        Directory.CreateDirectory(Path.GetDirectoryName(starshipConfig)!);
        const string originalToml = "# custom user starship\nadd_newline = true\n";
        await File.WriteAllTextAsync(starshipConfig, originalToml, Utf8NoBom, ct);

        var applyRes = await applier.ApplyPresetAsync("nerd-font-symbols", ct);
        Assert.True(applyRes.TryGetSuccess(out var applied));
        Assert.Equal("nerd-font-symbols", applied.PresetName);
        Assert.Equal(starshipConfig, applied.ConfigPath);
        Assert.NotNull(applied.SnapshotId);
        Assert.Contains("add_newline = false", await File.ReadAllTextAsync(starshipConfig, ct), StringComparison.Ordinal);

        Assert.True((await journal.RollbackAsync(applied.SnapshotId, forceOnConflict: false, ct)).IsSuccess);
        Assert.Equal(originalToml, await File.ReadAllTextAsync(starshipConfig, ct));

        // Default config path resolution (without STARSHIP_CONFIG) and missing starship.exe handling.
        var defaultEnvApplier = new StarshipPresetApplier(
            runner,
            environmentReader: static _ => null,
            userProfileDirectory: sandbox.UserProfileDirectory,
            starshipExecutableResolver: () => Path.Combine(sandbox.RootDirectory, "missing-starship.exe"));
        Assert.True(defaultEnvApplier.TryResolveConfigPath(out var defaultPath));
        Assert.Equal(starshipConfig, defaultPath);
        var missingExeRes = await defaultEnvApplier.ApplyPresetAsync("nerd-font-symbols", ct);
        Assert.True(missingExeRes.TryGetFailure(out var missingExeFail));
        Assert.Equal(WinRackErrorCode.ValidationFailed, missingExeFail.Code);
    }

    [Fact]
    public async Task TerminalInfraInspectorProbesTogglesEnvWithRollbackEnforcesWinGetAllowlistAndInstallsKit()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider(allowCustomHome: true);
        paths.EnsureDirectoriesExist();

        var scoopRoot = Path.Combine(sandbox.RootDirectory, "scoop");
        var scoopShims = Path.Combine(scoopRoot, "shims");
        var pwshScoopExe = Path.Combine(scoopShims, "pwsh.exe");
        var localAppData = Path.Combine(sandbox.RootDirectory, "LocalAppData");
        var windowsApps = Path.Combine(localAppData, "Microsoft", "WindowsApps");
        Directory.CreateDirectory(Path.Combine(scoopRoot, "apps", "scoop", "current"));
        Directory.CreateDirectory(scoopShims);
        Directory.CreateDirectory(windowsApps);

        await File.WriteAllTextAsync(pwshScoopExe, "stub", Utf8NoBom, ct);
        await File.WriteAllTextAsync(Path.Combine(windowsApps, "wt.exe"), "stub", Utf8NoBom, ct);
        await File.WriteAllTextAsync(Path.Combine(windowsApps, "winget.exe"), "stub", Utf8NoBom, ct);
        await File.WriteAllTextAsync(Path.Combine(scoopShims, "starship.exe"), "stub", Utf8NoBom, ct);

        var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["SCOOP"] = scoopRoot,
            ["PATH"] = $"{scoopShims};{windowsApps}",
        };

        var testSubKey = $@"Software\ChonkyBird\WinRackTests\TerminalEnv-{Guid.NewGuid():N}";
        var lockManager = new FileCrossProcessLockManager(paths, ProcessRole.Gui, sandbox.TimeProvider);
        var journal = new FileChangeJournal(paths, AtomicFileWriter.Default, sandbox.TimeProvider, lockManager: lockManager);
        var audit = new JsonlAuditLogWriter(paths, ProcessRole.Gui, sandbox.TimeProvider);
        var scoopResolver = new ScoopPathResolver(name => env.TryGetValue(name, out var val) ? val : null, sandbox.UserProfileDirectory, sandbox.RootDirectory);
        var scanner = new ScoopScanner(scoopResolver, new CatalogIndexStore(paths), sandbox.TimeProvider);
        var scoopCalls = new List<IReadOnlyList<string>>();
        var fakeExecutor = new RecordingScoopExecutor(args => scoopCalls.Add(args));
        var wingetCalls = new List<IReadOnlyList<string>>();

        var processRunner = new DelegateProcessRunner(req =>
        {
            if (req.FilePath.EndsWith("pwsh.exe", StringComparison.OrdinalIgnoreCase))
            {
                return new ProcessExecutionResult(0, "PowerShell 7.5.2\n", string.Empty, TimeSpan.FromMilliseconds(5));
            }

            if (req.FilePath.EndsWith("winget.exe", StringComparison.OrdinalIgnoreCase))
            {
                wingetCalls.Add(req.Arguments);
                return new ProcessExecutionResult(0, "Successfully installed", string.Empty, TimeSpan.FromMilliseconds(10));
            }

            return new ProcessExecutionResult(0, string.Empty, string.Empty, TimeSpan.FromMilliseconds(5));
        });

        try
        {
            var inspector = new TerminalInfraInspector(
                scoopResolver,
                scanner,
                fakeExecutor,
                processRunner,
                settingsStore: null,
                changeJournal: journal,
                auditLogWriter: audit,
                timeProvider: sandbox.TimeProvider,
                environmentReader: name => env.TryGetValue(name, out var val) ? val : null,
                localAppDataDirectory: localAppData,
                environmentSubKey: testSubKey,
                broadcastEnvironmentChange: false,
                isDefaultTerminalProbe: () => true);

            var inspectRes = await inspector.InspectAsync(ct);
            Assert.True(inspectRes.TryGetSuccess(out var snap));
            Assert.True(snap.WindowsTerminalInstalled);
            Assert.True(snap.IsDefaultTerminalConfigured);
            Assert.True(snap.PowerShell7Installed);
            Assert.Equal("7.5.2", snap.PowerShell7Version);
            Assert.True(snap.IsPowerShell7ScoopManaged);
            Assert.True(snap.WinGetAvailable);
            Assert.Equal(5, snap.KitComponents.Count);
            Assert.True(snap.KitComponents.First(static c => c.PackageName == "starship").IsInstalled);
            Assert.False(snap.KitComponents.First(static c => c.PackageName == "zoxide").IsInstalled);
            Assert.False(snap.EnvironmentSettings.TelemetryOptOutEnabled);
            Assert.False(snap.EnvironmentSettings.UpdateCheckLtsEnabled);

            // Update PowerShell HKCU environment toggles -> persisted, snapshotted, and reversible via ChangeJournal.
            var setEnvRes = await inspector.SetPowerShellEnvironmentSettingsAsync(
                new PowerShellEnvironmentSettings(TelemetryOptOutEnabled: true, UpdateCheckLtsEnabled: true),
                ct);
            Assert.True(setEnvRes.IsSuccess);

            var reInspect = await inspector.InspectAsync(ct);
            Assert.True(reInspect.TryGetSuccess(out var afterEnv));
            Assert.True(afterEnv.EnvironmentSettings.TelemetryOptOutEnabled);
            Assert.True(afterEnv.EnvironmentSettings.UpdateCheckLtsEnabled);

            var snapsRes = await journal.ListSnapshotsAsync(ct);
            Assert.True(snapsRes.TryGetSuccess(out var snapshots));
            var envSnapshot = Assert.Single(snapshots, static s => s.Trigger == ChangeTrigger.TerminalConfig);
            Assert.True((await journal.RollbackAsync(envSnapshot.SnapshotId, forceOnConflict: false, ct)).IsSuccess);

            var afterRollback = await inspector.InspectAsync(ct);
            Assert.True(afterRollback.TryGetSuccess(out var rolledBackSnap));
            Assert.False(rolledBackSnap.EnvironmentSettings.TelemetryOptOutEnabled);
            Assert.False(rolledBackSnap.EnvironmentSettings.UpdateCheckLtsEnabled);

            // Closed 2-ID WinGet allowlist allows WT & PowerShell 7 and rejects any unknown enum value.
            Assert.True((await inspector.BootstrapWithWinGetAsync(TerminalWinGetBootstrapTarget.WindowsTerminal, cancellationToken: ct)).IsSuccess);
            Assert.True((await inspector.BootstrapWithWinGetAsync(TerminalWinGetBootstrapTarget.PowerShell7, cancellationToken: ct)).IsSuccess);
            Assert.Equal(2, wingetCalls.Count);
            Assert.Contains(TerminalInfraInspector.WindowsTerminalWinGetId, wingetCalls[0]);
            Assert.Contains(TerminalInfraInspector.PowerShellWinGetId, wingetCalls[1]);

            var badTarget = await inspector.BootstrapWithWinGetAsync((TerminalWinGetBootstrapTarget)99, cancellationToken: ct);
            Assert.True(badTarget.TryGetFailure(out var badTargetFail));
            Assert.Equal(WinRackErrorCode.ValidationFailed, badTargetFail.Code);

            // Kit installer rejects non-kit packages and auto-adds nerd-fonts bucket when font alias is selected.
            var badKit = await inspector.InstallKitPackagesAsync(["ripgrep"], cancellationToken: ct);
            Assert.True(badKit.TryGetFailure(out var badKitFail));
            Assert.Equal(WinRackErrorCode.ValidationFailed, badKitFail.Code);

            var installKit = await inspector.InstallKitPackagesAsync(["zoxide", "jetbrains-mono-nerd-font"], cancellationToken: ct);
            Assert.True(installKit.IsSuccess);
            Assert.Contains(scoopCalls, static args => args.SequenceEqual(["bucket", "add", "nerd-fonts"]));
            Assert.Contains(scoopCalls, static args => args.SequenceEqual(["install", "main/zoxide"]));
            Assert.Contains(scoopCalls, static args => args.SequenceEqual(["install", "nerd-fonts/JetBrainsMono-NF"]));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(testSubKey, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public async Task ProcessQueryInteropRunningInspectorAndAppUpdateCoordinatorHandleP1FlowsAndRealProcesses()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new IsolatedWinRackSandbox();

        // Live Win32 ToolHelp snapshot finds the current test runner process with its full Win32 image path.
        var liveProcesses = Win32ProcessQueryInterop.EnumerateRunningProcesses();
        var selfProc = liveProcesses.FirstOrDefault(p => p.ProcessId == Environment.ProcessId);
        Assert.NotNull(selfProc);
        Assert.False(string.IsNullOrWhiteSpace(selfProc.FullImagePath));
        Assert.True(Win32ProcessQueryInterop.CanTerminateProcess(Environment.ProcessId));
        Assert.False(Win32ProcessQueryInterop.CanTerminateProcess(0));
        Assert.False(Win32ProcessQueryInterop.CanTerminateProcess(999_999_999));

        // Verify default RunningAppProcessInspector (using live Win32 probes) and RemapExecutableToCurrentJunction edge cases.
        var liveInspector = new RunningAppProcessInspector(
            new ScoopPathResolver(static _ => null, sandbox.UserProfileDirectory, sandbox.RootDirectory));
        var liveScanRes = await liveInspector.InspectOccupiedAppsAsync(cancellationToken: ct);
        Assert.True(liveScanRes.IsSuccess);
        Assert.Null(RunningAppProcessInspector.RemapExecutableToCurrentJunction(null, null, "demo"));
        Assert.Null(RunningAppProcessInspector.RemapExecutableToCurrentJunction(@"C:\Other\app.exe", @"C:\Scoop\apps", "demo"));
        Assert.Null(RunningAppProcessInspector.RemapExecutableToCurrentJunction(@"C:\Scoop\apps\demo\app.exe", @"C:\Scoop\apps", "demo"));
        Assert.True(RunningAppProcessInspector.IsInteractiveShellExecutable(null, @"C:\Windows\System32\cmd.exe"));
        Assert.False(RunningAppProcessInspector.IsInteractiveShellExecutable(null, null));

        // Set up isolated Scoop user + global roots for on-demand occupancy matching & P1 coordination.
        var userRoot = Path.Combine(sandbox.RootDirectory, "scoop-user");
        var globalRoot = Path.Combine(sandbox.RootDirectory, "scoop-global");
        var appCurrentExe = Path.Combine(userRoot, "apps", "demoapp", "current", "bin", "demoapp.exe");
        var appVersionedExe = Path.Combine(userRoot, "apps", "demoapp", "1.0.0", "bin", "demoapp.exe");
        var pwshAppExe = Path.Combine(userRoot, "apps", "pwsh", "7.5.0", "pwsh.exe");
        var elevatedAppExe = Path.Combine(globalRoot, "apps", "adminapp", "2.0.0", "adminapp.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(appCurrentExe)!);
        await File.WriteAllTextAsync(appCurrentExe, "stub", Utf8NoBom, ct);

        var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["SCOOP"] = userRoot,
            ["SCOOP_GLOBAL"] = globalRoot,
        };
        var scoopResolver = new ScoopPathResolver(name => env.TryGetValue(name, out var val) ? val : null, sandbox.UserProfileDirectory, sandbox.RootDirectory);

        // Verify current-junction path remapping.
        Assert.Equal(
            appCurrentExe,
            RunningAppProcessInspector.RemapExecutableToCurrentJunction(appVersionedExe, Path.Combine(userRoot, "apps"), "demoapp"));
        Assert.True(RunningAppProcessInspector.IsInteractiveShellExecutable("pwsh.exe"));
        Assert.True(RunningAppProcessInspector.IsInteractiveShellExecutable("WindowsTerminal.exe"));
        Assert.False(RunningAppProcessInspector.IsInteractiveShellExecutable("demoapp.exe"));

        var simulatedRunning = new List<RunningProcessImageInfo>
        {
            new(1001, 100, "demoapp.exe", appVersionedExe, AccessDenied: false),
            new(1002, 100, "pwsh.exe", pwshAppExe, AccessDenied: false),
            new(1003, 100, "adminapp.exe", elevatedAppExe, AccessDenied: true),
        };

        var inspector = new RunningAppProcessInspector(
            scoopResolver,
            settingsStore: null,
            processEnumerator: () => [.. simulatedRunning],
            hasMainWindowProbe: static pid => pid == 1001,
            canTerminateProbe: static pid => pid != 1003);

        var scoopUpdates = new List<IReadOnlyList<string>>();
        var relaunchedStartInfos = new List<ProcessStartInfo>();
        var freshEnv = new StaticFreshEnvironmentProvider(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["SCOOP"] = userRoot,
            ["PATH"] = Path.Combine(userRoot, "shims"),
        });

        var gracefulCloses = new List<int>();
        var forceKills = new List<int>();

        var coordinator = new AppUpdateCoordinator(
            inspector,
            scoopResolver,
            new RecordingScoopExecutor(args => scoopUpdates.Add(args)),
            freshEnv,
            requestGracefulClose: pid =>
            {
                gracefulCloses.Add(pid);
                if (pid == 1001)
                {
                    simulatedRunning.RemoveAll(p => p.ProcessId == 1001);
                    return true;
                }

                return false;
            },
            forceKillProcess: pid =>
            {
                forceKills.Add(pid);
                simulatedRunning.RemoveAll(p => p.ProcessId == pid);
                return true;
            },
            isProcessAlive: pid => simulatedRunning.Any(p => p.ProcessId == pid),
            relaunchStarter: psi =>
            {
                relaunchedStartInfos.Add(psi);
                return WinRackResult.Ok<int?>(9999);
            });

        // Analyze batch splits winrack self, idle apps, and occupied apps cleanly.
        var planRes = await coordinator.AnalyzeUpdateBatchAsync(["winrack", "ripgrep", "demoapp", "pwsh", "adminapp"], ct);
        Assert.True(planRes.TryGetSuccess(out var plan));
        Assert.True(plan.ContainsWinRackSelf);
        var readyApp = Assert.Single(plan.ReadyToUpdateApps);
        Assert.Equal("ripgrep", readyApp);
        Assert.Equal(3, plan.OccupiedApps.Count);
        Assert.True(plan.OccupiedApps.First(static o => o.AppName == "pwsh").HasInteractiveShellOrTerminal);
        Assert.True(plan.OccupiedApps.First(static o => o.AppName == "adminapp").HasElevatedOrInaccessible);

        // Execute idle updates skips winrack and updates ripgrep.
        var idleRes = await coordinator.ExecuteIdleUpdatesAsync(["winrack", "ripgrep"], cancellationToken: ct);
        Assert.True(idleRes.TryGetSuccess(out var idleOutcome));
        var updatedIdle = Assert.Single(idleOutcome.SucceededApps);
        Assert.Equal("ripgrep", updatedIdle);
        Assert.Empty(idleOutcome.FailedApps);

        // Self-update is rejected by P1 coordinator (routed to P2 detached launcher).
        var selfReject = await coordinator.CoordinateOccupiedAppUpdateAsync(new OccupiedAppUpdateRequest("winrack"), cancellationToken: ct);
        Assert.True(selfReject.TryGetFailure(out var selfFail));
        Assert.Equal(WinRackErrorCode.SelfUpdateRequiresExternalShell, selfFail.Code);

        // Coordinate demoapp -> graceful close succeeds -> scoop update runs -> relaunches via current junction with fresh env!
        var demoCoordRes = await coordinator.CoordinateOccupiedAppUpdateAsync(
            new OccupiedAppUpdateRequest("demoapp", GracefulCloseTimeout: TimeSpan.FromMilliseconds(200)),
            cancellationToken: ct);
        Assert.True(demoCoordRes.TryGetSuccess(out var demoOutcome));
        Assert.True(demoOutcome.UpdateSucceeded);
        Assert.Equal(1, demoOutcome.ClosedGracefullyCount);
        Assert.Equal(0, demoOutcome.ForceTerminatedCount);
        Assert.Equal(appCurrentExe, demoOutcome.RelaunchedExecutablePath);
        Assert.Equal(9999, demoOutcome.RelaunchedProcessId);
        var launchedPsi = Assert.Single(relaunchedStartInfos);
        Assert.Equal(appCurrentExe, launchedPsi.FileName);
        Assert.Contains(scoopUpdates, static args => args.SequenceEqual(["update", "demoapp"]));

        // Interactive shell (pwsh) and elevated process (adminapp) are NEVER auto-closed or force-killed!
        var pwshCoordRes = await coordinator.CoordinateOccupiedAppUpdateAsync(
            new OccupiedAppUpdateRequest("pwsh", AllowGracefulClose: true, AllowForceKillAfterGracefulTimeout: true, GracefulCloseTimeout: TimeSpan.FromMilliseconds(50)),
            cancellationToken: ct);
        Assert.True(pwshCoordRes.TryGetSuccess(out var pwshOutcome));
        Assert.False(pwshOutcome.UpdateSucceeded);
        Assert.NotNull(pwshOutcome.Failure);
        Assert.Equal(WinRackErrorCode.LockBusy, pwshOutcome.Failure.Value.Code);
        Assert.DoesNotContain(1002, gracefulCloses);
        Assert.DoesNotContain(1002, forceKills);

        var adminCoordRes = await coordinator.CoordinateOccupiedAppUpdateAsync(
            new OccupiedAppUpdateRequest("adminapp", IsGlobalScope: true, AllowGracefulClose: true, AllowForceKillAfterGracefulTimeout: true, GracefulCloseTimeout: TimeSpan.FromMilliseconds(50)),
            cancellationToken: ct);
        Assert.True(adminCoordRes.TryGetSuccess(out var adminOutcome));
        Assert.False(adminOutcome.UpdateSucceeded);
        Assert.NotNull(adminOutcome.Failure);
        Assert.Equal(WinRackErrorCode.LockBusy, adminOutcome.Failure.Value.Code);
        Assert.DoesNotContain(1003, forceKills);

        // Force-kill opt-in path terminates a stubborn same-elevation non-shell process when graceful close fails.
        simulatedRunning.Add(new RunningProcessImageInfo(2001, 100, "stubborn.exe", Path.Combine(userRoot, "apps", "stubborn", "1.0.0", "stubborn.exe"), AccessDenied: false));
        var stubbornCoordRes = await coordinator.CoordinateOccupiedAppUpdateAsync(
            new OccupiedAppUpdateRequest("stubborn", AllowGracefulClose: true, AllowForceKillAfterGracefulTimeout: true, RelaunchAfterUpdate: false, GracefulCloseTimeout: TimeSpan.FromMilliseconds(50)),
            cancellationToken: ct);
        Assert.True(stubbornCoordRes.TryGetSuccess(out var stubbornOutcome));
        Assert.True(stubbornOutcome.UpdateSucceeded);
        Assert.Equal(1, stubbornOutcome.ForceTerminatedCount);
        Assert.Contains(2001, forceKills);

        // Real child process test exercising default CloseMainWindow, Kill, IsProcessAlive, and Process.Start relaunch.
        var realChild = Process.Start(new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"),
            Arguments = "/c timeout /t 30 /nobreak >nul",
            UseShellExecute = false,
            CreateNoWindow = true,
        });
        Assert.NotNull(realChild);
        try
        {
            var realChildPid = realChild.Id;
            var realChildRelaunchExe = Path.Combine(userRoot, "apps", "realchild", "current", "cmd.cmd");
            Directory.CreateDirectory(Path.GetDirectoryName(realChildRelaunchExe)!);
            await File.WriteAllTextAsync(realChildRelaunchExe, "@echo off\nexit /b 0\n", Utf8NoBom, ct);
            var realChildVersionedPath = Path.Combine(userRoot, "apps", "realchild", "1.0.0", "cmd.cmd");

            var realInspector = new RunningAppProcessInspector(
                scoopResolver,
                settingsStore: null,
                processEnumerator: () => !realChild.HasExited
                    ? [new RunningProcessImageInfo(realChildPid, Environment.ProcessId, "realchild.exe", realChildVersionedPath, AccessDenied: false)]
                    : []);

            var defaultCoordinator = new AppUpdateCoordinator(
                realInspector,
                scoopResolver,
                new RecordingScoopExecutor(args => scoopUpdates.Add(args)),
                freshEnv);

            var realCoordRes = await defaultCoordinator.CoordinateOccupiedAppUpdateAsync(
                new OccupiedAppUpdateRequest(
                    "realchild",
                    AllowGracefulClose: true,
                    AllowForceKillAfterGracefulTimeout: true,
                    RelaunchAfterUpdate: true,
                    GracefulCloseTimeout: TimeSpan.FromMilliseconds(150)),
                cancellationToken: ct);
            Assert.True(realCoordRes.TryGetSuccess(out var realOutcome));
            Assert.True(realOutcome.UpdateSucceeded);
            Assert.Equal(1, realOutcome.ForceTerminatedCount);
            Assert.True(realChild.HasExited);
        }
        finally
        {
            try
            {
                if (!realChild.HasExited)
                {
                    realChild.Kill(entireProcessTree: true);
                }
            }
            catch (InvalidOperationException)
            {
                // Process already exited.
            }

            realChild.Dispose();
        }
    }

    [Fact]
    public async Task DetachedSelfUpdateLauncherChecksEligibilityExecutesSingleShotScriptAndEnforcesGuiOnlyDi()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider(allowCustomHome: true);
        paths.EnsureDirectoriesExist();

        var scoopRoot = Path.Combine(sandbox.RootDirectory, "scoop");
        var scoopBin = Path.Combine(scoopRoot, "apps", "scoop", "current", "bin");
        var winrackCurrentDir = Path.Combine(scoopRoot, "apps", "winrack", "current");
        Directory.CreateDirectory(scoopBin);
        Directory.CreateDirectory(winrackCurrentDir);

        var markerFile = Path.Combine(sandbox.RootDirectory, "selfupdate-marker.txt");
        var stubScoopPs1 = Path.Combine(scoopBin, "scoop.ps1");
        await File.WriteAllTextAsync(
            stubScoopPs1,
            $"param([Parameter(ValueFromRemainingArguments=$true)]$ArgsList)\nSet-Content -LiteralPath '{markerFile}' -Value ($ArgsList -join ' ')\nexit 0\n",
            Utf8NoBom,
            ct);
        var winrackExe = Path.Combine(winrackCurrentDir, "WinRack.App.exe");
        await File.WriteAllTextAsync(winrackExe, "stub", Utf8NoBom, ct);

        var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["SCOOP"] = scoopRoot,
        };
        var scoopResolver = new ScoopPathResolver(name => env.TryGetValue(name, out var val) ? val : null, sandbox.UserProfileDirectory, sandbox.RootDirectory);
        var audit = new JsonlAuditLogWriter(paths, ProcessRole.Gui, sandbox.TimeProvider);
        var tempScriptDir = Path.Combine(sandbox.RootDirectory, "temp-updater");

        // Non-Scoop installation is reported ineligible.
        var launcherForEligibility = new DetachedSelfUpdateLauncher(scoopResolver, auditLogWriter: audit, timeProvider: sandbox.TimeProvider, tempDirectory: tempScriptDir);
        var nonScoopElig = await launcherForEligibility.CheckEligibilityAsync(Path.Combine(sandbox.RootDirectory, "standalone", "WinRack.App.exe"), ct);
        Assert.True(nonScoopElig.TryGetSuccess(out var nonScoop));
        Assert.False(nonScoop.IsEligible);

        // Scoop-managed installation is eligible and resolves stable current relaunch path.
        var scoopElig = await launcherForEligibility.CheckEligibilityAsync(winrackExe, ct);
        Assert.True(scoopElig.TryGetSuccess(out var eligible));
        Assert.True(eligible.IsEligible);
        Assert.False(eligible.IsGlobalScope);
        Assert.Equal(winrackExe, eligible.RelaunchExecutablePath);

        // Real execution using default detached Process.Start (outside Win32JobObject) against a non-existent PID:
        // verifies Windows PowerShell 5.1 runs stub scoop.ps1 with "update winrack" and self-deletes script on exit.
        var launcher = new DetachedSelfUpdateLauncher(
            scoopResolver,
            auditLogWriter: audit,
            timeProvider: sandbox.TimeProvider,
            tempDirectory: tempScriptDir);

        var launchRes = await launcher.LaunchDetachedSelfUpdateAsync(
            new DetachedSelfUpdateOptions(
                ParentProcessId: 999_999_999,
                WaitForParentTimeoutSeconds: 5,
                RelaunchAfterUpdate: false,
                CurrentExecutablePath: winrackExe),
            ct);
        Assert.True(launchRes.TryGetSuccess(out var launched));
        Assert.NotNull(launched.UpdaterProcessId);

        try
        {
            using var detachedProc = Process.GetProcessById(launched.UpdaterProcessId.Value);
            await detachedProc.WaitForExitAsync(ct);
            Assert.Equal(0, detachedProc.ExitCode);
        }
        catch (ArgumentException)
        {
            // Detached updater already exited cleanly before GetProcessById was called.
        }

        // Wait briefly for filesystem visibility of marker & self-deletion if process exited asynchronously.
        var deadline = Stopwatch.GetTimestamp();
        while ((!File.Exists(markerFile) || File.Exists(launched.ScriptPath)) &&
               Stopwatch.GetElapsedTime(deadline) < TimeSpan.FromSeconds(5))
        {
            await Task.Delay(50, ct);
        }

        Assert.True(File.Exists(markerFile));
        Assert.Equal("update winrack", (await File.ReadAllTextAsync(markerFile, ct)).Trim());
        Assert.False(File.Exists(launched.ScriptPath));

        // Failure to start detached updater cleans up the temporary script cleanly.
        var failingLauncher = new DetachedSelfUpdateLauncher(
            scoopResolver,
            auditLogWriter: audit,
            timeProvider: sandbox.TimeProvider,
            tempDirectory: tempScriptDir,
            detachedProcessStarter: static _ => WinRackResult.Fail<int?>(WinRackErrorCode.GeneralError, "Simulated start failure"));
        var failedLaunch = await failingLauncher.LaunchDetachedSelfUpdateAsync(
            new DetachedSelfUpdateOptions(ParentProcessId: 999_999_999, CurrentExecutablePath: winrackExe),
            ct);
        Assert.True(failedLaunch.TryGetFailure(out var startFail));
        Assert.Equal(WinRackErrorCode.GeneralError, startFail.Code);
        Assert.Empty(Directory.EnumerateFiles(tempScriptDir, "winrack-selfupdate-*.ps1"));

        // Invalid parent PID and ineligible standalone executable are rejected before creating scripts.
        var badPid = await launcher.LaunchDetachedSelfUpdateAsync(new DetachedSelfUpdateOptions(ParentProcessId: 0), ct);
        Assert.True(badPid.TryGetFailure(out var badPidFail));
        Assert.Equal(WinRackErrorCode.ValidationFailed, badPidFail.Code);

        // Verify DI ProcessRole guard: CLI cannot resolve GUI-only L3 orchestration services, while GUI resolves all 5.
        var cliServices = new ServiceCollection();
        cliServices
            .AddWinRackCoreFoundation(ProcessRole.Cli)
            .AddWinRackCoreScoop()
            .AddWinRackCoreLauncher()
            .AddWinRackCoreVfox()
            .AddWinRackCoreOrchestration();
        using var cliProvider = cliServices.BuildServiceProvider();
        Assert.Null(cliProvider.GetService<ITerminalInfraInspector>());
        Assert.Null(cliProvider.GetService<IManagedProfileWriter>());
        Assert.Null(cliProvider.GetService<IStarshipPresetApplier>());
        Assert.Null(cliProvider.GetService<IAppUpdateCoordinator>());
        Assert.Null(cliProvider.GetService<IDetachedSelfUpdateLauncher>());

        var guiServices = new ServiceCollection();
        guiServices
            .AddWinRackCoreFoundation(ProcessRole.Gui)
            .AddWinRackCoreScoop()
            .AddWinRackCoreLauncher()
            .AddWinRackCoreVfox()
            .AddWinRackCoreOrchestration();
        using var guiProvider = guiServices.BuildServiceProvider();
        Assert.IsType<TerminalInfraInspector>(guiProvider.GetRequiredService<ITerminalInfraInspector>());
        Assert.IsType<ManagedProfileWriter>(guiProvider.GetRequiredService<IManagedProfileWriter>());
        Assert.IsType<StarshipPresetApplier>(guiProvider.GetRequiredService<IStarshipPresetApplier>());
        Assert.IsType<AppUpdateCoordinator>(guiProvider.GetRequiredService<IAppUpdateCoordinator>());
        Assert.IsType<DetachedSelfUpdateLauncher>(guiProvider.GetRequiredService<IDetachedSelfUpdateLauncher>());
    }

    [Fact]
    public async Task TerminalServicesHandleProbeFallbacksErrorPathsAndEdgeCasesCleanly()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider(allowCustomHome: true);
        paths.EnsureDirectoriesExist();

        var lockManager = new FileCrossProcessLockManager(paths, ProcessRole.Gui, sandbox.TimeProvider);
        var journal = new FileChangeJournal(paths, AtomicFileWriter.Default, sandbox.TimeProvider, lockManager: lockManager);
        var settingsStore = new WinRackSettingsStore(paths, lockManager, AtomicFileWriter.Default, journal, sandbox.TimeProvider);
        var audit = new JsonlAuditLogWriter(paths, ProcessRole.Gui, sandbox.TimeProvider);

        // 1. ManagedProfileWriter: probe via IProcessRunner (without resolver override), no-op all-duplicate, policy edge cases, remove absent/no-block.
        var profilePath = Path.Combine(sandbox.RootDirectory, "ps-profile", "profile.ps1");
        var pwshBinDir = Path.Combine(sandbox.RootDirectory, "pwsh-bin");
        Directory.CreateDirectory(pwshBinDir);
        await File.WriteAllTextAsync(Path.Combine(pwshBinDir, "pwsh.exe"), "stub", Utf8NoBom, ct);
        var pwshEnv = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["PATH"] = pwshBinDir };

        var probeExitCode = 0;
        var setPolicyExitCode = 1;
        var probeRunner = new DelegateProcessRunner(req =>
        {
            var cmd = req.Arguments.Count > 0 ? req.Arguments[^1] : string.Empty;
            if (cmd.Contains("$PROFILE", StringComparison.Ordinal))
            {
                return new ProcessExecutionResult(probeExitCode, profilePath + "\n", string.Empty, TimeSpan.FromMilliseconds(5));
            }

            if (cmd.Contains("Get-ExecutionPolicy", StringComparison.Ordinal))
            {
                return new ProcessExecutionResult(0, "MachinePolicy=Undefined\nUserPolicy=Undefined\nCurrentUser=Restricted\nLocalMachine=Undefined\n", string.Empty, TimeSpan.FromMilliseconds(5));
            }

            return new ProcessExecutionResult(setPolicyExitCode, string.Empty, "policy denied", TimeSpan.FromMilliseconds(5));
        });

        var writerViaRunner = new ManagedProfileWriter(
            probeRunner,
            AtomicFileWriter.Default,
            journal,
            audit,
            sandbox.TimeProvider,
            environmentReader: name => pwshEnv.TryGetValue(name, out var v) ? v : null);

        // Remove on missing file returns BlockRemoved = false.
        var removeMissing = await writerViaRunner.RemoveManagedBlockAsync(ct);
        Assert.True(removeMissing.TryGetSuccess(out var remMiss));
        Assert.False(remMiss.BlockRemoved);

        // All requested components already external -> no-op write (BlockInserted=false, Policy=Failed).
        Directory.CreateDirectory(Path.GetDirectoryName(profilePath)!);
        await File.WriteAllTextAsync(
            profilePath,
            "Set-PSReadLineOption -PredictionSource History\nInvoke-Expression (& starship init powershell)\nInvoke-Expression \"$(vfox activate pwsh)\"\nInvoke-Expression (& { (zoxide init powershell | Out-String) })\n",
            Utf8NoBom,
            ct);
        var allDupRes = await writerViaRunner.WriteManagedBlockAsync(
            new ProfileSnippetSelection(IncludePsReadLine: true, IncludeStarship: true, IncludeVfox: true, IncludeZoxide: true),
            ensureExecutionPolicy: true,
            cancellationToken: ct);
        Assert.True(allDupRes.TryGetSuccess(out var allDup));
        Assert.False(allDup.BlockInserted);
        Assert.False(allDup.BlockUpdated);
        Assert.Equal(4, allDup.SkippedDuplicateComponents.Count);
        Assert.Equal(PowerShellExecutionPolicyStatus.Failed, allDup.ExecutionPolicyStatus);

        // Remove when file exists without WinRack fence -> BlockRemoved = false.
        var removeNoFence = await writerViaRunner.RemoveManagedBlockAsync(ct);
        Assert.True(removeNoFence.TryGetSuccess(out var remNoFence));
        Assert.False(remNoFence.BlockRemoved);

        // Update existing fence when all selected items become external -> cleans up old fence.
        await File.WriteAllTextAsync(
            profilePath,
            "Invoke-Expression \"$(vfox activate pwsh)\"\n# >>> WinRack managed block >>>\n# old\n# <<< WinRack managed block <<<\n",
            Utf8NoBom,
            ct);
        var cleanFenceRes = await writerViaRunner.WriteManagedBlockAsync(
            new ProfileSnippetSelection(IncludePsReadLine: false, IncludeStarship: false, IncludeVfox: true, IncludeZoxide: false),
            ensureExecutionPolicy: false,
            cancellationToken: ct);
        Assert.True(cleanFenceRes.TryGetSuccess(out var cleanedFence));
        Assert.True(cleanedFence.BlockUpdated);
        Assert.False(CompositeProfileSnippetGenerator.ContainsManagedBlock(await File.ReadAllTextAsync(profilePath, ct)));

        // Probe failure path & ParseExecutionPolicyList edge variants.
        probeExitCode = 1;
        var failedInspect = await writerViaRunner.InspectAsync(ct);
        Assert.True(failedInspect.TryGetSuccess(out var unresolvedStatus));
        Assert.False(unresolvedStatus.ProfilePathResolved);
        var failedWrite = await writerViaRunner.WriteManagedBlockAsync(new ProfileSnippetSelection(IncludePsReadLine: true), cancellationToken: ct);
        Assert.True(failedWrite.IsFailure);
        Assert.Equal(PowerShellExecutionPolicyStatus.Unknown, ManagedProfileWriter.ParseExecutionPolicyList(string.Empty));
        Assert.Equal(PowerShellExecutionPolicyStatus.LockedByGroupPolicy, ManagedProfileWriter.ParseExecutionPolicyList("UserPolicy=Restricted\nCurrentUser=Bypass\n"));
        Assert.Equal(PowerShellExecutionPolicyStatus.AlreadyReady, ManagedProfileWriter.ParseExecutionPolicyList("MachinePolicy=RemoteSigned\n"));
        Assert.Equal(PowerShellExecutionPolicyStatus.AlreadyReady, ManagedProfileWriter.ParseExecutionPolicyList("CurrentUser=Undefined\nLocalMachine=Unrestricted\n"));

        // 2. StarshipPresetApplier: new file creation + rollback delete, non-zero exit, runner failure, UNC STARSHIP_CONFIG.
        var starshipExe = Path.Combine(pwshBinDir, "starship.exe");
        await File.WriteAllTextAsync(starshipExe, "stub", Utf8NoBom, ct);
        var newStarshipToml = Path.Combine(sandbox.RootDirectory, "fresh-starship", "starship.toml");
        var starshipEnv = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["PATH"] = pwshBinDir,
            ["STARSHIP_CONFIG"] = newStarshipToml,
        };
        var starshipExit = 0;
        var starshipStderr = string.Empty;
        var starshipFailResult = false;
        var starshipRunner = new FlexibleProcessRunner(_ =>
        {
            if (starshipFailResult)
            {
                return WinRackResult.Fail<ProcessExecutionResult>(WinRackErrorCode.ProcessTimeout, "timed out");
            }

            var stdout = starshipExit == 0 ? "add_newline = false" : string.Empty;
            return WinRackResult.Ok(new ProcessExecutionResult(starshipExit, stdout, starshipStderr, TimeSpan.FromMilliseconds(5)));
        });

        var applier = new StarshipPresetApplier(
            starshipRunner,
            AtomicFileWriter.Default,
            journal,
            audit,
            sandbox.TimeProvider,
            name => starshipEnv.TryGetValue(name, out var v) ? v : null,
            sandbox.UserProfileDirectory);

        var freshApply = await applier.ApplyPresetAsync("plain-text-symbols", ct);
        Assert.True(freshApply.TryGetSuccess(out var freshApplied));
        Assert.True(File.Exists(newStarshipToml));
        Assert.NotNull(freshApplied.SnapshotId);
        Assert.True((await journal.RollbackAsync(freshApplied.SnapshotId, forceOnConflict: false, ct)).IsSuccess);
        Assert.False(File.Exists(newStarshipToml));

        starshipExit = 1;
        starshipStderr = "unknown preset";
        Assert.True((await applier.ApplyPresetAsync("unknown-preset", ct)).IsFailure);
        starshipStderr = string.Empty;
        Assert.True((await applier.ApplyPresetAsync("unknown-preset", ct)).IsFailure);
        starshipFailResult = true;
        Assert.True((await applier.ApplyPresetAsync("plain-text-symbols", ct)).IsFailure);

        starshipEnv["STARSHIP_CONFIG"] = @"\\server\share\starship.toml";
        Assert.True((await applier.ApplyPresetAsync("plain-text-symbols", ct)).TryGetFailure(out var uncStarshipFail));
        Assert.Equal(WinRackErrorCode.ValidationFailed, uncStarshipFail.Code);

        // 3. TerminalInfraInspector: missing winget, non-zero winget, runner failure, empty/failing kit install, no-op HKCU env.
        var scoopRoot = Path.Combine(sandbox.RootDirectory, "scoop-edge");
        Directory.CreateDirectory(Path.Combine(scoopRoot, "apps", "scoop", "current"));
        var edgeEnv = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["SCOOP"] = scoopRoot,
            ["PATH"] = pwshBinDir,
        };
        var scoopResolver = new ScoopPathResolver(name => edgeEnv.TryGetValue(name, out var v) ? v : null, sandbox.UserProfileDirectory, sandbox.RootDirectory);
        var scanner = new ScoopScanner(scoopResolver, new CatalogIndexStore(paths), sandbox.TimeProvider);

        var executorExitCode = 0;
        var executorReturnsFailure = false;
        var flexExecutor = new FlexibleScoopExecutor(_ => executorReturnsFailure
            ? WinRackResult.Fail<ScoopCommandExecutionResult>(WinRackErrorCode.LockBusy, "busy")
            : WinRackResult.Ok(new ScoopCommandExecutionResult(executorExitCode, "out", string.Empty, TimeSpan.FromMilliseconds(5))));

        var wingetExitCode = 1;
        var wingetReturnsFailure = false;
        var flexRunner = new FlexibleProcessRunner(_ => wingetReturnsFailure
            ? WinRackResult.Fail<ProcessExecutionResult>(WinRackErrorCode.ProcessTimeout, "timeout")
            : WinRackResult.Ok(new ProcessExecutionResult(wingetExitCode, string.Empty, "err", TimeSpan.FromMilliseconds(5))));

        var testSubKey = $@"Software\ChonkyBird\WinRackTests\TerminalEdge-{Guid.NewGuid():N}";
        try
        {
            var inspectorNoWinGet = new TerminalInfraInspector(
                scoopResolver,
                scanner,
                flexExecutor,
                flexRunner,
                settingsStore,
                journal,
                audit,
                sandbox.TimeProvider,
                name => edgeEnv.TryGetValue(name, out var v) ? v : null,
                localAppDataDirectory: Path.Combine(sandbox.RootDirectory, "empty-localappdata"),
                environmentSubKey: testSubKey,
                broadcastEnvironmentChange: false);

            // Missing winget -> ValidationFailed.
            Assert.True((await inspectorNoWinGet.BootstrapWithWinGetAsync(TerminalWinGetBootstrapTarget.PowerShell7, cancellationToken: ct)).TryGetFailure(out var noWgFail));
            Assert.Equal(WinRackErrorCode.ValidationFailed, noWgFail.Code);

            // No-op HKCU env update (already false/false) and empty kit list succeed immediately.
            Assert.True((await inspectorNoWinGet.SetPowerShellEnvironmentSettingsAsync(new PowerShellEnvironmentSettings(false, false), ct)).IsSuccess);
            Assert.True((await inspectorNoWinGet.InstallKitPackagesAsync([], cancellationToken: ct)).IsSuccess);

            // Kit install failure paths: bucket add non-zero & failure, package install non-zero & failure.
            executorExitCode = 1;
            Assert.True((await inspectorNoWinGet.InstallKitPackagesAsync(["JetBrainsMono-NF"], cancellationToken: ct)).IsFailure);
            Assert.True((await inspectorNoWinGet.InstallKitPackagesAsync(["starship"], cancellationToken: ct)).IsFailure);
            executorReturnsFailure = true;
            Assert.True((await inspectorNoWinGet.InstallKitPackagesAsync(["JetBrainsMono-NF"], cancellationToken: ct)).IsFailure);
            Assert.True((await inspectorNoWinGet.InstallKitPackagesAsync(["starship"], cancellationToken: ct)).IsFailure);

            // Present winget returning non-zero exit code & runner failure.
            var wingetDir = Path.Combine(sandbox.RootDirectory, "wg-local", "Microsoft", "WindowsApps");
            Directory.CreateDirectory(wingetDir);
            await File.WriteAllTextAsync(Path.Combine(wingetDir, "winget.exe"), "stub", Utf8NoBom, ct);
            var inspectorWithWinGet = new TerminalInfraInspector(
                scoopResolver,
                scanner,
                flexExecutor,
                flexRunner,
                settingsStore,
                journal,
                audit,
                sandbox.TimeProvider,
                name => edgeEnv.TryGetValue(name, out var v) ? v : null,
                localAppDataDirectory: Path.Combine(sandbox.RootDirectory, "wg-local"),
                environmentSubKey: testSubKey,
                broadcastEnvironmentChange: false);
            Assert.True((await inspectorWithWinGet.BootstrapWithWinGetAsync(TerminalWinGetBootstrapTarget.WindowsTerminal, cancellationToken: ct)).IsFailure);
            wingetReturnsFailure = true;
            Assert.True((await inspectorWithWinGet.BootstrapWithWinGetAsync(TerminalWinGetBootstrapTarget.WindowsTerminal, cancellationToken: ct)).IsFailure);
            Assert.Null(TerminalInfraInspector.ResolveAllowlistedWinGetPackageId((TerminalWinGetBootstrapTarget)42));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(testSubKey, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public async Task UpdateCoordinatorAndDetachedLauncherHandleGlobalScopeErrorPathsAndValidation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new IsolatedWinRackSandbox();
        var paths = sandbox.CreatePathProvider(allowCustomHome: true);
        paths.EnsureDirectoriesExist();

        var lockManager = new FileCrossProcessLockManager(paths, ProcessRole.Gui, sandbox.TimeProvider);
        var journal = new FileChangeJournal(paths, AtomicFileWriter.Default, sandbox.TimeProvider, lockManager: lockManager);
        var settingsStore = new WinRackSettingsStore(paths, lockManager, AtomicFileWriter.Default, journal, sandbox.TimeProvider);
        var audit = new JsonlAuditLogWriter(paths, ProcessRole.Gui, sandbox.TimeProvider);

        var userRoot = Path.Combine(sandbox.RootDirectory, "scoop-u");
        var globalRoot = Path.Combine(sandbox.RootDirectory, "scoop-g");
        var scoopBin = Path.Combine(userRoot, "apps", "scoop", "current", "bin");
        var globalWinRackExe = Path.Combine(globalRoot, "apps", "winrack", "current", "WinRack.App.exe");
        Directory.CreateDirectory(scoopBin);
        Directory.CreateDirectory(Path.GetDirectoryName(globalWinRackExe)!);
        await File.WriteAllTextAsync(globalWinRackExe, "stub", Utf8NoBom, ct);

        var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["SCOOP"] = userRoot,
            ["SCOOP_GLOBAL"] = globalRoot,
        };
        var scoopResolver = new ScoopPathResolver(name => env.TryGetValue(name, out var v) ? v : null, sandbox.UserProfileDirectory, sandbox.RootDirectory);

        // 1. DetachedSelfUpdateLauncher edge cases: UNC path, missing scoop.ps1, missing powershell.exe, GlobalScope + -Relaunch args.
        var launcher = new DetachedSelfUpdateLauncher(
            scoopResolver,
            settingsStore,
            AtomicFileWriter.Default,
            audit,
            sandbox.TimeProvider,
            tempDirectory: Path.Combine(sandbox.RootDirectory, "tmp-upd"));

        var uncElig = await launcher.CheckEligibilityAsync(@"\\server\share\WinRack.App.exe", ct);
        Assert.True(uncElig.TryGetSuccess(out var uncRes));
        Assert.False(uncRes.IsEligible);

        // Missing scoop.ps1 -> ineligible.
        var missingScoopElig = await launcher.CheckEligibilityAsync(globalWinRackExe, ct);
        Assert.True(missingScoopElig.TryGetSuccess(out var missScoopRes));
        Assert.False(missScoopRes.IsEligible);

        // Create scoop.ps1 -> missing Windows PowerShell 5.1 -> ineligible.
        await File.WriteAllTextAsync(Path.Combine(scoopBin, "scoop.ps1"), "# stub\n", Utf8NoBom, ct);
        var noPsLauncher = new DetachedSelfUpdateLauncher(
            scoopResolver,
            settingsStore,
            windowsPowerShellResolver: static () => null);
        var noPsElig = await noPsLauncher.CheckEligibilityAsync(globalWinRackExe, ct);
        Assert.True(noPsElig.TryGetSuccess(out var noPsRes));
        Assert.False(noPsRes.IsEligible);

        // Global scope launch passes both -GlobalScope and -Relaunch, clamps timeout, and returns eligibility.
        ProcessStartInfo? capturedGlobalPsi = null;
        var globalLauncher = new DetachedSelfUpdateLauncher(
            scoopResolver,
            settingsStore,
            AtomicFileWriter.Default,
            audit,
            sandbox.TimeProvider,
            tempDirectory: Path.Combine(sandbox.RootDirectory, "tmp-upd"),
            detachedProcessStarter: psi =>
            {
                capturedGlobalPsi = psi;
                return WinRackResult.Ok<int?>(4242);
            });

        var globalLaunchRes = await globalLauncher.LaunchDetachedSelfUpdateAsync(
            new DetachedSelfUpdateOptions(
                ParentProcessId: 1234,
                WaitForParentTimeoutSeconds: 999,
                RelaunchAfterUpdate: true,
                CurrentExecutablePath: globalWinRackExe),
            ct);
        Assert.True(globalLaunchRes.TryGetSuccess(out var globalLaunched));
        Assert.Equal(4242, globalLaunched.UpdaterProcessId);
        Assert.NotNull(capturedGlobalPsi);
        Assert.Contains("-GlobalScope", capturedGlobalPsi.ArgumentList);
        Assert.Contains("-Relaunch", capturedGlobalPsi.ArgumentList);
        Assert.Contains("60", capturedGlobalPsi.ArgumentList);

        // Ineligible launch fails validation cleanly.
        var ineligibleLaunch = await globalLauncher.LaunchDetachedSelfUpdateAsync(
            new DetachedSelfUpdateOptions(ParentProcessId: 1234, CurrentExecutablePath: Path.Combine(sandbox.RootDirectory, "other.exe")),
            ct);
        Assert.True(ineligibleLaunch.TryGetFailure(out var ineligFail));
        Assert.Equal(WinRackErrorCode.ValidationFailed, ineligFail.Code);

        // 2. AppUpdateCoordinator edge cases: empty/invalid batch, failed idle updates, failed/non-zero coordinated update.
        var inspector = new RunningAppProcessInspector(scoopResolver, settingsStore, processEnumerator: static () => []);
        var execExitCode = 1;
        var execFails = false;
        var flexExecutor = new FlexibleScoopExecutor(_ => execFails
            ? WinRackResult.Fail<ScoopCommandExecutionResult>(WinRackErrorCode.LockBusy, "locked")
            : WinRackResult.Ok(new ScoopCommandExecutionResult(execExitCode, string.Empty, "err", TimeSpan.FromMilliseconds(5))));
        var freshEnv = new StaticFreshEnvironmentProvider(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

        var coordinator = new AppUpdateCoordinator(
            inspector,
            scoopResolver,
            flexExecutor,
            freshEnv,
            settingsStore,
            audit,
            sandbox.TimeProvider);

        var emptyPlan = await coordinator.AnalyzeUpdateBatchAsync(["", "   "], ct);
        Assert.True(emptyPlan.TryGetSuccess(out var ep));
        Assert.Empty(ep.ReadyToUpdateApps);
        Assert.False(ep.ContainsWinRackSelf);

        var invalidPlan = await coordinator.AnalyzeUpdateBatchAsync(["bad app name!"], ct);
        Assert.True(invalidPlan.TryGetFailure(out var invalidPlanFail));
        Assert.Equal(WinRackErrorCode.ValidationFailed, invalidPlanFail.Code);

        // Idle updates capture both invalid names, non-zero exit codes, and executor failures cleanly.
        var idleNonZero = await coordinator.ExecuteIdleUpdatesAsync(["", "bad app!", "demoapp"], cancellationToken: ct);
        Assert.True(idleNonZero.TryGetSuccess(out var idleNzRes));
        Assert.Empty(idleNzRes.SucceededApps);
        Assert.Equal(2, idleNzRes.FailedApps.Count);

        execFails = true;
        var idleExecFail = await coordinator.ExecuteIdleUpdatesAsync(["demoapp"], cancellationToken: ct);
        Assert.True(idleExecFail.TryGetSuccess(out var idleEfRes));
        Assert.Equal(WinRackErrorCode.LockBusy, idleEfRes.FailedApps["demoapp"].Code);

        // Coordinated update invalid name, executor failure, and non-zero exit code.
        Assert.True((await coordinator.CoordinateOccupiedAppUpdateAsync(new OccupiedAppUpdateRequest("bad name!"), cancellationToken: ct)).IsFailure);

        var coordExecFail = await coordinator.CoordinateOccupiedAppUpdateAsync(new OccupiedAppUpdateRequest("demoapp"), cancellationToken: ct);
        Assert.True(coordExecFail.TryGetSuccess(out var cef));
        Assert.False(cef.UpdateSucceeded);
        Assert.NotNull(cef.Failure);
        Assert.Equal(WinRackErrorCode.LockBusy, cef.Failure.Value.Code);

        execFails = false;
        var coordNonZero = await coordinator.CoordinateOccupiedAppUpdateAsync(new OccupiedAppUpdateRequest("demoapp"), cancellationToken: ct);
        Assert.True(coordNonZero.TryGetSuccess(out var cnz));
        Assert.False(cnz.UpdateSucceeded);
        Assert.NotNull(cnz.Failure);
        Assert.Equal(WinRackErrorCode.GeneralError, cnz.Failure.Value.Code);
    }

    private sealed class FlexibleProcessRunner(Func<ProcessExecutionRequest, WinRackResult<ProcessExecutionResult>> handler) : IProcessRunner
    {
        public ValueTask<WinRackResult<ProcessExecutionResult>> RunAsync(
            ProcessExecutionRequest request,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(handler(request));
    }

    private sealed class FlexibleScoopExecutor(Func<IReadOnlyList<string>, WinRackResult<ScoopCommandExecutionResult>> handler) : IScoopCommandExecutor
    {
        public ValueTask<WinRackResult<ScoopCommandExecutionResult>> ExecuteAsync(
            IReadOnlyList<string> scoopArguments,
            ScoopCommandExecutionOptions? options = null,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(handler(scoopArguments));
    }

    private sealed class DelegateProcessRunner(Func<ProcessExecutionRequest, ProcessExecutionResult> handler) : IProcessRunner
    {
        public ValueTask<WinRackResult<ProcessExecutionResult>> RunAsync(
            ProcessExecutionRequest request,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(handler(request)));
    }

    private sealed class RecordingScoopExecutor(Action<IReadOnlyList<string>> onExecute) : IScoopCommandExecutor
    {
        public ValueTask<WinRackResult<ScoopCommandExecutionResult>> ExecuteAsync(
            IReadOnlyList<string> scoopArguments,
            ScoopCommandExecutionOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            onExecute(scoopArguments);
            return ValueTask.FromResult(WinRackResult.Ok(
                new ScoopCommandExecutionResult(0, "OK", string.Empty, TimeSpan.FromMilliseconds(5))));
        }
    }

    private sealed class StaticFreshEnvironmentProvider(IReadOnlyDictionary<string, string> env) : IFreshEnvironmentProvider
    {
        public IReadOnlyDictionary<string, string> GetFreshEnvironment() => env;

        public IReadOnlyDictionary<string, string?> BuildChildEnvironmentOverrides()
            => env.ToDictionary(static kv => kv.Key, static kv => (string?)kv.Value, StringComparer.OrdinalIgnoreCase);
    }
}
