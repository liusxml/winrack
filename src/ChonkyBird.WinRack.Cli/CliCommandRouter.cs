using System.Collections.Frozen;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using ChonkyBird.WinRack.Cli.Commands;
using ChonkyBird.WinRack.Cli.Output;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Localization;

namespace ChonkyBird.WinRack.Cli;

/// <summary>
/// Parses CLI arguments without reflection, dispatches registered <see cref="ICliCommand"/> handlers,
/// and guarantees consistent human and <c>--json</c> error responses.
/// </summary>
public sealed class CliCommandRouter
{
    private readonly FrozenDictionary<string, ICliCommand> _commands;
    private readonly GlobalExceptionRecorder _exceptionRecorder;
    private readonly TextWriter _standardOutput;
    private readonly TextWriter _standardError;
    private readonly Func<CultureInfo> _cultureProvider;

    /// <summary>
    /// Initializes a new <see cref="CliCommandRouter"/>.
    /// </summary>
    /// <param name="commands">Registered CLI command handlers.</param>
    /// <param name="exceptionRecorder">Exception recorder targeting CLI diagnostics logs.</param>
    /// <param name="standardOutput">Optional standard output writer; defaults to <see cref="Console.Out"/>.</param>
    /// <param name="standardError">Optional standard error writer; defaults to <see cref="Console.Error"/>.</param>
    /// <param name="cultureProvider">Optional effective culture supplier; defaults to <see cref="CultureInfo.CurrentUICulture"/>.</param>
    public CliCommandRouter(
        IEnumerable<ICliCommand> commands,
        GlobalExceptionRecorder exceptionRecorder,
        TextWriter? standardOutput = null,
        TextWriter? standardError = null,
        Func<CultureInfo>? cultureProvider = null)
    {
        ArgumentNullException.ThrowIfNull(commands);
        ArgumentNullException.ThrowIfNull(exceptionRecorder);

        var commandMap = new Dictionary<string, ICliCommand>(StringComparer.OrdinalIgnoreCase);
        foreach (var command in commands)
        {
            ArgumentNullException.ThrowIfNull(command);
            commandMap[command.Name] = command;
        }

        _commands = commandMap.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

        _exceptionRecorder = exceptionRecorder;
        _standardOutput = standardOutput ?? Console.Out;
        _standardError = standardError ?? Console.Error;
        _cultureProvider = cultureProvider ?? (static () => CultureInfo.CurrentUICulture);
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="args"/> requests <c>--json</c> output.
    /// </summary>
    /// <param name="args">Command-line arguments.</param>
    /// <returns><see langword="true"/> if <c>--json</c> is present; otherwise <see langword="false"/>.</returns>
    public static bool HasJsonFlag(IReadOnlyList<string>? args)
        => args is not null && args.Any(static arg => string.Equals(arg, "--json", StringComparison.Ordinal));

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="args"/> represents a metadata-only version request
    /// (<c>--version</c> or <c>-v</c> with no extra positional arguments).
    /// </summary>
    /// <param name="args">Command-line arguments.</param>
    /// <returns><see langword="true"/> for standalone version requests; otherwise <see langword="false"/>.</returns>
    public static bool IsMetadataVersionInvocation(IReadOnlyList<string>? args)
    {
        if (args is null)
        {
            return false;
        }

        string? commandToken = null;
        foreach (var arg in args)
        {
            if (string.Equals(arg, "--json", StringComparison.Ordinal))
            {
                continue;
            }

            if (commandToken is not null)
            {
                return false;
            }

            commandToken = arg;
        }

        return commandToken is not null && IsVersionToken(commandToken);
    }

    /// <summary>
    /// Resolves the clean semantic product version of the WinRack CLI assembly.
    /// </summary>
    /// <returns>Version string without commit build metadata.</returns>
    public static string ResolveProductVersion()
    {
        var assembly = typeof(CliCommandRouter).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            var plusIndex = informational.IndexOf('+', StringComparison.Ordinal);
            return plusIndex >= 0 ? informational[..plusIndex] : informational;
        }

        return assembly.GetName().Version?.ToString(3) ?? "1.0.0";
    }

    /// <summary>
    /// Writes a structured failure to either <paramref name="stdout"/> (valid JSON envelope) or <paramref name="stderr"/> (localized text).
    /// </summary>
    /// <param name="stdout">Standard output writer.</param>
    /// <param name="stderr">Standard error writer.</param>
    /// <param name="jsonOutput">Whether <c>--json</c> mode is active.</param>
    /// <param name="commandName">Command name associated with the failure.</param>
    /// <param name="code">Canonical failure error code.</param>
    /// <param name="message">Localized human-readable failure message.</param>
    /// <param name="culture">Culture used for formatting human errors.</param>
    /// <param name="lockHolder">Optional lock holder metadata for <see cref="WinRackErrorCode.LockBusy"/>.</param>
    /// <returns>A task representing the asynchronous write operation.</returns>
    public static async Task WriteErrorAsync(
        TextWriter stdout,
        TextWriter stderr,
        bool jsonOutput,
        string commandName,
        WinRackErrorCode code,
        string message,
        CultureInfo culture,
        CliLockHolderInfo? lockHolder = null)
    {
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);

        if (jsonOutput)
        {
            var envelope = CliEnvelopes.Fail(commandName, code, message, lockHolder);
            var json = JsonSerializer.Serialize(envelope, CliJsonContext.Default.CliErrorEnvelope);
            await stdout.WriteLineAsync(json.AsMemory(), CancellationToken.None).ConfigureAwait(false);
        }
        else
        {
            var payload = new CliErrorPayload(code, message, lockHolder);
            var text = HumanOutputFormatter.FormatError(payload, culture);
            await stderr.WriteLineAsync(text.AsMemory(), CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Parses <paramref name="args"/>, executes the matching command, and returns the CLI exit code.
    /// </summary>
    /// <param name="args">Raw CLI arguments.</param>
    /// <param name="cancellationToken">Cancellation token linked to Ctrl+C or caller cancellation.</param>
    /// <returns>Process exit code.</returns>
    public async Task<int> ExecuteAsync(string[]? args, CancellationToken cancellationToken = default)
    {
        var jsonOutput = false;
        var tokens = new List<string>(args?.Length ?? 0);

        if (args is not null)
        {
            foreach (var arg in args)
            {
                if (string.Equals(arg, "--json", StringComparison.Ordinal))
                {
                    jsonOutput = true;
                }
                else
                {
                    tokens.Add(arg);
                }
            }
        }

        var culture = _cultureProvider();
        var commandToken = tokens.Count > 0 ? tokens[0] : string.Empty;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (tokens.Count == 0)
            {
                if (!jsonOutput)
                {
                    var helpText = HumanOutputFormatter.FormatHelp(culture);
                    await _standardOutput.WriteLineAsync(helpText.AsMemory(), cancellationToken).ConfigureAwait(false);
                    return CliExitCodes.Success;
                }

                var invalidMsg = CoreErrorMessageProvider.GetErrorMessage(WinRackErrorCode.InvalidArguments, culture);
                await WriteErrorAsync(
                    _standardOutput,
                    _standardError,
                    jsonOutput: true,
                    string.Empty,
                    WinRackErrorCode.InvalidArguments,
                    invalidMsg,
                    culture).ConfigureAwait(false);
                return CliExitCodes.InvalidArguments;
            }

            if (IsHelpToken(commandToken))
            {
                if (tokens.Count > 1)
                {
                    var invalidMsg = CoreErrorMessageProvider.GetErrorMessage(WinRackErrorCode.InvalidArguments, culture);
                    await WriteErrorAsync(
                        _standardOutput,
                        _standardError,
                        jsonOutput,
                        "--help",
                        WinRackErrorCode.InvalidArguments,
                        invalidMsg,
                        culture).ConfigureAwait(false);
                    return CliExitCodes.InvalidArguments;
                }

                await WriteHelpAsync(jsonOutput, culture, cancellationToken).ConfigureAwait(false);
                return CliExitCodes.Success;
            }

            if (IsVersionToken(commandToken))
            {
                if (tokens.Count > 1)
                {
                    var invalidMsg = CoreErrorMessageProvider.GetErrorMessage(WinRackErrorCode.InvalidArguments, culture);
                    await WriteErrorAsync(
                        _standardOutput,
                        _standardError,
                        jsonOutput,
                        "--version",
                        WinRackErrorCode.InvalidArguments,
                        invalidMsg,
                        culture).ConfigureAwait(false);
                    return CliExitCodes.InvalidArguments;
                }

                await WriteVersionAsync(jsonOutput, cancellationToken).ConfigureAwait(false);
                return CliExitCodes.Success;
            }

            if (!_commands.TryGetValue(commandToken, out var command))
            {
                var unknownMsg = CoreErrorMessageProvider.Format("CliUnknownCommand", culture, commandToken);
                await WriteErrorAsync(
                    _standardOutput,
                    _standardError,
                    jsonOutput,
                    commandToken,
                    WinRackErrorCode.InvalidArguments,
                    unknownMsg,
                    culture).ConfigureAwait(false);
                return CliExitCodes.InvalidArguments;
            }

            var remainingArgs = tokens.Count > 1 ? tokens.GetRange(1, tokens.Count - 1) : [];
            if (remainingArgs.Count == 1 && IsHelpToken(remainingArgs[0]))
            {
                await WriteHelpAsync(jsonOutput, culture, cancellationToken).ConfigureAwait(false);
                return CliExitCodes.Success;
            }

            var context = new CliCommandContext(
                command.Name,
                remainingArgs,
                jsonOutput,
                culture,
                _standardOutput,
                _standardError);

            return await command.ExecuteAsync(context, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            var cancelledMsg = CoreErrorMessageProvider.GetErrorMessage(WinRackErrorCode.Cancelled, culture);
            await WriteErrorAsync(
                _standardOutput,
                _standardError,
                jsonOutput,
                commandToken,
                WinRackErrorCode.Cancelled,
                cancelledMsg,
                culture).ConfigureAwait(false);
            return CliExitCodes.Cancelled;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not AccessViolationException)
        {
            _exceptionRecorder.RecordException(ex, "Cli.Router");
            var detail = SensitiveDataRedactor.Redact(ex.Message);
            var message = CoreErrorMessageProvider.FormatFailure(
                new WinRackFailure(WinRackErrorCode.GeneralError, detail),
                culture);
            await WriteErrorAsync(
                _standardOutput,
                _standardError,
                jsonOutput,
                commandToken,
                WinRackErrorCode.GeneralError,
                message,
                culture).ConfigureAwait(false);
            return CliExitCodes.GeneralFailure;
        }
    }

    private async Task WriteHelpAsync(bool jsonOutput, CultureInfo culture, CancellationToken cancellationToken)
    {
        if (jsonOutput)
        {
            var helpData = new CliHelpData(
                CoreErrorMessageProvider.GetString("CliUsageHeader", culture),
                CoreErrorMessageProvider.GetString("CliUsageCommands", culture));
            var json = JsonSerializer.Serialize(
                CliEnvelopes.Success("--help", helpData),
                CliJsonContext.Default.CliJsonEnvelopeCliHelpData);
            await _standardOutput.WriteLineAsync(json.AsMemory(), cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var text = HumanOutputFormatter.FormatHelp(culture);
            await _standardOutput.WriteLineAsync(text.AsMemory(), cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task WriteVersionAsync(bool jsonOutput, CancellationToken cancellationToken)
    {
        var versionData = new CliVersionData("WinRack", ResolveProductVersion(), RuntimeInformation.FrameworkDescription);
        if (jsonOutput)
        {
            var json = JsonSerializer.Serialize(
                CliEnvelopes.Success("--version", versionData),
                CliJsonContext.Default.CliJsonEnvelopeCliVersionData);
            await _standardOutput.WriteLineAsync(json.AsMemory(), cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var text = HumanOutputFormatter.FormatVersion(versionData);
            await _standardOutput.WriteLineAsync(text.AsMemory(), cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool IsHelpToken(string token)
        => string.Equals(token, "--help", StringComparison.Ordinal)
           || string.Equals(token, "-h", StringComparison.Ordinal)
           || string.Equals(token, "help", StringComparison.OrdinalIgnoreCase);

    private static bool IsVersionToken(string token)
        => string.Equals(token, "--version", StringComparison.Ordinal)
           || string.Equals(token, "-v", StringComparison.Ordinal);
}
