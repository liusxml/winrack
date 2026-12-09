using System.Buffers;
using System.Security;
using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Localization;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Launcher.Interop;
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

    private const string VerbKeyName = "AddToWinRack";
    private const string AddLaunchToken = "--add-launch";
    private const string TargetPlaceholderToken = "%1";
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

        var effectiveLabel = string.IsNullOrWhiteSpace(menuLabel)
            ? CoreErrorMessageProvider.GetString("LauncherContextMenuDefaultLabel")
            : menuLabel.Trim();
        var expectedIcon = $"{normalizedExePath},0";
        var expectedCommand = $"\"{normalizedExePath}\" {AddLaunchToken} \"{TargetPlaceholderToken}\"";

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
            var hkcuResult = await HkcuRegistryLock.TryAcquireAsync(
                HkcuRegistryLock.ResolveScopeToken(_classesSubKey),
                LauncherRegistryHelper.GetRegistryLockTimeout(_lockManager),
                cancellationToken).ConfigureAwait(false);
            if (!hkcuResult.TryGetSuccess(out var hkcuLease))
            {
                hkcuResult.TryGetFailure(out var hkcuFailure);
                return WinRackResult.Fail<ContextMenuMutationResult>(
                    hkcuFailure.Code,
                    hkcuFailure.Detail,
                    hkcuFailure.Parameters);
            }

            await using (hkcuLease.ConfigureAwait(false))
            {
                var undoLog = new List<RegistryUndoRecord>();
                var writesCommitted = false;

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
                        var entries = CaptureVerbSnapshotEntries(fileVerbKey, directoryVerbKey, includeAllExistingValues: false);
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

                    cancellationToken.ThrowIfCancellationRequested();

                    WriteVerbEntries(fileVerbKey, effectiveLabel, expectedIcon, expectedCommand, undoLog);
                    WriteVerbEntries(directoryVerbKey, effectiveLabel, expectedIcon, expectedCommand, undoLog);
                    writesCommitted = true;

                    return await FinalizeAndAuditMutationAsync(
                        snapshot,
                        "launcher.context-menu.register",
                        normalizedExePath).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
                {
                    if (!writesCommitted && undoLog.Count > 0)
                    {
                        ReplayUndoLogBestEffort(undoLog);
                    }

                    await LauncherRegistryHelper.WriteAuditBestEffortAsync(
                        _auditLogWriter,
                        _lockManager,
                        _timeProvider,
                        "launcher.context-menu.register",
                        normalizedExePath,
                        AuditOutcome.Failed,
                        WinRackErrorCode.GeneralError,
                        ex.Message).ConfigureAwait(false);

                    return WinRackResult.Fail<ContextMenuMutationResult>(WinRackErrorCode.GeneralError, ex.Message);
                }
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
            var hkcuResult = await HkcuRegistryLock.TryAcquireAsync(
                HkcuRegistryLock.ResolveScopeToken(_classesSubKey),
                LauncherRegistryHelper.GetRegistryLockTimeout(_lockManager),
                cancellationToken).ConfigureAwait(false);
            if (!hkcuResult.TryGetSuccess(out var hkcuLease))
            {
                hkcuResult.TryGetFailure(out var hkcuFailure);
                return WinRackResult.Fail<ContextMenuMutationResult>(
                    hkcuFailure.Code,
                    hkcuFailure.Detail,
                    hkcuFailure.Parameters);
            }

            await using (hkcuLease.ConfigureAwait(false))
            {
                var undoLog = new List<RegistryUndoRecord>();
                var writesCommitted = false;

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
                        var allPreChangeEntries = CaptureVerbSnapshotEntries(fileVerbKey, directoryVerbKey, includeAllExistingValues: true);
                        if (allPreChangeEntries.Count > 0)
                        {
                            var recordResult = await _changeJournal.RecordSnapshotAsync(
                                ChangeTrigger.LauncherRegistry,
                                "Unregister AddToWinRack Explorer context menu",
                                allPreChangeEntries,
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
                    }

                    cancellationToken.ThrowIfCancellationRequested();

                    DeleteOwnedVerbKeys(fileVerbKey, undoLog);
                    DeleteOwnedVerbKeys(directoryVerbKey, undoLog);
                    writesCommitted = true;

                    return await FinalizeAndAuditMutationAsync(
                        snapshot,
                        "launcher.context-menu.unregister",
                        VerbKeyName).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
                {
                    if (!writesCommitted && undoLog.Count > 0)
                    {
                        ReplayUndoLogBestEffort(undoLog);
                    }

                    await LauncherRegistryHelper.WriteAuditBestEffortAsync(
                        _auditLogWriter,
                        _lockManager,
                        _timeProvider,
                        "launcher.context-menu.unregister",
                        VerbKeyName,
                        AuditOutcome.Failed,
                        WinRackErrorCode.GeneralError,
                        ex.Message).ConfigureAwait(false);

                    return WinRackResult.Fail<ContextMenuMutationResult>(WinRackErrorCode.GeneralError, ex.Message);
                }
            }
        }
    }

    private async ValueTask<WinRackResult<ContextMenuMutationResult>> FinalizeAndAuditMutationAsync(
        ChangeSnapshot? snapshot,
        string auditAction,
        string auditTarget)
    {
        var finalizeResult = await LauncherRegistryHelper.FinalizeSnapshotPostWriteAsync(
            _changeJournal,
            snapshot).ConfigureAwait(false);
        if (!finalizeResult.TryGetSuccess(out var snapshotId))
        {
            finalizeResult.TryGetFailure(out var finFailure);
            await LauncherRegistryHelper.WriteAuditBestEffortAsync(
                _auditLogWriter,
                _lockManager,
                _timeProvider,
                auditAction,
                auditTarget,
                AuditOutcome.Failed,
                finFailure.Code,
                finFailure.Detail).ConfigureAwait(false);

            return WinRackResult.Fail<ContextMenuMutationResult>(
                finFailure.Code,
                finFailure.Detail,
                finFailure.Parameters);
        }

        await LauncherRegistryHelper.WriteAuditBestEffortAsync(
            _auditLogWriter,
            _lockManager,
            _timeProvider,
            auditAction,
            auditTarget,
            AuditOutcome.Success,
            WinRackErrorCode.None).ConfigureAwait(false);

        return WinRackResult.Ok(new ContextMenuMutationResult(Changed: true, snapshotId));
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
               NativeShortcutFileService.TryExtractAddLaunchTarget(command, out var extractedTarget) &&
               string.Equals(extractedTarget, TargetPlaceholderToken, StringComparison.Ordinal);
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

    private static List<ChangeSnapshotEntry> CaptureVerbSnapshotEntries(
        string fileVerbSubKey,
        string directoryVerbSubKey,
        bool includeAllExistingValues)
    {
        List<ChangeSnapshotEntry> entries = [];
        AppendVerbSnapshotEntries(entries, fileVerbSubKey, includeAllExistingValues);
        AppendVerbSnapshotEntries(entries, directoryVerbSubKey, includeAllExistingValues);
        return entries;
    }

    private static void AppendVerbSnapshotEntries(
        List<ChangeSnapshotEntry> entries,
        string verbSubKey,
        bool includeAllExistingValues)
    {
        var commandSubKey = $"{verbSubKey}\\command";
        if (includeAllExistingValues)
        {
            AppendExistingKeyValues(entries, verbSubKey);
            AppendExistingKeyValues(entries, commandSubKey);
            return;
        }

        entries.Add(LauncherRegistryHelper.CaptureHkcuSnapshotEntry(verbSubKey, string.Empty));
        entries.Add(LauncherRegistryHelper.CaptureHkcuSnapshotEntry(verbSubKey, MultiSelectModelValueName));
        entries.Add(LauncherRegistryHelper.CaptureHkcuSnapshotEntry(verbSubKey, "Icon"));
        entries.Add(LauncherRegistryHelper.CaptureHkcuSnapshotEntry(commandSubKey, string.Empty));
        entries.Add(LauncherRegistryHelper.CaptureHkcuSnapshotEntry(commandSubKey, MultiSelectModelValueName));
    }

    private static void AppendExistingKeyValues(List<ChangeSnapshotEntry> entries, string subKey)
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(subKey, writable: false);
        if (key is null)
        {
            return;
        }

        var valueNames = key.GetValueNames();
        Array.Sort(valueNames, StringComparer.OrdinalIgnoreCase);
        foreach (var valueName in valueNames)
        {
            entries.Add(LauncherRegistryHelper.CaptureHkcuSnapshotEntry(subKey, valueName));
        }
    }

    private static void DeleteOwnedVerbKeys(string verbSubKey, List<RegistryUndoRecord> undoLog)
    {
        var commandSubKey = $"{verbSubKey}\\command";
        DeleteAllValuesAndPruneIfEmpty(commandSubKey, undoLog);
        DeleteAllValuesAndPruneIfEmpty(verbSubKey, undoLog);
    }

    private static void DeleteAllValuesAndPruneIfEmpty(string subKey, List<RegistryUndoRecord> undoLog)
    {
        var canDeleteSubKey = false;
        using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(subKey, writable: true))
        {
            if (key is null)
            {
                return;
            }

            foreach (var valueName in key.GetValueNames())
            {
                DeleteValueWithUndo(key, subKey, valueName, undoLog);
            }

            canDeleteSubKey = key.ValueCount == 0 && key.SubKeyCount == 0;
        }

        if (canDeleteSubKey)
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKey(subKey, throwOnMissingSubKey: false);
        }
    }

    private static void WriteVerbEntries(
        string verbSubKey,
        string menuLabel,
        string iconValue,
        string commandValue,
        List<RegistryUndoRecord> undoLog)
    {
        var verbExisted = SubKeyExists(verbSubKey);
        using var verbKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(verbSubKey, writable: true);
        SetValueWithUndo(verbKey, verbSubKey, verbExisted, string.Empty, menuLabel, RegistryValueKind.String, undoLog);
        SetValueWithUndo(verbKey, verbSubKey, verbExisted, MultiSelectModelValueName, MultiSelectModelSingle, RegistryValueKind.String, undoLog);
        SetValueWithUndo(verbKey, verbSubKey, verbExisted, "Icon", iconValue, RegistryValueKind.String, undoLog);

        var commandSubKey = $"{verbSubKey}\\command";
        var commandExisted = SubKeyExists(commandSubKey);
        using var commandKey = verbKey.CreateSubKey("command", writable: true);
        DeleteValueWithUndo(commandKey, commandSubKey, MultiSelectModelValueName, undoLog, commandExisted);
        SetValueWithUndo(commandKey, commandSubKey, commandExisted, string.Empty, commandValue, RegistryValueKind.String, undoLog);
    }

    internal static void SetValueWithUndo(
        RegistryKey key,
        string subKey,
        bool subKeyExistedBefore,
        string valueName,
        object value,
        RegistryValueKind kind,
        List<RegistryUndoRecord> undoLog)
    {
        var existingRaw = key.GetValue(valueName, defaultValue: null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        var existedBefore = existingRaw is not null;
        var priorKind = existedBefore ? key.GetValueKind(valueName) : RegistryValueKind.None;
        undoLog.Add(new RegistryUndoRecord(subKey, valueName, subKeyExistedBefore, existedBefore, priorKind, existingRaw));
        key.SetValue(valueName, value, kind);
    }

    internal static void DeleteValueWithUndo(
        RegistryKey key,
        string subKey,
        string valueName,
        List<RegistryUndoRecord> undoLog,
        bool subKeyExistedBefore = true)
    {
        var existingRaw = key.GetValue(valueName, defaultValue: null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (existingRaw is not null)
        {
            var priorKind = key.GetValueKind(valueName);
            undoLog.Add(new RegistryUndoRecord(subKey, valueName, subKeyExistedBefore, ValueExistedBefore: true, priorKind, existingRaw));
        }

        key.DeleteValue(valueName, throwOnMissingValue: false);
    }

    internal static void ReplayUndoLogBestEffort(IReadOnlyList<RegistryUndoRecord> undoLog)
    {
        try
        {
            for (var i = undoLog.Count - 1; i >= 0; i--)
            {
                var record = undoLog[i];
                var pruneEmptySubKey = false;
                if (record.ValueExistedBefore)
                {
                    using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(record.SubKey, writable: true);
                    key.SetValue(record.ValueName, record.Value!, record.Kind);
                }
                else
                {
                    using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(record.SubKey, writable: true);
                    if (key is not null)
                    {
                        key.DeleteValue(record.ValueName, throwOnMissingValue: false);
                        pruneEmptySubKey = !record.SubKeyExistedBefore && key.ValueCount == 0 && key.SubKeyCount == 0;
                    }
                }

                if (pruneEmptySubKey)
                {
                    Microsoft.Win32.Registry.CurrentUser.DeleteSubKey(record.SubKey, throwOnMissingSubKey: false);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            // Best-effort partial write compensation before returning error result.
        }
    }

    internal sealed record RegistryUndoRecord(
        string SubKey,
        string ValueName,
        bool SubKeyExistedBefore,
        bool ValueExistedBefore,
        RegistryValueKind Kind,
        object? Value);
}
