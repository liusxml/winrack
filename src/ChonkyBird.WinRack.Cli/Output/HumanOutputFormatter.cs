using System.Globalization;
using System.Text;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Localization;

namespace ChonkyBird.WinRack.Cli.Output;

/// <summary>
/// Formats localized human-readable CLI help, probe reports, and structured error diagnostics.
/// </summary>
public static class HumanOutputFormatter
{
    /// <summary>
    /// Formats the localized CLI usage banner and command reference.
    /// </summary>
    /// <param name="culture">Optional UI culture override.</param>
    /// <returns>Human-readable help text.</returns>
    public static string FormatHelp(CultureInfo? culture = null)
    {
        var header = CoreErrorMessageProvider.GetString("CliUsageHeader", culture);
        var commands = CoreErrorMessageProvider.GetString("CliUsageCommands", culture);
        return $"{header}\n\n{commands}";
    }

    /// <summary>
    /// Formats the product version string for human output.
    /// </summary>
    /// <param name="version">Version metadata payload.</param>
    /// <returns>Single-line version string.</returns>
    public static string FormatVersion(CliVersionData version)
    {
        ArgumentNullException.ThrowIfNull(version);
        return $"{version.Product} {version.Version}";
    }

    /// <summary>
    /// Formats <see cref="EnvCheckData"/> using localized labels.
    /// </summary>
    /// <param name="data">Environment probe result.</param>
    /// <param name="culture">Optional UI culture override.</param>
    /// <returns>Multi-line localized status summary.</returns>
    public static string FormatEnvCheck(EnvCheckData data, CultureInfo? culture = null)
    {
        ArgumentNullException.ThrowIfNull(data);

        var yes = CoreErrorMessageProvider.GetString("CliYes", culture);
        var no = CoreErrorMessageProvider.GetString("CliNo", culture);
        var modeLabel = data.HomeMode switch
        {
            "custom" => CoreErrorMessageProvider.GetString("CliEnvCheckModeCustom", culture),
            "portable" => CoreErrorMessageProvider.GetString("CliEnvCheckModePortable", culture),
            _ => CoreErrorMessageProvider.GetString("CliEnvCheckModeDefault", culture),
        };

        var scoopValue = data.ScoopDetected
            ? $"{yes} ({data.ScoopExecutablePath})"
            : no;
        var vfoxValue = data.VfoxDetected
            ? $"{yes} ({data.VfoxExecutablePath})"
            : no;

        var builder = new StringBuilder();
        builder.AppendLine(CoreErrorMessageProvider.GetString("CliEnvCheckTitle", culture));
        builder.AppendLine(FormatKeyValue("CliEnvCheckDataRoot", data.DataRoot, culture));
        builder.AppendLine(FormatKeyValue("CliEnvCheckMode", modeLabel, culture));
        builder.AppendLine(FormatKeyValue("CliEnvCheckLanguage", data.EffectiveLanguage, culture));
        builder.AppendLine(FormatKeyValue("CliEnvCheckLocksWritable", data.LocksDirectoryWritable ? yes : no, culture));
        builder.AppendLine(FormatKeyValue("CliEnvCheckScoop", scoopValue, culture));
        builder.Append(FormatKeyValue("CliEnvCheckVfox", vfoxValue, culture));
        return builder.ToString();
    }

    /// <summary>
    /// Formats a <see cref="CliErrorPayload"/> for <c>stderr</c> rendering.
    /// </summary>
    /// <param name="error">Structured error payload.</param>
    /// <param name="culture">Optional UI culture override.</param>
    /// <returns>Localized error text.</returns>
    public static string FormatError(CliErrorPayload error, CultureInfo? culture = null)
    {
        ArgumentNullException.ThrowIfNull(error);

        var line = $"[{error.Code.ToCodeString()}] {error.Message}";
        if (error.LockHolder is { Role: not null, Pid: not null, Operation: not null } holder)
        {
            var holderText = CoreErrorMessageProvider.Format(
                "CliLockHeldBy",
                culture,
                holder.Role,
                holder.Pid.Value,
                holder.Operation);
            return $"{line}\n{holderText}";
        }

        return line;
    }

    private static string FormatKeyValue(string labelKey, string value, CultureInfo? culture)
    {
        var label = CoreErrorMessageProvider.GetString(labelKey, culture);
        return $"  {label}: {value}";
    }
}
