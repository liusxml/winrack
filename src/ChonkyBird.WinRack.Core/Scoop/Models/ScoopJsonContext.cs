using System.Text.Json.Serialization;

namespace ChonkyBird.WinRack.Core.Scoop.Models;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ScoopInstallMetadataDto))]
[JsonSerializable(typeof(ScoopUserConfigDto))]
internal sealed partial class ScoopJsonContext : JsonSerializerContext;
