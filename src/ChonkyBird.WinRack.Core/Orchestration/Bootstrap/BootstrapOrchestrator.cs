using System.Collections.Frozen;
using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Orchestration.Diagnostics;
using ChonkyBird.WinRack.Core.Scoop.Checkup;
using ChonkyBird.WinRack.Core.Scoop.Checkup.Rules;
using ChonkyBird.WinRack.Core.Scoop.Execution;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Core.Scoop.Paths;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Core.Vfox.Paths;

namespace ChonkyBird.WinRack.Core.Orchestration.Bootstrap;

/// <summary>
/// Identifies the four sequential phases of WinRack cold-start onboarding orchestration.
/// </summary>
public enum BootstrapStepKind
{
    /// <summary>
    /// Step 1: Optional transient proxy validation and secure environment propagation.
    /// </summary>
    ProxySetup = 0,

    /// <summary>
    /// Step 2: Automated Scoop detection and single-invocation <c>get.scoop.sh</c> installation.
    /// </summary>
    InstallScoop = 1,

    /// <summary>
    /// Step 3: Elevated Windows prerequisites (<c>LongPaths</c> / <c>DeveloperMode</c>) and <c>vfox &gt;= 1.1.0</c> readiness.
    /// </summary>
    PrerequisitesAndVfox = 2,

    /// <summary>
    /// Step 4: Application of selected Scoop optimization baselines and onboarding completion persistence.
    /// </summary>
    ApplyBaselines = 3,
}

/// <summary>
/// Execution status reported for an individual <see cref="BootstrapStepKind"/>.
/// </summary>
public enum BootstrapStepStatus
{
    /// <summary>
    /// Step completed without degradation.
    /// </summary>
    Succeeded = 0,

    /// <summary>
    /// Step was already satisfied or skipped by user selection.
    /// </summary>
    Skipped = 1,

    /// <summary>
    /// Step completed with non-fatal degradations (for example UAC declined or <c>vfox &lt; 1.1.0</c>).
    /// </summary>
    Degraded = 2,

    /// <summary>
    /// Blocking step failed and halted downstream onboarding completion.
    /// </summary>
    Failed = 3,
}

/// <summary>
/// Live progress update emitted as <see cref="IBootstrapOrchestrator"/> advances across steps.
/// </summary>
/// <param name="Step">Active bootstrap step.</param>
/// <param name="Message">Sanitized status message.</param>
public sealed record BootstrapStepProgress(BootstrapStepKind Step, string Message);

/// <summary>
/// Non-fatal degradation warning surfaced during cold-start onboarding.
/// </summary>
/// <param name="Step">Bootstrap step that emitted the warning.</param>
/// <param name="ErrorCode">Canonical WinRack error code classifying the warning.</param>
/// <param name="Message">Sanitized human-readable warning detail.</param>
/// <param name="RemediationHint">Optional manual recovery command or hint.</param>
public sealed record BootstrapWarning(
    BootstrapStepKind Step,
    WinRackErrorCode ErrorCode,
    string Message,
    string? RemediationHint = null);

/// <summary>
/// Summary outcome for one step of <see cref="BootstrapReport"/>.
/// </summary>
/// <param name="Step">Executed bootstrap step.</param>
/// <param name="Status">Result status.</param>
/// <param name="Summary">Sanitized step summary.</param>
/// <param name="ErrorCode">Associated error code if degraded or failed.</param>
public sealed record BootstrapStepResult(
    BootstrapStepKind Step,
    BootstrapStepStatus Status,
    string Summary,
    WinRackErrorCode ErrorCode = WinRackErrorCode.None);

/// <summary>
/// User-selectable configuration options controlling <see cref="IBootstrapOrchestrator.ExecuteAsync"/>.
/// </summary>
public sealed record BootstrapOptions
{
    /// <summary>
    /// Gets an optional transient HTTP/HTTPS/SOCKS proxy URI passed solely via process environment variables
    /// (<c>HTTP_PROXY</c> / <c>HTTPS_PROXY</c>) during bootstrap downloads without appearing in CLI args or logs.
    /// </summary>
    public string? TransientProxyUrl { get; init; }

    /// <summary>
    /// Gets a value indicating whether missing Scoop should be installed automatically via <c>get.scoop.sh</c>.
    /// </summary>
    public bool InstallScoopIfMissing { get; init; } = true;

    /// <summary>
    /// Gets a value indicating whether <c>baseline.long-paths</c> should be enabled via UAC during Step 3.
    /// </summary>
    public bool EnableLongPaths { get; init; } = true;

    /// <summary>
    /// Gets a value indicating whether <c>baseline.developer-mode</c> should be enabled via UAC during Step 3.
    /// </summary>
    public bool EnableDeveloperMode { get; init; } = true;

    /// <summary>
    /// Gets a value indicating whether missing <c>vfox</c> should be installed idempotently via Scoop.
    /// </summary>
    public bool InstallVfoxIfMissing { get; init; } = true;

    /// <summary>
    /// Gets a value indicating whether an outdated Scoop-managed <c>vfox (&lt; 1.1.0)</c> should be upgraded automatically.
    /// </summary>
    public bool UpgradeOutdatedVfox { get; init; }

    /// <summary>
    /// Gets the baseline rule identifiers to apply in Step 4; when <see langword="null"/>, applies
    /// <c>baseline.aria2</c>, <c>baseline.extract-tools</c>, and <c>baseline.extras-bucket</c>.
    /// </summary>
    public IReadOnlyList<string>? SelectedBaselineRuleIds { get; init; }

    /// <summary>
    /// Gets a value indicating whether Step 3 installs <c>main/git</c> via Scoop when <c>git</c> is missing.
    /// Defaults to <see langword="true"/>.
    /// </summary>
    public bool InstallGitIfMissing { get; init; } = true;

    /// <summary>
    /// Gets a value indicating whether <c>hasCompletedOnboarding = true</c> is persisted after Step 4 completes.
    /// </summary>
    public bool MarkOnboardingCompleted { get; init; } = true;

    /// <summary>
    /// Gets an optional live step progress callback.
    /// </summary>
    public Action<BootstrapStepProgress>? OnProgress { get; init; }

    /// <summary>
    /// Gets an optional streaming process output callback.
    /// </summary>
    public Action<ProcessOutputLine>? OnOutputLine { get; init; }
}

/// <summary>
/// Consolidated outcome returned by <see cref="IBootstrapOrchestrator.ExecuteAsync"/>.
/// </summary>
/// <param name="Succeeded"><see langword="true"/> when onboarding completed (possibly with graceful degradations).</param>
/// <param name="CompletedWithDegradations"><see langword="true"/> when one or more non-fatal warnings occurred.</param>
/// <param name="ScoopReady"><see langword="true"/> when Scoop user root exists after bootstrap.</param>
/// <param name="VfoxReady"><see langword="true"/> when <c>vfox &gt;= 1.1.0</c> is present after bootstrap.</param>
/// <param name="VfoxDegraded"><see langword="true"/> when <c>vfox</c> is absent or below <c>v1.1.0</c>.</param>
/// <param name="UacDenied"><see langword="true"/> when the user declined or cancelled a UAC elevation prompt.</param>
/// <param name="Steps">Ordered step execution outcomes.</param>
/// <param name="Warnings">All non-fatal warnings and remediation guidance collected during bootstrap.</param>
public sealed record BootstrapReport(
    bool Succeeded,
    bool CompletedWithDegradations,
    bool ScoopReady,
    bool VfoxReady,
    bool VfoxDegraded,
    bool UacDenied,
    IReadOnlyList<BootstrapStepResult> Steps,
    IReadOnlyList<BootstrapWarning> Warnings);

/// <summary>
/// Orchestrates WinRack's 4-step cold-start onboarding pipeline cleanly and idempotently with graceful degradation
/// on UAC decline (<see cref="WinRackErrorCode.ElevationDenied"/>) and legacy <c>vfox</c> versions.
/// </summary>
public interface IBootstrapOrchestrator
{
    /// <summary>
    /// Executes the 4-step cold-start bootstrap flow according to <paramref name="options"/>.
    /// </summary>
    /// <param name="options">Optional bootstrap customization and progress callbacks.</param>
    /// <param name="cancellationToken">Caller cancellation token.</param>
    /// <returns>Detailed step and warning report or structured failure.</returns>
    ValueTask<WinRackResult<BootstrapReport>> ExecuteAsync(
        BootstrapOptions? options = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Default implementation of <see cref="IBootstrapOrchestrator"/>.
/// </summary>
public sealed class BootstrapOrchestrator : IBootstrapOrchestrator
{
    /// <summary>
    /// Default timeout applied to each <c>get.scoop.sh</c> bootstrap invocation attempt (30 seconds).
    /// </summary>
    public static readonly TimeSpan DefaultScoopInstallAttemptTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Default maximum number of <c>get.scoop.sh</c> bootstrap attempts on timeout or transient error.
    /// </summary>
    public const int DefaultMaxScoopInstallAttempts = 3;

    /// <summary>
    /// Official <c>versionfox</c> fallback Scoop bucket repository URI surfaced when <c>main/vfox</c> is unavailable.
    /// </summary>
    public static readonly Uri VersionFoxFallbackBucketUri = new("https://github.com/version-fox/scoop-bucket.git");

    private const string ScoopInstallCommand =
        "$ProgressPreference='SilentlyContinue'; $p=$env:HTTPS_PROXY; if (-not $p) { $p=$env:HTTP_PROXY }; if ($p) { $u=[System.Uri]$p; $wp=[System.Net.WebProxy]::new($u.GetComponents([System.UriComponents]::SchemeAndServer, [UriFormat]::UriEscaped)); if ($u.UserInfo) { $i=$u.UserInfo.IndexOf(':'); if ($i -ge 0) { $a=$u.UserInfo.Substring(0,$i); $b=$u.UserInfo.Substring($i+1) } else { $a=$u.UserInfo; $b='' }; $wp.Credentials=[System.Net.NetworkCredential]::new([System.Uri]::UnescapeDataString($a), [System.Uri]::UnescapeDataString($b)) }; [System.Net.WebRequest]::DefaultWebProxy=$wp }; Invoke-RestMethod -Uri 'https://get.scoop.sh' -TimeoutSec 30 | Invoke-Expression";

    private static readonly string[] DefaultBaselineRuleIds =
    [
        BaselineAria2Rule.CanonicalRuleId,
        BaselineExtractToolsRule.CanonicalRuleId,
        BaselineExtrasBucketRule.CanonicalRuleId,
    ];

    private static readonly FrozenSet<string> SupportedProxySchemes = FrozenSet.ToFrozenSet(
        ["http", "https", "socks4", "socks4a", "socks5", "socks5h"],
        StringComparer.OrdinalIgnoreCase);

    private readonly IScoopPathResolver _scoopPathResolver;
    private readonly IScoopCommandExecutor _scoopCommandExecutor;
    private readonly ICheckupEngine _checkupEngine;
    private readonly IVfoxPathResolver _vfoxPathResolver;
    private readonly IProcessRunner _processRunner;
    private readonly WinRackSettingsStore _settingsStore;
    private readonly TimeProvider _timeProvider;
    private readonly Func<string?> _powerShellResolver;
    private readonly TimeSpan _scoopInstallAttemptTimeout;
    private readonly int _maxScoopInstallAttempts;
    private readonly TimeSpan _retryDelay;
    private readonly ICrossProcessLockManager? _lockManager;
    private readonly Func<string, string?> _environmentReader;

    /// <summary>
    /// Initializes a new instance of <see cref="BootstrapOrchestrator"/>.
    /// </summary>
    /// <param name="scoopPathResolver">Scoop user/global root resolver.</param>
    /// <param name="scoopCommandExecutor">Scoop command executor.</param>
    /// <param name="checkupEngine">Checkup engine applying prerequisite UAC and baseline fixes.</param>
    /// <param name="vfoxPathResolver"><c>vfox</c> path and version resolver.</param>
    /// <param name="processRunner">Supervised child process runner executing <c>get.scoop.sh</c>.</param>
    /// <param name="settingsStore">Settings store persisting onboarding completion cleanly under lock.</param>
    /// <param name="timeProvider">Optional injectable clock; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="powerShellResolver">Optional PowerShell executable resolver seam for testing.</param>
    /// <param name="scoopInstallAttemptTimeout">Optional per-attempt <c>get.scoop.sh</c> timeout; defaults to 30 seconds.</param>
    /// <param name="maxScoopInstallAttempts">Optional attempt cap for <c>get.scoop.sh</c>; defaults to 3.</param>
    /// <param name="retryDelay">Optional delay between failed Scoop bootstrap attempts; defaults to 1 second.</param>
    /// <param name="lockManager">Optional cross-process lock manager guarding Scoop installation mutations.</param>
    /// <param name="environmentReader">Optional environment variable reader seam for testing PATH probing.</param>
    public BootstrapOrchestrator(
        IScoopPathResolver scoopPathResolver,
        IScoopCommandExecutor scoopCommandExecutor,
        ICheckupEngine checkupEngine,
        IVfoxPathResolver vfoxPathResolver,
        IProcessRunner processRunner,
        WinRackSettingsStore settingsStore,
        TimeProvider? timeProvider = null,
        Func<string?>? powerShellResolver = null,
        TimeSpan? scoopInstallAttemptTimeout = null,
        int maxScoopInstallAttempts = DefaultMaxScoopInstallAttempts,
        TimeSpan? retryDelay = null,
        ICrossProcessLockManager? lockManager = null,
        Func<string, string?>? environmentReader = null)
    {
        ArgumentNullException.ThrowIfNull(scoopPathResolver);
        ArgumentNullException.ThrowIfNull(scoopCommandExecutor);
        ArgumentNullException.ThrowIfNull(checkupEngine);
        ArgumentNullException.ThrowIfNull(vfoxPathResolver);
        ArgumentNullException.ThrowIfNull(processRunner);
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxScoopInstallAttempts);

        _scoopPathResolver = scoopPathResolver;
        _scoopCommandExecutor = scoopCommandExecutor;
        _checkupEngine = checkupEngine;
        _vfoxPathResolver = vfoxPathResolver;
        _processRunner = processRunner;
        _settingsStore = settingsStore;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _powerShellResolver = powerShellResolver ?? (() => ScoopCommandBuilder.ResolvePowerShellExecutable());
        _scoopInstallAttemptTimeout = scoopInstallAttemptTimeout ?? DefaultScoopInstallAttemptTimeout;
        _maxScoopInstallAttempts = maxScoopInstallAttempts;
        _retryDelay = retryDelay ?? TimeSpan.FromSeconds(1);
        _lockManager = lockManager;
        _environmentReader = environmentReader ?? Environment.GetEnvironmentVariable;
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<BootstrapReport>> ExecuteAsync(
        BootstrapOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return WinRackResult.Fail<BootstrapReport>(
                WinRackErrorCode.Cancelled,
                "Cold-start onboarding was cancelled.");
        }

        var effectiveOptions = options ?? new BootstrapOptions();
        var steps = new List<BootstrapStepResult>(4);
        var warnings = new List<BootstrapWarning>();

        // Step 1: Proxy configuration via process environment variables only.
        if (!TryBuildProxyEnvironment(effectiveOptions.TransientProxyUrl, out var proxyEnv, out var safeProxyDisplay, out var proxyError))
        {
            return WinRackResult.Fail<BootstrapReport>(WinRackErrorCode.ValidationFailed, proxyError);
        }

        var proxyStep = proxyEnv is null
            ? new BootstrapStepResult(BootstrapStepKind.ProxySetup, BootstrapStepStatus.Skipped, "No transient bootstrap proxy configured.")
            : new BootstrapStepResult(BootstrapStepKind.ProxySetup, BootstrapStepStatus.Succeeded, $"Configured transient environment proxy ({safeProxyDisplay}).");
        steps.Add(proxyStep);
        ReportProgress(effectiveOptions.OnProgress, BootstrapStepKind.ProxySetup, proxyStep.Summary);

        var settingsLoadResult = await LoadCurrentSettingsAsync(cancellationToken).ConfigureAwait(false);
        if (!settingsLoadResult.TryGetSuccess(out var currentSettings))
        {
            settingsLoadResult.TryGetFailure(out var settingsFailure);
            return WinRackResult.Fail<BootstrapReport>(
                settingsFailure.Code,
                settingsFailure.Detail,
                settingsFailure.Parameters);
        }

        // Step 2: Automated Scoop probe / single-invocation installation.
        var (scoopStep, scoopReady, cancelledByCaller) = await ExecuteScoopInstallStepAsync(
            effectiveOptions,
            currentSettings,
            proxyEnv,
            cancellationToken).ConfigureAwait(false);
        if (cancelledByCaller)
        {
            return WinRackResult.Fail<BootstrapReport>(WinRackErrorCode.Cancelled, "Cold-start onboarding was cancelled.");
        }

        steps.Add(scoopStep);
        ReportProgress(effectiveOptions.OnProgress, BootstrapStepKind.InstallScoop, scoopStep.Summary);

        if (scoopStep.Status == BootstrapStepStatus.Failed)
        {
            return WinRackResult.Ok(new BootstrapReport(
                Succeeded: false,
                CompletedWithDegradations: warnings.Count > 0,
                ScoopReady: scoopReady,
                VfoxReady: false,
                VfoxDegraded: false,
                UacDenied: false,
                Steps: steps,
                Warnings: warnings));
        }

        // Step 3: Elevated Windows prerequisites (LongPaths / DeveloperMode) -> idempotent vfox readiness.
        var step3 = await ExecutePrerequisitesAndVfoxStepAsync(
            effectiveOptions,
            currentSettings,
            scoopReady,
            proxyEnv,
            warnings,
            cancellationToken).ConfigureAwait(false);
        if (step3.Cancelled)
        {
            return WinRackResult.Fail<BootstrapReport>(WinRackErrorCode.Cancelled, "Cold-start onboarding was cancelled.");
        }

        steps.Add(step3.Result);
        ReportProgress(effectiveOptions.OnProgress, BootstrapStepKind.PrerequisitesAndVfox, step3.Result.Summary);

        // Step 4: Apply selected non-elevated baseline rules and persist completion.
        var step4 = await ExecuteApplyBaselinesStepAsync(
            effectiveOptions,
            proxyEnv,
            warnings,
            cancellationToken).ConfigureAwait(false);
        if (step4.Cancelled)
        {
            return WinRackResult.Fail<BootstrapReport>(WinRackErrorCode.Cancelled, "Cold-start onboarding was cancelled.");
        }

        steps.Add(step4.Result);
        ReportProgress(effectiveOptions.OnProgress, BootstrapStepKind.ApplyBaselines, step4.Result.Summary);

        if (effectiveOptions.MarkOnboardingCompleted)
        {
            var persistResult = await _settingsStore.SetOnboardingCompletedAsync(true, cancellationToken).ConfigureAwait(false);
            if (persistResult.TryGetFailure(out var persistFailure))
            {
                return WinRackResult.Fail<BootstrapReport>(
                    persistFailure.Code,
                    persistFailure.Detail,
                    persistFailure.Parameters);
            }
        }

        var completedWithDegradations = warnings.Count > 0 || step3.UacDenied || step3.VfoxDegraded;
        return WinRackResult.Ok(new BootstrapReport(
            Succeeded: true,
            CompletedWithDegradations: completedWithDegradations,
            ScoopReady: scoopReady,
            VfoxReady: step3.VfoxReady,
            VfoxDegraded: step3.VfoxDegraded,
            UacDenied: step3.UacDenied,
            Steps: steps,
            Warnings: warnings));
    }

    private async ValueTask<WinRackResult<WinRackSettings>> LoadCurrentSettingsAsync(CancellationToken cancellationToken)
    {
        var loaded = await _settingsStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (loaded.TryGetSuccess(out var result))
        {
            return WinRackResult.Ok(result.Settings);
        }

        if (loaded.TryGetFailure(out var failure))
        {
            return WinRackResult.Fail<WinRackSettings>(failure.Code, failure.Detail, failure.Parameters);
        }

        return WinRackResult.Fail<WinRackSettings>(WinRackErrorCode.GeneralError, "Unable to load settings.");
    }

    private static bool IsScoopReady(ScoopRootResolution roots)
        => roots.UserRootExists && ScoopCommandBuilder.ResolveScoopScriptPath(roots) is not null;

    private async ValueTask<(BootstrapStepResult Step, bool ScoopReady, bool Cancelled)> ExecuteScoopInstallStepAsync(
        BootstrapOptions options,
        WinRackSettings currentSettings,
        IReadOnlyDictionary<string, string?>? proxyEnv,
        CancellationToken cancellationToken)
    {
        var initialResolve = _scoopPathResolver.Resolve(currentSettings);
        if (!initialResolve.TryGetSuccess(out var initialRoots))
        {
            initialResolve.TryGetFailure(out var rootFailure);
            return (
                new BootstrapStepResult(
                    BootstrapStepKind.InstallScoop,
                    BootstrapStepStatus.Failed,
                    SanitizeMessage(rootFailure.Detail) ?? "Invalid Scoop root configuration.",
                    rootFailure.Code),
                false,
                false);
        }

        if (IsScoopReady(initialRoots))
        {
            return (
                new BootstrapStepResult(
                    BootstrapStepKind.InstallScoop,
                    BootstrapStepStatus.Skipped,
                    "Scoop installation already detected."),
                true,
                false);
        }

        if (!options.InstallScoopIfMissing)
        {
            return (
                new BootstrapStepResult(
                    BootstrapStepKind.InstallScoop,
                    BootstrapStepStatus.Skipped,
                    "Scoop installation skipped by configuration."),
                false,
                false);
        }

        var powerShellExe = _powerShellResolver();
        if (string.IsNullOrWhiteSpace(powerShellExe))
        {
            return (
                new BootstrapStepResult(
                    BootstrapStepKind.InstallScoop,
                    BootstrapStepStatus.Failed,
                    "Unable to locate pwsh.exe or powershell.exe for Scoop bootstrap.",
                    WinRackErrorCode.ValidationFailed),
                false,
                false);
        }

        return await AcquireLockAndInstallScoopAsync(
            powerShellExe,
            currentSettings,
            proxyEnv,
            options,
            cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<(BootstrapStepResult Step, bool ScoopReady, bool Cancelled)> AcquireLockAndInstallScoopAsync(
        string powerShellExe,
        WinRackSettings currentSettings,
        IReadOnlyDictionary<string, string?>? proxyEnv,
        BootstrapOptions options,
        CancellationToken cancellationToken)
    {
        ICrossProcessLockLease? scoopLease = null;
        if (_lockManager is not null)
        {
            var lockResult = await _lockManager.AcquireAsync(
                LockDomain.Scoop,
                "bootstrap-scoop-install",
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!lockResult.TryGetSuccess(out scoopLease))
            {
                lockResult.TryGetFailure(out var lockFailure);
                if (lockFailure.Code == WinRackErrorCode.Cancelled && cancellationToken.IsCancellationRequested)
                {
                    return (
                        new BootstrapStepResult(BootstrapStepKind.InstallScoop, BootstrapStepStatus.Failed, "Cancelled.", WinRackErrorCode.Cancelled),
                        false,
                        true);
                }

                return (
                    new BootstrapStepResult(
                        BootstrapStepKind.InstallScoop,
                        BootstrapStepStatus.Failed,
                        SanitizeMessage(lockFailure.Detail) ?? "Unable to acquire Scoop domain lock.",
                        lockFailure.Code),
                    false,
                    false);
            }
        }

        try
        {
            var recheckResolve = _scoopPathResolver.Resolve(currentSettings);
            if (recheckResolve.TryGetSuccess(out var recheckRoots) && IsScoopReady(recheckRoots))
            {
                return (
                    new BootstrapStepResult(
                        BootstrapStepKind.InstallScoop,
                        BootstrapStepStatus.Skipped,
                        "Scoop installation already detected."),
                    true,
                    false);
            }

            var (lastCode, lastError) = await RunScoopInstallRetryLoopAsync(
                powerShellExe,
                proxyEnv,
                options,
                cancellationToken).ConfigureAwait(false);

            if (lastCode == WinRackErrorCode.Cancelled && cancellationToken.IsCancellationRequested)
            {
                return (
                    new BootstrapStepResult(BootstrapStepKind.InstallScoop, BootstrapStepStatus.Failed, "Cancelled.", WinRackErrorCode.Cancelled),
                    false,
                    true);
            }

            var postResolve = _scoopPathResolver.Resolve(currentSettings);
            if (lastCode == WinRackErrorCode.None && postResolve.TryGetSuccess(out var postRoots) && IsScoopReady(postRoots))
            {
                return (
                    new BootstrapStepResult(
                        BootstrapStepKind.InstallScoop,
                        BootstrapStepStatus.Succeeded,
                        "Scoop installed successfully."),
                    true,
                    false);
            }

            var effectiveCode = lastCode == WinRackErrorCode.ProcessTimeout
                ? WinRackErrorCode.ProcessTimeout
                : WinRackErrorCode.NetworkError;
            var summary = lastError ?? "Scoop installation did not produce a valid apps\\scoop\\current\\bin\\scoop.ps1 installation.";

            return (
                new BootstrapStepResult(
                    BootstrapStepKind.InstallScoop,
                    BootstrapStepStatus.Failed,
                    SanitizeMessage(summary)!,
                    effectiveCode),
                false,
                false);
        }
        finally
        {
            if (scoopLease is not null)
            {
                await scoopLease.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async ValueTask<(WinRackErrorCode LastCode, string? LastError)> RunScoopInstallRetryLoopAsync(
        string powerShellExe,
        IReadOnlyDictionary<string, string?>? proxyEnv,
        BootstrapOptions options,
        CancellationToken cancellationToken)
    {
        var lastCode = WinRackErrorCode.NetworkError;
        string? lastError = null;

        for (var attempt = 1; attempt <= _maxScoopInstallAttempts; attempt++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return (WinRackErrorCode.Cancelled, "Cancelled.");
            }

            ReportProgress(
                options.OnProgress,
                BootstrapStepKind.InstallScoop,
                $"Installing Scoop (attempt {attempt}/{_maxScoopInstallAttempts})...");

            var runResult = await _processRunner.RunAsync(
                new ProcessExecutionRequest
                {
                    FilePath = powerShellExe,
                    Arguments =
                    [
                        "-NoProfile",
                        "-NonInteractive",
                        "-ExecutionPolicy",
                        "Bypass",
                        "-Command",
                        ScoopInstallCommand,
                    ],
                    Timeout = _scoopInstallAttemptTimeout,
                    UseFreshEnvironment = true,
                    AdditionalEnvironmentVariables = proxyEnv,
                    StandardInputText = null,
                    OnOutputLine = options.OnOutputLine,
                },
                cancellationToken).ConfigureAwait(false);

            if (runResult.TryGetSuccess(out var execution))
            {
                if (execution.ExitCode == 0)
                {
                    return (WinRackErrorCode.None, null);
                }

                lastCode = WinRackErrorCode.NetworkError;
                lastError = string.IsNullOrWhiteSpace(execution.StandardError)
                    ? $"get.scoop.sh exited with code {execution.ExitCode}."
                    : execution.StandardError;
            }
            else if (runResult.TryGetFailure(out var failure))
            {
                if (failure.Code == WinRackErrorCode.Cancelled && cancellationToken.IsCancellationRequested)
                {
                    return (WinRackErrorCode.Cancelled, failure.Detail);
                }

                lastCode = failure.Code;
                lastError = failure.Detail ?? failure.Code.ToCodeString();
            }

            if (attempt < _maxScoopInstallAttempts && _retryDelay > TimeSpan.Zero)
            {
                try
                {
                    await Task.Delay(_retryDelay, _timeProvider, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return (WinRackErrorCode.Cancelled, "Cancelled.");
                }
            }
        }

        return (lastCode, lastError);
    }

    private async ValueTask<PrerequisitesOutcome> ExecutePrerequisitesAndVfoxStepAsync(
        BootstrapOptions options,
        WinRackSettings currentSettings,
        bool scoopReady,
        IReadOnlyDictionary<string, string?>? proxyEnv,
        List<BootstrapWarning> warnings,
        CancellationToken cancellationToken)
    {
        var warningsBeforeStep3 = warnings.Count;
        var uacDenied = false;
        WinRackResult<CheckupReport> checkupResult;
        try
        {
            checkupResult = await _checkupEngine.RunWithSettingsAsync(
                    currentSettings,
                    includeExternalScoopCheckup: false,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return PrerequisitesOutcome.CancelledOutcome;
        }
        if (checkupResult.TryGetSuccess(out var report))
        {
            if (options.EnableLongPaths)
            {
                var denied = await ApplyElevatedRuleWithDegradationAsync(
                    report,
                    BaselineLongPathsRule.CanonicalRuleId,
                    warnings,
                    cancellationToken).ConfigureAwait(false);
                if (denied == ElevatedAttemptOutcome.Cancelled)
                {
                    return PrerequisitesOutcome.CancelledOutcome;
                }

                uacDenied |= denied == ElevatedAttemptOutcome.ElevationDenied;
            }

            if (options.EnableDeveloperMode)
            {
                var denied = await ApplyElevatedRuleWithDegradationAsync(
                    report,
                    BaselineDeveloperModeRule.CanonicalRuleId,
                    warnings,
                    cancellationToken).ConfigureAwait(false);
                if (denied == ElevatedAttemptOutcome.Cancelled)
                {
                    return PrerequisitesOutcome.CancelledOutcome;
                }

                uacDenied |= denied == ElevatedAttemptOutcome.ElevationDenied;
            }
        }
        else if (checkupResult.TryGetFailure(out var checkupFailure))
        {
            if (checkupFailure.Code == WinRackErrorCode.Cancelled && cancellationToken.IsCancellationRequested)
            {
                return PrerequisitesOutcome.CancelledOutcome;
            }

            warnings.Add(new BootstrapWarning(
                BootstrapStepKind.PrerequisitesAndVfox,
                checkupFailure.Code,
                SanitizeMessage(checkupFailure.Detail) ?? "Checkup preflight failed."));
        }

        var gitCancelled = await EnsureGitReadinessAsync(
            options,
            currentSettings,
            scoopReady,
            proxyEnv,
            warnings,
            cancellationToken).ConfigureAwait(false);
        if (gitCancelled)
        {
            return PrerequisitesOutcome.CancelledOutcome;
        }

        var (vfoxReady, vfoxDegraded, vfoxCancelled) = await EnsureVfoxReadinessAsync(
            options,
            currentSettings,
            scoopReady,
            proxyEnv,
            warnings,
            cancellationToken).ConfigureAwait(false);
        if (vfoxCancelled)
        {
            return PrerequisitesOutcome.CancelledOutcome;
        }

        var hasStepWarnings = warnings.Count > warningsBeforeStep3;
        var hasDegradation = uacDenied || vfoxDegraded || hasStepWarnings;
        var summary = hasDegradation
            ? "Prerequisites and vfox setup completed with non-fatal degradations."
            : "Prerequisites and vfox >= 1.1.0 verified ready.";

        return new PrerequisitesOutcome(
            Cancelled: false,
            UacDenied: uacDenied,
            VfoxReady: vfoxReady,
            VfoxDegraded: vfoxDegraded,
            Result: new BootstrapStepResult(
                BootstrapStepKind.PrerequisitesAndVfox,
                hasDegradation ? BootstrapStepStatus.Degraded : BootstrapStepStatus.Succeeded,
                summary,
                uacDenied ? WinRackErrorCode.ElevationDenied : WinRackErrorCode.None));
    }

    private async ValueTask<bool> EnsureGitReadinessAsync(
        BootstrapOptions options,
        WinRackSettings currentSettings,
        bool scoopReady,
        IReadOnlyDictionary<string, string?>? proxyEnv,
        List<BootstrapWarning> warnings,
        CancellationToken cancellationToken)
    {
        if (HasGitExecutable(currentSettings))
        {
            return false;
        }

        if (!options.InstallGitIfMissing)
        {
            warnings.Add(new BootstrapWarning(
                BootstrapStepKind.PrerequisitesAndVfox,
                WinRackErrorCode.GeneralError,
                "Git (git.exe) was not found and automatic 'main/git' installation was disabled.",
                "Install Git via 'scoop install main/git' so Scoop buckets and updates can work."));
            return false;
        }

        if (!scoopReady)
        {
            warnings.Add(new BootstrapWarning(
                BootstrapStepKind.PrerequisitesAndVfox,
                WinRackErrorCode.GeneralError,
                "Cannot install 'main/git' automatically because Scoop is unavailable.",
                "Install Scoop or Git manually."));
            return false;
        }

        ReportProgress(options.OnProgress, BootstrapStepKind.PrerequisitesAndVfox, "Installing Git via Scoop (main/git)...");
        var (gitCancelled, installResult) = await TryExecuteScoopWriteAsync(
            ["install", "main/git"],
            currentSettings,
            proxyEnv,
            options.OnOutputLine,
            cancellationToken).ConfigureAwait(false);
        if (gitCancelled)
        {
            return true;
        }

        if (!installResult.TryGetSuccess(out var completed))
        {
            installResult.TryGetFailure(out var failure);
            warnings.Add(new BootstrapWarning(
                BootstrapStepKind.PrerequisitesAndVfox,
                failure.Code,
                $"Automatic 'scoop install main/git' failed: {SanitizeMessage(failure.Detail)}",
                "Install Git manually or re-run bootstrap with network access."));
            return false;
        }

        if (completed.ExitCode != 0)
        {
            warnings.Add(new BootstrapWarning(
                BootstrapStepKind.PrerequisitesAndVfox,
                WinRackErrorCode.NetworkError,
                $"Installing 'main/git' exited with code {completed.ExitCode}.",
                "Install Git via 'scoop install main/git' to enable Scoop bucket operations."));
        }

        return false;
    }

    private bool HasGitExecutable(WinRackSettings currentSettings)
    {
        if (_scoopPathResolver.Resolve(currentSettings).TryGetSuccess(out var roots) &&
            (ContainsGitInScoopRoot(roots.UserRoot) || ContainsGitInScoopRoot(roots.GlobalRoot)))
        {
            return true;
        }

        var pathValue = _environmentReader("PATH");
        if (string.IsNullOrWhiteSpace(pathValue))
        {
            return false;
        }

        foreach (var segment in pathValue.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!LocalPathGuard.TryNormalizeLocalPath(segment, out var safeDir))
            {
                continue;
            }

            var candidate = Path.Combine(safeDir, "git.exe");
            if (LocalPathGuard.IsSafeLocalPath(candidate) && File.Exists(candidate))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsGitInScoopRoot(string? rootPath)
    {
        if (!LocalPathGuard.TryNormalizeLocalPath(rootPath, out var safeRoot))
        {
            return false;
        }

        ReadOnlySpan<string> relativeCandidates =
        [
            Path.Combine("shims", "git.exe"),
            Path.Combine("apps", "git", "current", "cmd", "git.exe"),
            Path.Combine("apps", "git", "current", "bin", "git.exe"),
        ];

        foreach (var rel in relativeCandidates)
        {
            var fullPath = Path.Combine(safeRoot, rel);
            if (LocalPathGuard.IsSafeLocalPath(fullPath) && File.Exists(fullPath))
            {
                return true;
            }
        }

        return false;
    }

    private async ValueTask<ElevatedAttemptOutcome> ApplyElevatedRuleWithDegradationAsync(
        CheckupReport report,
        string ruleId,
        List<BootstrapWarning> warnings,
        CancellationToken cancellationToken)
    {
        var item = report.Items.FirstOrDefault(r => string.Equals(r.RuleId, ruleId, StringComparison.OrdinalIgnoreCase));
        if (item is null ||
            item.Severity is CheckupSeverity.Pass or CheckupSeverity.PolicyLocked or CheckupSeverity.Dismissed ||
            !item.CanAutoFix)
        {
            return ElevatedAttemptOutcome.NotNeededOrSucceeded;
        }

        WinRackResult fixResult;
        try
        {
            fixResult = await _checkupEngine.ApplyFixAsync(ruleId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return ElevatedAttemptOutcome.Cancelled;
        }

        if (fixResult.IsSuccess)
        {
            return ElevatedAttemptOutcome.NotNeededOrSucceeded;
        }

        fixResult.TryGetFailure(out var failure);
        if (failure.Code == WinRackErrorCode.Cancelled && cancellationToken.IsCancellationRequested)
        {
            return ElevatedAttemptOutcome.Cancelled;
        }

        if (failure.Code == WinRackErrorCode.ElevationDenied)
        {
            warnings.Add(new BootstrapWarning(
                BootstrapStepKind.PrerequisitesAndVfox,
                WinRackErrorCode.ElevationDenied,
                $"UAC elevation was declined for '{ruleId}'; continuing onboarding in degraded mode.",
                "You can re-apply this baseline anytime from the Apps Maintenance tab."));
            return ElevatedAttemptOutcome.ElevationDenied;
        }

        warnings.Add(new BootstrapWarning(
            BootstrapStepKind.PrerequisitesAndVfox,
            failure.Code,
            SanitizeMessage(failure.Detail) ?? $"Baseline rule '{ruleId}' failed.",
            item.RemediationHint));
        return ElevatedAttemptOutcome.OtherWarning;
    }

    private async ValueTask<(bool VfoxReady, bool VfoxDegraded, bool Cancelled)> EnsureVfoxReadinessAsync(
        BootstrapOptions options,
        WinRackSettings currentSettings,
        bool scoopReady,
        IReadOnlyDictionary<string, string?>? proxyEnv,
        List<BootstrapWarning> warnings,
        CancellationToken cancellationToken)
    {
        var probe = await _vfoxPathResolver.ProbeAsync(currentSettings, cancellationToken).ConfigureAwait(false);
        if (!probe.TryGetSuccess(out var vfoxEnv))
        {
            probe.TryGetFailure(out var probeFailure);
            if (probeFailure.Code == WinRackErrorCode.Cancelled && cancellationToken.IsCancellationRequested)
            {
                return (false, true, true);
            }

            warnings.Add(new BootstrapWarning(
                BootstrapStepKind.PrerequisitesAndVfox,
                probeFailure.Code,
                SanitizeMessage(probeFailure.Detail) ?? "Unable to probe vfox environment."));
            return (false, true, false);
        }

        if (string.IsNullOrEmpty(vfoxEnv.ExecutablePath))
        {
            if (!options.InstallVfoxIfMissing)
            {
                warnings.Add(new BootstrapWarning(
                    BootstrapStepKind.PrerequisitesAndVfox,
                    WinRackErrorCode.VfoxNotFound,
                    "vfox is not installed and automatic installation was disabled.",
                    $"Install via 'scoop install main/vfox' or add '{VersionFoxFallbackBucketUri.AbsoluteUri}'."));
                return (false, true, false);
            }

            if (!scoopReady)
            {
                warnings.Add(new BootstrapWarning(
                    BootstrapStepKind.PrerequisitesAndVfox,
                    WinRackErrorCode.VfoxNotFound,
                    "Cannot install vfox automatically because Scoop is unavailable.",
                    "Install Scoop first or install vfox manually."));
                return (false, true, false);
            }

            var (installCancelled, installResult) = await TryExecuteScoopWriteAsync(
                ["install", "main/vfox"],
                currentSettings,
                proxyEnv,
                options.OnOutputLine,
                cancellationToken).ConfigureAwait(false);
            if (installCancelled)
            {
                return (false, true, true);
            }

            if (!installResult.TryGetSuccess(out var installCompleted))
            {
                installResult.TryGetFailure(out var installFailure);
                warnings.Add(new BootstrapWarning(
                    BootstrapStepKind.PrerequisitesAndVfox,
                    WinRackErrorCode.VfoxNotFound,
                    $"Automatic 'scoop install main/vfox' failed: {SanitizeMessage(installFailure.Detail)}",
                    $"Fallback: scoop bucket add versionfox {VersionFoxFallbackBucketUri.AbsoluteUri} && scoop install versionfox/vfox"));
                return (false, true, false);
            }

            if (installCompleted.ExitCode != 0)
            {
                warnings.Add(new BootstrapWarning(
                    BootstrapStepKind.PrerequisitesAndVfox,
                    WinRackErrorCode.VfoxNotFound,
                    $"Installing 'main/vfox' exited with code {installCompleted.ExitCode}.",
                    $"If 'main/vfox' is missing from your local bucket, add '{VersionFoxFallbackBucketUri.AbsoluteUri}' via 'scoop bucket add versionfox {VersionFoxFallbackBucketUri.AbsoluteUri}' and install 'versionfox/vfox'."));
                return (false, true, false);
            }

            probe = await _vfoxPathResolver.ProbeAsync(currentSettings, cancellationToken).ConfigureAwait(false);
            if (probe.TryGetFailure(out var postInstallProbeFailure) &&
                postInstallProbeFailure.Code == WinRackErrorCode.Cancelled &&
                cancellationToken.IsCancellationRequested)
            {
                return (false, true, true);
            }

            if (!probe.TryGetSuccess(out vfoxEnv) || string.IsNullOrEmpty(vfoxEnv.ExecutablePath))
            {
                warnings.Add(new BootstrapWarning(
                    BootstrapStepKind.PrerequisitesAndVfox,
                    WinRackErrorCode.VfoxNotFound,
                    "vfox binary was still not detected after Scoop installation.",
                    $"Try adding the official versionfox bucket: {VersionFoxFallbackBucketUri.AbsoluteUri}"));
                return (false, true, false);
            }
        }

        if (!vfoxEnv.IsVersionSupported && vfoxEnv.IsScoopManaged && options.UpgradeOutdatedVfox && scoopReady)
        {
            var (upgradeCancelled, _) = await TryExecuteScoopWriteAsync(
                ["update", "vfox"],
                currentSettings,
                proxyEnv,
                options.OnOutputLine,
                cancellationToken).ConfigureAwait(false);
            if (upgradeCancelled)
            {
                return (false, true, true);
            }

            var reprobe = await _vfoxPathResolver.ProbeAsync(currentSettings, cancellationToken).ConfigureAwait(false);
            if (reprobe.TryGetFailure(out var postUpgradeProbeFailure) &&
                postUpgradeProbeFailure.Code == WinRackErrorCode.Cancelled &&
                cancellationToken.IsCancellationRequested)
            {
                return (false, true, true);
            }

            if (reprobe.TryGetSuccess(out var refreshedEnv))
            {
                vfoxEnv = refreshedEnv;
            }
        }

        if (!vfoxEnv.IsVersionSupported)
        {
            var versionLabel = vfoxEnv.Version?.ToString() ?? "unknown";
            var upgradeHint = vfoxEnv.IsScoopManaged
                ? "Run 'scoop update vfox' from WinRack SDKs page or Scoop to upgrade to >= 1.1.0."
                : "Upgrade your external vfox installation to >= 1.1.0 (note: external non-Scoop vfox is never auto-overwritten by WinRack).";

            warnings.Add(new BootstrapWarning(
                BootstrapStepKind.PrerequisitesAndVfox,
                WinRackErrorCode.VfoxVersionTooOld,
                $"Detected vfox version {versionLabel}, which is below minimum required 1.1.0; SDK features degraded.",
                upgradeHint));
            return (false, true, false);
        }

        return (true, false, false);
    }

    private async ValueTask<(bool Cancelled, WinRackResult<ScoopCommandExecutionResult> Result)> TryExecuteScoopWriteAsync(
        IReadOnlyList<string> scoopArgs,
        WinRackSettings currentSettings,
        IReadOnlyDictionary<string, string?>? proxyEnv,
        Action<ProcessOutputLine>? onOutputLine,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await _scoopCommandExecutor.ExecuteAsync(
                scoopArgs,
                new ScoopCommandExecutionOptions
                {
                    IsWriteOperation = true,
                    Settings = currentSettings,
                    AdditionalEnvironmentVariables = proxyEnv,
                    OnOutputLine = onOutputLine,
                },
                cancellationToken).ConfigureAwait(false);
            if (result.TryGetFailure(out var failure) &&
                failure.Code == WinRackErrorCode.Cancelled &&
                cancellationToken.IsCancellationRequested)
            {
                return (true, result);
            }

            return (false, result);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return (true, WinRackResult.Fail<ScoopCommandExecutionResult>(WinRackErrorCode.Cancelled, "Cancelled."));
        }
    }

    private async ValueTask<(bool Cancelled, BootstrapStepResult Result)> ExecuteApplyBaselinesStepAsync(
        BootstrapOptions options,
        IReadOnlyDictionary<string, string?>? proxyEnv,
        List<BootstrapWarning> warnings,
        CancellationToken cancellationToken)
    {
        var requestedRules = (options.SelectedBaselineRuleIds ?? DefaultBaselineRuleIds)
            .Where(static id =>
                !string.IsNullOrWhiteSpace(id) &&
                !string.Equals(id.Trim(), BaselineLongPathsRule.CanonicalRuleId, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(id.Trim(), BaselineDeveloperModeRule.CanonicalRuleId, StringComparison.OrdinalIgnoreCase))
            .Select(static id => id.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (requestedRules.Length == 0)
        {
            return (
                false,
                new BootstrapStepResult(
                    BootstrapStepKind.ApplyBaselines,
                    BootstrapStepStatus.Skipped,
                    "No non-elevated baseline rules selected."));
        }

        WinRackResult<CheckupReport> checkupResult;
        try
        {
            checkupResult = await _checkupEngine.RunAsync(
                    includeExternalScoopCheckup: false,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return (true, new BootstrapStepResult(BootstrapStepKind.ApplyBaselines, BootstrapStepStatus.Failed, "Cancelled.", WinRackErrorCode.Cancelled));
        }

        if (!checkupResult.TryGetSuccess(out var report))
        {
            checkupResult.TryGetFailure(out var failure);
            if (failure.Code == WinRackErrorCode.Cancelled && cancellationToken.IsCancellationRequested)
            {
                return (true, new BootstrapStepResult(BootstrapStepKind.ApplyBaselines, BootstrapStepStatus.Failed, "Cancelled.", WinRackErrorCode.Cancelled));
            }

            warnings.Add(new BootstrapWarning(
                BootstrapStepKind.ApplyBaselines,
                failure.Code,
                SanitizeMessage(failure.Detail) ?? "Baseline checkup evaluation failed."));

            return (
                false,
                new BootstrapStepResult(
                    BootstrapStepKind.ApplyBaselines,
                    BootstrapStepStatus.Degraded,
                    "Skipped baseline application due to checkup preflight warning.",
                    failure.Code));
        }

        var hadRuleWarning = false;
        var appliedCount = 0;

        foreach (var ruleId in requestedRules)
        {
            var item = report.Items.FirstOrDefault(r => string.Equals(r.RuleId, ruleId, StringComparison.OrdinalIgnoreCase));
            if (item is null ||
                item.Severity is CheckupSeverity.Pass or CheckupSeverity.Dismissed or CheckupSeverity.PolicyLocked ||
                !item.CanAutoFix)
            {
                continue;
            }

            ReportProgress(options.OnProgress, BootstrapStepKind.ApplyBaselines, $"Applying baseline '{ruleId}'...");
            WinRackResult fixResult;
            try
            {
                fixResult = await _checkupEngine.ApplyFixAsync(ruleId, proxyEnv, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return (true, new BootstrapStepResult(BootstrapStepKind.ApplyBaselines, BootstrapStepStatus.Failed, "Cancelled.", WinRackErrorCode.Cancelled));
            }

            if (fixResult.IsSuccess)
            {
                appliedCount++;
                continue;
            }

            fixResult.TryGetFailure(out var fixFailure);
            if (fixFailure.Code == WinRackErrorCode.Cancelled && cancellationToken.IsCancellationRequested)
            {
                return (true, new BootstrapStepResult(BootstrapStepKind.ApplyBaselines, BootstrapStepStatus.Failed, "Cancelled.", WinRackErrorCode.Cancelled));
            }

            hadRuleWarning = true;
            warnings.Add(new BootstrapWarning(
                BootstrapStepKind.ApplyBaselines,
                fixFailure.Code,
                $"Baseline '{ruleId}' did not apply cleanly: {SanitizeMessage(fixFailure.Detail)}",
                item.RemediationHint));
        }

        var status = hadRuleWarning ? BootstrapStepStatus.Degraded : BootstrapStepStatus.Succeeded;
        var summary = hadRuleWarning
            ? $"Applied {appliedCount} baseline rule(s) with non-fatal warnings."
            : $"Applied {appliedCount} baseline optimization rule(s).";

        return (false, new BootstrapStepResult(BootstrapStepKind.ApplyBaselines, status, summary));
    }

    private static bool TryBuildProxyEnvironment(
        string? transientProxyUrl,
        out IReadOnlyDictionary<string, string?>? proxyEnv,
        out string safeProxyDisplay,
        out string errorMessage)
    {
        proxyEnv = null;
        safeProxyDisplay = string.Empty;
        errorMessage = string.Empty;

        if (string.IsNullOrWhiteSpace(transientProxyUrl))
        {
            return true;
        }

        var trimmed = transientProxyUrl.Trim();
        if (trimmed.Any(static ch => char.IsWhiteSpace(ch) || char.IsControl(ch)) ||
            !Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            !SupportedProxySchemes.Contains(uri.Scheme))
        {
            errorMessage = "Transient proxy URL must be a clean HTTP, HTTPS, or SOCKS URI without whitespace or control characters.";
            return false;
        }

        proxyEnv = new Dictionary<string, string?>(4, StringComparer.OrdinalIgnoreCase)
        {
            ["HTTP_PROXY"] = trimmed,
            ["HTTPS_PROXY"] = trimmed,
            ["http_proxy"] = trimmed,
            ["https_proxy"] = trimmed,
        };

        var hostAndPort = uri.GetComponents(UriComponents.HostAndPort, UriFormat.UriEscaped);
        safeProxyDisplay = string.IsNullOrEmpty(uri.UserInfo)
            ? $"{uri.Scheme}://{hostAndPort}"
            : $"{uri.Scheme}://***@{hostAndPort}";
        return true;
    }

    private static string? SanitizeMessage(string? detail)
        => detail is null
            ? null
            : SupportBundleExporter.RedactCredentialsIncludingTokenUserInfo(detail);

    private static void ReportProgress(
        Action<BootstrapStepProgress>? callback,
        BootstrapStepKind step,
        string message)
        => callback?.Invoke(new BootstrapStepProgress(step, SanitizeMessage(message) ?? string.Empty));

    private enum ElevatedAttemptOutcome
    {
        NotNeededOrSucceeded = 0,
        ElevationDenied = 1,
        OtherWarning = 2,
        Cancelled = 3,
    }

    private sealed record PrerequisitesOutcome(
        bool Cancelled,
        bool UacDenied,
        bool VfoxReady,
        bool VfoxDegraded,
        BootstrapStepResult Result)
    {
        public static PrerequisitesOutcome CancelledOutcome { get; } = new(
            Cancelled: true,
            UacDenied: false,
            VfoxReady: false,
            VfoxDegraded: true,
            Result: new BootstrapStepResult(BootstrapStepKind.PrerequisitesAndVfox, BootstrapStepStatus.Failed, "Cancelled.", WinRackErrorCode.Cancelled));
    }
}
