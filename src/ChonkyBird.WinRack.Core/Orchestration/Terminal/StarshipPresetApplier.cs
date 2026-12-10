using System.Text;
using System.Text.RegularExpressions;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;

namespace ChonkyBird.WinRack.Core.Orchestration.Terminal;

/// <summary>
/// Applies official Starship presets to the user's <c>starship.toml</c> while recording a pre-change
/// <see cref="SnapshotTargetKind.TextFile"/> rollback snapshot before touching disk.
/// </summary>
public interface IStarshipPresetApplier
{
    /// <summary>
    /// Applies the validated Starship <paramref name="presetName"/> into <c>starship.toml</c>.
    /// </summary>
    /// <param name="presetName">Official Starship preset identifier (for example <c>nerd-font-symbols</c>).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Applied preset metadata including snapshot identifier, or structured failure.</returns>
    ValueTask<WinRackResult<StarshipPresetApplyResult>> ApplyPresetAsync(
        string presetName,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Default implementation of <see cref="IStarshipPresetApplier"/>.
/// </summary>
public sealed partial class StarshipPresetApplier : IStarshipPresetApplier
{
    private const int MaxConfigBytes = 1024 * 1024;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly IProcessRunner _processRunner;
    private readonly AtomicFileWriter _atomicFileWriter;
    private readonly IChangeJournal? _changeJournal;
    private readonly IAuditLogWriter? _auditLogWriter;
    private readonly TimeProvider _timeProvider;
    private readonly Func<string, string?> _environmentReader;
    private readonly string _userProfileDirectory;
    private readonly Func<string?>? _starshipExecutableResolver;

    /// <summary>
    /// Initializes a new <see cref="StarshipPresetApplier"/>.
    /// </summary>
    /// <param name="processRunner">Process runner executing <c>starship preset</c>.</param>
    /// <param name="atomicFileWriter">Optional atomic file writer; defaults to <see cref="AtomicFileWriter.Default"/>.</param>
    /// <param name="changeJournal">Optional change journal recording <see cref="ChangeTrigger.TerminalConfig"/> snapshots.</param>
    /// <param name="auditLogWriter">Optional operational audit log writer.</param>
    /// <param name="timeProvider">Optional injectable time provider.</param>
    /// <param name="environmentReader">Optional environment reader for <c>STARSHIP_CONFIG</c> and <c>PATH</c>.</param>
    /// <param name="userProfileDirectory">Optional user profile root override for testing.</param>
    /// <param name="starshipExecutableResolver">Optional <c>starship.exe</c> locator override for testing.</param>
    public StarshipPresetApplier(
        IProcessRunner processRunner,
        AtomicFileWriter? atomicFileWriter = null,
        IChangeJournal? changeJournal = null,
        IAuditLogWriter? auditLogWriter = null,
        TimeProvider? timeProvider = null,
        Func<string, string?>? environmentReader = null,
        string? userProfileDirectory = null,
        Func<string?>? starshipExecutableResolver = null)
    {
        ArgumentNullException.ThrowIfNull(processRunner);

        _processRunner = processRunner;
        _atomicFileWriter = atomicFileWriter ?? AtomicFileWriter.Default;
        _changeJournal = changeJournal;
        _auditLogWriter = auditLogWriter;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _environmentReader = environmentReader ?? Environment.GetEnvironmentVariable;
        _userProfileDirectory = string.IsNullOrWhiteSpace(userProfileDirectory)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : userProfileDirectory;
        _starshipExecutableResolver = starshipExecutableResolver;
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<StarshipPresetApplyResult>> ApplyPresetAsync(
        string presetName,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(presetName) || !PresetNameRegex().IsMatch(presetName.Trim()))
        {
            return WinRackResult.Fail<StarshipPresetApplyResult>(
                WinRackErrorCode.ValidationFailed,
                "Starship preset name must contain only lowercase letters, digits, and hyphens.");
        }

        var normalizedPreset = presetName.Trim();
        var starshipExe = ResolveStarshipExecutable();
        if (starshipExe is null)
        {
            return WinRackResult.Fail<StarshipPresetApplyResult>(
                WinRackErrorCode.ValidationFailed,
                "Starship executable (starship.exe) was not found on local PATH.");
        }

        if (!TryResolveConfigPath(out var targetConfigPath))
        {
            return WinRackResult.Fail<StarshipPresetApplyResult>(
                WinRackErrorCode.ValidationFailed,
                "Resolved Starship config path is outside local drives.");
        }

        var runResult = await _processRunner.RunAsync(
            new ProcessExecutionRequest
            {
                FilePath = starshipExe,
                Arguments = ["preset", normalizedPreset],
                Timeout = ProcessExecutionRequest.DefaultShortProbeTimeout,
                UseFreshEnvironment = true,
            },
            cancellationToken).ConfigureAwait(false);

        if (!runResult.TryGetSuccess(out var execution))
        {
            runResult.TryGetFailure(out var runFailure);
            return WinRackResult.Fail<StarshipPresetApplyResult>(runFailure.Code, runFailure.Detail, runFailure.Parameters);
        }

        if (execution.ExitCode != 0 || string.IsNullOrWhiteSpace(execution.StandardOutput))
        {
            var errDetail = string.IsNullOrWhiteSpace(execution.StandardError)
                ? $"starship preset '{normalizedPreset}' exited with code {execution.ExitCode}."
                : execution.StandardError.Trim();
            return WinRackResult.Fail<StarshipPresetApplyResult>(
                WinRackErrorCode.GeneralError,
                SensitiveDataRedactor.Redact(errDetail));
        }

        var normalizedPresetText = execution.StandardOutput
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("\r", "\n", StringComparison.Ordinal);
        if (!normalizedPresetText.EndsWith('\n'))
        {
            normalizedPresetText += "\n";
        }

        var newBytes = Utf8NoBom.GetBytes(normalizedPresetText);
        if (newBytes.Length > MaxConfigBytes)
        {
            return WinRackResult.Fail<StarshipPresetApplyResult>(
                WinRackErrorCode.ValidationFailed,
                $"Generated Starship preset exceeds the {MaxConfigBytes} byte safety limit.");
        }

        byte[]? existingBytes = null;
        var existedBefore = File.Exists(targetConfigPath);
        if (existedBefore)
        {
            var (readOk, readBytes) = await AtomicFileWriter
                .TryReadBoundedBytesSharedAsync(targetConfigPath, MaxConfigBytes, cancellationToken)
                .ConfigureAwait(false);
            if (!readOk)
            {
                return WinRackResult.Fail<StarshipPresetApplyResult>(
                    WinRackErrorCode.ValidationFailed,
                    $"Existing starship.toml exceeds the {MaxConfigBytes} byte safety limit.");
            }

            existingBytes = readBytes;
        }

        string? snapshotId = null;
        if (_changeJournal is not null)
        {
            var entry = new ChangeSnapshotEntry(
                SnapshotTargetKind.TextFile,
                targetConfigPath,
                RegistryKey: null,
                ValueName: null,
                ValueKind: null,
                ExistedBefore: existedBefore,
                PreviousContent: existingBytes is not null ? Encoding.UTF8.GetString(existingBytes) : null,
                PreviousHash: existingBytes is not null ? FileChangeJournal.ComputeSha256Hex(existingBytes) : null,
                PostChangeHash: FileChangeJournal.ComputeSha256Hex(newBytes));

            var snapResult = await _changeJournal.RecordSnapshotAsync(
                ChangeTrigger.TerminalConfig,
                $"Apply Starship preset '{normalizedPreset}'",
                [entry],
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (!snapResult.TryGetSuccess(out var snapshot))
            {
                snapResult.TryGetFailure(out var snapFailure);
                return WinRackResult.Fail<StarshipPresetApplyResult>(
                    snapFailure.Code,
                    snapFailure.Detail,
                    snapFailure.Parameters);
            }

            snapshotId = snapshot.SnapshotId;
        }

        try
        {
            var parentDir = Path.GetDirectoryName(targetConfigPath);
            if (!string.IsNullOrEmpty(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            await _atomicFileWriter.WriteAllBytesAsync(targetConfigPath, newBytes, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return WinRackResult.Fail<StarshipPresetApplyResult>(WinRackErrorCode.GeneralError, ex.Message);
        }

        await WriteAuditBestEffortAsync(normalizedPreset, AuditOutcome.Success, WinRackErrorCode.None)
            .ConfigureAwait(false);

        return WinRackResult.Ok(new StarshipPresetApplyResult(normalizedPreset, targetConfigPath, snapshotId));
    }

    /// <summary>
    /// Resolves and validates the local target path for <c>starship.toml</c>.
    /// </summary>
    /// <param name="safeConfigPath">Normalized local drive-rooted path when valid.</param>
    /// <returns><see langword="true"/> when a valid local path was resolved; otherwise, <see langword="false"/>.</returns>
    public bool TryResolveConfigPath(out string safeConfigPath)
    {
        var configured = _environmentReader("STARSHIP_CONFIG");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return LocalPathGuard.TryNormalizeLocalPath(configured, out safeConfigPath);
        }

        if (string.IsNullOrWhiteSpace(_userProfileDirectory))
        {
            safeConfigPath = string.Empty;
            return false;
        }

        var defaultPath = Path.Combine(_userProfileDirectory, ".config", "starship.toml");
        return LocalPathGuard.TryNormalizeLocalPath(defaultPath, out safeConfigPath);
    }

    private string? ResolveStarshipExecutable()
    {
        if (_starshipExecutableResolver is not null)
        {
            var custom = _starshipExecutableResolver();
            return LocalPathGuard.TryNormalizeLocalPath(custom, out var safeCustom) && File.Exists(safeCustom)
                ? safeCustom
                : null;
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

            var candidate = Path.Combine(safeDir, "starship.exe");
            if (LocalPathGuard.IsSafeLocalPath(candidate) && File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private async ValueTask WriteAuditBestEffortAsync(
        string presetName,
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
                    "terminal.starship.preset",
                    presetName,
                    outcome,
                    errorCode,
                    Detail: null),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Best-effort audit logging must not abort completed preset writes.
        }
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex PresetNameRegex();
}
