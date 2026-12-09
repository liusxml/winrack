using System.Collections.Concurrent;
using System.Text;
using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Vfox.Abstractions;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Core.Vfox.Runner;
using Tomlyn;
using Tomlyn.Parsing;
using Tomlyn.Syntax;

namespace ChonkyBird.WinRack.Core.Vfox.ProjectExport;

/// <summary>
/// Implements <see cref="IVfoxTomlGenerator"/> using <c>Tomlyn</c> concrete syntax tree manipulation
/// to preserve existing comments, inline tables (<c>version</c> + <c>vendor</c>), <c>[env]</c>, and
/// <c>[hooks]</c> sections on incremental merges, serialize concurrent exports per project manifest,
/// and invert short aliases to exact installed Semantic Versions via <see cref="IVfoxService"/>.
/// </summary>
public sealed class VfoxTomlGenerator : IVfoxTomlGenerator
{
    private const int MaxTomlBytes = 1024 * 1024;
    private const string TomlFileName = ".vfox.toml";

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> FileGates = new(StringComparer.OrdinalIgnoreCase);

    private readonly IVfoxService _vfoxService;
    private readonly AtomicFileWriter _atomicFileWriter;
    private readonly ICrossProcessLockManager? _lockManager;
    private readonly WinRackSettingsStore? _settingsStore;

    /// <summary>
    /// Initializes a new instance of <see cref="VfoxTomlGenerator"/>.
    /// </summary>
    /// <param name="vfoxService">vfox domain service used to invert aliases and verify installed SDK versions.</param>
    /// <param name="atomicFileWriter">Optional custom atomic file writer; defaults to <see cref="AtomicFileWriter.Default"/>.</param>
    /// <param name="lockManager">Optional cross-process lock manager serializing manifest updates under <see cref="LockDomain.Vfox"/>.</param>
    /// <param name="settingsStore">Optional settings store used for lock-free read-only configuration lookups.</param>
    public VfoxTomlGenerator(
        IVfoxService vfoxService,
        AtomicFileWriter? atomicFileWriter = null,
        ICrossProcessLockManager? lockManager = null,
        WinRackSettingsStore? settingsStore = null)
    {
        ArgumentNullException.ThrowIfNull(vfoxService);

        _vfoxService = vfoxService;
        _atomicFileWriter = atomicFileWriter ?? AtomicFileWriter.Default;
        _lockManager = lockManager;
        _settingsStore = settingsStore;
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<VfoxTomlGenerationResult>> GenerateAsync(
        string projectDirectory,
        IReadOnlyList<VfoxTomlSelection> selections,
        VfoxTomlWriteMode writeMode = VfoxTomlWriteMode.IncrementalMerge,
        CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(writeMode))
        {
            return WinRackResult.Fail<VfoxTomlGenerationResult>(
                WinRackErrorCode.ValidationFailed,
                "Unsupported .vfox.toml write mode.");
        }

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

        // Perform read-only settings and vfox CLI lookups prior to locking the manifest file.
        var (useExplicitSettings, readOnlySettings) = await TryLoadSettingsReadOnlyAsync(cancellationToken).ConfigureAwait(false);
        var resolutionResult = await ResolveExactVersionsAsync(
            normalizedSelections,
            useExplicitSettings,
            readOnlySettings,
            cancellationToken).ConfigureAwait(false);
        if (!resolutionResult.TryGetSuccess(out var resolvedPairs))
        {
            resolutionResult.TryGetFailure(out var resolutionFailure);
            return WinRackResult.Fail<VfoxTomlGenerationResult>(
                resolutionFailure.Code,
                resolutionFailure.Detail,
                resolutionFailure.Parameters);
        }

        var targetFilePath = Path.Combine(normalizedDir, TomlFileName);
        var fileGate = FileGates.GetOrAdd(Path.GetFullPath(targetFilePath), static _ => new SemaphoreSlim(1, 1));
        await fileGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ICrossProcessLockLease? domainLease = null;
            if (_lockManager is not null && _lockManager.ProcessRole != ProcessRole.Uac)
            {
                var lockResult = await _lockManager.AcquireAsync(
                    LockDomain.Vfox,
                    "vfox.toml.generate",
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                if (!lockResult.TryGetSuccess(out domainLease))
                {
                    lockResult.TryGetFailure(out var lockFailure);
                    return WinRackResult.Fail<VfoxTomlGenerationResult>(
                        lockFailure.Code,
                        lockFailure.Detail,
                        lockFailure.Parameters);
                }
            }

            await using (domainLease)
            {
                return await MergeAndPersistUnderLockAsync(
                    targetFilePath,
                    resolvedPairs,
                    writeMode,
                    cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            fileGate.Release();
        }
    }

    private async ValueTask<WinRackResult<VfoxTomlGenerationResult>> MergeAndPersistUnderLockAsync(
        string targetFilePath,
        List<(string SdkName, string ExactVersion)> resolvedPairs,
        VfoxTomlWriteMode writeMode,
        CancellationToken cancellationToken)
    {
        var fileExistedBefore = File.Exists(targetFilePath);
        if (writeMode == VfoxTomlWriteMode.CreateNewOnly && fileExistedBefore)
        {
            return WinRackResult.Fail<VfoxTomlGenerationResult>(
                WinRackErrorCode.ValidationFailed,
                "Target .vfox.toml already exists; pass --merge or --overwrite explicitly.");
        }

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
        else if (writeMode is VfoxTomlWriteMode.FullOverwrite or VfoxTomlWriteMode.IncrementalMerge or VfoxTomlWriteMode.CreateNewOnly)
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
        else
        {
            return WinRackResult.Fail<VfoxTomlGenerationResult>(
                WinRackErrorCode.ValidationFailed,
                "Unsupported .vfox.toml write mode.");
        }

        var validationFailure = ValidateGeneratedToml(generatedContent, resolvedPairs);
        if (validationFailure is not null)
        {
            return WinRackResult.Fail<VfoxTomlGenerationResult>(
                validationFailure.Value.Code,
                validationFailure.Value.Detail,
                validationFailure.Value.Parameters);
        }

        try
        {
            await _atomicFileWriter.WriteAllTextAsync(targetFilePath, generatedContent, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return WinRackResult.Fail<VfoxTomlGenerationResult>(WinRackErrorCode.GeneralError, ex.Message);
        }

        var resolvedDictionary = BuildResolvedDictionary(resolvedPairs);

        return WinRackResult.Ok(new VfoxTomlGenerationResult(
            TargetFilePath: targetFilePath,
            WriteMode: writeMode,
            FileExistedBefore: fileExistedBefore,
            ResolvedTools: resolvedDictionary,
            Content: generatedContent));
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<VfoxTomlGenerationResult>> RenderPreviewAsync(
        IReadOnlyList<VfoxTomlSelection> selections,
        CancellationToken cancellationToken = default)
    {
        var normalizedSelectionsResult = ValidateSelections(selections);
        if (!normalizedSelectionsResult.TryGetSuccess(out var normalizedSelections))
        {
            normalizedSelectionsResult.TryGetFailure(out var selectionFailure);
            return WinRackResult.Fail<VfoxTomlGenerationResult>(
                selectionFailure.Code,
                selectionFailure.Detail,
                selectionFailure.Parameters);
        }

        var (useExplicitSettings, readOnlySettings) = await TryLoadSettingsReadOnlyAsync(cancellationToken).ConfigureAwait(false);
        var resolutionResult = await ResolveExactVersionsAsync(
            normalizedSelections,
            useExplicitSettings,
            readOnlySettings,
            cancellationToken).ConfigureAwait(false);
        if (!resolutionResult.TryGetSuccess(out var resolvedPairs))
        {
            resolutionResult.TryGetFailure(out var resolutionFailure);
            return WinRackResult.Fail<VfoxTomlGenerationResult>(
                resolutionFailure.Code,
                resolutionFailure.Detail,
                resolutionFailure.Parameters);
        }

        var freshResult = BuildFreshTomlDocument(resolvedPairs);
        if (!freshResult.TryGetSuccess(out var generatedContent))
        {
            freshResult.TryGetFailure(out var freshFailure);
            return WinRackResult.Fail<VfoxTomlGenerationResult>(
                freshFailure.Code,
                freshFailure.Detail,
                freshFailure.Parameters);
        }

        var validationFailure = ValidateGeneratedToml(generatedContent, resolvedPairs);
        if (validationFailure is not null)
        {
            return WinRackResult.Fail<VfoxTomlGenerationResult>(
                validationFailure.Value.Code,
                validationFailure.Value.Detail,
                validationFailure.Value.Parameters);
        }

        return WinRackResult.Ok(new VfoxTomlGenerationResult(
            TargetFilePath: string.Empty,
            WriteMode: VfoxTomlWriteMode.FullOverwrite,
            FileExistedBefore: false,
            ResolvedTools: BuildResolvedDictionary(resolvedPairs),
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
            if (!VfoxCommandRunner.TryValidateIdentifier(item.SdkName, out var sdk) ||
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

    private async ValueTask<(bool UseExplicitSettings, WinRackSettings? Settings)> TryLoadSettingsReadOnlyAsync(
        CancellationToken cancellationToken)
    {
        if (_settingsStore is null)
        {
            return (false, null);
        }

        var result = await _settingsStore.LoadReadOnlyNoRepairAsync(cancellationToken).ConfigureAwait(false);
        return result.TryGetSuccess(out var loaded)
            ? (true, loaded.Settings)
            : (true, WinRackSettings.CreateDefault());
    }

    private async ValueTask<WinRackResult<List<(string SdkName, string ExactVersion)>>> ResolveExactVersionsAsync(
        List<VfoxTomlSelection> selections,
        bool useExplicitSettings,
        WinRackSettings? readOnlySettings,
        CancellationToken cancellationToken)
    {
        var resolved = new List<(string SdkName, string ExactVersion)>(selections.Count);

        var installedResult = useExplicitSettings
            ? await _vfoxService.ListInstalledSdksWithSettingsAsync(readOnlySettings, cancellationToken).ConfigureAwait(false)
            : await _vfoxService.ListInstalledSdksAsync(cancellationToken).ConfigureAwait(false);
        if (!installedResult.TryGetSuccess(out var installedSdks))
        {
            installedResult.TryGetFailure(out var installedFailure);
            return WinRackResult.Fail<List<(string, string)>>(
                installedFailure.Code,
                installedFailure.Detail,
                installedFailure.Parameters);
        }

        var installedVersionsBySdk = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var sdk in installedSdks)
        {
            var versionMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rawVer in sdk.Versions.Select(static v => v.Version))
            {
                var normalizedVer = NormalizeVersionToken(rawVer);
                versionMap.TryAdd(normalizedVer, normalizedVer);
                versionMap.TryAdd(rawVer.Trim(), normalizedVer);
            }

            installedVersionsBySdk[sdk.SdkName] = versionMap;
        }

        foreach (var selection in selections)
        {
            var aliasResult = useExplicitSettings
                ? await _vfoxService.ListAliasesWithSettingsAsync(readOnlySettings, selection.SdkName, cancellationToken).ConfigureAwait(false)
                : await _vfoxService.ListAliasesAsync(selection.SdkName, cancellationToken).ConfigureAwait(false);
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
                var normalizedCandidate = NormalizeVersionToken(selection.SelectedVersionOrAlias);
                if (installedVersionsBySdk.TryGetValue(selection.SdkName, out var sdkVersions) &&
                    (sdkVersions.TryGetValue(selection.SelectedVersionOrAlias.Trim(), out var exactInstalled) ||
                     sdkVersions.TryGetValue(normalizedCandidate, out exactInstalled)))
                {
                    exactVersion = exactInstalled;
                }
                else
                {
                    return WinRackResult.Fail<List<(string, string)>>(
                        WinRackErrorCode.ValidationFailed,
                        $"Selection '{selection.SelectedVersionOrAlias}' for SDK '{selection.SdkName}' does not match an alias or locally installed version.");
                }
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
        if (!TryParseTomlDocument(existingContent, out var doc, out var parseError) || doc is null)
        {
            return WinRackResult.Fail<string>(
                WinRackErrorCode.ConfigCorrupted,
                $"Existing .vfox.toml contains syntax errors and cannot be safely merged: {parseError}");
        }

        var toolsTable = doc.Tables.OfType<TableSyntax>()
            .FirstOrDefault(static table => string.Equals(DecodeTableName(table.Name), "tools", StringComparison.OrdinalIgnoreCase));

        if (toolsTable is null)
        {
            EnsureDocumentEndsWithNewline(doc);
            toolsTable = new TableSyntax("tools");
            if ((doc.KeyValues.Any() || doc.Tables.Any()) && !doc.ToString().EndsWith("\n\n", StringComparison.Ordinal))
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
                .FirstOrDefault(kv => string.Equals(DecodeKeyName(kv.Key), sdkName, StringComparison.OrdinalIgnoreCase));

            if (existingKv is not null)
            {
                UpdateToolEntryPreservingStructure(existingKv, exactVersion);
            }
            else
            {
                EnsureTableAcceptsNewItem(toolsTable);
                toolsTable.Items.Add(CreateKeyValueWithNewline(sdkName, exactVersion));
            }
        }

        return WinRackResult.Ok(NormalizeNewlines(doc.ToString()));
    }

    private static void UpdateToolEntryPreservingStructure(KeyValueSyntax keyValue, string newVersion)
    {
        if (keyValue.Value is InlineTableSyntax inlineTable)
        {
            var versionItem = inlineTable.Items
                .Select(static item => item.KeyValue)
                .FirstOrDefault(static kv => kv is not null &&
                    string.Equals(DecodeKeyName(kv.Key), "version", StringComparison.OrdinalIgnoreCase));

            if (versionItem is not null)
            {
                ReplaceScalarStringPreservingTrivia(versionItem, newVersion);
                return;
            }
        }

        ReplaceScalarStringPreservingTrivia(keyValue, newVersion);
    }

    private static void ReplaceScalarStringPreservingTrivia(KeyValueSyntax keyValue, string newVersion)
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

    private static WinRackFailure? ValidateGeneratedToml(
        string generatedContent,
        List<(string SdkName, string ExactVersion)> resolvedPairs)
    {
        var byteCount = StrictUtf8.GetByteCount(generatedContent);
        if (byteCount > MaxTomlBytes)
        {
            return new WinRackFailure(
                WinRackErrorCode.ValidationFailed,
                $"Generated .vfox.toml size ({byteCount} bytes) exceeds the {MaxTomlBytes} byte safety limit.");
        }

        if (!TryParseTomlDocument(generatedContent, out var verifyDoc, out var parseErrorDetail) || verifyDoc is null)
        {
            return new WinRackFailure(
                WinRackErrorCode.GeneralError,
                $"Generated .vfox.toml failed TOML syntax validation: {parseErrorDetail}");
        }

        if (!VerifyAllToolsPresentInParsedDoc(verifyDoc, resolvedPairs, out var missingTool))
        {
            return new WinRackFailure(
                WinRackErrorCode.GeneralError,
                $"Generated .vfox.toml verification failed: expected '{missingTool}' under [tools].");
        }

        return null;
    }

    private static Dictionary<string, string> BuildResolvedDictionary(
        List<(string SdkName, string ExactVersion)> resolvedPairs)
    {
        var resolvedDictionary = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (sdk, version) in resolvedPairs)
        {
            resolvedDictionary[sdk] = version;
        }

        return resolvedDictionary;
    }

    private static bool TryParseTomlDocument(
        string content,
        out DocumentSyntax? doc,
        out string? errorDetail)
    {
        doc = null;
        errorDetail = null;

        try
        {
            var parsed = SyntaxParser.Parse(content, TomlFileName, validate: true);
            if (parsed.HasErrors)
            {
                errorDetail = parsed.Diagnostics.Count > 0
                    ? parsed.Diagnostics[0].ToString()
                    : "TOML syntax error";
                return false;
            }

            doc = parsed;
            return true;
        }
        catch (TomlException ex)
        {
            errorDetail = ex.Message;
            return false;
        }
    }

    private static bool VerifyAllToolsPresentInParsedDoc(
        DocumentSyntax verifyDoc,
        List<(string SdkName, string ExactVersion)> expectedTools,
        out string missingTool)
    {
        missingTool = string.Empty;
        var toolsTable = verifyDoc.Tables.OfType<TableSyntax>()
            .FirstOrDefault(static table => string.Equals(DecodeTableName(table.Name), "tools", StringComparison.OrdinalIgnoreCase));
        if (toolsTable is null)
        {
            missingTool = expectedTools[0].SdkName;
            return false;
        }

        foreach (var (sdkName, expectedVer) in expectedTools)
        {
            var matched = toolsTable.Items.FirstOrDefault(kv =>
                string.Equals(DecodeKeyName(kv.Key), sdkName, StringComparison.OrdinalIgnoreCase));
            var parsedValue = ExtractVersionFromValue(matched?.Value);
            if (!string.Equals(parsedValue, expectedVer, StringComparison.Ordinal))
            {
                missingTool = sdkName;
                return false;
            }
        }

        return true;
    }

    private static string? ExtractVersionFromValue(ValueSyntax? value)
    {
        if (value is StringValueSyntax str)
        {
            return str.Value;
        }

        if (value is InlineTableSyntax inlineTable)
        {
            foreach (var item in inlineTable.Items)
            {
                if (item.KeyValue is { } kv &&
                    string.Equals(DecodeKeyName(kv.Key), "version", StringComparison.OrdinalIgnoreCase) &&
                    kv.Value is StringValueSyntax innerStr)
                {
                    return innerStr.Value;
                }
            }
        }

        return null;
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
            EnsureNodeEndsWithNewline(lastKv);
        }
    }

    private static void EnsureTableEndsWithNewline(TableSyntaxBase table)
    {
        var lastItem = table.Items.LastOrDefault();
        if (lastItem is not null)
        {
            EnsureNodeEndsWithNewline(lastItem);
        }
        else
        {
            EnsureTableHeaderEndsWithNewline(table);
        }
    }

    private static void EnsureTableAcceptsNewItem(TableSyntaxBase table)
        => EnsureTableEndsWithNewline(table);

    private static void EnsureNodeEndsWithNewline(KeyValueSyntax keyValue)
    {
        if (keyValue.EndOfLineToken is null)
        {
            keyValue.EndOfLineToken = SyntaxFactory.NewLine();
            return;
        }

        if (!keyValue.ToString().EndsWith('\n'))
        {
            keyValue.EndOfLineToken.TrailingTrivia ??= [];
            keyValue.EndOfLineToken.TrailingTrivia.Add(SyntaxFactory.NewLineTrivia());
        }
    }

    private static void EnsureTableHeaderEndsWithNewline(TableSyntaxBase table)
    {
        if (table.EndOfLineToken is null)
        {
            table.EndOfLineToken = SyntaxFactory.NewLine();
            return;
        }

        if (!table.ToString().EndsWith('\n'))
        {
            table.EndOfLineToken.TrailingTrivia ??= [];
            table.EndOfLineToken.TrailingTrivia.Add(SyntaxFactory.NewLineTrivia());
        }
    }

    private static KeyValueSyntax CreateKeyValueWithNewline(string key, string value)
        => new(key, new StringValueSyntax(value))
        {
            EndOfLineToken = SyntaxFactory.NewLine(),
        };

    private static string DecodeTableName(KeySyntax? name)
        => DecodeKeyName(name);

    private static string DecodeKeyName(KeySyntax? key)
    {
        if (key is null)
        {
            return string.Empty;
        }

        if (!key.DotKeys.Any())
        {
            if (key.Key is StringValueSyntax strKey && strKey.Value is not null)
            {
                return strKey.Value;
            }

            if (key.Key is BareKeySyntax bareKey)
            {
                return (bareKey.Key?.Text ?? bareKey.ToString()).Trim();
            }
        }

        return key.ToString().Trim();
    }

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

    private static string NormalizeNewlines(string text)
    {
        var lf = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        return lf.EndsWith('\n') ? lf : lf + '\n';
    }
}
