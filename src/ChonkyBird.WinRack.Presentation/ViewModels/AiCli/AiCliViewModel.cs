using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Orchestration.Security;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ChonkyBird.WinRack.Presentation.ViewModels.AiCli;

/// <summary>
/// Filter options applied to the merged cross-role audit trail in <see cref="AiCliViewModel"/>.
/// </summary>
public enum AuditRoleFilter
{
    /// <summary>
    /// Display audit records across all WinRack process roles.
    /// </summary>
    All = 0,

    /// <summary>
    /// Display audit records emitted by the interactive WinUI desktop process (<c>gui</c>).
    /// </summary>
    Gui = 1,

    /// <summary>
    /// Display audit records emitted by headless CLI invocations (<c>cli</c>).
    /// </summary>
    Cli = 2,

    /// <summary>
    /// Display audit records emitted by UAC elevated worker executions (<c>uac</c>).
    /// </summary>
    Uac = 3,
}

/// <summary>
/// Read-only display summary describing one headless CLI security tier (<c>L0</c>–<c>L3</c>).
/// </summary>
/// <param name="Level">Underlying policy tier enum value.</param>
/// <param name="TierCode">Short badge code (<c>L0</c>, <c>L1</c>, <c>L2</c>, or <c>L3</c>).</param>
/// <param name="Title">Localized tier heading.</param>
/// <param name="Description">Localized tier enforcement policy summary.</param>
/// <param name="Examples">Representative CLI subcommands or blocked operations.</param>
public sealed record HeadlessPolicyTierItem(
    HeadlessRiskLevel Level,
    string TierCode,
    string Title,
    string Description,
    string Examples);

/// <summary>
/// ViewModel powering the <c>AI &amp; CLI</c> view: headless <c>winrack.exe</c> readiness checks,
/// <c>SKILL.md</c> preview/copy/export, <c>L0</c>–<c>L3</c> guardrail matrix, and merged cross-role audit browser.
/// </summary>
public sealed partial class AiCliViewModel : ObservableObject
{
    /// <summary>
    /// Default maximum number of merged audit records retrieved per refresh.
    /// </summary>
    public const int DefaultAuditLimit = 200;

    /// <summary>
    /// Maximum UTF-8 byte size accepted when reading a packaged <c>Assets/SKILL.md</c> asset (256 KB).
    /// </summary>
    public const int MaxSkillFileBytes = 256 * 1024;

    private static readonly string[] EnvCheckArgs = ["env-check", "--json"];

    private const string DefaultSkillGuideTemplate =
        """
        # WinRack CLI (`winrack.exe`) Agent Skill

        Use `winrack.exe` synchronously with `--json` for machine-readable output. Do not edit PowerShell `$PROFILE`, `.bashrc`, CMD `AutoRun`, `HKCU\Environment\PATHEXT`, or Scoop/vfox default configs directly.

        ## Core Commands (`--json`)
        - `winrack.exe summary --json` - Compact workspace summary (`L0`, `<= 600 tokens`).
        - `winrack.exe env-check --json` - Probe WinRack, Scoop, and `vfox` readiness (`L0`).
        - `winrack.exe find <query> [--scope all|apps|installed|run] [--limit 15] [--no-cache] --json` - Search local Scoop catalog, installed apps, and shortcuts (`L0`, `<= 2,000 tokens`).
        - `winrack.exe doctor [--no-cache] [--export [<zipPath>]] --json` - Read-only environment, `vfox`, `PATH`, and launcher diagnostics (`L0`).
        - `winrack.exe launch <aliasId> --json` - Launch an allowlisted Run shortcut using fresh registry environment variables (`L1`).
        - `winrack.exe app install|update|uninstall ... --json` - Manage Scoop apps (`install` restricted to verified official `main`/`extras`/`versions` buckets; runtimes blocked with `SDK_MANAGED_BY_VFOX` -> use `sdk install`) (`L2`).
        - `winrack.exe sdk list|current|link-detect|install|use-global|unuse-global|export-toml --json` - Manage `vfox` SDKs and project `.vfox.toml` without interactive prompts (`L0`/`L2`).
        - `winrack.exe run list|add|remove|reconcile|cleanup-host --json` - Inspect shortcuts, bind/remove `ScoopManaged` aliases, prune stale entries, or clean host `PATH`/context menu traces (`L0`/`L2`).
        - `winrack.exe journal list [--limit 20] --json` - List rollback snapshots without mutating state (`L0`).

        ## Security Tiers & Exit Codes
        - `L0` Read-only | `L1` Safe shortcut launch | `L2` Guarded official-origin mutations | `L3` Interactive desktop only (`-g`/`--global`, `-p`/`--purge`, `-s`/`--skip-hash-check`, `app bucket`, third-party/tampered buckets, arbitrary local `run add`, `UserCustom` `run remove`, `sdk link`, `journal rollback`, UAC).
        - Exit codes: `0` success, `1` runtime failure, `2` invalid arguments/validation/ambiguity, `3` interactive GUI or policy guard (`REQUIRES_INTERACTIVE_GUI` / `SDK_MANAGED_BY_VFOX` / `SELF_UPDATE_REQUIRES_EXTERNAL_SHELL`), `4` lock contention (`LOCK_BUSY`), `130` cancelled.
        """;

    private readonly IWinRackPathProvider _pathProvider;
    private readonly IAuditLogWriter _auditLogWriter;
    private readonly IProcessRunner _processRunner;
    private readonly IFreshEnvironmentProvider _freshEnvironmentProvider;
    private readonly IClipboardService _clipboardService;
    private readonly IFilePickerService _filePickerService;
    private readonly IShellLauncher _shellLauncher;
    private readonly ErrorCodeLocalizer _errorCodeLocalizer;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly string _appBaseDirectory;
    private readonly bool _isInitializing;

    private IReadOnlyList<AuditLogEntry> _allAuditEntries = [];

    /// <summary>
    /// Initializes a new <see cref="AiCliViewModel"/>.
    /// </summary>
    /// <param name="pathProvider">Managed WinRack path provider.</param>
    /// <param name="auditLogWriter">Cross-role JSONL audit log reader/writer.</param>
    /// <param name="processRunner">Supervised process runner used for <c>winrack.exe env-check --json</c> probing.</param>
    /// <param name="freshEnvironmentProvider">Registry-backed environment provider for discovering <c>PATH</c> tools.</param>
    /// <param name="clipboardService">System clipboard abstraction.</param>
    /// <param name="filePickerService">Native save-file picker abstraction.</param>
    /// <param name="shellLauncher">Shell folder reveal service.</param>
    /// <param name="errorCodeLocalizer">Error code and UI localization helper.</param>
    /// <param name="uiDispatcher">UI thread dispatcher.</param>
    /// <param name="appBaseDirectory">Optional application base directory override for testing; defaults to <see cref="AppContext.BaseDirectory"/>.</param>
    public AiCliViewModel(
        IWinRackPathProvider pathProvider,
        IAuditLogWriter auditLogWriter,
        IProcessRunner processRunner,
        IFreshEnvironmentProvider freshEnvironmentProvider,
        IClipboardService clipboardService,
        IFilePickerService filePickerService,
        IShellLauncher shellLauncher,
        ErrorCodeLocalizer errorCodeLocalizer,
        IUiDispatcher uiDispatcher,
        string? appBaseDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(pathProvider);
        ArgumentNullException.ThrowIfNull(auditLogWriter);
        ArgumentNullException.ThrowIfNull(processRunner);
        ArgumentNullException.ThrowIfNull(freshEnvironmentProvider);
        ArgumentNullException.ThrowIfNull(clipboardService);
        ArgumentNullException.ThrowIfNull(filePickerService);
        ArgumentNullException.ThrowIfNull(shellLauncher);
        ArgumentNullException.ThrowIfNull(errorCodeLocalizer);
        ArgumentNullException.ThrowIfNull(uiDispatcher);

        _pathProvider = pathProvider;
        _auditLogWriter = auditLogWriter;
        _processRunner = processRunner;
        _freshEnvironmentProvider = freshEnvironmentProvider;
        _clipboardService = clipboardService;
        _filePickerService = filePickerService;
        _shellLauncher = shellLauncher;
        _errorCodeLocalizer = errorCodeLocalizer;
        _uiDispatcher = uiDispatcher;
        _appBaseDirectory = string.IsNullOrWhiteSpace(appBaseDirectory)
            ? AppContext.BaseDirectory
            : appBaseDirectory;

        PolicyTiers = BuildPolicyTiers(_errorCodeLocalizer.Localization);

        _isInitializing = true;
        IsBusy = false;
        IsCliReady = false;
        IsCliOnPath = false;
        CliExecutablePath = null;
        CliStatusSummary = _errorCodeLocalizer.Localization.GetStringOrFallback(
            "AiCli_CliStatus_Checking",
            "Checking winrack.exe availability...");
        SkillSourceSummary = _errorCodeLocalizer.Localization.GetStringOrFallback(
            "AiCli_SkillSource_Builtin",
            "Using built-in SKILL.md reference guide");
        SkillPreviewText = DefaultSkillGuideTemplate.TrimEnd();
        IsPackagedSkillLoaded = false;
        SearchQuery = string.Empty;
        SelectedRoleFilter = AuditRoleFilter.All;
        TotalAuditCount = 0;
        FilteredAuditCount = 0;
        StatusMessage = null;
        ErrorBanner = null;
        _isInitializing = false;
    }

    /// <summary>
    /// Gets the managed directory storing role-sharded JSONL audit logs.
    /// </summary>
    public string AuditDirectory => _pathProvider.AuditDirectory;

    /// <summary>
    /// Gets the localized <c>L0</c>–<c>L3</c> headless security guardrail tiers.
    /// </summary>
    public IReadOnlyList<HeadlessPolicyTierItem> PolicyTiers { get; }

    /// <summary>
    /// Gets the currently filtered cross-role audit log entries ordered newest first.
    /// </summary>
    public ObservableCollection<AuditLogEntry> FilteredAuditEntries { get; } = [];

    /// <summary>
    /// Gets a value indicating whether data loading or <c>SKILL.md</c> export is in progress.
    /// </summary>
    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    /// <summary>
    /// Gets a value indicating whether <c>winrack.exe</c> was located and responded to <c>env-check --json</c>.
    /// </summary>
    [ObservableProperty]
    public partial bool IsCliReady { get; set; }

    /// <summary>
    /// Gets a value indicating whether <c>winrack.exe</c> was discovered on fresh Registry <c>PATH</c>.
    /// </summary>
    [ObservableProperty]
    public partial bool IsCliOnPath { get; set; }

    /// <summary>
    /// Gets the validated local executable path probed for <c>winrack.exe</c>, if found.
    /// </summary>
    [ObservableProperty]
    public partial string? CliExecutablePath { get; set; }

    /// <summary>
    /// Gets a localized summary describing <c>winrack.exe</c> probe and <c>PATH</c> status.
    /// </summary>
    [ObservableProperty]
    public partial string CliStatusSummary { get; set; }

    /// <summary>
    /// Gets a localized description indicating whether <c>SkillPreviewText</c> came from <c>Assets\SKILL.md</c> or the built-in template.
    /// </summary>
    [ObservableProperty]
    public partial string SkillSourceSummary { get; set; }

    /// <summary>
    /// Gets the complete <c>SKILL.md</c> instruction document ready for preview, copy, or file export.
    /// </summary>
    [ObservableProperty]
    public partial string SkillPreviewText { get; set; }

    /// <summary>
    /// Gets a value indicating whether <see cref="SkillPreviewText"/> was loaded from packaged <c>Assets\SKILL.md</c>.
    /// </summary>
    [ObservableProperty]
    public partial bool IsPackagedSkillLoaded { get; set; }

    /// <summary>
    /// Gets or sets the live case-insensitive filter text applied across audit entries.
    /// </summary>
    [ObservableProperty]
    public partial string SearchQuery { get; set; }

    /// <summary>
    /// Gets or sets the active process-role filter for audit history.
    /// </summary>
    [ObservableProperty]
    public partial AuditRoleFilter SelectedRoleFilter { get; set; }

    /// <summary>
    /// Gets the total count of merged audit entries loaded before filtering.
    /// </summary>
    [ObservableProperty]
    public partial int TotalAuditCount { get; set; }

    /// <summary>
    /// Gets the count of audit entries currently displayed after filtering.
    /// </summary>
    [ObservableProperty]
    public partial int FilteredAuditCount { get; set; }

    /// <summary>
    /// Gets a localized informational banner message after copy or export actions.
    /// </summary>
    [ObservableProperty]
    public partial string? StatusMessage { get; set; }

    /// <summary>
    /// Gets a localized error message if loading audit logs or exporting <c>SKILL.md</c> failed.
    /// </summary>
    [ObservableProperty]
    public partial string? ErrorBanner { get; set; }

    /// <summary>
    /// Gets a value indicating whether busy operations (<c>LoadCommand</c>, <c>ExportSkillCommand</c>) can currently run.
    /// </summary>
    public bool CanRunBusyOperation => !IsBusy;

    partial void OnIsBusyChanged(bool value)
    {
        _ = value;
        if (!_isInitializing)
        {
            OnPropertyChanged(nameof(CanRunBusyOperation));
            LoadCommand.NotifyCanExecuteChanged();
            ExportSkillCommand.NotifyCanExecuteChanged();
        }
    }

    partial void OnSearchQueryChanged(string value)
    {
        _ = value;
        if (!_isInitializing)
        {
            ApplyAuditFilter();
        }
    }

    partial void OnSelectedRoleFilterChanged(AuditRoleFilter value)
    {
        _ = value;
        if (!_isInitializing)
        {
            ApplyAuditFilter();
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunBusyOperation))]
    private async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        await _uiDispatcher.EnqueueAsync(() =>
        {
            IsBusy = true;
            ErrorBanner = null;
        }).ConfigureAwait(false);

        try
        {
            var cliProbeTask = Task.Run(() => ProbeCliReadinessAsync(cancellationToken), cancellationToken);
            var skillLoadTask = Task.Run(() => TryLoadPackagedSkillAsync(cancellationToken), cancellationToken);
            var auditReadTask = Task.Run(() => _auditLogWriter.ReadMergedAsync(DefaultAuditLimit, cancellationToken), cancellationToken);

            await Task.WhenAll(cliProbeTask, skillLoadTask, auditReadTask).ConfigureAwait(false);

            var cliStatus = await cliProbeTask.ConfigureAwait(false);
            var skillLoad = await skillLoadTask.ConfigureAwait(false);
            var auditResult = await auditReadTask.ConfigureAwait(false);

            await _uiDispatcher.EnqueueAsync(() =>
            {
                IsCliReady = cliStatus.IsReady;
                IsCliOnPath = cliStatus.IsOnPath;
                CliExecutablePath = cliStatus.ExecutablePath;
                CliStatusSummary = cliStatus.Summary;

                IsPackagedSkillLoaded = skillLoad.FromPackagedAsset;
                SkillPreviewText = skillLoad.Content;
                SkillSourceSummary = skillLoad.Summary;

                if (auditResult.TryGetSuccess(out var entries))
                {
                    _allAuditEntries = entries;
                    TotalAuditCount = entries.Count;
                }
                else if (auditResult.TryGetFailure(out var auditFailure))
                {
                    _allAuditEntries = [];
                    TotalAuditCount = 0;
                    ErrorBanner = _errorCodeLocalizer.FormatFailure(auditFailure);
                }

                ApplyAuditFilter();
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore cooperative cancellation when navigating away mid-refresh.
        }
        finally
        {
            await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() => IsBusy = false).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private void CopySkill()
    {
        _clipboardService.SetText(SkillPreviewText);
        ErrorBanner = null;
        StatusMessage = _errorCodeLocalizer.Localization.GetStringOrFallback(
            "AiCli_Skill_Copied",
            "Copied SKILL.md instructions to clipboard.");
    }

    [RelayCommand(CanExecute = nameof(CanRunBusyOperation))]
    private async Task ExportSkillAsync(CancellationToken cancellationToken = default)
    {
        var markedBusy = false;
        try
        {
            var filterLabel = _errorCodeLocalizer.Localization.GetStringOrFallback(
                "AiCli_Skill_SaveFilterLabel",
                "Markdown Document");
            var pickedPath = await _filePickerService.PickSaveFileAsync(
                "SKILL.md",
                filterLabel,
                ".md",
                cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(pickedPath))
            {
                return;
            }

            if (!LocalPathGuard.TryNormalizeLocalPath(pickedPath, out var safeTargetPath))
            {
                await _uiDispatcher.EnqueueAsync(() =>
                {
                    StatusMessage = null;
                    ErrorBanner = _errorCodeLocalizer.GetErrorMessage(WinRackErrorCode.ValidationFailed);
                }).ConfigureAwait(false);
                return;
            }

            var contentToExport = string.Empty;
            await _uiDispatcher.EnqueueAsync(() =>
            {
                IsBusy = true;
                markedBusy = true;
                ErrorBanner = null;
                StatusMessage = null;
                contentToExport = SkillPreviewText;
            }).ConfigureAwait(false);

            await Task.Run(
                () => AtomicFileWriter.Default.WriteAllTextAsync(safeTargetPath, contentToExport, cancellationToken),
                cancellationToken).ConfigureAwait(false);

            await _uiDispatcher.EnqueueAsync(() =>
            {
                StatusMessage = _errorCodeLocalizer.Localization.FormatOrFallback(
                    "AiCli_Skill_Exported",
                    string.Format(CultureInfo.CurrentCulture, "Exported SKILL.md to {0}.", safeTargetPath),
                    safeTargetPath);
                _shellLauncher.RevealInExplorer(safeTargetPath);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore user cancellation across picker or file write.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            var failure = new WinRackFailure(WinRackErrorCode.GeneralError, ex.Message);
            await _uiDispatcher.EnqueueAsync(() => ErrorBanner = _errorCodeLocalizer.FormatFailure(failure))
                .ConfigureAwait(false);
        }
        finally
        {
            if (markedBusy)
            {
                await _uiDispatcher.TryEnqueueIgnoringShutdownAsync(() => IsBusy = false).ConfigureAwait(false);
            }
        }
    }

    [RelayCommand]
    private void OpenAuditFolder()
    {
        var target = LocalPathGuard.TryNormalizeLocalPath(_pathProvider.AuditDirectory, out var safeAuditDir) &&
                     Directory.Exists(safeAuditDir)
            ? safeAuditDir
            : _pathProvider.LogsDirectory;

        if (LocalPathGuard.TryNormalizeLocalPath(target, out var safeRevealPath))
        {
            _shellLauncher.RevealInExplorer(safeRevealPath);
        }
    }

    [RelayCommand]
    private void ClearFilters()
    {
        SearchQuery = string.Empty;
        SelectedRoleFilter = AuditRoleFilter.All;
    }

    private void ApplyAuditFilter()
    {
        var query = SearchQuery.Trim();
        var hasQuery = !string.IsNullOrEmpty(query);

        FilteredAuditEntries.Clear();
        foreach (var entry in _allAuditEntries)
        {
            if (!MatchesRoleFilter(entry.Role, SelectedRoleFilter))
            {
                continue;
            }

            if (hasQuery && !MatchesSearchQuery(entry, query))
            {
                continue;
            }

            FilteredAuditEntries.Add(entry);
        }

        FilteredAuditCount = FilteredAuditEntries.Count;
    }

    private async Task<CliProbeSnapshot> ProbeCliReadinessAsync(CancellationToken cancellationToken)
    {
        var adjacentCandidate = Path.Combine(_appBaseDirectory, "winrack.exe");
        var adjacentPath = LocalPathGuard.TryNormalizeLocalPath(adjacentCandidate, out var safeAdjacent) &&
                           File.Exists(safeAdjacent)
            ? safeAdjacent
            : null;

        var (_, pathCandidate) = FindCliOnFreshPath();
        var exePath = adjacentPath ?? pathCandidate;
        if (exePath is null)
        {
            return new CliProbeSnapshot(
                IsReady: false,
                IsOnPath: false,
                ExecutablePath: null,
                Summary: _errorCodeLocalizer.Localization.GetStringOrFallback(
                    "AiCli_CliStatus_Missing",
                    "winrack.exe was not found next to WinRack.App.exe or on User/System PATH."));
        }

        var isOnPath = pathCandidate is not null &&
                       string.Equals(exePath, pathCandidate, StringComparison.OrdinalIgnoreCase);

        var probeResult = await _processRunner.RunAsync(
            new ProcessExecutionRequest
            {
                FilePath = exePath,
                Arguments = EnvCheckArgs,
                Timeout = ProcessExecutionRequest.DefaultShortProbeTimeout,
                UseFreshEnvironment = true,
            },
            cancellationToken).ConfigureAwait(false);

        if (probeResult.TryGetSuccess(out var execResult))
        {
            if (execResult.ExitCode == 0 && HasValidEnvCheckPayload(execResult.StandardOutput))
            {
                var summary = isOnPath
                    ? _errorCodeLocalizer.Localization.GetStringOrFallback(
                        "AiCli_CliStatus_ReadyOnPath",
                        "winrack.exe is ready and directly callable on PATH.")
                    : _errorCodeLocalizer.Localization.GetStringOrFallback(
                        "AiCli_CliStatus_ReadyNotOnPath",
                        "winrack.exe is ready alongside WinRack, but its folder is not yet on PATH.");
                return new CliProbeSnapshot(true, isOnPath, exePath, summary);
            }

            var exitDetail = execResult.ExitCode == 0
                ? _errorCodeLocalizer.Localization.GetStringOrFallback(
                    "AiCli_CliStatus_InvalidJson",
                    "invalid JSON response")
                : _errorCodeLocalizer.Localization.FormatOrFallback(
                    "AiCli_CliStatus_ExitCodeFormat",
                    string.Format(CultureInfo.InvariantCulture, "exit code {0}", execResult.ExitCode),
                    execResult.ExitCode);
            var exitSummary = _errorCodeLocalizer.Localization.FormatOrFallback(
                "AiCli_CliStatus_ProbeFailed",
                string.Format(CultureInfo.CurrentCulture, "Found winrack.exe, but env-check --json failed ({0}).", exitDetail),
                exitDetail);
            return new CliProbeSnapshot(false, isOnPath, exePath, exitSummary);
        }

        probeResult.TryGetFailure(out var failure);
        var detail = SensitiveDataRedactor.Redact(failure.Detail ?? failure.Code.ToString());

        var failedSummary = _errorCodeLocalizer.Localization.FormatOrFallback(
            "AiCli_CliStatus_ProbeFailed",
            string.Format(CultureInfo.CurrentCulture, "Found winrack.exe, but env-check --json failed ({0}).", detail),
            detail);
        return new CliProbeSnapshot(false, isOnPath, exePath, failedSummary);
    }

    private (bool IsOnPath, string? CandidatePath) FindCliOnFreshPath()
    {
        var freshEnv = _freshEnvironmentProvider.GetFreshEnvironment();
        var rawPath = freshEnv
            .Where(static pair => string.Equals(pair.Key, "PATH", StringComparison.OrdinalIgnoreCase))
            .Select(static pair => pair.Value)
            .FirstOrDefault();

        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return (false, null);
        }

        foreach (var segment in rawPath.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var unquoted = segment.Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(unquoted))
            {
                continue;
            }

            var candidate = Path.Combine(unquoted, "winrack.exe");
            if (LocalPathGuard.TryNormalizeLocalPath(candidate, out var safeCandidate) &&
                File.Exists(safeCandidate))
            {
                return (true, safeCandidate);
            }
        }

        return (false, null);
    }

    private async Task<SkillLoadSnapshot> TryLoadPackagedSkillAsync(CancellationToken cancellationToken)
    {
        var packagedCandidate = Path.Combine(_appBaseDirectory, "Assets", "SKILL.md");
        if (LocalPathGuard.TryNormalizeLocalPath(packagedCandidate, out var safeSkillPath))
        {
            try
            {
                if (File.Exists(safeSkillPath))
                {
                    var text = await ReadBoundedUtf8TextAsync(safeSkillPath, MaxSkillFileBytes, cancellationToken)
                        .ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        var packagedSummary = _errorCodeLocalizer.Localization.FormatOrFallback(
                            "AiCli_SkillSource_Packaged",
                            string.Format(CultureInfo.CurrentCulture, "Loaded packaged asset: {0}", safeSkillPath),
                            safeSkillPath);
                        return new SkillLoadSnapshot(true, text.TrimEnd(), packagedSummary);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or DecoderFallbackException)
            {
                // Fall back to the canonical built-in SKILL.md reference guide when the asset cannot be read safely.
            }
        }

        return new SkillLoadSnapshot(
            false,
            DefaultSkillGuideTemplate.TrimEnd(),
            _errorCodeLocalizer.Localization.GetStringOrFallback(
                "AiCli_SkillSource_Builtin",
                "Using built-in SKILL.md reference guide"));
    }

    private static async Task<string?> ReadBoundedUtf8TextAsync(
        string filePath,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        using var memory = new MemoryStream();
        var buffer = new byte[4096];
        while (true)
        {
            var remaining = maxBytes - (int)memory.Length;
            if (remaining <= 0)
            {
                var probe = new byte[1];
                if (await stream.ReadAsync(probe.AsMemory(0, 1), cancellationToken).ConfigureAwait(false) > 0)
                {
                    return null;
                }

                break;
            }

            var toRead = Math.Min(buffer.Length, remaining);
            var bytesRead = await stream.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
            if (bytesRead <= 0)
            {
                break;
            }

            await memory.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken).ConfigureAwait(false);
        }

        var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        return strictUtf8.GetString(memory.GetBuffer(), 0, (int)memory.Length).TrimStart('\uFEFF');
    }

    private static bool HasValidEnvCheckPayload(string? standardOutput)
    {
        if (string.IsNullOrWhiteSpace(standardOutput))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(standardOutput);
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                   doc.RootElement.TryGetProperty("ok", out var okProperty) &&
                   okProperty.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool MatchesRoleFilter(ProcessRole role, AuditRoleFilter filter) => filter switch
    {
        AuditRoleFilter.Gui => role == ProcessRole.Gui,
        AuditRoleFilter.Cli => role == ProcessRole.Cli,
        AuditRoleFilter.Uac => role == ProcessRole.Uac,
        _ => true,
    };

    private static bool MatchesSearchQuery(AuditLogEntry entry, string query)
        => entry.Operation.Contains(query, StringComparison.OrdinalIgnoreCase)
           || entry.Target.Contains(query, StringComparison.OrdinalIgnoreCase)
           || (entry.Detail?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
           || entry.Outcome.ToString().Contains(query, StringComparison.OrdinalIgnoreCase)
           || entry.ErrorCode.ToString().Contains(query, StringComparison.OrdinalIgnoreCase)
           || entry.Role.ToString().Contains(query, StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<HeadlessPolicyTierItem> BuildPolicyTiers(ILocalizationService localization)
        =>
        [
            new HeadlessPolicyTierItem(
                HeadlessRiskLevel.L0ReadOnly,
                "L0",
                localization.GetStringOrFallback("AiCli_Policy_L0_Title", "Read-Only Queries & Diagnostics"),
                localization.GetStringOrFallback("AiCli_Policy_L0_Description", "Lock-free inspection of installed apps, local Scoop catalog, vfox SDKs, audit history, and environment health."),
                "summary, find, doctor, journal, env-check, app list, sdk list, run list"),
            new HeadlessPolicyTierItem(
                HeadlessRiskLevel.L1SafeLaunch,
                "L1",
                localization.GetStringOrFallback("AiCli_Policy_L1_Title", "Allowlisted Shortcut Launch"),
                localization.GetStringOrFallback("AiCli_Policy_L1_Description", "Launches only registered WinRack Run alias entries after rebuilding a clean environment block from the Windows Registry."),
                "launch <aliasId>"),
            new HeadlessPolicyTierItem(
                HeadlessRiskLevel.L2GuardedWrite,
                "L2",
                localization.GetStringOrFallback("AiCli_Policy_L2_Title", "Guarded Headless Mutations"),
                localization.GetStringOrFallback("AiCli_Policy_L2_Description", "Requires domain locks and verifies official ScoopInstaller .git/config remotes; redirects developer runtimes from app install to sdk install."),
                "app install|uninstall|update (main/extras/versions), sdk install|uninstall|use|unuse, run reconcile"),
            new HeadlessPolicyTierItem(
                HeadlessRiskLevel.L3InteractiveOnly,
                "L3",
                localization.GetStringOrFallback("AiCli_Policy_L3_Title", "Interactive Desktop Only (Blocked in CLI)"),
                localization.GetStringOrFallback("AiCli_Policy_L3_Description", "Rejected cleanly with REQUIRES_INTERACTIVE_GUI (exit code 3) and must be confirmed inside the WinRack desktop app."),
                "third-party buckets, --global / --purge / --skip-hash-check, run add, vfox link, UAC, journal rollback"),
        ];

    private sealed record CliProbeSnapshot(
        bool IsReady,
        bool IsOnPath,
        string? ExecutablePath,
        string Summary);

    private sealed record SkillLoadSnapshot(
        bool FromPackagedAsset,
        string Content,
        string Summary);
}
