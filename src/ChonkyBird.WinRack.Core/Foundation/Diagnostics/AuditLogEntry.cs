using System.Text.Json.Serialization;
using ChonkyBird.WinRack.Core.Foundation.Errors;

namespace ChonkyBird.WinRack.Core.Foundation.Diagnostics;

/// <summary>
/// Outcome status recorded in JSONL operational audit entries.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<AuditOutcome>))]
public enum AuditOutcome
{
    /// <summary>
    /// Operation completed successfully.
    /// </summary>
    [JsonStringEnumMemberName("Success")]
    Success = 0,

    /// <summary>
    /// Operation was blocked by policy guard or user rejection.
    /// </summary>
    [JsonStringEnumMemberName("Rejected")]
    Rejected = 1,

    /// <summary>
    /// Operation attempted execution and failed.
    /// </summary>
    [JsonStringEnumMemberName("Failed")]
    Failed = 2,
}

/// <summary>
/// Structured audit log record serialized one line per entry into role-sharded JSONL files.
/// </summary>
/// <param name="TimestampUtc">UTC timestamp when the operation occurred.</param>
/// <param name="Role">Process role that recorded the entry.</param>
/// <param name="Operation">Operation identifier (for example, <c>app.install</c>).</param>
/// <param name="Target">Primary target identifier.</param>
/// <param name="Outcome">Recorded outcome status.</param>
/// <param name="ErrorCode">Canonical WinRack error code (<see cref="WinRackErrorCode.None"/> on success).</param>
/// <param name="Detail">Optional redacted diagnostic summary.</param>
public sealed record AuditLogEntry(
    DateTimeOffset TimestampUtc,
    ProcessRole Role,
    string Operation,
    string Target,
    AuditOutcome Outcome,
    WinRackErrorCode ErrorCode,
    string? Detail = null);
