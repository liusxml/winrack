using System.Globalization;
using ChonkyBird.WinRack.Core.Foundation.Errors;

namespace ChonkyBird.WinRack.Cli.Output;

/// <summary>
/// Describes the current holder of a contended cross-process domain lock for <see cref="CliErrorPayload"/>.
/// </summary>
/// <param name="Domain">Lock domain token (for example, <c>settings</c> or <c>scoop</c>).</param>
/// <param name="Pid">Process ID holding the lock, when known.</param>
/// <param name="Role">Process role holding the lock (<c>gui</c> or <c>cli</c>).</param>
/// <param name="Operation">Operation description recorded in the lease.</param>
/// <param name="AcquiredAtUtc">ISO-8601 UTC timestamp when the lock was acquired.</param>
public sealed record CliLockHolderInfo(
    string? Domain,
    int? Pid,
    string? Role,
    string? Operation,
    string? AcquiredAtUtc)
{
    /// <summary>
    /// Builds a <see cref="CliLockHolderInfo"/> from <see cref="WinRackFailure.Parameters"/> if lock metadata is present.
    /// </summary>
    /// <param name="parameters">Optional failure metadata dictionary.</param>
    /// <returns>Populated <see cref="CliLockHolderInfo"/> or <see langword="null"/> when no holder metadata exists.</returns>
    public static CliLockHolderInfo? FromFailureParameters(IReadOnlyDictionary<string, string>? parameters)
    {
        if (parameters is null || parameters.Count == 0)
        {
            return null;
        }

        parameters.TryGetValue("domain", out var domain);
        parameters.TryGetValue("holderRole", out var role);
        parameters.TryGetValue("holderOperation", out var operation);
        parameters.TryGetValue("holderAcquiredAtUtc", out var acquiredAtUtc);

        int? pid = null;
        if (parameters.TryGetValue("holderPid", out var rawPid) &&
            int.TryParse(rawPid, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPid))
        {
            pid = parsedPid;
        }

        if (domain is null && pid is null && role is null && operation is null && acquiredAtUtc is null)
        {
            return null;
        }

        return new CliLockHolderInfo(domain, pid, role, operation, acquiredAtUtc);
    }
}

/// <summary>
/// Machine-readable error payload serialized in failed CLI <c>--json</c> responses.
/// </summary>
/// <param name="Code">Canonical uppercase snake-case error code.</param>
/// <param name="Message">Localized error message with optional diagnostic detail.</param>
/// <param name="LockHolder">Optional lock holder metadata populated on <see cref="WinRackErrorCode.LockBusy"/>.</param>
public sealed record CliErrorPayload(
    WinRackErrorCode Code,
    string Message,
    CliLockHolderInfo? LockHolder = null);

/// <summary>
/// Top-level JSON envelope emitted by successful <c>winrack &lt;command&gt; --json</c> invocations.
/// </summary>
/// <typeparam name="TData">Strongly typed command payload DTO.</typeparam>
/// <param name="SchemaVersion">CLI JSON contract schema version (<c>1</c>).</param>
/// <param name="Ok"><see langword="true"/> on success; otherwise <see langword="false"/>.</param>
/// <param name="Command">Executed command token.</param>
/// <param name="Data">Command payload object or <see langword="null"/>.</param>
/// <param name="Error">Error payload or <see langword="null"/> on success.</param>
/// <param name="Truncated">Whether any output payload fields were truncated to fit token budgets.</param>
public sealed record CliJsonEnvelope<TData>(
    int SchemaVersion,
    bool Ok,
    string Command,
    TData? Data,
    CliErrorPayload? Error,
    bool Truncated);

/// <summary>
/// Top-level JSON envelope emitted when a CLI invocation fails in <c>--json</c> mode.
/// </summary>
/// <param name="SchemaVersion">CLI JSON contract schema version (<c>1</c>).</param>
/// <param name="Ok">Always <see langword="false"/> for failure responses.</param>
/// <param name="Command">Executed or requested command token.</param>
/// <param name="Data">Always <see langword="null"/> for failure responses.</param>
/// <param name="Error">Structured failure payload.</param>
/// <param name="Truncated">Always <see langword="false"/> for failure envelopes.</param>
public sealed record CliErrorEnvelope(
    int SchemaVersion,
    bool Ok,
    string Command,
    string? Data,
    CliErrorPayload Error,
    bool Truncated);

/// <summary>
/// Factory helpers for creating canonical CLI JSON response envelopes.
/// </summary>
public static class CliEnvelopes
{
    /// <summary>
    /// Current schema version for CLI JSON envelopes (<c>1</c>).
    /// </summary>
    public const int CurrentSchemaVersion = 1;

    /// <summary>
    /// Creates a successful CLI JSON response envelope.
    /// </summary>
    /// <typeparam name="TData">Strongly typed payload type.</typeparam>
    /// <param name="command">Executed command name.</param>
    /// <param name="data">Command payload object.</param>
    /// <param name="truncated">Whether any payload fields were truncated.</param>
    /// <returns>Constructed <see cref="CliJsonEnvelope{TData}"/>.</returns>
    public static CliJsonEnvelope<TData> Success<TData>(string command, TData data, bool truncated = false)
        => new(CurrentSchemaVersion, Ok: true, command, data, Error: null, truncated);

    /// <summary>
    /// Creates a failure CLI JSON response envelope with <c>data: null</c>.
    /// </summary>
    /// <param name="command">Command name associated with the request.</param>
    /// <param name="code">Canonical failure error code.</param>
    /// <param name="message">Localized human-readable failure message.</param>
    /// <param name="lockHolder">Optional lock holder details for <see cref="WinRackErrorCode.LockBusy"/>.</param>
    /// <returns>Constructed <see cref="CliErrorEnvelope"/>.</returns>
    public static CliErrorEnvelope Fail(
        string command,
        WinRackErrorCode code,
        string message,
        CliLockHolderInfo? lockHolder = null)
        => new(
            CurrentSchemaVersion,
            Ok: false,
            command,
            Data: null,
            new CliErrorPayload(code, message, lockHolder),
            Truncated: false);
}

/// <summary>
/// JSON payload returned by <c>winrack --version --json</c>.
/// </summary>
/// <param name="Product">Product name (<c>WinRack</c>).</param>
/// <param name="Version">Semantic product version.</param>
/// <param name="Runtime">Active .NET runtime description.</param>
public sealed record CliVersionData(
    string Product,
    string Version,
    string Runtime);

/// <summary>
/// JSON payload returned by <c>winrack --help --json</c>.
/// </summary>
/// <param name="Header">Localized CLI header description.</param>
/// <param name="Usage">Localized command usage text.</param>
public sealed record CliHelpData(
    string Header,
    string Usage);

/// <summary>
/// JSON payload returned by the read-only <c>winrack env-check --json</c> probe.
/// </summary>
/// <param name="DataRoot">Resolved WinRack data root directory.</param>
/// <param name="HomeMode">Active data root mode (<c>custom</c>, <c>portable</c>, or <c>default</c>).</param>
/// <param name="IsPortableMode">Whether portable mode is active.</param>
/// <param name="IsCustomHomeActive">Whether <c>WINRACK_ALLOW_CUSTOM_HOME=1</c> activated <c>WINRACK_HOME</c>.</param>
/// <param name="EffectiveLanguage">Resolved effective BCP-47 UI culture tag.</param>
/// <param name="SettingsStatus">Read-only probe status for <c>settings.json</c> (<c>loaded</c>, <c>default</c>, <c>corrupted</c>, <c>unsupported_schema</c>, or <c>error</c>).</param>
/// <param name="LocksDirectory">Resolved cross-process lock directory path.</param>
/// <param name="LocksDirectoryWritable">Whether the locks directory (or its nearest existing ancestor) is writable.</param>
/// <param name="ScoopDetected">Whether Scoop was detected cleanly via read-only probing.</param>
/// <param name="ScoopExecutablePath">Detected path to <c>scoop.cmd</c> / <c>scoop.ps1</c>, if found.</param>
/// <param name="VfoxDetected">Whether <c>vfox</c> was detected cleanly via read-only probing.</param>
/// <param name="VfoxExecutablePath">Detected path to <c>vfox.exe</c>, if found.</param>
public sealed record EnvCheckData(
    string DataRoot,
    string HomeMode,
    bool IsPortableMode,
    bool IsCustomHomeActive,
    string EffectiveLanguage,
    string SettingsStatus,
    string LocksDirectory,
    bool LocksDirectoryWritable,
    bool ScoopDetected,
    string? ScoopExecutablePath,
    bool VfoxDetected,
    string? VfoxExecutablePath);
