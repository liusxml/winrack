using System.Text.Json;
using System.Text.RegularExpressions;

namespace ChonkyBird.WinRack.Core.Scoop.Execution;

/// <summary>
/// Runtime template context substituted into Scoop manifest <c>notes</c>.
/// </summary>
/// <param name="AppName">Installed Scoop application name (<c>$app</c>).</param>
/// <param name="CurrentDirectory">Active installation directory (<c>$dir</c>).</param>
/// <param name="PersistDirectory">Persist directory path (<c>$persist_dir</c>).</param>
/// <param name="Version">Resolved installed version (<c>$version</c>).</param>
/// <param name="Architecture">Installed architecture token (<c>$architecture</c>).</param>
public sealed record ScoopNotesContext(
    string AppName,
    string CurrentDirectory,
    string PersistDirectory,
    string Version,
    string Architecture);

/// <summary>
/// Extracts Scoop manifest <c>notes</c> (<c>string</c> or <c>string[]</c>) and performs single-pass
/// substitution for <c>$dir</c>, <c>$persist_dir</c>, <c>$version</c>, <c>$architecture</c>, and <c>$app</c>.
/// </summary>
public static partial class NotesExtractor
{
    /// <summary>
    /// Extracts raw <c>notes</c> from <paramref name="manifestRoot"/> and renders template placeholders using <paramref name="context"/>.
    /// </summary>
    /// <param name="manifestRoot">Root JSON object of a Scoop manifest.</param>
    /// <param name="context">Template variable values.</param>
    /// <returns>Rendered non-null note lines.</returns>
    public static IReadOnlyList<string> Extract(JsonElement manifestRoot, ScoopNotesContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (manifestRoot.ValueKind != JsonValueKind.Object ||
            !manifestRoot.TryGetProperty("notes", out var notesElement))
        {
            return [];
        }

        var rawLines = new List<string>();
        try
        {
            if (notesElement.ValueKind == JsonValueKind.String)
            {
                var line = notesElement.GetString();
                if (!string.IsNullOrEmpty(line))
                {
                    rawLines.Add(line);
                }
            }
            else if (notesElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in notesElement.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        var line = item.GetString();
                        if (line is not null)
                        {
                            rawLines.Add(line);
                        }
                    }
                }
            }
        }
        catch (InvalidOperationException)
        {
            return [];
        }

        return rawLines.Count == 0 ? [] : Expand(rawLines, context);
    }

    /// <summary>
    /// Expands <c>$dir</c>, <c>$persist_dir</c>, <c>$version</c>, <c>$architecture</c>, and <c>$app</c>
    /// placeholders across <paramref name="rawNotes"/> in a single non-recursive pass.
    /// </summary>
    /// <param name="rawNotes">Raw manifest note lines.</param>
    /// <param name="context">Template variable values.</param>
    /// <returns>Rendered note lines.</returns>
    public static IReadOnlyList<string> Expand(IReadOnlyList<string> rawNotes, ScoopNotesContext context)
    {
        ArgumentNullException.ThrowIfNull(rawNotes);
        ArgumentNullException.ThrowIfNull(context);

        if (rawNotes.Count == 0)
        {
            return [];
        }

        var rendered = new List<string>(rawNotes.Count);
        foreach (var line in rawNotes)
        {
            if (line is null)
            {
                continue;
            }

            rendered.Add(ExpandLine(line, context));
        }

        return rendered;
    }

    /// <summary>
    /// Expands template placeholders inside a single note line using single-pass regex evaluation.
    /// </summary>
    /// <param name="line">Raw note string.</param>
    /// <param name="context">Template variable values.</param>
    /// <returns>Rendered note line.</returns>
    public static string ExpandLine(string line, ScoopNotesContext context)
    {
        ArgumentNullException.ThrowIfNull(line);
        ArgumentNullException.ThrowIfNull(context);

        return TemplateVariableRegex().Replace(line, match => match.Groups[1].Value.ToLowerInvariant() switch
        {
            "persist_dir" => context.PersistDirectory,
            "architecture" => context.Architecture,
            "version" => context.Version,
            "dir" => context.CurrentDirectory,
            "app" => context.AppName,
            _ => match.Value,
        });
    }

    [GeneratedRegex(@"\$(persist_dir|architecture|version|dir|app)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TemplateVariableRegex();
}
