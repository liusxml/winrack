using System.Collections.Frozen;
using System.Text;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Scoop.Execution;

namespace ChonkyBird.WinRack.Core.Orchestration.Terminal;

/// <summary>
/// Default GUI-only implementation of <see cref="IManagedProfileWriter"/>.
/// Performs explicit opt-in fenced-block writes and removals in PowerShell <c>$PROFILE</c> with
/// <see cref="LocalPathGuard"/> path validation, non-admin <c>CurrentUser</c> execution policy readiness,
/// external hook deduplication, and pre-change <see cref="SnapshotTargetKind.TextFile"/> snapshots.
/// </summary>
public sealed class ManagedProfileWriter : IManagedProfileWriter, IDisposable
{
    private const int MaxProfileBytes = 1024 * 1024;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly FrozenSet<string> ScriptAllowingPolicies =
        FrozenSet.ToFrozenSet(["RemoteSigned", "Unrestricted", "Bypass"], StringComparer.OrdinalIgnoreCase);

    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly IProcessRunner _processRunner;
    private readonly AtomicFileWriter _atomicFileWriter;
    private readonly IChangeJournal? _changeJournal;
    private readonly IAuditLogWriter? _auditLogWriter;
    private readonly TimeProvider _timeProvider;
    private readonly Func<string, string?> _environmentReader;
    private readonly Func<CancellationToken, ValueTask<WinRackResult<string>>>? _profilePathResolverOverride;

    /// <summary>
    /// Initializes a new <see cref="ManagedProfileWriter"/>.
    /// </summary>
    /// <param name="processRunner">Process runner probing <c>$PROFILE</c> path and PowerShell execution policy.</param>
    /// <param name="atomicFileWriter">Optional atomic file writer; defaults to <see cref="AtomicFileWriter.Default"/>.</param>
    /// <param name="changeJournal">Optional change journal recording <see cref="ChangeTrigger.PowerShellProfile"/> snapshots.</param>
    /// <param name="auditLogWriter">Optional operational audit log writer.</param>
    /// <param name="timeProvider">Optional injectable time provider.</param>
    /// <param name="environmentReader">Optional environment reader for PowerShell executable lookup.</param>
    /// <param name="profilePathResolverOverride">Optional custom <c>$PROFILE</c> path resolver seam for isolated tests.</param>
    public ManagedProfileWriter(
        IProcessRunner processRunner,
        AtomicFileWriter? atomicFileWriter = null,
        IChangeJournal? changeJournal = null,
        IAuditLogWriter? auditLogWriter = null,
        TimeProvider? timeProvider = null,
        Func<string, string?>? environmentReader = null,
        Func<CancellationToken, ValueTask<WinRackResult<string>>>? profilePathResolverOverride = null)
    {
        ArgumentNullException.ThrowIfNull(processRunner);

        _processRunner = processRunner;
        _atomicFileWriter = atomicFileWriter ?? AtomicFileWriter.Default;
        _changeJournal = changeJournal;
        _auditLogWriter = auditLogWriter;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _environmentReader = environmentReader ?? Environment.GetEnvironmentVariable;
        _profilePathResolverOverride = profilePathResolverOverride;
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<ManagedProfileStatus>> InspectAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var pathResult = await ResolveValidatedProfilePathAsync(cancellationToken).ConfigureAwait(false);
        if (!pathResult.TryGetSuccess(out var profilePath))
        {
            return WinRackResult.Ok(new ManagedProfileStatus(
                ProfilePathResolved: false,
                ProfilePath: null,
                FileExists: false,
                HasManagedBlock: false,
                DetectedExternalComponents: [],
                ExecutionPolicyStatus: PowerShellExecutionPolicyStatus.Unknown));
        }

        var fileExists = File.Exists(profilePath);
        var existingText = string.Empty;
        if (fileExists)
        {
            var (readOk, bytes) = await AtomicFileWriter
                .TryReadBoundedBytesSharedAsync(profilePath, MaxProfileBytes, cancellationToken)
                .ConfigureAwait(false);
            if (!readOk)
            {
                return WinRackResult.Fail<ManagedProfileStatus>(
                    WinRackErrorCode.ValidationFailed,
                    $"PowerShell $PROFILE exceeds the {MaxProfileBytes} byte safety limit.");
            }

            existingText = DecodeProfileBytes(bytes);
        }

        var managedBlockContent = CompositeProfileSnippetGenerator.ExtractManagedBlock(existingText);
        var hasBlock = managedBlockContent is not null;
        var managedComponents = CompositeProfileSnippetGenerator.DetectManagedComponents(existingText);
        var externalComponents = CompositeProfileSnippetGenerator.DetectExternalComponents(existingText);
        var (policyStatus, rawSummary) = await InspectExecutionPolicyAsync(cancellationToken).ConfigureAwait(false);

        return WinRackResult.Ok(new ManagedProfileStatus(
            ProfilePathResolved: true,
            ProfilePath: profilePath,
            FileExists: fileExists,
            HasManagedBlock: hasBlock,
            DetectedExternalComponents: externalComponents,
            ExecutionPolicyStatus: policyStatus,
            RawExecutionPolicySummary: rawSummary,
            ManagedBlockContent: managedBlockContent,
            ManagedComponents: managedComponents));
    }

    /// <inheritdoc />
    public ValueTask<WinRackResult<ManagedProfileWriteResult>> WriteManagedBlockAsync(
        ProfileSnippetSelection selection,
        bool ensureExecutionPolicy = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        return WriteResolvedSelectionAsync(
            _ => selection,
            ensureExecutionPolicy,
            cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<WinRackResult<ManagedProfileWriteResult>> UpdateManagedComponentsAsync(
        ProfileSnippetPatch patch,
        bool ensureExecutionPolicy = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(patch);
        return WriteResolvedSelectionAsync(
            existingText =>
            {
                var existingSelection = CompositeProfileSnippetGenerator.ParseManagedSelection(existingText);
                return CompositeProfileSnippetGenerator.MergeSelection(existingSelection, patch);
            },
            ensureExecutionPolicy,
            cancellationToken);
    }

    private async ValueTask<WinRackResult<ManagedProfileWriteResult>> WriteResolvedSelectionAsync(
        Func<string, ProfileSnippetSelection> selectionResolver,
        bool ensureExecutionPolicy,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await WriteResolvedSelectionLockedAsync(
                selectionResolver,
                ensureExecutionPolicy,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async ValueTask<WinRackResult<ManagedProfileWriteResult>> WriteResolvedSelectionLockedAsync(
        Func<string, ProfileSnippetSelection> selectionResolver,
        bool ensureExecutionPolicy,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var pathResult = await ResolveValidatedProfilePathAsync(cancellationToken).ConfigureAwait(false);
        if (!pathResult.TryGetSuccess(out var profilePath))
        {
            pathResult.TryGetFailure(out var pathFailure);
            return WinRackResult.Fail<ManagedProfileWriteResult>(
                pathFailure.Code,
                pathFailure.Detail,
                pathFailure.Parameters);
        }

        var existedBefore = File.Exists(profilePath);
        byte[]? existingBytes = null;
        var existingText = string.Empty;

        if (existedBefore)
        {
            var (readOk, readBytes) = await AtomicFileWriter
                .TryReadBoundedBytesSharedAsync(profilePath, MaxProfileBytes, cancellationToken)
                .ConfigureAwait(false);
            if (!readOk)
            {
                return WinRackResult.Fail<ManagedProfileWriteResult>(
                    WinRackErrorCode.ValidationFailed,
                    $"PowerShell $PROFILE exceeds the {MaxProfileBytes} byte safety limit.");
            }

            existingBytes = readBytes;
            existingText = DecodeProfileBytes(readBytes);
        }

        var selection = selectionResolver(existingText);
        var externalComponents = CompositeProfileSnippetGenerator.DetectExternalComponents(existingText);
        var externalSet = externalComponents.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
        var skippedDuplicates = ComputeSkippedDuplicates(selection, externalSet);

        var managedBlock = CompositeProfileSnippetGenerator.GenerateManagedBlock(selection, externalSet);
        var hadManagedBlock = CompositeProfileSnippetGenerator.ContainsManagedBlock(existingText);

        var policyStatus = PowerShellExecutionPolicyStatus.Unknown;
        string? warningMessage = null;
        if (ensureExecutionPolicy)
        {
            (policyStatus, warningMessage) = await EnsureExecutionPolicyReadyAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        // If every selected component is already present outside WinRack's fence and no block exists yet, skip disk mutation cleanly.
        if (string.IsNullOrWhiteSpace(managedBlock) && !hadManagedBlock)
        {
            return WinRackResult.Ok(new ManagedProfileWriteResult(
                profilePath,
                FileCreated: false,
                BlockInserted: false,
                BlockUpdated: false,
                skippedDuplicates,
                policyStatus,
                SnapshotId: null,
                WarningMessage: warningMessage,
                BlockRemoved: false));
        }

        string updatedContent;
        bool blockInserted;
        bool blockUpdated;
        var blockRemoved = false;
        if (string.IsNullOrWhiteSpace(managedBlock))
        {
            _ = CompositeProfileSnippetGenerator.TryRemoveManagedBlock(existingText, out updatedContent);
            blockInserted = false;
            blockUpdated = true;
            blockRemoved = true;
        }
        else
        {
            updatedContent = CompositeProfileSnippetGenerator.UpsertManagedBlock(
                existingText,
                managedBlock,
                out blockUpdated);
            blockInserted = !blockUpdated;
        }

        var newBytes = Utf8NoBom.GetBytes(updatedContent);
        if (newBytes.Length > MaxProfileBytes)
        {
            return WinRackResult.Fail<ManagedProfileWriteResult>(
                WinRackErrorCode.ValidationFailed,
                $"Updated PowerShell $PROFILE exceeds the {MaxProfileBytes} byte safety limit.");
        }

        string? snapshotId = null;
        if (_changeJournal is not null)
        {
            var snapshotDescription = (blockRemoved, blockUpdated) switch
            {
                (true, _) => "Remove WinRack managed block from PowerShell $PROFILE",
                (false, true) => "Update WinRack managed block in PowerShell $PROFILE",
                _ => "Insert WinRack managed block into PowerShell $PROFILE",
            };
            var snapRes = await RecordProfileSnapshotAsync(
                profilePath,
                existedBefore,
                existingBytes,
                newBytes,
                snapshotDescription,
                cancellationToken).ConfigureAwait(false);
            if (!snapRes.TryGetSuccess(out snapshotId))
            {
                snapRes.TryGetFailure(out var snapFailure);
                return WinRackResult.Fail<ManagedProfileWriteResult>(
                    snapFailure.Code,
                    snapFailure.Detail,
                    snapFailure.Parameters);
            }
        }

        try
        {
            var parentDir = Path.GetDirectoryName(profilePath);
            if (!string.IsNullOrEmpty(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            await _atomicFileWriter.WriteAllBytesAsync(profilePath, newBytes, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return WinRackResult.Fail<ManagedProfileWriteResult>(WinRackErrorCode.GeneralError, ex.Message);
        }

        await WriteAuditBestEffortAsync(
            blockRemoved ? "terminal.profile.remove" : "terminal.profile.write",
            $"created={!existedBefore};updated={blockUpdated};removed={blockRemoved};policy={policyStatus}",
            AuditOutcome.Success,
            WinRackErrorCode.None).ConfigureAwait(false);

        return WinRackResult.Ok(new ManagedProfileWriteResult(
            profilePath,
            FileCreated: !existedBefore,
            BlockInserted: blockInserted,
            BlockUpdated: blockUpdated,
            skippedDuplicates,
            policyStatus,
            snapshotId,
            warningMessage,
            blockRemoved));
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<ManagedProfileRemoveResult>> RemoveManagedBlockAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await RemoveManagedBlockLockedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose() => _writeGate.Dispose();

    private async ValueTask<WinRackResult<ManagedProfileRemoveResult>> RemoveManagedBlockLockedAsync(
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var pathResult = await ResolveValidatedProfilePathAsync(cancellationToken).ConfigureAwait(false);
        if (!pathResult.TryGetSuccess(out var profilePath))
        {
            pathResult.TryGetFailure(out var pathFailure);
            return WinRackResult.Fail<ManagedProfileRemoveResult>(
                pathFailure.Code,
                pathFailure.Detail,
                pathFailure.Parameters);
        }

        if (!File.Exists(profilePath))
        {
            return WinRackResult.Ok(new ManagedProfileRemoveResult(profilePath, BlockRemoved: false, SnapshotId: null));
        }

        var (readOk, existingBytes) = await AtomicFileWriter
            .TryReadBoundedBytesSharedAsync(profilePath, MaxProfileBytes, cancellationToken)
            .ConfigureAwait(false);
        if (!readOk)
        {
            return WinRackResult.Fail<ManagedProfileRemoveResult>(
                WinRackErrorCode.ValidationFailed,
                $"PowerShell $PROFILE exceeds the {MaxProfileBytes} byte safety limit.");
        }

        var existingText = DecodeProfileBytes(existingBytes);
        if (!CompositeProfileSnippetGenerator.TryRemoveManagedBlock(existingText, out var updatedContent))
        {
            return WinRackResult.Ok(new ManagedProfileRemoveResult(profilePath, BlockRemoved: false, SnapshotId: null));
        }

        var newBytes = Utf8NoBom.GetBytes(updatedContent);
        string? snapshotId = null;
        if (_changeJournal is not null)
        {
            var snapRes = await RecordProfileSnapshotAsync(
                profilePath,
                existedBefore: true,
                existingBytes,
                newBytes,
                "Remove WinRack managed block from PowerShell $PROFILE",
                cancellationToken).ConfigureAwait(false);
            if (!snapRes.TryGetSuccess(out snapshotId))
            {
                snapRes.TryGetFailure(out var snapFailure);
                return WinRackResult.Fail<ManagedProfileRemoveResult>(
                    snapFailure.Code,
                    snapFailure.Detail,
                    snapFailure.Parameters);
            }
        }

        try
        {
            await _atomicFileWriter.WriteAllBytesAsync(profilePath, newBytes, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return WinRackResult.Fail<ManagedProfileRemoveResult>(WinRackErrorCode.GeneralError, ex.Message);
        }

        await WriteAuditBestEffortAsync(
            "terminal.profile.remove",
            "removed=true",
            AuditOutcome.Success,
            WinRackErrorCode.None).ConfigureAwait(false);

        return WinRackResult.Ok(new ManagedProfileRemoveResult(profilePath, BlockRemoved: true, snapshotId));
    }

    internal static PowerShellExecutionPolicyStatus ParseExecutionPolicyList(string? rawOutput)
    {
        if (string.IsNullOrWhiteSpace(rawOutput))
        {
            return PowerShellExecutionPolicyStatus.Unknown;
        }

        var scopePolicies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var reader = new StringReader(rawOutput);
        while (reader.ReadLine() is { } line)
        {
            var eqIdx = line.IndexOf('=');
            if (eqIdx <= 0 || eqIdx == line.Length - 1)
            {
                continue;
            }

            var scope = line[..eqIdx].Trim();
            var policy = line[(eqIdx + 1)..].Trim();
            if (scope.Length > 0 && policy.Length > 0)
            {
                scopePolicies[scope] = policy;
            }
        }

        if (scopePolicies.Count == 0)
        {
            return PowerShellExecutionPolicyStatus.Unknown;
        }

        if (IsRestrictivePolicy(scopePolicies, "MachinePolicy") ||
            IsRestrictivePolicy(scopePolicies, "UserPolicy"))
        {
            return PowerShellExecutionPolicyStatus.LockedByGroupPolicy;
        }

        if (IsPermissivePolicy(scopePolicies, "MachinePolicy") ||
            IsPermissivePolicy(scopePolicies, "UserPolicy"))
        {
            return PowerShellExecutionPolicyStatus.AlreadyReady;
        }

        if (IsPermissivePolicy(scopePolicies, "CurrentUser"))
        {
            return PowerShellExecutionPolicyStatus.AlreadyReady;
        }

        if (IsDefinedPolicy(scopePolicies, "CurrentUser"))
        {
            return PowerShellExecutionPolicyStatus.Unknown;
        }

        return IsPermissivePolicy(scopePolicies, "LocalMachine")
            ? PowerShellExecutionPolicyStatus.AlreadyReady
            : PowerShellExecutionPolicyStatus.Unknown;
    }

    private async ValueTask<(PowerShellExecutionPolicyStatus Status, string? RawSummary)> InspectExecutionPolicyAsync(
        CancellationToken cancellationToken)
    {
        var shellExe = ScoopCommandBuilder.ResolvePowerShellExecutable(_environmentReader);
        if (shellExe is null)
        {
            return (PowerShellExecutionPolicyStatus.Unknown, null);
        }

        var runRes = await _processRunner.RunAsync(
            new ProcessExecutionRequest
            {
                FilePath = shellExe,
                Arguments =
                [
                    "-NoProfile",
                    "-NonInteractive",
                    "-Command",
                    "Get-ExecutionPolicy -List | ForEach-Object { \"$($_.Scope)=$($_.ExecutionPolicy)\" }",
                ],
                Timeout = ProcessExecutionRequest.DefaultShortProbeTimeout,
                UseFreshEnvironment = true,
            },
            cancellationToken).ConfigureAwait(false);

        if (!runRes.TryGetSuccess(out var exec) || exec.ExitCode != 0)
        {
            return (PowerShellExecutionPolicyStatus.Unknown, null);
        }

        var trimmedSummary = exec.StandardOutput.Trim();
        return (ParseExecutionPolicyList(trimmedSummary), trimmedSummary);
    }

    private async ValueTask<(PowerShellExecutionPolicyStatus Status, string? Warning)> EnsureExecutionPolicyReadyAsync(
        CancellationToken cancellationToken)
    {
        var (currentStatus, _) = await InspectExecutionPolicyAsync(cancellationToken).ConfigureAwait(false);
        if (currentStatus == PowerShellExecutionPolicyStatus.AlreadyReady)
        {
            return (PowerShellExecutionPolicyStatus.AlreadyReady, null);
        }

        if (currentStatus == PowerShellExecutionPolicyStatus.LockedByGroupPolicy)
        {
            return (
                PowerShellExecutionPolicyStatus.LockedByGroupPolicy,
                "Group Policy (MachinePolicy or UserPolicy) restricts PowerShell script execution; WinRack did not override it.");
        }

        var shellExe = ScoopCommandBuilder.ResolvePowerShellExecutable(_environmentReader);
        if (shellExe is null)
        {
            return (PowerShellExecutionPolicyStatus.Failed, "PowerShell executable was not found to update execution policy.");
        }

        var setRes = await _processRunner.RunAsync(
            new ProcessExecutionRequest
            {
                FilePath = shellExe,
                Arguments =
                [
                    "-NoProfile",
                    "-NonInteractive",
                    "-Command",
                    "Set-ExecutionPolicy -ExecutionPolicy RemoteSigned -Scope CurrentUser -Force",
                ],
                Timeout = ProcessExecutionRequest.DefaultShortProbeTimeout,
                UseFreshEnvironment = true,
            },
            cancellationToken).ConfigureAwait(false);

        if (setRes.TryGetSuccess(out var exec) && exec.ExitCode == 0)
        {
            return (PowerShellExecutionPolicyStatus.UpdatedCurrentUser, null);
        }

        return (
            PowerShellExecutionPolicyStatus.Failed,
            "Unable to update CurrentUser PowerShell execution policy to RemoteSigned.");
    }

    private async ValueTask<WinRackResult<string>> ResolveValidatedProfilePathAsync(CancellationToken cancellationToken)
    {
        string? rawPath;
        if (_profilePathResolverOverride is not null)
        {
            var customRes = await _profilePathResolverOverride(cancellationToken).ConfigureAwait(false);
            if (!customRes.TryGetSuccess(out rawPath))
            {
                customRes.TryGetFailure(out var customFailure);
                return WinRackResult.Fail<string>(customFailure.Code, customFailure.Detail, customFailure.Parameters);
            }
        }
        else
        {
            var shellExe = ScoopCommandBuilder.ResolvePowerShellExecutable(_environmentReader);
            if (shellExe is null)
            {
                return WinRackResult.Fail<string>(
                    WinRackErrorCode.ValidationFailed,
                    "PowerShell executable was not found to resolve $PROFILE.");
            }

            var probeRes = await _processRunner.RunAsync(
                new ProcessExecutionRequest
                {
                    FilePath = shellExe,
                    Arguments = ["-NoProfile", "-NonInteractive", "-Command", "$PROFILE.CurrentUserCurrentHost"],
                    Timeout = ProcessExecutionRequest.DefaultShortProbeTimeout,
                    UseFreshEnvironment = true,
                },
                cancellationToken).ConfigureAwait(false);

            if (!probeRes.TryGetSuccess(out var exec) || exec.ExitCode != 0)
            {
                return WinRackResult.Fail<string>(
                    WinRackErrorCode.GeneralError,
                    "Failed to resolve PowerShell $PROFILE.CurrentUserCurrentHost path.");
            }

            rawPath = exec.StandardOutput.Trim();
        }

        if (!LocalPathGuard.TryNormalizeLocalPath(rawPath, out var safePath))
        {
            return WinRackResult.Fail<string>(
                WinRackErrorCode.ValidationFailed,
                "Resolved PowerShell $PROFILE path is outside local drives.");
        }

        return WinRackResult.Ok(safePath);
    }

    private async ValueTask<WinRackResult<string>> RecordProfileSnapshotAsync(
        string profilePath,
        bool existedBefore,
        byte[]? existingBytes,
        byte[] newBytes,
        string sourceSummary,
        CancellationToken cancellationToken)
    {
        var entry = new ChangeSnapshotEntry(
            SnapshotTargetKind.TextFile,
            profilePath,
            RegistryKey: null,
            ValueName: null,
            ValueKind: null,
            ExistedBefore: existedBefore,
            PreviousContent: existingBytes is not null ? Encoding.UTF8.GetString(existingBytes) : null,
            PreviousHash: existingBytes is not null ? FileChangeJournal.ComputeSha256Hex(existingBytes) : null,
            PostChangeHash: FileChangeJournal.ComputeSha256Hex(newBytes));

        var result = await _changeJournal!.RecordSnapshotAsync(
            ChangeTrigger.PowerShellProfile,
            sourceSummary,
            [entry],
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (!result.TryGetSuccess(out var snapshot))
        {
            result.TryGetFailure(out var failure);
            return WinRackResult.Fail<string>(failure.Code, failure.Detail, failure.Parameters);
        }

        return WinRackResult.Ok(snapshot.SnapshotId);
    }

    private static List<string> ComputeSkippedDuplicates(
        ProfileSnippetSelection selection,
        FrozenSet<string> externalSet)
    {
        var skipped = new List<string>(4);
        if (selection.IncludePsReadLine && externalSet.Contains(CompositeProfileSnippetGenerator.ComponentPsReadLine))
        {
            skipped.Add(CompositeProfileSnippetGenerator.ComponentPsReadLine);
        }

        if (selection.IncludeStarship && externalSet.Contains(CompositeProfileSnippetGenerator.ComponentStarship))
        {
            skipped.Add(CompositeProfileSnippetGenerator.ComponentStarship);
        }

        if (selection.IncludeVfox && externalSet.Contains(CompositeProfileSnippetGenerator.ComponentVfox))
        {
            skipped.Add(CompositeProfileSnippetGenerator.ComponentVfox);
        }

        if (selection.IncludeZoxide && externalSet.Contains(CompositeProfileSnippetGenerator.ComponentZoxide))
        {
            skipped.Add(CompositeProfileSnippetGenerator.ComponentZoxide);
        }

        return skipped;
    }

    private static string DecodeProfileBytes(byte[] bytes)
    {
        var stripped = AtomicFileWriter.StripUtf8Bom(bytes);
        return Utf8NoBom.GetString(stripped.Span);
    }

    private static bool IsDefinedPolicy(Dictionary<string, string> policies, string scope)
        => policies.TryGetValue(scope, out var value) &&
           !string.Equals(value, "Undefined", StringComparison.OrdinalIgnoreCase);

    private static bool IsPermissivePolicy(Dictionary<string, string> policies, string scope)
        => policies.TryGetValue(scope, out var value) && ScriptAllowingPolicies.Contains(value);

    private static bool IsRestrictivePolicy(Dictionary<string, string> policies, string scope)
        => IsDefinedPolicy(policies, scope) && !IsPermissivePolicy(policies, scope);

    private async ValueTask WriteAuditBestEffortAsync(
        string operation,
        string target,
        AuditOutcome outcome,
        WinRackErrorCode errorCode)
    {
        if (_auditLogWriter is null)
        {
            return;
        }

        try
        {
            await _auditLogWriter.WriteAsync(
                new AuditLogEntry(
                    _timeProvider.GetUtcNow().ToUniversalTime(),
                    ProcessRole.Gui,
                    operation,
                    SensitiveDataRedactor.Redact(target),
                    outcome,
                    errorCode,
                    Detail: null),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Best-effort audit logging must not abort completed profile mutations.
        }
    }
}
