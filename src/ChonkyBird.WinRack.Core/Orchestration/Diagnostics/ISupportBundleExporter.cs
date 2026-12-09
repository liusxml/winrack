using ChonkyBird.WinRack.Core.Foundation.Errors;

namespace ChonkyBird.WinRack.Core.Orchestration.Diagnostics;

/// <summary>
/// Options controlling read-only generation of a sanitized WinRack diagnostic support bundle.
/// </summary>
/// <param name="LogWindowDays">Number of recent UTC calendar days of 3-role logs to include (defaults to 3 days).</param>
/// <param name="MaxRawLogBytes">Maximum total uncompressed bytes of log files included (defaults to 10 MB).</param>
/// <param name="IncludeExternalScoopCheckup">Whether to include native <c>scoop checkup</c> output inside <c>doctor.json</c>.</param>
public sealed record SupportBundleExportOptions(
    int LogWindowDays = SupportBundleExportOptions.DefaultLogWindowDays,
    long MaxRawLogBytes = SupportBundleExportOptions.DefaultMaxRawLogBytes,
    bool IncludeExternalScoopCheckup = false)
{
    /// <summary>
    /// Default rolling log collection window (3 days).
    /// </summary>
    public const int DefaultLogWindowDays = 3;

    /// <summary>
    /// Default uncompressed raw log budget across all included log files (10 MB).
    /// </summary>
    public const long DefaultMaxRawLogBytes = 10L * 1024 * 1024;
}

/// <summary>
/// Summarizes the generated sanitized diagnostic support bundle archive.
/// </summary>
/// <param name="OutputZipPath">Full normalized local path of the generated <c>.zip</c> archive.</param>
/// <param name="ExportedAtUtc">UTC timestamp when bundle generation finished.</param>
/// <param name="ZipSizeBytes">Compressed size on disk in bytes.</param>
/// <param name="TotalRawLogBytes">Total uncompressed UTF-8 byte size of included log content.</param>
/// <param name="IncludedEntries">Ordered archive entry paths written inside the <c>.zip</c>.</param>
/// <param name="IncludedLogFileCount">Count of 3-role log files included in <c>logs/</c>.</param>
/// <param name="SkippedLogFileCount">Count of log files inside the window skipped or truncated due to budget limits.</param>
/// <param name="LogsTruncated">Whether log content was capped or omitted to honor <see cref="SupportBundleExportOptions.MaxRawLogBytes"/>.</param>
/// <param name="IncludedConfigCount">Count of sanitized configuration files written under <c>configs/</c>.</param>
/// <param name="AuditTotalCount">Aggregate audit event count embedded in <c>environment.json</c>.</param>
public sealed record SupportBundleExportResult(
    string OutputZipPath,
    DateTimeOffset ExportedAtUtc,
    long ZipSizeBytes,
    long TotalRawLogBytes,
    IReadOnlyList<string> IncludedEntries,
    int IncludedLogFileCount,
    int SkippedLogFileCount,
    bool LogsTruncated,
    int IncludedConfigCount,
    int AuditTotalCount);

/// <summary>
/// Exports a strictly read-only, lock-free, double-redacted diagnostic support archive containing only whitelisted
/// environment metadata, doctor findings, recent bounded logs, and sanitized configs.
/// </summary>
public interface ISupportBundleExporter
{
    /// <summary>
    /// Builds and writes a sanitized diagnostic bundle archive to <paramref name="outputZipPath"/>.
    /// Never acquires cross-process write locks and excludes full environment tables, <c>shortcuts.json</c>
    /// private target details, and raw audit trail rows.
    /// </summary>
    /// <param name="outputZipPath">Validated local <c>.zip</c> destination path.</param>
    /// <param name="options">Optional export bounds and checkup options.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Summary of written bundle entries or structured validation/I/O failure.</returns>
    ValueTask<WinRackResult<SupportBundleExportResult>> ExportAsync(
        string outputZipPath,
        SupportBundleExportOptions? options = null,
        CancellationToken cancellationToken = default);
}
