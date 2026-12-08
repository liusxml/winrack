using System.Text.Json.Serialization;

namespace ChonkyBird.WinRack.Cli.Output;

/// <summary>
/// Source-generated <see cref="JsonSerializerContext"/> for reflection-free WinRack CLI JSON output.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    WriteIndented = false)]
[JsonSerializable(typeof(CliErrorEnvelope))]
[JsonSerializable(typeof(CliJsonEnvelope<EnvCheckData>))]
[JsonSerializable(typeof(CliJsonEnvelope<CliVersionData>))]
[JsonSerializable(typeof(CliJsonEnvelope<CliHelpData>))]
[JsonSerializable(typeof(CliLockHolderInfo))]
[JsonSerializable(typeof(CliErrorPayload))]
[JsonSerializable(typeof(EnvCheckData))]
[JsonSerializable(typeof(CliVersionData))]
[JsonSerializable(typeof(CliHelpData))]
public partial class CliJsonContext : JsonSerializerContext;
