using ChonkyBird.WinRack.Cli.Output;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Orchestration.Launching;

namespace ChonkyBird.WinRack.Cli.Commands;

/// <summary>
/// Implements <c>winrack launch &lt;aliasId&gt; [--json]</c> (<c>L1</c>), launching only allowlisted
/// aliases registered in <c>shortcuts.json</c>.
/// </summary>
public sealed class LaunchCommand : ICliCommand
{
    private readonly IFreshEnvironmentLauncher _launcher;

    /// <summary>
    /// Initializes a new <see cref="LaunchCommand"/>.
    /// </summary>
    /// <param name="launcher">Fresh-environment launcher service.</param>
    public LaunchCommand(IFreshEnvironmentLauncher launcher)
    {
        ArgumentNullException.ThrowIfNull(launcher);
        _launcher = launcher;
    }

    /// <inheritdoc />
    public string Name => "launch";

    /// <inheritdoc />
    public async Task<int> ExecuteAsync(CliCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (context.Arguments.Count != 1 ||
            string.IsNullOrWhiteSpace(context.Arguments[0]) ||
            context.Arguments[0].StartsWith('-'))
        {
            return await CliCommandHelpers.WriteInvalidArgumentsAsync(context).ConfigureAwait(false);
        }

        var aliasId = context.Arguments[0].Trim();
        var result = await _launcher.LaunchByAliasIdAsync(aliasId, cancellationToken).ConfigureAwait(false);
        if (!result.TryGetSuccess(out var launched))
        {
            result.TryGetFailure(out var failure);
            return await CliCommandHelpers.WriteFailureAsync(context, failure).ConfigureAwait(false);
        }

        var data = new LaunchData(
            AliasId: launched.AliasId,
            Alias: launched.Alias,
            Kind: launched.Kind.ToString(),
            TargetPath: SensitiveDataRedactor.Redact(launched.TargetPath),
            ProcessId: launched.ProcessId,
            UsedFreshEnvironment: launched.UsedFreshEnvironment,
            Note: string.IsNullOrWhiteSpace(launched.Note) ? null : SensitiveDataRedactor.Redact(launched.Note));

        return await CliCommandHelpers.WriteSuccessAsync(
            context,
            data,
            CliJsonContext.Default.CliJsonEnvelopeLaunchData,
            d => HumanOutputFormatter.FormatLaunch(d, context.Culture),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }
}
