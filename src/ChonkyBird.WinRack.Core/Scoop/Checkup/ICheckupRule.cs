using ChonkyBird.WinRack.Core.Foundation.Errors;

namespace ChonkyBird.WinRack.Core.Scoop.Checkup;

/// <summary>
/// Contract for an individual environment health or baseline optimization rule in <see cref="ICheckupEngine"/>.
/// </summary>
public interface ICheckupRule
{
    /// <summary>
    /// Gets the stable dot-separated identifier (for example <c>baseline.aria2</c>).
    /// </summary>
    string RuleId { get; }

    /// <summary>
    /// Gets the rule classification (<see cref="CheckupRuleCategory.Baseline"/> or <see cref="CheckupRuleCategory.SystemHealth"/>).
    /// </summary>
    CheckupRuleCategory Category { get; }

    /// <summary>
    /// Gets a value indicating whether applying a fix requires UAC elevation.
    /// </summary>
    bool RequiresElevation { get; }

    /// <summary>
    /// Evaluates the current environment against this rule without performing mutations.
    /// </summary>
    /// <param name="context">Evaluated Scoop/WinRack workspace context.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The rule diagnostic result.</returns>
    ValueTask<CheckupItemResult> EvaluateAsync(
        CheckupContext context,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Applies automatic remediation for this rule when supported.
    /// </summary>
    /// <param name="context">Evaluated Scoop/WinRack workspace context.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Success or structured failure (for example <see cref="WinRackErrorCode.ElevationDenied"/> or <see cref="WinRackErrorCode.ValidationFailed"/>).</returns>
    ValueTask<WinRackResult> ApplyFixAsync(
        CheckupContext context,
        CancellationToken cancellationToken = default);
}
