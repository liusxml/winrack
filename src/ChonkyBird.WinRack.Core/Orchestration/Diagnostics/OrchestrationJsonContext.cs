using System.Text.Json.Serialization;

namespace ChonkyBird.WinRack.Core.Orchestration.Diagnostics;

internal sealed record SupportBundleEnvironmentPayload(
    int SchemaVersion,
    DateTimeOffset ExportedAtUtc,
    string OsDescription,
    string ProcessArchitecture,
    string RuntimeVersion,
    string DataRoot,
    string LogsDirectory,
    SupportBundleScoopSummary Scoop,
    SupportBundleVfoxSummary Vfox,
    SupportBundleAuditSummary AuditSummary);

internal sealed record SupportBundleScoopSummary(
    string? UserRoot,
    string UserRootSource,
    bool UserRootExists,
    string? GlobalRoot,
    bool GlobalRootExists,
    int InstalledAppCount,
    int BrokenAppCount,
    IReadOnlyList<SupportBundleScoopBucketItem> Buckets);

internal sealed record SupportBundleScoopBucketItem(
    string Name,
    string Fingerprint,
    int ManifestCount,
    bool IsGitRepository);

internal sealed record SupportBundleVfoxSummary(
    string? VfoxHome,
    string HomeSource,
    string? ExecutablePath,
    string ExecutableSource,
    string? Version,
    bool? IsVersionSupported,
    bool IsScoopManaged,
    string? ConfigFilePath);

internal sealed record SupportBundleAuditSummary(
    int TotalCount,
    int GuiCount,
    int CliCount,
    int UacCount,
    int SuccessCount,
    int RejectedCount,
    int FailedCount,
    DateTimeOffset? EarliestUtc,
    DateTimeOffset? LatestUtc,
    string? UnavailableReason);

internal sealed record SupportBundleDoctorPayload(
    int SchemaVersion,
    DateTimeOffset GeneratedAtUtc,
    IReadOnlyList<SupportBundleCheckupItem> CheckupItems,
    IReadOnlyList<SupportBundleExternalNoticeItem> ExternalCheckupNotices,
    string? CheckupError,
    IReadOnlyList<SupportBundlePathConflictItem> PathConflicts,
    IReadOnlyList<SupportBundleVfoxIssueItem> VfoxDoctorIssues,
    string? VfoxUnavailableReason,
    SupportBundleShortcutHealthSummary ShortcutHealth);

internal sealed record SupportBundleExternalNoticeItem(
    string CategoryKey,
    string Severity,
    string Message);

internal sealed record SupportBundleCheckupItem(
    string RuleId,
    string Category,
    string Severity,
    string Title,
    string Summary,
    bool CanAutoFix,
    bool IsDismissed,
    string? RemediationHint);

internal sealed record SupportBundlePathConflictItem(
    string CommandName,
    string WinningFilePath,
    string WinningOrigin,
    IReadOnlyList<string> ShadowedPaths,
    bool InvolvesVfox,
    bool InvolvesScoop,
    bool InvolvesWinRackRun,
    bool IsIgnoredByVfox,
    string Summary);

internal sealed record SupportBundleVfoxIssueItem(
    string Code,
    string Severity,
    string Message,
    string? SdkName,
    string? Version,
    bool IsSdkDrift,
    bool RequiresAdopt,
    bool Ignored);

internal sealed record SupportBundleShortcutHealthSummary(
    int TotalCount,
    int HealthyCount,
    int IssueCount,
    string? InspectError);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    WriteIndented = true)]
[JsonSerializable(typeof(SupportBundleEnvironmentPayload))]
[JsonSerializable(typeof(SupportBundleDoctorPayload))]
[JsonSerializable(typeof(SupportBundleExternalNoticeItem))]
internal sealed partial class OrchestrationJsonContext : JsonSerializerContext;
