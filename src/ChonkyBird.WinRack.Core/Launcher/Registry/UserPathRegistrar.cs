using System.Security;
using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Interop;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using Microsoft.Win32;

namespace ChonkyBird.WinRack.Core.Launcher.Registry;

/// <summary>
/// Manages registration and cleanup of WinRack's <c>&lt;WinRackHome&gt;\run\</c> directory in
/// <c>HKCU\Environment\Path</c>, strictly leaving <c>HKCU\Environment\PATHEXT</c> untouched.
/// </summary>
public sealed class UserPathRegistrar : IUserPathRegistrar
{
    /// <summary>
    /// Default HKCU registry subkey storing per-user environment variables.
    /// </summary>
    public const string DefaultEnvironmentSubKey = "Environment";

    private const string PathValueName = "Path";

    private readonly IWinRackPathProvider _pathProvider;
    private readonly ICrossProcessLockManager _lockManager;
    private readonly IChangeJournal? _changeJournal;
    private readonly IAuditLogWriter? _auditLogWriter;
    private readonly TimeProvider _timeProvider;
    private readonly string _environmentSubKey;
    private readonly bool _broadcastEnvironmentChange;

    /// <summary>
    /// Initializes a new instance of <see cref="UserPathRegistrar"/>.
    /// </summary>
    /// <param name="pathProvider">WinRack path provider resolving <c>run/</c>.</param>
    /// <param name="lockManager">Cross-process lock manager guarding <see cref="LockDomain.Launcher"/>.</param>
    /// <param name="changeJournal">Optional change journal recording <see cref="ChangeTrigger.LauncherRegistry"/> snapshots.</param>
    /// <param name="auditLogWriter">Optional audit writer for launcher PATH mutations.</param>
    /// <param name="timeProvider">Optional injectable time provider; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="environmentSubKey">HKCU registry subkey containing the user <c>Path</c> value (overridable for isolated tests).</param>
    /// <param name="broadcastEnvironmentChange">Whether to broadcast <c>WM_SETTINGCHANGE</c> when targeting <see cref="DefaultEnvironmentSubKey"/>.</param>
    public UserPathRegistrar(
        IWinRackPathProvider pathProvider,
        ICrossProcessLockManager lockManager,
        IChangeJournal? changeJournal = null,
        IAuditLogWriter? auditLogWriter = null,
        TimeProvider? timeProvider = null,
        string environmentSubKey = DefaultEnvironmentSubKey,
        bool broadcastEnvironmentChange = true)
    {
        ArgumentNullException.ThrowIfNull(pathProvider);
        ArgumentNullException.ThrowIfNull(lockManager);
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentSubKey);

        _pathProvider = pathProvider;
        _lockManager = lockManager;
        _changeJournal = changeJournal;
        _auditLogWriter = auditLogWriter;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _environmentSubKey = environmentSubKey.Replace('/', '\\').Trim('\\');
        _broadcastEnvironmentChange = broadcastEnvironmentChange;
    }

    /// <inheritdoc />
    public ValueTask<WinRackResult<bool>> IsRunDirectoryRegisteredAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!LocalPathGuard.TryNormalizeLocalPath(_pathProvider.RunDirectory, out var normalizedRunDir))
        {
            return ValueTask.FromResult(WinRackResult.Fail<bool>(
                WinRackErrorCode.ValidationFailed,
                "WinRack run directory must be a valid local path."));
        }

        try
        {
            var (_, rawPath, _) = ReadRawUserPath();
            var entries = ParsePathEntries(rawPath);
            return ValueTask.FromResult(WinRackResult.Ok(ContainsDirectoryEntry(entries, normalizedRunDir)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return ValueTask.FromResult(WinRackResult.Fail<bool>(WinRackErrorCode.GeneralError, ex.Message));
        }
    }

    /// <inheritdoc />
    public ValueTask<WinRackResult<UserPathMutationResult>> EnsureRunDirectoryRegisteredAsync(
        CancellationToken cancellationToken = default)
        => MutateUserPathAsync(addRunDirectory: true, cancellationToken);

    /// <inheritdoc />
    public ValueTask<WinRackResult<UserPathMutationResult>> RemoveRunDirectoryAsync(
        CancellationToken cancellationToken = default)
        => MutateUserPathAsync(addRunDirectory: false, cancellationToken);

    private async ValueTask<WinRackResult<UserPathMutationResult>> MutateUserPathAsync(
        bool addRunDirectory,
        CancellationToken cancellationToken)
    {
        if (!LocalPathGuard.TryNormalizeLocalPath(_pathProvider.RunDirectory, out var normalizedRunDir))
        {
            return WinRackResult.Fail<UserPathMutationResult>(
                WinRackErrorCode.ValidationFailed,
                "WinRack run directory must be a valid local path.");
        }

        var normalizedRunComparison = NormalizeSegmentForComparison(normalizedRunDir);
        var lockOperation = addRunDirectory ? "launcher.path.register" : "launcher.path.remove";
        var lockResult = await _lockManager.AcquireAsync(
            LockDomain.Launcher,
            lockOperation,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (!lockResult.TryGetSuccess(out var lease))
        {
            lockResult.TryGetFailure(out var lockFailure);
            return WinRackResult.Fail<UserPathMutationResult>(
                lockFailure.Code,
                lockFailure.Detail,
                lockFailure.Parameters);
        }

        await using (lease.ConfigureAwait(false))
        {
            try
            {
                if (addRunDirectory)
                {
                    Directory.CreateDirectory(normalizedRunDir);
                }

                var (existed, rawPath, existingKind) = ReadRawUserPath();
                var segments = ParsePathEntries(rawPath);
                var containsEntry = ContainsDirectoryEntry(segments, normalizedRunComparison);

                if (addRunDirectory && containsEntry)
                {
                    return WinRackResult.Ok(new UserPathMutationResult(
                        Changed: false,
                        normalizedRunDir,
                        SnapshotId: null,
                        BroadcastSucceeded: false));
                }

                if (!addRunDirectory && !containsEntry)
                {
                    return WinRackResult.Ok(new UserPathMutationResult(
                        Changed: false,
                        normalizedRunDir,
                        SnapshotId: null,
                        BroadcastSucceeded: false));
                }

                List<string> updatedSegments;
                if (addRunDirectory)
                {
                    updatedSegments = [.. segments, normalizedRunComparison];
                }
                else
                {
                    updatedSegments = segments
                        .Where(segment => !string.Equals(
                            NormalizeSegmentForComparison(segment),
                            normalizedRunComparison,
                            StringComparison.OrdinalIgnoreCase))
                        .ToList();
                }

                ChangeSnapshot? snapshot = null;
                if (_changeJournal is not null)
                {
                    var entry = LauncherRegistryHelper.CaptureHkcuSnapshotEntry(_environmentSubKey, PathValueName);
                    var summary = addRunDirectory
                        ? $"Register '{normalizedRunComparison}' in HKCU PATH"
                        : $"Remove '{normalizedRunComparison}' from HKCU PATH";
                    var recordResult = await _changeJournal.RecordSnapshotAsync(
                        ChangeTrigger.LauncherRegistry,
                        summary,
                        [entry],
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    if (!recordResult.TryGetSuccess(out snapshot))
                    {
                        recordResult.TryGetFailure(out var snapFailure);
                        return WinRackResult.Fail<UserPathMutationResult>(
                            snapFailure.Code,
                            snapFailure.Detail,
                            snapFailure.Parameters);
                    }
                }

                ApplyUpdatedPathToRegistry(existed, existingKind, updatedSegments);

                var snapshotId = await LauncherRegistryHelper.TryFinalizeSnapshotAsync(
                    _changeJournal,
                    snapshot,
                    cancellationToken).ConfigureAwait(false);

                var broadcastSucceeded = false;
                if (_broadcastEnvironmentChange &&
                    string.Equals(_environmentSubKey, DefaultEnvironmentSubKey, StringComparison.OrdinalIgnoreCase))
                {
                    broadcastSucceeded = Win32EnvironmentInterop.BroadcastEnvironmentChange();
                }

                await LauncherRegistryHelper.WriteAuditBestEffortAsync(
                    _auditLogWriter,
                    _lockManager,
                    _timeProvider,
                    lockOperation,
                    normalizedRunComparison,
                    AuditOutcome.Success,
                    WinRackErrorCode.None,
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                return WinRackResult.Ok(new UserPathMutationResult(
                    Changed: true,
                    normalizedRunDir,
                    snapshotId,
                    broadcastSucceeded));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                await LauncherRegistryHelper.WriteAuditBestEffortAsync(
                    _auditLogWriter,
                    _lockManager,
                    _timeProvider,
                    lockOperation,
                    normalizedRunComparison,
                    AuditOutcome.Failed,
                    WinRackErrorCode.GeneralError,
                    ex.Message,
                    cancellationToken).ConfigureAwait(false);

                return WinRackResult.Fail<UserPathMutationResult>(WinRackErrorCode.GeneralError, ex.Message);
            }
        }
    }

    private (bool Existed, string? RawValue, RegistryValueKind Kind) ReadRawUserPath()
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(_environmentSubKey, writable: false);
        if (key is null)
        {
            return (false, null, RegistryValueKind.ExpandString);
        }

        var raw = key.GetValue(PathValueName, defaultValue: null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (raw is null)
        {
            return (false, null, RegistryValueKind.ExpandString);
        }

        var kind = key.GetValueKind(PathValueName);
        return (true, raw.ToString(), kind);
    }

    private void ApplyUpdatedPathToRegistry(
        bool existedBefore,
        RegistryValueKind existingKind,
        List<string> updatedSegments)
    {
        if (updatedSegments.Count == 0)
        {
            using var existingKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(_environmentSubKey, writable: true);
            existingKey?.DeleteValue(PathValueName, throwOnMissingValue: false);
            return;
        }

        var joined = string.Join(';', updatedSegments);
        var valueKind = ResolveRegistryValueKind(existedBefore, existingKind, joined);

        using var writableKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(_environmentSubKey, writable: true);
        writableKey.SetValue(PathValueName, joined, valueKind);
    }

    private static RegistryValueKind ResolveRegistryValueKind(
        bool existedBefore,
        RegistryValueKind existingKind,
        string joinedValue)
    {
        if ((existedBefore && existingKind == RegistryValueKind.ExpandString) ||
            joinedValue.Contains('%', StringComparison.Ordinal))
        {
            return RegistryValueKind.ExpandString;
        }

        return existingKind is RegistryValueKind.String or RegistryValueKind.ExpandString
            ? existingKind
            : RegistryValueKind.ExpandString;
    }

    private static List<string> ParsePathEntries(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return [];
        }

        return rawPath
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(static part => !string.IsNullOrWhiteSpace(part))
            .ToList();
    }

    private static bool ContainsDirectoryEntry(IEnumerable<string> segments, string normalizedTarget)
    {
        var targetCompare = NormalizeSegmentForComparison(normalizedTarget);
        return segments.Any(segment =>
            string.Equals(NormalizeSegmentForComparison(segment), targetCompare, StringComparison.OrdinalIgnoreCase));
    }

    private static string NormalizeSegmentForComparison(string segment)
    {
        var expanded = Environment.ExpandEnvironmentVariables(segment).Trim().Trim('"').Replace('/', '\\');
        if (expanded.Length > 3)
        {
            expanded = expanded.TrimEnd('\\');
        }

        return expanded;
    }
}
