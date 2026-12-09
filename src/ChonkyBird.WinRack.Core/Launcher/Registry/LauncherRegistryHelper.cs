using System.Globalization;
using System.Text;
using System.Text.Json;
using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using Microsoft.Win32;

namespace ChonkyBird.WinRack.Core.Launcher.Registry;

internal static class LauncherRegistryHelper
{
    public static TimeSpan GetRegistryLockTimeout(ICrossProcessLockManager lockManager)
        => lockManager.ProcessRole == ProcessRole.Cli
            ? TimeSpan.FromSeconds(2)
            : TimeSpan.FromSeconds(10);

    public static ChangeSnapshotEntry CaptureHkcuSnapshotEntry(string subKey, string valueName)
    {
        var fullRegistryKey = $"HKCU\\{subKey}";
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(subKey, writable: false);
        var rawValue = key?.GetValue(valueName, defaultValue: null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (key is null || rawValue is null)
        {
            return new ChangeSnapshotEntry(
                SnapshotTargetKind.RegistryValue,
                TargetPath: null,
                fullRegistryKey,
                valueName,
                ValueKind: null,
                ExistedBefore: false,
                PreviousContent: null,
                PreviousHash: null);
        }

        var kind = key.GetValueKind(valueName);
        var serialized = SerializeRegistryValue(kind, rawValue);
        var hash = FileChangeJournal.ComputeRegistryValueHash(kind, serialized);

        return new ChangeSnapshotEntry(
            SnapshotTargetKind.RegistryValue,
            TargetPath: null,
            fullRegistryKey,
            valueName,
            kind.ToString(),
            ExistedBefore: true,
            PreviousContent: serialized,
            PreviousHash: hash);
    }

    public static async ValueTask<WinRackResult<string?>> FinalizeSnapshotPostWriteAsync(
        IChangeJournal? changeJournal,
        ChangeSnapshot? snapshot)
    {
        if (changeJournal is null || snapshot is null)
        {
            return WinRackResult.Ok<string?>(null);
        }

        WinRackFailure lastFailure = new(WinRackErrorCode.GeneralError, "Snapshot finalization failed.");
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var result = await changeJournal.FinalizePostChangeStateAsync(snapshot.SnapshotId, CancellationToken.None)
                .ConfigureAwait(false);
            if (result.IsSuccess)
            {
                return WinRackResult.Ok<string?>(snapshot.SnapshotId);
            }

            result.TryGetFailure(out lastFailure);
            if (lastFailure.Code != WinRackErrorCode.LockBusy || attempt == 2)
            {
                break;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25), CancellationToken.None).ConfigureAwait(false);
        }

        return WinRackResult.Fail<string?>(
            lastFailure.Code,
            $"Registry update succeeded, but finalizing rollback snapshot '{snapshot.SnapshotId}' failed: {lastFailure.Detail}",
            lastFailure.Parameters);
    }

    public static async ValueTask WriteAuditBestEffortAsync(
        IAuditLogWriter? auditLogWriter,
        ICrossProcessLockManager lockManager,
        TimeProvider timeProvider,
        string operation,
        string target,
        AuditOutcome outcome,
        WinRackErrorCode errorCode,
        string? detail = null)
    {
        if (auditLogWriter is null)
        {
            return;
        }

        try
        {
            var entry = new AuditLogEntry(
                timeProvider.GetUtcNow(),
                lockManager.ProcessRole,
                operation,
                SensitiveDataRedactor.Redact(target),
                outcome,
                errorCode,
                detail is null ? null : SensitiveDataRedactor.Redact(detail));
            await auditLogWriter.WriteAsync(entry, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Best-effort audit logging must not abort launcher operations.
        }
    }

    private static string SerializeRegistryValue(RegistryValueKind kind, object value) => kind switch
    {
        RegistryValueKind.String or RegistryValueKind.ExpandString => value.ToString() ?? string.Empty,
        RegistryValueKind.DWord => Convert.ToInt32(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
        RegistryValueKind.QWord => Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
        RegistryValueKind.Binary => Convert.ToBase64String((byte[])value),
        RegistryValueKind.MultiString => SerializeMultiString((string[])value),
        _ => value.ToString() ?? string.Empty,
    };

    private static string SerializeMultiString(string[] values)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (var item in values)
            {
                writer.WriteStringValue(item);
            }

            writer.WriteEndArray();
            writer.Flush();
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }
}
