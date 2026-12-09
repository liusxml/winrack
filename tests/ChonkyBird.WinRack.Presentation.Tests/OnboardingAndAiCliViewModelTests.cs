using System.IO.Compression;
using System.Text;
using System.Text.Json;
using ChonkyBird.WinRack.Core.DependencyInjection;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Foundation.Updates;
using ChonkyBird.WinRack.Core.Orchestration.Bootstrap;
using ChonkyBird.WinRack.Core.Orchestration.Diagnostics;
using ChonkyBird.WinRack.Core.Orchestration.Security;
using ChonkyBird.WinRack.Core.Scoop.Checkup;
using ChonkyBird.WinRack.Core.Scoop.Checkup.Rules;
using ChonkyBird.WinRack.Core.Scoop.Config;
using ChonkyBird.WinRack.Core.Vfox.Paths;
using ChonkyBird.WinRack.Presentation.DependencyInjection;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.Tests.Infrastructure;
using ChonkyBird.WinRack.Presentation.ViewModels.AiCli;
using ChonkyBird.WinRack.Presentation.ViewModels.Onboarding;
using ChonkyBird.WinRack.Presentation.ViewModels.Settings;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace ChonkyBird.WinRack.Presentation.Tests;

public sealed class OnboardingAndAiCliViewModelTests
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly string[] ExpectedBaselines =
    [
        BaselineAria2Rule.CanonicalRuleId,
        BaselineExtractToolsRule.CanonicalRuleId,
        BaselineExtrasBucketRule.CanonicalRuleId,
    ];
    private static readonly string[] ExpectedEnvCheckArgs = ["env-check", "--json"];

    private sealed class StubBootstrapOrchestrator(
        Func<BootstrapOptions, CancellationToken, ValueTask<WinRackResult<BootstrapReport>>> handler)
        : IBootstrapOrchestrator
    {
        public BootstrapOptions? LastOptions { get; private set; }

        public ValueTask<WinRackResult<BootstrapReport>> ExecuteAsync(
            BootstrapOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var effective = options ?? new BootstrapOptions();
            LastOptions = effective;
            return handler(effective, cancellationToken);
        }
    }

    private sealed class StubProcessRunner(
        Func<ProcessExecutionRequest, CancellationToken, ValueTask<WinRackResult<ProcessExecutionResult>>> handler)
        : IProcessRunner
    {
        public List<ProcessExecutionRequest> Requests { get; } = [];

        public ValueTask<WinRackResult<ProcessExecutionResult>> RunAsync(
            ProcessExecutionRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return handler(request, cancellationToken);
        }
    }

    private sealed class StubFreshEnvironmentProvider(IReadOnlyDictionary<string, string> env)
        : IFreshEnvironmentProvider
    {
        public IReadOnlyDictionary<string, string> GetFreshEnvironment() => env;

        public IReadOnlyDictionary<string, string?> BuildChildEnvironmentOverrides()
            => env.ToDictionary(static kv => kv.Key, static kv => (string?)kv.Value, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OnboardingViewModelExecutesAllStepsStreamsRedactedOutputAndClearsProxy()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        var localization = new FakeLocalizationService();
        var localizer = new ErrorCodeLocalizer(localization);
        var dispatcher = new InlineUiDispatcher();

        var orchestrator = new StubBootstrapOrchestrator((options, _) =>
        {
            options.OnProgress?.Invoke(new BootstrapStepProgress(
                BootstrapStepKind.InstallScoop,
                "\x1B[36mDownloading via https://alice:topsecret@proxy.local:8080\x1B[0m"));

            for (var i = 0; i < OnboardingViewModel.MaxOutputLines + 10; i++)
            {
                options.OnOutputLine?.Invoke(new ProcessOutputLine(
                    $"\x1B[32mline-{i} https://bob:secretpw@mirror.local/scoop\x1B[0m",
                    IsStandardError: false));
            }

            IReadOnlyList<BootstrapStepResult> steps =
            [
                new BootstrapStepResult(BootstrapStepKind.ProxySetup, BootstrapStepStatus.Succeeded, "Proxy applied"),
                new BootstrapStepResult(BootstrapStepKind.InstallScoop, BootstrapStepStatus.Succeeded, "Scoop installed"),
                new BootstrapStepResult(BootstrapStepKind.PrerequisitesAndVfox, BootstrapStepStatus.Succeeded, "vfox ready"),
                new BootstrapStepResult(BootstrapStepKind.ApplyBaselines, BootstrapStepStatus.Succeeded, "Baselines applied"),
            ];

            return ValueTask.FromResult(WinRackResult.Ok(new BootstrapReport(
                Succeeded: true,
                CompletedWithDegradations: false,
                ScoopReady: true,
                VfoxReady: true,
                VfoxDegraded: false,
                UacDenied: false,
                Steps: steps,
                Warnings: [])));
        });

        using var vm = new OnboardingViewModel(orchestrator, sandbox.SettingsStore, localizer, dispatcher);
        BootstrapReport? completedReport = null;
        vm.BootstrapCompleted += (_, r) => completedReport = r;

        vm.TransientProxyUrl = " http://alice:topsecret@127.0.0.1:7890 ";
        await vm.StartBootstrapCommand.ExecuteAsync(ct);

        Assert.True(vm.HasCompleted);
        Assert.True(vm.Succeeded);
        Assert.True(vm.IsCleanSuccess);
        Assert.False(vm.IsDegradedSuccess);
        Assert.False(vm.IsRunning);
        Assert.Null(vm.ErrorBanner);
        Assert.False(string.IsNullOrWhiteSpace(vm.StatusBanner));
        Assert.Null(vm.TransientProxyUrl);
        Assert.NotNull(completedReport);
        Assert.Equal(4, vm.StepResults.Count);
        Assert.Empty(vm.Warnings);
        Assert.False(vm.HasWarnings);

        Assert.True(vm.HasOutputLines);
        Assert.Equal(OnboardingViewModel.MaxOutputLines, vm.OutputLines.Count);
        Assert.All(vm.OutputLines, static line =>
        {
            Assert.DoesNotContain("\x1B", line, StringComparison.Ordinal);
            Assert.DoesNotContain("secretpw", line, StringComparison.Ordinal);
        });
        Assert.DoesNotContain("topsecret", vm.CurrentStepMessage, StringComparison.Ordinal);

        Assert.NotNull(orchestrator.LastOptions);
        Assert.Equal("http://alice:topsecret@127.0.0.1:7890", orchestrator.LastOptions.TransientProxyUrl);
        Assert.Equal(ExpectedBaselines, orchestrator.LastOptions.SelectedBaselineRuleIds);
    }

    [Fact]
    public async Task OnboardingViewModelPassesEmptyBaselineListWhenAllBaselinesUnchecked()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        var localizer = new ErrorCodeLocalizer(new FakeLocalizationService());
        var dispatcher = new InlineUiDispatcher();

        var orchestrator = new StubBootstrapOrchestrator((_, _) =>
            ValueTask.FromResult(WinRackResult.Ok(new BootstrapReport(
                Succeeded: true,
                CompletedWithDegradations: false,
                ScoopReady: true,
                VfoxReady: true,
                VfoxDegraded: false,
                UacDenied: false,
                Steps: [],
                Warnings: []))));

        using var vm = new OnboardingViewModel(orchestrator, sandbox.SettingsStore, localizer, dispatcher);
        vm.ApplyAria2Baseline = false;
        vm.ApplyExtractToolsBaseline = false;
        vm.ApplyExtrasBucketBaseline = false;

        await vm.StartBootstrapCommand.ExecuteAsync(ct);

        Assert.NotNull(orchestrator.LastOptions?.SelectedBaselineRuleIds);
        Assert.Empty(orchestrator.LastOptions.SelectedBaselineRuleIds);
    }

    [Fact]
    public async Task OnboardingViewModelSurfacesDegradationsCancellationValidationAndSkipPersistence()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        var localizer = new ErrorCodeLocalizer(new FakeLocalizationService());
        var dispatcher = new InlineUiDispatcher();

        var degradedOrchestrator = new StubBootstrapOrchestrator((_, _) =>
        {
            IReadOnlyList<BootstrapStepResult> steps =
            [
                new BootstrapStepResult(BootstrapStepKind.PrerequisitesAndVfox, BootstrapStepStatus.Degraded, "UAC denied; legacy vfox", WinRackErrorCode.ElevationDenied),
            ];
            IReadOnlyList<BootstrapWarning> warnings =
            [
                new BootstrapWarning(
                    BootstrapStepKind.PrerequisitesAndVfox,
                    WinRackErrorCode.ElevationDenied,
                    "UAC was declined for Developer Mode.",
                    "Enable Developer Mode manually in Windows Settings."),
            ];
            return ValueTask.FromResult(WinRackResult.Ok(new BootstrapReport(
                Succeeded: true,
                CompletedWithDegradations: true,
                ScoopReady: true,
                VfoxReady: false,
                VfoxDegraded: true,
                UacDenied: true,
                Steps: steps,
                Warnings: warnings)));
        });

        using var degradedVm = new OnboardingViewModel(degradedOrchestrator, sandbox.SettingsStore, localizer, dispatcher);
        await degradedVm.StartBootstrapCommand.ExecuteAsync(ct);

        Assert.True(degradedVm.IsDegradedSuccess);
        Assert.False(degradedVm.IsCleanSuccess);
        Assert.True(degradedVm.HasWarnings);
        Assert.Single(degradedVm.Warnings);
        Assert.False(string.IsNullOrWhiteSpace(degradedVm.StatusBanner));

        // Validation failure preserves user-entered proxy input and avoids setting HasCompleted.
        var failingOrchestrator = new StubBootstrapOrchestrator((_, _) =>
            ValueTask.FromResult(WinRackResult.Fail<BootstrapReport>(WinRackErrorCode.ValidationFailed, "Unsupported proxy scheme")));
        using var failVm = new OnboardingViewModel(failingOrchestrator, sandbox.SettingsStore, localizer, dispatcher);
        failVm.TransientProxyUrl = "ftp://invalid.local:21";
        await failVm.StartBootstrapCommand.ExecuteAsync(ct);

        Assert.False(failVm.HasCompleted);
        Assert.False(string.IsNullOrWhiteSpace(failVm.ErrorBanner));
        Assert.Equal("ftp://invalid.local:21", failVm.TransientProxyUrl);

        // Live cancellation stops waiting orchestrator and surfaces cancellation message.
        var runStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellableOrchestrator = new StubBootstrapOrchestrator(async (_, runCt) =>
        {
            runStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, runCt);
            return WinRackResult.Fail<BootstrapReport>(WinRackErrorCode.Cancelled, "cancelled");
        });
        using var cancelVm = new OnboardingViewModel(cancellableOrchestrator, sandbox.SettingsStore, localizer, dispatcher);
        var runTask = cancelVm.StartBootstrapCommand.ExecuteAsync(ct);
        await runStarted.Task.WaitAsync(ct);

        Assert.True(cancelVm.CanCancelBootstrap);
        cancelVm.CancelBootstrapCommand.Execute(null);
        await runTask.WaitAsync(ct);

        Assert.False(cancelVm.IsRunning);
        Assert.False(string.IsNullOrWhiteSpace(cancelVm.ErrorBanner));

        // Skip persists hasCompletedOnboarding = true on disk and fires CloseRequested.
        var closeCount = 0;
        cancelVm.CloseRequested += (_, _) => closeCount++;
        await cancelVm.SkipOnboardingCommand.ExecuteAsync(ct);
        Assert.Equal(1, closeCount);

        var loadedAfterSkip = await sandbox.SettingsStore.LoadReadOnlyNoRepairAsync(ct);
        Assert.True(loadedAfterSkip.TryGetSuccess(out var settingsLoaded));
        Assert.True(settingsLoaded.Settings.HasCompletedOnboarding);

        cancelVm.FinishAndEnterAppCommand.Execute(null);
        Assert.Equal(2, closeCount);
    }

    [Fact]
    public async Task OnboardingViewModelTracksTaskDrawerAndCancelsSafelyOnDisposeMidRun()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        var localizer = new ErrorCodeLocalizer(new FakeLocalizationService());
        var dispatcher = new InlineUiDispatcher();
        var clipboard = new FakeClipboardService();
        using var taskDrawer = new TaskDrawerViewModel(dispatcher, clipboard, localizer, sandbox.TimeProvider);

        var startedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waitHandleAccessibleAfterDispose = false;
        var callbackRegisteredAfterDispose = false;

        var orchestrator = new StubBootstrapOrchestrator(async (_, runToken) =>
        {
            Assert.True(taskDrawer.HasActiveBlockingOperation);
            startedTcs.TrySetResult();

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, runToken);
            }
            catch (OperationCanceledException)
            {
                // Verify linked CTS remains undisposed until StartBootstrapAsync exits.
                waitHandleAccessibleAfterDispose = runToken.WaitHandle.WaitOne(0);
                using var registration = runToken.Register(static () => { });
                callbackRegisteredAfterDispose = true;
            }

            return WinRackResult.Fail<BootstrapReport>(WinRackErrorCode.Cancelled, "cancelled on dispose");
        });

        using var vm = new OnboardingViewModel(orchestrator, sandbox.SettingsStore, localizer, dispatcher, taskDrawer);
        var runTask = vm.StartBootstrapCommand.ExecuteAsync(ct);
        await startedTcs.Task.WaitAsync(ct);

        Assert.True(taskDrawer.HasActiveBlockingOperation);
        vm.Dispose();

        await runTask.WaitAsync(ct);
        Assert.True(waitHandleAccessibleAfterDispose);
        Assert.True(callbackRegisteredAfterDispose);
        Assert.False(taskDrawer.HasActiveBlockingOperation);
    }

    [Fact]
    public async Task AiCliViewModelLoadsPackagedAndFallbackSkillCopiesAndExportsAtomically()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        var localizer = new ErrorCodeLocalizer(new FakeLocalizationService());
        var dispatcher = new InlineUiDispatcher();
        var clipboard = new FakeClipboardService();
        var picker = new FakeFilePickerService();
        var shell = new FakeShellLauncher();
        using var auditWriter = new JsonlAuditLogWriter(sandbox.PathProvider, ProcessRole.Gui, sandbox.TimeProvider);
        var envProvider = new StubFreshEnvironmentProvider(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        var runner = new StubProcessRunner((_, _) => ValueTask.FromResult(WinRackResult.Fail<ProcessExecutionResult>(WinRackErrorCode.GeneralError, "unused")));

        var vmFallback = new AiCliViewModel(
            sandbox.PathProvider,
            auditWriter,
            runner,
            envProvider,
            clipboard,
            picker,
            shell,
            localizer,
            dispatcher,
            sandbox.AppDirectory);

        Assert.Equal(4, vmFallback.PolicyTiers.Count);
        Assert.Contains(vmFallback.PolicyTiers, static tier => tier.Level == HeadlessRiskLevel.L0ReadOnly && tier.TierCode == "L0");
        Assert.Contains(vmFallback.PolicyTiers, static tier => tier.Level == HeadlessRiskLevel.L3InteractiveOnly && tier.TierCode == "L3");

        await vmFallback.LoadCommand.ExecuteAsync(ct);
        Assert.False(vmFallback.IsPackagedSkillLoaded);
        Assert.Contains("winrack.exe summary --json", vmFallback.SkillPreviewText, StringComparison.Ordinal);

        // Packaged Assets/SKILL.md (with UTF-8 BOM) replaces built-in fallback cleanly with BOM stripped.
        var assetsDir = Path.Combine(sandbox.AppDirectory, "Assets");
        Directory.CreateDirectory(assetsDir);
        var packagedSkillPath = Path.Combine(assetsDir, "SKILL.md");
        const string packagedContent = "# Packaged WinRack SKILL\n\nUse `winrack.exe doctor --json`.";
        await File.WriteAllTextAsync(packagedSkillPath, packagedContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), ct);

        await vmFallback.LoadCommand.ExecuteAsync(ct);
        Assert.True(vmFallback.IsPackagedSkillLoaded);
        Assert.Equal(packagedContent, vmFallback.SkillPreviewText);
        Assert.False(vmFallback.SkillPreviewText.StartsWith('\uFEFF'));

        vmFallback.CopySkillCommand.Execute(null);
        Assert.Equal(packagedContent, clipboard.LastCopiedText);

        var exportPath = Path.Combine(sandbox.RootDirectory, "exports", "SKILL.md");
        picker.NextSaveFile = exportPath;
        await vmFallback.ExportSkillCommand.ExecuteAsync(ct);

        Assert.True(File.Exists(exportPath));
        Assert.Equal(packagedContent, await File.ReadAllTextAsync(exportPath, Utf8NoBom, ct));
        Assert.Contains(exportPath, shell.RevealedPaths);
        Assert.Null(vmFallback.ErrorBanner);

        // Cooperative cancellation during picker/write leaves ErrorBanner clear and IsBusy reset.
        using var cancelledPickerCts = new CancellationTokenSource();
        await cancelledPickerCts.CancelAsync();
        await vmFallback.ExportSkillCommand.ExecuteAsync(cancelledPickerCts.Token);
        Assert.False(vmFallback.IsBusy);

        // UNC destination path fails validation cleanly without writing files.
        picker.NextSaveFile = @"\\server\share\SKILL.md";
        await vmFallback.ExportSkillCommand.ExecuteAsync(ct);
        Assert.NotNull(vmFallback.ErrorBanner);
    }

    [Fact]
    public async Task AiCliViewModelProbesCliReadinessAcrossAppBasePathAndFailureStates()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        var localizer = new ErrorCodeLocalizer(new FakeLocalizationService());
        var dispatcher = new InlineUiDispatcher();
        using var auditWriter = new JsonlAuditLogWriter(sandbox.PathProvider, ProcessRole.Gui, sandbox.TimeProvider);

        var envWithPath = new StubFreshEnvironmentProvider(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["PATH"] = sandbox.FakePathBinDirectory,
        });

        var resultHolder = new[] { WinRackResult.Ok(new ProcessExecutionResult(0, "{\"ok\":true}", string.Empty, TimeSpan.FromMilliseconds(5))) };
        var runner = new StubProcessRunner((req, _) =>
        {
            Assert.Equal(ExpectedEnvCheckArgs, req.Arguments);
            Assert.True(req.UseFreshEnvironment);
            return ValueTask.FromResult(resultHolder[0]);
        });

        var vm = new AiCliViewModel(
            sandbox.PathProvider,
            auditWriter,
            runner,
            envWithPath,
            new FakeClipboardService(),
            new FakeFilePickerService(),
            new FakeShellLauncher(),
            localizer,
            dispatcher,
            sandbox.AppDirectory);

        // Case 1: missing everywhere.
        await vm.LoadCommand.ExecuteAsync(ct);
        Assert.False(vm.IsCliReady);
        Assert.False(vm.IsCliOnPath);
        Assert.Null(vm.CliExecutablePath);
        Assert.Empty(runner.Requests);

        // Case 2: present in app base directory only.
        var adjacentCli = Path.Combine(sandbox.AppDirectory, "winrack.exe");
        await File.WriteAllTextAsync(adjacentCli, "stub", Utf8NoBom, ct);

        await vm.LoadCommand.ExecuteAsync(ct);
        Assert.True(vm.IsCliReady);
        Assert.False(vm.IsCliOnPath);
        Assert.Equal(Path.GetFullPath(adjacentCli), vm.CliExecutablePath);

        // Case 3: another copy on fresh PATH does NOT claim IsCliOnPath for adjacent binary.
        var pathCli = Path.Combine(sandbox.FakePathBinDirectory, "winrack.exe");
        await File.WriteAllTextAsync(pathCli, "stub", Utf8NoBom, ct);

        await vm.LoadCommand.ExecuteAsync(ct);
        Assert.True(vm.IsCliReady);
        Assert.False(vm.IsCliOnPath);
        Assert.Equal(Path.GetFullPath(adjacentCli), vm.CliExecutablePath);

        // Case 4: removing adjacent copy resolves the PATH binary directly and reports IsCliOnPath = true.
        File.Delete(adjacentCli);
        await vm.LoadCommand.ExecuteAsync(ct);
        Assert.True(vm.IsCliReady);
        Assert.True(vm.IsCliOnPath);
        Assert.Equal(Path.GetFullPath(pathCli), vm.CliExecutablePath);

        // Case 5: exit code 0 with invalid JSON payload marks CLI not ready.
        resultHolder[0] = WinRackResult.Ok(new ProcessExecutionResult(0, "not json", string.Empty, TimeSpan.FromMilliseconds(5)));
        await vm.LoadCommand.ExecuteAsync(ct);
        Assert.False(vm.IsCliReady);

        // Case 6: non-zero env-check exit code marks CLI not ready.
        resultHolder[0] = WinRackResult.Ok(new ProcessExecutionResult(2, string.Empty, "broken config", TimeSpan.FromMilliseconds(5)));
        await vm.LoadCommand.ExecuteAsync(ct);
        Assert.False(vm.IsCliReady);
        Assert.Contains("2", vm.CliStatusSummary, StringComparison.Ordinal);
        Assert.Equal(5, runner.Requests.Count);
    }

    [Fact]
    public async Task AiCliViewModelLoadsAndFiltersMergedCrossRoleAuditLogs()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        var localizer = new ErrorCodeLocalizer(new FakeLocalizationService());
        var dispatcher = new InlineUiDispatcher();
        var shell = new FakeShellLauncher();
        var envProvider = new StubFreshEnvironmentProvider(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        var runner = new StubProcessRunner((_, _) => ValueTask.FromResult(WinRackResult.Fail<ProcessExecutionResult>(WinRackErrorCode.GeneralError, "unused")));

        using var guiWriter = new JsonlAuditLogWriter(sandbox.PathProvider, ProcessRole.Gui, sandbox.TimeProvider);
        using var cliWriter = new JsonlAuditLogWriter(sandbox.PathProvider, ProcessRole.Cli, sandbox.TimeProvider);
        using var uacWriter = new JsonlAuditLogWriter(sandbox.PathProvider, ProcessRole.Uac, sandbox.TimeProvider);

        Assert.True((await guiWriter.WriteAsync(new AuditLogEntry(
            new DateTimeOffset(2026, 12, 9, 10, 0, 1, TimeSpan.Zero),
            ProcessRole.Gui,
            "settings.save",
            "settings.json",
            AuditOutcome.Success,
            WinRackErrorCode.None), ct)).IsSuccess);

        Assert.True((await cliWriter.WriteAsync(new AuditLogEntry(
            new DateTimeOffset(2026, 12, 9, 10, 0, 2, TimeSpan.Zero),
            ProcessRole.Cli,
            "app.install",
            "openjdk21",
            AuditOutcome.Rejected,
            WinRackErrorCode.RequiresInteractiveGui,
            "Use sdk install instead"), ct)).IsSuccess);

        Assert.True((await uacWriter.WriteAsync(new AuditLogEntry(
            new DateTimeOffset(2026, 12, 9, 10, 0, 3, TimeSpan.Zero),
            ProcessRole.Uac,
            "uac.long-paths",
            "registry",
            AuditOutcome.Success,
            WinRackErrorCode.None), ct)).IsSuccess);

        var vm = new AiCliViewModel(
            sandbox.PathProvider,
            guiWriter,
            runner,
            envProvider,
            new FakeClipboardService(),
            new FakeFilePickerService(),
            shell,
            localizer,
            dispatcher,
            sandbox.AppDirectory);

        await vm.LoadCommand.ExecuteAsync(ct);

        Assert.Equal(3, vm.TotalAuditCount);
        Assert.Equal(3, vm.FilteredAuditCount);
        Assert.Equal(ProcessRole.Uac, vm.FilteredAuditEntries[0].Role);

        vm.SelectedRoleFilter = AuditRoleFilter.Cli;
        Assert.Equal(1, vm.FilteredAuditCount);
        Assert.Equal("openjdk21", vm.FilteredAuditEntries[0].Target);

        vm.SelectedRoleFilter = AuditRoleFilter.All;
        vm.SearchQuery = "RequiresInteractiveGui";
        Assert.Equal(1, vm.FilteredAuditCount);
        Assert.Equal("app.install", vm.FilteredAuditEntries[0].Operation);

        vm.ClearFiltersCommand.Execute(null);
        Assert.Equal(AuditRoleFilter.All, vm.SelectedRoleFilter);
        Assert.Equal(string.Empty, vm.SearchQuery);
        Assert.Equal(3, vm.FilteredAuditCount);

        vm.OpenAuditFolderCommand.Execute(null);
        Assert.Contains(Path.GetFullPath(sandbox.PathProvider.AuditDirectory), shell.RevealedPaths);
    }

    [Fact]
    public async Task SettingsViewModelExportsRealSanitizedSupportBundleWithPrivacyConfirmation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sandbox = new PresentationSandbox();
        await sandbox.SeedScoopWorkspaceAsync(ct);

        var configStore = new ScoopConfigStore(
            sandbox.ScoopPathResolver,
            sandbox.LockManager,
            AtomicFileWriter.Default,
            sandbox.ChangeJournal);
        var checkupEngine = new CheckupEngine(
            [],
            sandbox.ScoopPathResolver,
            sandbox.ScoopScanner,
            configStore,
            sandbox.SettingsStore,
            sandbox.PathProvider,
            timeProvider: sandbox.TimeProvider);

        var envProvider = new StubFreshEnvironmentProvider(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["PATH"] = sandbox.FakePathBinDirectory,
            ["PATHEXT"] = ".COM;.EXE;.BAT;.CMD",
        });
        var vfoxResolver = new VfoxPathResolver(
            sandbox.ProcessRunner,
            envProvider,
            userProfileDirectory: sandbox.UserProfileDirectory);
        var conflictAnalyzer = new PathConflictAnalyzer(
            sandbox.PathProvider,
            sandbox.ScoopPathResolver,
            vfoxResolver,
            envProvider,
            settingsStore: sandbox.SettingsStore,
            timeProvider: sandbox.TimeProvider);
        using var auditWriter = new JsonlAuditLogWriter(sandbox.PathProvider, ProcessRole.Gui, sandbox.TimeProvider);

        var exporter = new SupportBundleExporter(
            sandbox.PathProvider,
            sandbox.ScoopPathResolver,
            vfoxResolver,
            checkupEngine,
            conflictAnalyzer,
            sandbox.ShortcutCatalogService,
            auditWriter,
            sandbox.SettingsStore,
            sandbox.ScoopScanner,
            sandbox.TimeProvider,
            sandbox.UserProfileDirectory);

        var dialog = new FakeDialogService();
        var picker = new FakeFilePickerService();
        var shell = new FakeShellLauncher();
        var localizer = new ErrorCodeLocalizer(new FakeLocalizationService());
        var dispatcher = new InlineUiDispatcher();
        var updateChecker = new StubManualUpdateChecker((_, _) =>
            Task.FromResult(WinRackResult.Fail<UpdateCheckResult>(WinRackErrorCode.NetworkError, "unused")));

        var vm = new SettingsViewModel(
            sandbox.SettingsStore,
            sandbox.ChangeJournal,
            updateChecker,
            sandbox.PathProvider,
            sandbox.ScoopPathResolver,
            dialog,
            shell,
            localizer,
            dispatcher,
            appVersion: "1.0.0",
            supportBundleExporter: exporter,
            filePickerService: picker,
            timeProvider: sandbox.TimeProvider);

        Assert.True(vm.CanExportSupportBundle);

        var bundlePath = Path.Combine(sandbox.RootDirectory, "support", "bundle.zip");

        // 1. Declining confirmation aborts without invoking picker or creating a ZIP.
        dialog.NextConfirmationResult = false;
        picker.NextSaveFile = bundlePath;
        await vm.ExportSupportBundleCommand.ExecuteAsync(ct);
        Assert.Single(dialog.ConfirmationsShown);
        Assert.False(File.Exists(bundlePath));

        // 2. Cancelling save-file picker aborts cleanly.
        dialog.NextConfirmationResult = true;
        picker.NextSaveFile = null;
        await vm.ExportSupportBundleCommand.ExecuteAsync(ct);
        Assert.False(File.Exists(bundlePath));

        // 3. Confirmed export produces a valid sanitized support ZIP archive.
        picker.NextSaveFile = bundlePath;
        await vm.ExportSupportBundleCommand.ExecuteAsync(ct);

        Assert.True(File.Exists(bundlePath));
        Assert.Equal(Path.GetFullPath(bundlePath), vm.LastExportedBundlePath);
        Assert.False(string.IsNullOrWhiteSpace(vm.StatusMessage));
        Assert.Null(vm.ErrorBanner);
        Assert.Contains(Path.GetFullPath(bundlePath), shell.RevealedPaths);

        AssertSupportBundleArchiveValid(bundlePath);

        // 4. UNC output destination surfaces structured failure banner cleanly.
        picker.NextSaveFile = @"\\unc-host\share\bundle.zip";
        await vm.ExportSupportBundleCommand.ExecuteAsync(ct);
        Assert.NotNull(vm.ErrorBanner);

        // 5. Cancellation during confirmation or picker exits cleanly with IsBusy reset.
        using var cancelCts = new CancellationTokenSource();
        await cancelCts.CancelAsync();
        await vm.ExportSupportBundleCommand.ExecuteAsync(cancelCts.Token);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public void DiContainerResolvesSlice42ViewModelsAndWiresSupportBundleExporter()
    {
        using var sandbox = new PresentationSandbox();
        var services = new ServiceCollection();
        services.AddWinRackCoreFoundation(ProcessRole.Gui, sandbox.AppDirectory);
        services.AddWinRackCoreScoop();
        services.AddWinRackCoreLauncher();
        services.AddWinRackCoreVfox();
        services.AddWinRackCoreOrchestration();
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

        Assert.NotNull(scope.ServiceProvider.GetRequiredService<OnboardingViewModel>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<AiCliViewModel>());

        var settingsVm = scope.ServiceProvider.GetRequiredService<SettingsViewModel>();
        Assert.True(settingsVm.CanExportSupportBundle);
    }

    private static void AssertSupportBundleArchiveValid(string bundlePath)
    {
        using var archive = ZipFile.OpenRead(bundlePath);
        Assert.NotNull(archive.GetEntry("environment.json"));
        Assert.NotNull(archive.GetEntry("doctor.json"));
        Assert.Null(archive.GetEntry("configs/shortcuts.json"));

        using var envStream = archive.GetEntry("environment.json")!.Open();
        using var doc = JsonDocument.Parse(envStream);
        Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);
    }
}
