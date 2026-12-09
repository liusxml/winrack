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

    public static async ValueTask<string?> TryFinalizeSnapshotAsync(
        IChangeJournal? changeJournal,
        ChangeSnapshot? snapshot,
        CancellationToken cancellationToken)
    {
        if (changeJournal is null || snapshot is null)
        {
            return null;
        }

        await changeJournal.FinalizePostChangeStateAsync(snapshot.SnapshotId, cancellationToken)
            .ConfigureAwait(false);
        return snapshot.SnapshotId;
    }

    public static async ValueTask WriteAuditBestEffortAsync(
        IAuditLogWriter? auditLogWriter,
        ICrossProcessLockManager lockManager,
        TimeProvider timeProvider,
        string operation,
        string target,
        AuditOutcome outcome,
        WinRackErrorCode errorCode,
        string? detail = null,
        CancellationToken cancellationToken = default)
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
            await auditLogWriter.WriteAsync(entry, cancellationToken).ConfigureAwait(false);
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
