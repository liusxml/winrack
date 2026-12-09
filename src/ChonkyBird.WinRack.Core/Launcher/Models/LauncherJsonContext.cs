using System.Text.Json.Serialization;

namespace ChonkyBird.WinRack.Core.Launcher.Models;

/// <summary>
/// Source-generated <see cref="JsonSerializerContext"/> for <c>Core.Launcher</c> models.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    WriteIndented = false)]
[JsonSerializable(typeof(ShortcutsDocument))]
[JsonSerializable(typeof(ShortcutEntry))]
[JsonSerializable(typeof(ShortcutCollisionReport))]
[JsonSerializable(typeof(ShortcutDiagnosticItem))]
[JsonSerializable(typeof(ShortcutReconcileResult))]
public partial class LauncherJsonContext : JsonSerializerContext;
