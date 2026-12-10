using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Scoop.Config;

namespace ChonkyBird.WinRack.Core.Scoop.Checkup.Rules;

/// <summary>
/// Baseline checkup rule ensuring Scoop's official usability polish keys
/// (<c>use_isolated_path</c>, <c>use_sqlite_cache</c>, <c>show_update_log=false</c>,
/// and <c>autostash_on_conflict=true</c>) are configured in <c>config.json</c>.
/// </summary>
public sealed class BaselineScoopPolishRule : ICheckupRule
{
    /// <summary>
    /// Canonical rule identifier (<c>baseline.scoop-polish</c>).
    /// </summary>
    public const string CanonicalRuleId = "baseline.scoop-polish";

    private readonly ScoopConfigStore _configStore;

    /// <summary>
    /// Initializes a new <see cref="BaselineScoopPolishRule"/>.
    /// </summary>
    /// <param name="configStore">Scoop config store applying usability polish keys.</param>
    public BaselineScoopPolishRule(ScoopConfigStore configStore)
    {
        ArgumentNullException.ThrowIfNull(configStore);
        _configStore = configStore;
    }

    /// <inheritdoc />
    public string RuleId => CanonicalRuleId;

    /// <inheritdoc />
    public CheckupRuleCategory Category => CheckupRuleCategory.Baseline;

    /// <inheritdoc />
    public bool RequiresElevation => false;

    /// <inheritdoc />
    public ValueTask<CheckupItemResult> EvaluateAsync(
        CheckupContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (context.Roots is null || !context.Roots.UserRootExists)
        {
            return ValueTask.FromResult(new CheckupItemResult(
                RuleId,
                Category,
                "Scoop Recommended Optimization Polish",
                "Scoop user installation is unavailable; cannot configure Scoop polish settings.",
                CheckupSeverity.Warning,
                RequiresElevation,
                CanAutoFix: false));
        }

        if (context.ScoopConfigLoadFailure is { } cfgFailure)
        {
            return ValueTask.FromResult(new CheckupItemResult(
                RuleId,
                Category,
                "Scoop Recommended Optimization Polish",
                $"Scoop config.json could not be parsed ({cfgFailure.Code}); repair it before applying polish settings.",
                CheckupSeverity.Error,
                RequiresElevation,
                CanAutoFix: false));
        }

        var cfg = context.ScoopConfig;
        var missingKeys = CollectMissingOrNonOptimalKeys(cfg);
        if (missingKeys.Count == 0)
        {
            return ValueTask.FromResult(new CheckupItemResult(
                RuleId,
                Category,
                "Scoop Recommended Optimization Polish",
                "use_isolated_path, use_sqlite_cache, show_update_log=false, and autostash_on_conflict are configured.",
                CheckupSeverity.Pass,
                RequiresElevation,
                CanAutoFix: false));
        }

        return ValueTask.FromResult(new CheckupItemResult(
            RuleId,
            Category,
            "Scoop Recommended Optimization Polish",
            $"Scoop usability polish keys need attention: {string.Join(", ", missingKeys)}.",
            CheckupSeverity.Warning,
            RequiresElevation,
            CanAutoFix: true,
            RemediationHint: "Enable use_isolated_path=true, use_sqlite_cache=true, show_update_log=false, and autostash_on_conflict=true in Scoop config.json."));
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult> ApplyFixAsync(
        CheckupContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (context.Roots is null || !context.Roots.UserRootExists)
        {
            return WinRackResult.Fail(
                WinRackErrorCode.ValidationFailed,
                "Scoop installation is required before applying Scoop polish settings.");
        }

        if (context.ScoopConfigLoadFailure is { } loadFailure)
        {
            return WinRackResult.Fail(loadFailure.Code, loadFailure.Detail, loadFailure.Parameters);
        }

        var configResult = await _configStore.ApplyScoopPolishBaselineAsync(cancellationToken).ConfigureAwait(false);
        if (configResult.TryGetFailure(out var configFailure))
        {
            return WinRackResult.Fail(configFailure.Code, configFailure.Detail, configFailure.Parameters);
        }

        return WinRackResult.Ok();
    }

    private static List<string> CollectMissingOrNonOptimalKeys(ScoopConfigSnapshot? cfg)
    {
        var missing = new List<string>(4);
        if (cfg?.UseIsolatedPath != true)
        {
            missing.Add("use_isolated_path=true");
        }

        if (cfg?.UseSqliteCache != true)
        {
            missing.Add("use_sqlite_cache=true");
        }

        if (cfg?.ShowUpdateLog != false)
        {
            missing.Add("show_update_log=false");
        }

        if (cfg?.AutostashOnConflict != true)
        {
            missing.Add("autostash_on_conflict=true");
        }

        return missing;
    }
}
