using System.Globalization;
using System.Security;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Elevation;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Scoop.Execution;
using ChonkyBird.WinRack.Core.Scoop.Models;
using Microsoft.Win32;

namespace ChonkyBird.WinRack.Core.Scoop.Checkup.Rules;

internal static class CheckupRuleHelpers
{
    public static bool HasActiveApp(IReadOnlyList<ScoopInstalledApp> installedApps, string appName)
        => installedApps.Any(app =>
            !app.IsBroken &&
            string.Equals(app.Name, appName, StringComparison.OrdinalIgnoreCase));

    public static bool HasBucket(IReadOnlyList<ScoopBucketInfo> buckets, string bucketName)
        => buckets.Any(bucket => string.Equals(bucket.Name, bucketName, StringComparison.OrdinalIgnoreCase));

    public static int? ReadHklmDword(string subKey, string valueName)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(subKey, writable: false);
            var value = key?.GetValue(valueName);
            return value is int intVal ? intVal : null;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    public static async ValueTask<WinRackResult> ApplyElevatedHklmSwitchAsync(
        IElevationHelper elevationHelper,
        IChangeJournal? changeJournal,
        string subKey,
        string valueName,
        ElevatedActionKind actionKind,
        int? previousValue,
        string snapshotSummary,
        CancellationToken cancellationToken)
    {
        if (changeJournal is not null)
        {
            var previousText = previousValue?.ToString(CultureInfo.InvariantCulture);
            var previousHash = previousValue is int prev
                ? FileChangeJournal.ComputeRegistryValueHash(RegistryValueKind.DWord, prev.ToString(CultureInfo.InvariantCulture))
                : null;
            var postChangeHash = FileChangeJournal.ComputeRegistryValueHash(RegistryValueKind.DWord, "1");

            var entry = new ChangeSnapshotEntry(
                SnapshotTargetKind.RegistryValue,
                TargetPath: null,
                RegistryKey: $@"HKLM\{subKey}",
                ValueName: valueName,
                ValueKind: nameof(RegistryValueKind.DWord),
                ExistedBefore: previousValue is not null,
                PreviousContent: previousText,
                PreviousHash: previousHash,
                PostChangeHash: postChangeHash);

            var snapResult = await changeJournal.RecordSnapshotAsync(
                ChangeTrigger.CheckupBaseline,
                snapshotSummary,
                [entry],
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (snapResult.TryGetFailure(out var snapFailure))
            {
                return WinRackResult.Fail(snapFailure.Code, snapFailure.Detail, snapFailure.Parameters);
            }
        }

        var execResult = await elevationHelper.ExecuteAsync(
            new ElevatedActionRequest(actionKind, Enabled: true, DeleteValue: false),
            cancellationToken).ConfigureAwait(false);

        if (!execResult.TryGetSuccess(out var response))
        {
            execResult.TryGetFailure(out var execFailure);
            return WinRackResult.Fail(execFailure.Code, execFailure.Detail, execFailure.Parameters);
        }

        if (!response.Success)
        {
            var detail = response.Detail is null
                ? "Elevated operation failed."
                : SensitiveDataRedactor.Redact(response.Detail);
            return WinRackResult.Fail(
                response.ErrorCode == WinRackErrorCode.None ? WinRackErrorCode.GeneralError : response.ErrorCode,
                detail);
        }

        return WinRackResult.Ok();
    }

    public static async ValueTask<WinRackResult> EnsureScoopPackageInstalledAsync(
        IScoopCommandExecutor commandExecutor,
        CheckupContext context,
        string packageSpec,
        string appName,
        CancellationToken cancellationToken)
    {
        if (HasActiveApp(context.InstalledApps, appName))
        {
            return WinRackResult.Ok();
        }

        var argsResult = ScoopCommandBuilder.BuildInstallArgs(packageSpec);
        if (!argsResult.TryGetSuccess(out var args))
        {
            argsResult.TryGetFailure(out var argsFailure);
            return WinRackResult.Fail(argsFailure.Code, argsFailure.Detail, argsFailure.Parameters);
        }

        var runResult = await commandExecutor.ExecuteAsync(
            args,
            new ScoopCommandExecutionOptions
            {
                IsWriteOperation = true,
                Settings = context.Settings,
            },
            cancellationToken).ConfigureAwait(false);

        if (!runResult.TryGetSuccess(out var completed))
        {
            runResult.TryGetFailure(out var runFailure);
            return WinRackResult.Fail(runFailure.Code, runFailure.Detail, runFailure.Parameters);
        }

        if (completed.ExitCode != 0)
        {
            var detail = string.IsNullOrWhiteSpace(completed.StandardError)
                ? completed.StandardOutput
                : completed.StandardError;
            return WinRackResult.Fail(
                WinRackErrorCode.GeneralError,
                $"Installing '{packageSpec}' exited with code {completed.ExitCode}: {SensitiveDataRedactor.Redact(detail)}");
        }

        return WinRackResult.Ok();
    }
}
