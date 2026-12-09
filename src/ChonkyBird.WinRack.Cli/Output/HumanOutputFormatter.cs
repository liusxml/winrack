using System.Globalization;
using System.Text;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Localization;

namespace ChonkyBird.WinRack.Cli.Output;

/// <summary>
/// Formats localized human-readable CLI help, probe reports, and structured error diagnostics.
/// </summary>
public static class HumanOutputFormatter
{
    /// <summary>
    /// Formats the localized CLI usage banner and command reference.
    /// </summary>
    /// <param name="culture">Optional UI culture override.</param>
    /// <returns>Human-readable help text.</returns>
    public static string FormatHelp(CultureInfo? culture = null)
    {
        var header = CoreErrorMessageProvider.GetString("CliUsageHeader", culture);
        var commands = CoreErrorMessageProvider.GetString("CliUsageCommands", culture);
        return $"{header}\n\n{commands}";
    }

    /// <summary>
    /// Formats the product version string for human output.
    /// </summary>
    /// <param name="version">Version metadata payload.</param>
    /// <returns>Single-line version string.</returns>
    public static string FormatVersion(CliVersionData version)
    {
        ArgumentNullException.ThrowIfNull(version);
        return $"{version.Product} {version.Version}";
    }

    /// <summary>
    /// Formats <see cref="EnvCheckData"/> using localized labels.
    /// </summary>
    /// <param name="data">Environment probe result.</param>
    /// <param name="culture">Optional UI culture override.</param>
    /// <returns>Multi-line localized status summary.</returns>
    public static string FormatEnvCheck(EnvCheckData data, CultureInfo? culture = null)
    {
        ArgumentNullException.ThrowIfNull(data);

        var yes = CoreErrorMessageProvider.GetString("CliYes", culture);
        var no = CoreErrorMessageProvider.GetString("CliNo", culture);
        var modeLabel = data.HomeMode switch
        {
            "custom" => CoreErrorMessageProvider.GetString("CliEnvCheckModeCustom", culture),
            "portable" => CoreErrorMessageProvider.GetString("CliEnvCheckModePortable", culture),
            _ => CoreErrorMessageProvider.GetString("CliEnvCheckModeDefault", culture),
        };

        var scoopValue = data.ScoopDetected
            ? $"{yes} ({data.ScoopExecutablePath})"
            : no;
        var vfoxValue = data.VfoxDetected
            ? $"{yes} ({data.VfoxExecutablePath})"
            : no;

        var builder = new StringBuilder();
        builder.AppendLine(CoreErrorMessageProvider.GetString("CliEnvCheckTitle", culture));
        builder.AppendLine(FormatKeyValue("CliEnvCheckDataRoot", data.DataRoot, culture));
        builder.AppendLine(FormatKeyValue("CliEnvCheckMode", modeLabel, culture));
        builder.AppendLine(FormatKeyValue("CliEnvCheckLanguage", data.EffectiveLanguage, culture));
        builder.AppendLine(FormatKeyValue("CliEnvCheckLocksWritable", data.LocksDirectoryWritable ? yes : no, culture));
        builder.AppendLine(FormatKeyValue("CliEnvCheckScoop", scoopValue, culture));
        builder.Append(FormatKeyValue("CliEnvCheckVfox", vfoxValue, culture));
        return builder.ToString();
    }

    /// <summary>
    /// Formats a <see cref="CliErrorPayload"/> for <c>stderr</c> rendering.
    /// </summary>
    /// <param name="error">Structured error payload.</param>
    /// <param name="culture">Optional UI culture override.</param>
    /// <returns>Localized error text.</returns>
    public static string FormatError(CliErrorPayload error, CultureInfo? culture = null)
    {
        ArgumentNullException.ThrowIfNull(error);

        var line = $"[{error.Code.ToCodeString()}] {error.Message}";
        if (error.LockHolder is { Role: not null, Pid: not null, Operation: not null } holder)
        {
            var holderText = CoreErrorMessageProvider.Format(
                "CliLockHeldBy",
                culture,
                holder.Role,
                holder.Pid.Value,
                holder.Operation);
            return $"{line}\n{holderText}";
        }

        return line;
    }

    private static string FormatKeyValue(string labelKey, string value, CultureInfo? culture)
    {
        var label = CoreErrorMessageProvider.GetString(labelKey, culture);
        return $"  {label}: {value}";
    }

    /// <summary>
    /// Formats <see cref="SummaryData"/> into concise human-readable lines.
    /// </summary>
    /// <param name="data">Summary payload.</param>
    /// <param name="culture">Effective UI culture.</param>
    /// <returns>Multi-line environment summary.</returns>
    public static string FormatSummary(SummaryData data, CultureInfo? culture = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        var yes = CoreErrorMessageProvider.GetString("CliYes", culture);
        var no = CoreErrorMessageProvider.GetString("CliNo", culture);

        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"WinRack Summary ({data.HomeMode}): {data.DataRoot}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  Settings: {data.SettingsStatus}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  Scoop: {(data.ScoopDetected ? yes : no)} (apps: {data.InstalledAppCount}, broken: {data.BrokenAppCount}, buckets: {data.BucketCount})");
        var vfoxVer = string.IsNullOrWhiteSpace(data.VfoxVersion) ? "-" : data.VfoxVersion;
        sb.AppendLine(CultureInfo.InvariantCulture, $"  vfox: {(data.VfoxDetected ? yes : no)} (version: {vfoxVer}, sdks: {data.InstalledSdkCount}, global: {data.GlobalSdks.Count})");
        sb.Append(CultureInfo.InvariantCulture, $"  Run Shortcuts: {data.ShortcutCount} (broken: {data.BrokenShortcutCount})");

        foreach (var global in data.GlobalSdks)
        {
            sb.AppendLine();
            sb.Append(CultureInfo.InvariantCulture, $"  Global SDK: {global.Sdk}@{global.Version}");
        }

        foreach (var note in data.Notes)
        {
            sb.AppendLine();
            sb.Append(CultureInfo.InvariantCulture, $"  Note: {note}");
        }

        return sb.ToString();
    }

    /// <summary>
    /// Formats <see cref="FindData"/> into a concise result list.
    /// </summary>
    /// <param name="data">Find query payload.</param>
    /// <returns>Formatted search results.</returns>
    public static string FormatFind(FindData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"Find '{data.Query}' [{data.Scope}] - {data.Items.Count}/{data.TotalMatches} match(es)");
        foreach (var item in data.Items)
        {
            sb.AppendLine();
            var qualifier = string.IsNullOrWhiteSpace(item.Bucket) ? item.Name : $"{item.Bucket}/{item.Name}";
            var versionTag = string.IsNullOrWhiteSpace(item.Version) ? string.Empty : $" ({item.Version})";
            sb.Append(CultureInfo.InvariantCulture, $"  [{item.Kind}] {qualifier}{versionTag} - {item.Description}");
        }

        return sb.ToString();
    }

    /// <summary>
    /// Formats read-only <see cref="DoctorData"/> diagnostics for terminal display.
    /// </summary>
    /// <param name="data">Doctor diagnostics payload.</param>
    /// <param name="culture">Effective UI culture.</param>
    /// <returns>Multi-line diagnostic summary.</returns>
    public static string FormatDoctor(DoctorData data, CultureInfo? culture = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        var yes = CoreErrorMessageProvider.GetString("CliYes", culture);
        var no = CoreErrorMessageProvider.GetString("CliNo", culture);

        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"WinRack Doctor - Healthy: {(data.Healthy ? yes : no)} (settings: {data.SettingsStatus}, shortcuts: {data.ShortcutsStatus})");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  Checkup: pass={data.PassCount}, warn={data.WarningCount}, error={data.ErrorCount}, dismissed={data.DismissedCount}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  PATH Conflicts: {data.PathConflicts.Count}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  vfox Doctor: {(data.VfoxDoctorHealthy ? yes : no)} (issues={data.VfoxDoctorIssues.Count})");
        sb.Append(CultureInfo.InvariantCulture, $"  Shortcuts: total={data.ShortcutTotalCount}, healthy={data.ShortcutHealthyCount}, broken={data.ShortcutBrokenCount}");

        if (!string.IsNullOrWhiteSpace(data.ExportPath))
        {
            sb.AppendLine();
            sb.Append(CultureInfo.InvariantCulture, $"  Support Bundle: {data.ExportPath}");
        }

        foreach (var rule in data.CheckupItems.Where(static r => r.Severity is not "Pass" and not "Dismissed"))
        {
            sb.AppendLine();
            sb.Append(CultureInfo.InvariantCulture, $"  [{rule.Severity}] {rule.RuleId}: {rule.Message}");
        }

        foreach (var conflict in data.PathConflicts)
        {
            sb.AppendLine();
            sb.Append(CultureInfo.InvariantCulture, $"  [PATH] {conflict.CommandName}: {conflict.Summary}");
        }

        return sb.ToString();
    }

    /// <summary>
    /// Formats <see cref="LaunchData"/> after launching a managed shortcut.
    /// </summary>
    /// <param name="data">Launch result payload.</param>
    /// <param name="culture">Effective UI culture.</param>
    /// <returns>Single- or multi-line launch confirmation.</returns>
    public static string FormatLaunch(LaunchData data, CultureInfo? culture = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        var yes = CoreErrorMessageProvider.GetString("CliYes", culture);
        var no = CoreErrorMessageProvider.GetString("CliNo", culture);
        var pidText = data.ProcessId.HasValue
            ? data.ProcessId.Value.ToString(CultureInfo.InvariantCulture)
            : "-";
        return $"Launched '{data.Alias}' ({data.Kind}) -> {data.TargetPath} (PID: {pidText}, FreshEnv: {(data.UsedFreshEnvironment ? yes : no)})";
    }

    /// <summary>
    /// Formats <see cref="AppOperationData"/> for human output.
    /// </summary>
    /// <param name="data">App operation outcome.</param>
    /// <returns>Concise summary line.</returns>
    public static string FormatAppOperation(AppOperationData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var suffix = data.RemovedShortcuts.Count > 0
            ? $" (cleaned shortcuts: {string.Join(", ", data.RemovedShortcuts)})"
            : string.Empty;
        return $"{data.Action}: {data.Package} -> {data.Summary}{suffix}";
    }

    /// <summary>
    /// Formats installed <c>vfox</c> SDK inventory for terminal display.
    /// </summary>
    /// <param name="data">SDK list payload.</param>
    /// <param name="culture">Effective UI culture.</param>
    /// <returns>Multi-line SDK inventory.</returns>
    public static string FormatSdkList(SdkListData data, CultureInfo? culture = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        var yes = CoreErrorMessageProvider.GetString("CliYes", culture);
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"Installed SDKs ({data.Sdks.Count})");
        foreach (var sdk in data.Sdks)
        {
            sb.AppendLine();
            var globalText = string.IsNullOrWhiteSpace(sdk.ActiveGlobalVersion) ? "-" : sdk.ActiveGlobalVersion;
            var versionsText = string.Join(", ", sdk.Versions.Select(v => v.IsCurrentGlobal ? $"{v.Version} [global:{yes}]" : v.Version));
            sb.Append(CultureInfo.InvariantCulture, $"  {sdk.SdkName} (global: {globalText}): {versionsText}");
        }

        return sb.ToString();
    }

    /// <summary>
    /// Formats active global SDK versions returned by <c>winrack sdk current</c>.
    /// </summary>
    /// <param name="data">Current global SDK payload.</param>
    /// <returns>Formatted global SDK summary.</returns>
    public static string FormatSdkCurrent(SdkCurrentData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.ActiveGlobalSdks.Count == 0)
        {
            return "No active global SDK versions configured.";
        }

        return string.Join('\n', data.ActiveGlobalSdks.Select(static s => $"{s.Sdk}@{s.Version}"));
    }

    /// <summary>
    /// Formats external SDK candidates found by <c>winrack sdk link-detect</c>.
    /// </summary>
    /// <param name="data">Link detection payload.</param>
    /// <returns>Formatted candidate listing.</returns>
    public static string FormatSdkLinkDetect(SdkLinkDetectData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"External SDK Candidates ({data.Candidates.Count})");
        foreach (var candidate in data.Candidates)
        {
            sb.AppendLine();
            var ver = string.IsNullOrWhiteSpace(candidate.DetectedVersion) ? string.Empty : $" ({candidate.DetectedVersion})";
            sb.Append(CultureInfo.InvariantCulture, $"  {candidate.SdkName}{ver}: {candidate.DirectoryPath}");
        }

        return sb.ToString();
    }

    /// <summary>
    /// Formats <see cref="SdkOperationData"/> for human output.
    /// </summary>
    /// <param name="data">SDK operation payload.</param>
    /// <param name="culture">Effective UI culture.</param>
    /// <returns>Single-line confirmation.</returns>
    public static string FormatSdkOperation(SdkOperationData data, CultureInfo? culture = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        var yes = CoreErrorMessageProvider.GetString("CliYes", culture);
        var no = CoreErrorMessageProvider.GetString("CliNo", culture);
        var target = string.IsNullOrWhiteSpace(data.Version) ? data.SdkName : $"{data.SdkName}@{data.Version}";
        return $"{data.Action}: {target} (WM_SETTINGCHANGE: {(data.EnvironmentBroadcastSucceeded ? yes : no)}) - {data.Summary}";
    }

    /// <summary>
    /// Formats rendered or persisted <c>.vfox.toml</c> output for human readers.
    /// </summary>
    /// <param name="data">TOML export payload.</param>
    /// <returns>Formatted TOML header and body.</returns>
    public static string FormatSdkExportToml(SdkExportTomlData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.WrittenToDisk)
        {
            return $"Wrote {data.TargetFilePath} ({data.WriteMode})\n{data.Toml.TrimEnd()}";
        }

        return data.Toml.TrimEnd();
    }

    /// <summary>
    /// Formats <see cref="RunListData"/> for terminal display.
    /// </summary>
    /// <param name="data">Run shortcut catalog payload.</param>
    /// <returns>Formatted alias listing.</returns>
    public static string FormatRunList(RunListData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"Managed Run Shortcuts ({data.Items.Count})");
        foreach (var item in data.Items)
        {
            sb.AppendLine();
            sb.Append(CultureInfo.InvariantCulture, $"  {item.Alias} [{item.AliasId}] ({item.Owner}, {item.HealthStatus}) -> {item.TargetPath}");
        }

        return sb.ToString();
    }

    /// <summary>
    /// Formats <see cref="RunAddData"/> after adding a <c>ScoopManaged</c> shortcut.
    /// </summary>
    /// <param name="data">Shortcut creation payload.</param>
    /// <returns>Confirmation string.</returns>
    public static string FormatRunAdd(RunAddData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return $"Added shortcut '{data.Entry.Alias}' ({data.Entry.AliasId}) -> {data.Entry.TargetPath}";
    }

    /// <summary>
    /// Formats <see cref="RunRemoveData"/> after deleting a <c>ScoopManaged</c> shortcut.
    /// </summary>
    /// <param name="data">Shortcut deletion payload.</param>
    /// <returns>Confirmation string.</returns>
    public static string FormatRunRemove(RunRemoveData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return $"Removed shortcut '{data.RemovedEntry.Alias}' ({data.RemovedEntry.AliasId})";
    }

    /// <summary>
    /// Formats <see cref="RunReconcileData"/> after shortcut reconciliation.
    /// </summary>
    /// <param name="data">Reconciliation result payload.</param>
    /// <returns>Concise reconciliation report.</returns>
    public static string FormatRunReconcile(RunReconcileData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"Reconciled shortcuts: removed={data.RemovedCount}, healthy={data.HealthyCount}, preservedUserBroken={data.PreservedBrokenUserCount}");
    }

    /// <summary>
    /// Formats <see cref="RunCleanupHostData"/> after cleaning host <c>PATH</c> and context menu entries.
    /// </summary>
    /// <param name="data">Cleanup outcome payload.</param>
    /// <param name="culture">Effective UI culture.</param>
    /// <returns>Concise cleanup confirmation.</returns>
    public static string FormatRunCleanupHost(RunCleanupHostData data, CultureInfo? culture = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        var yes = CoreErrorMessageProvider.GetString("CliYes", culture);
        var no = CoreErrorMessageProvider.GetString("CliNo", culture);
        return $"Host cleanup completed (run/ removed from PATH: {(data.RunPathRemoved ? yes : no)}, context menu removed: {(data.ContextMenuRemoved ? yes : no)})";
    }

    /// <summary>
    /// Formats <see cref="JournalListData"/> rollback snapshot entries.
    /// </summary>
    /// <param name="data">Journal list payload.</param>
    /// <returns>Multi-line snapshot list.</returns>
    public static string FormatJournalList(JournalListData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"Change Journal Snapshots ({data.Snapshots.Count}/{data.TotalCount})");
        foreach (var snapshot in data.Snapshots)
        {
            sb.AppendLine();
            sb.Append(
                CultureInfo.InvariantCulture,
                $"  {snapshot.SnapshotId} [{snapshot.Trigger}] {snapshot.CreatedAtUtc:O} ({snapshot.EntryCount} entries) - {snapshot.SourceSummary}");
        }

        return sb.ToString();
    }
}
