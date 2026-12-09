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

/// <summary>
/// Outcome of reading a target <c>HKLM</c> <c>REG_DWORD</c> registry value.
/// </summary>
public enum RegistryDwordReadStatus
{
    /// <summary>
    /// Target subkey or value is genuinely absent.
    /// </summary>
    Missing = 0,

    /// <summary>
    /// Target <c>REG_DWORD</c> value was read cleanly.
    /// </summary>
    Present = 1,

    /// <summary>
    /// Target value is unreadable due to permissions/I/O or uses a non-<c>REG_DWORD</c> kind.
    /// </summary>
    UnsupportedOrUnreadable = 2,
}

/// <summary>
/// Captures both the existence/readability status and optional integer value from an <c>HKLM</c> probe.
/// </summary>
/// <param name="Status">Read outcome.</param>
/// <param name="Value">Parsed <c>REG_DWORD</c> integer when <see cref="RegistryDwordReadStatus.Present"/>.</param>
public readonly record struct HklmDwordReadResult(
    RegistryDwordReadStatus Status,
    int? Value);

internal static class CheckupRuleHelpers
{
    public static bool HasActiveApp(IReadOnlyList<ScoopInstalledApp> installedApps, string appName)
        => installedApps.Any(app =>
            !app.IsBroken &&
            string.Equals(app.Name, appName, StringComparison.OrdinalIgnoreCase));

    public static ScoopBucketInfo? FindBucket(IReadOnlyList<ScoopBucketInfo> buckets, string bucketName)
        => buckets.FirstOrDefault(bucket => string.Equals(bucket.Name, bucketName, StringComparison.OrdinalIgnoreCase));

    public static bool IsOfficialExtrasOrigin(string? originUrl)
    {
        if (string.IsNullOrWhiteSpace(originUrl))
        {
            return false;
        }

        var normalized = originUrl.Trim().TrimEnd('/');
        if (normalized.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized[..^4];
        }

        if (normalized.StartsWith("git@github.com:", StringComparison.OrdinalIgnoreCase))
        {
            var repoPath = normalized["git@github.com:".Length..].Trim('/');
            return string.Equals(repoPath, "ScoopInstaller/Extras", StringComparison.OrdinalIgnoreCase);
        }

        return Uri.TryCreate(normalized, UriKind.Absolute, out var uri) &&
               string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) &&
               string.Equals(uri.AbsolutePath.TrimEnd('/'), "/ScoopInstaller/Extras", StringComparison.OrdinalIgnoreCase);
    }

    public static HklmDwordReadResult ReadHklmDword(string subKey, string valueName)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(subKey, writable: false);
            if (key is null)
            {
                return new HklmDwordReadResult(RegistryDwordReadStatus.Missing, null);
            }

            var value = key.GetValue(valueName, defaultValue: null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (value is null)
            {
                return new HklmDwordReadResult(RegistryDwordReadStatus.Missing, null);
            }

            if (key.GetValueKind(valueName) != RegistryValueKind.DWord || value is not int intVal)
            {
                return new HklmDwordReadResult(RegistryDwordReadStatus.UnsupportedOrUnreadable, null);
            }

            return new HklmDwordReadResult(RegistryDwordReadStatus.Present, intVal);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            return new HklmDwordReadResult(RegistryDwordReadStatus.UnsupportedOrUnreadable, null);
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
                AdditionalEnvironmentVariables = context.AdditionalEnvironmentVariables,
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
