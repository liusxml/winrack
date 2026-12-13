using VYaml.Annotations;
using VYaml.Serialization;

namespace ChonkyBird.WinRack.Core.Vfox.Config;

/// <summary>
/// Source-generated <c>VYaml</c> serializer configuration and typed DTOs for <c>vfox</c> <c>config.yaml</c>
/// (strictly zero reflection).
/// </summary>
internal static class VfoxYamlContext
{
    /// <summary>
    /// Shared <see cref="YamlSerializerOptions"/> backed by <c>VYaml</c> source-generated resolvers.
    /// </summary>
    public static YamlSerializerOptions Options { get; } = new()
    {
        Resolver = CompositeResolver.Create(
        [
            GeneratedResolver.Instance,
            BuiltinResolver.Instance,
        ]),
        NamingConvention = NamingConvention.LowerCamelCase,
    };

    /// <summary>
    /// Deserializes UTF-8 <c>config.yaml</c> bytes (without BOM) into <see cref="VfoxYamlRoot"/>.
    /// </summary>
    /// <param name="yamlUtf8Bytes">UTF-8 bytes of <c>config.yaml</c>.</param>
    /// <returns>Deserialized YAML document or <see langword="null"/> for empty/comment-only payloads.</returns>
    public static VfoxYamlRoot? Deserialize(ReadOnlyMemory<byte> yamlUtf8Bytes)
        => YamlSerializer.Deserialize<VfoxYamlRoot>(yamlUtf8Bytes, Options);
}

[YamlObject(NamingConvention.LowerCamelCase)]
internal sealed partial class VfoxYamlRoot
{
    public VfoxYamlStorage? Storage { get; set; }

    public VfoxYamlProxy? Proxy { get; set; }

    public VfoxYamlPath? Path { get; set; }

    [YamlMember("legacyVersionFile")]
    public VfoxYamlLegacyVersionFile? LegacyVersionFile { get; set; }

    public VfoxYamlRegistry? Registry { get; set; }

    public VfoxYamlDiagnostics? Diagnostics { get; set; }

    public VfoxYamlCache? Cache { get; set; }

    [YamlMember("gitignore")]
    public VfoxYamlGitIgnore? GitIgnore { get; set; }

    public VfoxYamlGithub? Github { get; set; }

    public VfoxYamlPlugin? Plugin { get; set; }
}

[YamlObject(NamingConvention.LowerCamelCase)]
internal sealed partial class VfoxYamlStorage
{
    [YamlMember("sdkPath")]
    public string? SdkPath { get; set; }
}

[YamlObject(NamingConvention.LowerCamelCase)]
internal sealed partial class VfoxYamlProxy
{
    public bool? Enable { get; set; }

    public string? Url { get; set; }
}

[YamlObject(NamingConvention.LowerCamelCase)]
internal sealed partial class VfoxYamlPath
{
    public string? Mode { get; set; }

    public List<string>? Preserve { get; set; }
}

[YamlObject(NamingConvention.LowerCamelCase)]
internal sealed partial class VfoxYamlLegacyVersionFile
{
    public bool? Enable { get; set; }

    public string? Strategy { get; set; }
}

[YamlObject(NamingConvention.LowerCamelCase)]
internal sealed partial class VfoxYamlRegistry
{
    public string? Address { get; set; }
}

[YamlObject(NamingConvention.LowerCamelCase)]
internal sealed partial class VfoxYamlDiagnostics
{
    public List<string>? Ignore { get; set; }

    [YamlMember("onUse")]
    public bool? OnUse { get; set; }
}

[YamlObject(NamingConvention.LowerCamelCase)]
internal sealed partial class VfoxYamlCache
{
    [YamlMember("availableHookDuration")]
    public string? AvailableHookDuration { get; set; }
}

[YamlObject(NamingConvention.LowerCamelCase)]
internal sealed partial class VfoxYamlGitIgnore
{
    public bool? Enable { get; set; }
}

[YamlObject(NamingConvention.LowerCamelCase)]
internal sealed partial class VfoxYamlGithub
{
    [YamlMember("baseUrl")]
    public string? BaseUrl { get; set; }
}

[YamlObject(NamingConvention.LowerCamelCase)]
internal sealed partial class VfoxYamlPlugin
{
    public VfoxYamlPluginHttp? Http { get; set; }
}

[YamlObject(NamingConvention.LowerCamelCase)]
internal sealed partial class VfoxYamlPluginHttp
{
    public string? Timeout { get; set; }

    [YamlMember("downloadTimeout")]
    public string? DownloadTimeout { get; set; }
}
