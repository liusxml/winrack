using System.Security;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using Microsoft.Win32;

namespace ChonkyBird.WinRack.Core.Scoop.Checkup.Rules;

/// <summary>
/// Read-only system health rule probing Windows Terminal (<c>wt.exe</c>) availability under local paths
/// and inspecting <c>HKCU\Console\%%Startup</c> default terminal registration.
/// </summary>
public sealed class WindowsTerminalRule : ICheckupRule
{
    /// <summary>
    /// Canonical rule identifier (<c>health.windows-terminal</c>).
    /// </summary>
    public const string CanonicalRuleId = "health.windows-terminal";

    private const string DefaultStartupSubKey = @"Console\%%Startup";
    private const string UnsetDelegationGuid = "{00000000-0000-0000-0000-000000000000}";
    private const string LegacyConHostGuid = "{B23D10C0-E52E-411E-9D5B-C09FDF709C7D}";
    private const string OfficialRemediationHint =
        "Install Windows Terminal via Microsoft Store (9N0DX20HK701) or 'winget install --id Microsoft.WindowsTerminal --source winget'.";

    private readonly Func<string, string?> _environmentReader;
    private readonly string? _localAppDataDirectory;
    private readonly Func<bool> _isDefaultTerminalProbe;

    /// <summary>
    /// Initializes a new <see cref="WindowsTerminalRule"/>.
    /// </summary>
    /// <param name="environmentReader">Optional environment reader for testing <c>PATH</c> probing.</param>
    /// <param name="localAppDataDirectory">Optional <c>LOCALAPPDATA</c> override for testing.</param>
    /// <param name="isDefaultTerminalProbe">Optional read-only probe override for <c>HKCU\Console\%%Startup</c>.</param>
    public WindowsTerminalRule(
        Func<string, string?>? environmentReader = null,
        string? localAppDataDirectory = null,
        Func<bool>? isDefaultTerminalProbe = null)
    {
        _environmentReader = environmentReader ?? Environment.GetEnvironmentVariable;
        _localAppDataDirectory = localAppDataDirectory;
        _isDefaultTerminalProbe = isDefaultTerminalProbe ?? ReadDefaultTerminalConfigured;
    }

    /// <inheritdoc />
    public string RuleId => CanonicalRuleId;

    /// <inheritdoc />
    public CheckupRuleCategory Category => CheckupRuleCategory.SystemHealth;

    /// <inheritdoc />
    public bool RequiresElevation => false;

    /// <inheritdoc />
    public ValueTask<CheckupItemResult> EvaluateAsync(
        CheckupContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        var wtExecutable = ResolveWindowsTerminalExecutable();
        if (wtExecutable is null)
        {
            return ValueTask.FromResult(new CheckupItemResult(
                RuleId,
                Category,
                "Windows Terminal",
                "Windows Terminal (wt.exe) was not found in WindowsApps or local PATH.",
                CheckupSeverity.Warning,
                RequiresElevation,
                CanAutoFix: false,
                RemediationHint: OfficialRemediationHint));
        }

        if (_isDefaultTerminalProbe())
        {
            return ValueTask.FromResult(new CheckupItemResult(
                RuleId,
                Category,
                "Windows Terminal",
                "Windows Terminal is installed and configured as the default terminal host.",
                CheckupSeverity.Pass,
                RequiresElevation,
                CanAutoFix: false));
        }

        return ValueTask.FromResult(new CheckupItemResult(
            RuleId,
            Category,
            "Windows Terminal",
            "Windows Terminal is installed, but another host is currently set as the Windows default terminal.",
            CheckupSeverity.Info,
            RequiresElevation,
            CanAutoFix: false,
            RemediationHint: "Open Windows Settings -> System -> For developers (or Windows Terminal Settings) to set Windows Terminal as default."));
    }

    /// <inheritdoc />
    public ValueTask<WinRackResult> ApplyFixAsync(
        CheckupContext context,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(WinRackResult.Fail(
            WinRackErrorCode.ValidationFailed,
            "Windows Terminal installation is guided interactively outside Checkup autofix."));

    /// <summary>
    /// Resolves <c>wt.exe</c> from <c>%LOCALAPPDATA%\Microsoft\WindowsApps</c> or local <c>PATH</c> entries.
    /// </summary>
    /// <returns>Validated local path to <c>wt.exe</c>, or <see langword="null"/> when absent.</returns>
    public string? ResolveWindowsTerminalExecutable()
    {
        var localAppData = _localAppDataDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData) &&
            LocalPathGuard.TryNormalizeLocalPath(localAppData, out var safeLocalAppData))
        {
            var windowsAppsCandidate = Path.Combine(safeLocalAppData, "Microsoft", "WindowsApps", "wt.exe");
            if (LocalPathGuard.IsSafeLocalPath(windowsAppsCandidate) && File.Exists(windowsAppsCandidate))
            {
                return windowsAppsCandidate;
            }
        }

        var pathValue = _environmentReader("PATH");
        if (string.IsNullOrWhiteSpace(pathValue))
        {
            return null;
        }

        foreach (var segment in pathValue.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!LocalPathGuard.TryNormalizeLocalPath(segment, out var safeDir))
            {
                continue;
            }

            var candidate = Path.Combine(safeDir, "wt.exe");
            if (LocalPathGuard.IsSafeLocalPath(candidate) && File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    internal static bool IsModernDefaultTerminalGuid(string? guidText)
    {
        if (string.IsNullOrWhiteSpace(guidText))
        {
            return false;
        }

        var trimmed = guidText.Trim();
        return Guid.TryParse(trimmed, out _) &&
               !string.Equals(trimmed, UnsetDelegationGuid, StringComparison.OrdinalIgnoreCase) &&
               !string.Equals(trimmed, LegacyConHostGuid, StringComparison.OrdinalIgnoreCase);
    }

    private static bool ReadDefaultTerminalConfigured()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(DefaultStartupSubKey, writable: false);
            if (key is null)
            {
                return false;
            }

            var delegationConsole = key.GetValue("DelegationConsole", defaultValue: null) as string;
            var delegationTerminal = key.GetValue("DelegationTerminal", defaultValue: null) as string;
            return IsModernDefaultTerminalGuid(delegationConsole) &&
                   IsModernDefaultTerminalGuid(delegationTerminal);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }
}
