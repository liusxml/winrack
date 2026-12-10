using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Scoop.Config;
using ChonkyBird.WinRack.Core.Scoop.Execution;

namespace ChonkyBird.WinRack.Core.Scoop.Checkup.Rules;

/// <summary>
/// Baseline checkup rule ensuring <c>main/aria2</c> is installed and Scoop's multi-connection
/// download baseline (<c>aria2-split</c> in <c>{5, 8, 16}</c>, default <c>8</c>, <c>aria2-min-split-size="1M"</c>) is enabled.
/// </summary>
public sealed class BaselineAria2Rule : ICheckupRule
{
    /// <summary>
    /// Canonical rule identifier (<c>baseline.aria2</c>).
    /// </summary>
    public const string CanonicalRuleId = "baseline.aria2";

    private readonly IScoopCommandExecutor _commandExecutor;
    private readonly ScoopConfigStore _configStore;

    /// <summary>
    /// Initializes a new <see cref="BaselineAria2Rule"/>.
    /// </summary>
    /// <param name="commandExecutor">Scoop CLI executor used to install <c>main/aria2</c>.</param>
    /// <param name="configStore">Scoop config store applying <c>aria2-*</c> baseline keys.</param>
    public BaselineAria2Rule(
        IScoopCommandExecutor commandExecutor,
        ScoopConfigStore configStore)
    {
        ArgumentNullException.ThrowIfNull(commandExecutor);
        ArgumentNullException.ThrowIfNull(configStore);

        _commandExecutor = commandExecutor;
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
                "Aria2 Multi-Connection Downloader",
                "Scoop user installation is unavailable; cannot configure aria2.",
                CheckupSeverity.Warning,
                RequiresElevation,
                CanAutoFix: false));
        }

        if (context.ScoopConfigLoadFailure is { } cfgFailure)
        {
            return ValueTask.FromResult(new CheckupItemResult(
                RuleId,
                Category,
                "Aria2 Multi-Connection Downloader",
                $"Scoop config.json could not be parsed ({cfgFailure.Code}); repair it before configuring aria2.",
                CheckupSeverity.Error,
                RequiresElevation,
                CanAutoFix: false));
        }

        var aria2Installed = CheckupRuleHelpers.HasActiveApp(context.InstalledApps, "aria2");
        var cfg = context.ScoopConfig;
        var configOptimal = cfg is
        {
            Aria2Enabled: true,
            Aria2WarningEnabled: false,
            Aria2Split: 5 or 8 or 16,
            Aria2MaxConnectionPerServer: 5 or 8 or 16,
        } && string.Equals(cfg.Aria2MinSplitSize, "1M", StringComparison.OrdinalIgnoreCase);

        if (aria2Installed && configOptimal)
        {
            return ValueTask.FromResult(new CheckupItemResult(
                RuleId,
                Category,
                "Aria2 Multi-Connection Downloader",
                $"aria2 is installed and configured with {cfg!.Aria2Split}-connection 1M splits.",
                CheckupSeverity.Pass,
                RequiresElevation,
                CanAutoFix: false));
        }

        var reason = !aria2Installed
            ? "aria2 is not installed; downloads run single-threaded."
            : "aria2 download parameters differ from WinRack's recommended 8-connection (5/8/16 supported) 1M split baseline.";

        return ValueTask.FromResult(new CheckupItemResult(
            RuleId,
            Category,
            "Aria2 Multi-Connection Downloader",
            reason,
            CheckupSeverity.Warning,
            RequiresElevation,
            CanAutoFix: true,
            RemediationHint: "Install main/aria2 and enable aria2-enabled=true, aria2-split=8, aria2-min-split-size=\"1M\"."));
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
            return WinRackResult.Fail(WinRackErrorCode.ValidationFailed, "Scoop installation is required before installing aria2.");
        }

        if (context.ScoopConfigLoadFailure is { } loadFailure)
        {
            return WinRackResult.Fail(loadFailure.Code, loadFailure.Detail, loadFailure.Parameters);
        }

        var installResult = await CheckupRuleHelpers.EnsureScoopPackageInstalledAsync(
            _commandExecutor,
            context,
            "main/aria2",
            "aria2",
            cancellationToken).ConfigureAwait(false);
        if (installResult.TryGetFailure(out var installFailure))
        {
            return WinRackResult.Fail(installFailure.Code, installFailure.Detail, installFailure.Parameters);
        }

        var configResult = await _configStore.ApplyAria2BaselineAsync(cancellationToken).ConfigureAwait(false);
        if (configResult.TryGetFailure(out var configFailure))
        {
            return WinRackResult.Fail(configFailure.Code, configFailure.Detail, configFailure.Parameters);
        }

        return WinRackResult.Ok();
    }
}
