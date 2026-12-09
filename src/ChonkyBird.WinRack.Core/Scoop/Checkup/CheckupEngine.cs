using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Scoop.Config;
using ChonkyBird.WinRack.Core.Scoop.Execution;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Core.Scoop.Paths;
using ChonkyBird.WinRack.Core.Scoop.Scanner;

namespace ChonkyBird.WinRack.Core.Scoop.Checkup;

/// <summary>
/// Executes WinRack's unified 8-rule Checkup suite, aggregates rule severities,
/// applies rule remediations, and persists per-rule baseline dismissals.
/// </summary>
public sealed class CheckupEngine : ICheckupEngine
{
    private readonly IReadOnlyList<ICheckupRule> _rules;
    private readonly IScoopPathResolver _pathResolver;
    private readonly IScoopScanner _scanner;
    private readonly ScoopConfigStore _configStore;
    private readonly WinRackSettingsStore _settingsStore;
    private readonly IWinRackPathProvider _pathProvider;
    private readonly IScoopCommandExecutor? _commandExecutor;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new <see cref="CheckupEngine"/>.
    /// </summary>
    /// <param name="rules">Registered checkup rules (8 canonical rules).</param>
    /// <param name="pathResolver">Scoop path resolver.</param>
    /// <param name="scanner">Read-only Scoop app and bucket scanner.</param>
    /// <param name="configStore">Scoop <c>config.json</c> store.</param>
    /// <param name="settingsStore">WinRack settings store holding dismissed rule IDs.</param>
    /// <param name="pathProvider">WinRack path provider.</param>
    /// <param name="commandExecutor">Optional Scoop CLI executor used when <c>includeExternalScoopCheckup</c> is enabled.</param>
    /// <param name="timeProvider">Optional time provider; defaults to <see cref="TimeProvider.System"/>.</param>
    public CheckupEngine(
        IEnumerable<ICheckupRule> rules,
        IScoopPathResolver pathResolver,
        IScoopScanner scanner,
        ScoopConfigStore configStore,
        WinRackSettingsStore settingsStore,
        IWinRackPathProvider pathProvider,
        IScoopCommandExecutor? commandExecutor = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(pathResolver);
        ArgumentNullException.ThrowIfNull(scanner);
        ArgumentNullException.ThrowIfNull(configStore);
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(pathProvider);

        _rules = [.. rules];
        _pathResolver = pathResolver;
        _scanner = scanner;
        _configStore = configStore;
        _settingsStore = settingsStore;
        _pathProvider = pathProvider;
        _commandExecutor = commandExecutor;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public ValueTask<WinRackResult<CheckupReport>> RunAsync(
        bool includeExternalScoopCheckup = false,
        CancellationToken cancellationToken = default)
        => RunCoreAsync(settingsOverride: null, includeExternalScoopCheckup, cancellationToken);

    /// <inheritdoc />
    public ValueTask<WinRackResult<CheckupReport>> RunWithSettingsAsync(
        WinRackSettings settings,
        bool includeExternalScoopCheckup = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return RunCoreAsync(settings, includeExternalScoopCheckup, cancellationToken);
    }

    private async ValueTask<WinRackResult<CheckupReport>> RunCoreAsync(
        WinRackSettings? settingsOverride,
        bool includeExternalScoopCheckup,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var contextResult = await BuildContextAsync(settingsOverride, additionalEnvironmentVariables: null, cancellationToken)
            .ConfigureAwait(false);
        if (!contextResult.TryGetSuccess(out var context))
        {
            contextResult.TryGetFailure(out var ctxFailure);
            return WinRackResult.Fail<CheckupReport>(
                ctxFailure.Code,
                ctxFailure.Detail,
                ctxFailure.Parameters);
        }

        var dismissedSet = new HashSet<string>(context.Settings.DismissedCheckupRuleIds, StringComparer.OrdinalIgnoreCase);
        var items = new List<CheckupItemResult>(_rules.Count);

        var passCount = 0;
        var warningCount = 0;
        var errorCount = 0;
        var dismissedCount = 0;

        foreach (var rule in _rules)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var evaluated = await rule.EvaluateAsync(context, cancellationToken).ConfigureAwait(false);
            if (rule.Category == CheckupRuleCategory.Baseline &&
                evaluated.Severity != CheckupSeverity.Pass &&
                dismissedSet.Contains(rule.RuleId))
            {
                evaluated = evaluated with
                {
                    Severity = CheckupSeverity.Dismissed,
                    IsDismissed = true,
                };
            }

            items.Add(evaluated);

            switch (evaluated.Severity)
            {
                case CheckupSeverity.Pass:
                    passCount++;
                    break;

                case CheckupSeverity.Dismissed:
                    dismissedCount++;
                    break;

                case CheckupSeverity.Error:
                    errorCount++;
                    break;

                case CheckupSeverity.Info:
                case CheckupSeverity.Warning:
                case CheckupSeverity.PolicyLocked:
                    warningCount++;
                    break;
            }
        }

        IReadOnlyList<CheckupOutputNotice> externalNotices = [];
        if (includeExternalScoopCheckup &&
            _commandExecutor is not null &&
            context.Roots is { UserRootExists: true })
        {
            var execResult = await _commandExecutor.ExecuteAsync(
                ScoopCommandBuilder.BuildCheckupArgs(),
                new ScoopCommandExecutionOptions
                {
                    IsWriteOperation = false,
                    Settings = context.Settings,
                },
                cancellationToken).ConfigureAwait(false);

            if (execResult.TryGetSuccess(out var completed))
            {
                externalNotices = CheckupOutputParser.Parse(completed.StandardOutput, completed.StandardError);
            }
            else if (execResult.TryGetFailure(out var execFailure))
            {
                cancellationToken.ThrowIfCancellationRequested();
                externalNotices =
                [
                    new CheckupOutputNotice(
                        "general",
                        CheckupSeverity.Warning,
                        $"External 'scoop checkup' failed ({execFailure.Code}): {SensitiveDataRedactor.Redact(execFailure.Detail ?? string.Empty)}"),
                ];
            }
        }

        return WinRackResult.Ok(new CheckupReport(
            _timeProvider.GetUtcNow(),
            context,
            items,
            externalNotices,
            passCount,
            warningCount,
            errorCount,
            dismissedCount));
    }

    /// <inheritdoc />
    public ValueTask<WinRackResult> ApplyFixAsync(
        string ruleId,
        CancellationToken cancellationToken = default)
        => ApplyFixAsync(ruleId, additionalEnvironmentVariables: null, cancellationToken);

    /// <inheritdoc />
    public async ValueTask<WinRackResult> ApplyFixAsync(
        string ruleId,
        IReadOnlyDictionary<string, string?>? additionalEnvironmentVariables,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ruleId))
        {
            return WinRackResult.Fail(WinRackErrorCode.ValidationFailed, "Checkup rule ID cannot be empty.");
        }

        var rule = _rules.FirstOrDefault(r => string.Equals(r.RuleId, ruleId.Trim(), StringComparison.OrdinalIgnoreCase));
        if (rule is null)
        {
            return WinRackResult.Fail(
                WinRackErrorCode.ValidationFailed,
                $"Unknown checkup rule '{ruleId}'.");
        }

        var contextResult = await BuildContextAsync(settingsOverride: null, additionalEnvironmentVariables, cancellationToken)
            .ConfigureAwait(false);
        if (!contextResult.TryGetSuccess(out var context))
        {
            contextResult.TryGetFailure(out var ctxFailure);
            return WinRackResult.Fail(ctxFailure.Code, ctxFailure.Detail, ctxFailure.Parameters);
        }

        return await rule.ApplyFixAsync(context, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult> SetRuleDismissedAsync(
        string ruleId,
        bool dismissed,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ruleId))
        {
            return WinRackResult.Fail(WinRackErrorCode.ValidationFailed, "Checkup rule ID cannot be empty.");
        }

        var trimmedId = ruleId.Trim();
        var matchingRule = _rules.FirstOrDefault(r => string.Equals(r.RuleId, trimmedId, StringComparison.OrdinalIgnoreCase));
        if (matchingRule is null || matchingRule.Category != CheckupRuleCategory.Baseline)
        {
            return WinRackResult.Fail(
                WinRackErrorCode.ValidationFailed,
                $"Only baseline checkup rules can be dismissed ('{trimmedId}').");
        }

        var saveResult = await _settingsStore.SetCheckupRuleDismissedAsync(
            matchingRule.RuleId,
            dismissed,
            cancellationToken).ConfigureAwait(false);

        if (saveResult.TryGetFailure(out var saveFailure))
        {
            return WinRackResult.Fail(saveFailure.Code, saveFailure.Detail, saveFailure.Parameters);
        }

        return WinRackResult.Ok();
    }

    private async ValueTask<WinRackResult<CheckupContext>> BuildContextAsync(
        WinRackSettings? settingsOverride,
        IReadOnlyDictionary<string, string?>? additionalEnvironmentVariables,
        CancellationToken cancellationToken)
    {
        WinRackSettings settings;
        if (settingsOverride is not null)
        {
            settings = settingsOverride;
        }
        else
        {
            var settingsResult = await _settingsStore.LoadAsync(cancellationToken).ConfigureAwait(false);
            if (!settingsResult.TryGetSuccess(out var loadedSettings))
            {
                settingsResult.TryGetFailure(out var settingsFailure);
                return WinRackResult.Fail<CheckupContext>(
                    settingsFailure.Code,
                    settingsFailure.Detail,
                    settingsFailure.Parameters);
            }

            settings = loadedSettings.Settings;
        }
        var rootsResult = _pathResolver.Resolve(settings);
        ScoopRootResolution? roots = null;
        if (rootsResult.TryGetSuccess(out var resolvedRoots))
        {
            roots = resolvedRoots;
        }

        var configResult = _configStore.ReadConfig();
        ScoopConfigSnapshot? scoopConfig = null;
        WinRackFailure? configFailure = null;
        if (configResult.TryGetSuccess(out var cfg))
        {
            scoopConfig = cfg;
        }
        else if (configResult.TryGetFailure(out var readFailure))
        {
            configFailure = readFailure;
        }

        IReadOnlyList<ScoopInstalledApp> installedApps = roots is not null
            ? _scanner.ScanInstalledApps(roots)
            : [];
        IReadOnlyList<ScoopBucketInfo> buckets = roots is not null
            ? _scanner.ScanBuckets(roots)
            : [];

        return WinRackResult.Ok(new CheckupContext(
            roots,
            settings,
            scoopConfig,
            installedApps,
            buckets,
            _pathProvider.DataRoot,
            configFailure,
            additionalEnvironmentVariables));
    }
}
