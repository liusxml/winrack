using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Security;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Interop;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using Microsoft.Win32;

namespace ChonkyBird.WinRack.Core.Foundation.Elevation;

/// <summary>
/// Parameters used by <see cref="IElevatedWorkerLauncher"/> to launch the elevated worker host.
/// </summary>
/// <param name="WorkerExecutablePath">Path to <c>WinRack.App.exe</c> or host executable.</param>
/// <param name="PipeName">Restricted-ACL named pipe instance name.</param>
/// <param name="ParentProcessId">Non-elevated host process ID.</param>
/// <param name="TokenFilePath">Path to the restricted <c>.tok</c> file containing the one-time token.</param>
public sealed record ElevatedWorkerLaunchParameters(
    string WorkerExecutablePath,
    string PipeName,
    int ParentProcessId,
    string TokenFilePath);

/// <summary>
/// Launches the elevated <c>--elevated-worker</c> session and returns its operating-system PID.
/// </summary>
public interface IElevatedWorkerLauncher
{
    /// <summary>
    /// Starts the elevated worker process using Shell UAC elevation (<c>Verb = "runas"</c>).
    /// </summary>
    /// <param name="parameters">Launch arguments containing pipe name, parent PID, and token file path.</param>
    /// <returns>The launched elevated worker PID or a structured failure (<see cref="WinRackErrorCode.ElevationDenied"/> on UAC cancel).</returns>
    WinRackResult<int> LaunchWorker(ElevatedWorkerLaunchParameters parameters);
}

/// <summary>
/// Executes validated <see cref="ElevatedActionRequest"/> commands inside the elevated worker session.
/// </summary>
public interface IElevatedActionExecutor
{
    /// <summary>
    /// Applies a single allowlisted elevated system action.
    /// </summary>
    /// <param name="request">Validated elevated action request.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Success or structured error.</returns>
    ValueTask<WinRackResult> ExecuteActionAsync(
        ElevatedActionRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Orchestrates restricted-ACL UAC worker elevation from the non-elevated host.
/// </summary>
public interface IElevationHelper
{
    /// <summary>
    /// Executes an allowlisted elevated system action via a temporary single-action UAC worker session.
    /// </summary>
    /// <param name="request">Elevated action request.</param>
    /// <param name="cancellationToken">Caller cancellation token.</param>
    /// <returns>Worker execution response or structured failure.</returns>
    ValueTask<WinRackResult<ElevatedActionResponse>> ExecuteAsync(
        ElevatedActionRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Default UAC launcher invoking <see cref="Process.Start(ProcessStartInfo)"/> with <c>Verb = "runas"</c> and <c>UseShellExecute = true</c>.
/// </summary>
public sealed class ShellExecuteElevatedWorkerLauncher : IElevatedWorkerLauncher
{
    private const int ErrorCancelledWin32 = 1223;

    /// <summary>
    /// Builds the <see cref="ProcessStartInfo"/> used to invoke the elevated worker without secrets on CLI arguments.
    /// </summary>
    /// <param name="parameters">Worker launch parameters.</param>
    /// <returns>Configured <see cref="ProcessStartInfo"/>.</returns>
    public static ProcessStartInfo BuildStartInfo(ElevatedWorkerLaunchParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentException.ThrowIfNullOrWhiteSpace(parameters.WorkerExecutablePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(parameters.PipeName);
        ArgumentException.ThrowIfNullOrWhiteSpace(parameters.TokenFilePath);

        var startInfo = new ProcessStartInfo
        {
            FileName = parameters.WorkerExecutablePath,
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(parameters.WorkerExecutablePath)) ?? AppContext.BaseDirectory,
        };

        startInfo.ArgumentList.Add("--elevated-worker");
        startInfo.ArgumentList.Add("--pipe");
        startInfo.ArgumentList.Add(parameters.PipeName);
        startInfo.ArgumentList.Add("--parent-pid");
        startInfo.ArgumentList.Add(parameters.ParentProcessId.ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("--token-file");
        startInfo.ArgumentList.Add(parameters.TokenFilePath);

        return startInfo;
    }

    /// <summary>
    /// Maps a <see cref="Win32Exception"/> thrown during UAC launch into a canonical <see cref="WinRackResult{T}"/> failure.
    /// </summary>
    /// <param name="exception">Thrown <see cref="Win32Exception"/>.</param>
    /// <returns><see cref="WinRackErrorCode.ElevationDenied"/> for Win32 error <c>1223</c>; otherwise <see cref="WinRackErrorCode.GeneralError"/>.</returns>
    public static WinRackResult<int> MapWin32Exception(Win32Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        var code = exception.NativeErrorCode == ErrorCancelledWin32
            ? WinRackErrorCode.ElevationDenied
            : WinRackErrorCode.GeneralError;
        return WinRackResult.Fail<int>(code, SensitiveDataRedactor.Redact(exception.Message));
    }

    /// <inheritdoc />
    public WinRackResult<int> LaunchWorker(ElevatedWorkerLaunchParameters parameters)
    {
        try
        {
            var startInfo = BuildStartInfo(parameters);
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return WinRackResult.Fail<int>(
                    WinRackErrorCode.GeneralError,
                    "ShellExecute failed to return a handle for the elevated worker process.");
            }

            return WinRackResult.Ok(process.Id);
        }
        catch (Win32Exception ex)
        {
            return MapWin32Exception(ex);
        }
        catch (Exception ex) when (ex is InvalidOperationException or FileNotFoundException)
        {
            return WinRackResult.Fail<int>(
                WinRackErrorCode.GeneralError,
                SensitiveDataRedactor.Redact(ex.Message));
        }
    }
}

/// <summary>
/// Default elevated action executor updating allowlisted <c>HKLM</c> switches or registering Windows Defender exclusions.
/// </summary>
public sealed class WindowsElevatedActionExecutor : IElevatedActionExecutor
{
    private const string FileSystemSubKey = @"SYSTEM\CurrentControlSet\Control\FileSystem";
    private const string AppModelUnlockSubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock";

    private readonly IProcessRunner _processRunner;
    private readonly Action<string, string, int> _hklmDwordWriter;

    /// <summary>
    /// Initializes a new <see cref="WindowsElevatedActionExecutor"/>.
    /// </summary>
    /// <param name="processRunner">Process runner used for <c>Add-MpPreference</c> execution.</param>
    /// <param name="hklmDwordWriter">Optional test hook overriding <c>HKLM</c> Registry <c>DWord</c> writes.</param>
    public WindowsElevatedActionExecutor(
        IProcessRunner processRunner,
        Action<string, string, int>? hklmDwordWriter = null)
    {
        ArgumentNullException.ThrowIfNull(processRunner);

        _processRunner = processRunner;
        _hklmDwordWriter = hklmDwordWriter ?? WriteHklmDword;
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult> ExecuteActionAsync(
        ElevatedActionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var validationFailure = ElevationHelper.ValidateRequest(request);
        if (validationFailure is not null)
        {
            return WinRackResult.Fail(validationFailure.Value.Code, validationFailure.Value.Detail);
        }

        switch (request.Kind)
        {
            case ElevatedActionKind.SetLongPaths:
                return TryWriteDword(FileSystemSubKey, "LongPathsEnabled", request.Enabled == true ? 1 : 0);

            case ElevatedActionKind.SetDeveloperMode:
                return TryWriteDword(AppModelUnlockSubKey, "AllowDevelopmentWithoutDevLicense", request.Enabled == true ? 1 : 0);

            case ElevatedActionKind.AddDefenderExclusion:
                var fullPath = Path.GetFullPath(request.TargetPath!);
                var processResult = await _processRunner.RunAsync(
                    new ProcessExecutionRequest
                    {
                        FilePath = "powershell.exe",
                        Arguments =
                        [
                            "-NoProfile",
                            "-NonInteractive",
                            "-Command",
                            "Add-MpPreference -ExclusionPath $env:WINRACK_DEFENDER_EXCLUSION_PATH",
                        ],
                        UseFreshEnvironment = true,
                        AdditionalEnvironmentVariables = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["WINRACK_DEFENDER_EXCLUSION_PATH"] = fullPath,
                        },
                    },
                    cancellationToken).ConfigureAwait(false);

                if (!processResult.TryGetSuccess(out var execution))
                {
                    processResult.TryGetFailure(out var failure);
                    return WinRackResult.Fail(failure.Code, failure.Detail, failure.Parameters);
                }

                if (execution.ExitCode != 0)
                {
                    var detail = string.IsNullOrWhiteSpace(execution.StandardError)
                        ? execution.StandardOutput
                        : execution.StandardError;
                    return WinRackResult.Fail(
                        WinRackErrorCode.GeneralError,
                        $"Add-MpPreference exited with code {execution.ExitCode}: {SensitiveDataRedactor.Redact(detail)}");
                }

                return WinRackResult.Ok();

            default:
                return WinRackResult.Fail(WinRackErrorCode.ValidationFailed, "Unsupported elevated action kind.");
        }
    }

    private WinRackResult TryWriteDword(string subKey, string valueName, int value)
    {
        try
        {
            _hklmDwordWriter(subKey, valueName, value);
            return WinRackResult.Ok();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException)
        {
            var code = ex is UnauthorizedAccessException or SecurityException
                ? WinRackErrorCode.ElevationDenied
                : WinRackErrorCode.GeneralError;
            return WinRackResult.Fail(code, SensitiveDataRedactor.Redact(ex.Message));
        }
    }

    private static void WriteHklmDword(string subKey, string valueName, int value)
    {
        using var key = Registry.LocalMachine.CreateSubKey(subKey, writable: true)
            ?? throw new IOException($"Failed to open or create HKLM\\{subKey}.");
        key.SetValue(valueName, value, RegistryValueKind.DWord);
    }
}

/// <summary>
/// Manages host-side UAC elevation RPC and worker-side <c>--elevated-worker</c> sessions.
/// </summary>
public sealed class ElevationHelper : IElevationHelper
{
    private readonly IElevatedWorkerLauncher _workerLauncher;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _ioTimeout;
    private readonly string? _workerExecutablePath;
    private readonly string _tokenDirectory;

    /// <summary>
    /// Initializes a new <see cref="ElevationHelper"/>.
    /// </summary>
    /// <param name="workerLauncher">Optional custom launcher for elevated worker sessions.</param>
    /// <param name="timeProvider">Optional time provider; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="ioTimeout">Optional pipe connect/frame timeout; defaults to <see cref="ElevatedPipeProtocol.DefaultIoTimeout"/>.</param>
    /// <param name="workerExecutablePath">Optional override for the worker executable path; defaults to <see cref="Environment.ProcessPath"/>.</param>
    /// <param name="tokenDirectory">Optional directory for <c>.tok</c> files; defaults to <see cref="Path.GetTempPath"/>.</param>
    public ElevationHelper(
        IElevatedWorkerLauncher? workerLauncher = null,
        TimeProvider? timeProvider = null,
        TimeSpan? ioTimeout = null,
        string? workerExecutablePath = null,
        string? tokenDirectory = null)
    {
        var effectiveTimeout = ioTimeout ?? ElevatedPipeProtocol.DefaultIoTimeout;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(effectiveTimeout, TimeSpan.Zero);

        _workerLauncher = workerLauncher ?? new ShellExecuteElevatedWorkerLauncher();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _ioTimeout = effectiveTimeout;
        _workerExecutablePath = workerExecutablePath;
        _tokenDirectory = string.IsNullOrWhiteSpace(tokenDirectory)
            ? Path.GetTempPath()
            : Path.GetFullPath(tokenDirectory);
    }

    /// <summary>
    /// Performs strict pre-flight validation on an <see cref="ElevatedActionRequest"/> prior to invoking UAC or executing changes.
    /// </summary>
    /// <param name="request">Candidate action request.</param>
    /// <returns><see langword="null"/> when valid; otherwise a <see cref="WinRackFailure"/> with <see cref="WinRackErrorCode.ValidationFailed"/>.</returns>
    public static WinRackFailure? ValidateRequest(ElevatedActionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!Enum.IsDefined(request.Kind))
        {
            return new WinRackFailure(WinRackErrorCode.ValidationFailed, "Unknown elevated action kind.");
        }

        if (request.Kind is ElevatedActionKind.SetLongPaths or ElevatedActionKind.SetDeveloperMode)
        {
            if (!request.Enabled.HasValue)
            {
                return new WinRackFailure(WinRackErrorCode.ValidationFailed, $"Action '{request.Kind}' requires an Enabled flag.");
            }

            return null;
        }

        if (string.IsNullOrWhiteSpace(request.TargetPath))
        {
            return new WinRackFailure(WinRackErrorCode.ValidationFailed, "Defender exclusion requires a target directory path.");
        }

        var rawPath = request.TargetPath.Trim();
        if (rawPath.StartsWith(@"\\", StringComparison.Ordinal) ||
            rawPath.StartsWith("//", StringComparison.Ordinal) ||
            !Path.IsPathFullyQualified(rawPath))
        {
            return new WinRackFailure(
                WinRackErrorCode.ValidationFailed,
                "Defender exclusion path must be a fully qualified local directory path.");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(rawPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new WinRackFailure(WinRackErrorCode.ValidationFailed, ex.Message);
        }

        var root = Path.GetPathRoot(fullPath)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrEmpty(fullPath) || string.Equals(fullPath, root, StringComparison.OrdinalIgnoreCase))
        {
            return new WinRackFailure(WinRackErrorCode.ValidationFailed, "Defender exclusion cannot target a drive root.");
        }

        if (!Directory.Exists(fullPath))
        {
            return new WinRackFailure(
                WinRackErrorCode.ValidationFailed,
                $"Defender exclusion target directory '{fullPath}' does not exist.");
        }

        return null;
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<ElevatedActionResponse>> ExecuteAsync(
        ElevatedActionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var validationFailure = ValidateRequest(request);
        if (validationFailure is not null)
        {
            return WinRackResult.Fail<ElevatedActionResponse>(validationFailure.Value.Code, validationFailure.Value.Detail);
        }

        var workerExe = ResolveWorkerExecutablePath();
        if (string.IsNullOrWhiteSpace(workerExe))
        {
            return WinRackResult.Fail<ElevatedActionResponse>(
                WinRackErrorCode.GeneralError,
                "Unable to resolve WinRack worker executable path.");
        }

        var tokenHex = ElevatedPipeProtocol.GenerateOneTimeTokenHex();
        var pipeName = $"winrack-uac-{Guid.NewGuid():N}";
        string? tokenFilePath = null;

        try
        {
            tokenFilePath = ElevatedPipeProtocol.WriteOneTimeTokenFile(_tokenDirectory, tokenHex);
            await using var serverPipe = ElevatedPipeProtocol.CreateServerPipe(pipeName);

            var launchResult = _workerLauncher.LaunchWorker(new ElevatedWorkerLaunchParameters(
                workerExe,
                pipeName,
                Environment.ProcessId,
                tokenFilePath));

            if (!launchResult.TryGetSuccess(out var expectedWorkerPid))
            {
                launchResult.TryGetFailure(out var launchFailure);
                return WinRackResult.Fail<ElevatedActionResponse>(
                    launchFailure.Code,
                    launchFailure.Detail,
                    launchFailure.Parameters);
            }

            using var connectTimeoutCts = new CancellationTokenSource(_ioTimeout, _timeProvider);
            using var linkedConnectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, connectTimeoutCts.Token);

            try
            {
                await serverPipe.WaitForConnectionAsync(linkedConnectCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return cancellationToken.IsCancellationRequested
                    ? WinRackResult.Fail<ElevatedActionResponse>(WinRackErrorCode.Cancelled, "Elevated pipe wait was cancelled.")
                    : WinRackResult.Fail<ElevatedActionResponse>(WinRackErrorCode.ProcessTimeout, "Timed out waiting for elevated worker connection.");
            }

            if (!Win32NamedPipeInterop.TryGetClientProcessId(serverPipe.SafePipeHandle, out var actualClientPid) ||
                actualClientPid != expectedWorkerPid)
            {
                return WinRackResult.Fail<ElevatedActionResponse>(
                    WinRackErrorCode.ElevationDenied,
                    $"Named pipe peer PID verification failed (expected {expectedWorkerPid}, observed {actualClientPid}).");
            }

            var handshakeResult = await ElevatedPipeProtocol.ReadFrameAsync(
                serverPipe,
                FoundationJsonContext.Default.ElevatedHandshakeFrame,
                _ioTimeout,
                _timeProvider,
                cancellationToken).ConfigureAwait(false);

            if (!handshakeResult.TryGetSuccess(out var handshake))
            {
                handshakeResult.TryGetFailure(out var hsFailure);
                return WinRackResult.Fail<ElevatedActionResponse>(
                    hsFailure.Code,
                    hsFailure.Detail,
                    hsFailure.Parameters);
            }

            if (handshake.WorkerPid != expectedWorkerPid ||
                !ElevatedPipeProtocol.FixedTimeEqualsTokenHex(tokenHex, handshake.TokenHex))
            {
                return WinRackResult.Fail<ElevatedActionResponse>(
                    WinRackErrorCode.ElevationDenied,
                    "Elevated worker handshake token or PID validation failed.");
            }

            var sendRequestResult = await ElevatedPipeProtocol.WriteFrameAsync(
                serverPipe,
                request,
                FoundationJsonContext.Default.ElevatedActionRequest,
                _ioTimeout,
                _timeProvider,
                cancellationToken).ConfigureAwait(false);

            if (sendRequestResult.TryGetFailure(out var sendFailure))
            {
                return WinRackResult.Fail<ElevatedActionResponse>(
                    sendFailure.Code,
                    sendFailure.Detail,
                    sendFailure.Parameters);
            }

            return await ElevatedPipeProtocol.ReadFrameAsync(
                serverPipe,
                FoundationJsonContext.Default.ElevatedActionResponse,
                _ioTimeout,
                _timeProvider,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return WinRackResult.Fail<ElevatedActionResponse>(
                WinRackErrorCode.GeneralError,
                SensitiveDataRedactor.Redact(ex.Message));
        }
        finally
        {
            ElevatedPipeProtocol.TryDeleteTokenFile(tokenFilePath);
        }
    }

    /// <summary>
    /// Executes the elevated <c>--elevated-worker</c> session: reads and immediately deletes the <c>.tok</c> file,
    /// verifies the pipe server PID via <see cref="Win32NamedPipeInterop.TryGetServerProcessId"/>, authenticates with
    /// the host, executes a single allowlisted request, and replies over the pipe.
    /// </summary>
    /// <param name="pipeName">Pipe name passed via <c>--pipe</c>.</param>
    /// <param name="expectedParentPid">Host PID passed via <c>--parent-pid</c>.</param>
    /// <param name="tokenFilePath">Restricted <c>.tok</c> path passed via <c>--token-file</c>.</param>
    /// <param name="actionExecutor">Executor performing the privileged operation.</param>
    /// <param name="exceptionRecorder">Optional exception recorder targeting <c>winrack-uac-*.log</c>.</param>
    /// <param name="ioTimeout">Optional I/O timeout; defaults to <see cref="ElevatedPipeProtocol.DefaultIoTimeout"/>.</param>
    /// <param name="timeProvider">Optional time provider; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><c>0</c> if the action executed successfully; <c>1</c> otherwise.</returns>
    public static async Task<int> RunWorkerSessionAsync(
        string pipeName,
        int expectedParentPid,
        string tokenFilePath,
        IElevatedActionExecutor actionExecutor,
        GlobalExceptionRecorder? exceptionRecorder = null,
        TimeSpan? ioTimeout = null,
        TimeProvider? timeProvider = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(expectedParentPid);
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenFilePath);
        ArgumentNullException.ThrowIfNull(actionExecutor);

        var effectiveTimeout = ioTimeout ?? ElevatedPipeProtocol.DefaultIoTimeout;
        var effectiveTimeProvider = timeProvider ?? TimeProvider.System;
        NamedPipeClientStream? clientPipe = null;

        try
        {
            var tokenRead = ElevatedPipeProtocol.ReadAndDeleteOneTimeTokenFile(tokenFilePath);
            if (!tokenRead.TryGetSuccess(out var tokenHex))
            {
                return 1;
            }

            clientPipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            using var connectTimeoutCts = new CancellationTokenSource(effectiveTimeout, effectiveTimeProvider);
            using var linkedConnectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, connectTimeoutCts.Token);

            await clientPipe.ConnectAsync(linkedConnectCts.Token).ConfigureAwait(false);

            if (!Win32NamedPipeInterop.TryGetServerProcessId(clientPipe.SafePipeHandle, out var serverPid) ||
                serverPid != expectedParentPid)
            {
                return 1;
            }

            var sendHandshake = await ElevatedPipeProtocol.WriteFrameAsync(
                clientPipe,
                new ElevatedHandshakeFrame(tokenHex, Environment.ProcessId),
                FoundationJsonContext.Default.ElevatedHandshakeFrame,
                effectiveTimeout,
                effectiveTimeProvider,
                cancellationToken).ConfigureAwait(false);
            if (sendHandshake.IsFailure)
            {
                return 1;
            }

            var requestResult = await ElevatedPipeProtocol.ReadFrameAsync(
                clientPipe,
                FoundationJsonContext.Default.ElevatedActionRequest,
                effectiveTimeout,
                effectiveTimeProvider,
                cancellationToken).ConfigureAwait(false);
            if (!requestResult.TryGetSuccess(out var request))
            {
                return 1;
            }

            ElevatedActionResponse response;
            var validationFailure = ValidateRequest(request);
            if (validationFailure is not null)
            {
                response = new ElevatedActionResponse(
                    Success: false,
                    ErrorCode: validationFailure.Value.Code,
                    Detail: validationFailure.Value.Detail);
            }
            else
            {
                var actionResult = await actionExecutor.ExecuteActionAsync(request, cancellationToken).ConfigureAwait(false);
                if (actionResult.IsSuccess)
                {
                    response = new ElevatedActionResponse(Success: true);
                }
                else
                {
                    actionResult.TryGetFailure(out var failure);
                    response = new ElevatedActionResponse(
                        Success: false,
                        ErrorCode: failure.Code,
                        Detail: failure.Detail);
                }
            }

            var writeResponse = await ElevatedPipeProtocol.WriteFrameAsync(
                clientPipe,
                response,
                FoundationJsonContext.Default.ElevatedActionResponse,
                effectiveTimeout,
                effectiveTimeProvider,
                cancellationToken).ConfigureAwait(false);

            return writeResponse.IsSuccess && response.Success ? 0 : 1;
        }
        catch (Exception ex)
        {
            exceptionRecorder?.RecordException(ex, "ElevatedWorker.RunWorkerSessionAsync");
            if (clientPipe is { IsConnected: true })
            {
                await TrySendWorkerErrorResponseAsync(clientPipe, ex, effectiveTimeout, effectiveTimeProvider).ConfigureAwait(false);
            }

            return 1;
        }
        finally
        {
            ElevatedPipeProtocol.TryDeleteTokenFile(tokenFilePath);
            if (clientPipe is not null)
            {
                await clientPipe.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private string? ResolveWorkerExecutablePath()
    {
        if (!string.IsNullOrWhiteSpace(_workerExecutablePath))
        {
            return _workerExecutablePath;
        }

        return Environment.ProcessPath;
    }

    private static async Task TrySendWorkerErrorResponseAsync(
        NamedPipeClientStream clientPipe,
        Exception exception,
        TimeSpan timeout,
        TimeProvider timeProvider)
    {
        try
        {
            await ElevatedPipeProtocol.WriteFrameAsync(
                clientPipe,
                new ElevatedActionResponse(
                    Success: false,
                    ErrorCode: WinRackErrorCode.GeneralError,
                    Detail: SensitiveDataRedactor.Redact(exception.Message)),
                FoundationJsonContext.Default.ElevatedActionResponse,
                timeout,
                timeProvider,
                CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Ignore secondary write failures during top-level exception shutdown.
        }
    }
}

/// <summary>
/// Routes allowlisted <c>HKLM</c> registry snapshot rollbacks (<c>LongPathsEnabled</c> and
/// <c>AllowDevelopmentWithoutDevLicense</c>) through <see cref="IElevationHelper"/>.
/// </summary>
public sealed class ElevatedHklmRegistryRollbackHandler : IHklmRegistryRollbackHandler
{
    private readonly IElevationHelper _elevationHelper;

    /// <summary>
    /// Initializes a new <see cref="ElevatedHklmRegistryRollbackHandler"/>.
    /// </summary>
    /// <param name="elevationHelper">Host UAC elevation helper.</param>
    public ElevatedHklmRegistryRollbackHandler(IElevationHelper elevationHelper)
    {
        ArgumentNullException.ThrowIfNull(elevationHelper);
        _elevationHelper = elevationHelper;
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult> ApplyHklmRollbackAsync(
        ChangeSnapshotEntry entry,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);

        var requestResult = TryBuildElevationRequest(entry);
        if (!requestResult.TryGetSuccess(out var request))
        {
            requestResult.TryGetFailure(out var buildFailure);
            return WinRackResult.Fail(buildFailure.Code, buildFailure.Detail, buildFailure.Parameters);
        }

        var executeResult = await _elevationHelper.ExecuteAsync(request, cancellationToken).ConfigureAwait(false);
        if (!executeResult.TryGetSuccess(out var response))
        {
            executeResult.TryGetFailure(out var execFailure);
            return WinRackResult.Fail(execFailure.Code, execFailure.Detail, execFailure.Parameters);
        }

        if (!response.Success)
        {
            var code = response.ErrorCode == WinRackErrorCode.None
                ? WinRackErrorCode.GeneralError
                : response.ErrorCode;
            return WinRackResult.Fail(code, response.Detail);
        }

        return WinRackResult.Ok();
    }

    private static WinRackResult<ElevatedActionRequest> TryBuildElevationRequest(ChangeSnapshotEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.RegistryKey) || string.IsNullOrWhiteSpace(entry.ValueName))
        {
            return WinRackResult.Fail<ElevatedActionRequest>(
                WinRackErrorCode.ValidationFailed,
                "HKLM rollback entry requires RegistryKey and ValueName.");
        }

        var normalizedKey = entry.RegistryKey.Replace('/', '\\').Trim();
        string subKey;
        if (normalizedKey.StartsWith(@"HKLM\", StringComparison.OrdinalIgnoreCase))
        {
            subKey = normalizedKey[5..].Trim('\\');
        }
        else if (normalizedKey.StartsWith(@"HKEY_LOCAL_MACHINE\", StringComparison.OrdinalIgnoreCase))
        {
            subKey = normalizedKey[19..].Trim('\\');
        }
        else
        {
            return WinRackResult.Fail<ElevatedActionRequest>(
                WinRackErrorCode.ValidationFailed,
                "Rollback entry is not scoped to HKEY_LOCAL_MACHINE.");
        }

        if (!FileChangeJournal.IsAllowedHklmTarget(subKey, entry.ValueName))
        {
            return WinRackResult.Fail<ElevatedActionRequest>(
                WinRackErrorCode.ValidationFailed,
                $"HKLM target '{subKey}\\{entry.ValueName}' is not in the UAC rollback allowlist.");
        }

        bool enabled;
        if (!entry.ExistedBefore)
        {
            enabled = false;
        }
        else if (int.TryParse(entry.PreviousContent, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numericValue) &&
                 numericValue is 0 or 1)
        {
            enabled = numericValue == 1;
        }
        else
        {
            return WinRackResult.Fail<ElevatedActionRequest>(
                WinRackErrorCode.ValidationFailed,
                $"HKLM rollback value '{entry.PreviousContent}' must be 0 or 1.");
        }

        var kind = string.Equals(entry.ValueName, "LongPathsEnabled", StringComparison.OrdinalIgnoreCase)
            ? ElevatedActionKind.SetLongPaths
            : ElevatedActionKind.SetDeveloperMode;

        return WinRackResult.Ok(new ElevatedActionRequest(kind, Enabled: enabled));
    }
}
