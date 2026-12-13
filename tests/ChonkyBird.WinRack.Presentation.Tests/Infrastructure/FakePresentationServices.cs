using System.Collections.Frozen;
using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Elevation;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Localization;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Foundation.Updates;
using ChonkyBird.WinRack.Core.Scoop.Checkup;
using ChonkyBird.WinRack.Core.Scoop.Execution;
using ChonkyBird.WinRack.Core.Scoop.Paths;
using ChonkyBird.WinRack.Core.Scoop.Scanner;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Core.Launcher.Interop;
using ChonkyBird.WinRack.Core.Launcher.Registry;
using ChonkyBird.WinRack.Core.Launcher.Services;
using Microsoft.Extensions.Time.Testing;

namespace ChonkyBird.WinRack.Presentation.Tests.Infrastructure;

public sealed class FakeLocalizationService : ILocalizationService
{
    private readonly Dictionary<string, string> _resources = [];

    public WinRackLanguage CurrentLanguage { get; set; } = WinRackLanguage.EnUs;

    public void SetResource(string key, string value)
        => _resources[key] = value;

    public string GetString(string resourceKey)
        => _resources.TryGetValue(resourceKey, out var value) ? value : resourceKey;

    public string Format(string resourceKey, params object[] args)
    {
        var template = GetString(resourceKey);
        return string.Equals(template, resourceKey, StringComparison.Ordinal) || args.Length == 0
            ? template
            : string.Format(CurrentLanguage.ResolveCulture(), template, args);
    }
}

public sealed class FakeNavigationService : INavigationService
{
    public bool NextNavigateResult { get; set; } = true;

    public AppPageKey CurrentPage { get; private set; } = AppPageKey.Overview;

    public object? CurrentParameter { get; private set; }

    public List<AppNavigationEventArgs> History { get; } = [];

    public event EventHandler<AppNavigationEventArgs>? Navigated;

    public bool NavigateTo(AppPageKey pageKey, object? parameter = null)
    {
        if (!NextNavigateResult)
        {
            return false;
        }

        CurrentPage = pageKey;
        CurrentParameter = parameter;
        var args = new AppNavigationEventArgs(pageKey, parameter);
        History.Add(args);
        Navigated?.Invoke(this, args);
        return true;
    }
}

public sealed class FakeDialogService : IDialogService
{
    public bool NextConfirmationResult { get; set; } = true;

    public string? NextPickedFolder { get; set; }

    public object? NextCustomResult { get; set; }

    public Func<object, CancellationToken, Task<object?>>? CustomDialogHandler { get; set; }

    public List<(string Title, string Message)> ConfirmationsShown { get; } = [];

    public List<(string Title, string Message, string? PrimaryActionText, string? CloseActionText)> ConfirmationPromptsShown { get; } = [];

    public List<object> CustomDialogsShown { get; } = [];

    public Task<bool> ShowConfirmationAsync(
        string title,
        string message,
        CancellationToken cancellationToken = default)
        => ShowConfirmationAsync(title, message, primaryActionText: null, closeActionText: null, cancellationToken);

    public Task<bool> ShowConfirmationAsync(
        string title,
        string message,
        string? primaryActionText,
        string? closeActionText,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ConfirmationsShown.Add((title, message));
        ConfirmationPromptsShown.Add((title, message, primaryActionText, closeActionText));
        return Task.FromResult(NextConfirmationResult);
    }

    public Task<string?> PickFolderAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(NextPickedFolder);
    }

    public async Task<TResult?> ShowCustomDialogAsync<TResult>(
        object dialogViewModel,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CustomDialogsShown.Add(dialogViewModel);
        if (CustomDialogHandler is not null)
        {
            var handled = await CustomDialogHandler(dialogViewModel, cancellationToken).ConfigureAwait(false);
            return (TResult?)handled;
        }

        return (TResult?)NextCustomResult;
    }
}

public sealed class InlineUiDispatcher : IUiDispatcher
{
    public Task EnqueueAsync(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        action();
        return Task.CompletedTask;
    }

    public Task<T> EnqueueAsync<T>(Func<T> func)
    {
        ArgumentNullException.ThrowIfNull(func);
        return Task.FromResult(func());
    }
}

public sealed class FaultingUiDispatcher(Func<int, Exception?> faultFactory) : IUiDispatcher
{
    private int _callCount;

    public Task EnqueueAsync(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        var callNumber = Interlocked.Increment(ref _callCount);
        if (faultFactory(callNumber) is { } ex)
        {
            return Task.FromException(ex);
        }

        action();
        return Task.CompletedTask;
    }

    public Task<T> EnqueueAsync<T>(Func<T> func)
    {
        ArgumentNullException.ThrowIfNull(func);
        var callNumber = Interlocked.Increment(ref _callCount);
        if (faultFactory(callNumber) is { } ex)
        {
            return Task.FromException<T>(ex);
        }

        return Task.FromResult(func());
    }
}

public sealed class FakeClipboardService : IClipboardService
{
    public string? LastCopiedText { get; private set; }

    public void SetText(string text)
        => LastCopiedText = text;
}

public sealed class FakeFilePickerService : IFilePickerService
{
    public string? NextFolder { get; set; }

    public string? NextFile { get; set; }

    public Queue<string?> FileQueue { get; } = new();

    public string? NextSaveFile { get; set; }

    public Task<string?> PickFolderAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(NextFolder);
    }

    public Task<string?> PickFileAsync(
        IReadOnlyList<string>? fileTypeFilters = null,
        CancellationToken cancellationToken = default)
    {
        _ = fileTypeFilters;
        cancellationToken.ThrowIfCancellationRequested();
        var next = FileQueue.Count > 0 ? FileQueue.Dequeue() : NextFile;
        return Task.FromResult(next);
    }

    public Task<string?> PickSaveFileAsync(
        string suggestedFileName,
        string fileTypeLabel,
        string extension,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(NextSaveFile);
    }
}

public sealed class FakeShellLauncher : IShellLauncher
{
    public List<string> RevealedPaths { get; } = [];

    public List<string> OpenedUrls { get; } = [];

    public void RevealInExplorer(string filePath)
        => RevealedPaths.Add(filePath);

    public void OpenUrl(string url)
        => OpenedUrls.Add(url);
}

public sealed class FakeAppLifetimeService : IAppLifetimeService
{
    public int GracefulExitForSelfUpdateCount { get; private set; }

    public void RequestGracefulExitForSelfUpdate()
        => GracefulExitForSelfUpdateCount++;
}

public sealed class StubCheckupEngine : ICheckupEngine
{
    public WinRackResult<CheckupReport> NextRunResult { get; set; } =
        WinRackResult.Fail<CheckupReport>(WinRackErrorCode.GeneralError, "Stub CheckupEngine report not configured.");

    public WinRackResult NextFixResult { get; set; } = WinRackResult.Ok();

    public WinRackResult NextDismissResult { get; set; } = WinRackResult.Ok();

    public List<bool> IncludeExternalCalls { get; } = [];

    public List<string> AppliedFixes { get; } = [];

    public List<(string RuleId, bool Dismissed)> DismissChanges { get; } = [];

    public ValueTask<WinRackResult<CheckupReport>> RunAsync(
        bool includeExternalScoopCheckup = false,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IncludeExternalCalls.Add(includeExternalScoopCheckup);
        return ValueTask.FromResult(NextRunResult);
    }

    public ValueTask<WinRackResult> ApplyFixAsync(string ruleId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        AppliedFixes.Add(ruleId);
        return ValueTask.FromResult(NextFixResult);
    }

    public ValueTask<WinRackResult> SetRuleDismissedAsync(
        string ruleId,
        bool dismissed,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        DismissChanges.Add((ruleId, dismissed));
        return ValueTask.FromResult(NextDismissResult);
    }
}

public sealed class StubElevationHelper(
    Func<ElevatedActionRequest, CancellationToken, ValueTask<WinRackResult<ElevatedActionResponse>>> handler)
    : IElevationHelper
{
    public List<ElevatedActionRequest> Requests { get; } = [];

    public ValueTask<WinRackResult<ElevatedActionResponse>> ExecuteAsync(
        ElevatedActionRequest request,
        CancellationToken cancellationToken = default)
    {
        Requests.Add(request);
        return handler(request, cancellationToken);
    }
}

public sealed class StubManualUpdateChecker(
    Func<string, CancellationToken, Task<WinRackResult<UpdateCheckResult>>> handler)
    : IManualUpdateChecker
{
    public List<string> RequestedVersions { get; } = [];

    public Task<WinRackResult<UpdateCheckResult>> CheckForUpdatesAsync(
        string currentVersion,
        CancellationToken cancellationToken = default)
    {
        RequestedVersions.Add(currentVersion);
        return handler(currentVersion, cancellationToken);
    }
}

public sealed class PresentationSandbox : IDisposable
{
    public PresentationSandbox()
    {
        RootDirectory = Path.Combine(Path.GetTempPath(), $"winrack-pres-test-{Guid.NewGuid():N}");
        AppDirectory = Path.Combine(RootDirectory, "app");
        UserProfileDirectory = Path.Combine(RootDirectory, "profile");
        DataHomeDirectory = Path.Combine(RootDirectory, "winrack-home");
        ScoopUserRoot = Path.Combine(RootDirectory, "scoop-user");
        ScoopGlobalRoot = Path.Combine(RootDirectory, "scoop-global");
        FakePathBinDirectory = Path.Combine(RootDirectory, "fake-path-bin");
        CommandCaptureFilePath = Path.Combine(RootDirectory, "scoop-commands.log");
        TestRegistryRootSubKey = $@"Software\ChonkyBirdWinRackTest\Pres-{Guid.NewGuid():N}";

        Directory.CreateDirectory(AppDirectory);
        Directory.CreateDirectory(UserProfileDirectory);
        Directory.CreateDirectory(DataHomeDirectory);
        Directory.CreateDirectory(FakePathBinDirectory);

        TimeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero));
        PathProvider = new WinRackPathProvider(
            GetEnvVar,
            AppDirectory,
            UserProfileDirectory);
        PathProvider.EnsureDirectoriesExist();

        LockManager = new FileCrossProcessLockManager(PathProvider, ProcessRole.Gui, TimeProvider);
        ChangeJournal = new FileChangeJournal(PathProvider, AtomicFileWriter.Default, TimeProvider, lockManager: LockManager);
        SettingsStore = new WinRackSettingsStore(PathProvider, LockManager, AtomicFileWriter.Default, ChangeJournal, TimeProvider);
        ScoopPathResolver = new ScoopPathResolver(GetEnvVar, UserProfileDirectory, RootDirectory);
        CatalogIndexStore = new CatalogIndexStore(PathProvider, timeProvider: TimeProvider);
        ScoopScanner = new ScoopScanner(ScoopPathResolver, CatalogIndexStore, TimeProvider);
        WorkspaceStore = new ScoopWorkspaceStore(ScoopScanner);
        ProcessRunner = new CliWrapProcessRunner(new Win32FreshEnvironmentProvider(), TimeProvider);
        ScoopCommandExecutor = new ScoopPowerShellAdapter(
            ScoopPathResolver,
            ProcessRunner,
            LockManager,
            timeProvider: TimeProvider,
            currentExecutablePath: Path.Combine(AppDirectory, "WinRack.App.exe"));

        ShortcutFileService = new NativeShortcutFileService(AtomicFileWriter.Default);
        UserPathRegistrar = new UserPathRegistrar(
            PathProvider,
            LockManager,
            ChangeJournal,
            timeProvider: TimeProvider,
            environmentSubKey: $@"{TestRegistryRootSubKey}\Environment",
            broadcastEnvironmentChange: false);
        ContextMenuRegistrar = new ClassicContextMenuRegistrar(
            LockManager,
            ChangeJournal,
            timeProvider: TimeProvider,
            classesSubKey: $@"{TestRegistryRootSubKey}\Classes");
        CollisionDetector = new AliasCollisionDetector(
            PathProvider,
            environmentOverride: () => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["PATH"] = FakePathBinDirectory,
                ["PATHEXT"] = ".COM;.EXE;.BAT;.CMD",
            });
        ShortcutCatalogService = new ShortcutCatalogService(
            PathProvider,
            LockManager,
            ShortcutFileService,
            CollisionDetector,
            AtomicFileWriter.Default,
            timeProvider: TimeProvider);
        ShortcutReconciler = new ShortcutReconciler(
            LockManager,
            ShortcutCatalogService,
            timeProvider: TimeProvider);
    }

    public string RootDirectory { get; }

    public string AppDirectory { get; }

    public string UserProfileDirectory { get; }

    public string FakePathBinDirectory { get; }

    public string TestRegistryRootSubKey { get; }

    public string DataHomeDirectory { get; }

    public string ScoopUserRoot { get; }

    public string ScoopGlobalRoot { get; }

    public string CommandCaptureFilePath { get; }

    public FakeTimeProvider TimeProvider { get; }

    public IWinRackPathProvider PathProvider { get; }

    public ICrossProcessLockManager LockManager { get; }

    public FileChangeJournal ChangeJournal { get; }

    public WinRackSettingsStore SettingsStore { get; }

    public IScoopPathResolver ScoopPathResolver { get; }

    public CatalogIndexStore CatalogIndexStore { get; }

    public ScoopScanner ScoopScanner { get; }

    public ScoopWorkspaceStore WorkspaceStore { get; }

    public IProcessRunner ProcessRunner { get; }

    public IScoopCommandExecutor ScoopCommandExecutor { get; }

    public NativeShortcutFileService ShortcutFileService { get; }

    public UserPathRegistrar UserPathRegistrar { get; }

    public ClassicContextMenuRegistrar ContextMenuRegistrar { get; }

    public AliasCollisionDetector CollisionDetector { get; }

    public ShortcutCatalogService ShortcutCatalogService { get; }

    public ShortcutReconciler ShortcutReconciler { get; }

    public async Task SeedScoopWorkspaceAsync(CancellationToken cancellationToken)
    {
        await WriteMockScoopScriptAsync(ScoopUserRoot, cancellationToken);

        // Seed installed user app 'ripgrep' with parameterized notes and homepage.
        var rgVerDir = Path.Combine(ScoopUserRoot, "apps", "ripgrep", "14.1.0");
        var rgCurDir = Path.Combine(ScoopUserRoot, "apps", "ripgrep", "current");
        Directory.CreateDirectory(rgVerDir);
        Directory.CreateDirectory(rgCurDir);
        await File.WriteAllTextAsync(
            Path.Combine(rgCurDir, "manifest.json"),
            """
            {
              "version": "14.1.0",
              "description": "Fast regex search tool",
              "homepage": "https://github.com/BurntSushi/ripgrep",
              "license": "MIT",
              "bin": "rg.exe",
              "notes": [
                "Installed $app v$version ($architecture) into $dir",
                "Persist folder: $persist_dir"
              ]
            }
            """,
            cancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(rgCurDir, "install.json"),
            """{"bucket":"main","architecture":"64bit","hold":false}""",
            cancellationToken);

        // Seed installed global app 'git' without notes and with an unsafe URL to test URL validation.
        var gitVerDir = Path.Combine(ScoopGlobalRoot, "apps", "git", "2.47.0");
        var gitCurDir = Path.Combine(ScoopGlobalRoot, "apps", "git", "current");
        Directory.CreateDirectory(gitVerDir);
        Directory.CreateDirectory(gitCurDir);
        await File.WriteAllTextAsync(
            Path.Combine(gitCurDir, "manifest.json"),
            """
            {
              "version": "2.47.0",
              "description": "Distributed version control",
              "homepage": "javascript:alert(1)",
              "license": "GPL-2.0",
              "bin": "bin/git.exe"
            }
            """,
            cancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(gitCurDir, "install.json"),
            """{"bucket":"main","architecture":"64bit","hold":true}""",
            cancellationToken);

        // Seed local bucket 'main' containing ripgrep + openjdk21 (to exercise runtime SDK boundary guard).
        var mainBucketDir = Path.Combine(ScoopUserRoot, "buckets", "main", "bucket");
        Directory.CreateDirectory(mainBucketDir);
        await File.WriteAllTextAsync(
            Path.Combine(mainBucketDir, "ripgrep.json"),
            """
            {
              "version": "14.1.0",
              "description": "Fast regex search tool",
              "homepage": "https://github.com/BurntSushi/ripgrep",
              "license": "MIT"
            }
            """,
            cancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(mainBucketDir, "openjdk21.json"),
            """
            {
              "version": "21.0.5",
              "description": "OpenJDK 21 runtime",
              "homepage": "https://jdk.java.net",
              "license": "GPL-2.0"
            }
            """,
            cancellationToken);
    }

    public async Task<string> CreateAlternateScoopRootAsync(string folderName, CancellationToken cancellationToken)
    {
        var altRoot = Path.Combine(RootDirectory, folderName);
        await WriteMockScoopScriptAsync(altRoot, cancellationToken);
        return altRoot;
    }

    public IReadOnlyList<string> ReadCapturedScoopCommands()
        => File.Exists(CommandCaptureFilePath)
            ? File.ReadAllLines(CommandCaptureFilePath)
                .Where(static line => !string.IsNullOrWhiteSpace(line))
                .ToArray()
            : [];

    private Task WriteMockScoopScriptAsync(string scoopRoot, CancellationToken cancellationToken)
    {
        var binDir = Path.Combine(scoopRoot, "apps", "scoop", "current", "bin");
        Directory.CreateDirectory(binDir);
        var escapedCapturePath = CommandCaptureFilePath.Replace("'", "''", StringComparison.Ordinal);
        var script = $$"""
            param([Parameter(ValueFromRemainingArguments=$true)][string[]]$Rest)
            $line = "$env:SCOOP|" + ($Rest -join ' ') + [Environment]::NewLine
            [System.IO.File]::AppendAllText('{{escapedCapturePath}}', $line)
            Write-Output ("Running " + ($Rest -join ' '))
            if ($Rest -contains 'failpkg') {
                [Console]::Error.WriteLine("boom")
                exit 2
            }
            exit 0
            """;
        return File.WriteAllTextAsync(Path.Combine(binDir, "scoop.ps1"), script, cancellationToken);
    }

    public void Dispose()
    {
        try
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(TestRegistryRootSubKey, throwOnMissingSubKey: false);
        }
        catch (Exception)
        {
            // Best-effort isolated HKCU test subtree cleanup.
        }

        for (var i = 0; i < 5; i++)
        {
            try
            {
                if (Directory.Exists(RootDirectory))
                {
                    Directory.Delete(RootDirectory, recursive: true);
                }

                return;
            }
            catch (IOException)
            {
                Thread.Sleep(25);
            }
            catch (UnauthorizedAccessException)
            {
                return;
            }
        }
    }

    private string? GetEnvVar(string name)
        => EnvironmentOverrides.TryGetValue(name, out var resolver)
            ? resolver(this)
            : null;

    private static readonly FrozenDictionary<string, Func<PresentationSandbox, string>> EnvironmentOverrides =
        FrozenDictionary.ToFrozenDictionary(
        [
            KeyValuePair.Create<string, Func<PresentationSandbox, string>>("WINRACK_ALLOW_CUSTOM_HOME", static _ => "1"),
            KeyValuePair.Create<string, Func<PresentationSandbox, string>>("WINRACK_HOME", static s => s.DataHomeDirectory),
            KeyValuePair.Create<string, Func<PresentationSandbox, string>>("SCOOP", static s => s.ScoopUserRoot),
            KeyValuePair.Create<string, Func<PresentationSandbox, string>>("SCOOP_GLOBAL", static s => s.ScoopGlobalRoot),
        ],
        StringComparer.OrdinalIgnoreCase);
}
