using System.Collections.Frozen;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using ChonkyBird.WinRack.Cli.Commands;
using ChonkyBird.WinRack.Cli.Output;
using ChonkyBird.WinRack.Cli.Tests.Infrastructure;
using ChonkyBird.WinRack.Core.DependencyInjection;
using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Launcher.Interop;
using ChonkyBird.WinRack.Core.Launcher.Models;
using ChonkyBird.WinRack.Core.Launcher.Registry;
using ChonkyBird.WinRack.Core.Launcher.Services;
using ChonkyBird.WinRack.Core.Orchestration.Security;
using ChonkyBird.WinRack.Core.Scoop.Execution;
using ChonkyBird.WinRack.Core.Scoop.Paths;
using ChonkyBird.WinRack.Core.Vfox.Paths;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ChonkyBird.WinRack.Cli.Tests;

public sealed class AllCliCommandsEndToEndTests
{
    private static readonly UTF8Encoding s_utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    [Fact]
    public async Task SummaryAndDoctorAreStrictlyReadOnlyHonoringSixHundredTokenBudgetAndExportZip()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new CliProcessFixture();
        var setup = await SandboxWorkspace.CreateAsync(fixture.SandboxRoot, ct);

        // 1. Healthy summary & doctor via real winrack.exe process.
        var summaryRes = await fixture.RunAsync(["summary", "--json"], cancellationToken: ct);
        Assert.Equal(CliExitCodes.Success, summaryRes.ExitCode);
        Assert.False(CliProcessFixture.HasUtf8Bom(summaryRes.StandardOutputBytes));
        Assert.Empty(summaryRes.StandardErrorBytes);

        var summaryJson = summaryRes.StandardOutput.Trim();
        Assert.True(CliTokenBudget.EstimateTokens(summaryJson) <= CliTokenBudget.SummaryMaxTokens);
        var summaryEnv = JsonSerializer.Deserialize(summaryJson, CliJsonContext.Default.CliJsonEnvelopeSummaryData);
        Assert.NotNull(summaryEnv?.Data);
        Assert.True(summaryEnv.Ok);
        Assert.False(summaryEnv.Truncated);
        Assert.Equal("summary", summaryEnv.Command);
        Assert.True(summaryEnv.Data.ScoopDetected);
        Assert.True(summaryEnv.Data.InstalledAppCount >= 2);
        Assert.True(summaryEnv.Data.BucketCount >= 2);
        Assert.Equal(3, summaryEnv.Data.ShortcutCount);

        var summaryHuman = await fixture.RunAsync(["summary"], cancellationToken: ct);
        Assert.Equal(CliExitCodes.Success, summaryHuman.ExitCode);
        Assert.Contains("WinRack Summary", summaryHuman.StandardOutput, StringComparison.Ordinal);

        // 2. Doctor --export writes sanitized ZIP without modifying corrupt settings or corrupt shortcuts.
        const string corruptJson = "{corrupted-json-payload";
        await File.WriteAllTextAsync(setup.PathProvider.SettingsFilePath, corruptJson, s_utf8NoBom, ct);
        await File.WriteAllTextAsync(setup.PathProvider.ShortcutsFilePath, corruptJson, s_utf8NoBom, ct);

        var exportZipPath = Path.Combine(fixture.SandboxRoot, "exports", "diag-bundle.zip");
        var doctorRes = await fixture.RunAsync(
            ["doctor", "--export", exportZipPath, "--json"],
            cancellationToken: ct);

        Assert.Equal(CliExitCodes.Success, doctorRes.ExitCode);
        Assert.False(CliProcessFixture.HasUtf8Bom(doctorRes.StandardOutputBytes));
        var doctorEnv = JsonSerializer.Deserialize(doctorRes.StandardOutput.Trim(), CliJsonContext.Default.CliJsonEnvelopeDoctorData);
        Assert.NotNull(doctorEnv?.Data);
        Assert.True(doctorEnv.Ok);
        Assert.False(doctorEnv.Data.Healthy);
        Assert.Equal("corrupted", doctorEnv.Data.SettingsStatus);
        Assert.Equal("corrupted", doctorEnv.Data.ShortcutsStatus);
        Assert.Equal(Path.GetFullPath(exportZipPath), doctorEnv.Data.ExportPath);
        Assert.NotNull(doctorEnv.Data.ExportSummary);
        Assert.True(File.Exists(exportZipPath));

        // Corrupt files MUST stay byte-identical and zero `.corrupt-*.bak` recovery files may be written.
        Assert.Equal(corruptJson, await File.ReadAllTextAsync(setup.PathProvider.SettingsFilePath, ct));
        Assert.Equal(corruptJson, await File.ReadAllTextAsync(setup.PathProvider.ShortcutsFilePath, ct));
        Assert.Empty(Directory.EnumerateFiles(setup.PathProvider.DataRoot, "*.corrupt-*.bak"));
        AssertSupportBundleArchiveSanitized(exportZipPath, SandboxWorkspace.SecretProxyToken);

        // Summary and `doctor --no-cache` must also leave corrupt files untouched on L0 read-only probe.
        var corruptDoctorNoCache = await fixture.RunAsync(["doctor", "--no-cache", "--json"], cancellationToken: ct);
        Assert.Equal(CliExitCodes.Success, corruptDoctorNoCache.ExitCode);

        var corruptSummaryRes = await fixture.RunAsync(["summary", "--json"], cancellationToken: ct);
        Assert.Equal(CliExitCodes.Success, corruptSummaryRes.ExitCode);
        Assert.Equal(corruptJson, await File.ReadAllTextAsync(setup.PathProvider.SettingsFilePath, ct));
        Assert.Empty(Directory.EnumerateFiles(setup.PathProvider.DataRoot, "*.corrupt-*.bak"));

        // Invalid doctor --export destinations (existing directory and UNC path) return ValidationFailed (exit 2).
        Assert.Equal(CliExitCodes.InvalidArguments, (await fixture.RunAsync(["doctor", "--export", fixture.SandboxRoot, "--json"], cancellationToken: ct)).ExitCode);
        Assert.Equal(CliExitCodes.InvalidArguments, (await fixture.RunAsync(["doctor", "--export", @"\\unc\share\diag.zip", "--json"], cancellationToken: ct)).ExitCode);

        // Extreme DataRoot length (> 2,400 chars) shrinks cleanly within <= 600 tokens with Truncated=true.
        await using var extremeProvider = setup.BuildInProcessProvider(
            out var extremeStdout,
            out var extremeStderr,
            new IsolatedUserPathRegistrarStub(setup.PathProvider.RunDirectory),
            new IsolatedContextMenuRegistrarStub(),
            currentExecutablePath: null,
            defaultDownloadsProvider: null,
            pathProviderOverride: new ExtremeDataRootPathProvider(setup.PathProvider));
        var extremeExit = await Program.RunAsync(["summary", "--json"], extremeStdout, extremeStderr, extremeProvider, applyThreadCulture: false, cancellationToken: ct);
        Assert.Equal(CliExitCodes.Success, extremeExit);
        var extremeJson = extremeStdout.ToString().Trim();
        Assert.True(CliTokenBudget.EstimateTokens(extremeJson) <= CliTokenBudget.SummaryMaxTokens);
        Assert.True(JsonSerializer.Deserialize(extremeJson, CliJsonContext.Default.CliJsonEnvelopeSummaryData)?.Truncated);
    }

    [Fact]
    public async Task FindSearchesAllScopesRebuildsCacheOnNoCacheAndEnforcesTwoThousandTokenBudget()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new CliProcessFixture();
        var setup = await SandboxWorkspace.CreateAsync(fixture.SandboxRoot, ct);

        // Populate 60 verbose catalog entries so `--limit 60` triggers the 2,000-token cap and sets truncated=true.
        var longDesc = new string('d', 180) + "searchabletoken";
        for (var i = 0; i < 60; i++)
        {
            var pkgName = string.Create(CultureInfo.InvariantCulture, $"verbose-pkg-{i:D2}");
            var manifestPath = Path.Combine(setup.MainBucketDir, "bucket", $"{pkgName}.json");
            await File.WriteAllTextAsync(
                manifestPath,
                $$"""{"version":"1.0.{{i}}","description":"{{longDesc}}","homepage":"https://example.org/{{pkgName}}"}""",
                s_utf8NoBom,
                ct);
        }

        // First query forces cache build and verifies budget truncation under 2,000 tokens.
        var findBudgetRes = await fixture.RunAsync(
            ["find", "searchabletoken", "--scope", "apps", "--limit", "60", "--no-cache", "--json"],
            cancellationToken: ct);
        Assert.Equal(CliExitCodes.Success, findBudgetRes.ExitCode);
        Assert.False(CliProcessFixture.HasUtf8Bom(findBudgetRes.StandardOutputBytes));

        var budgetJson = findBudgetRes.StandardOutput.Trim();
        Assert.True(CliTokenBudget.EstimateTokens(budgetJson) <= CliTokenBudget.FindMaxTokens);
        var budgetEnv = JsonSerializer.Deserialize(budgetJson, CliJsonContext.Default.CliJsonEnvelopeFindData);
        Assert.NotNull(budgetEnv?.Data);
        Assert.True(budgetEnv.Ok);
        Assert.True(budgetEnv.Truncated);
        Assert.Equal(60, budgetEnv.Data.TotalMatches);
        Assert.True(budgetEnv.Data.Items.Count < 60);
        Assert.True(File.Exists(setup.PathProvider.CatalogIndexFilePath));

        // Scope=all finds installed apps, catalog apps, and registered shortcuts without premature truncation.
        var findAllRes = await fixture.RunAsync(["find", "demo", "--scope=all", "--json"], cancellationToken: ct);
        Assert.Equal(CliExitCodes.Success, findAllRes.ExitCode);
        var findAllEnv = JsonSerializer.Deserialize(findAllRes.StandardOutput.Trim(), CliJsonContext.Default.CliJsonEnvelopeFindData);
        Assert.NotNull(findAllEnv?.Data);
        Assert.False(findAllEnv.Truncated);
        Assert.Contains(findAllEnv.Data.Items, static item => item.Kind == "app" && item.Name == "demo");
        Assert.Contains(findAllEnv.Data.Items, static item => item.Kind == "installed" && item.Name == "demo");
        Assert.Contains(findAllEnv.Data.Items, static item => item.Kind == "run" && item.Name == "demo");

        // Oversized `--query` alone (6,500 chars) still trims within the <= 2,000-token envelope budget.
        var hugeQueryRes = await fixture.RunAsync(["find", new string('q', 6500), "--scope", "apps", "--json"], cancellationToken: ct);
        Assert.Equal(CliExitCodes.Success, hugeQueryRes.ExitCode);
        Assert.True(CliTokenBudget.EstimateTokens(hugeQueryRes.StandardOutput.Trim()) <= CliTokenBudget.FindMaxTokens);
        var hugeQueryEnv = JsonSerializer.Deserialize(hugeQueryRes.StandardOutput.Trim(), CliJsonContext.Default.CliJsonEnvelopeFindData);
        Assert.NotNull(hugeQueryEnv?.Data);
        Assert.True(hugeQueryEnv.Truncated);

        // Scope=run filters solely shortcut entries, human rendering works cleanly, invalid flags fail with exit 2.
        var findRunHuman = await fixture.RunAsync(["find", "demo", "--scope", "run"], cancellationToken: ct);
        Assert.Equal(CliExitCodes.Success, findRunHuman.ExitCode);
        Assert.Contains("[run] demo", findRunHuman.StandardOutput, StringComparison.Ordinal);

        var badScopeRes = await fixture.RunAsync(["find", "demo", "--scope", "bogus", "--json"], cancellationToken: ct);
        Assert.Equal(CliExitCodes.InvalidArguments, badScopeRes.ExitCode);
    }

    [Fact]
    public async Task LaunchLaunchesRegisteredAliasWithFreshEnvironmentAndRejectsUnknownAlias()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new CliProcessFixture();
        var setup = await SandboxWorkspace.CreateAsync(fixture.SandboxRoot, ct);

        var launchRes = await fixture.RunAsync(["launch", setup.PrimaryAliasId, "--json"], cancellationToken: ct);
        Assert.Equal(CliExitCodes.Success, launchRes.ExitCode);
        var launchEnv = JsonSerializer.Deserialize(launchRes.StandardOutput.Trim(), CliJsonContext.Default.CliJsonEnvelopeLaunchData);
        Assert.NotNull(launchEnv?.Data);
        Assert.True(launchEnv.Ok);
        Assert.Equal(setup.PrimaryAliasId, launchEnv.Data.AliasId);
        Assert.Equal("demo", launchEnv.Data.Alias);
        Assert.True(launchEnv.Data.UsedFreshEnvironment);
        Assert.NotNull(launchEnv.Data.ProcessId);

        var missingLaunchRes = await fixture.RunAsync(["launch", "nonexistent-id", "--json"], cancellationToken: ct);
        Assert.Equal(CliExitCodes.InvalidArguments, missingLaunchRes.ExitCode);
    }

    [Fact]
    public async Task AppCommandsEnforceHeadlessSecurityBoundariesRunOfficialOpsAndCleanupShortcuts()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new CliProcessFixture();
        var setup = await SandboxWorkspace.CreateAsync(fixture.SandboxRoot, ct);

        // 1. Runtime install intercepted -> SDK_MANAGED_BY_VFOX (exit 3) without touching Scoop.
        var runtimeInstall = await fixture.RunAsync(["app", "install", "openjdk", "--json"], cancellationToken: ct);
        Assert.Equal(CliExitCodes.PolicyOrGuiRequired, runtimeInstall.ExitCode);
        var runtimeEnv = JsonSerializer.Deserialize(runtimeInstall.StandardOutput.Trim(), CliJsonContext.Default.CliErrorEnvelope);
        Assert.Equal(WinRackErrorCode.SdkManagedByVfox, runtimeEnv?.Error.Code);

        // 2. Third-party bucket, tampered official origin, forbidden L3 flags, and `app bucket add` -> exit 3 (REQUIRES_INTERACTIVE_GUI).
        string[][] l3Cases =
        [
            ["app", "install", "custom/evilapp", "--json"],
            ["app", "install", "evilapp", "--json"],
            ["app", "install", "extras/tampered", "--json"],
            ["app", "install", "main/demo", "-g", "--json"],
            ["app", "install", "main/demo", "-s", "--json"],
            ["app", "update", "-g", "--json"],
            ["app", "uninstall", "demo", "-p", "--json"],
            ["app", "bucket", "add", "extras", "--json"],
        ];

        foreach (var l3Args in l3Cases)
        {
            var l3Res = await fixture.RunAsync(l3Args, cancellationToken: ct);
            Assert.Equal(CliExitCodes.PolicyOrGuiRequired, l3Res.ExitCode);
            var l3Env = JsonSerializer.Deserialize(l3Res.StandardOutput.Trim(), CliJsonContext.Default.CliErrorEnvelope);
            Assert.Equal(WinRackErrorCode.RequiresInteractiveGui, l3Env?.Error.Code);
        }

        Assert.False(File.Exists(setup.ScoopCallsLogPath));

        // 3. Verified official `main/demo` install -> exit 0, invokes sandbox scoop.ps1 cleanly.
        var officialInstall = await fixture.RunAsync(["app", "install", "demo", "--json"], cancellationToken: ct);
        Assert.Equal(CliExitCodes.Success, officialInstall.ExitCode);
        var installEnv = JsonSerializer.Deserialize(officialInstall.StandardOutput.Trim(), CliJsonContext.Default.CliJsonEnvelopeAppOperationData);
        Assert.NotNull(installEnv?.Data);
        Assert.Equal("install", installEnv.Data.Action);
        Assert.Equal("main/demo", installEnv.Data.Package);
        Assert.Equal("main", installEnv.Data.VerifiedBucket);

        var scoopLog = await File.ReadAllTextAsync(setup.ScoopCallsLogPath, ct);
        Assert.Contains("install main/demo", scoopLog, StringComparison.Ordinal);

        // 4. `app update` on runtime package is permitted cleanly (exit 0).
        var updateRuntime = await fixture.RunAsync(["app", "update", "openjdk", "--json"], cancellationToken: ct);
        Assert.Equal(CliExitCodes.Success, updateRuntime.ExitCode);

        // 5. `app uninstall openjdk` removes ONLY User-scoped ScoopManaged shortcut (`openjdkcli`) and preserves Global-scoped (`openjdkglobal`).
        var existingShortcutsDoc = JsonSerializer.Deserialize(
            await File.ReadAllBytesAsync(setup.PathProvider.ShortcutsFilePath, ct),
            LauncherJsonContext.Default.ShortcutsDocument)!;
        var globalAliasId = Guid.NewGuid().ToString("N");
        var globalLinkPath = Path.Combine(setup.PathProvider.RunDirectory, "openjdkglobal.lnk");
        Assert.True(new NativeShortcutFileService(AtomicFileWriter.Default).CreateOrUpdateShortcut(
            globalLinkPath,
            ShortcutTargetKind.Executable,
            setup.OpenJdkTargetExePath,
            null,
            setup.SandboxRoot).IsSuccess);
        var updatedDoc = existingShortcutsDoc with
        {
            Items =
            [
                .. existingShortcutsDoc.Items,
                new ShortcutEntry(
                    globalAliasId,
                    "openjdkglobal",
                    ShortcutOwner.ScoopManaged,
                    ShortcutScoopScope.Global,
                    "openjdk",
                    ShortcutTargetKind.Executable,
                    setup.OpenJdkTargetExePath,
                    null,
                    setup.SandboxRoot,
                    null,
                    new DateTimeOffset(2026, 12, 9, 0, 0, 0, TimeSpan.Zero)),
            ],
        };
        await File.WriteAllBytesAsync(
            setup.PathProvider.ShortcutsFilePath,
            JsonSerializer.SerializeToUtf8Bytes(updatedDoc, LauncherJsonContext.Default.ShortcutsDocument),
            ct);

        var uninstallRuntime = await fixture.RunAsync(["app", "uninstall", "openjdk", "--json"], cancellationToken: ct);
        Assert.Equal(CliExitCodes.Success, uninstallRuntime.ExitCode);
        var uninstallEnv = JsonSerializer.Deserialize(uninstallRuntime.StandardOutput.Trim(), CliJsonContext.Default.CliJsonEnvelopeAppOperationData);
        Assert.NotNull(uninstallEnv?.Data);
        Assert.Contains("openjdkcli", uninstallEnv.Data.RemovedShortcuts);
        Assert.DoesNotContain("openjdkglobal", uninstallEnv.Data.RemovedShortcuts);
        Assert.False(File.Exists(Path.Combine(setup.PathProvider.RunDirectory, "openjdkcli.lnk")));
        Assert.True(File.Exists(globalLinkPath));
        var postUninstallDoc = JsonSerializer.Deserialize(
            await File.ReadAllBytesAsync(setup.PathProvider.ShortcutsFilePath, ct),
            LauncherJsonContext.Default.ShortcutsDocument)!;
        Assert.Contains(postUninstallDoc.Items, e => e.AliasId == globalAliasId && e.ScoopScope == ShortcutScoopScope.Global);
    }

    [Fact]
    public async Task RunAndJournalRealProcessCommandsValidateAmbiguityReconcileAndLockContention()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new CliProcessFixture();
        var setup = await SandboxWorkspace.CreateAsync(fixture.SandboxRoot, ct);

        // 1. Arbitrary local add & --target flag rejected under L3 (exit 3).
        var arbitraryPosRes = await fixture.RunAsync(
            ["run", "add", Path.Combine(Environment.SystemDirectory, "cmd.exe"), "--alias", "cmdx", "--json"],
            cancellationToken: ct);
        Assert.Equal(CliExitCodes.PolicyOrGuiRequired, arbitraryPosRes.ExitCode);
        Assert.Equal(
            WinRackErrorCode.RequiresInteractiveGui,
            JsonSerializer.Deserialize(arbitraryPosRes.StandardOutput.Trim(), CliJsonContext.Default.CliErrorEnvelope)?.Error.Code);

        var arbitraryFlagRes = await fixture.RunAsync(
            ["run", "add", "--target", "https://example.com", "--alias", "site", "--json"],
            cancellationToken: ct);
        Assert.Equal(CliExitCodes.PolicyOrGuiRequired, arbitraryFlagRes.ExitCode);

        var colonTargetFlagRes = await fixture.RunAsync(
            ["run", "add", "--target:https://example.com", "--alias", "site2", "--json"],
            cancellationToken: ct);
        Assert.Equal(CliExitCodes.PolicyOrGuiRequired, colonTargetFlagRes.ExitCode);

        // Dash-prefixed values rejected cleanly in both `--flag -val` and `--flag=-val` forms.
        Assert.Equal(CliExitCodes.InvalidArguments, (await fixture.RunAsync(["run", "add", "--scoop", "multiapp", "--alias", "-bad", "--json"], cancellationToken: ct)).ExitCode);
        Assert.Equal(CliExitCodes.InvalidArguments, (await fixture.RunAsync(["run", "add", "--scoop", "multiapp", "--alias=-bad", "--json"], cancellationToken: ct)).ExitCode);

        // Non-executable `--exe` (`manifest.json`) and escaping junction (`bin/escape/evil.exe`) are rejected, while `bin/app..v2.exe` is permitted.
        Assert.Equal(CliExitCodes.InvalidArguments, (await fixture.RunAsync(["run", "add", "--scoop", "multiapp", "--alias", "badext", "--exe", "manifest.json", "--json"], cancellationToken: ct)).ExitCode);
        Assert.Equal(CliExitCodes.InvalidArguments, (await fixture.RunAsync(["run", "add", "--scoop", "multiapp", "--alias", "escapealias", "--exe", "bin/escape/evil.exe", "--json"], cancellationToken: ct)).ExitCode);

        var dotDotFileRes = await fixture.RunAsync(
            ["run", "add", "--scoop", "multiapp", "--alias", "dotdotfile", "--exe", "bin/app..v2.exe", "--json"],
            cancellationToken: ct);
        Assert.Equal(CliExitCodes.Success, dotDotFileRes.ExitCode);
        var dotDotEnv = JsonSerializer.Deserialize(dotDotFileRes.StandardOutput.Trim(), CliJsonContext.Default.CliJsonEnvelopeRunAddData);
        Assert.NotNull(dotDotEnv?.Data);
        Assert.Equal(CliExitCodes.Success, (await fixture.RunAsync(["run", "remove", dotDotEnv.Data.Entry.AliasId, "--json"], cancellationToken: ct)).ExitCode);

        // 2. Multi-executable Scoop app without --exe returns AMBIGUOUS_EXECUTABLE_CANDIDATE (exit 2); specifying --exe succeeds (exit 0).
        var ambiguousRes = await fixture.RunAsync(
            ["run", "add", "--scoop", "multiapp", "--alias", "mtool", "--json"],
            cancellationToken: ct);
        Assert.Equal(CliExitCodes.InvalidArguments, ambiguousRes.ExitCode);
        var ambiguousEnv = JsonSerializer.Deserialize(ambiguousRes.StandardOutput.Trim(), CliJsonContext.Default.CliErrorEnvelope);
        Assert.Equal(WinRackErrorCode.AmbiguousExecutableCandidate, ambiguousEnv?.Error.Code);

        var addWithExeRes = await fixture.RunAsync(
            ["run", "add", "--scoop", "multiapp", "--alias", "mtool", "--exe", "bin/tool2.exe", "--json"],
            cancellationToken: ct);
        Assert.Equal(CliExitCodes.Success, addWithExeRes.ExitCode);
        var addEnv = JsonSerializer.Deserialize(addWithExeRes.StandardOutput.Trim(), CliJsonContext.Default.CliJsonEnvelopeRunAddData);
        Assert.NotNull(addEnv?.Data);
        Assert.Equal("mtool", addEnv.Data.Entry.Alias);
        Assert.Equal("ScoopManaged", addEnv.Data.Entry.Owner);
        var addedAliasId = addEnv.Data.Entry.AliasId;

        // 3. Remove UserCustom fails (exit 3), remove ScoopManaged succeeds (exit 0).
        var removeUserRes = await fixture.RunAsync(["run", "remove", setup.UserCustomAliasId, "--json"], cancellationToken: ct);
        Assert.Equal(CliExitCodes.PolicyOrGuiRequired, removeUserRes.ExitCode);

        var removeScoopRes = await fixture.RunAsync(["run", "remove", addedAliasId, "--json"], cancellationToken: ct);
        Assert.Equal(CliExitCodes.Success, removeScoopRes.ExitCode);

        // 4. Delete backing exe for ScoopManaged `openjdkcli` & UserCustom `myuser` -> reconcile prunes ONLY ScoopManaged and preserves UserCustom!
        File.Delete(setup.OpenJdkTargetExePath);
        File.Delete(setup.UserCustomTargetExePath);
        var reconcileRes = await fixture.RunAsync(["run", "reconcile", "--json"], cancellationToken: ct);
        Assert.Equal(CliExitCodes.Success, reconcileRes.ExitCode);
        var reconcileEnv = JsonSerializer.Deserialize(reconcileRes.StandardOutput.Trim(), CliJsonContext.Default.CliJsonEnvelopeRunReconcileData);
        Assert.NotNull(reconcileEnv?.Data);
        Assert.Equal(1, reconcileEnv.Data.RemovedCount);
        Assert.Contains("openjdkcli", reconcileEnv.Data.RemovedAliases);
        Assert.Equal(1, reconcileEnv.Data.PreservedBrokenUserCount);

        // 5. Real cross-process LockDomain.Launcher contention -> exit code 4 with lockHolder PID!
        var guiLockManager = new FileCrossProcessLockManager(setup.PathProvider, ProcessRole.Gui);
        var heldLeaseRes = await guiLockManager.AcquireAsync(LockDomain.Launcher, "gui.reconcile-hold", TimeSpan.FromSeconds(5), ct);
        Assert.True(heldLeaseRes.TryGetSuccess(out var heldLease));
        await using (heldLease)
        {
            var contendedRes = await fixture.RunAsync(["run", "reconcile", "--json"], cancellationToken: ct);
            Assert.Equal(CliExitCodes.LockBusy, contendedRes.ExitCode);
            var lockEnv = JsonSerializer.Deserialize(contendedRes.StandardOutput.Trim(), CliJsonContext.Default.CliErrorEnvelope);
            Assert.NotNull(lockEnv?.Error.LockHolder);
            Assert.Equal(WinRackErrorCode.LockBusy, lockEnv.Error.Code);
            Assert.Equal(Environment.ProcessId, lockEnv.Error.LockHolder.Pid);
            Assert.Equal("gui", lockEnv.Error.LockHolder.Role);
        }

        // 6. Journal list --limit 1 returns newest snapshot with truncated=true; journal rollback returns L3 exit 3.
        await setup.WriteSampleSnapshotsAsync(ct);
        var journalListRes = await fixture.RunAsync(["journal", "list", "--limit", "1", "--json"], cancellationToken: ct);
        Assert.Equal(CliExitCodes.Success, journalListRes.ExitCode);
        var journalEnv = JsonSerializer.Deserialize(journalListRes.StandardOutput.Trim(), CliJsonContext.Default.CliJsonEnvelopeJournalListData);
        Assert.NotNull(journalEnv?.Data);
        Assert.True(journalEnv.Truncated);
        Assert.Equal(2, journalEnv.Data.TotalCount);
        Assert.Single(journalEnv.Data.Snapshots);

        var journalRollbackRes = await fixture.RunAsync(["journal", "rollback", "snap-001", "--json"], cancellationToken: ct);
        Assert.Equal(CliExitCodes.PolicyOrGuiRequired, journalRollbackRes.ExitCode);

        // 7. Real process sdk L2/L3 boundary checks (host-independent of whether vfox is installed globally on developer PATH).
        Assert.Equal(CliExitCodes.PolicyOrGuiRequired, (await fixture.RunAsync(["sdk", "link", "java@21", fixture.SandboxRoot, "--json"], cancellationToken: ct)).ExitCode);
        Assert.Equal(CliExitCodes.InvalidArguments, (await fixture.RunAsync(["sdk", "install", "nodejs@latest", "--json"], cancellationToken: ct)).ExitCode);
        Assert.Equal(CliExitCodes.InvalidArguments, (await fixture.RunAsync(["sdk", "export-toml", "--merge", "--overwrite", "--json"], cancellationToken: ct)).ExitCode);
        var realSdkList = await fixture.RunAsync(["sdk", "list", "--json"], cancellationToken: ct);
        Assert.True(realSdkList.ExitCode is CliExitCodes.Success or CliExitCodes.GeneralFailure);
    }

    [Fact]
    public async Task InProcessAllCommandsCoverSdkTomlExportHostCleanupSelfUpdateAndHumanFormatting()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new CliProcessFixture();
        var setup = await SandboxWorkspace.CreateAsync(fixture.SandboxRoot, ct);
        var pathRegistrar = new IsolatedUserPathRegistrarStub(setup.PathProvider.RunDirectory);
        var menuRegistrar = new IsolatedContextMenuRegistrarStub();
        var downloadsDir = Path.Combine(fixture.SandboxRoot, "mock-downloads");

        await using var provider = setup.BuildInProcessProvider(
            out var stdout,
            out var stderr,
            pathRegistrar,
            menuRegistrar,
            currentExecutablePath: Path.Combine(setup.ScoopRootDir, "apps", "winrack", "current", "winrack.exe"),
            defaultDownloadsProvider: () => downloadsDir);

        async Task<(int ExitCode, string Out, string Err)> InvokeAsync(params string[] cliArgs)
        {
            stdout.GetStringBuilder().Clear();
            stderr.GetStringBuilder().Clear();
            var exitCode = await Program.RunAsync(cliArgs, stdout, stderr, provider, applyThreadCulture: false, cancellationToken: ct);
            return (exitCode, stdout.ToString(), stderr.ToString());
        }

        // 1. sdk list / current / link-detect (specific + all)
        var (sdkListExit, sdkListOut, _) = await InvokeAsync("sdk", "list", "--json");
        Assert.Equal(CliExitCodes.Success, sdkListExit);
        var sdkListEnv = JsonSerializer.Deserialize(sdkListOut.Trim(), CliJsonContext.Default.CliJsonEnvelopeSdkListData);
        Assert.NotNull(sdkListEnv?.Data);
        Assert.Equal(2, sdkListEnv.Data.Sdks.Count);

        var (sdkListHumanExit, sdkListHumanOut, _) = await InvokeAsync("sdk", "list");
        Assert.Equal(CliExitCodes.Success, sdkListHumanExit);
        Assert.Contains("Installed SDKs", sdkListHumanOut, StringComparison.Ordinal);

        var (sdkCurrExit, sdkCurrOut, _) = await InvokeAsync("sdk", "current", "--json");
        Assert.Equal(CliExitCodes.Success, sdkCurrExit);
        var sdkCurrEnv = JsonSerializer.Deserialize(sdkCurrOut.Trim(), CliJsonContext.Default.CliJsonEnvelopeSdkCurrentData);
        Assert.NotNull(sdkCurrEnv?.Data);
        Assert.Equal(2, sdkCurrEnv.Data.ActiveGlobalSdks.Count);

        Assert.Equal(CliExitCodes.Success, (await InvokeAsync("sdk", "current")).ExitCode);

        var (detectAllExit, detectAllOut, _) = await InvokeAsync("sdk", "link-detect", "--json");
        Assert.Equal(CliExitCodes.Success, detectAllExit);
        var detectEnv = JsonSerializer.Deserialize(detectAllOut.Trim(), CliJsonContext.Default.CliJsonEnvelopeSdkLinkDetectData);
        Assert.NotNull(detectEnv?.Data);
        Assert.Contains(detectEnv.Data.Candidates, static c =>
            string.Equals(c.SdkName, "java", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(c.DirectoryPath, @"C:\ExternalJava", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(CliExitCodes.Success, (await InvokeAsync("sdk", "link-detect", "java")).ExitCode);

        // 2. sdk install: official uninstalled plugin (triggers AddPlugin + InstallVersion) vs unofficial plugin -> L3 exit 3.
        var (officialSdkExit, officialSdkOut, _) = await InvokeAsync("sdk", "install", "flutter@3.24.0", "--json");
        Assert.Equal(CliExitCodes.Success, officialSdkExit);
        var officialSdkEnv = JsonSerializer.Deserialize(officialSdkOut.Trim(), CliJsonContext.Default.CliJsonEnvelopeSdkOperationData);
        Assert.Equal("flutter", officialSdkEnv?.Data?.SdkName);

        var (unofficialSdkExit, unofficialSdkOut, _) = await InvokeAsync("sdk", "install", "thirdparty@1.0.0", "--json");
        Assert.Equal(CliExitCodes.PolicyOrGuiRequired, unofficialSdkExit);
        Assert.Equal(
            WinRackErrorCode.RequiresInteractiveGui,
            JsonSerializer.Deserialize(unofficialSdkOut.Trim(), CliJsonContext.Default.CliErrorEnvelope)?.Error.Code);

        // 3. sdk use-global / unuse-global (JSON + human streaming)
        Assert.Equal(CliExitCodes.Success, (await InvokeAsync("sdk", "use-global", "nodejs@20.11.0", "--json")).ExitCode);
        Assert.Equal(CliExitCodes.Success, (await InvokeAsync("sdk", "use-global", "nodejs@20.11.0")).ExitCode);
        Assert.Equal(CliExitCodes.Success, (await InvokeAsync("sdk", "unuse-global", "nodejs", "--json")).ExitCode);
        Assert.Equal(CliExitCodes.Success, (await InvokeAsync("sdk", "unuse-global", "nodejs")).ExitCode);

        // 4. sdk export-toml: preview without --dir (L0, zero disk writes), fresh --dir write, existing without flag -> VALIDATION_FAILED, --merge preserves comments, --overwrite replaces cleanly.
        var (previewExit, previewOut, _) = await InvokeAsync("sdk", "export-toml", "--json");
        Assert.Equal(CliExitCodes.Success, previewExit);
        var previewEnv = JsonSerializer.Deserialize(previewOut.Trim(), CliJsonContext.Default.CliJsonEnvelopeSdkExportTomlData);
        Assert.NotNull(previewEnv?.Data);
        Assert.False(previewEnv.Data.WrittenToDisk);
        Assert.Contains("nodejs = \"20.11.0\"", previewEnv.Data.Toml, StringComparison.Ordinal);

        var projectDir = Path.Combine(fixture.SandboxRoot, "sample-proj");
        Directory.CreateDirectory(projectDir);
        var (freshExportExit, freshExportOut, _) = await InvokeAsync("sdk", "export-toml", "--sdk", "nodejs@lts", "--dir", projectDir, "--json");
        Assert.Equal(CliExitCodes.Success, freshExportExit);
        var freshExportEnv = JsonSerializer.Deserialize(freshExportOut.Trim(), CliJsonContext.Default.CliJsonEnvelopeSdkExportTomlData);
        Assert.True(freshExportEnv?.Data?.WrittenToDisk);
        Assert.Equal("20.11.0", freshExportEnv?.Data?.ResolvedTools["nodejs"]);

        // Existing .vfox.toml without --merge or --overwrite must fail with exit 2 (VALIDATION_FAILED).
        var projectToml = Path.Combine(projectDir, ".vfox.toml");
        await File.WriteAllTextAsync(projectToml, "# Keep comment\n[tools]\nnodejs = \"18.0.0\"\n", s_utf8NoBom, ct);
        var (conflictExit, conflictOut, _) = await InvokeAsync("sdk", "export-toml", "--sdk", "nodejs@lts", "--dir", projectDir, "--json");
        Assert.Equal(CliExitCodes.InvalidArguments, conflictExit);
        Assert.Equal(
            WinRackErrorCode.ValidationFailed,
            JsonSerializer.Deserialize(conflictOut.Trim(), CliJsonContext.Default.CliErrorEnvelope)?.Error.Code);

        // --merge preserves existing comments & inverts alias.
        var (mergeExit, _, _) = await InvokeAsync("sdk", "export-toml", "--sdk", "nodejs@lts", "--dir", projectDir, "--merge");
        Assert.Equal(CliExitCodes.Success, mergeExit);
        var mergedText = await File.ReadAllTextAsync(projectToml, ct);
        Assert.Contains("# Keep comment", mergedText, StringComparison.Ordinal);
        Assert.Contains("nodejs = \"20.11.0\"", mergedText, StringComparison.Ordinal);

        // --overwrite replaces cleanly.
        var (overwriteExit, _, _) = await InvokeAsync("sdk", "export-toml", "--sdk", "java@21.0.2+13", "--dir", projectDir, "--overwrite", "--json");
        Assert.Equal(CliExitCodes.Success, overwriteExit);
        var overwrittenText = await File.ReadAllTextAsync(projectToml, ct);
        Assert.DoesNotContain("# Keep comment", overwrittenText, StringComparison.Ordinal);
        Assert.Contains("java = \"21.0.2+13\"", overwrittenText, StringComparison.Ordinal);

        // Corrupt settings.json must remain untouched (zero `.bak` files) during read-only `sdk link-detect` and `sdk export-toml` preview.
        var originalSettingsContent = await File.ReadAllTextAsync(setup.PathProvider.SettingsFilePath, ct);
        const string corruptSettingsPayload = "{corrupted-vfox-read-only-settings";
        await File.WriteAllTextAsync(setup.PathProvider.SettingsFilePath, corruptSettingsPayload, s_utf8NoBom, ct);
        Assert.Equal(CliExitCodes.Success, (await InvokeAsync("sdk", "link-detect", "java", "--json")).ExitCode);
        Assert.Equal(CliExitCodes.Success, (await InvokeAsync("sdk", "export-toml", "--sdk", "nodejs@lts", "--json")).ExitCode);
        Assert.Equal(corruptSettingsPayload, await File.ReadAllTextAsync(setup.PathProvider.SettingsFilePath, ct));
        Assert.Empty(Directory.EnumerateFiles(setup.PathProvider.DataRoot, "*.corrupt-*.bak"));
        await File.WriteAllTextAsync(setup.PathProvider.SettingsFilePath, originalSettingsContent, s_utf8NoBom, ct);

        // 5. doctor default Downloads export (consecutive exports produce unique paths) + human output + token budget extreme overflow fitting.
        var (doctorHumanExit, doctorHumanOut, _) = await InvokeAsync("doctor", "--export");
        Assert.Equal(CliExitCodes.Success, doctorHumanExit);
        Assert.Contains("Support Bundle:", doctorHumanOut, StringComparison.Ordinal);
        Assert.True(Directory.Exists(downloadsDir));

        var (doctorSecondExit, _, _) = await InvokeAsync("doctor", "--export", "--json");
        Assert.Equal(CliExitCodes.Success, doctorSecondExit);
        Assert.Equal(2, Directory.GetFiles(downloadsDir, "winrack-support-*.zip").Length);

        // Write 35 global SDK entries to overflow 600-token summary budget end-to-end and verify truncation.
        var manyGlobalsList = new StringBuilder("All installed sdk versions\n");
        var manyGlobalsToml = new StringBuilder("[tools]\n");
        for (var i = 0; i < 35; i++)
        {
            manyGlobalsList.AppendLine(CultureInfo.InvariantCulture, $"├─┬longsdkname{i:D2}");
            manyGlobalsList.AppendLine(CultureInfo.InvariantCulture, $"│ └──1.0.{i}");
            manyGlobalsToml.AppendLine(CultureInfo.InvariantCulture, $"longsdkname{i:D2} = \"1.0.{i}\"");
        }

        await File.WriteAllTextAsync(Path.Combine(setup.VfoxFixturesDir, "list.txt"), manyGlobalsList.ToString(), s_utf8NoBom, ct);
        await File.WriteAllTextAsync(Path.Combine(setup.UserVfoxHomeDir, ".vfox.toml"), manyGlobalsToml.ToString(), s_utf8NoBom, ct);
        var (overflowSummaryExit, overflowSummaryOut, _) = await InvokeAsync("summary", "--json");
        Assert.Equal(CliExitCodes.Success, overflowSummaryExit);
        Assert.True(CliTokenBudget.EstimateTokens(overflowSummaryOut.Trim()) <= CliTokenBudget.SummaryMaxTokens);
        Assert.True(JsonSerializer.Deserialize(overflowSummaryOut.Trim(), CliJsonContext.Default.CliJsonEnvelopeSummaryData)?.Truncated);

        // 6. Self-update guard (--all and winrack target) -> SELF_UPDATE_REQUIRES_EXTERNAL_SHELL (exit 3);
        // non-WinRack package failure -> redacted exit 1; streaming human install.
        var (selfUpdateExit, selfUpdateOut, _) = await InvokeAsync("app", "update", "winrack", "--json");
        Assert.Equal(CliExitCodes.PolicyOrGuiRequired, selfUpdateExit);
        Assert.Equal(
            WinRackErrorCode.SelfUpdateRequiresExternalShell,
            JsonSerializer.Deserialize(selfUpdateOut.Trim(), CliJsonContext.Default.CliErrorEnvelope)?.Error.Code);
        Assert.Equal(CliExitCodes.PolicyOrGuiRequired, (await InvokeAsync("app", "update", "--all", "--json")).ExitCode);

        var (humanInstallExit, humanInstallOut, _) = await InvokeAsync("app", "install", "demo");
        Assert.Equal(CliExitCodes.Success, humanInstallExit);
        Assert.Contains("install: main/demo", humanInstallOut, StringComparison.Ordinal);

        await File.WriteAllTextAsync(Path.Combine(setup.ScoopRootDir, "fail-next.txt"), "1", s_utf8NoBom, ct);
        var (scoopFailExit, _, scoopFailErr) = await InvokeAsync("app", "update", "demo");
        Assert.Equal(CliExitCodes.GeneralFailure, scoopFailExit);
        Assert.DoesNotContain(SandboxWorkspace.SecretProxyToken, scoopFailErr, StringComparison.Ordinal);
        File.Delete(Path.Combine(setup.ScoopRootDir, "fail-next.txt"));

        // 7. In-process run add / remove (valid + path traversal rejection) & human formatting,
        // cleanup-host (using isolated stubs, resetting EnableClassicContextMenu in settings.json), and journal formatting.
        var (badExeExit, _, _) = await InvokeAsync("run", "add", "--scoop", "multiapp", "--alias", "badrel", "--exe", "../outside.exe", "--json");
        Assert.Equal(CliExitCodes.InvalidArguments, badExeExit);

        var (inProcAddExit, inProcAddOut, _) = await InvokeAsync("run", "add", "--scoop", "multiapp", "--alias", "inproc", "--exe", "bin/tool2.exe");
        Assert.Equal(CliExitCodes.Success, inProcAddExit);
        Assert.Contains("Added shortcut 'inproc'", inProcAddOut, StringComparison.Ordinal);

        var listDoc = JsonSerializer.Deserialize(
            (await InvokeAsync("run", "list", "--json")).Out.Trim(),
            CliJsonContext.Default.CliJsonEnvelopeRunListData);
        var inProcEntry = Assert.Single(listDoc!.Data!.Items, static i => i.Alias == "inproc");
        var (inProcRemExit, inProcRemOut, _) = await InvokeAsync("run", "remove", inProcEntry.AliasId);
        Assert.Equal(CliExitCodes.Success, inProcRemExit);
        Assert.Contains("Removed shortcut 'inproc'", inProcRemOut, StringComparison.Ordinal);

        Assert.Equal("...", CliTokenBudget.TruncateWithEllipsis("abcdef", 3, out var cut3));
        Assert.True(cut3);
        Assert.Equal(string.Empty, CliTokenBudget.TruncateWithEllipsis("abcdef", 0, out var cut0));
        Assert.True(cut0);
        Assert.Equal("a...", CliTokenBudget.TruncateWithEllipsis("a\U0001F600bcde", 5, out var surrogateCut));
        Assert.True(surrogateCut);
        Assert.Equal(0, CliTokenBudget.EstimateTokens(string.Empty));
        Assert.Equal("No active global SDK versions configured.", HumanOutputFormatter.FormatSdkCurrent(new SdkCurrentData([])));
        Assert.Contains("nodejs = \"20.11.0\"", HumanOutputFormatter.FormatSdkExportToml(previewEnv.Data), StringComparison.Ordinal);

        await File.WriteAllTextAsync(
            setup.PathProvider.SettingsFilePath,
            """{"schemaVersion":1,"enableClassicContextMenu":true}""",
            s_utf8NoBom,
            ct);
        Assert.Equal(CliExitCodes.Success, (await InvokeAsync("run", "list")).ExitCode);
        Assert.Equal(CliExitCodes.Success, (await InvokeAsync("run", "list", "--json")).ExitCode);
        var (cleanupExit, cleanupOut, _) = await InvokeAsync("run", "cleanup-host", "--json");
        Assert.Equal(CliExitCodes.Success, cleanupExit);
        var cleanupEnv = JsonSerializer.Deserialize(cleanupOut.Trim(), CliJsonContext.Default.CliJsonEnvelopeRunCleanupHostData);
        Assert.True(cleanupEnv?.Data?.RunPathRemoved);
        Assert.True(cleanupEnv?.Data?.ContextMenuRemoved);
        Assert.True(pathRegistrar.RemovedCalled);
        Assert.True(menuRegistrar.UnregisteredCalled);

        var settingsAfterCleanup = EnvCheckCommand.InspectSettingsReadOnly(setup.PathProvider.SettingsFilePath);
        Assert.False(settingsAfterCleanup.Settings.EnableClassicContextMenu);
        await File.WriteAllTextAsync(setup.PathProvider.SettingsFilePath, originalSettingsContent, s_utf8NoBom, ct);

        Assert.Equal(CliExitCodes.Success, (await InvokeAsync("run", "cleanup-host")).ExitCode);
        Assert.Equal(CliExitCodes.Success, (await InvokeAsync("run", "reconcile")).ExitCode);
        Assert.Equal(CliExitCodes.Success, (await InvokeAsync("launch", setup.PrimaryAliasId)).ExitCode);

        await setup.WriteSampleSnapshotsAsync(ct);
        Assert.Equal(CliExitCodes.Success, (await InvokeAsync("journal", "list")).ExitCode);
        Assert.Equal(CliExitCodes.InvalidArguments, (await InvokeAsync("journal", "list", "--limit", "999", "--json")).ExitCode);

        // Exercise remaining AppCommand validation, pre-flag policy checks, human uninstall, and failure branches.
        Assert.Equal(CliExitCodes.InvalidArguments, (await InvokeAsync("app")).ExitCode);
        Assert.Equal(CliExitCodes.InvalidArguments, (await InvokeAsync("app", "bogus")).ExitCode);
        Assert.Equal(CliExitCodes.InvalidArguments, (await InvokeAsync("app", "install")).ExitCode);
        Assert.Equal(CliExitCodes.InvalidArguments, (await InvokeAsync("app", "install", "demo", "--bogusflag")).ExitCode);
        Assert.Equal(CliExitCodes.PolicyOrGuiRequired, (await InvokeAsync("app", "install", "-g", "--json")).ExitCode);
        Assert.Equal(CliExitCodes.InvalidArguments, (await InvokeAsync("app", "uninstall")).ExitCode);
        Assert.Equal(CliExitCodes.PolicyOrGuiRequired, (await InvokeAsync("app", "uninstall", "-p", "--json")).ExitCode);
        var (humanUninstallExit, humanUninstallOut, _) = await InvokeAsync("app", "uninstall", "demo");
        Assert.Equal(CliExitCodes.Success, humanUninstallExit);
        Assert.Contains("uninstall: demo", humanUninstallOut, StringComparison.Ordinal);

        await File.WriteAllTextAsync(Path.Combine(setup.ScoopRootDir, "fail-next.txt"), "1", s_utf8NoBom, ct);
        Assert.Equal(CliExitCodes.GeneralFailure, (await InvokeAsync("app", "install", "demo", "--json")).ExitCode);
        await File.WriteAllTextAsync(Path.Combine(setup.ScoopRootDir, "fail-next.txt"), "1", s_utf8NoBom, ct);
        Assert.Equal(CliExitCodes.GeneralFailure, (await InvokeAsync("app", "uninstall", "demo", "--json")).ExitCode);
        File.Delete(Path.Combine(setup.ScoopRootDir, "fail-next.txt"));

        // 8. Missing vfox binary cleanly reports VFOX_NOT_FOUND (exit 1) when isolated PATH lacks vfox.cmd.
        var emptyVfoxHome = Path.Combine(fixture.SandboxRoot, "empty-vfox");
        Directory.CreateDirectory(emptyVfoxHome);
        await File.WriteAllTextAsync(
            setup.PathProvider.SettingsFilePath,
            JsonSerializer.Serialize(new WinRackSettings { CustomVfoxHome = emptyVfoxHome }, FoundationJsonContext.Default.WinRackSettings),
            s_utf8NoBom,
            ct);
        await using var missingVfoxProvider = setup.BuildMissingVfoxProvider(out var missingOut, out var missingErr);
        var missingVfoxCode = await Program.RunAsync(["sdk", "list", "--json"], missingOut, missingErr, missingVfoxProvider, cancellationToken: ct);
        Assert.Equal(CliExitCodes.GeneralFailure, missingVfoxCode);
        Assert.Equal(
            WinRackErrorCode.VfoxNotFound,
            JsonSerializer.Deserialize(missingOut.ToString().Trim(), CliJsonContext.Default.CliErrorEnvelope)?.Error.Code);
    }

    [Fact]
    public async Task CtrlCCancellationExitsWith130AndTerminatesChildProcessTree()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new CliProcessFixture();
        var setup = await SandboxWorkspace.CreateAsync(fixture.SandboxRoot, ct);
        var pidFilePath = Path.Combine(setup.ScoopRootDir, "child-pid.txt");

        await File.WriteAllTextAsync(
            setup.ScoopScriptPath,
            $$"""
            [System.IO.File]::WriteAllText($env:WINRACK_PID_FILE, "$PID")
            Start-Sleep -Seconds 30
            exit 0
            """,
            s_utf8NoBom,
            ct);

        var originalRunner = setup.BuildInProcessProviderWithExtraEnv(
            out var stdout,
            out var stderr,
            pidFilePath);
        await using (originalRunner)
        {
            using var cancelCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var cliTask = Program.RunAsync(
                ["app", "update", "demo", "--json"],
                stdout,
                stderr,
                originalRunner,
                applyThreadCulture: false,
                cancellationToken: cancelCts.Token);

            // Wait cleanly until the spawned PowerShell child records its OS PID on disk.
            var childPid = await WaitForChildPidAsync(pidFilePath, ct);
            await cancelCts.CancelAsync();

            var exitCode = await cliTask;
            Assert.Equal(CliExitCodes.Cancelled, exitCode);
            var errorEnv = JsonSerializer.Deserialize(stdout.ToString().Trim(), CliJsonContext.Default.CliErrorEnvelope);
            Assert.NotNull(errorEnv);
            Assert.False(errorEnv.Ok);
            Assert.Equal(WinRackErrorCode.Cancelled, errorEnv.Error.Code);

            var terminated = await WaitForProcessExitAsync(childPid, TimeSpan.FromSeconds(5), ct);
            Assert.True(terminated, $"Child process PID {childPid} remained alive after cancellation.");
        }
    }

    private static async Task<int> WaitForChildPidAsync(string pidFilePath, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(10))
        {
            ct.ThrowIfCancellationRequested();
            if (TryReadPidFile(pidFilePath, out var pid))
            {
                return pid;
            }

            await Task.Delay(50, ct);
        }

        throw new TimeoutException($"Timed out waiting for child PID file '{pidFilePath}'.");
    }

    private static bool TryReadPidFile(string pidFilePath, out int pid)
    {
        pid = 0;
        try
        {
            if (!File.Exists(pidFilePath))
            {
                return false;
            }

            var raw = File.ReadAllText(pidFilePath).Trim();
            return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out pid) && pid > 0;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static async Task<bool> WaitForProcessExitAsync(int pid, TimeSpan timeout, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            ct.ThrowIfCancellationRequested();
            if (IsProcessExited(pid))
            {
                return true;
            }

            await Task.Delay(50, ct);
        }

        return IsProcessExited(pid);
    }

    private static bool IsProcessExited(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            return proc.HasExited;
        }
        catch (ArgumentException)
        {
            return true;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    private static void AssertSupportBundleArchiveSanitized(string zipPath, string forbiddenSecret)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        Assert.Contains(archive.Entries, static e => e.FullName == "environment.json");
        Assert.Contains(archive.Entries, static e => e.FullName == "doctor.json");
        Assert.DoesNotContain(archive.Entries, static e => e.FullName.Contains("shortcuts.json", StringComparison.OrdinalIgnoreCase));

        foreach (var entry in archive.Entries)
        {
            using var stream = entry.Open();
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var content = reader.ReadToEnd();
            Assert.DoesNotContain(forbiddenSecret, content, StringComparison.Ordinal);
        }
    }

    private sealed class IsolatedUserPathRegistrarStub(string runDirectory) : IUserPathRegistrar
    {
        public bool RemovedCalled { get; private set; }

        public ValueTask<WinRackResult<bool>> IsRunDirectoryRegisteredAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(true));

        public ValueTask<WinRackResult<UserPathMutationResult>> EnsureRunDirectoryRegisteredAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new UserPathMutationResult(true, runDirectory, null, true)));

        public ValueTask<WinRackResult<UserPathMutationResult>> RemoveRunDirectoryAsync(CancellationToken cancellationToken = default)
        {
            RemovedCalled = true;
            return ValueTask.FromResult(WinRackResult.Ok(new UserPathMutationResult(true, runDirectory, "snap-path-1", true)));
        }
    }

    private sealed class IsolatedContextMenuRegistrarStub : IContextMenuRegistrar
    {
        public bool UnregisteredCalled { get; private set; }

        public ValueTask<WinRackResult<bool>> IsRegisteredAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(true));

        public ValueTask<WinRackResult<ContextMenuMutationResult>> RegisterAsync(
            string appExecutablePath,
            string? menuLabel = null,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(WinRackResult.Ok(new ContextMenuMutationResult(true, null)));

        public ValueTask<WinRackResult<ContextMenuMutationResult>> UnregisterAsync(CancellationToken cancellationToken = default)
        {
            UnregisteredCalled = true;
            return ValueTask.FromResult(WinRackResult.Ok(new ContextMenuMutationResult(true, "snap-menu-1")));
        }
    }

    private sealed class SandboxWorkspace
    {
        public required WinRackPathProvider PathProvider { get; init; }
        public required string SandboxRoot { get; init; }
        public required string ScoopRootDir { get; init; }
        public required string ScoopScriptPath { get; init; }
        public required string ScoopCallsLogPath { get; init; }
        public required string MainBucketDir { get; init; }
        public required string UserVfoxHomeDir { get; init; }
        public required string VfoxFixturesDir { get; init; }
        public required string PrimaryAliasId { get; init; }
        public required string UserCustomAliasId { get; init; }
        public required string OpenJdkTargetExePath { get; init; }
        public required string UserCustomTargetExePath { get; init; }
        public const string SecretProxyToken = "SuperSecretProxyPass99";

        public static async Task<SandboxWorkspace> CreateAsync(string sandboxRoot, CancellationToken ct)
        {
            var scoopRoot = Path.Combine(sandboxRoot, "scoop");
            var vfoxHome = Path.Combine(sandboxRoot, "vfox-home");
            var userVfoxHome = Path.Combine(sandboxRoot, "user-profile", ".vfox");
            var mainBucketDir = Path.Combine(scoopRoot, "buckets", "main");
            var extrasBucketDir = Path.Combine(scoopRoot, "buckets", "extras");
            var customBucketDir = Path.Combine(scoopRoot, "buckets", "custom");
            var scoopScriptPath = Path.Combine(scoopRoot, "apps", "scoop", "current", "bin", "scoop.ps1");
            var scoopCallsLog = Path.Combine(scoopRoot, "scoop-calls.log");

            Directory.CreateDirectory(Path.Combine(mainBucketDir, "bucket"));
            Directory.CreateDirectory(Path.Combine(mainBucketDir, ".git"));
            Directory.CreateDirectory(Path.Combine(extrasBucketDir, "bucket"));
            Directory.CreateDirectory(Path.Combine(extrasBucketDir, ".git"));
            Directory.CreateDirectory(Path.Combine(customBucketDir, "bucket"));
            Directory.CreateDirectory(Path.Combine(customBucketDir, ".git"));
            Directory.CreateDirectory(Path.GetDirectoryName(scoopScriptPath)!);
            Directory.CreateDirectory(vfoxHome);
            Directory.CreateDirectory(userVfoxHome);
            Directory.CreateDirectory(Path.Combine(vfoxHome, "plugin", "nodejs"));
            Directory.CreateDirectory(Path.Combine(vfoxHome, "plugin", "java"));

            // Official Main bucket + tampered Extras + Custom third-party bucket.
            await File.WriteAllTextAsync(
                Path.Combine(mainBucketDir, ".git", "config"),
                "[remote \"origin\"]\n\turl = https://github.com/ScoopInstaller/Main.git\n",
                s_utf8NoBom,
                ct);
            await File.WriteAllTextAsync(
                Path.Combine(mainBucketDir, "bucket", "demo.json"),
                """{"version":"1.2.3","description":"Official demo package","homepage":"https://demo.example.org"}""",
                s_utf8NoBom,
                ct);

            await File.WriteAllTextAsync(
                Path.Combine(extrasBucketDir, ".git", "config"),
                "[remote \"origin\"]\n\turl = https://github.com/TamperedFork/Extras.git\n",
                s_utf8NoBom,
                ct);
            await File.WriteAllTextAsync(
                Path.Combine(extrasBucketDir, "bucket", "tampered.json"),
                """{"version":"1.0.0","description":"Tampered official bucket"}""",
                s_utf8NoBom,
                ct);

            await File.WriteAllTextAsync(
                Path.Combine(customBucketDir, ".git", "config"),
                "[remote \"origin\"]\n\turl = https://github.com/SomeoneElse/Custom.git\n",
                s_utf8NoBom,
                ct);
            await File.WriteAllTextAsync(
                Path.Combine(customBucketDir, "bucket", "evilapp.json"),
                """{"version":"9.9.9","description":"Third party app"}""",
                s_utf8NoBom,
                ct);

            // Synthetic installed Scoop apps: `demo`, `openjdk`, `multiapp`.
            var cmdExePath = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            var demoAppDir = Path.Combine(scoopRoot, "apps", "demo", "current");
            Directory.CreateDirectory(demoAppDir);
            await File.WriteAllTextAsync(Path.Combine(scoopRoot, "apps", "demo", "current", "manifest.json"), """{"version":"1.2.3","description":"Installed demo"}""", s_utf8NoBom, ct);
            await File.WriteAllTextAsync(Path.Combine(scoopRoot, "apps", "demo", "current", "install.json"), """{"bucket":"main","architecture":"64bit"}""", s_utf8NoBom, ct);

            var openjdkDir = Path.Combine(scoopRoot, "apps", "openjdk", "current", "bin");
            Directory.CreateDirectory(openjdkDir);
            var openjdkExe = Path.Combine(openjdkDir, "java-stub.exe");
            await File.WriteAllTextAsync(openjdkExe, string.Empty, s_utf8NoBom, ct);
            await File.WriteAllTextAsync(Path.Combine(scoopRoot, "apps", "openjdk", "current", "manifest.json"), """{"version":"21.0.2","description":"Conflicting JDK runtime"}""", s_utf8NoBom, ct);
            await File.WriteAllTextAsync(Path.Combine(scoopRoot, "apps", "openjdk", "current", "install.json"), """{"bucket":"java","architecture":"64bit"}""", s_utf8NoBom, ct);

            var multiRootDir = Path.Combine(scoopRoot, "apps", "multiapp");
            var multiVersionDir = Path.Combine(multiRootDir, "2.0.0");
            var multiCurrentDir = Path.Combine(multiRootDir, "current");
            var multiDir = Path.Combine(multiVersionDir, "bin");
            Directory.CreateDirectory(multiDir);
            await File.WriteAllTextAsync(Path.Combine(multiDir, "tool1.exe"), string.Empty, s_utf8NoBom, ct);
            await File.WriteAllTextAsync(Path.Combine(multiDir, "tool2.exe"), string.Empty, s_utf8NoBom, ct);
            await File.WriteAllTextAsync(Path.Combine(multiDir, "app..v2.exe"), string.Empty, s_utf8NoBom, ct);
            await File.WriteAllTextAsync(
                Path.Combine(multiVersionDir, "manifest.json"),
                """{"version":"2.0.0","description":"Multi binary tool"}""",
                s_utf8NoBom,
                ct);
            await File.WriteAllTextAsync(Path.Combine(multiVersionDir, "install.json"), """{"bucket":"main","architecture":"64bit"}""", s_utf8NoBom, ct);

            var outsideEscapeDir = Path.Combine(sandboxRoot, "outside-escape");
            Directory.CreateDirectory(outsideEscapeDir);
            await File.WriteAllTextAsync(Path.Combine(outsideEscapeDir, "evil.exe"), string.Empty, s_utf8NoBom, ct);
            CreateJunction(multiCurrentDir, multiVersionDir);
            CreateJunction(Path.Combine(multiDir, "escape"), outsideEscapeDir);

            // Sandbox scoop.ps1 script invoked cleanly by real powershell.exe.
            await File.WriteAllTextAsync(
                scoopScriptPath,
                """
                $logPath = Join-Path $env:SCOOP "scoop-calls.log"
                Add-Content -Path $logPath -Value ($args -join ' ') -Encoding UTF8
                $failFlag = Join-Path $env:SCOOP "fail-next.txt"
                if (Test-Path $failFlag) {
                    [Console]::Error.WriteLine("failed via http://alice:SuperSecretProxyPass99@proxy.local:8080")
                    exit 2
                }
                Write-Output ("Scoop executed: " + ($args -join ' '))
                exit 0
                """,
                s_utf8NoBom,
                ct);

            var pathProvider = new WinRackPathProvider(
                name => name switch
                {
                    WinRackPathProvider.AllowCustomHomeVariable => "1",
                    WinRackPathProvider.CustomHomeVariable => sandboxRoot,
                    _ => null,
                },
                sandboxRoot,
                sandboxRoot);
            pathProvider.EnsureDirectoriesExist();

            await File.WriteAllTextAsync(
                pathProvider.SettingsFilePath,
                JsonSerializer.Serialize(new WinRackSettings { CustomScoopRoot = scoopRoot, CustomVfoxHome = vfoxHome }, FoundationJsonContext.Default.WinRackSettings),
                s_utf8NoBom,
                ct);

            // Log entry containing a secret to validate support bundle redaction.
            await File.WriteAllTextAsync(
                Path.Combine(pathProvider.LogsDirectory, "winrack-cli-20261209.log"),
                "2026-12-09T00:00:00Z INFO proxy=http://bob:SuperSecretProxyPass99@proxy.local:8080\n",
                s_utf8NoBom,
                ct);

            // Real vfox.cmd shim inside userVfoxHome/fixtures for in-process CLI integration tests.
            var fixturesDir = Path.Combine(sandboxRoot, "vfox-fixtures");
            Directory.CreateDirectory(fixturesDir);
            await File.WriteAllTextAsync(
                Path.Combine(userVfoxHome, ".vfox.toml"),
                "[tools]\nnodejs = \"20.11.0\"\njava = \"21.0.2+13\"\n",
                s_utf8NoBom,
                ct);

            await WriteVfoxFixturesAsync(fixturesDir, ct);
            var vfoxCmdPath = Path.Combine(vfoxHome, "vfox.cmd");
            await File.WriteAllTextAsync(
                vfoxCmdPath,
                $$"""
                @echo off
                set "FIXDIR={{fixturesDir}}"
                if "%~1"=="--version" (
                  echo vfox version 1.1.0
                  exit /b 0
                )
                if "%~1"=="list" (
                  type "%FIXDIR%\list.txt"
                  exit /b 0
                )
                if "%~1"=="available" (
                  type "%FIXDIR%\available.txt"
                  exit /b 0
                )
                if "%~1"=="alias" if "%~2"=="list" (
                  type "%FIXDIR%\alias.txt"
                  exit /b 0
                )
                if "%~1"=="link" if "%~2"=="--detect" (
                  type "%FIXDIR%\link-detect.txt"
                  exit /b 0
                )
                if "%~1"=="doctor" (
                  type "%FIXDIR%\doctor.json"
                  exit /b 0
                )
                echo vfox %* ok
                exit /b 0
                """,
                s_utf8NoBom,
                ct);

            // Register two initial shortcuts in shortcuts.json + real `.lnk` files in run/.
            var shortcutFileService = new NativeShortcutFileService(AtomicFileWriter.Default);
            var userTargetExe = Path.Combine(sandboxRoot, "user-custom-tool.exe");
            await File.WriteAllTextAsync(userTargetExe, string.Empty, s_utf8NoBom, ct);

            var demoAliasId = Guid.NewGuid().ToString("N");
            var openjdkAliasId = Guid.NewGuid().ToString("N");
            var userAliasId = Guid.NewGuid().ToString("N");

            Assert.True(shortcutFileService.CreateOrUpdateShortcut(
                Path.Combine(pathProvider.RunDirectory, "demo.lnk"),
                ShortcutTargetKind.Executable,
                cmdExePath,
                "/c exit 0",
                sandboxRoot).IsSuccess);
            Assert.True(shortcutFileService.CreateOrUpdateShortcut(
                Path.Combine(pathProvider.RunDirectory, "openjdkcli.lnk"),
                ShortcutTargetKind.Executable,
                openjdkExe,
                null,
                openjdkDir).IsSuccess);
            Assert.True(shortcutFileService.CreateOrUpdateShortcut(
                Path.Combine(pathProvider.RunDirectory, "myuser.lnk"),
                ShortcutTargetKind.Executable,
                userTargetExe,
                null,
                sandboxRoot).IsSuccess);

            var sampleTimestamp = new DateTimeOffset(2026, 12, 9, 0, 0, 0, TimeSpan.Zero);
            var initialDoc = new ShortcutsDocument(
                ShortcutsDocument.CurrentSchemaVersion,
                [
                    new ShortcutEntry(demoAliasId, "demo", ShortcutOwner.ScoopManaged, ShortcutScoopScope.User, "demo", ShortcutTargetKind.Executable, cmdExePath, "/c exit 0", sandboxRoot, null, sampleTimestamp),
                    new ShortcutEntry(openjdkAliasId, "openjdkcli", ShortcutOwner.ScoopManaged, ShortcutScoopScope.User, "openjdk", ShortcutTargetKind.Executable, openjdkExe, null, openjdkDir, null, sampleTimestamp),
                    new ShortcutEntry(userAliasId, "myuser", ShortcutOwner.UserCustom, null, null, ShortcutTargetKind.Executable, userTargetExe, null, sandboxRoot, null, sampleTimestamp),
                ]);

            await File.WriteAllBytesAsync(
                pathProvider.ShortcutsFilePath,
                JsonSerializer.SerializeToUtf8Bytes(initialDoc, LauncherJsonContext.Default.ShortcutsDocument),
                ct);

            return new SandboxWorkspace
            {
                PathProvider = pathProvider,
                SandboxRoot = sandboxRoot,
                ScoopRootDir = scoopRoot,
                ScoopScriptPath = scoopScriptPath,
                ScoopCallsLogPath = scoopCallsLog,
                MainBucketDir = mainBucketDir,
                UserVfoxHomeDir = userVfoxHome,
                VfoxFixturesDir = fixturesDir,
                PrimaryAliasId = demoAliasId,
                UserCustomAliasId = userAliasId,
                OpenJdkTargetExePath = openjdkExe,
                UserCustomTargetExePath = userTargetExe,
            };
        }

        public async Task WriteSampleSnapshotsAsync(CancellationToken ct)
        {
            var s1 = new ChangeSnapshot(1, "snap-001", new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero), ChangeTrigger.Settings, "First snapshot", []);
            var s2 = new ChangeSnapshot(1, "snap-002", new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero), ChangeTrigger.LauncherRegistry, "Second snapshot", []);
            await File.WriteAllBytesAsync(Path.Combine(PathProvider.SnapshotsDirectory, "20261208T100000000Z-snap-001.json"), JsonSerializer.SerializeToUtf8Bytes(s1, FoundationJsonContext.Default.ChangeSnapshot), ct);
            await File.WriteAllBytesAsync(Path.Combine(PathProvider.SnapshotsDirectory, "20261209T100000000Z-snap-002.json"), JsonSerializer.SerializeToUtf8Bytes(s2, FoundationJsonContext.Default.ChangeSnapshot), ct);
        }

        private static void CreateJunction(string linkPath, string targetPath)
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            Assert.NotNull(proc);
            proc.WaitForExit();
            Assert.Equal(0, proc.ExitCode);
        }

        public ServiceProvider BuildInProcessProvider(
            out StringWriter stdout,
            out StringWriter stderr,
            IUserPathRegistrar userPathRegistrar,
            IContextMenuRegistrar contextMenuRegistrar,
            string? currentExecutablePath,
            Func<string>? defaultDownloadsProvider,
            IWinRackPathProvider? pathProviderOverride = null)
        {
            var outWriter = new StringWriter();
            var errWriter = new StringWriter();
            stdout = outWriter;
            stderr = errWriter;

            var services = new ServiceCollection();
            services.AddSingleton<IWinRackPathProvider>(pathProviderOverride ?? PathProvider);
            services.AddWinRackCoreFoundation(ProcessRole.Cli, currentExecutablePath);
            services.AddWinRackCoreScoop();
            services.AddWinRackCoreLauncher();
            var vfoxHomeDir = Path.Combine(SandboxRoot, "vfox-home");
            services.AddSingleton<IVfoxPathResolver>(sp => new VfoxPathResolver(
                sp.GetRequiredService<IProcessRunner>(),
                sp.GetService<IFreshEnvironmentProvider>(),
                environmentVariableReader: name => string.Equals(name, "PATH", StringComparison.OrdinalIgnoreCase) ? vfoxHomeDir : null,
                userProfileDirectory: Path.GetDirectoryName(UserVfoxHomeDir)!,
                programDataDirectory: SandboxRoot,
                executableFileName: "vfox.cmd",
                useFreshEnvironment: false));
            services.AddWinRackCoreVfox();
            services.AddWinRackCoreOrchestration();

            services.AddSingleton(userPathRegistrar);
            services.AddSingleton(contextMenuRegistrar);
            services.AddSingleton(_ => new HeadlessPolicyGuard(currentExecutablePath));
            services.AddSingleton<IScoopCommandExecutor>(sp => new ScoopPowerShellAdapter(
                sp.GetRequiredService<IScoopPathResolver>(),
                sp.GetRequiredService<IProcessRunner>(),
                sp.GetRequiredService<ICrossProcessLockManager>(),
                sp.GetService<Core.Scoop.Scanner.ScoopFileWatcher>(),
                sp.GetService<IAuditLogWriter>(),
                sp.GetRequiredService<TimeProvider>(),
                currentExecutablePath: currentExecutablePath));

            services.AddSingleton<ICliCommand>(sp => new EnvCheckCommand(sp.GetRequiredService<IWinRackPathProvider>()));
            services.AddSingleton<ICliCommand, SummaryCommand>();
            services.AddSingleton<ICliCommand, FindCommand>();
            services.AddSingleton<ICliCommand>(sp => new DoctorCommand(
                sp.GetRequiredService<IWinRackPathProvider>(),
                sp.GetRequiredService<Core.Scoop.Checkup.ICheckupEngine>(),
                sp.GetRequiredService<Core.Orchestration.Diagnostics.IPathConflictAnalyzer>(),
                sp.GetRequiredService<IShortcutCatalogService>(),
                sp.GetRequiredService<Core.Orchestration.Diagnostics.ISupportBundleExporter>(),
                sp.GetRequiredService<TimeProvider>(),
                defaultDownloadsProvider));
            services.AddSingleton<ICliCommand, LaunchCommand>();
            services.AddSingleton<ICliCommand, AppCommand>();
            services.AddSingleton<ICliCommand, SdkCommand>();
            services.AddSingleton<ICliCommand, RunCommand>();
            services.AddSingleton<ICliCommand, JournalCommand>();
            services.AddSingleton(sp => new CliCommandRouter(
                sp.GetServices<ICliCommand>(),
                sp.GetRequiredService<GlobalExceptionRecorder>(),
                outWriter,
                errWriter,
                static () => CultureInfo.GetCultureInfo("en-US")));

            return services.BuildServiceProvider();
        }

        public ServiceProvider BuildMissingVfoxProvider(out StringWriter stdout, out StringWriter stderr)
        {
            var outWriter = new StringWriter();
            var errWriter = new StringWriter();
            stdout = outWriter;
            stderr = errWriter;

            var emptyEnv = new StaticFreshEnvironmentProvider();
            var services = new ServiceCollection();
            services.AddSingleton<IWinRackPathProvider>(PathProvider);
            services.AddWinRackCoreFoundation(ProcessRole.Cli, Environment.ProcessPath);
            services.AddSingleton<IFreshEnvironmentProvider>(emptyEnv);
            services.AddWinRackCoreScoop();
            services.AddWinRackCoreLauncher();
            services.AddSingleton<IVfoxPathResolver>(sp => new VfoxPathResolver(
                sp.GetRequiredService<IProcessRunner>(),
                emptyEnv,
                environmentVariableReader: static _ => null,
                userProfileDirectory: Path.GetDirectoryName(UserVfoxHomeDir)!,
                programDataDirectory: SandboxRoot,
                executableFileName: "nonexistent-vfox-test.exe",
                useFreshEnvironment: false));
            services.AddWinRackCoreVfox();
            services.AddWinRackCoreOrchestration();
            services.AddSingleton<ICliCommand, SdkCommand>();
            services.AddSingleton(sp => new CliCommandRouter(
                sp.GetServices<ICliCommand>(),
                sp.GetRequiredService<GlobalExceptionRecorder>(),
                outWriter,
                errWriter,
                static () => CultureInfo.GetCultureInfo("en-US")));
            return services.BuildServiceProvider();
        }

        public ServiceProvider BuildInProcessProviderWithExtraEnv(
            out StringWriter stdout,
            out StringWriter stderr,
            string pidFilePath)
        {
            var outWriter = new StringWriter();
            var errWriter = new StringWriter();
            stdout = outWriter;
            stderr = errWriter;

            var services = new ServiceCollection();
            services.AddSingleton<IWinRackPathProvider>(PathProvider);
            services.AddWinRackCoreFoundation(ProcessRole.Cli, Environment.ProcessPath);
            services.AddWinRackCoreScoop();
            services.AddWinRackCoreLauncher();
            services.AddWinRackCoreVfox();
            services.AddWinRackCoreOrchestration();
            services.AddSingleton<IScoopCommandExecutor>(sp =>
                new PidInjectingScoopExecutor(
                    new ScoopPowerShellAdapter(
                        sp.GetRequiredService<IScoopPathResolver>(),
                        sp.GetRequiredService<IProcessRunner>(),
                        sp.GetRequiredService<ICrossProcessLockManager>()),
                    pidFilePath));
            services.AddSingleton<ICliCommand, AppCommand>();
            services.AddSingleton(sp => new CliCommandRouter(
                sp.GetServices<ICliCommand>(),
                sp.GetRequiredService<GlobalExceptionRecorder>(),
                outWriter,
                errWriter,
                static () => CultureInfo.GetCultureInfo("en-US")));
            return services.BuildServiceProvider();
        }

        private static async Task WriteVfoxFixturesAsync(string fixturesDir, CancellationToken ct)
        {
            await File.WriteAllTextAsync(
                Path.Combine(fixturesDir, "list.txt"),
                "All installed sdk versions\n├─┬nodejs\n│ └──20.11.0\n└─┬java\n  └──21.0.2+13\n",
                s_utf8NoBom,
                ct);
            await File.WriteAllTextAsync(
                Path.Combine(fixturesDir, "available.txt"),
                "NAME | DESCRIPTION\nnodejs | Node.js runtime\njava | Java JDK\nflutter | Flutter SDK\n",
                s_utf8NoBom,
                ct);
            await File.WriteAllTextAsync(
                Path.Combine(fixturesDir, "alias.txt"),
                "nodejs@lts -> nodejs@20.11.0\n",
                s_utf8NoBom,
                ct);
            await File.WriteAllTextAsync(
                Path.Combine(fixturesDir, "link-detect.txt"),
                "  java@21.0.2   C:\\ExternalJava   (detected)\n",
                s_utf8NoBom,
                ct);
            await File.WriteAllTextAsync(
                Path.Combine(fixturesDir, "doctor.json"),
                """{"healthy":true,"issues":[]}""",
                s_utf8NoBom,
                ct);
        }
    }

    private sealed class StaticFreshEnvironmentProvider : IFreshEnvironmentProvider
    {
        private static readonly IReadOnlyDictionary<string, string> Empty =
            FrozenDictionary<string, string>.Empty;

        private static readonly IReadOnlyDictionary<string, string?> EmptyOverrides =
            FrozenDictionary<string, string?>.Empty;

        public IReadOnlyDictionary<string, string> GetFreshEnvironment() => Empty;

        public IReadOnlyDictionary<string, string?> BuildChildEnvironmentOverrides() => EmptyOverrides;
    }

    private sealed class PidInjectingScoopExecutor(
        IScoopCommandExecutor inner,
        string pidFilePath) : IScoopCommandExecutor
    {
        public ValueTask<WinRackResult<ScoopCommandExecutionResult>> ExecuteAsync(
            IReadOnlyList<string> scoopArguments,
            ScoopCommandExecutionOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var extraEnv = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["WINRACK_PID_FILE"] = pidFilePath,
            };
            var updated = options is null
                ? new ScoopCommandExecutionOptions { AdditionalEnvironmentVariables = extraEnv }
                : options with { AdditionalEnvironmentVariables = extraEnv };
            return inner.ExecuteAsync(scoopArguments, updated, cancellationToken);
        }
    }

    private sealed class ExtremeDataRootPathProvider(IWinRackPathProvider inner) : IWinRackPathProvider
    {
        public string DataRoot { get; } = @"C:\WinRack\" + new string('x', 3000);
        public bool IsPortableMode => inner.IsPortableMode;
        public bool IsCustomHomeActive => inner.IsCustomHomeActive;
        public string SettingsFilePath => inner.SettingsFilePath;
        public string ShortcutsFilePath => inner.ShortcutsFilePath;
        public string LocksDirectory => inner.LocksDirectory;
        public string SnapshotsDirectory => inner.SnapshotsDirectory;
        public string CacheDirectory => inner.CacheDirectory;
        public string CatalogIndexFilePath => inner.CatalogIndexFilePath;
        public string LogsDirectory => inner.LogsDirectory;
        public string AuditDirectory => inner.AuditDirectory;
        public string RunDirectory => inner.RunDirectory;
        public string GetLockFilePath(LockDomain domain) => inner.GetLockFilePath(domain);
        public WinRackResult EnsureDirectoriesExist() => inner.EnsureDirectoriesExist();
    }
}
