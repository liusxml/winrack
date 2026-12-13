using System.Collections.Frozen;
using System.Text;
using System.Text.RegularExpressions;
using ChonkyBird.WinRack.Core.Foundation.Concurrency;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Core.Vfox.Paths;
using ChonkyBird.WinRack.Core.Vfox.Runner;
using VYaml;
using VYaml.Parser;
using VYaml.Serialization;

namespace ChonkyBird.WinRack.Core.Vfox.Config;

/// <summary>
/// Manages reflection-free reads and safe updates of <c>vfox</c>'s <c>config.yaml</c>.
/// Non-sensitive configuration updates invoke <c>vfox config</c> natively against the user config to preserve
/// comments, while credential-bearing proxy writes bypass CLI arguments and perform comment-preserving atomic writes
/// under <see cref="LockDomain.Vfox"/>.
/// </summary>
public sealed partial class VfoxConfigStore
{
    private const int MaxConfigBytes = 1024 * 1024;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly FrozenDictionary<string, string> CanonicalKeys =
        FrozenDictionary.ToFrozenDictionary(
            [
                new KeyValuePair<string, string>("storage.sdkPath", "storage.sdkPath"),
                new KeyValuePair<string, string>("proxy.enable", "proxy.enable"),
                new KeyValuePair<string, string>("proxy.url", "proxy.url"),
                new KeyValuePair<string, string>("path.mode", "path.mode"),
                new KeyValuePair<string, string>("path.preserve", "path.preserve"),
                new KeyValuePair<string, string>("legacyVersionFile.enable", "legacyVersionFile.enable"),
                new KeyValuePair<string, string>("legacyVersionFile.strategy", "legacyVersionFile.strategy"),
                new KeyValuePair<string, string>("registry.address", "registry.address"),
                new KeyValuePair<string, string>("diagnostics.ignore", "diagnostics.ignore"),
                new KeyValuePair<string, string>("cache.availableHookDuration", "cache.availableHookDuration"),
                new KeyValuePair<string, string>("gitignore.enable", "gitignore.enable"),
                new KeyValuePair<string, string>("diagnostics.onUse", "diagnostics.onUse"),
                new KeyValuePair<string, string>("github.baseUrl", "github.baseUrl"),
                new KeyValuePair<string, string>("plugin.http.timeout", "plugin.http.timeout"),
                new KeyValuePair<string, string>("plugin.http.downloadTimeout", "plugin.http.downloadTimeout"),
            ],
            StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> ScoopProxySentinels =
        FrozenSet.ToFrozenSet(["default", "currentuser"], StringComparer.OrdinalIgnoreCase);

    private readonly IVfoxPathResolver _pathResolver;
    private readonly VfoxCommandRunner _commandRunner;
    private readonly ICrossProcessLockManager _lockManager;
    private readonly AtomicFileWriter _atomicFileWriter;
    private readonly WinRackSettingsStore? _settingsStore;
    private readonly IChangeJournal? _changeJournal;
    private readonly IAuditLogWriter? _auditLogWriter;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of <see cref="VfoxConfigStore"/>.
    /// </summary>
    /// <param name="pathResolver">Resolved <c>vfox</c> path provider.</param>
    /// <param name="commandRunner">Guarded <c>vfox</c> CLI runner.</param>
    /// <param name="lockManager">Cross-process lock manager guarding <see cref="LockDomain.Vfox"/>.</param>
    /// <param name="atomicFileWriter">Optional atomic file writer; defaults to <see cref="AtomicFileWriter.Default"/>.</param>
    /// <param name="settingsStore">Optional settings store supplying <c>customVfoxHome</c>.</param>
    /// <param name="changeJournal">Optional rollback snapshot journal recording <see cref="ChangeTrigger.VfoxConfig"/>.</param>
    /// <param name="auditLogWriter">Optional operational audit writer.</param>
    /// <param name="timeProvider">Optional injectable time provider.</param>
    public VfoxConfigStore(
        IVfoxPathResolver pathResolver,
        VfoxCommandRunner commandRunner,
        ICrossProcessLockManager lockManager,
        AtomicFileWriter? atomicFileWriter = null,
        WinRackSettingsStore? settingsStore = null,
        IChangeJournal? changeJournal = null,
        IAuditLogWriter? auditLogWriter = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(pathResolver);
        ArgumentNullException.ThrowIfNull(commandRunner);
        ArgumentNullException.ThrowIfNull(lockManager);

        _pathResolver = pathResolver;
        _commandRunner = commandRunner;
        _lockManager = lockManager;
        _atomicFileWriter = atomicFileWriter ?? AtomicFileWriter.Default;
        _settingsStore = settingsStore;
        _changeJournal = changeJournal;
        _auditLogWriter = auditLogWriter;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Loads and deserializes <c>config.yaml</c> via source-generated <c>VYaml</c>, merging optional shared
    /// defaults from <see cref="VfoxEnvironmentInfo.SharedConfigFilePath"/> beneath user settings in
    /// <see cref="VfoxEnvironmentInfo.ConfigFilePath"/>.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Typed <see cref="VfoxConfigDocument"/> snapshot or structured validation/corruption failure.</returns>
    public async ValueTask<WinRackResult<VfoxConfigDocument>> LoadAsync(CancellationToken cancellationToken = default)
    {
        var envResult = await ResolveEnvironmentPathsAsync(cancellationToken).ConfigureAwait(false);
        if (!envResult.TryGetSuccess(out var env))
        {
            envResult.TryGetFailure(out var envFailure);
            return WinRackResult.Fail<VfoxConfigDocument>(envFailure.Code, envFailure.Detail, envFailure.Parameters);
        }

        return await LoadFromEnvironmentAsync(env, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Updates an allowlisted <c>vfox</c> configuration key via <c>vfox config</c>, or delegates credential-bearing
    /// <c>proxy.url</c> updates directly to <see cref="SyncProxyAsync(bool, string?, CancellationToken)"/> so secrets never appear in CLI arguments.
    /// </summary>
    /// <param name="key">Dotted key name (for example <c>path.mode</c> or <c>storage.sdkPath</c>).</param>
    /// <param name="value">Desired scalar or comma-delimited value.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// Mutation outcome containing commit status, optional pending snapshot identifier, and refreshed document or reload failure;
    /// returns failure when validation, locking, or pre-commit execution fails.
    /// </returns>
    public async ValueTask<WinRackResult<VfoxConfigMutationResult>> SetValueAsync(
        string key,
        string? value,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(key) || !CanonicalKeys.TryGetValue(key.Trim(), out var canonicalKey))
        {
            return WinRackResult.Fail<VfoxConfigMutationResult>(
                WinRackErrorCode.ValidationFailed,
                "Unsupported vfox configuration key.");
        }

        if (canonicalKey.Equals("proxy.url", StringComparison.Ordinal))
        {
            if (IsScoopProxySentinel(value))
            {
                return WinRackResult.Fail<VfoxConfigMutationResult>(
                    WinRackErrorCode.ValidationFailed,
                    "Scoop proxy keywords ('default'/'currentuser') cannot be used in vfox config.yaml.");
            }

            if (ContainsProxyCredentials(value))
            {
                // Preserve existing proxy.enable atomically under LockDomain.Vfox when only updating proxy.url.
                return await SyncProxyCoreAsync(
                    enableOverride: null,
                    value,
                    preserveExistingUrl: false,
                    ChangeTrigger.VfoxConfig,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        if (canonicalKey.Equals("path.preserve", StringComparison.Ordinal) ||
            canonicalKey.Equals("diagnostics.ignore", StringComparison.Ordinal))
        {
            var tokens = SplitListTokens(value);
            return await SetStringListAsync(canonicalKey, tokens, cancellationToken).ConfigureAwait(false);
        }

        if (canonicalKey.Equals("registry.address", StringComparison.Ordinal) &&
            string.IsNullOrWhiteSpace(value))
        {
            return await ResetRegistryAddressAsync(cancellationToken).ConfigureAwait(false);
        }

        if (canonicalKey.Equals("github.baseUrl", StringComparison.Ordinal) &&
            string.IsNullOrWhiteSpace(value))
        {
            return await ResetGithubBaseUrlAsync(cancellationToken).ConfigureAwait(false);
        }

        if ((canonicalKey.Equals("plugin.http.timeout", StringComparison.Ordinal) ||
             canonicalKey.Equals("plugin.http.downloadTimeout", StringComparison.Ordinal)) &&
            string.IsNullOrWhiteSpace(value))
        {
            return await ExecuteConfigCliWriteAsync(
                "vfox.config.unset",
                ["config", "--unset", canonicalKey],
                $"Reset vfox {canonicalKey} override",
                cancellationToken).ConfigureAwait(false);
        }

        var valueValidation = ValidateAndNormalizeConfigValue(canonicalKey, value);
        if (!valueValidation.TryGetSuccess(out var normalizedValue))
        {
            valueValidation.TryGetFailure(out var valFailure);
            return WinRackResult.Fail<VfoxConfigMutationResult>(valFailure.Code, valFailure.Detail, valFailure.Parameters);
        }

        var summary = SensitiveDataRedactor.Redact($"Update vfox {canonicalKey} = {normalizedValue}");
        return await ExecuteConfigCliWriteAsync(
            "vfox.config.set",
            ["config", canonicalKey, normalizedValue],
            summary,
            cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<WinRackResult<VfoxConfigMutationResult>> ExecuteConfigCliWriteAsync(
        string operationName,
        IReadOnlyList<string> cliArguments,
        string summary,
        CancellationToken cancellationToken)
    {
        string? recordedSnapshotId = null;
        VfoxEnvironmentInfo? resolvedEnv = null;

        var runResult = await _commandRunner.RunWriteAsync(
            operationName,
            cliArguments,
            timeout: null,
            hasExplicitTimeout: false,
            beforeWriteUnderLock: async (env, ct) =>
            {
                resolvedEnv = env;
                if (_changeJournal is null || string.IsNullOrWhiteSpace(env.ConfigFilePath))
                {
                    return WinRackResult.Ok();
                }

                var snapResult = await TryRecordPreChangeSnapshotAsync(env.ConfigFilePath, summary, ct).ConfigureAwait(false);
                if (!snapResult.TryGetSuccess(out var snapId))
                {
                    snapResult.TryGetFailure(out var snapFailure);
                    return WinRackResult.Fail(snapFailure.Code, snapFailure.Detail, snapFailure.Parameters);
                }

                recordedSnapshotId = snapId;
                return WinRackResult.Ok();
            },
            afterWriteSuccessUnderLock: async (env, ct) =>
            {
                if (recordedSnapshotId is null || _changeJournal is null)
                {
                    return WinRackResult.Ok();
                }

                WinRackResult<ChangeSnapshot> finResult;
                try
                {
                    finResult = await _changeJournal.FinalizePostChangeStateAsync(recordedSnapshotId, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or OperationCanceledException)
                {
                    var throwParameters = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["snapshotId"] = recordedSnapshotId,
                    };
                    var failureCode = ex is OperationCanceledException
                        ? WinRackErrorCode.Cancelled
                        : WinRackErrorCode.GeneralError;
                    return WinRackResult.Fail(failureCode, ex.Message, throwParameters);
                }

                if (!finResult.TryGetSuccess(out _))
                {
                    finResult.TryGetFailure(out var finFailure);
                    var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["snapshotId"] = recordedSnapshotId,
                    };
                    return WinRackResult.Fail(finFailure.Code, finFailure.Detail, parameters);
                }

                return WinRackResult.Ok();
            },
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (!runResult.TryGetSuccess(out var cmdResult))
        {
            runResult.TryGetFailure(out var runFailure);
            return WinRackResult.Fail<VfoxConfigMutationResult>(runFailure.Code, runFailure.Detail, runFailure.Parameters);
        }

        var loadResult = await ReloadCommittedConfigBestEffortAsync(resolvedEnv, cancellationToken).ConfigureAwait(false);

        var pendingId = !cmdResult.SnapshotFinalized
            ? cmdResult.PendingSnapshotId ?? recordedSnapshotId
            : null;
        return BuildCommittedMutationResult(loadResult, cmdResult.SnapshotFinalized, pendingId);
    }

    /// <summary>
    /// Updates <c>proxy.enable</c> and <c>proxy.url</c> in user <c>config.yaml</c> via comment-preserving atomic YAML
    /// replacement under <see cref="LockDomain.Vfox"/> so embedded proxy credentials never traverse process command lines.
    /// </summary>
    /// <param name="enable">Whether the HTTP/HTTPS proxy should be enabled.</param>
    /// <param name="proxyUrl">Optional proxy endpoint URL (supports <c>user:pass@host:port</c>; rejects Scoop sentinels).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// Mutation outcome containing commit status and refreshed document or reload failure;
    /// returns failure when validation, size checks, locking, or disk write fails before commit.
    /// </returns>
    public ValueTask<WinRackResult<VfoxConfigMutationResult>> SyncProxyAsync(
        bool enable,
        string? proxyUrl,
        CancellationToken cancellationToken = default)
        => SyncProxyAsync(enable, proxyUrl, ChangeTrigger.VfoxConfig, cancellationToken);

    /// <summary>
    /// Updates <c>proxy.enable</c> and <c>proxy.url</c> in user <c>config.yaml</c> via comment-preserving atomic YAML
    /// replacement under <see cref="LockDomain.Vfox"/> with an explicit <see cref="ChangeTrigger"/>.
    /// </summary>
    /// <param name="enable">Whether the HTTP/HTTPS proxy should be enabled.</param>
    /// <param name="proxyUrl">Optional proxy endpoint URL (supports <c>user:pass@host:port</c>; rejects Scoop sentinels).</param>
    /// <param name="trigger">Change journal trigger recorded for the pre-change snapshot.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Mutation outcome containing commit status and refreshed document or reload failure.</returns>
    public ValueTask<WinRackResult<VfoxConfigMutationResult>> SyncProxyAsync(
        bool enable,
        string? proxyUrl,
        ChangeTrigger trigger,
        CancellationToken cancellationToken = default)
        => SyncProxyCoreAsync(enableOverride: enable, proxyUrl, preserveExistingUrl: false, trigger, cancellationToken);

    /// <summary>
    /// Updates only <c>proxy.enable</c> in user <c>config.yaml</c> under <see cref="LockDomain.Vfox"/>,
    /// preserving any saved or externally modified <c>proxy.url</c> and YAML comments.
    /// </summary>
    /// <param name="enable">Whether the HTTP/HTTPS proxy should be enabled.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// Mutation outcome containing commit status and refreshed document or reload failure;
    /// returns failure when path resolution, size checks, locking, or disk write fails before commit.
    /// </returns>
    public ValueTask<WinRackResult<VfoxConfigMutationResult>> SetProxyEnabledAsync(
        bool enable,
        CancellationToken cancellationToken = default)
        => SetProxyEnabledAsync(enable, ChangeTrigger.VfoxConfig, cancellationToken);

    /// <summary>
    /// Updates only <c>proxy.enable</c> in user <c>config.yaml</c> under <see cref="LockDomain.Vfox"/> with an explicit
    /// <see cref="ChangeTrigger"/>, preserving any saved or externally modified <c>proxy.url</c> and YAML comments.
    /// </summary>
    /// <param name="enable">Whether the HTTP/HTTPS proxy should be enabled.</param>
    /// <param name="trigger">Change journal trigger recorded for the pre-change snapshot.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Mutation outcome containing commit status and refreshed document or reload failure.</returns>
    public ValueTask<WinRackResult<VfoxConfigMutationResult>> SetProxyEnabledAsync(
        bool enable,
        ChangeTrigger trigger,
        CancellationToken cancellationToken = default)
        => SyncProxyCoreAsync(enableOverride: enable, proxyUrl: null, preserveExistingUrl: true, trigger, cancellationToken);

    /// <summary>
    /// Validates and normalizes an allowlisted scalar <c>vfox</c> configuration key/value pair without mutating disk.
    /// </summary>
    /// <param name="key">Dotted key name (for example <c>cache.availableHookDuration</c> or <c>registry.address</c>).</param>
    /// <param name="value">Candidate value to validate.</param>
    /// <returns>Normalized configuration value or a structured validation failure.</returns>
    public static WinRackResult<string> ValidateConfigValue(string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(key) || !CanonicalKeys.TryGetValue(key.Trim(), out var canonicalKey))
        {
            return WinRackResult.Fail<string>(
                WinRackErrorCode.ValidationFailed,
                "Unsupported vfox configuration key.");
        }

        if ((canonicalKey.Equals("registry.address", StringComparison.Ordinal) ||
             canonicalKey.Equals("github.baseUrl", StringComparison.Ordinal) ||
             canonicalKey.Equals("plugin.http.timeout", StringComparison.Ordinal) ||
             canonicalKey.Equals("plugin.http.downloadTimeout", StringComparison.Ordinal)) &&
            string.IsNullOrWhiteSpace(value))
        {
            return WinRackResult.Ok(string.Empty);
        }

        if (canonicalKey.Equals("proxy.url", StringComparison.Ordinal) && IsScoopProxySentinel(value))
        {
            return WinRackResult.Fail<string>(
                WinRackErrorCode.ValidationFailed,
                "Scoop proxy keywords ('default'/'currentuser') cannot be used in vfox config.yaml.");
        }

        return ValidateAndNormalizeConfigValue(canonicalKey, value);
    }

    /// <summary>
    /// Validates and normalizes an allowlisted list-valued <c>vfox</c> configuration key (<c>path.preserve</c> or
    /// <c>diagnostics.ignore</c>) without mutating disk.
    /// </summary>
    /// <param name="key">Target list configuration key.</param>
    /// <param name="items">Candidate item list.</param>
    /// <returns>Normalized items or a structured validation failure.</returns>
    public static WinRackResult<IReadOnlyList<string>> ValidateStringList(
        string key,
        IReadOnlyList<string> items)
    {
        ArgumentNullException.ThrowIfNull(items);

        if (string.IsNullOrWhiteSpace(key) || !CanonicalKeys.TryGetValue(key.Trim(), out var canonicalKey))
        {
            return WinRackResult.Fail<IReadOnlyList<string>>(
                WinRackErrorCode.ValidationFailed,
                "Unsupported vfox configuration key.");
        }

        if (!canonicalKey.Equals("path.preserve", StringComparison.Ordinal) &&
            !canonicalKey.Equals("diagnostics.ignore", StringComparison.Ordinal))
        {
            return WinRackResult.Fail<IReadOnlyList<string>>(
                WinRackErrorCode.ValidationFailed,
                $"Configuration key '{canonicalKey}' does not accept list values.");
        }

        var normalizedItems = new List<string>(items.Count);
        foreach (var rawItem in items)
        {
            if (string.IsNullOrWhiteSpace(rawItem))
            {
                continue;
            }

            if (canonicalKey.Equals("path.preserve", StringComparison.Ordinal))
            {
                if (!LocalPathGuard.TryNormalizeLocalPath(rawItem, out var normalizedPath))
                {
                    return WinRackResult.Fail<IReadOnlyList<string>>(
                        WinRackErrorCode.ValidationFailed,
                        "Each vfox path.preserve entry must be a local drive-rooted directory path.");
                }

                normalizedItems.Add(normalizedPath);
            }
            else
            {
                if (!VfoxCommandRunner.TryValidateToken(rawItem, out var token) ||
                    token.Any(static ch => char.IsWhiteSpace(ch)))
                {
                    return WinRackResult.Fail<IReadOnlyList<string>>(
                        WinRackErrorCode.ValidationFailed,
                        "Each vfox diagnostics.ignore entry must be a valid non-empty code token without whitespace.");
                }

                normalizedItems.Add(token);
            }
        }

        return WinRackResult.Ok<IReadOnlyList<string>>(normalizedItems);
    }

    /// <summary>
    /// Updates a list-valued <c>vfox</c> configuration key (<c>path.preserve</c> or <c>diagnostics.ignore</c>)
    /// in user <c>config.yaml</c> using comment-preserving YAML sequence edits under <see cref="LockDomain.Vfox"/>,
    /// bypassing the upstream <c>vfox config</c> CLI which rejects sequence keys.
    /// </summary>
    /// <param name="key">Target configuration key (<c>path.preserve</c> or <c>diagnostics.ignore</c>).</param>
    /// <param name="items">Ordered item values (empty clears the sequence to <c>[]</c>).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Mutation outcome containing commit status and refreshed document or reload failure.</returns>
    public ValueTask<WinRackResult<VfoxConfigMutationResult>> SetStringListAsync(
        string key,
        IReadOnlyList<string> items,
        CancellationToken cancellationToken = default)
    {
        var validationResult = ValidateStringList(key, items);
        if (!validationResult.TryGetSuccess(out var normalizedItems))
        {
            validationResult.TryGetFailure(out var validationFailure);
            return ValueTask.FromResult(WinRackResult.Fail<VfoxConfigMutationResult>(
                validationFailure.Code,
                validationFailure.Detail,
                validationFailure.Parameters));
        }

        var canonicalKey = CanonicalKeys[key.Trim()];
        var (sectionName, childKey) = canonicalKey.Equals("path.preserve", StringComparison.Ordinal)
            ? ("path", "preserve")
            : ("diagnostics", "ignore");

        return RewriteUserConfigYamlAsync(
            "vfox.config.setList",
            (_, existingText, _) =>
            {
                var updatedYaml = UpsertNestedListPreservingComments(existingText, sectionName, childKey, normalizedItems);
                var summary = $"Update vfox {canonicalKey} ({normalizedItems.Count} item(s))";
                return ValueTask.FromResult((updatedYaml, summary));
            },
            cancellationToken);
    }

    /// <summary>
    /// Removes any user override for <c>registry.address</c> in <c>config.yaml</c> under <see cref="LockDomain.Vfox"/>,
    /// restoring <c>vfox</c>'s default registry while preserving comments and sibling keys.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Mutation outcome containing commit status and refreshed document or reload failure.</returns>
    public ValueTask<WinRackResult<VfoxConfigMutationResult>> ResetRegistryAddressAsync(
        CancellationToken cancellationToken = default)
        => ResetNestedKeyAsync(
            "vfox.config.resetRegistry",
            "registry",
            "address",
            "Reset vfox registry.address override",
            cancellationToken);

    /// <summary>
    /// Removes any user override for <c>github.baseUrl</c> in <c>config.yaml</c> under <see cref="LockDomain.Vfox"/>,
    /// restoring official GitHub download URLs while preserving comments and sibling keys.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Mutation outcome containing commit status and refreshed document or reload failure.</returns>
    public ValueTask<WinRackResult<VfoxConfigMutationResult>> ResetGithubBaseUrlAsync(
        CancellationToken cancellationToken = default)
        => ResetNestedKeyAsync(
            "vfox.config.resetGithubBaseUrl",
            "github",
            "baseUrl",
            "Reset vfox github.baseUrl override",
            cancellationToken);

    private ValueTask<WinRackResult<VfoxConfigMutationResult>> ResetNestedKeyAsync(
        string operationName,
        string sectionName,
        string childKey,
        string summary,
        CancellationToken cancellationToken)
        => RewriteUserConfigYamlAsync(
            operationName,
            (_, existingText, _) =>
            {
                var updatedYaml = RemoveNestedKeyPreservingComments(existingText, sectionName, childKey);
                return ValueTask.FromResult((updatedYaml, summary));
            },
            cancellationToken);

    private ValueTask<WinRackResult<VfoxConfigMutationResult>> SyncProxyCoreAsync(
        bool? enableOverride,
        string? proxyUrl,
        bool preserveExistingUrl,
        ChangeTrigger trigger,
        CancellationToken cancellationToken)
    {
        if (!preserveExistingUrl && IsScoopProxySentinel(proxyUrl))
        {
            return ValueTask.FromResult(WinRackResult.Fail<VfoxConfigMutationResult>(
                WinRackErrorCode.ValidationFailed,
                "Scoop proxy keywords ('default'/'currentuser') cannot be written to vfox config.yaml."));
        }

        string? normalizedProxyUrl = null;
        if (!preserveExistingUrl && !string.IsNullOrWhiteSpace(proxyUrl))
        {
            var trimmedUrl = proxyUrl.Trim();
            if (!TryValidateProxyUrl(trimmedUrl))
            {
                return ValueTask.FromResult(WinRackResult.Fail<VfoxConfigMutationResult>(
                    WinRackErrorCode.ValidationFailed,
                    "vfox proxy URL must be a valid HTTP, HTTPS, or SOCKS URI without control characters."));
            }

            normalizedProxyUrl = trimmedUrl;
        }

        return RewriteUserConfigYamlAsync(
            "vfox.config.syncProxy",
            async (env, existingText, ct) =>
            {
                var effectiveEnable = enableOverride ?? await ResolveExistingProxyEnableUnderLockAsync(env, existingText, ct).ConfigureAwait(false);
                var summaryText = preserveExistingUrl
                    ? $"Update vfox proxy.enable={effectiveEnable} (preserve url)"
                    : $"Sync vfox proxy (enable={effectiveEnable}, url={normalizedProxyUrl ?? "<empty>"})";
                var updatedYaml = UpsertProxySectionPreservingComments(existingText, effectiveEnable, normalizedProxyUrl, preserveExistingUrl);
                return (updatedYaml, summaryText);
            },
            cancellationToken,
            trigger);
    }

    private async ValueTask<WinRackResult<VfoxConfigMutationResult>> RewriteUserConfigYamlAsync(
        string operationName,
        Func<VfoxEnvironmentInfo, string, CancellationToken, ValueTask<(string UpdatedYaml, string RedactedSummary)>> transformAsync,
        CancellationToken cancellationToken,
        ChangeTrigger trigger = ChangeTrigger.VfoxConfig)
    {
        var envResult = await ResolveEnvironmentPathsAsync(cancellationToken).ConfigureAwait(false);
        if (!envResult.TryGetSuccess(out var env))
        {
            envResult.TryGetFailure(out var envFailure);
            return WinRackResult.Fail<VfoxConfigMutationResult>(envFailure.Code, envFailure.Detail, envFailure.Parameters);
        }

        if (string.IsNullOrWhiteSpace(env.ConfigFilePath))
        {
            return WinRackResult.Fail<VfoxConfigMutationResult>(
                WinRackErrorCode.ValidationFailed,
                "Unable to resolve vfox config.yaml target path.");
        }

        var lockResult = await _lockManager.AcquireAsync(
            LockDomain.Vfox,
            operationName,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!lockResult.TryGetSuccess(out var lease))
        {
            lockResult.TryGetFailure(out var lockFailure);
            return WinRackResult.Fail<VfoxConfigMutationResult>(lockFailure.Code, lockFailure.Detail, lockFailure.Parameters);
        }

        string redactedSummary;
        await using (lease.ConfigureAwait(false))
        {
            byte[]? existingBytes = null;
            var existingText = string.Empty;

            if (File.Exists(env.ConfigFilePath))
            {
                var (readOk, bytes) = await AtomicFileWriter.TryReadBoundedBytesSharedAsync(
                    env.ConfigFilePath,
                    MaxConfigBytes,
                    cancellationToken).ConfigureAwait(false);
                if (!readOk)
                {
                    return WinRackResult.Fail<VfoxConfigMutationResult>(
                        WinRackErrorCode.ValidationFailed,
                        $"vfox config.yaml exceeds the {MaxConfigBytes} byte safety limit.");
                }

                existingBytes = bytes;
                var stripped = AtomicFileWriter.StripUtf8Bom(bytes);
                existingText = Utf8NoBom.GetString(stripped.Span);
            }

            byte[] newBytes;
            try
            {
                var (updatedYaml, rawSummary) = await transformAsync(env, existingText, cancellationToken).ConfigureAwait(false);
                redactedSummary = SensitiveDataRedactor.Redact(rawSummary);

                newBytes = Utf8NoBom.GetBytes(updatedYaml);
            }
            catch (FormatException ex)
            {
                return WinRackResult.Fail<VfoxConfigMutationResult>(WinRackErrorCode.ValidationFailed, ex.Message);
            }

            if (newBytes.Length > MaxConfigBytes)
            {
                return WinRackResult.Fail<VfoxConfigMutationResult>(
                    WinRackErrorCode.ValidationFailed,
                    $"Updated vfox config.yaml ({newBytes.Length} bytes) exceeds the {MaxConfigBytes} byte safety limit.");
            }

            if (_changeJournal is not null)
            {
                var expectedPostHash = FileChangeJournal.ComputeSha256Hex(newBytes);
                var snapResult = await RecordPreChangeSnapshotFromBytesAsync(
                    env.ConfigFilePath,
                    existingBytes,
                    redactedSummary,
                    expectedPostHash,
                    cancellationToken,
                    trigger).ConfigureAwait(false);
                if (!snapResult.TryGetSuccess(out _))
                {
                    snapResult.TryGetFailure(out var snapFailure);
                    return WinRackResult.Fail<VfoxConfigMutationResult>(snapFailure.Code, snapFailure.Detail, snapFailure.Parameters);
                }
            }

            try
            {
                var parentDir = Path.GetDirectoryName(env.ConfigFilePath);
                if (!string.IsNullOrEmpty(parentDir))
                {
                    Directory.CreateDirectory(parentDir);
                }

                await _atomicFileWriter.WriteAllBytesAsync(env.ConfigFilePath, newBytes, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Leave pre-bound expected hash untouched so pre-change tolerance holds without binding to concurrent external edits.
                return WinRackResult.Fail<VfoxConfigMutationResult>(WinRackErrorCode.GeneralError, ex.Message);
            }
        }

        await WriteAuditBestEffortAsync(
            operationName,
            redactedSummary,
            AuditOutcome.Success,
            WinRackErrorCode.None).ConfigureAwait(false);

        var loaded = await ReloadCommittedConfigBestEffortAsync(env, cancellationToken).ConfigureAwait(false);
        return BuildCommittedMutationResult(loaded, snapshotFinalized: true, pendingSnapshotId: null);
    }

    internal static string UpsertProxySectionPreservingComments(
        string existingYaml,
        bool enable,
        string? proxyUrl,
        bool preserveExistingUrl = false)
    {
        var lines = SplitYamlLinesNormalized(existingYaml);

        var proxyHeaderIndex = FindTopLevelSectionHeaderIndex(lines, "proxy");
        var enableScalar = enable ? "true" : "false";
        var quotedUrl = $"\"{EscapeYamlDoubleQuoted(proxyUrl ?? string.Empty)}\"";

        if (proxyHeaderIndex < 0)
        {
            lines.Add("proxy:");
            lines.Add($"  enable: {enableScalar}");
            if (!preserveExistingUrl)
            {
                lines.Add($"  url: {quotedUrl}");
            }
        }
        else
        {
            UpdateExistingProxySection(lines, proxyHeaderIndex, enableScalar, quotedUrl, preserveExistingUrl);
        }

        return string.Join('\n', lines) + '\n';
    }

    internal static string UpsertNestedListPreservingComments(
        string existingYaml,
        string sectionName,
        string childKey,
        IReadOnlyList<string> items)
    {
        var lines = SplitYamlLinesNormalized(existingYaml);
        var headerIndex = FindTopLevelSectionHeaderIndex(lines, sectionName);

        if (headerIndex < 0)
        {
            lines.Add($"{sectionName}:");
            AppendSequenceEntryLines(lines, "  ", childKey, items, string.Empty, lines.Count);
            return string.Join('\n', lines) + '\n';
        }

        NormalizeSectionHeaderToBlock(lines, headerIndex, sectionName);
        var sectionEndExclusive = FindSectionEndIndex(lines, headerIndex + 1);
        var indent = DetectChildIndent(lines, headerIndex + 1, sectionEndExclusive);

        var keyIndex = -1;
        var lastChildLineIndex = headerIndex;
        for (var i = headerIndex + 1; i < sectionEndExclusive; i++)
        {
            var line = lines[i];
            var trimmed = line.TrimStart();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                continue;
            }

            if (TryMatchChildKey(line, childKey))
            {
                keyIndex = i;
                break;
            }

            lastChildLineIndex = i;
        }

        if (keyIndex < 0)
        {
            AppendSequenceEntryLines(lines, indent, childKey, items, string.Empty, lastChildLineIndex + 1);
        }
        else
        {
            var keyLine = lines[keyIndex];
            var trimmedStart = keyLine.TrimStart();
            var keyIndentCount = keyLine.Length - trimmedStart.Length;
            var keyIndent = keyLine[..keyIndentCount];
            _ = StripUnquotedInlineComment(keyLine, out var trailingComment);

            var spanEndExclusive = FindListValueEndExclusive(lines, keyIndex, keyIndentCount, sectionEndExclusive);
            var preservedComments = new List<string>();
            for (var i = keyIndex + 1; i < spanEndExclusive; i++)
            {
                if (lines[i].TrimStart().StartsWith('#'))
                {
                    preservedComments.Add(lines[i]);
                }
            }

            lines.RemoveRange(keyIndex, spanEndExclusive - keyIndex);
            AppendSequenceEntryLines(lines, keyIndent, childKey, items, trailingComment, keyIndex);
            var commentInsertIndex = keyIndex + (items.Count == 0 ? 1 : 1 + items.Count);
            for (var i = 0; i < preservedComments.Count; i++)
            {
                lines.Insert(commentInsertIndex + i, preservedComments[i]);
            }
        }

        return string.Join('\n', lines) + '\n';
    }

    internal static string RemoveNestedKeyPreservingComments(
        string existingYaml,
        string sectionName,
        string childKey)
    {
        var lines = SplitYamlLinesNormalized(existingYaml);
        var headerIndex = FindTopLevelSectionHeaderIndex(lines, sectionName);
        if (headerIndex < 0)
        {
            return lines.Count == 0 ? "\n" : string.Join('\n', lines) + '\n';
        }

        NormalizeSectionHeaderToBlock(lines, headerIndex, sectionName);
        var sectionEndExclusive = FindSectionEndIndex(lines, headerIndex + 1);
        for (var i = headerIndex + 1; i < sectionEndExclusive; i++)
        {
            var line = lines[i];
            var trimmed = line.TrimStart();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                continue;
            }

            if (TryMatchChildKey(line, childKey))
            {
                var keyIndentCount = line.Length - trimmed.Length;
                var spanEndExclusive = FindListValueEndExclusive(lines, i, keyIndentCount, sectionEndExclusive);
                lines.RemoveRange(i, spanEndExclusive - i);
                break;
            }
        }

        return lines.Count == 0 ? "\n" : string.Join('\n', lines) + '\n';
    }

    private static List<string> SplitYamlLinesNormalized(string existingYaml)
    {
        var lines = string.IsNullOrEmpty(existingYaml)
            ? []
            : existingYaml.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').ToList();

        if (lines.Count > 0 && lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        return lines;
    }

    private static void NormalizeSectionHeaderToBlock(List<string> lines, int headerIndex, string sectionName)
    {
        var headerLine = lines[headerIndex];
        var headerWithoutComment = StripUnquotedInlineComment(headerLine, out var headerComment).TrimEnd();
        if (headerWithoutComment.Equals($"{sectionName}:", StringComparison.Ordinal) ||
            headerWithoutComment.Equals($"\"{sectionName}\":", StringComparison.Ordinal) ||
            headerWithoutComment.Equals($"'{sectionName}':", StringComparison.Ordinal))
        {
            return;
        }

        var colonIdx = headerWithoutComment.IndexOf(':');
        var keyPrefix = colonIdx > 0 ? headerWithoutComment[..(colonIdx + 1)] : $"{sectionName}:";
        var afterColon = colonIdx >= 0 ? headerWithoutComment[(colonIdx + 1)..].Trim() : string.Empty;

        if (afterColon.Length == 0 ||
            afterColon.Equals("{}", StringComparison.Ordinal) ||
            afterColon.Equals("~", StringComparison.Ordinal) ||
            afterColon.Equals("null", StringComparison.OrdinalIgnoreCase))
        {
            lines[headerIndex] = string.IsNullOrEmpty(headerComment)
                ? keyPrefix
                : $"{keyPrefix}{headerComment}";
            return;
        }

        if (!afterColon.StartsWith('{') || !afterColon.EndsWith('}'))
        {
            throw new FormatException(
                $"Section '{sectionName}' uses a YAML representation that cannot be safely rewritten in-place.");
        }

        var inner = afterColon[1..^1].Trim();
        var entries = SplitTopLevelFlowMappingEntries(inner);
        lines[headerIndex] = string.IsNullOrEmpty(headerComment)
            ? keyPrefix
            : $"{keyPrefix}{headerComment}";

        for (var i = 0; i < entries.Count; i++)
        {
            lines.Insert(headerIndex + 1 + i, $"  {entries[i]}");
        }
    }

    private static List<string> SplitTopLevelFlowMappingEntries(string inner)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(inner))
        {
            return result;
        }

        var bracketDepth = 0;
        var braceDepth = 0;
        var inSingle = false;
        var skipNextSingleQuote = false;
        var inDouble = false;
        var escaped = false;
        var start = 0;

        for (var i = 0; i < inner.Length; i++)
        {
            var ch = inner[i];
            if (inDouble)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (ch == '\\')
                {
                    escaped = true;
                }
                else if (ch == '"')
                {
                    inDouble = false;
                }

                continue;
            }

            if (inSingle)
            {
                if (skipNextSingleQuote)
                {
                    skipNextSingleQuote = false;
                }
                else if (ch == '\'')
                {
                    if (i + 1 < inner.Length && inner[i + 1] == '\'')
                    {
                        skipNextSingleQuote = true;
                    }
                    else
                    {
                        inSingle = false;
                    }
                }

                continue;
            }

            switch (ch)
            {
                case '"':
                    inDouble = true;
                    break;
                case '\'':
                    inSingle = true;
                    break;
                case '[':
                    bracketDepth++;
                    break;
                case ']':
                    bracketDepth--;
                    if (bracketDepth < 0)
                    {
                        throw new FormatException("Malformed YAML flow bracket inside mapping.");
                    }

                    break;
                case '{':
                    braceDepth++;
                    break;
                case '}':
                    braceDepth--;
                    if (braceDepth < 0)
                    {
                        throw new FormatException("Malformed YAML flow brace inside mapping.");
                    }

                    break;
                case ',' when bracketDepth == 0 && braceDepth == 0:
                    AddValidatedFlowEntry(inner.AsSpan(start, i - start), result);
                    start = i + 1;
                    break;
            }
        }

        if (inSingle || inDouble || bracketDepth != 0 || braceDepth != 0)
        {
            throw new FormatException("Unterminated YAML flow mapping in config.yaml.");
        }

        AddValidatedFlowEntry(inner.AsSpan(start), result);
        return result;
    }

    private static void AddValidatedFlowEntry(ReadOnlySpan<char> slice, List<string> entries)
    {
        var trimmed = slice.Trim();
        if (trimmed.Length == 0)
        {
            return;
        }

        var colonIdx = FindFlowEntrySeparatorIndex(trimmed);
        if (colonIdx <= 0)
        {
            throw new FormatException("Malformed key-value entry inside YAML flow mapping.");
        }

        var keyWithColon = trimmed[..(colonIdx + 1)];
        var valuePart = trimmed[(colonIdx + 1)..].TrimStart();
        entries.Add(valuePart.Length == 0 ? keyWithColon.ToString() : $"{keyWithColon} {valuePart}");
    }

    private static int FindFlowEntrySeparatorIndex(ReadOnlySpan<char> entry)
    {
        if (entry[0] is '"' or '\'')
        {
            var closeIdx = entry[0] == '"'
                ? ScanDoubleQuotedLine(entry, 1)
                : ScanSingleQuotedLine(entry, 1);
            if (closeIdx <= 0)
            {
                return -1;
            }

            for (var i = closeIdx + 1; i < entry.Length; i++)
            {
                if (entry[i] == ':')
                {
                    return i;
                }

                if (!char.IsWhiteSpace(entry[i]))
                {
                    return -1;
                }
            }

            return -1;
        }

        for (var i = 0; i < entry.Length; i++)
        {
            if (entry[i] == ':' && (i + 1 == entry.Length || char.IsWhiteSpace(entry[i + 1])))
            {
                return i;
            }
        }

        return -1;
    }

    private static void AppendSequenceEntryLines(
        List<string> lines,
        string keyIndent,
        string childKey,
        IReadOnlyList<string> items,
        string trailingComment,
        int insertIndex)
    {
        if (items.Count == 0)
        {
            lines.Insert(insertIndex, $"{keyIndent}{childKey}: []{trailingComment}");
            return;
        }

        lines.Insert(insertIndex, $"{keyIndent}{childKey}:{trailingComment}");
        var itemIndent = $"{keyIndent}  ";
        for (var i = 0; i < items.Count; i++)
        {
            lines.Insert(insertIndex + 1 + i, $"{itemIndent}- \"{EscapeYamlDoubleQuoted(items[i])}\"");
        }
    }

    private static int FindListValueEndExclusive(
        List<string> lines,
        int keyLineIndex,
        int keyIndentCount,
        int sectionEndExclusive)
    {
        var keyLine = lines[keyLineIndex];
        var withoutComment = StripUnquotedInlineComment(keyLine, out _);
        var colonIdx = withoutComment.IndexOf(':');
        var rawScalarPart = colonIdx >= 0 ? withoutComment[(colonIdx + 1)..].Trim() : string.Empty;
        var continuationKind = GetScalarContinuationKind(rawScalarPart);

        var scanEnd = keyLineIndex + 1;
        var scanIdx = keyLineIndex + 1;
        bool? followingItemInRun = null;
        while (scanIdx < sectionEndExclusive)
        {
            var probe = scanIdx;
            while (probe < sectionEndExclusive && lines[probe].Trim().Length == 0)
            {
                probe++;
            }

            if (probe >= sectionEndExclusive)
            {
                break;
            }

            var candidate = lines[probe];
            var candidateTrimmed = candidate.TrimStart();
            var candidateIndent = candidate.Length - candidateTrimmed.Length;
            var isSequenceItem = candidateIndent >= keyIndentCount &&
                                 (candidateTrimmed.StartsWith("- ", StringComparison.Ordinal) ||
                                  candidateTrimmed.Equals("-", StringComparison.Ordinal));

            if (candidateTrimmed.StartsWith('#'))
            {
                followingItemInRun ??= HasFollowingSequenceItem(lines, probe + 1, keyIndentCount, sectionEndExclusive);
                if (followingItemInRun.Value ||
                    (candidateIndent > keyIndentCount && continuationKind == ScalarContinuationKind.Block))
                {
                    scanEnd = probe + 1;
                    scanIdx = probe + 1;
                    continue;
                }

                break;
            }

            if (isSequenceItem || candidateIndent > keyIndentCount)
            {
                followingItemInRun = null;
                scanEnd = probe + 1;
                scanIdx = probe + 1;
                continue;
            }

            break;
        }

        return scanEnd;
    }

    private static bool HasFollowingSequenceItem(
        List<string> lines,
        int startIndex,
        int keyIndentCount,
        int sectionEndExclusive)
    {
        for (var i = startIndex; i < sectionEndExclusive; i++)
        {
            var trimmed = lines[i].TrimStart();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                continue;
            }

            var indent = lines[i].Length - trimmed.Length;
            return indent >= keyIndentCount &&
                   (trimmed.StartsWith("- ", StringComparison.Ordinal) ||
                    trimmed.Equals("-", StringComparison.Ordinal));
        }

        return false;
    }

    private static string[] SplitListTokens(string? rawValue)
        => string.IsNullOrWhiteSpace(rawValue)
            ? []
            : rawValue.Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static void UpdateExistingProxySection(
        List<string> lines,
        int proxyHeaderIndex,
        string enableScalar,
        string quotedUrl,
        bool preserveExistingUrl)
    {
        NormalizeSectionHeaderToBlock(lines, proxyHeaderIndex, "proxy");
        var sectionEndExclusive = FindSectionEndIndex(lines, proxyHeaderIndex + 1);
        var indent = DetectChildIndent(lines, proxyHeaderIndex + 1, sectionEndExclusive);

        var enableIndex = -1;
        var urlIndex = -1;
        var lastChildLineIndex = proxyHeaderIndex;

        for (var i = proxyHeaderIndex + 1; i < sectionEndExclusive; i++)
        {
            var line = lines[i];
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                continue;
            }

            lastChildLineIndex = i;
            if (TryMatchChildKey(line, "enable"))
            {
                enableIndex = i;
                var removedCount = ReplaceScalarAndStripContinuations(lines, i, "enable", enableScalar, ref sectionEndExclusive);
                _ = removedCount;
            }
            else if (!preserveExistingUrl && TryMatchChildKey(line, "url"))
            {
                urlIndex = i;
                var removedCount = ReplaceScalarAndStripContinuations(lines, i, "url", quotedUrl, ref sectionEndExclusive);
                _ = removedCount;
            }
        }

        var insertCursor = lastChildLineIndex + 1;
        if (enableIndex < 0)
        {
            lines.Insert(insertCursor, $"{indent}enable: {enableScalar}");
            insertCursor++;
            lastChildLineIndex = insertCursor - 1;
        }
        else
        {
            insertCursor = Math.Max(insertCursor, enableIndex + 1);
        }

        if (!preserveExistingUrl && urlIndex < 0)
        {
            var urlInsertIndex = enableIndex >= 0 && lastChildLineIndex == enableIndex
                ? enableIndex + 1
                : insertCursor;
            lines.Insert(urlInsertIndex, $"{indent}url: {quotedUrl}");
        }
    }

    private enum ScalarContinuationKind
    {
        None = 0,
        Plain = 1,
        Block = 2,
        DoubleQuoted = 3,
        SingleQuoted = 4,
    }

    private static int ReplaceScalarAndStripContinuations(
        List<string> lines,
        int keyLineIndex,
        string keyName,
        string scalarValue,
        ref int sectionEndExclusive)
    {
        var originalLine = lines[keyLineIndex];
        var trimmedStart = originalLine.TrimStart();
        var keyIndentCount = originalLine.Length - trimmedStart.Length;
        var indent = originalLine[..keyIndentCount];
        var withoutComment = StripUnquotedInlineComment(originalLine, out var trailingComment);
        var colonIndex = withoutComment.IndexOf(':');
        var rawScalarPart = colonIndex >= 0 ? withoutComment[(colonIndex + 1)..].Trim() : string.Empty;

        var formatted = $"{indent}{keyName}: {scalarValue}";
        lines[keyLineIndex] = string.IsNullOrEmpty(trailingComment)
            ? formatted
            : $"{formatted}{trailingComment}";

        var continuationKind = GetScalarContinuationKind(rawScalarPart);
        if (continuationKind == ScalarContinuationKind.None)
        {
            return 0;
        }

        // Single linear pass over blank runs and scalar continuation lines without quadratic lookahead.
        var removeCount = 0;
        var scanIdx = keyLineIndex + 1;
        while (scanIdx < sectionEndExclusive)
        {
            var probe = scanIdx;
            while (probe < sectionEndExclusive && lines[probe].Trim().Length == 0)
            {
                probe++;
            }

            if (probe >= sectionEndExclusive)
            {
                break;
            }

            var candidate = lines[probe];
            var candidateTrimmed = candidate.TrimStart();
            var candidateIndent = candidate.Length - candidateTrimmed.Length;
            if (candidateIndent <= keyIndentCount)
            {
                break;
            }

            if (continuationKind == ScalarContinuationKind.Plain && candidateTrimmed.StartsWith('#'))
            {
                break;
            }

            var closingQuoteIndex = continuationKind switch
            {
                ScalarContinuationKind.DoubleQuoted => ScanDoubleQuotedLine(candidate, 0),
                ScalarContinuationKind.SingleQuoted => ScanSingleQuotedLine(candidate, 0),
                _ => -1,
            };

            if (closingQuoteIndex >= 0)
            {
                var afterClosingQuote = candidate.AsSpan(closingQuoteIndex + 1);
                if (afterClosingQuote.Length > 0 &&
                    char.IsWhiteSpace(afterClosingQuote[0]) &&
                    afterClosingQuote.TrimStart().StartsWith('#'))
                {
                    lines[probe] = string.Concat(candidate.AsSpan(0, candidateIndent), afterClosingQuote.TrimStart());
                    removeCount = probe - keyLineIndex - 1;
                }
                else
                {
                    removeCount = probe - keyLineIndex;
                }

                break;
            }

            removeCount = probe - keyLineIndex;
            scanIdx = probe + 1;
        }

        if (removeCount > 0)
        {
            lines.RemoveRange(keyLineIndex + 1, removeCount);
            sectionEndExclusive -= removeCount;
        }

        return removeCount;
    }

    private static ScalarContinuationKind GetScalarContinuationKind(string rawScalarPart)
    {
        if (rawScalarPart.StartsWith('>') || rawScalarPart.StartsWith('|'))
        {
            return ScalarContinuationKind.Block;
        }

        if (rawScalarPart.Length == 0)
        {
            return ScalarContinuationKind.Plain;
        }

        if (rawScalarPart.StartsWith('"'))
        {
            return ScanDoubleQuotedLine(rawScalarPart, 1) >= 0
                ? ScalarContinuationKind.None
                : ScalarContinuationKind.DoubleQuoted;
        }

        if (rawScalarPart.StartsWith('\''))
        {
            return ScanSingleQuotedLine(rawScalarPart, 1) >= 0
                ? ScalarContinuationKind.None
                : ScalarContinuationKind.SingleQuoted;
        }

        if (rawScalarPart.Equals("true", StringComparison.OrdinalIgnoreCase) ||
            rawScalarPart.Equals("false", StringComparison.OrdinalIgnoreCase))
        {
            return ScalarContinuationKind.None;
        }

        return ScalarContinuationKind.Plain;
    }

    private static int ScanDoubleQuotedLine(ReadOnlySpan<char> line, int startIndex)
    {
        var escaped = false;
        for (var i = startIndex; i < line.Length; i++)
        {
            if (escaped)
            {
                escaped = false;
                continue;
            }

            if (line[i] == '\\')
            {
                escaped = true;
                continue;
            }

            if (line[i] == '"')
            {
                return i;
            }
        }

        return -1;
    }

    private static int ScanSingleQuotedLine(ReadOnlySpan<char> line, int startIndex)
    {
        var i = startIndex;
        while (i < line.Length)
        {
            if (line[i] == '\'')
            {
                if (i + 1 < line.Length && line[i + 1] == '\'')
                {
                    i += 2;
                    continue;
                }

                return i;
            }

            i++;
        }

        return -1;
    }

    private static int FindTopLevelSectionHeaderIndex(List<string> lines, string sectionName)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.Length == 0 || char.IsWhiteSpace(line[0]) || line.TrimStart().StartsWith('#'))
            {
                continue;
            }

            if (TryMatchYamlKeyBeforeColon(line, sectionName))
            {
                return i;
            }
        }

        return -1;
    }

    private static int FindSectionEndIndex(List<string> lines, int startIndex)
    {
        for (var i = startIndex; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.Length > 0 && !char.IsWhiteSpace(line[0]) && !line.StartsWith('#'))
            {
                return i;
            }
        }

        return lines.Count;
    }

    private static string DetectChildIndent(List<string> lines, int startIndex, int endExclusive)
    {
        for (var i = startIndex; i < endExclusive; i++)
        {
            var line = lines[i];
            var trimmed = line.TrimStart();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                continue;
            }

            var leadingCount = line.Length - trimmed.Length;
            if (leadingCount > 0)
            {
                return line[..leadingCount];
            }
        }

        return "  ";
    }

    private static bool TryMatchChildKey(string line, string keyName)
        => TryMatchYamlKeyBeforeColon(line.TrimStart(), keyName);

    private static bool TryMatchYamlKeyBeforeColon(string trimmedStart, string expectedKey)
    {
        if (string.IsNullOrEmpty(trimmedStart) || trimmedStart.StartsWith('#'))
        {
            return false;
        }

        if (trimmedStart[0] is '"' or '\'')
        {
            var quote = trimmedStart[0];
            var closeIdx = trimmedStart.IndexOf(quote, 1);
            if (closeIdx <= 1)
            {
                return false;
            }

            var unquoted = trimmedStart[1..closeIdx];
            var afterQuote = trimmedStart[(closeIdx + 1)..].TrimStart();
            return afterQuote.StartsWith(':') &&
                   unquoted.Equals(expectedKey, StringComparison.OrdinalIgnoreCase);
        }

        if (!trimmedStart.StartsWith(expectedKey, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var rest = trimmedStart[expectedKey.Length..].TrimStart();
        return rest.StartsWith(':');
    }

    private static string StripUnquotedInlineComment(string line, out string trailingComment)
    {
        var inSingle = false;
        var inDouble = false;
        var doubleEscaped = false;
        var i = 0;

        while (i < line.Length)
        {
            var ch = line[i];
            if (inDouble)
            {
                if (doubleEscaped)
                {
                    doubleEscaped = false;
                }
                else if (ch == '\\')
                {
                    doubleEscaped = true;
                }
                else if (ch == '"')
                {
                    inDouble = false;
                }

                i++;
                continue;
            }

            if (inSingle)
            {
                if (ch == '\'')
                {
                    if (i + 1 < line.Length && line[i + 1] == '\'')
                    {
                        i += 2;
                        continue;
                    }

                    inSingle = false;
                }

                i++;
                continue;
            }

            if (ch == '"')
            {
                inDouble = true;
            }
            else if (ch == '\'')
            {
                inSingle = true;
            }
            else if (ch == '#' && (i == 0 || char.IsWhiteSpace(line[i - 1])))
            {
                var contentPart = line[..i].TrimEnd();
                trailingComment = line[contentPart.Length..];
                return contentPart;
            }

            i++;
        }

        trailingComment = string.Empty;
        return line;
    }

    private static string EscapeYamlDoubleQuoted(string value)
        => value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);

    private static WinRackResult<string> ValidateAndNormalizeConfigValue(string canonicalKey, string? value)
    {
        if (canonicalKey.Equals("storage.sdkPath", StringComparison.Ordinal))
        {
            if (!LocalPathGuard.TryNormalizeLocalPath(value, out var normalizedSdkPath))
            {
                return WinRackResult.Fail<string>(
                    WinRackErrorCode.ValidationFailed,
                    "vfox storage.sdkPath must be a local drive-rooted directory path.");
            }

            return WinRackResult.Ok(normalizedSdkPath);
        }

        if (!VfoxCommandRunner.TryValidateToken(value, out var token))
        {
            return WinRackResult.Fail<string>(
                WinRackErrorCode.ValidationFailed,
                $"Configuration value for '{canonicalKey}' must be a valid non-empty token.");
        }

        if (canonicalKey.Equals("proxy.enable", StringComparison.Ordinal) ||
            canonicalKey.Equals("legacyVersionFile.enable", StringComparison.Ordinal) ||
            canonicalKey.Equals("gitignore.enable", StringComparison.Ordinal) ||
            canonicalKey.Equals("diagnostics.onUse", StringComparison.Ordinal))
        {
            if (token.Equals("true", StringComparison.OrdinalIgnoreCase))
            {
                return WinRackResult.Ok("true");
            }

            if (token.Equals("false", StringComparison.OrdinalIgnoreCase))
            {
                return WinRackResult.Ok("false");
            }

            return WinRackResult.Fail<string>(
                WinRackErrorCode.ValidationFailed,
                $"Configuration key '{canonicalKey}' requires 'true' or 'false'.");
        }

        if (canonicalKey.Equals("cache.availableHookDuration", StringComparison.Ordinal))
        {
            if (!DurationTokenRegex().IsMatch(token))
            {
                return WinRackResult.Fail<string>(
                    WinRackErrorCode.ValidationFailed,
                    "vfox cache.availableHookDuration must be '-1', '0', or a positive Go duration such as '24h' or '30m'.");
            }

            return WinRackResult.Ok(token);
        }

        if (canonicalKey.Equals("plugin.http.timeout", StringComparison.Ordinal) ||
            canonicalKey.Equals("plugin.http.downloadTimeout", StringComparison.Ordinal))
        {
            if (!HttpTimeoutDurationRegex().IsMatch(token))
            {
                return WinRackResult.Fail<string>(
                    WinRackErrorCode.ValidationFailed,
                    $"vfox {canonicalKey} must be '0', '0s', or a non-negative Go duration such as '30s' or '5m'.");
            }

            return WinRackResult.Ok(token);
        }

        if (canonicalKey.Equals("registry.address", StringComparison.Ordinal))
        {
            if (!TryValidateRegistryAddress(token))
            {
                return WinRackResult.Fail<string>(
                    WinRackErrorCode.ValidationFailed,
                    "vfox registry.address must be a valid HTTP or HTTPS URL.");
            }

            return WinRackResult.Ok(token);
        }

        if (canonicalKey.Equals("github.baseUrl", StringComparison.Ordinal))
        {
            if (!TryValidateHttpsBaseUrl(token, out var normalizedHttpsUrl))
            {
                return WinRackResult.Fail<string>(
                    WinRackErrorCode.ValidationFailed,
                    "vfox github.baseUrl must be a credential-free HTTPS URL without query parameters or fragments.");
            }

            return WinRackResult.Ok(normalizedHttpsUrl);
        }

        if (canonicalKey.Equals("path.mode", StringComparison.Ordinal))
        {
            return token.ToLowerInvariant() switch
            {
                "baseline" => WinRackResult.Ok("baseline"),
                "legacy" => WinRackResult.Ok("legacy"),
                "aggressive" => WinRackResult.Ok("aggressive"),
                _ => WinRackResult.Fail<string>(
                    WinRackErrorCode.ValidationFailed,
                    "vfox path.mode must be one of: baseline, legacy, aggressive."),
            };
        }

        if (canonicalKey.Equals("legacyVersionFile.strategy", StringComparison.Ordinal))
        {
            return token.ToLowerInvariant() switch
            {
                "latest_installed" => WinRackResult.Ok("latest_installed"),
                "latest_available" => WinRackResult.Ok("latest_available"),
                "specified" => WinRackResult.Ok("specified"),
                _ => WinRackResult.Fail<string>(
                    WinRackErrorCode.ValidationFailed,
                    "vfox legacyVersionFile.strategy must be one of: latest_installed, latest_available, specified."),
            };
        }

        if (canonicalKey.Equals("proxy.url", StringComparison.Ordinal) && !TryValidateProxyUrl(token))
        {
            return WinRackResult.Fail<string>(
                WinRackErrorCode.ValidationFailed,
                "vfox proxy.url must be a valid HTTP, HTTPS, or SOCKS URI.");
        }

        return WinRackResult.Ok(token);
    }

    private static bool IsScoopProxySentinel(string? value)
        => !string.IsNullOrWhiteSpace(value) && ScoopProxySentinels.Contains(value.Trim());

    private static bool ContainsProxyCredentials(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.UserInfo))
        {
            return true;
        }

        return trimmed.Contains('@', StringComparison.Ordinal);
    }

    private static bool TryValidateProxyUrl(string candidate)
    {
        if (candidate.Any(static ch => char.IsControl(ch)) || candidate.IndexOfAny(['"', '\'', ' ']) >= 0)
        {
            return false;
        }

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
        {
            return false;
        }

        var scheme = uri.Scheme.ToLowerInvariant();
        return (scheme is "http" or "https" or "socks5" or "socks5h" or "socks4" or "socks4a") &&
               !string.IsNullOrWhiteSpace(uri.Host);
    }

    private static bool TryValidateRegistryAddress(string candidate)
    {
        if (candidate.StartsWith('-') ||
            candidate.Any(static ch => char.IsWhiteSpace(ch) || char.IsControl(ch)) ||
            candidate.IndexOfAny(['"', '\'']) >= 0 ||
            !Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
        {
            return false;
        }

        return (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) &&
               !string.IsNullOrWhiteSpace(uri.Host);
    }

    private static bool TryValidateHttpsBaseUrl(string candidate, out string normalizedUrl)
    {
        normalizedUrl = string.Empty;
        if (candidate.StartsWith('-') ||
            candidate.Any(static ch => char.IsWhiteSpace(ch) || char.IsControl(ch)) ||
            !Uri.TryCreate(candidate, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(uri.Host) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment))
        {
            return false;
        }

        normalizedUrl = uri.AbsoluteUri.TrimEnd('/');
        return true;
    }

    [GeneratedRegex(@"^(?:-1|0|(?:[1-9]\d*[hms])+)$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 500)]
    private static partial Regex DurationTokenRegex();

    [GeneratedRegex(@"^(?:0|(?:(?:0|[1-9]\d*)(?:ms|[hms]))+)$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 500)]
    private static partial Regex HttpTimeoutDurationRegex();

    private static async ValueTask<WinRackResult<VfoxConfigDocument>> LoadFromEnvironmentAsync(
        VfoxEnvironmentInfo env,
        CancellationToken cancellationToken)
    {
        var sharedExists = !string.IsNullOrWhiteSpace(env.SharedConfigFilePath) && File.Exists(env.SharedConfigFilePath);
        var userExists = !string.IsNullOrWhiteSpace(env.ConfigFilePath) && File.Exists(env.ConfigFilePath);

        if (!sharedExists && !userExists)
        {
            return WinRackResult.Ok(VfoxConfigDocument.CreateDefault(env.ConfigFilePath, configFileExists: false));
        }

        VfoxYamlRoot? sharedRoot = null;
        if (sharedExists)
        {
            var sharedRead = await ReadYamlRootAsync(env.SharedConfigFilePath!, cancellationToken).ConfigureAwait(false);
            if (!sharedRead.TryGetSuccess(out sharedRoot))
            {
                sharedRead.TryGetFailure(out var sharedFailure);
                return WinRackResult.Fail<VfoxConfigDocument>(sharedFailure.Code, sharedFailure.Detail, sharedFailure.Parameters);
            }
        }

        VfoxYamlRoot? userRoot = null;
        if (userExists)
        {
            var userRead = await ReadYamlRootAsync(env.ConfigFilePath!, cancellationToken).ConfigureAwait(false);
            if (!userRead.TryGetSuccess(out userRoot))
            {
                userRead.TryGetFailure(out var userFailure);
                return WinRackResult.Fail<VfoxConfigDocument>(userFailure.Code, userFailure.Detail, userFailure.Parameters);
            }
        }

        var merged = MergeYamlRoots(sharedRoot, userRoot);
        if (merged is null)
        {
            return WinRackResult.Ok(VfoxConfigDocument.CreateDefault(env.ConfigFilePath, configFileExists: true));
        }

        return WinRackResult.Ok(MapToDocument(env.ConfigFilePath, merged));
    }

    private static async ValueTask<WinRackResult<VfoxYamlRoot?>> ReadYamlRootAsync(
        string configFilePath,
        CancellationToken cancellationToken)
    {
        try
        {
            var (readOk, rawBytes) = await AtomicFileWriter.TryReadBoundedBytesSharedAsync(
                configFilePath,
                MaxConfigBytes,
                cancellationToken).ConfigureAwait(false);
            if (!readOk)
            {
                return WinRackResult.Fail<VfoxYamlRoot?>(
                    WinRackErrorCode.ValidationFailed,
                    $"vfox config.yaml exceeds the {MaxConfigBytes} byte safety limit.");
            }

            var stripped = AtomicFileWriter.StripUtf8Bom(rawBytes);
            if (stripped.Length == 0)
            {
                return WinRackResult.Ok<VfoxYamlRoot?>(null);
            }

            var text = Utf8NoBom.GetString(stripped.Span);
            if (IsWhitespaceOrCommentsOnly(text))
            {
                return WinRackResult.Ok<VfoxYamlRoot?>(null);
            }

            return WinRackResult.Ok(VfoxYamlContext.Deserialize(stripped));
        }
        catch (Exception ex) when (
            ex is YamlException or YamlSerializerException or YamlParserException or YamlTokenizerException or DecoderFallbackException)
        {
            return WinRackResult.Fail<VfoxYamlRoot?>(
                WinRackErrorCode.ConfigCorrupted,
                $"Malformed vfox config.yaml: {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return WinRackResult.Fail<VfoxYamlRoot?>(WinRackErrorCode.GeneralError, ex.Message);
        }
    }

    private static VfoxYamlRoot? MergeYamlRoots(VfoxYamlRoot? shared, VfoxYamlRoot? user)
    {
        if (shared is null)
        {
            return user;
        }

        if (user is null)
        {
            return shared;
        }

        return new VfoxYamlRoot
        {
            Storage = new VfoxYamlStorage
            {
                SdkPath = NullIfWhiteSpace(user.Storage?.SdkPath) ?? NullIfWhiteSpace(shared.Storage?.SdkPath),
            },
            Proxy = new VfoxYamlProxy
            {
                Enable = user.Proxy?.Enable ?? shared.Proxy?.Enable,
                Url = NullIfWhiteSpace(user.Proxy?.Url) ?? NullIfWhiteSpace(shared.Proxy?.Url),
            },
            Path = new VfoxYamlPath
            {
                Mode = NullIfWhiteSpace(user.Path?.Mode) ?? NullIfWhiteSpace(shared.Path?.Mode),
                Preserve = user.Path?.Preserve ?? shared.Path?.Preserve,
            },
            LegacyVersionFile = new VfoxYamlLegacyVersionFile
            {
                Enable = user.LegacyVersionFile?.Enable ?? shared.LegacyVersionFile?.Enable,
                Strategy = NullIfWhiteSpace(user.LegacyVersionFile?.Strategy) ?? NullIfWhiteSpace(shared.LegacyVersionFile?.Strategy),
            },
            Registry = new VfoxYamlRegistry
            {
                Address = NullIfWhiteSpace(user.Registry?.Address) ?? NullIfWhiteSpace(shared.Registry?.Address),
            },
            Diagnostics = new VfoxYamlDiagnostics
            {
                Ignore = user.Diagnostics?.Ignore ?? shared.Diagnostics?.Ignore,
                OnUse = user.Diagnostics?.OnUse ?? shared.Diagnostics?.OnUse,
            },
            Cache = new VfoxYamlCache
            {
                AvailableHookDuration = NullIfWhiteSpace(user.Cache?.AvailableHookDuration) ?? NullIfWhiteSpace(shared.Cache?.AvailableHookDuration),
            },
            GitIgnore = new VfoxYamlGitIgnore
            {
                Enable = user.GitIgnore?.Enable ?? shared.GitIgnore?.Enable,
            },
            Github = new VfoxYamlGithub
            {
                BaseUrl = NullIfWhiteSpace(user.Github?.BaseUrl) ?? NullIfWhiteSpace(shared.Github?.BaseUrl),
            },
            Plugin = new VfoxYamlPlugin
            {
                Http = new VfoxYamlPluginHttp
                {
                    Timeout = NullIfWhiteSpace(user.Plugin?.Http?.Timeout) ?? NullIfWhiteSpace(shared.Plugin?.Http?.Timeout),
                    DownloadTimeout = NullIfWhiteSpace(user.Plugin?.Http?.DownloadTimeout) ?? NullIfWhiteSpace(shared.Plugin?.Http?.DownloadTimeout),
                },
            },
        };
    }

    private static async ValueTask<bool> ResolveExistingProxyEnableUnderLockAsync(
        VfoxEnvironmentInfo env,
        string userYamlText,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(userYamlText) && !IsWhitespaceOrCommentsOnly(userYamlText))
        {
            try
            {
                var userRoot = VfoxYamlContext.Deserialize(Utf8NoBom.GetBytes(userYamlText));
                if (userRoot?.Proxy?.Enable is { } explicitEnable)
                {
                    return explicitEnable;
                }
            }
            catch (Exception ex) when (
                ex is YamlException or YamlSerializerException or YamlParserException or YamlTokenizerException)
            {
                // Ignore malformed pre-existing YAML here; default safely below.
            }
        }

        if (!string.IsNullOrWhiteSpace(env.SharedConfigFilePath) && File.Exists(env.SharedConfigFilePath))
        {
            var sharedRead = await ReadYamlRootAsync(env.SharedConfigFilePath, cancellationToken).ConfigureAwait(false);
            if (sharedRead.TryGetSuccess(out var sharedRoot) && sharedRoot?.Proxy?.Enable is { } sharedEnable)
            {
                return sharedEnable;
            }
        }

        return false;
    }

    private static VfoxConfigDocument MapToDocument(string? configPath, VfoxYamlRoot root)
    {
        var pathMode = ParsePathMode(root.Path?.Mode);
        var strategy = ParseLegacyStrategy(root.LegacyVersionFile?.Strategy);
        var preserve = NormalizeList(root.Path?.Preserve);
        var ignore = NormalizeList(root.Diagnostics?.Ignore);

        return new VfoxConfigDocument(
            ConfigFilePath: configPath,
            ConfigFileExists: true,
            StorageSdkPath: NullIfWhiteSpace(root.Storage?.SdkPath),
            ProxyEnable: root.Proxy?.Enable ?? false,
            ProxyUrl: NullIfWhiteSpace(root.Proxy?.Url),
            PathMode: pathMode,
            PathPreserve: preserve,
            LegacyVersionFileEnable: root.LegacyVersionFile?.Enable ?? true,
            LegacyVersionFileStrategy: strategy,
            RegistryAddress: NullIfWhiteSpace(root.Registry?.Address),
            DiagnosticsIgnore: ignore,
            CacheAvailableHookDuration: NullIfWhiteSpace(root.Cache?.AvailableHookDuration),
            GitignoreEnable: root.GitIgnore?.Enable ?? false,
            DiagnosticsOnUse: root.Diagnostics?.OnUse ?? false,
            GithubBaseUrl: NullIfWhiteSpace(root.Github?.BaseUrl),
            PluginHttpTimeout: NullIfWhiteSpace(root.Plugin?.Http?.Timeout),
            PluginHttpDownloadTimeout: NullIfWhiteSpace(root.Plugin?.Http?.DownloadTimeout));
    }

    private static VfoxPathMode ParsePathMode(string? raw)
        => raw?.Trim().ToLowerInvariant() switch
        {
            "legacy" => VfoxPathMode.Legacy,
            "aggressive" => VfoxPathMode.Aggressive,
            _ => VfoxPathMode.Baseline,
        };

    private static VfoxLegacyVersionStrategy ParseLegacyStrategy(string? raw)
        => raw?.Trim().ToLowerInvariant() switch
        {
            "latest_available" => VfoxLegacyVersionStrategy.LatestAvailable,
            "specified" => VfoxLegacyVersionStrategy.Specified,
            _ => VfoxLegacyVersionStrategy.LatestInstalled,
        };

    private static string[] NormalizeList(List<string>? raw)
        => raw is null or { Count: 0 }
            ? []
            : raw.Where(static s => !string.IsNullOrWhiteSpace(s))
                .Select(static s => s.Trim())
                .ToArray();

    private static string? NullIfWhiteSpace(string? raw)
        => string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();

    private static bool IsWhitespaceOrCommentsOnly(string text)
    {
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            var trimmed = line.TrimStart();
            if (trimmed.Length > 0 && !trimmed.StartsWith('#'))
            {
                return false;
            }
        }

        return true;
    }

    private async ValueTask<WinRackResult<VfoxEnvironmentInfo>> ResolveEnvironmentPathsAsync(CancellationToken cancellationToken)
    {
        WinRackSettings? settings = null;
        if (_settingsStore is not null)
        {
            var settingsResult = await _settingsStore.LoadAsync(cancellationToken).ConfigureAwait(false);
            if (!settingsResult.TryGetSuccess(out var loaded))
            {
                settingsResult.TryGetFailure(out var failure);
                return WinRackResult.Fail<VfoxEnvironmentInfo>(failure.Code, failure.Detail, failure.Parameters);
            }

            settings = loaded.Settings;
        }

        return _pathResolver.ResolvePaths(settings);
    }

    private async ValueTask<WinRackResult<string>> TryRecordPreChangeSnapshotAsync(
        string configPath,
        string sourceSummary,
        CancellationToken cancellationToken)
    {
        byte[]? existingBytes = null;
        if (File.Exists(configPath))
        {
            var (readOk, bytes) = await AtomicFileWriter.TryReadBoundedBytesSharedAsync(
                configPath,
                MaxConfigBytes,
                cancellationToken).ConfigureAwait(false);
            if (!readOk)
            {
                return WinRackResult.Fail<string>(
                    WinRackErrorCode.ValidationFailed,
                    $"vfox config.yaml exceeds the {MaxConfigBytes} byte safety limit.");
            }

            existingBytes = bytes;
        }

        return await RecordPreChangeSnapshotFromBytesAsync(
            configPath,
            existingBytes,
            sourceSummary,
            postChangeHash: null,
            cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<WinRackResult<string>> RecordPreChangeSnapshotFromBytesAsync(
        string configPath,
        byte[]? existingBytes,
        string sourceSummary,
        string? postChangeHash,
        CancellationToken cancellationToken,
        ChangeTrigger trigger = ChangeTrigger.VfoxConfig)
    {
        var existedBefore = existingBytes is not null;
        var entry = new ChangeSnapshotEntry(
            SnapshotTargetKind.YamlFile,
            Path.GetFullPath(configPath),
            RegistryKey: null,
            ValueName: null,
            ValueKind: null,
            ExistedBefore: existedBefore,
            PreviousContent: existedBefore ? Encoding.UTF8.GetString(existingBytes!) : null,
            PreviousHash: existedBefore ? FileChangeJournal.ComputeSha256Hex(existingBytes!) : null,
            PostChangeHash: postChangeHash);

        var result = await _changeJournal!.RecordSnapshotAsync(
            trigger,
            sourceSummary,
            [entry],
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (!result.TryGetSuccess(out var snapshot))
        {
            result.TryGetFailure(out var failure);
            return WinRackResult.Fail<string>(failure.Code, failure.Detail, failure.Parameters);
        }

        return WinRackResult.Ok(snapshot.SnapshotId);
    }

    private async ValueTask<WinRackResult<VfoxConfigDocument>> ReloadCommittedConfigBestEffortAsync(
        VfoxEnvironmentInfo? resolvedEnv,
        CancellationToken cancellationToken)
    {
        try
        {
            return resolvedEnv is not null
                ? await LoadFromEnvironmentAsync(resolvedEnv, cancellationToken).ConfigureAwait(false)
                : await LoadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            return WinRackResult.Fail<VfoxConfigDocument>(WinRackErrorCode.Cancelled, ex.Message);
        }
    }

    private static WinRackResult<VfoxConfigMutationResult> BuildCommittedMutationResult(
        WinRackResult<VfoxConfigDocument> loadResult,
        bool snapshotFinalized,
        string? pendingSnapshotId)
    {
        if (loadResult.TryGetSuccess(out var doc))
        {
            return WinRackResult.Ok(new VfoxConfigMutationResult(
                Document: doc,
                SnapshotFinalized: snapshotFinalized,
                PendingSnapshotId: pendingSnapshotId,
                ReloadFailure: null));
        }

        loadResult.TryGetFailure(out var reloadFailure);
        return WinRackResult.Ok(new VfoxConfigMutationResult(
            Document: null,
            SnapshotFinalized: snapshotFinalized,
            PendingSnapshotId: pendingSnapshotId,
            ReloadFailure: reloadFailure));
    }

    private async ValueTask WriteAuditBestEffortAsync(
        string operation,
        string redactedTarget,
        AuditOutcome outcome,
        WinRackErrorCode errorCode)
    {
        if (_auditLogWriter is null)
        {
            return;
        }

        try
        {
            await _auditLogWriter.WriteAsync(
                new AuditLogEntry(
                    _timeProvider.GetUtcNow().ToUniversalTime(),
                    _lockManager.ProcessRole,
                    operation,
                    SensitiveDataRedactor.Redact(redactedTarget),
                    outcome,
                    errorCode,
                    Detail: null),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Audit log failures must not abort completed vfox configuration mutations.
        }
    }
}
