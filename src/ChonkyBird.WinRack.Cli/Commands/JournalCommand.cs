using System.Globalization;
using ChonkyBird.WinRack.Cli.Output;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Orchestration.Security;

namespace ChonkyBird.WinRack.Cli.Commands;

/// <summary>
/// Implements <c>winrack journal list [--limit 20] [--json]</c> (<c>L0</c>) and rejects
/// <c>journal rollback</c> under the headless <c>L3</c> boundary.
/// </summary>
public sealed class JournalCommand : ICliCommand
{
    private const int DefaultLimit = 20;
    private const int MaxLimit = 200;

    private readonly IChangeJournal _changeJournal;

    /// <summary>
    /// Initializes a new <see cref="JournalCommand"/>.
    /// </summary>
    /// <param name="changeJournal">WinRack configuration change journal.</param>
    public JournalCommand(IChangeJournal changeJournal)
    {
        ArgumentNullException.ThrowIfNull(changeJournal);
        _changeJournal = changeJournal;
    }

    /// <inheritdoc />
    public string Name => "journal";

    /// <inheritdoc />
    public async Task<int> ExecuteAsync(CliCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (context.Arguments.Count == 0)
        {
            return await CliCommandHelpers.WriteInvalidArgumentsAsync(context).ConfigureAwait(false);
        }

        var subcommand = context.Arguments[0].Trim().ToLowerInvariant();
        var subArgs = context.Arguments.Skip(1).ToArray();

        return subcommand switch
        {
            "list" => await ExecuteListAsync(context, subArgs, cancellationToken).ConfigureAwait(false),
            "rollback" => await RejectRollbackAsync(context).ConfigureAwait(false),
            _ => await CliCommandHelpers.WriteInvalidArgumentsAsync(context).ConfigureAwait(false),
        };
    }

    private async Task<int> ExecuteListAsync(
        CliCommandContext context,
        string[] args,
        CancellationToken cancellationToken)
    {
        if (!TryParseListArgs(args, out var limit))
        {
            return await CliCommandHelpers.WriteInvalidArgumentsAsync(context, commandOverride: "journal list").ConfigureAwait(false);
        }

        var listResult = await _changeJournal.ListSnapshotsAsync(cancellationToken).ConfigureAwait(false);
        if (!listResult.TryGetSuccess(out var snapshots))
        {
            listResult.TryGetFailure(out var failure);
            return await CliCommandHelpers.WriteFailureAsync(context, failure, "journal list").ConfigureAwait(false);
        }

        var capped = snapshots
            .Take(limit)
            .Select(static s => new JournalSnapshotItem(
                SnapshotId: s.SnapshotId,
                CreatedAtUtc: s.CreatedAtUtc,
                Trigger: s.Trigger.ToString(),
                SourceSummary: s.SourceSummary,
                EntryCount: s.Entries.Count))
            .ToArray();

        var data = new JournalListData(
            TotalCount: snapshots.Count,
            Limit: limit,
            Snapshots: capped);

        return await CliCommandHelpers.WriteSuccessAsync(
            context,
            data,
            CliJsonContext.Default.CliJsonEnvelopeJournalListData,
            HumanOutputFormatter.FormatJournalList,
            truncated: snapshots.Count > capped.Length,
            commandOverride: "journal list",
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> RejectRollbackAsync(CliCommandContext context)
    {
        HeadlessPolicyGuard.RejectL3Operation(HeadlessL3Operation.JournalRollback).TryGetFailure(out var failure);
        return await CliCommandHelpers.WriteFailureAsync(context, failure, "journal rollback").ConfigureAwait(false);
    }

    private static bool TryParseListArgs(string[] args, out int limit)
    {
        limit = DefaultLimit;
        var seenLimit = false;
        var i = 0;

        while (i < args.Length)
        {
            var token = args[i];
            string rawLimit;
            if (string.Equals(token, "--limit", StringComparison.Ordinal))
            {
                if (i + 1 >= args.Length)
                {
                    return false;
                }

                rawLimit = args[i + 1];
                i += 2;
            }
            else if (token.StartsWith("--limit=", StringComparison.Ordinal))
            {
                rawLimit = token["--limit=".Length..];
                i++;
            }
            else
            {
                return false;
            }

            if (seenLimit ||
                !int.TryParse(rawLimit, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ||
                parsed is < 1 or > MaxLimit)
            {
                return false;
            }

            seenLimit = true;
            limit = parsed;
        }

        return true;
    }
}
