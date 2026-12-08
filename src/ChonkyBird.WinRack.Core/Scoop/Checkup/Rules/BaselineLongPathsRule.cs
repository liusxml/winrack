using ChonkyBird.WinRack.Core.Foundation.Elevation;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Persistence;

namespace ChonkyBird.WinRack.Core.Scoop.Checkup.Rules;

/// <summary>
/// Baseline checkup rule verifying Windows NTFS long-path support (<c>LongPathsEnabled = 1</c>)
/// and enabling it via the restricted-ACL UAC helper with <see cref="IChangeJournal"/> backup.
/// </summary>
public sealed class BaselineLongPathsRule : ICheckupRule
{
    /// <summary>
    /// Canonical rule identifier (<c>baseline.long-paths</c>).
    /// </summary>
    public const string CanonicalRuleId = "baseline.long-paths";

    private const string FileSystemSubKey = @"SYSTEM\CurrentControlSet\Control\FileSystem";
    private const string ValueName = "LongPathsEnabled";

    private readonly IElevationHelper _elevationHelper;
    private readonly IChangeJournal? _changeJournal;
    private readonly Func<HklmDwordReadResult> _longPathsReader;

    /// <summary>
    /// Initializes a new <see cref="BaselineLongPathsRule"/>.
    /// </summary>
    /// <param name="elevationHelper">Restricted-ACL UAC elevation helper.</param>
    /// <param name="changeJournal">Optional change journal recording <c>HKLM</c> pre-change snapshots.</param>
    /// <param name="longPathsReader">Optional HKLM DWord reader seam defaulting to real Registry reads.</param>
    public BaselineLongPathsRule(
        IElevationHelper elevationHelper,
        IChangeJournal? changeJournal = null,
        Func<int?>? longPathsReader = null)
    {
        ArgumentNullException.ThrowIfNull(elevationHelper);

        _elevationHelper = elevationHelper;
        _changeJournal = changeJournal;
        _longPathsReader = longPathsReader is null
            ? () => CheckupRuleHelpers.ReadHklmDword(FileSystemSubKey, ValueName)
            : () =>
            {
                var value = longPathsReader();
                return value is int v
                    ? new HklmDwordReadResult(RegistryDwordReadStatus.Present, v)
                    : new HklmDwordReadResult(RegistryDwordReadStatus.Missing, null);
            };
    }

    /// <summary>
    /// Initializes a new <see cref="BaselineLongPathsRule"/> with a status-aware HKLM reader seam.
    /// </summary>
    /// <param name="elevationHelper">Restricted-ACL UAC elevation helper.</param>
    /// <param name="changeJournal">Optional change journal recording <c>HKLM</c> pre-change snapshots.</param>
    /// <param name="typedReader">Status-aware HKLM reader seam distinguishing missing vs unreadable/unsupported keys.</param>
    public BaselineLongPathsRule(
        IElevationHelper elevationHelper,
        IChangeJournal? changeJournal,
        Func<HklmDwordReadResult> typedReader)
    {
        ArgumentNullException.ThrowIfNull(elevationHelper);
        ArgumentNullException.ThrowIfNull(typedReader);

        _elevationHelper = elevationHelper;
        _changeJournal = changeJournal;
        _longPathsReader = typedReader;
    }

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

        var read = _longPathsReader();
        if (read.Status == RegistryDwordReadStatus.UnsupportedOrUnreadable)
        {
            return ValueTask.FromResult(new CheckupItemResult(
                RuleId,
                Category,
                "Windows NTFS Long Paths",
                "LongPathsEnabled registry value is unreadable or uses an unexpected value type.",
                CheckupSeverity.Warning,
                RequiresElevation,
                CanAutoFix: false,
                RemediationHint: "Inspect HKLM\\SYSTEM\\CurrentControlSet\\Control\\FileSystem\\LongPathsEnabled manually."));
        }

        if (read.Value == 1)
        {
            return ValueTask.FromResult(new CheckupItemResult(
                RuleId,
                Category,
                "Windows NTFS Long Paths",
                "NTFS LongPathsEnabled is set to 1.",
                CheckupSeverity.Pass,
                RequiresElevation,
                CanAutoFix: false));
        }

        return ValueTask.FromResult(new CheckupItemResult(
            RuleId,
            Category,
            "Windows NTFS Long Paths",
            "LongPathsEnabled is disabled; deep package trees (Node/Rust/SDK) may hit 260-char path errors.",
            CheckupSeverity.Warning,
            RequiresElevation,
            CanAutoFix: true,
            RemediationHint: "Enable HKLM\\SYSTEM\\CurrentControlSet\\Control\\FileSystem\\LongPathsEnabled=1 (requires UAC; reopen active shells afterward)."));
    }

    /// <inheritdoc />
    public ValueTask<WinRackResult> ApplyFixAsync(
        CheckupContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        var current = _longPathsReader();
        if (current.Status == RegistryDwordReadStatus.UnsupportedOrUnreadable)
        {
            return ValueTask.FromResult(WinRackResult.Fail(
                WinRackErrorCode.ValidationFailed,
                "Cannot safely capture existing LongPathsEnabled HKLM registry value state before modifying it."));
        }

        if (current.Value == 1)
        {
            return ValueTask.FromResult(WinRackResult.Ok());
        }

        return CheckupRuleHelpers.ApplyElevatedHklmSwitchAsync(
            _elevationHelper,
            _changeJournal,
            FileSystemSubKey,
            ValueName,
            ElevatedActionKind.SetLongPaths,
            current.Value,
            "Enable Windows NTFS LongPathsEnabled (Checkup baseline)",
            cancellationToken);
    }
}
