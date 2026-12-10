using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Launcher.Models;
using ChonkyBird.WinRack.Core.Launcher.Services;
using ChonkyBird.WinRack.Core.Scoop.Checkup;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Core.Scoop.Paths;
using ChonkyBird.WinRack.Core.Scoop.Scanner;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Core.Vfox.Paths;

namespace ChonkyBird.WinRack.Core.Orchestration.Diagnostics;

/// <summary>
/// Read-only, lock-free diagnostic exporter building sanitized support <c>.zip</c> bundles via
/// <see cref="ZipArchive"/> without leaking environment tables, proxy secrets, user profiles, or shortcut private details.
/// </summary>
public sealed partial class SupportBundleExporter : ISupportBundleExporter
{
    private const int CurrentBundleSchemaVersion = 1;
    private const int MaxConfigFileBytes = 1024 * 1024;
    private const int StreamReadChunkBytes = 16 * 1024;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly IWinRackPathProvider _pathProvider;
    private readonly IScoopPathResolver _scoopPathResolver;
    private readonly IVfoxPathResolver _vfoxPathResolver;
    private readonly ICheckupEngine _checkupEngine;
    private readonly IPathConflictAnalyzer _pathConflictAnalyzer;
    private readonly IShortcutCatalogService _shortcutCatalogService;
    private readonly IAuditLogWriter? _auditLogWriter;
    private readonly WinRackSettingsStore? _settingsStore;
    private readonly IScoopScanner? _scoopScanner;
    private readonly TimeProvider _timeProvider;
    private readonly string _userProfileDirectory;

    /// <summary>
    /// Initializes a new instance of <see cref="SupportBundleExporter"/>.
    /// </summary>
    /// <param name="pathProvider">WinRack path provider.</param>
    /// <param name="scoopPathResolver">Scoop path resolver.</param>
    /// <param name="vfoxPathResolver"><c>vfox</c> path resolver.</param>
    /// <param name="checkupEngine">Read-only Checkup rule evaluator.</param>
    /// <param name="pathConflictAnalyzer">Read-only <c>PATH</c> conflict analyzer.</param>
    /// <param name="shortcutCatalogService">Read-only shortcut health inspector (only counts are exported).</param>
    /// <param name="auditLogWriter">Optional audit reader providing count-only metrics.</param>
    /// <param name="settingsStore">Optional settings store providing custom root overrides.</param>
    /// <param name="scoopScanner">Optional Scoop scanner providing installed app and bucket summaries.</param>
    /// <param name="timeProvider">Optional injectable clock; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="userProfileOverride">Optional user profile root override for testing profile anonymization.</param>
    public SupportBundleExporter(
        IWinRackPathProvider pathProvider,
        IScoopPathResolver scoopPathResolver,
        IVfoxPathResolver vfoxPathResolver,
        ICheckupEngine checkupEngine,
        IPathConflictAnalyzer pathConflictAnalyzer,
        IShortcutCatalogService shortcutCatalogService,
        IAuditLogWriter? auditLogWriter = null,
        WinRackSettingsStore? settingsStore = null,
        IScoopScanner? scoopScanner = null,
        TimeProvider? timeProvider = null,
        string? userProfileOverride = null)
    {
        ArgumentNullException.ThrowIfNull(pathProvider);
        ArgumentNullException.ThrowIfNull(scoopPathResolver);
        ArgumentNullException.ThrowIfNull(vfoxPathResolver);
        ArgumentNullException.ThrowIfNull(checkupEngine);
        ArgumentNullException.ThrowIfNull(pathConflictAnalyzer);
        ArgumentNullException.ThrowIfNull(shortcutCatalogService);

        _pathProvider = pathProvider;
        _scoopPathResolver = scoopPathResolver;
        _vfoxPathResolver = vfoxPathResolver;
        _checkupEngine = checkupEngine;
        _pathConflictAnalyzer = pathConflictAnalyzer;
        _shortcutCatalogService = shortcutCatalogService;
        _auditLogWriter = auditLogWriter;
        _settingsStore = settingsStore;
        _scoopScanner = scoopScanner;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _userProfileDirectory = string.IsNullOrWhiteSpace(userProfileOverride)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : userProfileOverride.Trim();
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<SupportBundleExportResult>> ExportAsync(
        string outputZipPath,
        SupportBundleExportOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return WinRackResult.Fail<SupportBundleExportResult>(
                WinRackErrorCode.Cancelled,
                "Support bundle export was cancelled.");
        }

        if (!TryValidateZipDestination(outputZipPath, out var normalizedZipPath, out var validationError))
        {
            return WinRackResult.Fail<SupportBundleExportResult>(WinRackErrorCode.ValidationFailed, validationError);
        }

        var effectiveOptions = options ?? new SupportBundleExportOptions();
        if (effectiveOptions.LogWindowDays <= 0
            || effectiveOptions.MaxRawLogBytes <= 0
            || effectiveOptions.MaxRawLogBytes > SupportBundleExportOptions.DefaultMaxRawLogBytes)
        {
            return WinRackResult.Fail<SupportBundleExportResult>(
                WinRackErrorCode.ValidationFailed,
                $"Support bundle log window days must be positive and max raw log byte budget must not exceed {SupportBundleExportOptions.DefaultMaxRawLogBytes} bytes.");
        }

        var exportedAtUtc = _timeProvider.GetUtcNow();
        WinRackSettings settings;
        ScoopRootResolution? scoopRoots;
        VfoxEnvironmentInfo? vfoxEnv;
        SupportBundleAuditSummary auditSummary;
        WinRackResult<CheckupReport> checkupOutcome;
        WinRackResult<PathConflictAnalysisReport> pathAnalysisOutcome;
        WinRackResult<IReadOnlyList<ShortcutDiagnosticItem>> shortcutHealthOutcome;

        try
        {
            settings = await TryLoadSettingsWithoutBlockingAsync(cancellationToken).ConfigureAwait(false);
            scoopRoots = TryResolveScoopRoots(settings);
            vfoxEnv = await TryResolveVfoxEnvironmentAsync(settings, cancellationToken).ConfigureAwait(false);
            auditSummary = await BuildAuditSummaryAsync(cancellationToken).ConfigureAwait(false);
            checkupOutcome = await _checkupEngine.RunWithSettingsAsync(
                    settings,
                    effectiveOptions.IncludeExternalScoopCheckup,
                    cancellationToken)
                .ConfigureAwait(false);
            pathAnalysisOutcome = await _pathConflictAnalyzer.AnalyzeWithSettingsAsync(
                    settings,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            shortcutHealthOutcome = await _shortcutCatalogService.InspectHealthAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return WinRackResult.Fail<SupportBundleExportResult>(
                WinRackErrorCode.Cancelled,
                "Support bundle export was cancelled.");
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return WinRackResult.Fail<SupportBundleExportResult>(
                WinRackErrorCode.Cancelled,
                "Support bundle export was cancelled.");
        }

        var environmentPayload = BuildEnvironmentPayload(
            exportedAtUtc,
            scoopRoots,
            vfoxEnv,
            auditSummary);
        var doctorPayload = BuildDoctorPayload(
            exportedAtUtc,
            checkupOutcome,
            pathAnalysisOutcome,
            shortcutHealthOutcome);

        var parentDir = Path.GetDirectoryName(normalizedZipPath)!;
        var tempZipPath = $"{normalizedZipPath}.tmp.{Guid.NewGuid():N}";
        var movedToDestination = false;

        try
        {
            Directory.CreateDirectory(parentDir);

            var includedEntries = new List<string>();
            int includedLogCount;
            int skippedLogCount;
            bool logsTruncated;
            long totalRawLogBytes;
            int includedConfigCount;

            await using (var archiveStream = new FileStream(
                tempZipPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 16 * 1024,
                useAsync: true))
            {
                using var archive = new ZipArchive(archiveStream, ZipArchiveMode.Create, leaveOpen: false);

                await WriteSanitizedJsonEntryAsync(
                    archive,
                    "environment.json",
                    environmentPayload,
                    OrchestrationJsonContext.Default.SupportBundleEnvironmentPayload,
                    includedEntries,
                    cancellationToken).ConfigureAwait(false);

                await WriteSanitizedJsonEntryAsync(
                    archive,
                    "doctor.json",
                    doctorPayload,
                    OrchestrationJsonContext.Default.SupportBundleDoctorPayload,
                    includedEntries,
                    cancellationToken).ConfigureAwait(false);

                includedConfigCount = await WriteWhitelistedConfigsAsync(
                    archive,
                    vfoxEnv,
                    includedEntries,
                    cancellationToken).ConfigureAwait(false);

                (includedLogCount, skippedLogCount, logsTruncated, totalRawLogBytes) =
                    await WriteBoundedRecentLogsAsync(
                        archive,
                        exportedAtUtc,
                        effectiveOptions.LogWindowDays,
                        effectiveOptions.MaxRawLogBytes,
                        includedEntries,
                        cancellationToken).ConfigureAwait(false);
            }

            File.Move(tempZipPath, normalizedZipPath, overwrite: true);
            movedToDestination = true;

            var zipSizeBytes = new FileInfo(normalizedZipPath).Length;
            return WinRackResult.Ok(new SupportBundleExportResult(
                normalizedZipPath,
                exportedAtUtc,
                zipSizeBytes,
                totalRawLogBytes,
                includedEntries,
                includedLogCount,
                skippedLogCount,
                logsTruncated,
                includedConfigCount,
                auditSummary.TotalCount));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return WinRackResult.Fail<SupportBundleExportResult>(
                WinRackErrorCode.Cancelled,
                "Support bundle export was cancelled.");
        }
        catch (IOException ex)
        {
            return WinRackResult.Fail<SupportBundleExportResult>(
                WinRackErrorCode.GeneralError,
                SanitizeForBundle(ex.Message));
        }
        catch (UnauthorizedAccessException ex)
        {
            return WinRackResult.Fail<SupportBundleExportResult>(
                WinRackErrorCode.GeneralError,
                SanitizeForBundle(ex.Message));
        }
        finally
        {
            if (!movedToDestination)
            {
                TryDeleteFileBestEffort(tempZipPath);
            }
        }
    }

    internal static string RedactCredentialsIncludingTokenUserInfo(string input)
        => SensitiveDataRedactor.Redact(input);

    private string SanitizeForBundle(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        var redacted = RedactCredentialsIncludingTokenUserInfo(raw);
        return SensitiveDataRedactor.AnonymizeUserProfile(redacted, _userProfileDirectory);
    }

    private string? SanitizeNullable(string? raw)
        => raw is null ? null : SanitizeForBundle(raw);

    private static bool TryValidateZipDestination(
        string? outputZipPath,
        out string normalizedZipPath,
        out string errorMessage)
    {
        normalizedZipPath = string.Empty;
        if (!LocalPathGuard.TryNormalizeLocalPath(outputZipPath, out normalizedZipPath))
        {
            errorMessage = "Support bundle path must be a valid local drive path.";
            return false;
        }

        if (!string.Equals(Path.GetExtension(normalizedZipPath), ".zip", StringComparison.OrdinalIgnoreCase))
        {
            errorMessage = "Support bundle destination path must end with .zip.";
            return false;
        }

        var parentDir = Path.GetDirectoryName(normalizedZipPath);
        if (string.IsNullOrEmpty(parentDir))
        {
            errorMessage = "Support bundle destination path must specify a target directory.";
            return false;
        }

        if (!IsSafeExistingAncestorDirectory(parentDir))
        {
            errorMessage = "Support bundle destination directory resolves through an unsafe path or reparse target.";
            return false;
        }

        if (!TryGetExistingPathAttributes(normalizedZipPath, out var destExists, out var destAttributes, out var attrError))
        {
            errorMessage = attrError;
            return false;
        }

        if (destExists)
        {
            if ((destAttributes & FileAttributes.ReparsePoint) != 0)
            {
                errorMessage = "Support bundle destination path cannot point to a symbolic link or reparse point.";
                return false;
            }

            if ((destAttributes & FileAttributes.Directory) != 0)
            {
                errorMessage = "Support bundle destination path points to an existing directory.";
                return false;
            }
        }

        errorMessage = string.Empty;
        return true;
    }

    private static bool TryGetExistingPathAttributes(
        string path,
        out bool exists,
        out FileAttributes attributes,
        out string errorMessage)
    {
        try
        {
            attributes = File.GetAttributes(path);
            exists = true;
            errorMessage = string.Empty;
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            attributes = default;
            exists = false;
            errorMessage = string.Empty;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            attributes = default;
            exists = false;
            errorMessage = ex.Message;
            return false;
        }
    }

    private static bool IsSafeExistingAncestorDirectory(string directoryPath)
    {
        var current = directoryPath;
        while (!string.IsNullOrEmpty(current))
        {
            if (!TryGetExistingPathAttributes(current, out var exists, out var attrs, out _))
            {
                return false;
            }

            if (exists)
            {
                if ((attrs & FileAttributes.Directory) == 0)
                {
                    return false;
                }

                return LocalPathGuard.IsSafeLocalDirectoryTarget(current);
            }

            current = Path.GetDirectoryName(current);
        }

        return false;
    }

    private async ValueTask<WinRackSettings> TryLoadSettingsWithoutBlockingAsync(CancellationToken cancellationToken)
    {
        var loadResult = _settingsStore is not null
            ? await _settingsStore.LoadReadOnlyNoRepairAsync(cancellationToken).ConfigureAwait(false)
            : await WinRackSettingsStore.LoadReadOnlyNoRepairFromPathAsync(_pathProvider.SettingsFilePath, cancellationToken)
                .ConfigureAwait(false);
        if (loadResult.TryGetSuccess(out var loaded))
        {
            return loaded.Settings;
        }

        if (loadResult.TryGetFailure(out var failure)
            && failure.Code == WinRackErrorCode.Cancelled
            && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        return WinRackSettings.CreateDefault();
    }

    private ScoopRootResolution? TryResolveScoopRoots(WinRackSettings? settings)
    {
        var result = _scoopPathResolver.Resolve(settings);
        return result.TryGetSuccess(out var roots) ? roots : null;
    }

    private async ValueTask<VfoxEnvironmentInfo?> TryResolveVfoxEnvironmentAsync(
        WinRackSettings? settings,
        CancellationToken cancellationToken)
    {
        var probeResult = await _vfoxPathResolver.ProbeAsync(settings, cancellationToken).ConfigureAwait(false);
        if (probeResult.TryGetSuccess(out var probed))
        {
            return probed;
        }

        if (probeResult.TryGetFailure(out var failure)
            && failure.Code == WinRackErrorCode.Cancelled
            && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        var fallback = _vfoxPathResolver.ResolvePaths(settings);
        return fallback.TryGetSuccess(out var env) ? env : null;
    }

    private async ValueTask<SupportBundleAuditSummary> BuildAuditSummaryAsync(CancellationToken cancellationToken)
    {
        if (_auditLogWriter is null)
        {
            return new SupportBundleAuditSummary(0, 0, 0, 0, 0, 0, 0, null, null, "Audit log writer unavailable.");
        }

        var readResult = await _auditLogWriter.ReadMergedAsync(limit: null, cancellationToken).ConfigureAwait(false);
        if (!readResult.TryGetSuccess(out var entries))
        {
            readResult.TryGetFailure(out var failure);
            return new SupportBundleAuditSummary(0, 0, 0, 0, 0, 0, 0, null, null, SanitizeNullable(failure.Detail));
        }

        if (entries.Count == 0)
        {
            return new SupportBundleAuditSummary(0, 0, 0, 0, 0, 0, 0, null, null, null);
        }

        var guiCount = 0;
        var cliCount = 0;
        var uacCount = 0;
        var successCount = 0;
        var rejectedCount = 0;
        var failedCount = 0;
        var minUtc = DateTimeOffset.MaxValue;
        var maxUtc = DateTimeOffset.MinValue;

        foreach (var entry in entries)
        {
            switch (entry.Role)
            {
                case ProcessRole.Gui:
                    guiCount++;
                    break;
                case ProcessRole.Cli:
                    cliCount++;
                    break;
                case ProcessRole.Uac:
                    uacCount++;
                    break;
            }

            switch (entry.Outcome)
            {
                case AuditOutcome.Success:
                    successCount++;
                    break;
                case AuditOutcome.Rejected:
                    rejectedCount++;
                    break;
                case AuditOutcome.Failed:
                    failedCount++;
                    break;
            }

            if (entry.TimestampUtc < minUtc)
            {
                minUtc = entry.TimestampUtc;
            }

            if (entry.TimestampUtc > maxUtc)
            {
                maxUtc = entry.TimestampUtc;
            }
        }

        return new SupportBundleAuditSummary(
            entries.Count,
            guiCount,
            cliCount,
            uacCount,
            successCount,
            rejectedCount,
            failedCount,
            minUtc,
            maxUtc,
            null);
    }

    private SupportBundleEnvironmentPayload BuildEnvironmentPayload(
        DateTimeOffset exportedAtUtc,
        ScoopRootResolution? scoopRoots,
        VfoxEnvironmentInfo? vfoxEnv,
        SupportBundleAuditSummary auditSummary)
    {
        var installedCount = 0;
        var brokenCount = 0;
        List<SupportBundleScoopBucketItem> bucketItems = [];

        if (_scoopScanner is not null && scoopRoots is not null)
        {
            var installed = _scoopScanner.ScanInstalledApps(scoopRoots);
            installedCount = installed.Count;
            brokenCount = installed.Count(static app => app.IsBroken);

            bucketItems = _scoopScanner.ScanBuckets(scoopRoots)
                .Select(b => new SupportBundleScoopBucketItem(b.Name, b.Fingerprint, b.ManifestCount, b.IsGitRepository))
                .ToList();
        }

        var scoopSummary = new SupportBundleScoopSummary(
            SanitizeNullable(scoopRoots?.UserRoot),
            scoopRoots?.UserRootSource.ToString() ?? nameof(ScoopRootSource.None),
            scoopRoots?.UserRootExists ?? false,
            SanitizeNullable(scoopRoots?.GlobalRoot),
            scoopRoots?.GlobalRootExists ?? false,
            installedCount,
            brokenCount,
            bucketItems);

        var vfoxSummary = new SupportBundleVfoxSummary(
            SanitizeNullable(vfoxEnv?.VfoxHome),
            vfoxEnv?.HomeSource.ToString() ?? nameof(VfoxHomeSource.None),
            SanitizeNullable(vfoxEnv?.ExecutablePath),
            vfoxEnv?.ExecutableSource.ToString() ?? nameof(VfoxExecutableSource.None),
            vfoxEnv?.Version?.ToString(),
            vfoxEnv?.Version is not null ? vfoxEnv.IsVersionSupported : null,
            vfoxEnv?.IsScoopManaged ?? false,
            SanitizeNullable(vfoxEnv?.ConfigFilePath));

        return new SupportBundleEnvironmentPayload(
            CurrentBundleSchemaVersion,
            exportedAtUtc,
            SanitizeForBundle(RuntimeInformation.OSDescription),
            RuntimeInformation.ProcessArchitecture.ToString(),
            RuntimeInformation.FrameworkDescription,
            SanitizeForBundle(_pathProvider.DataRoot),
            SanitizeForBundle(_pathProvider.LogsDirectory),
            scoopSummary,
            vfoxSummary,
            auditSummary);
    }

    private SupportBundleDoctorPayload BuildDoctorPayload(
        DateTimeOffset generatedAtUtc,
        WinRackResult<CheckupReport> checkupOutcome,
        WinRackResult<PathConflictAnalysisReport> pathAnalysisOutcome,
        WinRackResult<IReadOnlyList<ShortcutDiagnosticItem>> shortcutHealthOutcome)
    {
        List<SupportBundleCheckupItem> checkupItems = [];
        List<SupportBundleExternalNoticeItem> externalNotices = [];
        string? checkupError = null;
        if (checkupOutcome.TryGetSuccess(out var checkupReport))
        {
            checkupItems = checkupReport.Items
                .Select(item => new SupportBundleCheckupItem(
                    item.RuleId,
                    item.Category.ToString(),
                    item.Severity.ToString(),
                    item.Title,
                    SanitizeForBundle(item.Summary),
                    item.CanAutoFix,
                    item.IsDismissed,
                    SanitizeNullable(item.RemediationHint)))
                .ToList();

            externalNotices = checkupReport.ExternalCheckupNotices
                .Select(notice => new SupportBundleExternalNoticeItem(
                    notice.CategoryKey,
                    notice.Severity.ToString(),
                    SanitizeForBundle(notice.Message)))
                .ToList();
        }
        else if (checkupOutcome.TryGetFailure(out var failure))
        {
            checkupError = SanitizeNullable(failure.Detail) ?? failure.Code.ToCodeString();
        }

        List<SupportBundlePathConflictItem> pathConflicts = [];
        List<SupportBundleVfoxIssueItem> vfoxIssues = [];
        string? vfoxUnavailableReason = null;

        if (pathAnalysisOutcome.TryGetSuccess(out var analysisReport))
        {
            pathConflicts = analysisReport.Conflicts
                .Select(conflict => new SupportBundlePathConflictItem(
                    conflict.CommandName,
                    SanitizeForBundle(conflict.WinningEntry.FilePath),
                    conflict.WinningEntry.Origin.ToString(),
                    conflict.ShadowedEntries.Select(e => SanitizeForBundle(e.FilePath)).ToArray(),
                    conflict.InvolvesVfox,
                    conflict.InvolvesScoop,
                    conflict.InvolvesWinRackRun,
                    conflict.IsIgnoredByVfox,
                    SanitizeForBundle(conflict.Summary)))
                .ToList();

            vfoxIssues = analysisReport.VfoxDoctorIssues
                .Select(issue => new SupportBundleVfoxIssueItem(
                    issue.Code,
                    issue.Severity.ToString(),
                    SanitizeForBundle(issue.Message),
                    issue.SdkName,
                    issue.Version,
                    issue.IsSdkDrift,
                    issue.RequiresAdopt,
                    issue.Ignored))
                .ToList();

            vfoxUnavailableReason = SanitizeNullable(analysisReport.VfoxUnavailableReason);
        }
        else if (pathAnalysisOutcome.TryGetFailure(out var analysisFailure))
        {
            vfoxUnavailableReason = SanitizeNullable(analysisFailure.Detail) ?? analysisFailure.Code.ToCodeString();
        }

        var shortcutSummary = BuildShortcutHealthSummary(shortcutHealthOutcome);

        return new SupportBundleDoctorPayload(
            CurrentBundleSchemaVersion,
            generatedAtUtc,
            checkupItems,
            externalNotices,
            checkupError,
            pathConflicts,
            vfoxIssues,
            vfoxUnavailableReason,
            shortcutSummary);
    }

    private SupportBundleShortcutHealthSummary BuildShortcutHealthSummary(
        WinRackResult<IReadOnlyList<ShortcutDiagnosticItem>> outcome)
    {
        if (outcome.TryGetSuccess(out var items))
        {
            var healthy = items.Count(static item => item.Status == ShortcutHealthStatus.Healthy);
            return new SupportBundleShortcutHealthSummary(items.Count, healthy, items.Count - healthy, null);
        }

        outcome.TryGetFailure(out var failure);
        return new SupportBundleShortcutHealthSummary(0, 0, 0, SanitizeNullable(failure.Detail) ?? failure.Code.ToCodeString());
    }

    private async Task WriteSanitizedJsonEntryAsync<T>(
        ZipArchive archive,
        string entryName,
        T payload,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo,
        List<string> includedEntries,
        CancellationToken cancellationToken)
    {
        var rawJson = JsonSerializer.Serialize(payload, typeInfo);
        var sanitizedJson = SanitizeForBundle(rawJson);
        await WriteZipTextEntryAsync(archive, entryName, sanitizedJson, includedEntries, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<int> WriteWhitelistedConfigsAsync(
        ZipArchive archive,
        VfoxEnvironmentInfo? vfoxEnv,
        List<string> includedEntries,
        CancellationToken cancellationToken)
    {
        var configCandidates = new List<(string EntryName, string? SourcePath)>
        {
            ("configs/settings.json", _pathProvider.SettingsFilePath),
            ("configs/scoop-config.json", _scoopPathResolver.GetScoopConfigFilePath()),
            ("configs/vfox-config.yaml", vfoxEnv?.ConfigFilePath),
        };

        if (vfoxEnv is not null &&
            !string.IsNullOrWhiteSpace(vfoxEnv.SharedConfigFilePath) &&
            !string.Equals(vfoxEnv.SharedConfigFilePath, vfoxEnv.ConfigFilePath, StringComparison.OrdinalIgnoreCase))
        {
            configCandidates.Add(("configs/vfox-shared-config.yaml", vfoxEnv.SharedConfigFilePath));
        }

        var writtenCount = 0;
        foreach (var (entryName, rawPath) in configCandidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!LocalPathGuard.TryNormalizeLocalPath(rawPath, out var safePath) || !File.Exists(safePath))
            {
                continue;
            }

            var read = await TryReadBoundedTextSharedAsync(safePath, MaxConfigFileBytes, cancellationToken)
                .ConfigureAwait(false);
            if (read is null || read.Value.WasTruncated)
            {
                continue;
            }

            string? sanitized = entryName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                ? TrySanitizeJsonConfig(read.Value.Text)
                : SanitizeForBundle(read.Value.Text);
            if (sanitized is null)
            {
                continue;
            }

            await WriteZipTextEntryAsync(archive, entryName, sanitized, includedEntries, cancellationToken)
                .ConfigureAwait(false);
            writtenCount++;
        }

        return writtenCount;
    }

    private string? TrySanitizeJsonConfig(string rawJson)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(
                rawJson,
                documentOptions: new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowDuplicateProperties = false,
                });
        }
        catch (JsonException)
        {
            return null;
        }
        catch (ArgumentException)
        {
            return null;
        }

        if (root is null)
        {
            return null;
        }

        var sanitizedRoot = SanitizeJsonNode(root);
        if (sanitizedRoot is null)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            sanitizedRoot.WriteTo(writer);
        }

        return Utf8NoBom.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private JsonNode? SanitizeJsonNode(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return null;

            case JsonObject obj:
            {
                var copy = new JsonObject();
                foreach (var property in obj)
                {
                    if (string.Equals(property.Key, "protectedUrlBase64", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    copy[SanitizeForBundle(property.Key)] = SanitizeJsonNode(property.Value);
                }

                return copy;
            }

            case JsonArray array:
            {
                var copy = new JsonArray();
                foreach (var item in array)
                {
                    copy.Add(SanitizeJsonNode(item));
                }

                return copy;
            }

            case JsonValue value when value.GetValueKind() == JsonValueKind.String
                && value.TryGetValue<string>(out var stringValue):
                return JsonValue.Create(SanitizeForBundle(stringValue));

            default:
                return node.DeepClone();
        }
    }

    private async Task<(int IncludedCount, int SkippedCount, bool LogsTruncated, long TotalRawBytes)> WriteBoundedRecentLogsAsync(
        ZipArchive archive,
        DateTimeOffset exportedAtUtc,
        int logWindowDays,
        long maxRawLogBytes,
        List<string> includedEntries,
        CancellationToken cancellationToken)
    {
        if (!LocalPathGuard.TryNormalizeLocalPath(_pathProvider.LogsDirectory, out var safeLogsDir) ||
            !Directory.Exists(safeLogsDir))
        {
            return (0, 0, false, 0);
        }

        var todayDate = DateOnly.FromDateTime(exportedAtUtc.UtcDateTime);
        var maxBackwardDays = todayDate.DayNumber - DateOnly.MinValue.DayNumber;
        var daysToSubtract = Math.Min(logWindowDays - 1, maxBackwardDays);
        var minDate = todayDate.AddDays(-daysToSubtract);
        var candidates = DiscoverWindowedLogsNewestFirst(safeLogsDir, minDate, todayDate);

        var includedCount = 0;
        var skippedCount = 0;
        var logsTruncated = false;
        long totalRawBytes = 0;

        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var remainingBudget = maxRawLogBytes - totalRawBytes;
            if (remainingBudget <= 0)
            {
                skippedCount++;
                logsTruncated = true;
                continue;
            }

            var logSlice = await TryReadNewestLogSliceAsync(candidate.FullPath, remainingBudget, cancellationToken)
                .ConfigureAwait(false);
            if (logSlice is null)
            {
                skippedCount++;
                continue;
            }

            var sanitizedText = SanitizeForBundle(logSlice.Value.Text);
            var sanitizedBytes = TrimLeadingBytesToFitBudget(
                Utf8NoBom.GetBytes(sanitizedText),
                remainingBudget,
                out var trimmedForBudget);

            if (sanitizedBytes.Length == 0)
            {
                skippedCount++;
                logsTruncated = true;
                continue;
            }

            if (logSlice.Value.WasTruncated || trimmedForBudget)
            {
                logsTruncated = true;
            }

            var entryPath = $"logs/{candidate.FileName}";
            await WriteZipBytesEntryAsync(archive, entryPath, sanitizedBytes, includedEntries, cancellationToken)
                .ConfigureAwait(false);

            totalRawBytes += sanitizedBytes.Length;
            includedCount++;
        }

        return (includedCount, skippedCount, logsTruncated, totalRawBytes);
    }

    private static List<LogCandidate> DiscoverWindowedLogsNewestFirst(string safeLogsDir, DateOnly minDate, DateOnly maxDate)
    {
        var candidates = new List<LogCandidate>();

        try
        {
            foreach (var filePath in Directory.EnumerateFiles(safeLogsDir, "winrack-*.log", SearchOption.TopDirectoryOnly))
            {
                var fileName = Path.GetFileName(filePath);
                var match = RoleLogFileNameRegex().Match(fileName);
                if (!match.Success)
                {
                    continue;
                }

                if (!DateOnly.TryParseExact(match.Groups[1].Value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var fileDate) ||
                    fileDate < minDate ||
                    fileDate > maxDate)
                {
                    continue;
                }

                var sequence = 0;
                if (match.Groups[2].Success)
                {
                    _ = int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out sequence);
                }

                var lastWriteUtc = File.GetLastWriteTimeUtc(filePath);
                candidates.Add(new LogCandidate(filePath, fileName, fileDate, sequence, lastWriteUtc));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ignore transient directory enumeration failures.
        }

        return candidates
            .OrderByDescending(static item => item.FileDate)
            .ThenByDescending(static item => item.LastWriteUtc)
            .ThenByDescending(static item => item.Sequence)
            .ThenBy(static item => item.FileName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static async ValueTask<(string Text, bool WasTruncated)?> TryReadBoundedTextSharedAsync(
        string safePath,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = new FileStream(
                safePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096,
                useAsync: true);

            var (buffer, wasTruncated) = await ReadLeadingBoundedBytesAsync(stream, maxBytes, cancellationToken)
                .ConfigureAwait(false);
            return (DecodeUtf8WithoutBom(buffer), wasTruncated);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static async ValueTask<(string Text, bool WasTruncated)?> TryReadNewestLogSliceAsync(
        string safePath,
        long remainingBudget,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = new FileStream(
                safePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 16 * 1024,
                useAsync: true);

            var cappedReadBytes = (int)Math.Min(remainingBudget, int.MaxValue);
            var wasTruncated = false;

            if (stream.CanSeek && stream.Length > cappedReadBytes)
            {
                stream.Seek(-cappedReadBytes, SeekOrigin.End);
                wasTruncated = true;
            }

            var (bytes, hitCap) = await ReadLeadingBoundedBytesAsync(stream, cappedReadBytes, cancellationToken)
                .ConfigureAwait(false);
            if (hitCap)
            {
                wasTruncated = true;
            }

            if (wasTruncated && bytes.Length > 0)
            {
                var newlineIndex = Array.IndexOf(bytes, (byte)'\n');
                if (newlineIndex >= 0 && newlineIndex + 1 < bytes.Length)
                {
                    bytes = bytes[(newlineIndex + 1)..];
                }
            }

            return (DecodeUtf8WithoutBom(bytes), wasTruncated);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static async ValueTask<(byte[] Bytes, bool HitCap)> ReadLeadingBoundedBytesAsync(
        Stream stream,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        using var memory = new MemoryStream();
        var chunk = new byte[Math.Min(StreamReadChunkBytes, Math.Max(1, maxBytes))];
        var hitCap = false;

        while (memory.Length < maxBytes)
        {
            var toRead = Math.Min(chunk.Length, maxBytes - (int)memory.Length);
            var readCount = await stream.ReadAsync(chunk.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
            if (readCount == 0)
            {
                return (memory.ToArray(), false);
            }

            await memory.WriteAsync(chunk.AsMemory(0, readCount), cancellationToken).ConfigureAwait(false);
        }

        var extraProbe = new byte[1];
        if (await stream.ReadAsync(extraProbe.AsMemory(0, 1), cancellationToken).ConfigureAwait(false) > 0)
        {
            hitCap = true;
        }

        return (memory.ToArray(), hitCap);
    }

    private static byte[] TrimLeadingBytesToFitBudget(byte[] utf8Bytes, long remainingBudget, out bool wasTrimmed)
    {
        if (utf8Bytes.Length <= remainingBudget)
        {
            wasTrimmed = false;
            return utf8Bytes;
        }

        wasTrimmed = true;
        var budget = (int)Math.Min(remainingBudget, int.MaxValue);
        if (budget <= 0)
        {
            return [];
        }

        var startIndex = utf8Bytes.Length - budget;
        var newlineAfterStart = Array.IndexOf(utf8Bytes, (byte)'\n', startIndex);
        if (newlineAfterStart >= startIndex && newlineAfterStart + 1 < utf8Bytes.Length)
        {
            startIndex = newlineAfterStart + 1;
        }
        else
        {
            // Advance past UTF-8 continuation bytes (10xxxxxx) if we cannot align on a newline.
            while (startIndex < utf8Bytes.Length && (utf8Bytes[startIndex] & 0b1100_0000) == 0b1000_0000)
            {
                startIndex++;
            }
        }

        return startIndex >= utf8Bytes.Length ? [] : utf8Bytes[startIndex..];
    }

    private static string DecodeUtf8WithoutBom(byte[] bytes)
    {
        var span = bytes.AsSpan();
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
        {
            span = span[3..];
        }

        return Utf8NoBom.GetString(span);
    }

    private static async Task WriteZipTextEntryAsync(
        ZipArchive archive,
        string entryName,
        string text,
        List<string> includedEntries,
        CancellationToken cancellationToken)
    {
        var bytes = Utf8NoBom.GetBytes(text);
        await WriteZipBytesEntryAsync(archive, entryName, bytes, includedEntries, cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteZipBytesEntryAsync(
        ZipArchive archive,
        string entryName,
        byte[] utf8Bytes,
        List<string> includedEntries,
        CancellationToken cancellationToken)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        await using var entryStream = await entry.OpenAsync(cancellationToken).ConfigureAwait(false);
        await entryStream.WriteAsync(utf8Bytes, cancellationToken).ConfigureAwait(false);
        includedEntries.Add(entryName);
    }

    private static void TryDeleteFileBestEffort(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of abandoned temp zip archive.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup of abandoned temp zip archive.
        }
    }

    [GeneratedRegex(
        @"^winrack-(?:gui|cli|uac)-(\d{8})(?:-(\d+))?\.log$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 500)]
    private static partial Regex RoleLogFileNameRegex();

    private readonly record struct LogCandidate(
        string FullPath,
        string FileName,
        DateOnly FileDate,
        int Sequence,
        DateTime LastWriteUtc);
}
