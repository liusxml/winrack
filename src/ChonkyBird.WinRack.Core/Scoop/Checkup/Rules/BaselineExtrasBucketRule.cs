using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Scoop.Execution;

namespace ChonkyBird.WinRack.Core.Scoop.Checkup.Rules;

/// <summary>
/// Baseline checkup rule ensuring the official <c>extras</c> bucket is registered.
/// </summary>
public sealed class BaselineExtrasBucketRule : ICheckupRule
{
    /// <summary>
    /// Canonical rule identifier (<c>baseline.extras-bucket</c>).
    /// </summary>
    public const string CanonicalRuleId = "baseline.extras-bucket";

    private readonly IScoopCommandExecutor _commandExecutor;

    /// <summary>
    /// Initializes a new <see cref="BaselineExtrasBucketRule"/>.
    /// </summary>
    /// <param name="commandExecutor">Scoop CLI executor used to add the <c>extras</c> bucket.</param>
    public BaselineExtrasBucketRule(IScoopCommandExecutor commandExecutor)
    {
        ArgumentNullException.ThrowIfNull(commandExecutor);
        _commandExecutor = commandExecutor;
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
                "Scoop Extras Bucket",
                "Scoop user installation is unavailable.",
                CheckupSeverity.Warning,
                RequiresElevation,
                CanAutoFix: false));
        }

        var extrasBucket = CheckupRuleHelpers.FindBucket(context.Buckets, "extras");
        if (extrasBucket is null)
        {
            return ValueTask.FromResult(new CheckupItemResult(
                RuleId,
                Category,
                "Scoop Extras Bucket",
                "The extras bucket (GUI apps & utilities) is not added yet.",
                CheckupSeverity.Warning,
                RequiresElevation,
                CanAutoFix: true,
                RemediationHint: "Run 'scoop bucket add extras'."));
        }

        if (CheckupRuleHelpers.IsOfficialExtrasOrigin(extrasBucket.OriginUrl))
        {
            return ValueTask.FromResult(new CheckupItemResult(
                RuleId,
                Category,
                "Scoop Extras Bucket",
                "Official extras bucket is configured.",
                CheckupSeverity.Pass,
                RequiresElevation,
                CanAutoFix: false));
        }

        return ValueTask.FromResult(new CheckupItemResult(
            RuleId,
            Category,
            "Scoop Extras Bucket",
            $"A bucket named 'extras' exists, but its Git origin ('{SensitiveDataRedactor.Redact(extrasBucket.OriginUrl ?? "none")}') does not match ScoopInstaller/Extras.",
            CheckupSeverity.Warning,
            RequiresElevation,
            CanAutoFix: false,
            RemediationHint: "Inspect your custom 'extras' bucket origin manually before replacing or re-adding it."));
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
            return WinRackResult.Fail(WinRackErrorCode.ValidationFailed, "Scoop installation is required before adding buckets.");
        }

        var extrasBucket = CheckupRuleHelpers.FindBucket(context.Buckets, "extras");
        if (extrasBucket is not null)
        {
            if (CheckupRuleHelpers.IsOfficialExtrasOrigin(extrasBucket.OriginUrl))
            {
                return WinRackResult.Ok();
            }

            return WinRackResult.Fail(
                WinRackErrorCode.ValidationFailed,
                $"Existing 'extras' bucket points to non-official origin '{SensitiveDataRedactor.Redact(extrasBucket.OriginUrl ?? "none")}'; remove or migrate it manually.");
        }

        var argsResult = ScoopCommandBuilder.BuildBucketAddArgs("extras");
        if (!argsResult.TryGetSuccess(out var args))
        {
            argsResult.TryGetFailure(out var argsFailure);
            return WinRackResult.Fail(argsFailure.Code, argsFailure.Detail, argsFailure.Parameters);
        }

        var execResult = await _commandExecutor.ExecuteAsync(
            args,
            new ScoopCommandExecutionOptions
            {
                IsWriteOperation = true,
                Settings = context.Settings,
                AdditionalEnvironmentVariables = context.AdditionalEnvironmentVariables,
            },
            cancellationToken).ConfigureAwait(false);

        if (!execResult.TryGetSuccess(out var completed))
        {
            execResult.TryGetFailure(out var execFailure);
            return WinRackResult.Fail(execFailure.Code, execFailure.Detail, execFailure.Parameters);
        }

        if (completed.ExitCode != 0)
        {
            var detail = string.IsNullOrWhiteSpace(completed.StandardError)
                ? completed.StandardOutput
                : completed.StandardError;
            return WinRackResult.Fail(
                WinRackErrorCode.GeneralError,
                $"Adding 'extras' bucket exited with code {completed.ExitCode}: {SensitiveDataRedactor.Redact(detail)}");
        }

        return WinRackResult.Ok();
    }
}
