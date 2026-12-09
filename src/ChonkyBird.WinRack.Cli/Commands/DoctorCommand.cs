using System.Globalization;
using ChonkyBird.WinRack.Cli.Output;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Launcher.Models;
using ChonkyBird.WinRack.Core.Launcher.Services;
using ChonkyBird.WinRack.Core.Orchestration.Diagnostics;
using ChonkyBird.WinRack.Core.Scoop.Checkup;

namespace ChonkyBird.WinRack.Cli.Commands;

/// <summary>
/// Implements the strictly read-only <c>winrack doctor [--no-cache] [--export [&lt;zipPath&gt;]] [--json]</c> (<c>L0</c>) command.
/// Never acquires write locks or repairs configuration files; optionally writes a sanitized support bundle ZIP on <c>--export</c>.
/// </summary>
public sealed class DoctorCommand : ICliCommand
{
    private readonly IWinRackPathProvider _pathProvider;
    private readonly ICheckupEngine _checkupEngine;
    private readonly IPathConflictAnalyzer _pathConflictAnalyzer;
    private readonly IShortcutCatalogService _shortcutCatalogService;
    private readonly ISupportBundleExporter _supportBundleExporter;
    private readonly TimeProvider _timeProvider;
    private readonly Func<string> _defaultExportDirectoryProvider;

    /// <summary>
    /// Initializes a new <see cref="DoctorCommand"/>.
    /// </summary>
    /// <param name="pathProvider">WinRack data root path provider.</param>
    /// <param name="checkupEngine">Read-only Scoop checkup engine.</param>
    /// <param name="pathConflictAnalyzer">Read-only <c>PATH</c> shadow conflict and <c>vfox doctor</c> analyzer.</param>
    /// <param name="shortcutCatalogService">Managed shortcut catalog health inspector.</param>
    /// <param name="supportBundleExporter">Sanitized diagnostic support bundle exporter.</param>
    /// <param name="timeProvider">Optional injectable clock; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="defaultExportDirectoryProvider">Optional default directory supplier for <c>--export</c>; defaults to the user's Downloads directory.</param>
    public DoctorCommand(
        IWinRackPathProvider pathProvider,
        ICheckupEngine checkupEngine,
        IPathConflictAnalyzer pathConflictAnalyzer,
        IShortcutCatalogService shortcutCatalogService,
        ISupportBundleExporter supportBundleExporter,
        TimeProvider? timeProvider = null,
        Func<string>? defaultExportDirectoryProvider = null)
    {
        ArgumentNullException.ThrowIfNull(pathProvider);
        ArgumentNullException.ThrowIfNull(checkupEngine);
        ArgumentNullException.ThrowIfNull(pathConflictAnalyzer);
        ArgumentNullException.ThrowIfNull(shortcutCatalogService);
        ArgumentNullException.ThrowIfNull(supportBundleExporter);

        _pathProvider = pathProvider;
        _checkupEngine = checkupEngine;
        _pathConflictAnalyzer = pathConflictAnalyzer;
        _shortcutCatalogService = shortcutCatalogService;
        _supportBundleExporter = supportBundleExporter;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _defaultExportDirectoryProvider = defaultExportDirectoryProvider ?? (() => CliCommandHelpers.ResolveDefaultDownloadsDirectory());
    }

    /// <inheritdoc />
    public string Name => "doctor";

    /// <inheritdoc />
    public async Task<int> ExecuteAsync(CliCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (!TryParseArguments(context.Arguments, out var noCache, out var exportRequested, out var explicitZipPath))
        {
            return await CliCommandHelpers.WriteInvalidArgumentsAsync(context).ConfigureAwait(false);
        }

        var settingsProbe = EnvCheckCommand.InspectSettingsReadOnly(_pathProvider.SettingsFilePath);

        var checkupResult = await _checkupEngine.RunWithSettingsAsync(
            settingsProbe.Settings,
            includeExternalScoopCheckup: noCache,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!checkupResult.TryGetSuccess(out var checkupReport))
        {
            checkupResult.TryGetFailure(out var checkupFailure);
            return await CliCommandHelpers.WriteFailureAsync(context, checkupFailure).ConfigureAwait(false);
        }

        var pathResult = await _pathConflictAnalyzer.AnalyzeWithSettingsAsync(
            settingsProbe.Settings,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!pathResult.TryGetSuccess(out var pathReport))
        {
            pathResult.TryGetFailure(out var pathFailure);
            return await CliCommandHelpers.WriteFailureAsync(context, pathFailure).ConfigureAwait(false);
        }

        var shortcutResult = await _shortcutCatalogService.InspectHealthAsync(cancellationToken).ConfigureAwait(false);
        var (shortcutsStatus, shortcutTotalCount, shortcutHealthyCount, brokenShortcuts) = MapShortcutDiagnostics(shortcutResult);

        string? exportPath = null;
        DoctorSupportBundleSummary? exportSummary = null;
        if (exportRequested)
        {
            var destinationPath = string.IsNullOrWhiteSpace(explicitZipPath)
                ? BuildDefaultExportZipPath()
                : explicitZipPath.Trim();

            var exportOutcome = await _supportBundleExporter.ExportAsync(
                destinationPath,
                new SupportBundleExportOptions(IncludeExternalScoopCheckup: noCache),
                cancellationToken).ConfigureAwait(false);

            if (!exportOutcome.TryGetSuccess(out var bundleResult))
            {
                exportOutcome.TryGetFailure(out var exportFailure);
                return await CliCommandHelpers.WriteFailureAsync(context, exportFailure).ConfigureAwait(false);
            }

            exportPath = bundleResult.OutputZipPath;
            exportSummary = new DoctorSupportBundleSummary(
                OutputZipPath: bundleResult.OutputZipPath,
                ZipSizeBytes: bundleResult.ZipSizeBytes,
                TotalRawLogBytes: bundleResult.TotalRawLogBytes,
                IncludedEntries: bundleResult.IncludedEntries,
                IncludedLogFileCount: bundleResult.IncludedLogFileCount,
                SkippedLogFileCount: bundleResult.SkippedLogFileCount,
                LogsTruncated: bundleResult.LogsTruncated,
                IncludedConfigCount: bundleResult.IncludedConfigCount,
                AuditTotalCount: bundleResult.AuditTotalCount);
        }

        var checkupItems = checkupReport.Items
            .Select(static item => new DoctorCheckupRuleItem(
                RuleId: item.RuleId,
                Category: item.Category.ToString(),
                Severity: item.Severity.ToString(),
                IsDismissed: item.IsDismissed,
                Message: SensitiveDataRedactor.Redact(item.Summary),
                Detail: string.IsNullOrWhiteSpace(item.RemediationHint)
                    ? null
                    : SensitiveDataRedactor.Redact(item.RemediationHint)))
            .ToArray();

        var externalNotices = checkupReport.ExternalCheckupNotices
            .Select(static notice => new DoctorExternalNoticeItem(
                Category: notice.CategoryKey,
                Severity: notice.Severity.ToString(),
                Message: SensitiveDataRedactor.Redact(notice.Message)))
            .ToArray();

        var pathConflicts = pathReport.Conflicts
            .Select(static conflict => new DoctorPathConflictItem(
                CommandName: conflict.CommandName,
                WinningPath: conflict.WinningEntry.FilePath,
                WinningOrigin: conflict.WinningEntry.Origin.ToString(),
                ShadowedPaths: conflict.ShadowedEntries.Select(static s => s.FilePath).ToArray(),
                InvolvesVfox: conflict.InvolvesVfox,
                InvolvesScoop: conflict.InvolvesScoop,
                InvolvesWinRackRun: conflict.InvolvesWinRackRun,
                IsIgnoredByVfox: conflict.IsIgnoredByVfox,
                Summary: SensitiveDataRedactor.Redact(conflict.Summary)))
            .ToArray();

        var vfoxIssues = pathReport.VfoxDoctorIssues
            .Select(static issue => new DoctorVfoxIssueItem(
                Code: issue.Code,
                Severity: issue.Severity.ToString(),
                Message: SensitiveDataRedactor.Redact(issue.Message),
                SdkName: issue.SdkName,
                Version: issue.Version,
                IsSdkDrift: issue.IsSdkDrift,
                RequiresAdopt: issue.RequiresAdopt,
                Ignored: issue.Ignored))
            .ToArray();

        var vfoxDoctorHealthy = pathReport.VfoxDoctorReport?.Healthy ?? false;
        var hasUnignoredPathConflicts = pathReport.Conflicts.Any(static c => !c.IsIgnoredByVfox);
        var overallHealthy = settingsProbe.Status is ("loaded" or "default")
                             && checkupReport.ErrorCount == 0
                             && checkupReport.WarningCount == 0
                             && !hasUnignoredPathConflicts
                             && vfoxDoctorHealthy
                             && shortcutsStatus == "ok"
                             && brokenShortcuts.Count == 0;

        var data = new DoctorData(
            CheckedAtUtc: _timeProvider.GetUtcNow(),
            SettingsStatus: settingsProbe.Status,
            Healthy: overallHealthy,
            PassCount: checkupReport.PassCount,
            WarningCount: checkupReport.WarningCount,
            ErrorCount: checkupReport.ErrorCount,
            DismissedCount: checkupReport.DismissedCount,
            CheckupItems: checkupItems,
            ExternalNotices: externalNotices,
            PathConflicts: pathConflicts,
            VfoxDoctorHealthy: vfoxDoctorHealthy,
            VfoxUnavailableReason: string.IsNullOrWhiteSpace(pathReport.VfoxUnavailableReason)
                ? null
                : SensitiveDataRedactor.Redact(pathReport.VfoxUnavailableReason),
            VfoxDoctorIssues: vfoxIssues,
            ShortcutsStatus: shortcutsStatus,
            ShortcutTotalCount: shortcutTotalCount,
            ShortcutHealthyCount: shortcutHealthyCount,
            ShortcutBrokenCount: brokenShortcuts.Count,
            BrokenShortcuts: brokenShortcuts,
            ExportPath: exportPath,
            ExportSummary: exportSummary);

        return await CliCommandHelpers.WriteSuccessAsync(
            context,
            data,
            CliJsonContext.Default.CliJsonEnvelopeDoctorData,
            d => HumanOutputFormatter.FormatDoctor(d, context.Culture),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private string BuildDefaultExportZipPath()
    {
        var baseDir = _defaultExportDirectoryProvider();
        var stamp = _timeProvider.GetUtcNow().ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
        var candidate = Path.Combine(baseDir, $"winrack-support-{stamp}.zip");
        for (var attempt = 1; File.Exists(candidate) && attempt <= 1000; attempt++)
        {
            candidate = Path.Combine(baseDir, $"winrack-support-{stamp}-{attempt}.zip");
        }

        return candidate;
    }

    private static (
        string Status,
        int TotalCount,
        int HealthyCount,
        IReadOnlyList<DoctorShortcutIssueItem> BrokenShortcuts) MapShortcutDiagnostics(
        WinRackResult<IReadOnlyList<ShortcutDiagnosticItem>> shortcutResult)
    {
        if (shortcutResult.TryGetSuccess(out var diagnostics))
        {
            var broken = diagnostics
                .Where(static d => d.Status != ShortcutHealthStatus.Healthy)
                .Select(static d => new DoctorShortcutIssueItem(
                    AliasId: d.Entry.AliasId,
                    Alias: d.Entry.Alias,
                    Owner: d.Entry.Owner.ToString(),
                    Status: d.Status.ToString(),
                    TargetPath: SensitiveDataRedactor.Redact(d.Entry.TargetPath),
                    Detail: string.IsNullOrWhiteSpace(d.Detail) ? null : SensitiveDataRedactor.Redact(d.Detail)))
                .ToArray();

            var healthyCount = diagnostics.Count - broken.Length;
            return ("ok", diagnostics.Count, healthyCount, broken);
        }

        shortcutResult.TryGetFailure(out var failure);
        var status = failure.Code switch
        {
            WinRackErrorCode.ConfigCorrupted => "corrupted",
            WinRackErrorCode.UnsupportedSchemaVersion => "unsupported_schema",
            _ => "error",
        };

        return (status, 0, 0, []);
    }

    private static bool TryParseArguments(
        IReadOnlyList<string> args,
        out bool noCache,
        out bool exportRequested,
        out string? explicitZipPath)
    {
        noCache = false;
        exportRequested = false;
        explicitZipPath = null;

        var i = 0;
        while (i < args.Count)
        {
            var token = args[i];
            if (string.Equals(token, "--no-cache", StringComparison.Ordinal))
            {
                noCache = true;
                i++;
                continue;
            }

            if (string.Equals(token, "--export", StringComparison.Ordinal))
            {
                if (exportRequested)
                {
                    return false;
                }

                exportRequested = true;
                if (i + 1 < args.Count && !args[i + 1].StartsWith('-'))
                {
                    explicitZipPath = args[i + 1];
                    if (string.IsNullOrWhiteSpace(explicitZipPath))
                    {
                        return false;
                    }

                    i += 2;
                    continue;
                }

                i++;
                continue;
            }

            if (token.StartsWith("--export=", StringComparison.Ordinal))
            {
                if (exportRequested)
                {
                    return false;
                }

                exportRequested = true;
                explicitZipPath = token["--export=".Length..];
                if (string.IsNullOrWhiteSpace(explicitZipPath))
                {
                    return false;
                }

                i++;
                continue;
            }

            return false;
        }

        return true;
    }
}
