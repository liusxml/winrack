using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Security;
using System.Security.Principal;
using System.Text;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Interop;
using ChonkyBird.WinRack.Core.Foundation.Paths;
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
    private readonly Action<string, string> _hklmValueDeleter;
    private readonly Func<string, bool>? _defenderTargetValidator;

    /// <summary>
    /// Initializes a new <see cref="WindowsElevatedActionExecutor"/>.
    /// </summary>
    /// <param name="processRunner">Process runner used for <c>Add-MpPreference</c> execution.</param>
    /// <param name="hklmDwordWriter">Optional test hook overriding <c>HKLM</c> Registry <c>DWord</c> writes.</param>
    /// <param name="hklmValueDeleter">Optional test hook overriding <c>HKLM</c> Registry value deletions.</param>
    /// <param name="defenderTargetValidator">Optional validator restricting Defender exclusions to a confirmed Scoop root.</param>
    public WindowsElevatedActionExecutor(
        IProcessRunner processRunner,
        Action<string, string, int>? hklmDwordWriter = null,
        Action<string, string>? hklmValueDeleter = null,
        Func<string, bool>? defenderTargetValidator = null)
    {
        ArgumentNullException.ThrowIfNull(processRunner);

        _processRunner = processRunner;
        _hklmDwordWriter = hklmDwordWriter ?? WriteHklmDword;
        _hklmValueDeleter = hklmValueDeleter ?? DeleteHklmValue;
        _defenderTargetValidator = defenderTargetValidator;
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult> ExecuteActionAsync(
        ElevatedActionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var validationFailure = ElevationHelper.ValidateRequest(request, _defenderTargetValidator);
        if (validationFailure is not null)
        {
            return WinRackResult.Fail(validationFailure.Value.Code, validationFailure.Value.Detail);
        }

        switch (request.Kind)
        {
            case ElevatedActionKind.SetLongPaths:
                return request.DeleteValue
                    ? TryExecuteHklmMutation(() => _hklmValueDeleter(FileSystemSubKey, "LongPathsEnabled"))
                    : TryExecuteHklmMutation(() => _hklmDwordWriter(FileSystemSubKey, "LongPathsEnabled", request.Enabled == true ? 1 : 0));

            case ElevatedActionKind.SetDeveloperMode:
                return request.DeleteValue
                    ? TryExecuteHklmMutation(() => _hklmValueDeleter(AppModelUnlockSubKey, "AllowDevelopmentWithoutDevLicense"))
                    : TryExecuteHklmMutation(() => _hklmDwordWriter(AppModelUnlockSubKey, "AllowDevelopmentWithoutDevLicense", request.Enabled == true ? 1 : 0));

            case ElevatedActionKind.AddDefenderExclusion:
                var fullPath = Path.GetFullPath(request.TargetPath!);
                var systemDirectory = Environment.GetFolderPath(Environment.SpecialFolder.System);
                var systemPowerShellDirectory = Path.Combine(systemDirectory, "WindowsPowerShell", "v1.0");
                var systemPowerShellPath = Path.Combine(systemPowerShellDirectory, "powershell.exe");
                var systemModulesDirectory = Path.Combine(systemPowerShellDirectory, "Modules");
                var defenderManifestPath = Path.Combine(systemModulesDirectory, "Defender", "Defender.psd1");
                var processResult = await _processRunner.RunAsync(
                    new ProcessExecutionRequest
                    {
                        FilePath = systemPowerShellPath,
                        Arguments =
                        [
                            "-NoProfile",
                            "-NonInteractive",
                            "-Command",
                            "$ErrorActionPreference = 'Stop'; Microsoft.PowerShell.Core\\Import-Module -Name $env:WINRACK_DEFENDER_MODULE_PATH -Force; Defender\\Add-MpPreference -ExclusionPath $env:WINRACK_DEFENDER_EXCLUSION_PATH",
                        ],
                        Timeout = ProcessExecutionRequest.DefaultShortProbeTimeout,
                        UseFreshEnvironment = true,
                        AdditionalEnvironmentVariables = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["PSModulePath"] = systemModulesDirectory,
                            ["WINRACK_DEFENDER_MODULE_PATH"] = defenderManifestPath,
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

    private static WinRackResult TryExecuteHklmMutation(Action mutation)
    {
        try
        {
            mutation();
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

    private static void DeleteHklmValue(string subKey, string valueName)
    {
        using var key = Registry.LocalMachine.OpenSubKey(subKey, writable: true);
        key?.DeleteValue(valueName, throwOnMissingValue: false);
    }
}

/// <summary>
/// Manages host-side UAC elevation RPC and worker-side <c>--elevated-worker</c> sessions.
/// </summary>
public sealed class ElevationHelper : IElevationHelper
{
    private const int MaxWorkerDetailUtf8Bytes = 16_384;
    private static readonly TimeSpan WorkerExecutionHeadroom = TimeSpan.FromSeconds(5);
    private static readonly Environment.SpecialFolder[] BlockedSystemFolders =
    [
        Environment.SpecialFolder.Windows,
        Environment.SpecialFolder.System,
        Environment.SpecialFolder.ProgramFiles,
        Environment.SpecialFolder.ProgramFilesX86,
        Environment.SpecialFolder.CommonApplicationData,
    ];

    private readonly IElevatedWorkerLauncher _workerLauncher;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _ioTimeout;
    private readonly string? _workerExecutablePath;
    private readonly string? _explicitTokenDirectory;
    private readonly Func<string, bool>? _defenderTargetValidator;
    private readonly Func<SecurityIdentifier, string?>? _userTempDirectoryResolver;

    /// <summary>
    /// Initializes a new <see cref="ElevationHelper"/>.
    /// </summary>
    /// <param name="workerLauncher">Optional custom launcher for elevated worker sessions.</param>
    /// <param name="timeProvider">Optional time provider; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="ioTimeout">Optional pipe connect/frame timeout; defaults to <see cref="ElevatedPipeProtocol.DefaultIoTimeout"/>.</param>
    /// <param name="workerExecutablePath">Optional override for the worker executable path; defaults to <see cref="Environment.ProcessPath"/>.</param>
    /// <param name="tokenDirectory">
    /// Optional directory for <c>.tok</c> files; defaults to resolving <see cref="GetDefaultTokenDirectory"/> dynamically per request.
    /// Custom directories outside the default require a coordinated custom <paramref name="workerLauncher"/>.
    /// </param>
    /// <param name="defenderTargetValidator">Optional validator restricting Defender exclusions to a confirmed Scoop root.</param>
    /// <param name="userTempDirectoryResolver">Optional SID-to-temp-directory resolver seam used for tests.</param>
    public ElevationHelper(
        IElevatedWorkerLauncher? workerLauncher = null,
        TimeProvider? timeProvider = null,
        TimeSpan? ioTimeout = null,
        string? workerExecutablePath = null,
        string? tokenDirectory = null,
        Func<string, bool>? defenderTargetValidator = null,
        Func<SecurityIdentifier, string?>? userTempDirectoryResolver = null)
    {
        var effectiveTimeout = ioTimeout ?? ElevatedPipeProtocol.DefaultIoTimeout;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(effectiveTimeout, TimeSpan.Zero);

        var defaultTokenDirectory = GetDefaultTokenDirectory(userTempDirectoryResolver);
        string? explicitTokenDirectory = null;
        if (!string.IsNullOrWhiteSpace(tokenDirectory))
        {
            var fullCustom = Path.GetFullPath(tokenDirectory);
            if (workerLauncher is null && !PathsEqual(fullCustom, defaultTokenDirectory))
            {
                throw new ArgumentException(
                    @"A custom tokenDirectory outside the default %LOCALAPPDATA%\Temp directory requires a custom workerLauncher that coordinates the same expectedTokenDirectory with the worker.",
                    nameof(tokenDirectory));
            }

            if (workerLauncher is not null)
            {
                explicitTokenDirectory = fullCustom;
            }
        }

        _workerLauncher = workerLauncher ?? new ShellExecuteElevatedWorkerLauncher();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _ioTimeout = effectiveTimeout;
        _workerExecutablePath = workerExecutablePath;
        _explicitTokenDirectory = explicitTokenDirectory;
        _defenderTargetValidator = defenderTargetValidator;
        _userTempDirectoryResolver = userTempDirectoryResolver;
    }

    /// <summary>
    /// Returns the default one-time elevation token directory for the current host user (<c>%LOCALAPPDATA%\Temp</c>).
    /// </summary>
    /// <param name="userTempDirectoryResolver">Optional SID-to-temp-directory resolver seam.</param>
    /// <returns>Canonical path to the host user's token directory.</returns>
    public static string GetDefaultTokenDirectory(Func<SecurityIdentifier, string?>? userTempDirectoryResolver = null)
    {
        var resolver = userTempDirectoryResolver ?? ResolveUserTempDirectoryForSid;
        using var currentIdentity = WindowsIdentity.GetCurrent();
        var resolved = currentIdentity.User is { } currentUser ? resolver(currentUser) : null;
        return !string.IsNullOrWhiteSpace(resolved)
            ? Path.GetFullPath(resolved)
            : Path.GetFullPath(Path.GetTempPath());
    }

    /// <summary>
    /// Resolves the canonical <c>%LOCALAPPDATA%\Temp</c> directory for <paramref name="userSid"/> from Windows
    /// user-profile registry metadata so an Over-The-Shoulder elevated worker agrees with the host user's directory.
    /// </summary>
    /// <param name="userSid">Security identifier of the host account.</param>
    /// <returns>Canonical <c>Temp</c> directory path for <paramref name="userSid"/>, or <see langword="null"/> if no loaded profile exists.</returns>
    public static string? ResolveUserTempDirectoryForSid(SecurityIdentifier? userSid)
    {
        if (userSid is null)
        {
            return null;
        }

        string? profileImagePath;
        try
        {
            using var profileKey = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\{userSid.Value}");
            profileImagePath = profileKey?.GetValue("ProfileImagePath") as string;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(profileImagePath))
        {
            return null;
        }

        string? rawLocalAppData = null;
        try
        {
            using var shellFoldersKey = Registry.Users.OpenSubKey(
                $@"{userSid.Value}\Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders");
            rawLocalAppData = shellFoldersKey?.GetValue(
                "Local AppData",
                null,
                RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            // Fall back cleanly to the profile's default AppData\Local folder.
        }

        var localAppData = ResolveLocalAppDataPath(profileImagePath, rawLocalAppData);
        return Path.GetFullPath(Path.Combine(localAppData, "Temp"));
    }

    /// <summary>
    /// Performs strict pre-flight validation on an <see cref="ElevatedActionRequest"/> prior to invoking UAC or executing changes.
    /// </summary>
    /// <param name="request">Candidate action request.</param>
    /// <param name="defenderTargetValidator">Optional validator restricting Defender exclusions to a confirmed Scoop root.</param>
    /// <returns><see langword="null"/> when valid; otherwise a <see cref="WinRackFailure"/> with <see cref="WinRackErrorCode.ValidationFailed"/>.</returns>
    public static WinRackFailure? ValidateRequest(
        ElevatedActionRequest request,
        Func<string, bool>? defenderTargetValidator = null)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!Enum.IsDefined(request.Kind))
        {
            return new WinRackFailure(WinRackErrorCode.ValidationFailed, "Unknown elevated action kind.");
        }

        if (request.Kind is ElevatedActionKind.SetLongPaths or ElevatedActionKind.SetDeveloperMode)
        {
            if (request.DeleteValue)
            {
                return request.Enabled.HasValue
                    ? new WinRackFailure(WinRackErrorCode.ValidationFailed, $"Action '{request.Kind}' deletion cannot specify an Enabled flag.")
                    : null;
            }

            if (!request.Enabled.HasValue)
            {
                return new WinRackFailure(WinRackErrorCode.ValidationFailed, $"Action '{request.Kind}' requires an Enabled flag.");
            }

            return null;
        }

        if (request.DeleteValue)
        {
            return new WinRackFailure(WinRackErrorCode.ValidationFailed, "Defender exclusion does not support DeleteValue.");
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

        if (IsProtectedSystemDirectory(fullPath))
        {
            return new WinRackFailure(
                WinRackErrorCode.ValidationFailed,
                "Defender exclusion cannot target protected operating-system directories.");
        }

        if (!Directory.Exists(fullPath))
        {
            return new WinRackFailure(
                WinRackErrorCode.ValidationFailed,
                $"Defender exclusion target directory '{fullPath}' does not exist.");
        }

        if (defenderTargetValidator is not null && !defenderTargetValidator(fullPath))
        {
            return new WinRackFailure(
                WinRackErrorCode.ValidationFailed,
                $"Defender exclusion target '{fullPath}' was rejected by the Scoop root policy.");
        }

        return null;
    }

    private static bool IsProtectedSystemDirectory(string normalizedFullPath)
    {
        foreach (var folder in BlockedSystemFolders)
        {
            var rawFolder = Environment.GetFolderPath(folder);
            if (string.IsNullOrWhiteSpace(rawFolder))
            {
                continue;
            }

            var normalizedBlocked = Path.GetFullPath(rawFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(normalizedFullPath, normalizedBlocked, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (folder == Environment.SpecialFolder.Windows &&
                normalizedFullPath.StartsWith(normalizedBlocked + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<ElevatedActionResponse>> ExecuteAsync(
        ElevatedActionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var validationFailure = ValidateRequest(request, _defenderTargetValidator);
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

        if (cancellationToken.IsCancellationRequested)
        {
            return WinRackResult.Fail<ElevatedActionResponse>(
                WinRackErrorCode.Cancelled,
                "Elevation request was cancelled prior to launch.");
        }

        var activeTokenDirectory = _explicitTokenDirectory ?? GetDefaultTokenDirectory(_userTempDirectoryResolver);
        var tokenHex = ElevatedPipeProtocol.GenerateOneTimeTokenHex();
        var pipeName = $"winrack-uac-{Guid.NewGuid():N}";
        string? tokenFilePath = null;

        try
        {
            tokenFilePath = ElevatedPipeProtocol.WriteOneTimeTokenFile(activeTokenDirectory, tokenHex);
            await using var serverPipe = ElevatedPipeProtocol.CreateServerPipe(pipeName);

            if (cancellationToken.IsCancellationRequested)
            {
                return WinRackResult.Fail<ElevatedActionResponse>(
                    WinRackErrorCode.Cancelled,
                    "Elevation request was cancelled prior to UAC launch.");
            }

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

            var responseTimeout = _ioTimeout < TimeSpan.FromHours(1)
                ? _ioTimeout + WorkerExecutionHeadroom
                : _ioTimeout;

            return await ElevatedPipeProtocol.ReadFrameAsync(
                serverPipe,
                FoundationJsonContext.Default.ElevatedActionResponse,
                responseTimeout,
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
            ElevatedPipeProtocol.TryDeleteTokenFile(tokenFilePath, activeTokenDirectory);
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
    /// <param name="defenderTargetValidator">Optional validator restricting Defender exclusions to a confirmed Scoop root.</param>
    /// <param name="expectedTokenDirectory">Optional expected parent directory confining one-time token access.</param>
    /// <param name="userTempDirectoryResolver">Optional SID-to-temp-directory resolver seam used for tests.</param>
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
        Func<string, bool>? defenderTargetValidator = null,
        string? expectedTokenDirectory = null,
        Func<SecurityIdentifier, string?>? userTempDirectoryResolver = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(expectedParentPid);
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenFilePath);
        ArgumentNullException.ThrowIfNull(actionExecutor);

        var effectiveTimeout = ioTimeout ?? ElevatedPipeProtocol.DefaultIoTimeout;
        var effectiveTimeProvider = timeProvider ?? TimeProvider.System;
        NamedPipeClientStream? clientPipe = null;
        var resolvedTokenDirectory = string.IsNullOrWhiteSpace(expectedTokenDirectory)
            ? null
            : Path.GetFullPath(expectedTokenDirectory);

        try
        {
            if (!ElevatedPipeProtocol.IsLexicallyValidTokenFilePath(tokenFilePath, resolvedTokenDirectory))
            {
                return 1;
            }

            clientPipe = ElevatedPipeProtocol.CreateClientPipe(pipeName);
            using var connectTimeoutCts = new CancellationTokenSource(effectiveTimeout, effectiveTimeProvider);
            using var linkedConnectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, connectTimeoutCts.Token);

            await clientPipe.ConnectAsync(linkedConnectCts.Token).ConfigureAwait(false);

            if (!Win32NamedPipeInterop.TryGetServerProcessId(clientPipe.SafePipeHandle, out var serverPid) ||
                serverPid != expectedParentPid)
            {
                return 1;
            }

            resolvedTokenDirectory ??= ResolveExpectedTokenDirectoryForPipeOwner(clientPipe, userTempDirectoryResolver);
            if (string.IsNullOrWhiteSpace(resolvedTokenDirectory))
            {
                return 1;
            }

            var tokenRead = ElevatedPipeProtocol.ReadAndDeleteOneTimeTokenFile(tokenFilePath, resolvedTokenDirectory);
            if (!tokenRead.TryGetSuccess(out var tokenHex))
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
            var validationFailure = ValidateRequest(request, defenderTargetValidator);
            if (validationFailure is not null)
            {
                response = new ElevatedActionResponse(
                    Success: false,
                    ErrorCode: validationFailure.Value.Code,
                    Detail: TruncateResponseDetail(validationFailure.Value.Detail));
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
                        Detail: TruncateResponseDetail(failure.Detail));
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
            if (!string.IsNullOrWhiteSpace(resolvedTokenDirectory))
            {
                ElevatedPipeProtocol.TryDeleteTokenFile(tokenFilePath, resolvedTokenDirectory);
            }

            if (clientPipe is not null)
            {
                await clientPipe.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Determines whether the application command line requests headless <c>--elevated-worker</c> execution.
    /// </summary>
    /// <param name="args">Command-line arguments passed to <c>Main</c>.</param>
    /// <returns><see langword="true"/> when <c>--elevated-worker</c> is present; otherwise <see langword="false"/>.</returns>
    public static bool IsElevatedWorkerInvocation(string[]? args)
        => args is not null && Array.Exists(args, static arg => string.Equals(arg, "--elevated-worker", StringComparison.Ordinal));

    /// <summary>
    /// Parses CLI arguments for the headless <c>--elevated-worker</c> entry point.
    /// </summary>
    /// <param name="args">Process arguments.</param>
    /// <param name="pipeName">Parsed named pipe instance name.</param>
    /// <param name="parentPid">Parsed positive parent process ID.</param>
    /// <param name="tokenFilePath">Parsed restricted <c>.tok</c> file path.</param>
    /// <returns><see langword="true"/> if all required parameters parsed cleanly; otherwise <see langword="false"/>.</returns>
    public static bool TryParseElevatedWorkerArguments(
        string[]? args,
        out string pipeName,
        out int parentPid,
        out string tokenFilePath)
    {
        pipeName = string.Empty;
        parentPid = 0;
        tokenFilePath = string.Empty;

        if (args is null || args.Length == 0)
        {
            return false;
        }

        var hasWorkerFlag = false;
        var i = 0;
        while (i < args.Length)
        {
            var token = args[i];
            if (string.Equals(token, "--elevated-worker", StringComparison.Ordinal))
            {
                hasWorkerFlag = true;
                i++;
            }
            else if (string.Equals(token, "--pipe", StringComparison.Ordinal) && i + 1 < args.Length)
            {
                pipeName = args[i + 1];
                i += 2;
            }
            else if (string.Equals(token, "--parent-pid", StringComparison.Ordinal) &&
                     i + 1 < args.Length &&
                     int.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var parsedPid) &&
                     parsedPid > 0)
            {
                parentPid = parsedPid;
                i += 2;
            }
            else if (string.Equals(token, "--token-file", StringComparison.Ordinal) && i + 1 < args.Length)
            {
                tokenFilePath = args[i + 1];
                i += 2;
            }
            else
            {
                return false;
            }
        }

        return hasWorkerFlag &&
            !string.IsNullOrWhiteSpace(pipeName) &&
            parentPid > 0 &&
            !string.IsNullOrWhiteSpace(tokenFilePath);
    }

    /// <summary>
    /// Executes the headless <c>--elevated-worker</c> entry point before WinUI starts and returns its exit code.
    /// </summary>
    /// <param name="args">Raw CLI arguments passed to the elevated worker executable.</param>
    /// <param name="actionExecutor">Optional custom executor; defaults to <see cref="WindowsElevatedActionExecutor"/>.</param>
    /// <param name="exceptionRecorder">Optional crash recorder targeting <c>winrack-uac-*.log</c>.</param>
    /// <param name="expectedTokenDirectory">Optional expected parent directory confining one-time token files.</param>
    /// <param name="userTempDirectoryResolver">Optional SID-to-temp-directory resolver seam used for tests.</param>
    /// <returns><c>0</c> on success, <c>2</c> on malformed arguments, or <c>1</c> on session failure.</returns>
    public static int RunElevatedWorkerHost(
        string[]? args,
        IElevatedActionExecutor? actionExecutor = null,
        GlobalExceptionRecorder? exceptionRecorder = null,
        string? expectedTokenDirectory = null,
        Func<SecurityIdentifier, string?>? userTempDirectoryResolver = null)
    {
        var recorder = exceptionRecorder ?? new GlobalExceptionRecorder(
            new WinRackPathProvider(),
            ProcessRole.Uac,
            fallbackErrorWriter: Console.Error);

        try
        {
            if (!TryParseElevatedWorkerArguments(args, out var pipeName, out var parentPid, out var tokenFilePath))
            {
                return 2;
            }

            var executor = actionExecutor ?? new WindowsElevatedActionExecutor(
                new CliWrapProcessRunner(new Win32FreshEnvironmentProvider()));

            return RunWorkerSessionAsync(
                pipeName,
                parentPid,
                tokenFilePath,
                executor,
                recorder,
                expectedTokenDirectory: expectedTokenDirectory,
                userTempDirectoryResolver: userTempDirectoryResolver).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            recorder.RecordException(ex, "ElevatedWorker.Main");
            return 1;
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

    private static string ResolveLocalAppDataPath(string profileImagePath, string? rawLocalAppData)
    {
        if (!string.IsNullOrWhiteSpace(rawLocalAppData))
        {
            var candidate = rawLocalAppData.Replace("%USERPROFILE%", profileImagePath, StringComparison.OrdinalIgnoreCase);
            if (!candidate.Contains('%', StringComparison.Ordinal) && Path.IsPathFullyQualified(candidate))
            {
                return candidate;
            }
        }

        return Path.Combine(profileImagePath, "AppData", "Local");
    }

    private static string? ResolveExpectedTokenDirectoryForPipeOwner(
        PipeStream pipe,
        Func<SecurityIdentifier, string?>? userTempDirectoryResolver)
    {
        var ownerSid = ElevatedPipeProtocol.TryGetPipeOwnerSid(pipe);
        if (ownerSid is null)
        {
            return null;
        }

        var resolver = userTempDirectoryResolver ?? ResolveUserTempDirectoryForSid;
        var profileTempDir = resolver(ownerSid);
        if (!string.IsNullOrWhiteSpace(profileTempDir))
        {
            return Path.GetFullPath(profileTempDir);
        }

        using var currentIdentity = WindowsIdentity.GetCurrent();
        return currentIdentity.User is { } currentUserSid && ownerSid.Equals(currentUserSid)
            ? Path.GetFullPath(Path.GetTempPath())
            : null;
    }

    private static bool PathsEqual(string left, string right)
        => string.Equals(
            Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);

    private static string? TruncateResponseDetail(string? detail)
    {
        if (string.IsNullOrEmpty(detail))
        {
            return detail;
        }

        var redacted = SensitiveDataRedactor.Redact(detail);
        var byteCount = Encoding.UTF8.GetByteCount(redacted);
        if (byteCount <= MaxWorkerDetailUtf8Bytes)
        {
            return redacted;
        }

        var charLength = Math.Min(redacted.Length, MaxWorkerDetailUtf8Bytes);
        while (charLength > 0 && Encoding.UTF8.GetByteCount(redacted.AsSpan(0, charLength)) > MaxWorkerDetailUtf8Bytes)
        {
            var overflowBytes = Encoding.UTF8.GetByteCount(redacted.AsSpan(0, charLength)) - MaxWorkerDetailUtf8Bytes;
            var stepBack = Math.Max(1, overflowBytes / 3);
            charLength = Math.Max(0, charLength - stepBack);
        }

        if (charLength > 0 && char.IsHighSurrogate(redacted[charLength - 1]))
        {
            charLength--;
        }

        return redacted[..charLength];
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
                    Detail: TruncateResponseDetail(exception.Message)),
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

        var kind = string.Equals(entry.ValueName, "LongPathsEnabled", StringComparison.OrdinalIgnoreCase)
            ? ElevatedActionKind.SetLongPaths
            : ElevatedActionKind.SetDeveloperMode;

        if (!entry.ExistedBefore)
        {
            return WinRackResult.Ok(new ElevatedActionRequest(kind, DeleteValue: true));
        }

        if (!string.IsNullOrEmpty(entry.ValueKind) &&
            !string.Equals(entry.ValueKind, nameof(RegistryValueKind.DWord), StringComparison.OrdinalIgnoreCase))
        {
            return WinRackResult.Fail<ElevatedActionRequest>(
                WinRackErrorCode.ValidationFailed,
                $"HKLM rollback value kind '{entry.ValueKind}' is unsupported; only DWord values can be restored.");
        }

        bool enabled;
        if (int.TryParse(entry.PreviousContent, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numericValue) &&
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

        return WinRackResult.Ok(new ElevatedActionRequest(kind, Enabled: enabled));
    }
}
