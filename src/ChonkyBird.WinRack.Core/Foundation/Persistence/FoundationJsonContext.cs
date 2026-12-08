using System.Text.Json.Serialization;
using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Localization;
using ChonkyBird.WinRack.Core.Foundation.Updates;

namespace ChonkyBird.WinRack.Core.Foundation.Persistence;

/// <summary>
/// Source-generated <see cref="JsonSerializerContext"/> for <c>Core.Foundation</c> models.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    WriteIndented = false)]
[JsonSerializable(typeof(WinRackErrorCode))]
[JsonSerializable(typeof(WinRackLanguage))]
[JsonSerializable(typeof(LockDomain))]
[JsonSerializable(typeof(ProcessRole))]
[JsonSerializable(typeof(AuditOutcome))]
[JsonSerializable(typeof(AuditLogEntry))]
[JsonSerializable(typeof(GitHubReleaseDto))]
public partial class FoundationJsonContext : JsonSerializerContext;
