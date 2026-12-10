using System.Collections.Frozen;
using System.ComponentModel;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Interop;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Scoop.Config;
using ChonkyBird.WinRack.Core.Scoop.Paths;
using ChonkyBird.WinRack.Core.Vfox.Config;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Core.Vfox.Paths;

namespace ChonkyBird.WinRack.Core.Orchestration.Proxy;

/// <summary>
/// Cross-domain orchestrator that manages WinRack's unified network proxy preference (<c>settings.json</c> with
/// DPAPI-protected credentials) and synchronizes Scoop (<c>config.json</c>) and <c>vfox</c> (<c>config.yaml</c>)
/// in strict lock order (<c>Settings → Scoop → Vfox</c>) with comment/key preservation, rollback snapshots,
/// operational audit logging, and secret redaction.
/// </summary>
public sealed class UnifiedProxyService : IUnifiedProxyService
{
    private static readonly FrozenSet<string> ScoopSystemSentinels =
        FrozenSet.ToFrozenSet(["default", "currentuser"], StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> AllowedSchemes =
        FrozenSet.ToFrozenSet(["http", "https", "socks5", "socks5h", "socks4", "socks4a"], StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> SocksSchemes =
        FrozenSet.ToFrozenSet(["socks5", "socks5h", "socks4", "socks4a"], StringComparer.OrdinalIgnoreCase);

    private readonly IScoopPathResolver _scoopPathResolver;
    private readonly ScoopConfigStore _scoopConfigStore;
    private readonly IVfoxPathResolver _vfoxPathResolver;
    private readonly VfoxConfigStore _vfoxConfigStore;
    private readonly WinRackSettingsStore? _settingsStore;
    private readonly IAuditLogWriter? _auditLogWriter;
    private readonly TimeProvider _timeProvider;
    private readonly ProcessRole _processRole;

    /// <summary>
    /// Initializes a new <see cref="UnifiedProxyService"/>.
    /// </summary>
    /// <param name="scoopPathResolver">Scoop installation path resolver.</param>
    /// <param name="scoopConfigStore">Scoop <c>config.json</c> store.</param>
    /// <param name="vfoxPathResolver"><c>vfox</c> installation path resolver.</param>
    /// <param name="vfoxConfigStore"><c>vfox</c> <c>config.yaml</c> store.</param>
    /// <param name="settingsStore">Optional WinRack settings store for unified proxy persistence and custom root overrides.</param>
    /// <param name="auditLogWriter">Optional operational audit log writer.</param>
    /// <param name="timeProvider">Optional injectable time provider.</param>
    /// <param name="processRole">Current host process role for audit log entries.</param>
    public UnifiedProxyService(
        IScoopPathResolver scoopPathResolver,
        ScoopConfigStore scoopConfigStore,
        IVfoxPathResolver vfoxPathResolver,
        VfoxConfigStore vfoxConfigStore,
        WinRackSettingsStore? settingsStore = null,
        IAuditLogWriter? auditLogWriter = null,
        TimeProvider? timeProvider = null,
        ProcessRole processRole = ProcessRole.Gui)
    {
        ArgumentNullException.ThrowIfNull(scoopPathResolver);
        ArgumentNullException.ThrowIfNull(scoopConfigStore);
        ArgumentNullException.ThrowIfNull(vfoxPathResolver);
        ArgumentNullException.ThrowIfNull(vfoxConfigStore);

        _scoopPathResolver = scoopPathResolver;
        _scoopConfigStore = scoopConfigStore;
        _vfoxPathResolver = vfoxPathResolver;
        _vfoxConfigStore = vfoxConfigStore;
        _settingsStore = settingsStore;
        _auditLogWriter = auditLogWriter;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _processRole = processRole;
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<UnifiedProxySnapshot>> ReadStateAsync(
        CancellationToken cancellationToken = default)
    {
        var rawStateResult = await ReadRawStateAsync(cancellationToken).ConfigureAwait(false);
        if (!rawStateResult.TryGetSuccess(out var rawState))
        {
            rawStateResult.TryGetFailure(out var failure);
            return WinRackResult.Fail<UnifiedProxySnapshot>(failure.Code, failure.Detail, failure.Parameters);
        }

        return WinRackResult.Ok(BuildSnapshot(rawState));
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<UnifiedProxyApplyResult>> ApplyAsync(
        UnifiedProxyApplyRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        if (!request.ApplyToScoop && !request.ApplyToVfox)
        {
            return WinRackResult.Fail<UnifiedProxyApplyResult>(
                WinRackErrorCode.ValidationFailed,
                "Select at least one target engine (Scoop or vfox) to apply proxy settings.");
        }

        var planResult = await BuildApplyPlanAsync(request, cancellationToken).ConfigureAwait(false);
        if (!planResult.TryGetSuccess(out var plan))
        {
            planResult.TryGetFailure(out var planFailure);
            return WinRackResult.Fail<UnifiedProxyApplyResult>(
                planFailure.Code,
                planFailure.Detail,
                planFailure.Parameters);
        }

        return await ExecuteEnginePlanAsync(
            plan,
            settingsUpdated: false,
            settingsFailure: null,
            auditOperation: "proxy.apply",
            auditTarget: BuildApplyAuditTarget(request, plan),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<WinRackResult<UnifiedProxyApplyResult>> SaveAndSyncAsync(
        UnifiedProxySaveRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        if (!Enum.IsDefined(request.Mode))
        {
            return WinRackResult.Fail<UnifiedProxyApplyResult>(
                WinRackErrorCode.ValidationFailed,
                $"Unsupported WinRack unified proxy mode '{request.Mode}'.");
        }

        if (_settingsStore is null)
        {
            return WinRackResult.Fail<UnifiedProxyApplyResult>(
                WinRackErrorCode.GeneralError,
                "WinRackSettingsStore is required to persist unified proxy preferences.");
        }

        var settingsLoadResult = await _settingsStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (!settingsLoadResult.TryGetSuccess(out var loadedSettings))
        {
            settingsLoadResult.TryGetFailure(out var loadFailure);
            return WinRackResult.Fail<UnifiedProxyApplyResult>(
                loadFailure.Code,
                loadFailure.Detail,
                loadFailure.Parameters);
        }

        var existingRecord = loadedSettings.Settings.UnifiedProxy;
        var preparedResult = PrepareUnifiedSavePlan(request, existingRecord);
        if (!preparedResult.TryGetSuccess(out var prepared))
        {
            preparedResult.TryGetFailure(out var prepFailure);
            return WinRackResult.Fail<UnifiedProxyApplyResult>(
                prepFailure.Code,
                prepFailure.Detail,
                prepFailure.Parameters);
        }

        // Strict cross-process lock order: Settings -> Scoop -> Vfox (never nested).
        var settingsUpdateSummary = $"Save WinRack unified proxy mode '{request.Mode.ToString().ToLowerInvariant()}'";
        var settingsSaveResult = await _settingsStore.UpdateUnifiedProxyAsync(
            prepared.Record,
            settingsUpdateSummary,
            ChangeTrigger.UnifiedProxySync,
            cancellationToken).ConfigureAwait(false);

        if (settingsSaveResult.TryGetFailure(out var settingsFailure))
        {
            var snapshotAfterSettingsFail = await ReadRefreshedSnapshotOrFallbackAsync(null, cancellationToken)
                .ConfigureAwait(false);
            await WriteAuditBestEffortAsync(
                "proxy.save-and-sync",
                $"mode={request.Mode}",
                AuditOutcome.Failed,
                settingsFailure.Code,
                settingsFailure.Detail).ConfigureAwait(false);

            return WinRackResult.Ok(new UnifiedProxyApplyResult(
                snapshotAfterSettingsFail,
                ScoopUpdated: false,
                VfoxUpdated: false,
                ScoopFailure: null,
                VfoxFailure: null,
                SettingsUpdated: false,
                SettingsFailure: settingsFailure,
                HasScoopSocksCompatibilityWarning: prepared.Plan.HasSocksCompatibilityWarning));
        }

        return await ExecuteEnginePlanAsync(
            prepared.Plan,
            settingsUpdated: true,
            settingsFailure: null,
            auditOperation: "proxy.save-and-sync",
            auditTarget: $"mode={request.Mode};scoop={request.SyncToScoop};vfox={request.SyncToVfox}",
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask<WinRackResult<UnifiedProxyApplyResult>> SyncAllFromWinRackAsync(
        CancellationToken cancellationToken = default)
        => SyncFromWinRackAsync(syncScoop: true, syncVfox: true, "proxy.sync-all", cancellationToken);

    /// <inheritdoc />
    public ValueTask<WinRackResult<UnifiedProxyApplyResult>> SyncScoopFromWinRackAsync(
        CancellationToken cancellationToken = default)
        => SyncFromWinRackAsync(syncScoop: true, syncVfox: false, "proxy.sync-scoop", cancellationToken);

    /// <inheritdoc />
    public ValueTask<WinRackResult<UnifiedProxyApplyResult>> SyncVfoxFromWinRackAsync(
        CancellationToken cancellationToken = default)
        => SyncFromWinRackAsync(syncScoop: false, syncVfox: true, "proxy.sync-vfox", cancellationToken);

    private async ValueTask<WinRackResult<UnifiedProxyApplyResult>> SyncFromWinRackAsync(
        bool syncScoop,
        bool syncVfox,
        string auditOperation,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        UnifiedProxySettingsRecord? savedRecord = null;
        if (_settingsStore is not null)
        {
            var settingsResult = await _settingsStore.LoadAsync(cancellationToken).ConfigureAwait(false);
            if (!settingsResult.TryGetSuccess(out var loaded))
            {
                settingsResult.TryGetFailure(out var loadFailure);
                return WinRackResult.Fail<UnifiedProxyApplyResult>(
                    loadFailure.Code,
                    loadFailure.Detail,
                    loadFailure.Parameters);
            }

            savedRecord = loaded.Settings.UnifiedProxy;
        }

        var mode = savedRecord?.Mode ?? WinRackProxyMode.System;
        var planResult = BuildPlanFromSavedRecord(mode, savedRecord, syncScoop, syncVfox);
        if (!planResult.TryGetSuccess(out var plan))
        {
            planResult.TryGetFailure(out var planFailure);
            return WinRackResult.Fail<UnifiedProxyApplyResult>(
                planFailure.Code,
                planFailure.Detail,
                planFailure.Parameters);
        }

        return await ExecuteEnginePlanAsync(
            plan,
            settingsUpdated: false,
            settingsFailure: null,
            auditOperation,
            $"mode={mode};scoop={syncScoop};vfox={syncVfox}",
            cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<WinRackResult<UnifiedProxyApplyResult>> ExecuteEnginePlanAsync(
        ApplyPlan plan,
        bool settingsUpdated,
        WinRackFailure? settingsFailure,
        string auditOperation,
        string auditTarget,
        CancellationToken cancellationToken)
    {
        var scoopUpdated = false;
        WinRackFailure? scoopFailure = null;
        var vfoxUpdated = false;
        WinRackFailure? vfoxFailure = null;

        // Strictly acquire Scoop lock before Vfox lock (never nested).
        if (plan.ScoopAction != ScoopApplyKind.None)
        {
            var scoopResult = await ApplyScoopAsync(plan, cancellationToken).ConfigureAwait(false);
            if (scoopResult.IsSuccess)
            {
                scoopUpdated = true;
            }
            else
            {
                scoopResult.TryGetFailure(out var sf);
                scoopFailure = sf;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (plan.VfoxAction != VfoxApplyKind.None)
        {
            var vfoxResult = await ApplyVfoxAsync(plan, cancellationToken).ConfigureAwait(false);
            if (vfoxResult.IsSuccess)
            {
                vfoxUpdated = true;
            }
            else
            {
                vfoxResult.TryGetFailure(out var vf);
                vfoxFailure = vf;
            }
        }

        var finalSnapshot = await ReadRefreshedSnapshotOrFallbackAsync(plan.FallbackSnapshot, cancellationToken)
            .ConfigureAwait(false);

        var result = new UnifiedProxyApplyResult(
            finalSnapshot,
            scoopUpdated,
            vfoxUpdated,
            scoopFailure,
            vfoxFailure,
            settingsUpdated,
            settingsFailure,
            plan.HasSocksCompatibilityWarning);

        var firstError = settingsFailure ?? scoopFailure ?? vfoxFailure;
        var outcome = firstError is null ? AuditOutcome.Success : AuditOutcome.Failed;
        await WriteAuditBestEffortAsync(
            auditOperation,
            auditTarget,
            outcome,
            firstError?.Code ?? WinRackErrorCode.None,
            firstError?.Detail).ConfigureAwait(false);

        return WinRackResult.Ok(result);
    }

    private static WinRackResult<PreparedUnifiedSave> PrepareUnifiedSavePlan(
        UnifiedProxySaveRequest request,
        UnifiedProxySettingsRecord? existingRecord)
    {
        if (request.Mode == WinRackProxyMode.System)
        {
            var preservedProtected = request.ClearSavedUrlWhenDisabled ? null : existingRecord?.ProtectedUrlBase64;
            var preservedDisplay = request.ClearSavedUrlWhenDisabled ? null : existingRecord?.RedactedDisplayUrl;
            var record = new UnifiedProxySettingsRecord(WinRackProxyMode.System, preservedProtected, preservedDisplay);
            var vfoxAction = ResolveDisabledVfoxAction(request.SyncToVfox, request.ClearSavedUrlWhenDisabled);
            var plan = new ApplyPlan(
                request.SyncToScoop ? ScoopApplyKind.SetValue : ScoopApplyKind.None,
                request.SyncToScoop ? "default" : null,
                vfoxAction,
                null,
                FallbackSnapshot: null,
                HasSocksCompatibilityWarning: false);
            return WinRackResult.Ok(new PreparedUnifiedSave(record, plan));
        }

        if (request.Mode == WinRackProxyMode.None)
        {
            var preservedProtected = request.ClearSavedUrlWhenDisabled ? null : existingRecord?.ProtectedUrlBase64;
            var preservedDisplay = request.ClearSavedUrlWhenDisabled ? null : existingRecord?.RedactedDisplayUrl;
            var record = new UnifiedProxySettingsRecord(WinRackProxyMode.None, preservedProtected, preservedDisplay);
            var vfoxAction = ResolveDisabledVfoxAction(request.SyncToVfox, request.ClearSavedUrlWhenDisabled);
            var plan = new ApplyPlan(
                request.SyncToScoop ? ScoopApplyKind.SetValue : ScoopApplyKind.None,
                request.SyncToScoop ? "none" : null,
                vfoxAction,
                null,
                FallbackSnapshot: null,
                HasSocksCompatibilityWarning: false);
            return WinRackResult.Ok(new PreparedUnifiedSave(record, plan));
        }

        var customUrlResult = ResolveCustomProxyEndpoint(request.CustomProxyUrl, existingRecord);
        if (!customUrlResult.TryGetSuccess(out var normalized))
        {
            customUrlResult.TryGetFailure(out var failure);
            return WinRackResult.Fail<PreparedUnifiedSave>(failure.Code, failure.Detail, failure.Parameters);
        }

        string protectedBase64;
        try
        {
            protectedBase64 = Win32DataProtectionInterop.ProtectUtf8ToBase64(normalized.VfoxUrl);
        }
        catch (Win32Exception ex)
        {
            return WinRackResult.Fail<PreparedUnifiedSave>(
                WinRackErrorCode.GeneralError,
                $"Windows DPAPI failed to protect proxy credentials: {ex.Message}");
        }

        var redactedDisplay = SensitiveDataRedactor.Redact(normalized.VfoxUrl);
        var customRecord = new UnifiedProxySettingsRecord(WinRackProxyMode.Custom, protectedBase64, redactedDisplay);
        var hasSocksWarning = IsSocksScheme(normalized.VfoxUrl);
        var customPlan = new ApplyPlan(
            request.SyncToScoop ? ScoopApplyKind.SetValue : ScoopApplyKind.None,
            request.SyncToScoop ? normalized.ScoopValue : null,
            request.SyncToVfox ? VfoxApplyKind.SyncEnableAndUrl : VfoxApplyKind.None,
            request.SyncToVfox ? normalized.VfoxUrl : null,
            FallbackSnapshot: null,
            HasSocksCompatibilityWarning: hasSocksWarning);

        return WinRackResult.Ok(new PreparedUnifiedSave(customRecord, customPlan));
    }

    private static WinRackResult<ApplyPlan> BuildPlanFromSavedRecord(
        WinRackProxyMode mode,
        UnifiedProxySettingsRecord? savedRecord,
        bool syncScoop,
        bool syncVfox)
    {
        if (mode == WinRackProxyMode.System)
        {
            return WinRackResult.Ok(new ApplyPlan(
                syncScoop ? ScoopApplyKind.SetValue : ScoopApplyKind.None,
                syncScoop ? "default" : null,
                syncVfox ? VfoxApplyKind.DisablePreserveUrl : VfoxApplyKind.None,
                null,
                FallbackSnapshot: null,
                HasSocksCompatibilityWarning: false));
        }

        if (mode == WinRackProxyMode.None)
        {
            return WinRackResult.Ok(new ApplyPlan(
                syncScoop ? ScoopApplyKind.SetValue : ScoopApplyKind.None,
                syncScoop ? "none" : null,
                syncVfox ? VfoxApplyKind.DisablePreserveUrl : VfoxApplyKind.None,
                null,
                FallbackSnapshot: null,
                HasSocksCompatibilityWarning: false));
        }

        if (string.IsNullOrWhiteSpace(savedRecord?.ProtectedUrlBase64))
        {
            return WinRackResult.Fail<ApplyPlan>(
                WinRackErrorCode.ValidationFailed,
                "No custom proxy URL is saved in WinRack settings.");
        }

        if (!Win32DataProtectionInterop.TryUnprotectBase64ToUtf8(savedRecord.ProtectedUrlBase64, out var decryptedUrl))
        {
            return WinRackResult.Fail<ApplyPlan>(
                WinRackErrorCode.ConfigCorrupted,
                "Saved WinRack custom proxy credentials could not be decrypted for the current Windows user. Re-enter and save the custom proxy URL.");
        }

        if (!TryNormalizeEndpoint(decryptedUrl, out var vfoxUrl, out var scoopValue))
        {
            return WinRackResult.Fail<ApplyPlan>(
                WinRackErrorCode.ValidationFailed,
                "Saved WinRack custom proxy URL is invalid.");
        }

        return WinRackResult.Ok(new ApplyPlan(
            syncScoop ? ScoopApplyKind.SetValue : ScoopApplyKind.None,
            syncScoop ? scoopValue : null,
            syncVfox ? VfoxApplyKind.SyncEnableAndUrl : VfoxApplyKind.None,
            syncVfox ? vfoxUrl : null,
            FallbackSnapshot: null,
            HasSocksCompatibilityWarning: IsSocksScheme(vfoxUrl)));
    }

    private static WinRackResult<(string VfoxUrl, string ScoopValue)> ResolveCustomProxyEndpoint(
        string? rawCustomProxyUrl,
        UnifiedProxySettingsRecord? existingRecord)
    {
        var trimmed = rawCustomProxyUrl?.Trim();
        if (!string.IsNullOrEmpty(trimmed))
        {
            if (string.Equals(trimmed, "none", StringComparison.OrdinalIgnoreCase) || IsScoopSystemSentinel(trimmed))
            {
                return WinRackResult.Fail<(string, string)>(
                    WinRackErrorCode.ValidationFailed,
                    "Use System or Direct (None) mode instead of entering Scoop keywords as a custom proxy URL.");
            }

            if (!TryNormalizeEndpoint(trimmed, out var normalizedVfox, out var normalizedScoop))
            {
                return WinRackResult.Fail<(string, string)>(
                    WinRackErrorCode.ValidationFailed,
                    "Proxy URL must be a valid HTTP, HTTPS, or SOCKS endpoint (for example 'http://127.0.0.1:7890' or '127.0.0.1:7890').");
            }

            return WinRackResult.Ok((normalizedVfox, normalizedScoop));
        }

        if (!string.IsNullOrWhiteSpace(existingRecord?.ProtectedUrlBase64) &&
            Win32DataProtectionInterop.TryUnprotectBase64ToUtf8(existingRecord.ProtectedUrlBase64, out var savedPlaintext) &&
            TryNormalizeEndpoint(savedPlaintext, out var reusedVfox, out var reusedScoop))
        {
            return WinRackResult.Ok((reusedVfox, reusedScoop));
        }

        return WinRackResult.Fail<(string, string)>(
            WinRackErrorCode.ValidationFailed,
            "Enter a valid custom proxy URL when enabling WinRack custom proxy mode.");
    }

    private static VfoxApplyKind ResolveDisabledVfoxAction(bool syncToVfox, bool clearSavedUrl)
    {
        if (!syncToVfox)
        {
            return VfoxApplyKind.None;
        }

        return clearSavedUrl
            ? VfoxApplyKind.DisableAndClearUrl
            : VfoxApplyKind.DisablePreserveUrl;
    }

    private async ValueTask<UnifiedProxySnapshot> ReadRefreshedSnapshotOrFallbackAsync(
        UnifiedProxySnapshot? fallbackSnapshot,
        CancellationToken cancellationToken)
    {
        var refreshedResult = await ReadStateAsync(cancellationToken).ConfigureAwait(false);
        if (refreshedResult.TryGetSuccess(out var refreshed))
        {
            return refreshed;
        }

        return fallbackSnapshot ?? new UnifiedProxySnapshot(
            ScoopDetected: false,
            ScoopConfigPath: null,
            ScoopProxyEnabled: false,
            ScoopProxyDisplay: null,
            ScoopUsesSystemSentinel: false,
            VfoxDetected: false,
            VfoxConfigPath: null,
            VfoxProxyEnabled: false,
            VfoxProxyDisplay: null,
            IsAligned: true,
            EffectiveEndpointDisplay: null);
    }

    private async ValueTask<WinRackResult<ApplyPlan>> BuildApplyPlanAsync(
        UnifiedProxyApplyRequest request,
        CancellationToken cancellationToken)
    {
        if (!request.Enable)
        {
            var scoopKind = request.ApplyToScoop ? ScoopApplyKind.Remove : ScoopApplyKind.None;
            var vfoxKind = ResolveDisabledVfoxAction(request.ApplyToVfox, request.ClearSavedUrl);

            return WinRackResult.Ok(new ApplyPlan(scoopKind, null, vfoxKind, null, null, HasSocksCompatibilityWarning: false));
        }

        var trimmedInput = request.ProxyUrl?.Trim();
        if (!string.IsNullOrEmpty(trimmedInput))
        {
            return BuildExplicitEnablePlan(request, trimmedInput);
        }

        var currentResult = await ReadRawStateAsync(cancellationToken).ConfigureAwait(false);
        if (!currentResult.TryGetSuccess(out var current))
        {
            currentResult.TryGetFailure(out var readFailure);
            return WinRackResult.Fail<ApplyPlan>(readFailure.Code, readFailure.Detail, readFailure.Parameters);
        }

        return BuildReuseExistingEnablePlan(request, current);
    }

    private static WinRackResult<ApplyPlan> BuildExplicitEnablePlan(
        UnifiedProxyApplyRequest request,
        string trimmedInput)
    {
        if (string.Equals(trimmedInput, "none", StringComparison.OrdinalIgnoreCase))
        {
            return WinRackResult.Fail<ApplyPlan>(
                WinRackErrorCode.ValidationFailed,
                "Use Disable instead of setting proxy URL to 'none'.");
        }

        if (IsScoopSystemSentinel(trimmedInput))
        {
            if (request.ApplyToVfox)
            {
                return WinRackResult.Fail<ApplyPlan>(
                    WinRackErrorCode.ValidationFailed,
                    "Scoop proxy keywords ('default'/'currentuser') cannot be used with vfox.");
            }

            return WinRackResult.Ok(new ApplyPlan(
                ScoopApplyKind.SetValue,
                trimmedInput.ToLowerInvariant(),
                VfoxApplyKind.None,
                null,
                null,
                HasSocksCompatibilityWarning: false));
        }

        if (!TryNormalizeEndpoint(trimmedInput, out var vfoxUrl, out var scoopValue))
        {
            return WinRackResult.Fail<ApplyPlan>(
                WinRackErrorCode.ValidationFailed,
                "Proxy URL must be a valid HTTP, HTTPS, or SOCKS endpoint (for example 'http://127.0.0.1:7890' or '127.0.0.1:7890').");
        }

        return WinRackResult.Ok(new ApplyPlan(
            request.ApplyToScoop ? ScoopApplyKind.SetValue : ScoopApplyKind.None,
            request.ApplyToScoop ? scoopValue : null,
            request.ApplyToVfox ? VfoxApplyKind.SyncEnableAndUrl : VfoxApplyKind.None,
            request.ApplyToVfox ? vfoxUrl : null,
            null,
            HasSocksCompatibilityWarning: request.ApplyToScoop && IsSocksScheme(vfoxUrl)));
    }

    private static WinRackResult<ApplyPlan> BuildReuseExistingEnablePlan(
        UnifiedProxyApplyRequest request,
        RawProxyState current)
    {
        var snapshot = BuildSnapshot(current);
        var scoopAction = ScoopApplyKind.None;
        string? scoopValue = null;
        var vfoxAction = VfoxApplyKind.None;
        string? vfoxUrl = null;

        if (request.ApplyToScoop)
        {
            if (current.ScoopProxyEnabled)
            {
                scoopAction = ScoopApplyKind.None;
            }
            else if (!string.IsNullOrWhiteSpace(current.VfoxRawProxy) &&
                     TryNormalizeEndpoint(current.VfoxRawProxy, out _, out var reusedForScoop))
            {
                scoopAction = ScoopApplyKind.SetValue;
                scoopValue = reusedForScoop;
            }
            else
            {
                return WinRackResult.Fail<ApplyPlan>(
                    WinRackErrorCode.ValidationFailed,
                    "Enter a proxy URL when enabling proxy without an existing saved endpoint.");
            }
        }

        if (request.ApplyToVfox)
        {
            if (!string.IsNullOrWhiteSpace(current.VfoxRawProxy) &&
                TryNormalizeEndpoint(current.VfoxRawProxy, out _, out _))
            {
                vfoxAction = VfoxApplyKind.EnablePreserveUrl;
            }
            else if (!string.IsNullOrWhiteSpace(current.ScoopRawProxy) &&
                     !current.ScoopUsesSystemSentinel &&
                     TryNormalizeEndpoint(current.ScoopRawProxy, out var reusedForVfox, out _))
            {
                vfoxAction = VfoxApplyKind.SyncEnableAndUrl;
                vfoxUrl = reusedForVfox;
            }
            else
            {
                return WinRackResult.Fail<ApplyPlan>(
                    WinRackErrorCode.ValidationFailed,
                    "Enter a proxy URL when enabling vfox proxy without an existing compatible endpoint.");
            }
        }

        var hasSocksWarning = scoopAction == ScoopApplyKind.SetValue && IsSocksScheme(scoopValue);
        return WinRackResult.Ok(new ApplyPlan(scoopAction, scoopValue, vfoxAction, vfoxUrl, snapshot, hasSocksWarning));
    }

    private async ValueTask<WinRackResult> ApplyScoopAsync(ApplyPlan plan, CancellationToken cancellationToken)
    {
        var updates = new Dictionary<string, ScoopConfigValue>(StringComparer.Ordinal);
        string summary;
        if (plan.ScoopAction == ScoopApplyKind.Remove)
        {
            updates["proxy"] = ScoopConfigValue.Remove;
            summary = "Disable Scoop proxy configuration";
        }
        else
        {
            updates["proxy"] = ScoopConfigValue.FromString(plan.ScoopValue!);
            summary = "Update Scoop proxy configuration";
        }

        var result = await _scoopConfigStore
            .UpdateValuesAsync(updates, summary, ChangeTrigger.UnifiedProxySync, cancellationToken)
            .ConfigureAwait(false);
        if (result.TryGetFailure(out var failure))
        {
            return WinRackResult.Fail(failure.Code, failure.Detail, failure.Parameters);
        }

        return WinRackResult.Ok();
    }

    private async ValueTask<WinRackResult> ApplyVfoxAsync(ApplyPlan plan, CancellationToken cancellationToken)
    {
        WinRackResult<VfoxConfigMutationResult> result = plan.VfoxAction switch
        {
            VfoxApplyKind.SyncEnableAndUrl => await _vfoxConfigStore
                .SyncProxyAsync(enable: true, plan.VfoxUrl, ChangeTrigger.UnifiedProxySync, cancellationToken)
                .ConfigureAwait(false),
            VfoxApplyKind.EnablePreserveUrl => await _vfoxConfigStore
                .SetProxyEnabledAsync(enable: true, ChangeTrigger.UnifiedProxySync, cancellationToken)
                .ConfigureAwait(false),
            VfoxApplyKind.DisablePreserveUrl => await _vfoxConfigStore
                .SetProxyEnabledAsync(enable: false, ChangeTrigger.UnifiedProxySync, cancellationToken)
                .ConfigureAwait(false),
            VfoxApplyKind.DisableAndClearUrl => await _vfoxConfigStore
                .SyncProxyAsync(enable: false, proxyUrl: null, ChangeTrigger.UnifiedProxySync, cancellationToken)
                .ConfigureAwait(false),
            _ => WinRackResult.Fail<VfoxConfigMutationResult>(
                WinRackErrorCode.GeneralError,
                "Unexpected vfox proxy action."),
        };

        if (result.TryGetFailure(out var failure))
        {
            return WinRackResult.Fail(failure.Code, failure.Detail, failure.Parameters);
        }

        return WinRackResult.Ok();
    }

    private async ValueTask<WinRackResult<RawProxyState>> ReadRawStateAsync(CancellationToken cancellationToken)
    {
        WinRackSettings? settings = null;
        if (_settingsStore is not null)
        {
            var settingsResult = await _settingsStore.LoadAsync(cancellationToken).ConfigureAwait(false);
            if (!settingsResult.TryGetSuccess(out var loaded))
            {
                settingsResult.TryGetFailure(out var settingsFailure);
                return WinRackResult.Fail<RawProxyState>(
                    settingsFailure.Code,
                    settingsFailure.Detail,
                    settingsFailure.Parameters);
            }

            settings = loaded.Settings;
        }

        var scoopRootResult = _scoopPathResolver.Resolve(settings);
        if (!scoopRootResult.TryGetSuccess(out var scoopRoots))
        {
            scoopRootResult.TryGetFailure(out var rootFailure);
            return WinRackResult.Fail<RawProxyState>(rootFailure.Code, rootFailure.Detail, rootFailure.Parameters);
        }

        var scoopConfigResult = _scoopConfigStore.ReadConfig();
        if (!scoopConfigResult.TryGetSuccess(out var scoopConfig))
        {
            scoopConfigResult.TryGetFailure(out var scoopFailure);
            return WinRackResult.Fail<RawProxyState>(scoopFailure.Code, scoopFailure.Detail, scoopFailure.Parameters);
        }

        var vfoxEnvResult = _vfoxPathResolver.ResolvePaths(settings);
        if (!vfoxEnvResult.TryGetSuccess(out var vfoxEnv))
        {
            vfoxEnvResult.TryGetFailure(out var vfoxEnvFailure);
            return WinRackResult.Fail<RawProxyState>(
                vfoxEnvFailure.Code,
                vfoxEnvFailure.Detail,
                vfoxEnvFailure.Parameters);
        }

        var vfoxConfigResult = await _vfoxConfigStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (!vfoxConfigResult.TryGetSuccess(out var vfoxDoc))
        {
            vfoxConfigResult.TryGetFailure(out var vfoxFailure);
            return WinRackResult.Fail<RawProxyState>(vfoxFailure.Code, vfoxFailure.Detail, vfoxFailure.Parameters);
        }

        var scoopDetected = scoopRoots.UserRootExists || scoopRoots.GlobalRootExists || scoopConfig.FileExists;
        var rawScoopProxy = string.IsNullOrWhiteSpace(scoopConfig.Proxy) ? null : scoopConfig.Proxy.Trim();
        var scoopUsesExplicitNone = rawScoopProxy is not null &&
                                    string.Equals(rawScoopProxy, "none", StringComparison.OrdinalIgnoreCase);
        var scoopProxyEnabled = rawScoopProxy is not null && !scoopUsesExplicitNone;
        var scoopUsesSentinel = scoopProxyEnabled && IsScoopSystemSentinel(rawScoopProxy!);

        var vfoxDetected = !string.IsNullOrWhiteSpace(vfoxEnv.ExecutablePath) ||
                           vfoxDoc.ConfigFileExists ||
                           (!string.IsNullOrWhiteSpace(vfoxEnv.VfoxHome) && Directory.Exists(vfoxEnv.VfoxHome));
        var rawVfoxProxy = string.IsNullOrWhiteSpace(vfoxDoc.ProxyUrl) ? null : vfoxDoc.ProxyUrl.Trim();

        var winRackRecord = settings?.UnifiedProxy;
        var winRackMode = winRackRecord?.Mode ?? WinRackProxyMode.System;
        string? decryptedWinRackUrl = null;
        if (!string.IsNullOrWhiteSpace(winRackRecord?.ProtectedUrlBase64) &&
            Win32DataProtectionInterop.TryUnprotectBase64ToUtf8(winRackRecord.ProtectedUrlBase64, out var unprotected))
        {
            decryptedWinRackUrl = unprotected;
        }

        var winRackRedactedDisplay = decryptedWinRackUrl is not null
            ? SensitiveDataRedactor.Redact(decryptedWinRackUrl)
            : SensitiveDataRedactor.Redact(winRackRecord?.RedactedDisplayUrl);

        return WinRackResult.Ok(new RawProxyState(
            scoopDetected,
            scoopConfig.ConfigFilePath,
            scoopProxyEnabled,
            scoopProxyEnabled ? rawScoopProxy : null,
            scoopUsesSentinel,
            scoopUsesExplicitNone,
            vfoxDetected,
            vfoxDoc.ConfigFilePath ?? vfoxEnv.ConfigFilePath,
            vfoxDoc.ProxyEnable,
            rawVfoxProxy,
            winRackMode,
            decryptedWinRackUrl,
            winRackRedactedDisplay));
    }

    private static UnifiedProxySnapshot BuildSnapshot(RawProxyState raw)
    {
        var scoopDisplay = raw.ScoopRawProxy is null
            ? null
            : SensitiveDataRedactor.Redact(raw.ScoopRawProxy);
        var vfoxDisplay = raw.VfoxRawProxy is null
            ? null
            : SensitiveDataRedactor.Redact(raw.VfoxRawProxy);

        var isAligned = ComputeAlignment(raw);
        var effectiveDisplay = SelectEffectiveEndpointDisplay(raw, scoopDisplay, vfoxDisplay);
        var scoopSynced = ComputeScoopSyncedWithWinRack(raw);
        var vfoxSynced = ComputeVfoxSyncedWithWinRack(raw);
        var hasSocksWarning = ComputeHasSocksWarning(raw);

        return new UnifiedProxySnapshot(
            raw.ScoopDetected,
            raw.ScoopConfigPath,
            raw.ScoopProxyEnabled,
            scoopDisplay,
            raw.ScoopUsesSystemSentinel,
            raw.VfoxDetected,
            raw.VfoxConfigPath,
            raw.VfoxProxyEnabled,
            vfoxDisplay,
            isAligned,
            effectiveDisplay,
            raw.WinRackMode,
            raw.WinRackRedactedDisplayUrl,
            scoopSynced,
            vfoxSynced,
            hasSocksWarning,
            raw.ScoopUsesExplicitNone);
    }

    private static bool ComputeAlignment(RawProxyState raw)
    {
        if (!raw.ScoopDetected || !raw.VfoxDetected)
        {
            return true;
        }

        if (!raw.ScoopProxyEnabled && !raw.VfoxProxyEnabled)
        {
            return true;
        }

        if (raw.ScoopProxyEnabled != raw.VfoxProxyEnabled)
        {
            return false;
        }

        if (raw.ScoopUsesSystemSentinel ||
            string.IsNullOrWhiteSpace(raw.ScoopRawProxy) ||
            string.IsNullOrWhiteSpace(raw.VfoxRawProxy))
        {
            return false;
        }

        return TryBuildComparisonKey(raw.ScoopRawProxy, out var scoopKey) &&
               TryBuildComparisonKey(raw.VfoxRawProxy, out var vfoxKey) &&
               string.Equals(scoopKey, vfoxKey, StringComparison.Ordinal);
    }

    private static bool ComputeScoopSyncedWithWinRack(RawProxyState raw)
    {
        if (!raw.ScoopDetected)
        {
            return true;
        }

        return raw.WinRackMode switch
        {
            WinRackProxyMode.System => raw.ScoopUsesSystemSentinel || (!raw.ScoopProxyEnabled && !raw.ScoopUsesExplicitNone),
            WinRackProxyMode.None => raw.ScoopUsesExplicitNone,
            WinRackProxyMode.Custom => raw.ScoopProxyEnabled &&
                                       !raw.ScoopUsesSystemSentinel &&
                                       !string.IsNullOrWhiteSpace(raw.ScoopRawProxy) &&
                                       !string.IsNullOrWhiteSpace(raw.WinRackDecryptedUrl) &&
                                       TryBuildComparisonKey(raw.ScoopRawProxy, out var scoopKey) &&
                                       TryBuildComparisonKey(raw.WinRackDecryptedUrl, out var winRackKey) &&
                                       string.Equals(scoopKey, winRackKey, StringComparison.Ordinal),
            _ => false,
        };
    }

    private static bool ComputeVfoxSyncedWithWinRack(RawProxyState raw)
    {
        if (!raw.VfoxDetected)
        {
            return true;
        }

        return raw.WinRackMode switch
        {
            WinRackProxyMode.System or WinRackProxyMode.None => !raw.VfoxProxyEnabled,
            WinRackProxyMode.Custom => raw.VfoxProxyEnabled &&
                                       !string.IsNullOrWhiteSpace(raw.VfoxRawProxy) &&
                                       !string.IsNullOrWhiteSpace(raw.WinRackDecryptedUrl) &&
                                       TryBuildComparisonKey(raw.VfoxRawProxy, out var vfoxKey) &&
                                       TryBuildComparisonKey(raw.WinRackDecryptedUrl, out var winRackKey) &&
                                       string.Equals(vfoxKey, winRackKey, StringComparison.Ordinal),
            _ => false,
        };
    }

    private static bool ComputeHasSocksWarning(RawProxyState raw)
    {
        if (raw.WinRackMode == WinRackProxyMode.Custom &&
            IsSocksScheme(raw.WinRackDecryptedUrl ?? raw.WinRackRedactedDisplayUrl))
        {
            return true;
        }

        return raw.ScoopProxyEnabled &&
               !raw.ScoopUsesSystemSentinel &&
               IsSocksScheme(raw.ScoopRawProxy);
    }

    private static string? SelectEffectiveEndpointDisplay(
        RawProxyState raw,
        string? scoopDisplay,
        string? vfoxDisplay)
    {
        if (raw.VfoxProxyEnabled && !string.IsNullOrWhiteSpace(vfoxDisplay))
        {
            return vfoxDisplay;
        }

        if (raw.ScoopProxyEnabled && !string.IsNullOrWhiteSpace(scoopDisplay))
        {
            return scoopDisplay;
        }

        if (!string.IsNullOrWhiteSpace(vfoxDisplay))
        {
            return vfoxDisplay;
        }

        return raw.WinRackMode == WinRackProxyMode.Custom ? raw.WinRackRedactedDisplayUrl : null;
    }

    private static string BuildApplyAuditTarget(UnifiedProxyApplyRequest request, ApplyPlan plan)
        => $"enable={request.Enable};scoop={plan.ScoopAction};vfox={plan.VfoxAction}";

    private async ValueTask WriteAuditBestEffortAsync(
        string operation,
        string target,
        AuditOutcome outcome,
        WinRackErrorCode errorCode,
        string? detail)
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
                    _processRole,
                    operation,
                    SensitiveDataRedactor.Redact(target),
                    outcome,
                    errorCode,
                    SensitiveDataRedactor.Redact(detail)),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Operational audit write failures must not abort completed proxy mutations.
        }
    }

    private static bool IsScoopSystemSentinel(string value)
        => ScoopSystemSentinels.Contains(value);

    internal static bool IsSocksScheme(string? rawEndpoint)
    {
        if (string.IsNullOrWhiteSpace(rawEndpoint))
        {
            return false;
        }

        var trimmed = rawEndpoint.Trim();
        var sepIndex = trimmed.IndexOf(Uri.SchemeDelimiter, StringComparison.Ordinal);
        if (sepIndex <= 0)
        {
            return false;
        }

        return SocksSchemes.Contains(trimmed[..sepIndex]);
    }

    internal static bool TryNormalizeEndpoint(
        string rawInput,
        out string vfoxUrl,
        out string scoopValue)
    {
        vfoxUrl = string.Empty;
        scoopValue = string.Empty;

        if (string.IsNullOrWhiteSpace(rawInput))
        {
            return false;
        }

        var trimmed = rawInput.Trim();
        if (trimmed.Any(static ch => char.IsControl(ch) || char.IsWhiteSpace(ch)) ||
            trimmed.IndexOfAny(['"', '\'']) >= 0)
        {
            return false;
        }

        var hasExplicitScheme = trimmed.Contains("://", StringComparison.Ordinal);
        if (!hasExplicitScheme && !HasExplicitHostPort(trimmed))
        {
            return false;
        }

        var candidate = hasExplicitScheme
            ? trimmed
            : string.Concat(Uri.UriSchemeHttp, Uri.SchemeDelimiter, trimmed);
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
        {
            return false;
        }

        var lowerScheme = uri.Scheme.ToLowerInvariant();
        if (!AllowedSchemes.Contains(lowerScheme) || string.IsNullOrWhiteSpace(uri.Host))
        {
            return false;
        }

        // Canonicalize scheme casing while preserving exact raw userinfo/host/port text.
        var schemeSepIdx = candidate.IndexOf(Uri.SchemeDelimiter, StringComparison.Ordinal);
        var normalizedVfox = string.Concat(lowerScheme, candidate.AsSpan(schemeSepIdx));
        if (uri.AbsolutePath == "/" &&
            string.IsNullOrEmpty(uri.Query) &&
            string.IsNullOrEmpty(uri.Fragment) &&
            normalizedVfox.EndsWith('/'))
        {
            normalizedVfox = normalizedVfox[..^1];
        }

        vfoxUrl = normalizedVfox;
        scoopValue = lowerScheme.Equals(Uri.UriSchemeHttp, StringComparison.Ordinal)
            ? normalizedVfox[(Uri.UriSchemeHttp.Length + Uri.SchemeDelimiter.Length)..]
            : normalizedVfox;

        return true;
    }

    private static bool HasExplicitHostPort(string bareAuthority)
    {
        var atIndex = bareAuthority.LastIndexOf('@');
        var hostPort = atIndex >= 0 ? bareAuthority[(atIndex + 1)..] : bareAuthority;
        if (hostPort.Length == 0)
        {
            return false;
        }

        // Strip optional trailing slash when checking bare host:port.
        if (hostPort.EndsWith('/'))
        {
            hostPort = hostPort[..^1];
        }

        if (hostPort.StartsWith('['))
        {
            var closeBracket = hostPort.IndexOf(']');
            return closeBracket > 1 &&
                   closeBracket + 2 < hostPort.Length &&
                   hostPort[closeBracket + 1] == ':';
        }

        var colonIndex = hostPort.LastIndexOf(':');
        return colonIndex > 0 && colonIndex < hostPort.Length - 1;
    }

    private static bool TryBuildComparisonKey(string rawEndpoint, out string key)
    {
        key = string.Empty;
        if (!TryNormalizeEndpoint(rawEndpoint, out var normalizedUrl, out _) ||
            !Uri.TryCreate(normalizedUrl, UriKind.Absolute, out var uri))
        {
            return false;
        }

        // Normalize scheme + host case-insensitively while preserving credentials case-sensitively.
        var userInfoPrefix = string.IsNullOrEmpty(uri.UserInfo) ? string.Empty : $"{uri.UserInfo}@";
        var hostPart = uri.HostNameType == UriHostNameType.IPv6
            ? $"[{uri.Host.ToLowerInvariant()}]"
            : uri.Host.ToLowerInvariant();
        var portPart = uri.IsDefaultPort ? string.Empty : $":{uri.Port}";
        var pathPart = uri.AbsolutePath == "/" ? string.Empty : uri.AbsolutePath;

        key = $"{uri.Scheme.ToLowerInvariant()}://{userInfoPrefix}{hostPart}{portPart}{pathPart}{uri.Query}";
        return true;
    }

    private enum ScoopApplyKind
    {
        None = 0,
        SetValue = 1,
        Remove = 2,
    }

    private enum VfoxApplyKind
    {
        None = 0,
        SyncEnableAndUrl = 1,
        EnablePreserveUrl = 2,
        DisablePreserveUrl = 3,
        DisableAndClearUrl = 4,
    }

    private sealed record RawProxyState(
        bool ScoopDetected,
        string? ScoopConfigPath,
        bool ScoopProxyEnabled,
        string? ScoopRawProxy,
        bool ScoopUsesSystemSentinel,
        bool ScoopUsesExplicitNone,
        bool VfoxDetected,
        string? VfoxConfigPath,
        bool VfoxProxyEnabled,
        string? VfoxRawProxy,
        WinRackProxyMode WinRackMode,
        string? WinRackDecryptedUrl,
        string? WinRackRedactedDisplayUrl);

    private sealed record ApplyPlan(
        ScoopApplyKind ScoopAction,
        string? ScoopValue,
        VfoxApplyKind VfoxAction,
        string? VfoxUrl,
        UnifiedProxySnapshot? FallbackSnapshot,
        bool HasSocksCompatibilityWarning);

    private sealed record PreparedUnifiedSave(
        UnifiedProxySettingsRecord Record,
        ApplyPlan Plan);
}
