using ChonkyBird.WinRack.Core.Foundation.Elevation;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Persistence;

namespace ChonkyBird.WinRack.Core.Scoop.Checkup.Rules;

/// <summary>
/// Baseline checkup rule checking Windows Developer Mode (<c>AllowDevelopmentWithoutDevLicense = 1</c>)
/// and Group Policy lock enforcement (<c>Policies\...\Appx\AllowDevelopmentWithoutDevLicense = 0</c>).
/// </summary>
public sealed class BaselineDeveloperModeRule : ICheckupRule
{
    /// <summary>
    /// Canonical rule identifier (<c>baseline.developer-mode</c>).
    /// </summary>
    public const string CanonicalRuleId = "baseline.developer-mode";

    private const string AppModelUnlockSubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock";
    private const string PolicySubKey = @"SOFTWARE\Policies\Microsoft\Windows\Appx";
    private const string ValueName = "AllowDevelopmentWithoutDevLicense";

    private readonly IElevationHelper _elevationHelper;
    private readonly IChangeJournal? _changeJournal;
    private readonly Func<HklmDwordReadResult> _developerModeReader;
    private readonly Func<HklmDwordReadResult> _policyOverrideReader;

    /// <summary>
    /// Initializes a new <see cref="BaselineDeveloperModeRule"/>.
    /// </summary>
    /// <param name="elevationHelper">Restricted-ACL UAC elevation helper.</param>
    /// <param name="changeJournal">Optional change journal recording <c>HKLM</c> pre-change snapshots.</param>
    /// <param name="developerModeReader">Optional HKLM Developer Mode DWord reader seam.</param>
    /// <param name="policyOverrideReader">Optional HKLM GPO Appx policy DWord reader seam.</param>
    public BaselineDeveloperModeRule(
        IElevationHelper elevationHelper,
        IChangeJournal? changeJournal = null,
        Func<int?>? developerModeReader = null,
        Func<int?>? policyOverrideReader = null)
    {
        ArgumentNullException.ThrowIfNull(elevationHelper);

        _elevationHelper = elevationHelper;
        _changeJournal = changeJournal;
        _developerModeReader = WrapNullableIntReader(developerModeReader, () => CheckupRuleHelpers.ReadHklmDword(AppModelUnlockSubKey, ValueName));
        _policyOverrideReader = WrapNullableIntReader(policyOverrideReader, () => CheckupRuleHelpers.ReadHklmDword(PolicySubKey, ValueName));
    }

    private static Func<HklmDwordReadResult> WrapNullableIntReader(
        Func<int?>? seam,
        Func<HklmDwordReadResult> fallback)
        => seam is null
            ? fallback
            : () => seam() is int value
                ? new HklmDwordReadResult(RegistryDwordReadStatus.Present, value)
                : new HklmDwordReadResult(RegistryDwordReadStatus.Missing, null);

    /// <inheritdoc />
    public string RuleId => CanonicalRuleId;

    /// <inheritdoc />
    public CheckupRuleCategory Category => CheckupRuleCategory.Baseline;

    /// <inheritdoc />
    public bool RequiresElevation => true;

    /// <inheritdoc />
    public ValueTask<CheckupItemResult> EvaluateAsync(
        CheckupContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (_policyOverrideReader().Value == 0)
        {
            return ValueTask.FromResult(new CheckupItemResult(
                RuleId,
                Category,
                "Windows Developer Mode (Symlinks)",
                "Windows Developer Mode is disabled and locked by system Group Policy (GPO).",
                CheckupSeverity.PolicyLocked,
                RequiresElevation,
                CanAutoFix: false,
                RemediationHint: "Contact your system administrator to allow developer mode, or continue using directory junctions where supported."));
        }

        var devModeRead = _developerModeReader();
        if (devModeRead.Status == RegistryDwordReadStatus.UnsupportedOrUnreadable)
        {
            return ValueTask.FromResult(new CheckupItemResult(
                RuleId,
                Category,
                "Windows Developer Mode (Symlinks)",
                "Developer Mode registry value is unreadable or uses an unexpected value type.",
                CheckupSeverity.Warning,
                RequiresElevation,
                CanAutoFix: false,
                RemediationHint: "Inspect HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\AppModelUnlock\\AllowDevelopmentWithoutDevLicense manually."));
        }

        if (devModeRead.Value == 1)
        {
            return ValueTask.FromResult(new CheckupItemResult(
                RuleId,
                Category,
                "Windows Developer Mode (Symlinks)",
                "Developer Mode is enabled; non-elevated symlink creation is permitted.",
                CheckupSeverity.Pass,
                RequiresElevation,
                CanAutoFix: false));
        }

        return ValueTask.FromResult(new CheckupItemResult(
            RuleId,
            Category,
            "Windows Developer Mode (Symlinks)",
            "Developer Mode is disabled; symlink creation by SDK tools or Scoop manifests may require UAC.",
            CheckupSeverity.Warning,
            RequiresElevation,
            CanAutoFix: true,
            RemediationHint: "Enable Developer Mode (AllowDevelopmentWithoutDevLicense=1) via UAC."));
    }

    /// <inheritdoc />
    public ValueTask<WinRackResult> ApplyFixAsync(
        CheckupContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (_policyOverrideReader().Value == 0)
        {
            return ValueTask.FromResult(WinRackResult.Fail(
                WinRackErrorCode.ValidationFailed,
                "Developer Mode is locked by Group Policy and cannot be modified by WinRack."));
        }

        var current = _developerModeReader();
        if (current.Status == RegistryDwordReadStatus.UnsupportedOrUnreadable)
        {
            return ValueTask.FromResult(WinRackResult.Fail(
                WinRackErrorCode.ValidationFailed,
                "Cannot safely capture existing Developer Mode HKLM registry value state before modifying it."));
        }

        if (current.Value == 1)
        {
            return ValueTask.FromResult(WinRackResult.Ok());
        }

        return CheckupRuleHelpers.ApplyElevatedHklmSwitchAsync(
            _elevationHelper,
            _changeJournal,
            AppModelUnlockSubKey,
            ValueName,
            ElevatedActionKind.SetDeveloperMode,
            current.Value,
            "Enable Windows Developer Mode (Checkup baseline)",
            cancellationToken);
    }
}
