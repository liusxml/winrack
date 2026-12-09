using System.Collections.Frozen;
using System.Security;
using System.Text.RegularExpressions;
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
public sealed partial class UserPathRegistrar : IUserPathRegistrar
{
    /// <summary>
    /// Default HKCU registry subkey storing per-user environment variables.
    /// </summary>
    public const string DefaultEnvironmentSubKey = "Environment";

    private const string PathValueName = "Path";
    private const string SystemEnvironmentSubKey = @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment";

    private static readonly FrozenSet<string> StandardEnvironmentVariables = FrozenSet.ToFrozenSet(
        [
            "USERPROFILE",
            "LOCALAPPDATA",
            "APPDATA",
            "HOMEDRIVE",
            "HOMEPATH",
            "USERNAME",
            "SystemDrive",
            "SystemRoot",
            "windir",
            "ProgramFiles",
            "ProgramFiles(x86)",
            "CommonProgramFiles",
            "TEMP",
            "TMP",
        ],
        StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex("%([^%]+)%", RegexOptions.CultureInvariant)]
    private static partial Regex EnvVarRegex();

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

        if (!TryGetValidatedRunDirectory(out var normalizedRunDir, out var error))
        {
            return ValueTask.FromResult(WinRackResult.Fail<bool>(WinRackErrorCode.ValidationFailed, error));
        }

        try
        {
            var (existed, rawPath, existingKind) = ReadRawUserPath();
            if (existed && existingKind is not (RegistryValueKind.String or RegistryValueKind.ExpandString))
            {
                return ValueTask.FromResult(WinRackResult.Fail<bool>(
                    WinRackErrorCode.ValidationFailed,
                    $"Existing HKCU Path uses unsupported registry value kind '{existingKind}'."));
            }

            var entries = ParsePathEntries(rawPath);
            var persistedEnv = existingKind == RegistryValueKind.ExpandString
                ? ReadPersistedEnvironmentMap()
                : null;
            return ValueTask.FromResult(WinRackResult.Ok(
                ContainsDirectoryEntry(entries, normalizedRunDir, persistedEnv)));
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
        if (!TryGetValidatedRunDirectory(out var normalizedRunDir, out var validationError))
        {
            return WinRackResult.Fail<UserPathMutationResult>(WinRackErrorCode.ValidationFailed, validationError);
        }

        var normalizedRunComparison = NormalizeLiteralSegment(normalizedRunDir);
        var lockOperation = addRunDirectory ? "launcher.path.register" : "launcher.path.remove";
        var mutated = false;
        var shouldBroadcast = false;
        WinRackResult<UserPathMutationResult> outcome;

        var lockResult = await _lockManager.AcquireAsync(
            LockDomain.Launcher,
            lockOperation,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!lockResult.TryGetSuccess(out var domainLease))
        {
            lockResult.TryGetFailure(out var lockFailure);
            return WinRackResult.Fail<UserPathMutationResult>(
                lockFailure.Code,
                lockFailure.Detail,
                lockFailure.Parameters);
        }

        await using (domainLease.ConfigureAwait(false))
        {
            var hkcuScope = HkcuRegistryLock.ResolveScopeToken(_environmentSubKey);
            var hkcuResult = await HkcuRegistryLock.TryAcquireAsync(
                hkcuScope,
                LauncherRegistryHelper.GetRegistryLockTimeout(_lockManager),
                cancellationToken).ConfigureAwait(false);
            if (!hkcuResult.TryGetSuccess(out var hkcuLease))
            {
                hkcuResult.TryGetFailure(out var hkcuFailure);
                return WinRackResult.Fail<UserPathMutationResult>(
                    hkcuFailure.Code,
                    hkcuFailure.Detail,
                    hkcuFailure.Parameters);
            }

            await using (hkcuLease.ConfigureAwait(false))
            {
                (outcome, mutated, shouldBroadcast) = await MutateUserPathLockedAsync(
                    addRunDirectory,
                    normalizedRunDir,
                    normalizedRunComparison,
                    lockOperation,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        if (mutated && shouldBroadcast)
        {
            var broadcastOk = Win32EnvironmentInterop.BroadcastEnvironmentChange();
            if (outcome.TryGetSuccess(out var resultData))
            {
                return WinRackResult.Ok(resultData with { BroadcastSucceeded = broadcastOk });
            }
        }

        return outcome;
    }

    private async ValueTask<(WinRackResult<UserPathMutationResult> Outcome, bool Mutated, bool ShouldBroadcast)>
        MutateUserPathLockedAsync(
            bool addRunDirectory,
            string normalizedRunDir,
            string normalizedRunComparison,
            string lockOperation,
            CancellationToken cancellationToken)
    {
        var registryCommitted = false;
        var shouldBroadcast = _broadcastEnvironmentChange &&
                              string.Equals(_environmentSubKey, DefaultEnvironmentSubKey, StringComparison.OrdinalIgnoreCase);

        try
        {
            if (addRunDirectory)
            {
                Directory.CreateDirectory(normalizedRunDir);
            }

            var (existed, rawPath, existingKind) = ReadRawUserPath();
            if (existed && existingKind is not (RegistryValueKind.String or RegistryValueKind.ExpandString))
            {
                return (
                    WinRackResult.Fail<UserPathMutationResult>(
                        WinRackErrorCode.ValidationFailed,
                        $"Existing HKCU Path uses unsupported registry value kind '{existingKind}'."),
                    false,
                    false);
            }

            var persistedEnv = existed && existingKind == RegistryValueKind.ExpandString
                ? ReadPersistedEnvironmentMap()
                : null;
            var segments = ParsePathEntries(rawPath);
            var containsEntry = ContainsDirectoryEntry(segments, normalizedRunComparison, persistedEnv);

            if ((addRunDirectory && containsEntry) || (!addRunDirectory && !containsEntry))
            {
                return (
                    WinRackResult.Ok(new UserPathMutationResult(
                        Changed: false,
                        normalizedRunDir,
                        SnapshotId: null,
                        BroadcastSucceeded: false)),
                    false,
                    false);
            }

            var hasPercent = normalizedRunComparison.Contains('%', StringComparison.Ordinal);
            if (addRunDirectory &&
                existed &&
                existingKind == RegistryValueKind.ExpandString &&
                hasPercent)
            {
                return (
                    WinRackResult.Fail<UserPathMutationResult>(
                        WinRackErrorCode.ValidationFailed,
                        "Cannot append '%' variables into an existing REG_EXPAND_SZ Path because Windows would expand them."),
                    false,
                    false);
            }

            var updatedSegments = addRunDirectory
                ? [.. segments, normalizedRunComparison]
                : segments
                    .Where(segment => !SegmentsMatch(segment, normalizedRunComparison, persistedEnv))
                    .ToList();

            var valueKindToWrite = ResolveRegistryValueKind(existed, existingKind, hasPercent);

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
                    return (
                        WinRackResult.Fail<UserPathMutationResult>(
                            snapFailure.Code,
                            snapFailure.Detail,
                            snapFailure.Parameters),
                        false,
                        false);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();

            ApplyUpdatedPathToRegistry(valueKindToWrite, updatedSegments);
            registryCommitted = true;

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
                    lockOperation,
                    normalizedRunComparison,
                    AuditOutcome.Failed,
                    finFailure.Code,
                    finFailure.Detail).ConfigureAwait(false);

                return (
                    WinRackResult.Fail<UserPathMutationResult>(
                        finFailure.Code,
                        finFailure.Detail,
                        finFailure.Parameters),
                    true,
                    shouldBroadcast);
            }

            await LauncherRegistryHelper.WriteAuditBestEffortAsync(
                _auditLogWriter,
                _lockManager,
                _timeProvider,
                lockOperation,
                normalizedRunComparison,
                AuditOutcome.Success,
                WinRackErrorCode.None).ConfigureAwait(false);

            return (
                WinRackResult.Ok(new UserPathMutationResult(
                    Changed: true,
                    normalizedRunDir,
                    snapshotId,
                    BroadcastSucceeded: false)),
                true,
                shouldBroadcast);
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
                ex.Message).ConfigureAwait(false);

            return (
                WinRackResult.Fail<UserPathMutationResult>(WinRackErrorCode.GeneralError, ex.Message),
                registryCommitted,
                registryCommitted && shouldBroadcast);
        }
    }

    private bool TryGetValidatedRunDirectory(out string normalizedRunDir, out string errorMessage)
    {
        if (!LocalPathGuard.TryNormalizeLocalPath(_pathProvider.RunDirectory, out normalizedRunDir))
        {
            errorMessage = "WinRack run directory must be a valid local path.";
            return false;
        }

        if (normalizedRunDir.Contains(';', StringComparison.Ordinal))
        {
            normalizedRunDir = string.Empty;
            errorMessage = "WinRack run directory path cannot contain semicolons because Windows PATH uses ';' as a delimiter.";
            return false;
        }

        errorMessage = string.Empty;
        return true;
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
        RegistryValueKind valueKind,
        List<string> updatedSegments)
    {
        if (updatedSegments.Count == 0)
        {
            using var existingKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(_environmentSubKey, writable: true);
            existingKey?.DeleteValue(PathValueName, throwOnMissingValue: false);
            return;
        }

        var joined = string.Join(';', updatedSegments);
        using var writableKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(_environmentSubKey, writable: true);
        writableKey.SetValue(PathValueName, joined, valueKind);
    }

    private static RegistryValueKind ResolveRegistryValueKind(
        bool existedBefore,
        RegistryValueKind existingKind,
        bool runDirectoryContainsPercent)
    {
        if (!existedBefore)
        {
            return runDirectoryContainsPercent ? RegistryValueKind.String : RegistryValueKind.ExpandString;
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

    private static bool ContainsDirectoryEntry(
        IEnumerable<string> segments,
        string normalizedTarget,
        IReadOnlyDictionary<string, string>? persistedEnv)
    {
        var targetCompare = NormalizeLiteralSegment(normalizedTarget);
        return segments.Any(segment => SegmentsMatch(segment, targetCompare, persistedEnv));
    }

    private static bool SegmentsMatch(
        string segment,
        string normalizedTarget,
        IReadOnlyDictionary<string, string>? persistedEnv)
    {
        var candidate = persistedEnv is not null
            ? ExpandTokenString(segment, persistedEnv)
            : segment;
        return string.Equals(NormalizeLiteralSegment(candidate), normalizedTarget, StringComparison.OrdinalIgnoreCase);
    }

    private Dictionary<string, string> ReadPersistedEnvironmentMap()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        LoadEnvironmentKey(Microsoft.Win32.Registry.LocalMachine, SystemEnvironmentSubKey, map);
        LoadEnvironmentKey(Microsoft.Win32.Registry.CurrentUser, _environmentSubKey, map);
        return map;
    }

    private static void LoadEnvironmentKey(
        RegistryKey rootHive,
        string subKey,
        Dictionary<string, string> target)
    {
        using var key = rootHive.OpenSubKey(subKey, writable: false);
        if (key is null)
        {
            return;
        }

        foreach (var name in key.GetValueNames())
        {
            if (string.IsNullOrWhiteSpace(name) ||
                string.Equals(name, PathValueName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var raw = key.GetValue(name, defaultValue: null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
            if (raw is null)
            {
                continue;
            }

            var kind = key.GetValueKind(name);
            target[name] = kind == RegistryValueKind.ExpandString
                ? ExpandTokenString(raw, target)
                : raw;
        }
    }

    private static string ExpandTokenString(
        string raw,
        IReadOnlyDictionary<string, string> persistedEnv)
    {
        return EnvVarRegex().Replace(raw, match =>
        {
            var varName = match.Groups[1].Value;
            if (persistedEnv.TryGetValue(varName, out var persistedValue))
            {
                return persistedValue;
            }

            if (StandardEnvironmentVariables.Contains(varName))
            {
                var fallback = Environment.GetEnvironmentVariable(varName);
                if (fallback is not null)
                {
                    return fallback;
                }
            }

            return match.Value;
        });
    }

    private static string NormalizeLiteralSegment(string segment)
    {
        var normalized = segment.Trim().Trim('"').Replace('/', '\\');
        if (normalized.Length > 3)
        {
            normalized = normalized.TrimEnd('\\');
        }

        return normalized;
    }
}
