using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using ChonkyBird.WinRack.Cli.Output;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Execution;
using ChonkyBird.WinRack.Core.Foundation.Localization;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Core.Scoop.Paths;
using ChonkyBird.WinRack.Core.Vfox.Runner;

namespace ChonkyBird.WinRack.Cli.Commands;

internal static class CliCommandHelpers
{
    private static readonly char[] LineSeparators = ['\r', '\n'];

    internal static bool TryExtractSubcommand(
        CliCommandContext context,
        CancellationToken cancellationToken,
        out string subcommand,
        out string[] subArgs)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (context.Arguments.Count == 0)
        {
            subcommand = string.Empty;
            subArgs = [];
            return false;
        }

        subcommand = context.Arguments[0].Trim().ToLowerInvariant();
        subArgs = context.Arguments.Skip(1).ToArray();
        return true;
    }

    internal static async Task<(bool Ok, WinRackSettings? Settings, ScoopRootResolution? Roots, int FailureExitCode)> TryLoadSettingsAndScoopRootsAsync(
        WinRackSettingsStore settingsStore,
        IScoopPathResolver scoopPathResolver,
        CliCommandContext context,
        string commandOverride,
        CancellationToken cancellationToken)
    {
        var settingsResult = await settingsStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (!settingsResult.TryGetSuccess(out var loadedSettings))
        {
            settingsResult.TryGetFailure(out var settingsFailure);
            var code = await WriteFailureAsync(context, settingsFailure, commandOverride).ConfigureAwait(false);
            return (false, null, null, code);
        }

        var rootResult = scoopPathResolver.Resolve(loadedSettings.Settings);
        if (!rootResult.TryGetSuccess(out var roots))
        {
            rootResult.TryGetFailure(out var rootFailure);
            var code = await WriteFailureAsync(context, rootFailure, commandOverride).ConfigureAwait(false);
            return (false, null, null, code);
        }

        return (true, loadedSettings.Settings, roots, 0);
    }

    internal static async Task<int> WriteFailureAsync(
        CliCommandContext context,
        WinRackFailure failure,
        string? commandOverride = null)
    {
        ArgumentNullException.ThrowIfNull(context);

        var exitCode = CliExitCodes.FromErrorCode(failure.Code);
        var lockHolder = CliLockHolderInfo.FromFailureParameters(failure.Parameters);
        var redactedDetail = string.IsNullOrWhiteSpace(failure.Detail)
            ? null
            : SensitiveDataRedactor.Redact(failure.Detail);

        var safeFailure = new WinRackFailure(failure.Code, redactedDetail, failure.Parameters);
        var message = CoreErrorMessageProvider.FormatFailure(safeFailure, context.Culture);

        await CliCommandRouter.WriteErrorAsync(
            context.StandardOutput,
            context.StandardError,
            context.JsonOutput,
            commandOverride ?? context.CommandName,
            failure.Code,
            message,
            context.Culture,
            lockHolder).ConfigureAwait(false);

        return exitCode;
    }

    internal static Task<int> WriteInvalidArgumentsAsync(
        CliCommandContext context,
        string? detail = null,
        string? commandOverride = null)
        => WriteFailureAsync(
            context,
            new WinRackFailure(WinRackErrorCode.InvalidArguments, detail),
            commandOverride);

    internal static async Task<int> WriteSuccessAsync<TData>(
        CliCommandContext context,
        TData data,
        JsonTypeInfo<CliJsonEnvelope<TData>> typeInfo,
        Func<TData, string> humanFormatter,
        bool truncated = false,
        string? commandOverride = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(typeInfo);
        ArgumentNullException.ThrowIfNull(humanFormatter);

        if (context.JsonOutput)
        {
            var envelope = CliEnvelopes.Success(commandOverride ?? context.CommandName, data, truncated);
            var json = JsonSerializer.Serialize(envelope, typeInfo);
            await context.StandardOutput.WriteLineAsync(json.AsMemory(), cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var text = humanFormatter(data);
            await context.StandardOutput.WriteLineAsync(text.AsMemory(), cancellationToken).ConfigureAwait(false);
        }

        return CliExitCodes.Success;
    }

    internal static async Task<int> WritePreSerializedSuccessAsync(
        CliCommandContext context,
        string serializedJson,
        string humanText,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(serializedJson);
        ArgumentNullException.ThrowIfNull(humanText);

        var output = context.JsonOutput ? serializedJson : humanText;
        await context.StandardOutput.WriteLineAsync(output.AsMemory(), cancellationToken).ConfigureAwait(false);
        return CliExitCodes.Success;
    }

    internal static bool TryReadFlagValue(
        IReadOnlyList<string> args,
        ref int index,
        string flagName,
        bool rejectDashValue,
        out string value)
    {
        value = string.Empty;
        var token = args[index];
        if (string.Equals(token, flagName, StringComparison.Ordinal))
        {
            if (index + 1 >= args.Count)
            {
                return false;
            }

            var candidate = args[index + 1];
            if (string.IsNullOrWhiteSpace(candidate) || (rejectDashValue && candidate.StartsWith('-')))
            {
                return false;
            }

            index++;
            value = candidate;
            return true;
        }

        var prefix = $"{flagName}=";
        if (token.StartsWith(prefix, StringComparison.Ordinal))
        {
            var candidate = token[prefix.Length..];
            if (string.IsNullOrWhiteSpace(candidate) || (rejectDashValue && candidate.StartsWith('-')))
            {
                return false;
            }

            value = candidate;
            return true;
        }

        return false;
    }

    internal static Action<ProcessOutputLine>? CreateOutputLineCallback(CliCommandContext context)
    {
        if (context.JsonOutput)
        {
            return null;
        }

        var outputLock = new Lock();
        return line =>
        {
            var redacted = SensitiveDataRedactor.Redact(line.Text);
            lock (outputLock)
            {
                var writer = line.IsStandardError ? context.StandardError : context.StandardOutput;
                writer.WriteLine(redacted);
            }
        };
    }

    internal static string ExtractConciseProcessSummary(
        string? primaryOutput,
        string? secondaryOutput,
        string fallbackSummary)
    {
        var combined = !string.IsNullOrWhiteSpace(primaryOutput) ? primaryOutput : secondaryOutput;
        if (string.IsNullOrWhiteSpace(combined))
        {
            return fallbackSummary;
        }

        var trimmed = SensitiveDataRedactor.Redact(combined).Trim();
        var lines = trimmed.Split(LineSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines.Length > 0 ? lines[^1] : fallbackSummary;
    }

    internal static bool TrySplitSdkVersionSpec(string? raw, out string sdk, out string version)
    {
        sdk = string.Empty;
        version = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim();
        var atIndex = trimmed.IndexOf('@', StringComparison.Ordinal);
        if (atIndex <= 0 || atIndex >= trimmed.Length - 1)
        {
            return false;
        }

        var remaining = trimmed[(atIndex + 1)..];
        if (remaining.Contains('@', StringComparison.Ordinal))
        {
            return false;
        }

        sdk = trimmed[..atIndex].Trim();
        version = remaining.Trim();
        return sdk.Length > 0 && version.Length > 0;
    }

    internal static bool TryParseExactSdkVersionSpec(string? raw, out string normalizedSdk, out string normalizedVersion)
    {
        normalizedSdk = string.Empty;
        normalizedVersion = string.Empty;

        if (!TrySplitSdkVersionSpec(raw, out var sdk, out var exactVersion) ||
            !VfoxCommandRunner.TryValidateIdentifier(sdk, out normalizedSdk) ||
            !VfoxCommandRunner.TryValidateIdentifier(exactVersion, out normalizedVersion) ||
            string.Equals(normalizedVersion, "latest", StringComparison.OrdinalIgnoreCase) ||
            normalizedVersion.Contains('*', StringComparison.Ordinal))
        {
            normalizedSdk = string.Empty;
            normalizedVersion = string.Empty;
            return false;
        }

        return true;
    }

    internal static string ResolveHomeMode(
        Core.Foundation.Paths.IWinRackPathProvider pathProvider)
    {
        ArgumentNullException.ThrowIfNull(pathProvider);

        if (pathProvider.IsCustomHomeActive)
        {
            return "custom";
        }

        return pathProvider.IsPortableMode ? "portable" : "default";
    }

    internal static string ResolveDefaultDownloadsDirectory(string? userProfileOverride = null)
    {
        var userProfile = string.IsNullOrWhiteSpace(userProfileOverride)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : userProfileOverride.Trim();

        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            return Path.Combine(userProfile, "Downloads");
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrWhiteSpace(localAppData)
            ? Environment.CurrentDirectory
            : Path.Combine(localAppData, "WinRack", "Downloads");
    }
}
