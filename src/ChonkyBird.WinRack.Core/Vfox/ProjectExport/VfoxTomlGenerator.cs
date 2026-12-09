using System.Text;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Vfox.Abstractions;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Core.Vfox.Runner;
using Tomlyn.Parsing;
using Tomlyn.Syntax;

namespace ChonkyBird.WinRack.Core.Vfox.ProjectExport;

/// <summary>
/// Implements <see cref="IVfoxTomlGenerator"/> using <c>Tomlyn</c> concrete syntax tree manipulation
/// to preserve existing comments, formatting, <c>[env]</c>, and <c>[hooks]</c> sections on incremental merges,
/// while inverting short aliases to exact Semantic Versions via <see cref="IVfoxService"/>.
/// </summary>
public sealed class VfoxTomlGenerator : IVfoxTomlGenerator
{
    private const int MaxTomlBytes = 1024 * 1024;
    private const string TomlFileName = ".vfox.toml";

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly IVfoxService _vfoxService;
    private readonly AtomicFileWriter _atomicFileWriter;

    /// <summary>
    /// Initializes a new instance of <see cref="VfoxTomlGenerator"/>.
    /// </summary>
    /// <param name="vfoxService">vfox domain service used to invert aliases and verify installed SDK versions.</param>
    /// <param name="atomicFileWriter">Optional custom atomic file writer; defaults to <see cref="AtomicFileWriter.Default"/>.</param>
    public VfoxTomlGenerator(
        IVfoxService vfoxService,
        AtomicFileWriter? atomicFileWriter = null)
    {
        ArgumentNullException.ThrowIfNull(vfoxService);

        _vfoxService = vfoxService;
        _atomicFileWriter = atomicFileWriter ?? AtomicFileWriter.Default;
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<VfoxTomlGenerationResult>> GenerateAsync(
        string projectDirectory,
        IReadOnlyList<VfoxTomlSelection> selections,
        VfoxTomlWriteMode writeMode = VfoxTomlWriteMode.IncrementalMerge,
        CancellationToken cancellationToken = default)
    {
        if (!LocalPathGuard.TryNormalizeLocalPath(projectDirectory, out var normalizedDir) ||
            !LocalPathGuard.IsSafeLocalDirectoryTarget(normalizedDir))
        {
            return WinRackResult.Fail<VfoxTomlGenerationResult>(
                WinRackErrorCode.ValidationFailed,
                "Target project directory must be an existing safe local drive path.");
        }

        var normalizedSelectionsResult = ValidateSelections(selections);
        if (!normalizedSelectionsResult.TryGetSuccess(out var normalizedSelections))
        {
            normalizedSelectionsResult.TryGetFailure(out var selectionFailure);
            return WinRackResult.Fail<VfoxTomlGenerationResult>(
                selectionFailure.Code,
                selectionFailure.Detail,
                selectionFailure.Parameters);
        }

        var resolutionResult = await ResolveExactVersionsAsync(normalizedSelections, cancellationToken).ConfigureAwait(false);
        if (!resolutionResult.TryGetSuccess(out var resolvedPairs))
        {
            resolutionResult.TryGetFailure(out var resolutionFailure);
            return WinRackResult.Fail<VfoxTomlGenerationResult>(
                resolutionFailure.Code,
                resolutionFailure.Detail,
                resolutionFailure.Parameters);
        }

        var targetFilePath = Path.Combine(normalizedDir, TomlFileName);
        var fileExistedBefore = File.Exists(targetFilePath);

        string generatedContent;
        if (writeMode == VfoxTomlWriteMode.IncrementalMerge && fileExistedBefore)
        {
            var existingResult = await ReadExistingTomlAsync(targetFilePath, cancellationToken).ConfigureAwait(false);
            if (!existingResult.TryGetSuccess(out var existingText))
            {
                existingResult.TryGetFailure(out var readFailure);
                return WinRackResult.Fail<VfoxTomlGenerationResult>(
                    readFailure.Code,
                    readFailure.Detail,
                    readFailure.Parameters);
            }

            var mergedResult = string.IsNullOrWhiteSpace(existingText)
                ? BuildFreshTomlDocument(resolvedPairs)
                : MergeToolsIntoExistingToml(existingText, resolvedPairs);
            if (!mergedResult.TryGetSuccess(out var mergedText))
            {
                mergedResult.TryGetFailure(out var mergeFailure);
                return WinRackResult.Fail<VfoxTomlGenerationResult>(
                    mergeFailure.Code,
                    mergeFailure.Detail,
                    mergeFailure.Parameters);
            }

            generatedContent = mergedText;
        }
        else
        {
            var freshResult = BuildFreshTomlDocument(resolvedPairs);
            if (!freshResult.TryGetSuccess(out var freshText))
            {
                freshResult.TryGetFailure(out var freshFailure);
                return WinRackResult.Fail<VfoxTomlGenerationResult>(
                    freshFailure.Code,
                    freshFailure.Detail,
                    freshFailure.Parameters);
            }

            generatedContent = freshText;
        }

        var verifyDoc = SyntaxParser.Parse(generatedContent, TomlFileName, validate: true);
        if (verifyDoc.HasErrors)
        {
            return WinRackResult.Fail<VfoxTomlGenerationResult>(
                WinRackErrorCode.GeneralError,
                "Generated .vfox.toml failed TOML syntax validation.");
        }

        try
        {
            await _atomicFileWriter.WriteAllTextAsync(targetFilePath, generatedContent, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return WinRackResult.Fail<VfoxTomlGenerationResult>(WinRackErrorCode.GeneralError, ex.Message);
        }

        var resolvedDictionary = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (sdk, version) in resolvedPairs)
        {
            resolvedDictionary[sdk] = version;
        }

        return WinRackResult.Ok(new VfoxTomlGenerationResult(
            TargetFilePath: targetFilePath,
            WriteMode: writeMode,
            FileExistedBefore: fileExistedBefore,
            ResolvedTools: resolvedDictionary,
            Content: generatedContent));
    }

    private static WinRackResult<List<VfoxTomlSelection>> ValidateSelections(IReadOnlyList<VfoxTomlSelection>? selections)
    {
        if (selections is null || selections.Count == 0)
        {
            return WinRackResult.Fail<List<VfoxTomlSelection>>(
                WinRackErrorCode.ValidationFailed,
                "At least one SDK selection is required to generate .vfox.toml.");
        }

        var seenSdks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var normalized = new List<VfoxTomlSelection>(selections.Count);

        foreach (var item in selections)
        {
            if (item is null ||
                !VfoxCommandRunner.TryValidateIdentifier(item.SdkName, out var sdk) ||
                !VfoxCommandRunner.TryValidateToken(item.SelectedVersionOrAlias, out var versionOrAlias))
            {
                return WinRackResult.Fail<List<VfoxTomlSelection>>(
                    WinRackErrorCode.ValidationFailed,
                    "Every .vfox.toml tool selection must contain a valid SDK identifier and version or alias.");
            }

            if (!seenSdks.Add(sdk))
            {
                return WinRackResult.Fail<List<VfoxTomlSelection>>(
                    WinRackErrorCode.ValidationFailed,
                    $"Duplicate SDK '{sdk}' found in .vfox.toml selection batch.");
            }

            normalized.Add(new VfoxTomlSelection(sdk, versionOrAlias));
        }

        return WinRackResult.Ok(normalized);
    }

    private async ValueTask<WinRackResult<List<(string SdkName, string ExactVersion)>>> ResolveExactVersionsAsync(
        List<VfoxTomlSelection> selections,
        CancellationToken cancellationToken)
    {
        var resolved = new List<(string SdkName, string ExactVersion)>(selections.Count);

        var installedResult = await _vfoxService.ListInstalledSdksAsync(cancellationToken).ConfigureAwait(false);
        if (!installedResult.TryGetSuccess(out var installedSdks))
        {
            installedResult.TryGetFailure(out var installedFailure);
            return WinRackResult.Fail<List<(string, string)>>(
                installedFailure.Code,
                installedFailure.Detail,
                installedFailure.Parameters);
        }

        var installedVersionsBySdk = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var sdk in installedSdks)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var v in sdk.Versions)
            {
                set.Add(NormalizeVersionToken(v.Version));
            }

            installedVersionsBySdk[sdk.SdkName] = set;
        }

        foreach (var selection in selections)
        {
            var aliasResult = await _vfoxService.ListAliasesAsync(selection.SdkName, cancellationToken).ConfigureAwait(false);
            if (!aliasResult.TryGetSuccess(out var aliases))
            {
                aliasResult.TryGetFailure(out var aliasFailure);
                return WinRackResult.Fail<List<(string, string)>>(
                    aliasFailure.Code,
                    aliasFailure.Detail,
                    aliasFailure.Parameters);
            }

            var matchedAlias = aliases.FirstOrDefault(a =>
                string.Equals(a.SdkName, selection.SdkName, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(a.AliasName, selection.SelectedVersionOrAlias, StringComparison.OrdinalIgnoreCase));

            string exactVersion;
            if (matchedAlias is not null)
            {
                exactVersion = NormalizeVersionToken(matchedAlias.ResolvedVersion);
            }
            else
            {
                var candidate = NormalizeVersionToken(selection.SelectedVersionOrAlias);
                var isInstalledConcrete = installedVersionsBySdk.TryGetValue(selection.SdkName, out var sdkVersions) &&
                    sdkVersions.Contains(candidate);

                if (!isInstalledConcrete && !LooksLikeExactSemVerToken(candidate))
                {
                    return WinRackResult.Fail<List<(string, string)>>(
                        WinRackErrorCode.ValidationFailed,
                        $"Could not resolve alias or concrete version '{selection.SelectedVersionOrAlias}' for SDK '{selection.SdkName}'.");
                }

                exactVersion = candidate;
            }

            resolved.Add((selection.SdkName, exactVersion));
        }

        return WinRackResult.Ok(resolved);
    }

    private static async ValueTask<WinRackResult<string>> ReadExistingTomlAsync(
        string targetFilePath,
        CancellationToken cancellationToken)
    {
        try
        {
            var (readOk, bytes) = await AtomicFileWriter.TryReadBoundedBytesSharedAsync(
                targetFilePath,
                MaxTomlBytes,
                cancellationToken).ConfigureAwait(false);
            if (!readOk)
            {
                return WinRackResult.Fail<string>(
                    WinRackErrorCode.ValidationFailed,
                    $"Existing .vfox.toml exceeds the {MaxTomlBytes} byte safety limit.");
            }

            var stripped = AtomicFileWriter.StripUtf8Bom(bytes);
            return WinRackResult.Ok(StrictUtf8.GetString(stripped.Span));
        }
        catch (DecoderFallbackException ex)
        {
            return WinRackResult.Fail<string>(WinRackErrorCode.ConfigCorrupted, $"Invalid UTF-8 in .vfox.toml: {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return WinRackResult.Fail<string>(WinRackErrorCode.GeneralError, ex.Message);
        }
    }

    private static WinRackResult<string> BuildFreshTomlDocument(IReadOnlyList<(string SdkName, string ExactVersion)> tools)
    {
        var doc = new DocumentSyntax();
        var toolsTable = new TableSyntax("tools");
        foreach (var (sdkName, exactVersion) in tools)
        {
            toolsTable.Items.Add(CreateKeyValueWithNewline(sdkName, exactVersion));
        }

        doc.Tables.Add(toolsTable);
        return WinRackResult.Ok(NormalizeNewlines(doc.ToString()));
    }

    private static WinRackResult<string> MergeToolsIntoExistingToml(
        string existingContent,
        IReadOnlyList<(string SdkName, string ExactVersion)> tools)
    {
        var doc = SyntaxParser.Parse(existingContent, TomlFileName, validate: true);
        if (doc.HasErrors)
        {
            var firstDiagnostic = doc.Diagnostics.Count > 0 ? doc.Diagnostics[0].ToString() : "TOML syntax error";
            return WinRackResult.Fail<string>(
                WinRackErrorCode.ConfigCorrupted,
                $"Existing .vfox.toml contains syntax errors and cannot be safely merged: {firstDiagnostic}");
        }

        var toolsTable = doc.Tables.OfType<TableSyntax>()
            .FirstOrDefault(static table => string.Equals(NormalizeSyntaxText(table.Name), "tools", StringComparison.OrdinalIgnoreCase));

        if (toolsTable is null)
        {
            EnsureDocumentEndsWithNewline(doc);
            toolsTable = new TableSyntax("tools");
            if (doc.KeyValues.Any() || doc.Tables.Any())
            {
                toolsTable.OpenBracket?.LeadingTrivia?.Add(SyntaxFactory.NewLineTrivia());
            }

            foreach (var (sdkName, exactVersion) in tools)
            {
                toolsTable.Items.Add(CreateKeyValueWithNewline(sdkName, exactVersion));
            }

            doc.Tables.Add(toolsTable);
            return WinRackResult.Ok(NormalizeNewlines(doc.ToString()));
        }

        foreach (var (sdkName, exactVersion) in tools)
        {
            var existingKv = toolsTable.Items
                .FirstOrDefault(kv => string.Equals(NormalizeSyntaxText(kv.Key), sdkName, StringComparison.OrdinalIgnoreCase));

            if (existingKv is not null)
            {
                ReplaceValuePreservingTrivia(existingKv, exactVersion);
            }
            else
            {
                EnsureTableAcceptsNewItem(toolsTable);
                toolsTable.Items.Add(CreateKeyValueWithNewline(sdkName, exactVersion));
            }
        }

        return WinRackResult.Ok(NormalizeNewlines(doc.ToString()));
    }

    private static void ReplaceValuePreservingTrivia(KeyValueSyntax keyValue, string newVersion)
    {
        var replacement = new StringValueSyntax(newVersion);
        if (keyValue.Value is StringValueSyntax oldString)
        {
            if (oldString.Token is not null && replacement.Token is not null)
            {
                replacement.Token.LeadingTrivia = oldString.Token.LeadingTrivia;
                replacement.Token.TrailingTrivia = oldString.Token.TrailingTrivia;
            }

            replacement.LeadingTrivia = oldString.LeadingTrivia;
            replacement.TrailingTrivia = oldString.TrailingTrivia;
        }
        else if (keyValue.Value is not null)
        {
            replacement.LeadingTrivia = keyValue.Value.LeadingTrivia;
            replacement.TrailingTrivia = keyValue.Value.TrailingTrivia;
        }

        keyValue.Value = replacement;
    }

    private static void EnsureDocumentEndsWithNewline(DocumentSyntax doc)
    {
        var lastTable = doc.Tables.LastOrDefault();
        if (lastTable is not null)
        {
            EnsureTableEndsWithNewline(lastTable);
            return;
        }

        var lastKv = doc.KeyValues.LastOrDefault();
        if (lastKv is not null)
        {
            lastKv.EndOfLineToken ??= SyntaxFactory.NewLine();
        }
    }

    private static void EnsureTableEndsWithNewline(TableSyntaxBase table)
    {
        var lastItem = table.Items.LastOrDefault();
        if (lastItem is not null)
        {
            lastItem.EndOfLineToken ??= SyntaxFactory.NewLine();
        }
        else
        {
            table.EndOfLineToken ??= SyntaxFactory.NewLine();
        }
    }

    private static void EnsureTableAcceptsNewItem(TableSyntaxBase table)
        => EnsureTableEndsWithNewline(table);

    private static KeyValueSyntax CreateKeyValueWithNewline(string key, string value)
        => new(key, new StringValueSyntax(value))
        {
            EndOfLineToken = SyntaxFactory.NewLine(),
        };

    private static string NormalizeSyntaxText(SyntaxNode? node)
        => node?.ToString().Trim() ?? string.Empty;

    private static string NormalizeVersionToken(string raw)
    {
        var trimmed = raw.Trim();
        if ((trimmed.StartsWith('v') || trimmed.StartsWith('V')) &&
            trimmed.Length > 1 &&
            char.IsAsciiDigit(trimmed[1]))
        {
            return trimmed[1..];
        }

        return trimmed;
    }

    private static bool LooksLikeExactSemVerToken(string candidate)
        => !string.IsNullOrWhiteSpace(candidate) &&
           char.IsAsciiDigit(candidate[0]) &&
           candidate.Contains('.', StringComparison.Ordinal);

    private static string NormalizeNewlines(string text)
    {
        var lf = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        return lf.EndsWith('\n') ? lf : lf + '\n';
    }
}
