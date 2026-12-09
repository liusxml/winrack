using System.Buffers;
using System.Security;
using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using Microsoft.Win32;

namespace ChonkyBird.WinRack.Core.Launcher.Registry;

/// <summary>
/// Manages user-mode Explorer classic context menu entries (<c>*\shell\AddToWinRack</c> and
/// <c>Directory\shell\AddToWinRack</c>) with explicit <c>MultiSelectModel = "Single"</c> written directly on the
/// verb key rather than inside <c>command</c>.
/// </summary>
public sealed class ClassicContextMenuRegistrar : IContextMenuRegistrar
{
    /// <summary>
    /// Default HKCU classes subkey root (<c>Software\Classes</c>).
    /// </summary>
    public const string DefaultClassesSubKey = @"Software\Classes";

    /// <summary>
    /// Registry value name enforcing single-selection invocation on the classic Explorer verb key.
    /// </summary>
    public const string MultiSelectModelValueName = "MultiSelectModel";

    /// <summary>
    /// Expected value of <see cref="MultiSelectModelValueName"/> (<c>Single</c>).
    /// </summary>
    public const string MultiSelectModelSingle = "Single";

    /// <summary>
    /// Default menu caption displayed when no localized label override is supplied.
    /// </summary>
    public const string DefaultMenuLabel = "Add to WinRack";

    private const string VerbKeyName = "AddToWinRack";
    private const string AddLaunchToken = "--add-launch";
    private const string FileVerbRelativeSubKey = @"*\shell\" + VerbKeyName;
    private const string DirectoryVerbRelativeSubKey = @"Directory\shell\" + VerbKeyName;
    private static readonly SearchValues<char> ForbiddenPathChars = SearchValues.Create("\"\r\n\0");

    private readonly ICrossProcessLockManager _lockManager;
    private readonly IChangeJournal? _changeJournal;
    private readonly IAuditLogWriter? _auditLogWriter;
    private readonly TimeProvider _timeProvider;
    private readonly string _classesSubKey;

    /// <summary>
    /// Initializes a new instance of <see cref="ClassicContextMenuRegistrar"/>.
    /// </summary>
    /// <param name="lockManager">Cross-process lock manager guarding <see cref="LockDomain.Launcher"/>.</param>
    /// <param name="changeJournal">Optional change journal recording <see cref="ChangeTrigger.LauncherRegistry"/> snapshots.</param>
    /// <param name="auditLogWriter">Optional audit writer for context menu operations.</param>
    /// <param name="timeProvider">Optional injectable time provider; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="classesSubKey">HKCU classes subkey root (overridable for isolated tests).</param>
    public ClassicContextMenuRegistrar(
        ICrossProcessLockManager lockManager,
        IChangeJournal? changeJournal = null,
        IAuditLogWriter? auditLogWriter = null,
        TimeProvider? timeProvider = null,
        string classesSubKey = DefaultClassesSubKey)
    {
        ArgumentNullException.ThrowIfNull(lockManager);
        ArgumentException.ThrowIfNullOrWhiteSpace(classesSubKey);

        _lockManager = lockManager;
        _changeJournal = changeJournal;
        _auditLogWriter = auditLogWriter;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _classesSubKey = classesSubKey.Replace('/', '\\').Trim('\\');
    }

    /// <inheritdoc />
    public ValueTask<WinRackResult<bool>> IsRegisteredAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            var registered = IsVerbRegistered(GetVerbSubKey(FileVerbRelativeSubKey)) &&
                             IsVerbRegistered(GetVerbSubKey(DirectoryVerbRelativeSubKey));
            return ValueTask.FromResult(WinRackResult.Ok(registered));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return ValueTask.FromResult(WinRackResult.Fail<bool>(WinRackErrorCode.GeneralError, ex.Message));
        }
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<ContextMenuMutationResult>> RegisterAsync(
        string appExecutablePath,
        string? menuLabel = null,
        CancellationToken cancellationToken = default)
    {
        if (!LocalPathGuard.TryNormalizeLocalPath(appExecutablePath, out var normalizedExePath) ||
            normalizedExePath.AsSpan().ContainsAny(ForbiddenPathChars))
        {
            return WinRackResult.Fail<ContextMenuMutationResult>(
                WinRackErrorCode.ValidationFailed,
                "Executable path for classic context menu registration must be a valid local path.");
        }

        var effectiveLabel = string.IsNullOrWhiteSpace(menuLabel) ? DefaultMenuLabel : menuLabel.Trim();
        var expectedIcon = $"{normalizedExePath},0";
        var expectedCommand = $"\"{normalizedExePath}\" {AddLaunchToken} \"%1\"";

        var lockResult = await _lockManager.AcquireAsync(
            LockDomain.Launcher,
            "launcher.context-menu.register",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!lockResult.TryGetSuccess(out var lease))
        {
            lockResult.TryGetFailure(out var lockFailure);
            return WinRackResult.Fail<ContextMenuMutationResult>(
                lockFailure.Code,
                lockFailure.Detail,
                lockFailure.Parameters);
        }

        await using (lease.ConfigureAwait(false))
        {
            try
            {
                var fileVerbKey = GetVerbSubKey(FileVerbRelativeSubKey);
                var directoryVerbKey = GetVerbSubKey(DirectoryVerbRelativeSubKey);

                if (VerbMatchesExpected(fileVerbKey, effectiveLabel, expectedIcon, expectedCommand) &&
                    VerbMatchesExpected(directoryVerbKey, effectiveLabel, expectedIcon, expectedCommand))
                {
                    return WinRackResult.Ok(new ContextMenuMutationResult(Changed: false, SnapshotId: null));
                }

                ChangeSnapshot? snapshot = null;
                if (_changeJournal is not null)
                {
                    var entries = CaptureAllVerbSnapshotEntries(fileVerbKey, directoryVerbKey);
                    var recordResult = await _changeJournal.RecordSnapshotAsync(
                        ChangeTrigger.LauncherRegistry,
                        "Register AddToWinRack single-select Explorer context menu",
                        entries,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    if (!recordResult.TryGetSuccess(out snapshot))
                    {
                        recordResult.TryGetFailure(out var snapFailure);
                        return WinRackResult.Fail<ContextMenuMutationResult>(
                            snapFailure.Code,
                            snapFailure.Detail,
                            snapFailure.Parameters);
                    }
                }

                WriteVerbEntries(fileVerbKey, effectiveLabel, expectedIcon, expectedCommand);
                WriteVerbEntries(directoryVerbKey, effectiveLabel, expectedIcon, expectedCommand);

                var snapshotId = await LauncherRegistryHelper.TryFinalizeSnapshotAsync(
                    _changeJournal,
                    snapshot,
                    cancellationToken).ConfigureAwait(false);

                await LauncherRegistryHelper.WriteAuditBestEffortAsync(
                    _auditLogWriter,
                    _lockManager,
                    _timeProvider,
                    "launcher.context-menu.register",
                    normalizedExePath,
                    AuditOutcome.Success,
                    WinRackErrorCode.None,
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                return WinRackResult.Ok(new ContextMenuMutationResult(Changed: true, snapshotId));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                await LauncherRegistryHelper.WriteAuditBestEffortAsync(
                    _auditLogWriter,
                    _lockManager,
                    _timeProvider,
                    "launcher.context-menu.register",
                    normalizedExePath,
                    AuditOutcome.Failed,
                    WinRackErrorCode.GeneralError,
                    ex.Message,
                    cancellationToken).ConfigureAwait(false);

                return WinRackResult.Fail<ContextMenuMutationResult>(WinRackErrorCode.GeneralError, ex.Message);
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<ContextMenuMutationResult>> UnregisterAsync(
        CancellationToken cancellationToken = default)
    {
        var lockResult = await _lockManager.AcquireAsync(
            LockDomain.Launcher,
            "launcher.context-menu.unregister",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!lockResult.TryGetSuccess(out var lease))
        {
            lockResult.TryGetFailure(out var lockFailure);
            return WinRackResult.Fail<ContextMenuMutationResult>(
                lockFailure.Code,
                lockFailure.Detail,
                lockFailure.Parameters);
        }

        await using (lease.ConfigureAwait(false))
        {
            try
            {
                var fileVerbKey = GetVerbSubKey(FileVerbRelativeSubKey);
                var directoryVerbKey = GetVerbSubKey(DirectoryVerbRelativeSubKey);

                if (!SubKeyExists(fileVerbKey) && !SubKeyExists(directoryVerbKey))
                {
                    return WinRackResult.Ok(new ContextMenuMutationResult(Changed: false, SnapshotId: null));
                }

                ChangeSnapshot? snapshot = null;
                if (_changeJournal is not null)
                {
                    var entries = CaptureAllVerbSnapshotEntries(fileVerbKey, directoryVerbKey);
                    var recordResult = await _changeJournal.RecordSnapshotAsync(
                        ChangeTrigger.LauncherRegistry,
                        "Unregister AddToWinRack Explorer context menu",
                        entries,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    if (!recordResult.TryGetSuccess(out snapshot))
                    {
                        recordResult.TryGetFailure(out var snapFailure);
                        return WinRackResult.Fail<ContextMenuMutationResult>(
                            snapFailure.Code,
                            snapFailure.Detail,
                            snapFailure.Parameters);
                    }
                }

                Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(fileVerbKey, throwOnMissingSubKey: false);
                Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(directoryVerbKey, throwOnMissingSubKey: false);

                var snapshotId = await LauncherRegistryHelper.TryFinalizeSnapshotAsync(
                    _changeJournal,
                    snapshot,
                    cancellationToken).ConfigureAwait(false);

                await LauncherRegistryHelper.WriteAuditBestEffortAsync(
                    _auditLogWriter,
                    _lockManager,
                    _timeProvider,
                    "launcher.context-menu.unregister",
                    VerbKeyName,
                    AuditOutcome.Success,
                    WinRackErrorCode.None,
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                return WinRackResult.Ok(new ContextMenuMutationResult(Changed: true, snapshotId));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                await LauncherRegistryHelper.WriteAuditBestEffortAsync(
                    _auditLogWriter,
                    _lockManager,
                    _timeProvider,
                    "launcher.context-menu.unregister",
                    VerbKeyName,
                    AuditOutcome.Failed,
                    WinRackErrorCode.GeneralError,
                    ex.Message,
                    cancellationToken).ConfigureAwait(false);

                return WinRackResult.Fail<ContextMenuMutationResult>(WinRackErrorCode.GeneralError, ex.Message);
            }
        }
    }

    private string GetVerbSubKey(string relativeVerbSubKey)
        => $"{_classesSubKey}\\{relativeVerbSubKey}";

    private static bool SubKeyExists(string subKey)
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(subKey, writable: false);
        return key is not null;
    }

    private static bool IsVerbRegistered(string verbSubKey)
    {
        using var verbKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(verbSubKey, writable: false);
        if (verbKey is null)
        {
            return false;
        }

        var multiSelect = verbKey.GetValue(MultiSelectModelValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        var icon = verbKey.GetValue("Icon", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;

        using var commandKey = verbKey.OpenSubKey("command", writable: false);
        var command = commandKey?.GetValue(string.Empty, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;

        return string.Equals(multiSelect, MultiSelectModelSingle, StringComparison.Ordinal) &&
               !string.IsNullOrWhiteSpace(icon) &&
               !string.IsNullOrWhiteSpace(command) &&
               command.Contains(AddLaunchToken, StringComparison.OrdinalIgnoreCase);
    }

    private static bool VerbMatchesExpected(
        string verbSubKey,
        string expectedLabel,
        string expectedIcon,
        string expectedCommand)
    {
        using var verbKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(verbSubKey, writable: false);
        if (verbKey is null)
        {
            return false;
        }

        var actualLabel = verbKey.GetValue(string.Empty, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        var actualMultiSelect = verbKey.GetValue(MultiSelectModelValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        var actualIcon = verbKey.GetValue("Icon", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;

        using var commandKey = verbKey.OpenSubKey("command", writable: false);
        if (commandKey is null)
        {
            return false;
        }

        var actualCommand = commandKey.GetValue(string.Empty, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        var misplacedMultiSelect = commandKey.GetValue(MultiSelectModelValueName);

        return misplacedMultiSelect is null &&
               string.Equals(actualLabel, expectedLabel, StringComparison.Ordinal) &&
               string.Equals(actualMultiSelect, MultiSelectModelSingle, StringComparison.Ordinal) &&
               string.Equals(actualIcon, expectedIcon, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(actualCommand, expectedCommand, StringComparison.OrdinalIgnoreCase);
    }

    private static List<ChangeSnapshotEntry> CaptureAllVerbSnapshotEntries(
        string fileVerbSubKey,
        string directoryVerbSubKey)
    {
        List<ChangeSnapshotEntry> entries = [];
        AppendVerbSnapshotEntries(entries, fileVerbSubKey);
        AppendVerbSnapshotEntries(entries, directoryVerbSubKey);
        return entries;
    }

    private static void AppendVerbSnapshotEntries(List<ChangeSnapshotEntry> entries, string verbSubKey)
    {
        var commandSubKey = $"{verbSubKey}\\command";
        entries.Add(LauncherRegistryHelper.CaptureHkcuSnapshotEntry(verbSubKey, string.Empty));
        entries.Add(LauncherRegistryHelper.CaptureHkcuSnapshotEntry(verbSubKey, MultiSelectModelValueName));
        entries.Add(LauncherRegistryHelper.CaptureHkcuSnapshotEntry(verbSubKey, "Icon"));
        entries.Add(LauncherRegistryHelper.CaptureHkcuSnapshotEntry(commandSubKey, string.Empty));
    }

    private static void WriteVerbEntries(
        string verbSubKey,
        string menuLabel,
        string iconValue,
        string commandValue)
    {
        using var verbKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(verbSubKey, writable: true);
        verbKey.SetValue(string.Empty, menuLabel, RegistryValueKind.String);
        verbKey.SetValue(MultiSelectModelValueName, MultiSelectModelSingle, RegistryValueKind.String);
        verbKey.SetValue("Icon", iconValue, RegistryValueKind.String);

        using var commandKey = verbKey.CreateSubKey("command", writable: true);
        commandKey.DeleteValue(MultiSelectModelValueName, throwOnMissingValue: false);
        commandKey.SetValue(string.Empty, commandValue, RegistryValueKind.String);
    }
}
