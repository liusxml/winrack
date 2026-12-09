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

/// <summary>
/// Compact representation of an active global <c>vfox</c> SDK selection.
/// </summary>
/// <param name="Sdk">SDK plugin identifier.</param>
/// <param name="Version">Active global version.</param>
public sealed record CliGlobalSdkSummary(
    string Sdk,
    string Version);

/// <summary>
/// JSON payload returned by <c>winrack summary --json</c> (<c>L0</c>, capped at 600 tokens).
/// </summary>
/// <param name="DataRoot">Resolved WinRack data root directory.</param>
/// <param name="HomeMode">Active data root mode (<c>custom</c>, <c>portable</c>, or <c>default</c>).</param>
/// <param name="SettingsStatus">Read-only probe status for <c>settings.json</c>.</param>
/// <param name="ScoopDetected">Whether Scoop is installed and detectable.</param>
/// <param name="InstalledAppCount">Count of installed Scoop applications.</param>
/// <param name="BrokenAppCount">Count of installed Scoop applications in a broken state.</param>
/// <param name="BucketCount">Count of configured local Scoop buckets.</param>
/// <param name="VfoxDetected">Whether <c>vfox</c> executable was detected.</param>
/// <param name="VfoxVersion">Detected <c>vfox</c> semantic version string, when available.</param>
/// <param name="VfoxSupported">Whether detected <c>vfox</c> meets minimum version requirements.</param>
/// <param name="InstalledSdkCount">Count of installed <c>vfox</c> SDK plugins.</param>
/// <param name="GlobalSdks">Active global SDK selections.</param>
/// <param name="ShortcutCount">Total managed launcher aliases.</param>
/// <param name="BrokenShortcutCount">Count of non-healthy launcher aliases.</param>
/// <param name="Notes">Bounded diagnostic notes.</param>
public sealed record SummaryData(
    string DataRoot,
    string HomeMode,
    string SettingsStatus,
    bool ScoopDetected,
    int InstalledAppCount,
    int BrokenAppCount,
    int BucketCount,
    bool VfoxDetected,
    string? VfoxVersion,
    bool VfoxSupported,
    int InstalledSdkCount,
    IReadOnlyList<CliGlobalSdkSummary> GlobalSdks,
    int ShortcutCount,
    int BrokenShortcutCount,
    IReadOnlyList<string> Notes);

/// <summary>
/// Unified search hit emitted by <c>winrack find --json</c>.
/// </summary>
/// <param name="Kind">Result domain (<c>installed</c>, <c>app</c>, or <c>run</c>).</param>
/// <param name="Name">Package name or shortcut alias.</param>
/// <param name="Bucket">Owning Scoop bucket name, when applicable.</param>
/// <param name="Version">Version string, when applicable.</param>
/// <param name="Scope">Scoop scope or shortcut owner classification.</param>
/// <param name="AliasId">Unique launcher shortcut identifier for <c>run</c> entries.</param>
/// <param name="Target">Resolved target path or homepage URL.</param>
/// <param name="Description">Bounded description or diagnostic summary.</param>
public sealed record FindResultItem(
    string Kind,
    string Name,
    string? Bucket,
    string? Version,
    string? Scope,
    string? AliasId,
    string? Target,
    string Description);

/// <summary>
/// JSON payload returned by <c>winrack find --json</c> (<c>L0</c>, capped at 2,000 tokens).
/// </summary>
/// <param name="Query">Normalized search query.</param>
/// <param name="Scope">Applied search scope (<c>all</c>, <c>apps</c>, <c>installed</c>, or <c>run</c>).</param>
/// <param name="Limit">Requested maximum result count.</param>
/// <param name="TotalMatches">Total matches found before cap or token truncation.</param>
/// <param name="Items">Bounded ordered search matches.</param>
public sealed record FindData(
    string Query,
    string Scope,
    int Limit,
    int TotalMatches,
    IReadOnlyList<FindResultItem> Items);

/// <summary>
/// Single Checkup rule evaluation entry included in <see cref="DoctorData"/>.
/// </summary>
/// <param name="RuleId">Canonical checkup rule identifier.</param>
/// <param name="Category">Rule category (<c>Baseline</c>, <c>Tooling</c>, <c>Environment</c>, or <c>Health</c>).</param>
/// <param name="Severity">Evaluated severity (<c>Pass</c>, <c>Info</c>, <c>Warning</c>, <c>Error</c>, <c>Dismissed</c>, or <c>PolicyLocked</c>).</param>
/// <param name="IsDismissed">Whether baseline notice is dismissed.</param>
/// <param name="Message">Rule outcome summary message.</param>
/// <param name="Detail">Optional redacted technical detail.</param>
public sealed record DoctorCheckupRuleItem(
    string RuleId,
    string Category,
    string Severity,
    bool IsDismissed,
    string Message,
    string? Detail);

/// <summary>
/// External notice produced by <c>scoop checkup</c> during deep diagnostics.
/// </summary>
/// <param name="Category">Notice category.</param>
/// <param name="Severity">Severity string.</param>
/// <param name="Message">Redacted notice message.</param>
public sealed record DoctorExternalNoticeItem(
    string Category,
    string Severity,
    string Message);

/// <summary>
/// Effective Windows <c>PATH</c> executable shadowing finding in <see cref="DoctorData"/>.
/// </summary>
/// <param name="CommandName">Shadowed command stem.</param>
/// <param name="WinningPath">Highest-precedence executable resolved on <c>PATH</c>.</param>
/// <param name="WinningOrigin">Domain origin of <paramref name="WinningPath"/>.</param>
/// <param name="ShadowedPaths">Lower-precedence executables hidden behind <paramref name="WinningPath"/>.</param>
/// <param name="InvolvesVfox">Whether any match belongs to <c>vfox</c>.</param>
/// <param name="InvolvesScoop">Whether any match belongs to Scoop shims.</param>
/// <param name="InvolvesWinRackRun">Whether any match belongs to <c>WinRack\run</c>.</param>
/// <param name="IsIgnoredByVfox">Whether ignored via <c>vfox</c> diagnostics configuration.</param>
/// <param name="Summary">Human-readable conflict summary.</param>
public sealed record DoctorPathConflictItem(
    string CommandName,
    string WinningPath,
    string WinningOrigin,
    IReadOnlyList<string> ShadowedPaths,
    bool InvolvesVfox,
    bool InvolvesScoop,
    bool InvolvesWinRackRun,
    bool IsIgnoredByVfox,
    string Summary);

/// <summary>
/// Normalized diagnostic finding from <c>vfox doctor --json</c>.
/// </summary>
/// <param name="Code">Diagnostic code identifier.</param>
/// <param name="Severity">Normalized severity (<c>Ok</c>, <c>Info</c>, <c>Warning</c>, or <c>Error</c>).</param>
/// <param name="Message">Diagnostic message.</param>
/// <param name="SdkName">Optional affected SDK name.</param>
/// <param name="Version">Optional affected SDK version.</param>
/// <param name="IsSdkDrift">Whether SDK content drift requires reinstall.</param>
/// <param name="RequiresAdopt">Whether receipt adoption is recommended.</param>
/// <param name="Ignored">Whether ignored via <c>vfox</c> configuration.</param>
public sealed record DoctorVfoxIssueItem(
    string Code,
    string Severity,
    string Message,
    string? SdkName,
    string? Version,
    bool IsSdkDrift,
    bool RequiresAdopt,
    bool Ignored);

/// <summary>
/// Non-healthy managed shortcut item reported by <c>winrack doctor</c>.
/// </summary>
/// <param name="AliasId">Unique shortcut catalog identifier.</param>
/// <param name="Alias">Launcher command alias.</param>
/// <param name="Owner">Ownership mode (<c>ScoopManaged</c> or <c>UserCustom</c>).</param>
/// <param name="Status">Health status enum name.</param>
/// <param name="TargetPath">Configured shortcut target.</param>
/// <param name="Detail">Optional redacted diagnostic explanation.</param>
public sealed record DoctorShortcutIssueItem(
    string AliasId,
    string Alias,
    string Owner,
    string Status,
    string TargetPath,
    string? Detail);

/// <summary>
/// Archive metadata returned when <c>winrack doctor --export</c> writes a support bundle.
/// </summary>
/// <param name="OutputZipPath">Normalized destination archive path.</param>
/// <param name="ZipSizeBytes">Archive size in bytes.</param>
/// <param name="TotalRawLogBytes">Total uncompressed log bytes packed into the archive.</param>
/// <param name="IncludedEntries">Ordered archive entry names.</param>
/// <param name="IncludedLogFileCount">Number of recent log files included.</param>
/// <param name="SkippedLogFileCount">Number of log files omitted or truncated due to budget limits.</param>
/// <param name="LogsTruncated">Whether included logs hit budget caps.</param>
/// <param name="IncludedConfigCount">Number of sanitized configuration files included.</param>
/// <param name="AuditTotalCount">Aggregate audit event count.</param>
public sealed record DoctorSupportBundleSummary(
    string OutputZipPath,
    long ZipSizeBytes,
    long TotalRawLogBytes,
    IReadOnlyList<string> IncludedEntries,
    int IncludedLogFileCount,
    int SkippedLogFileCount,
    bool LogsTruncated,
    int IncludedConfigCount,
    int AuditTotalCount);

/// <summary>
/// JSON payload returned by strictly read-only <c>winrack doctor</c> diagnostics (<c>L0</c>).
/// </summary>
/// <param name="CheckedAtUtc">UTC timestamp when diagnostics completed.</param>
/// <param name="SettingsStatus">Read-only probe status for <c>settings.json</c>.</param>
/// <param name="Healthy">Overall read-only health summary across Checkup, <c>vfox</c>, <c>PATH</c>, and shortcuts.</param>
/// <param name="PassCount">Passing Checkup rule count.</param>
/// <param name="WarningCount">Warning/info/locked Checkup rule count.</param>
/// <param name="ErrorCount">Error Checkup rule count.</param>
/// <param name="DismissedCount">Dismissed baseline Checkup rule count.</param>
/// <param name="CheckupItems">All evaluated Checkup rules.</param>
/// <param name="ExternalNotices">External <c>scoop checkup</c> notices when <c>--no-cache</c> is requested.</param>
/// <param name="PathConflicts">Effective <c>PATH</c> executable shadowing findings.</param>
/// <param name="VfoxDoctorHealthy">Whether <c>vfox doctor --json</c> reported clean status.</param>
/// <param name="VfoxUnavailableReason">Diagnostic note if <c>vfox doctor</c> could not be invoked.</param>
/// <param name="VfoxDoctorIssues">Parsed <c>vfox doctor</c> issues.</param>
/// <param name="ShortcutsStatus">Shortcuts catalog probe status (<c>ok</c>, <c>corrupted</c>, <c>unsupported_schema</c>, or <c>error</c>).</param>
/// <param name="ShortcutTotalCount">Total managed shortcut entries inspected.</param>
/// <param name="ShortcutHealthyCount">Healthy shortcut count.</param>
/// <param name="ShortcutBrokenCount">Non-healthy shortcut count.</param>
/// <param name="BrokenShortcuts">Non-healthy shortcut diagnostics.</param>
/// <param name="ExportPath">Path to generated support bundle ZIP when <c>--export</c> was requested.</param>
/// <param name="ExportSummary">Summary of exported support bundle entries when <c>--export</c> was requested.</param>
public sealed record DoctorData(
    DateTimeOffset CheckedAtUtc,
    string SettingsStatus,
    bool Healthy,
    int PassCount,
    int WarningCount,
    int ErrorCount,
    int DismissedCount,
    IReadOnlyList<DoctorCheckupRuleItem> CheckupItems,
    IReadOnlyList<DoctorExternalNoticeItem> ExternalNotices,
    IReadOnlyList<DoctorPathConflictItem> PathConflicts,
    bool VfoxDoctorHealthy,
    string? VfoxUnavailableReason,
    IReadOnlyList<DoctorVfoxIssueItem> VfoxDoctorIssues,
    string ShortcutsStatus,
    int ShortcutTotalCount,
    int ShortcutHealthyCount,
    int ShortcutBrokenCount,
    IReadOnlyList<DoctorShortcutIssueItem> BrokenShortcuts,
    string? ExportPath,
    DoctorSupportBundleSummary? ExportSummary);

/// <summary>
/// JSON payload returned by <c>winrack launch &lt;aliasId&gt; --json</c> (<c>L1</c>).
/// </summary>
/// <param name="AliasId">Launched shortcut unique identifier.</param>
/// <param name="Alias">Command alias.</param>
/// <param name="Kind">Target kind (<c>Executable</c>, <c>Directory</c>, or <c>Url</c>).</param>
/// <param name="TargetPath">Launched target path or URL.</param>
/// <param name="ProcessId">Spawned process identifier when available.</param>
/// <param name="UsedFreshEnvironment">Whether fresh Registry environment injection applied.</param>
/// <param name="Note">Optional launch environment note.</param>
public sealed record LaunchData(
    string AliasId,
    string Alias,
    string Kind,
    string TargetPath,
    int? ProcessId,
    bool UsedFreshEnvironment,
    string? Note);

/// <summary>
/// JSON payload returned by <c>winrack app install|update|uninstall</c> (<c>L2</c>).
/// </summary>
/// <param name="Action">Executed Scoop action (<c>install</c>, <c>update</c>, or <c>uninstall</c>).</param>
/// <param name="Package">Canonical package specifier or name.</param>
/// <param name="VerifiedBucket">Verified official Scoop bucket name for headless installs, when applicable.</param>
/// <param name="ExitCode">Underlying Scoop exit code.</param>
/// <param name="OutputTruncated">Whether captured output exceeded process stream limits.</param>
/// <param name="RemovedShortcuts">Aliases of associated <c>ScoopManaged</c> shortcuts removed after uninstall.</param>
/// <param name="Summary">Redacted concise execution summary.</param>
public sealed record AppOperationData(
    string Action,
    string Package,
    string? VerifiedBucket,
    int ExitCode,
    bool OutputTruncated,
    IReadOnlyList<string> RemovedShortcuts,
    string Summary);

/// <summary>
/// Single installed version entry returned by <c>winrack sdk list --json</c>.
/// </summary>
/// <param name="Version">Installed semantic version or external link label.</param>
/// <param name="IsCurrentGlobal">Whether currently active globally.</param>
/// <param name="IsLinkedExternal">Whether linked from an unmanaged directory.</param>
public sealed record SdkVersionItem(
    string Version,
    bool IsCurrentGlobal,
    bool IsLinkedExternal);

/// <summary>
/// Grouped SDK inventory item returned by <c>winrack sdk list --json</c>.
/// </summary>
/// <param name="SdkName">SDK identifier.</param>
/// <param name="ActiveGlobalVersion">Currently active global version, if any.</param>
/// <param name="Versions">Installed versions for this SDK.</param>
public sealed record SdkInstalledItem(
    string SdkName,
    string? ActiveGlobalVersion,
    IReadOnlyList<SdkVersionItem> Versions);

/// <summary>
/// JSON payload returned by <c>winrack sdk list --json</c> (<c>L0</c>).
/// </summary>
/// <param name="Sdks">Grouped installed SDKs.</param>
public sealed record SdkListData(
    IReadOnlyList<SdkInstalledItem> Sdks);

/// <summary>
/// JSON payload returned by <c>winrack sdk current --json</c> (<c>L0</c>).
/// </summary>
/// <param name="ActiveGlobalSdks">All currently active global SDK versions.</param>
public sealed record SdkCurrentData(
    IReadOnlyList<CliGlobalSdkSummary> ActiveGlobalSdks);

/// <summary>
/// Single external SDK installation candidate discovered by <c>winrack sdk link-detect</c>.
/// </summary>
/// <param name="SdkName">SDK identifier.</param>
/// <param name="DirectoryPath">Detected local SDK installation directory.</param>
/// <param name="DetectedVersion">Optional detected version string.</param>
public sealed record SdkLinkCandidateItem(
    string SdkName,
    string DirectoryPath,
    string? DetectedVersion);

/// <summary>
/// JSON payload returned by <c>winrack sdk link-detect --json</c> (<c>L0</c>).
/// </summary>
/// <param name="QueriedSdks">SDK identifiers inspected.</param>
/// <param name="Candidates">Discovered unmanaged installation candidates.</param>
public sealed record SdkLinkDetectData(
    IReadOnlyList<string> QueriedSdks,
    IReadOnlyList<SdkLinkCandidateItem> Candidates);

/// <summary>
/// JSON payload returned by <c>winrack sdk install|use-global|unuse-global</c> (<c>L2</c>).
/// </summary>
/// <param name="Action">Executed action (<c>install</c>, <c>use-global</c>, or <c>unuse-global</c>).</param>
/// <param name="SdkName">Target SDK identifier.</param>
/// <param name="Version">Installed or activated version, when applicable.</param>
/// <param name="EnvironmentBroadcastSucceeded">Whether <c>WM_SETTINGCHANGE</c> broadcast succeeded.</param>
/// <param name="Summary">Concise operation outcome summary.</param>
public sealed record SdkOperationData(
    string Action,
    string SdkName,
    string? Version,
    bool EnvironmentBroadcastSucceeded,
    string Summary);

/// <summary>
/// JSON payload returned by <c>winrack sdk export-toml --json</c> (<c>L0</c> preview or <c>L2</c> write).
/// </summary>
/// <param name="WrittenToDisk">Whether <c>.vfox.toml</c> was written to disk.</param>
/// <param name="TargetFilePath">Target <c>.vfox.toml</c> file path when written to disk; otherwise <see langword="null"/>.</param>
/// <param name="WriteMode">Applied write mode (<c>IncrementalMerge</c> or <c>FullOverwrite</c>) when written.</param>
/// <param name="FileExistedBefore">Whether <c>.vfox.toml</c> already existed before writing.</param>
/// <param name="ResolvedTools">Exact resolved SDK version pairs.</param>
/// <param name="Toml">Rendered <c>.vfox.toml</c> document content.</param>
public sealed record SdkExportTomlData(
    bool WrittenToDisk,
    string? TargetFilePath,
    string? WriteMode,
    bool FileExistedBefore,
    IReadOnlyDictionary<string, string> ResolvedTools,
    string Toml);

/// <summary>
/// Serialized launcher shortcut summary returned by <c>winrack run</c> commands.
/// </summary>
/// <param name="AliasId">Unique 32-char shortcut identifier.</param>
/// <param name="Alias">Launcher command alias.</param>
/// <param name="Owner">Ownership classification (<c>ScoopManaged</c> or <c>UserCustom</c>).</param>
/// <param name="ScoopScope">Optional Scoop scope.</param>
/// <param name="ScoopAppName">Optional owning Scoop package name.</param>
/// <param name="Kind">Target kind (<c>Executable</c>, <c>Directory</c>, or <c>Url</c>).</param>
/// <param name="TargetPath">Configured target path or URL.</param>
/// <param name="HealthStatus">Read-only diagnostic status string.</param>
/// <param name="Detail">Optional health detail note.</param>
public sealed record RunShortcutItem(
    string AliasId,
    string Alias,
    string Owner,
    string? ScoopScope,
    string? ScoopAppName,
    string Kind,
    string TargetPath,
    string HealthStatus,
    string? Detail);

/// <summary>
/// JSON payload returned by <c>winrack run list --json</c> (<c>L0</c>).
/// </summary>
/// <param name="Items">Registered shortcut entries with read-only health state.</param>
public sealed record RunListData(
    IReadOnlyList<RunShortcutItem> Items);

/// <summary>
/// JSON payload returned by <c>winrack run add --json</c> (<c>L2</c>).
/// </summary>
/// <param name="Entry">Newly registered <c>ScoopManaged</c> shortcut entry.</param>
public sealed record RunAddData(
    RunShortcutItem Entry);

/// <summary>
/// JSON payload returned by <c>winrack run remove --json</c> (<c>L2</c>).
/// </summary>
/// <param name="RemovedEntry">Removed <c>ScoopManaged</c> shortcut entry.</param>
public sealed record RunRemoveData(
    RunShortcutItem RemovedEntry);

/// <summary>
/// JSON payload returned by <c>winrack run reconcile --json</c> (<c>L2</c>).
/// </summary>
/// <param name="RemovedCount">Count of removed orphaned <c>ScoopManaged</c> entries.</param>
/// <param name="RemovedAliases">Aliases pruned during reconciliation.</param>
/// <param name="PreservedBrokenUserCount">Count of broken <c>UserCustom</c> entries intentionally preserved.</param>
/// <param name="HealthyCount">Count of remaining healthy shortcuts.</param>
/// <param name="PreservedManagedDiscrepancyCount">Count of <c>ScoopManaged</c> discrepancies preserved for safety.</param>
public sealed record RunReconcileData(
    int RemovedCount,
    IReadOnlyList<string> RemovedAliases,
    int PreservedBrokenUserCount,
    int HealthyCount,
    int PreservedManagedDiscrepancyCount);

/// <summary>
/// JSON payload returned by <c>winrack run cleanup-host --json</c> (<c>L2</c>).
/// </summary>
/// <param name="RunPathRemoved">Whether WinRack's <c>run/</c> directory was removed from user <c>PATH</c>.</param>
/// <param name="RunDirectory">Normalized <c>run/</c> path.</param>
/// <param name="PathBroadcastSucceeded">Whether <c>WM_SETTINGCHANGE</c> broadcast succeeded.</param>
/// <param name="ContextMenuRemoved">Whether classic Explorer context menu keys were removed.</param>
/// <param name="PathSnapshotId">Rollback snapshot ID recorded for <c>PATH</c> cleanup, when mutated.</param>
/// <param name="ContextMenuSnapshotId">Rollback snapshot ID recorded for context menu cleanup, when mutated.</param>
public sealed record RunCleanupHostData(
    bool RunPathRemoved,
    string RunDirectory,
    bool PathBroadcastSucceeded,
    bool ContextMenuRemoved,
    string? PathSnapshotId,
    string? ContextMenuSnapshotId);

/// <summary>
/// Summary entry returned by <c>winrack journal list --json</c>.
/// </summary>
/// <param name="SnapshotId">Unique snapshot identifier.</param>
/// <param name="CreatedAtUtc">UTC timestamp when snapshot was recorded.</param>
/// <param name="Trigger">Change trigger category.</param>
/// <param name="SourceSummary">Concise summary of the guarded change.</param>
/// <param name="EntryCount">Number of captured file or registry targets.</param>
public sealed record JournalSnapshotItem(
    string SnapshotId,
    DateTimeOffset CreatedAtUtc,
    string Trigger,
    string SourceSummary,
    int EntryCount);

/// <summary>
/// JSON payload returned by <c>winrack journal list --json</c> (<c>L0</c>).
/// </summary>
/// <param name="TotalCount">Total available snapshots before <paramref name="Limit"/> cap.</param>
/// <param name="Limit">Requested maximum snapshot count.</param>
/// <param name="Snapshots">Ordered newest-first snapshot summaries.</param>
public sealed record JournalListData(
    int TotalCount,
    int Limit,
    IReadOnlyList<JournalSnapshotItem> Snapshots);
