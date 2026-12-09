using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Persistence;

namespace ChonkyBird.WinRack.Core.Scoop.Checkup;

/// <summary>
/// Coordinates evaluation, remediation, and dismissal persistence across all registered <see cref="ICheckupRule"/> checks.
/// </summary>
public interface ICheckupEngine
{
    /// <summary>
    /// Evaluates all registered checkup rules against the current Scoop and system environment.
    /// </summary>
    /// <param name="includeExternalScoopCheckup">
    /// When <see langword="true"/>, also executes read-only <c>scoop checkup</c> and parses its ANSI output into structured notices.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The aggregated <see cref="CheckupReport"/> or a structured failure.</returns>
    ValueTask<WinRackResult<CheckupReport>> RunAsync(
        bool includeExternalScoopCheckup = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Evaluates all registered checkup rules using the supplied <paramref name="settings"/> snapshot without
    /// reloading or triggering corruption recovery on <c>settings.json</c>.
    /// </summary>
    /// <param name="settings">Pre-loaded settings snapshot used for path resolution and baseline dismissals.</param>
    /// <param name="includeExternalScoopCheckup">Whether to include external <c>scoop checkup</c> notices.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The aggregated <see cref="CheckupReport"/> or a structured failure.</returns>
    ValueTask<WinRackResult<CheckupReport>> RunWithSettingsAsync(
        WinRackSettings settings,
        bool includeExternalScoopCheckup = false,
        CancellationToken cancellationToken = default)
        => RunAsync(includeExternalScoopCheckup, cancellationToken);

    /// <summary>
    /// Applies the automatic fix implemented by the rule identified by <paramref name="ruleId"/>.
    /// </summary>
    /// <param name="ruleId">Target checkup rule identifier.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Success or structured error.</returns>
    ValueTask<WinRackResult> ApplyFixAsync(
        string ruleId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Applies the automatic fix implemented by <paramref name="ruleId"/> with optional transient environment
    /// overrides (such as onboarding proxy settings) forwarded solely to child processes.
    /// </summary>
    /// <param name="ruleId">Target checkup rule identifier.</param>
    /// <param name="additionalEnvironmentVariables">Optional transient environment variables passed to child commands.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Success or structured error.</returns>
    ValueTask<WinRackResult> ApplyFixAsync(
        string ruleId,
        IReadOnlyDictionary<string, string?>? additionalEnvironmentVariables,
        CancellationToken cancellationToken = default)
        => ApplyFixAsync(ruleId, cancellationToken);

    /// <summary>
    /// Persists whether <paramref name="ruleId"/> is dismissed inside <c>settings.json</c> (<c>dismissedCheckupRuleIds</c>).
    /// </summary>
    /// <param name="ruleId">Baseline rule identifier to dismiss or restore.</param>
    /// <param name="dismissed"><see langword="true"/> to hide baseline warnings; <see langword="false"/> to restore visibility.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Success or structured error.</returns>
    ValueTask<WinRackResult> SetRuleDismissedAsync(
        string ruleId,
        bool dismissed,
        CancellationToken cancellationToken = default);
}
