using System.Collections.Frozen;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Core.Foundation.Errors;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Core.Scoop.Config;
using ChonkyBird.WinRack.Core.Scoop.Paths;
using ChonkyBird.WinRack.Core.Vfox.Config;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Core.Vfox.Paths;

namespace ChonkyBird.WinRack.Core.Orchestration.Proxy;

/// <summary>
/// Cross-domain orchestrator that unifies Scoop (<c>config.json</c>) and <c>vfox</c> (<c>config.yaml</c>)
/// network proxy settings while enforcing WinRack's <c>Scoop → Vfox</c> lock order, comment/key preservation,
/// rollback snapshots, and secret redaction.
/// </summary>
public sealed class UnifiedProxyService : IUnifiedProxyService
{
    private static readonly FrozenSet<string> ScoopSystemSentinels =
        FrozenSet.ToFrozenSet(["default", "currentuser"], StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> AllowedSchemes =
        FrozenSet.ToFrozenSet(["http", "https", "socks5", "socks5h", "socks4", "socks4a"], StringComparer.OrdinalIgnoreCase);

    private readonly IScoopPathResolver _scoopPathResolver;
    private readonly ScoopConfigStore _scoopConfigStore;
    private readonly IVfoxPathResolver _vfoxPathResolver;
    private readonly VfoxConfigStore _vfoxConfigStore;
    private readonly WinRackSettingsStore? _settingsStore;

    /// <summary>
    /// Initializes a new <see cref="UnifiedProxyService"/>.
    /// </summary>
    /// <param name="scoopPathResolver">Scoop installation path resolver.</param>
    /// <param name="scoopConfigStore">Scoop <c>config.json</c> store.</param>
    /// <param name="vfoxPathResolver"><c>vfox</c> installation path resolver.</param>
    /// <param name="vfoxConfigStore"><c>vfox</c> <c>config.yaml</c> store.</param>
    /// <param name="settingsStore">Optional WinRack settings store for custom root overrides.</param>
    public UnifiedProxyService(
        IScoopPathResolver scoopPathResolver,
        ScoopConfigStore scoopConfigStore,
        IVfoxPathResolver vfoxPathResolver,
        VfoxConfigStore vfoxConfigStore,
        WinRackSettingsStore? settingsStore = null)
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

        var refreshedResult = await ReadStateAsync(cancellationToken).ConfigureAwait(false);
        UnifiedProxySnapshot finalSnapshot;
        if (refreshedResult.TryGetSuccess(out var refreshed))
        {
            finalSnapshot = refreshed;
        }
        else
        {
            finalSnapshot = plan.FallbackSnapshot ?? new UnifiedProxySnapshot(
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

        return WinRackResult.Ok(new UnifiedProxyApplyResult(
            finalSnapshot,
            scoopUpdated,
            vfoxUpdated,
            scoopFailure,
            vfoxFailure));
    }

    private async ValueTask<WinRackResult<ApplyPlan>> BuildApplyPlanAsync(
        UnifiedProxyApplyRequest request,
        CancellationToken cancellationToken)
    {
        if (!request.Enable)
        {
            var scoopKind = request.ApplyToScoop ? ScoopApplyKind.Remove : ScoopApplyKind.None;
            var vfoxKind = VfoxApplyKind.None;
            if (request.ApplyToVfox)
            {
                vfoxKind = request.ClearSavedUrl
                    ? VfoxApplyKind.DisableAndClearUrl
                    : VfoxApplyKind.DisablePreserveUrl;
            }

            return WinRackResult.Ok(new ApplyPlan(scoopKind, null, vfoxKind, null, null));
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
                null));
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
            null));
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

        return WinRackResult.Ok(new ApplyPlan(scoopAction, scoopValue, vfoxAction, vfoxUrl, snapshot));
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

        var result = await _scoopConfigStore.UpdateValuesAsync(updates, summary, cancellationToken).ConfigureAwait(false);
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
                .SyncProxyAsync(enable: true, plan.VfoxUrl, cancellationToken)
                .ConfigureAwait(false),
            VfoxApplyKind.EnablePreserveUrl => await _vfoxConfigStore
                .SetProxyEnabledAsync(enable: true, cancellationToken)
                .ConfigureAwait(false),
            VfoxApplyKind.DisablePreserveUrl => await _vfoxConfigStore
                .SetProxyEnabledAsync(enable: false, cancellationToken)
                .ConfigureAwait(false),
            VfoxApplyKind.DisableAndClearUrl => await _vfoxConfigStore
                .SyncProxyAsync(enable: false, proxyUrl: null, cancellationToken)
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
        var scoopDisabledKeyword = rawScoopProxy is not null &&
                                   string.Equals(rawScoopProxy, "none", StringComparison.OrdinalIgnoreCase);
        var scoopProxyEnabled = rawScoopProxy is not null && !scoopDisabledKeyword;
        var scoopUsesSentinel = scoopProxyEnabled && IsScoopSystemSentinel(rawScoopProxy!);

        var vfoxDetected = !string.IsNullOrWhiteSpace(vfoxEnv.ExecutablePath) ||
                           vfoxDoc.ConfigFileExists ||
                           (!string.IsNullOrWhiteSpace(vfoxEnv.VfoxHome) && Directory.Exists(vfoxEnv.VfoxHome));
        var rawVfoxProxy = string.IsNullOrWhiteSpace(vfoxDoc.ProxyUrl) ? null : vfoxDoc.ProxyUrl.Trim();

        return WinRackResult.Ok(new RawProxyState(
            scoopDetected,
            scoopConfig.ConfigFilePath,
            scoopProxyEnabled,
            scoopProxyEnabled ? rawScoopProxy : null,
            scoopUsesSentinel,
            vfoxDetected,
            vfoxDoc.ConfigFilePath ?? vfoxEnv.ConfigFilePath,
            vfoxDoc.ProxyEnable,
            rawVfoxProxy));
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
            effectiveDisplay);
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

        return vfoxDisplay;
    }

    private static bool IsScoopSystemSentinel(string value)
        => ScoopSystemSentinels.Contains(value);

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
        bool VfoxDetected,
        string? VfoxConfigPath,
        bool VfoxProxyEnabled,
        string? VfoxRawProxy);

    private sealed record ApplyPlan(
        ScoopApplyKind ScoopAction,
        string? ScoopValue,
        VfoxApplyKind VfoxAction,
        string? VfoxUrl,
        UnifiedProxySnapshot? FallbackSnapshot);
}
