using System.Text.RegularExpressions;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Scoop.Execution;

namespace ChonkyBird.WinRack.Core.Scoop.Checkup.Rules;

/// <summary>
/// System health rule probing <c>pwsh.exe</c> (<c>&gt;= 7.2</c>) or fallback <c>powershell.exe</c> (<c>&gt;= 5.1</c>)
/// through <see cref="IProcessRunner"/> with short probe timeouts and closed <c>stdin</c>.
/// </summary>
public sealed partial class PowerShellVersionRule : ICheckupRule
{
    /// <summary>
    /// Canonical rule identifier (<c>health.powershell-version</c>).
    /// </summary>
    public const string CanonicalRuleId = "health.powershell-version";

    private static readonly Version MinPwshVersion = new(7, 2);
    private static readonly Version MinWinPowerShellVersion = new(5, 1);
    private const string OfficialPowerShellRemediationHint =
        "Install PowerShell 7+ via Microsoft Store (9MZ1SNWT0N5D) or 'winget install --id Microsoft.PowerShell --source winget'.";

    private readonly IProcessRunner _processRunner;
    private readonly Func<string, string?> _environmentReader;

    /// <summary>
    /// Initializes a new <see cref="PowerShellVersionRule"/>.
    /// </summary>
    /// <param name="processRunner">Process runner executing version probes.</param>
    /// <param name="environmentReader">Optional environment reader for testing <c>PATH</c> probing.</param>
    public PowerShellVersionRule(
        IProcessRunner processRunner,
        Func<string, string?>? environmentReader = null)
    {
        ArgumentNullException.ThrowIfNull(processRunner);

        _processRunner = processRunner;
        _environmentReader = environmentReader ?? Environment.GetEnvironmentVariable;
    }

    /// <inheritdoc />
    public string RuleId => CanonicalRuleId;

    /// <inheritdoc />
    public CheckupRuleCategory Category => CheckupRuleCategory.SystemHealth;

    /// <inheritdoc />
    public bool RequiresElevation => false;

    /// <inheritdoc />
    public async ValueTask<CheckupItemResult> EvaluateAsync(
        CheckupContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        var exePath = ScoopCommandBuilder.ResolvePowerShellExecutable(_environmentReader);
        if (exePath is null)
        {
            return new CheckupItemResult(
                RuleId,
                Category,
                "PowerShell Runtime Version",
                "Neither pwsh.exe (>= 7.2) nor powershell.exe (>= 5.1) was found locally.",
                CheckupSeverity.Error,
                RequiresElevation,
                CanAutoFix: false,
                RemediationHint: OfficialPowerShellRemediationHint);
        }

        var isPwshCore = string.Equals(Path.GetFileName(exePath), "pwsh.exe", StringComparison.OrdinalIgnoreCase);
        IReadOnlyList<string> args = isPwshCore
            ? ["--version"]
            : ["-NoProfile", "-NonInteractive", "-Command", "$PSVersionTable.PSVersion.ToString()"];

        var runResult = await _processRunner.RunAsync(
            new ProcessExecutionRequest
            {
                FilePath = exePath,
                Arguments = args,
                Timeout = ProcessExecutionRequest.DefaultShortProbeTimeout,
                UseFreshEnvironment = true,
                StandardInputText = null,
            },
            cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();

        if (!runResult.TryGetSuccess(out var execution) || execution.ExitCode != 0)
        {
            return new CheckupItemResult(
                RuleId,
                Category,
                "PowerShell Runtime Version",
                $"Failed to probe PowerShell version at '{Path.GetFileName(exePath)}'.",
                CheckupSeverity.Error,
                RequiresElevation,
                CanAutoFix: false);
        }

        var parsedVersion = TryParseVersion(execution.StandardOutput);
        if (parsedVersion is null)
        {
            return new CheckupItemResult(
                RuleId,
                Category,
                "PowerShell Runtime Version",
                $"Unable to parse PowerShell version from output: '{execution.StandardOutput.Trim()}'.",
                CheckupSeverity.Warning,
                RequiresElevation,
                CanAutoFix: false);
        }

        if (isPwshCore)
        {
            if (parsedVersion >= MinPwshVersion)
            {
                return new CheckupItemResult(
                    RuleId,
                    Category,
                    "PowerShell Runtime Version",
                    $"PowerShell (pwsh) {parsedVersion} meets minimum {MinPwshVersion}.",
                    CheckupSeverity.Pass,
                    RequiresElevation,
                    CanAutoFix: false);
            }

            return new CheckupItemResult(
                RuleId,
                Category,
                "PowerShell Runtime Version",
                $"PowerShell (pwsh) {parsedVersion} is below recommended minimum {MinPwshVersion}.",
                CheckupSeverity.Warning,
                RequiresElevation,
                CanAutoFix: false,
                RemediationHint: OfficialPowerShellRemediationHint);
        }

        if (parsedVersion >= MinWinPowerShellVersion)
        {
            return new CheckupItemResult(
                RuleId,
                Category,
                "PowerShell Runtime Version",
                $"Windows PowerShell {parsedVersion} is available as fallback; installing PowerShell 7+ is recommended.",
                CheckupSeverity.Warning,
                RequiresElevation,
                CanAutoFix: false,
                RemediationHint: OfficialPowerShellRemediationHint);
        }

        return new CheckupItemResult(
            RuleId,
            Category,
            "PowerShell Runtime Version",
            $"Windows PowerShell {parsedVersion} is below minimum {MinWinPowerShellVersion}.",
            CheckupSeverity.Error,
            RequiresElevation,
            CanAutoFix: false,
            RemediationHint: OfficialPowerShellRemediationHint);
    }

    /// <inheritdoc />
    public ValueTask<WinRackResult> ApplyFixAsync(
        CheckupContext context,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(WinRackResult.Fail(
            WinRackErrorCode.ValidationFailed,
            "PowerShell runtime upgrades are managed explicitly outside Checkup autofix."));

    /// <summary>
    /// Extracts a numeric <see cref="Version"/> token from <c>pwsh --version</c> or <c>$PSVersionTable.PSVersion</c>.
    /// </summary>
    /// <param name="rawOutput">Raw stdout text.</param>
    /// <returns>Parsed <see cref="Version"/> or <see langword="null"/>.</returns>
    public static Version? TryParseVersion(string? rawOutput)
    {
        if (string.IsNullOrWhiteSpace(rawOutput))
        {
            return null;
        }

        var match = VersionTokenRegex().Match(rawOutput);
        return match.Success && Version.TryParse(match.Value, out var parsed)
            ? parsed
            : null;
    }

    [GeneratedRegex(@"\b\d+\.\d+(?:\.\d+)?\b", RegexOptions.CultureInvariant)]
    private static partial Regex VersionTokenRegex();
}
