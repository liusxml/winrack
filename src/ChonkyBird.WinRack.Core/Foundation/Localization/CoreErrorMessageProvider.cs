using System.Globalization;
using System.Resources;
using ChonkyBird.WinRack.Core.Foundation.Errors;

[assembly: NeutralResourcesLanguage("en-US")]

namespace ChonkyBird.WinRack.Core.Foundation.Localization;

/// <summary>
/// Provides zero-reflection localized strings and canonical error messages from embedded <c>CoreStrings</c> resources.
/// </summary>
public static class CoreErrorMessageProvider
{
    private static readonly ResourceManager s_resourceManager = new(
        "ChonkyBird.WinRack.Core.Foundation.Localization.CoreStrings",
        typeof(CoreErrorMessageProvider).Assembly);

    /// <summary>
    /// Resolves the localized message for the specified <see cref="WinRackErrorCode"/>.
    /// </summary>
    /// <param name="errorCode">The error code to localize.</param>
    /// <param name="culture">Optional culture override; defaults to <see cref="CultureInfo.CurrentUICulture"/>.</param>
    /// <returns>The localized human-readable message.</returns>
    public static string GetErrorMessage(WinRackErrorCode errorCode, CultureInfo? culture = null)
    {
        var key = GetErrorResourceKey(errorCode);
        return GetString(key, culture);
    }

    /// <summary>
    /// Formats a <see cref="WinRackFailure"/> into a localized message with optional diagnostic detail.
    /// </summary>
    /// <param name="failure">The failure record to format.</param>
    /// <param name="culture">Optional culture override; defaults to <see cref="CultureInfo.CurrentUICulture"/>.</param>
    /// <returns>The formatted localized error text.</returns>
    public static string FormatFailure(WinRackFailure failure, CultureInfo? culture = null)
    {
        var message = GetErrorMessage(failure.Code, culture);
        if (string.IsNullOrWhiteSpace(failure.Detail))
        {
            return message;
        }

        return string.Create(CultureInfo.InvariantCulture, $"{message} ({failure.Detail})");
    }

    /// <summary>
    /// Retrieves a localized resource string by exact resource key.
    /// </summary>
    /// <param name="resourceKey">Resource key inside <c>CoreStrings</c>.</param>
    /// <param name="culture">Optional culture override; defaults to <see cref="CultureInfo.CurrentUICulture"/>.</param>
    /// <returns>The localized string, or <paramref name="resourceKey"/> if not found.</returns>
    public static string GetString(string resourceKey, CultureInfo? culture = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceKey);
        var effectiveCulture = culture ?? CultureInfo.CurrentUICulture;
        return s_resourceManager.GetString(resourceKey, effectiveCulture) ?? resourceKey;
    }

    /// <summary>
    /// Formats a localized resource template using the specified culture and arguments.
    /// </summary>
    /// <param name="resourceKey">Resource key inside <c>CoreStrings</c>.</param>
    /// <param name="culture">Optional culture override; defaults to <see cref="CultureInfo.CurrentUICulture"/>.</param>
    /// <param name="args">Format arguments.</param>
    /// <returns>The formatted localized string.</returns>
    public static string Format(string resourceKey, CultureInfo? culture = null, params object[] args)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceKey);
        ArgumentNullException.ThrowIfNull(args);

        var effectiveCulture = culture ?? CultureInfo.CurrentUICulture;
        var template = GetString(resourceKey, effectiveCulture);
        return args.Length == 0
            ? template
            : string.Format(effectiveCulture, template, args);
    }

    /// <summary>
    /// Maps a <see cref="WinRackErrorCode"/> to its resource key without reflection.
    /// </summary>
    /// <param name="errorCode">The error code.</param>
    /// <returns>The corresponding resource key.</returns>
    public static string GetErrorResourceKey(WinRackErrorCode errorCode) => errorCode switch
    {
        WinRackErrorCode.None => "Error_None",
        WinRackErrorCode.ValidationFailed => "Error_ValidationFailed",
        WinRackErrorCode.InvalidArguments => "Error_InvalidArguments",
        WinRackErrorCode.InvalidAlias => "Error_InvalidAlias",
        WinRackErrorCode.AmbiguousExecutableCandidate => "Error_AmbiguousExecutableCandidate",
        WinRackErrorCode.RequiresInteractiveGui => "Error_RequiresInteractiveGui",
        WinRackErrorCode.ElevationDenied => "Error_ElevationDenied",
        WinRackErrorCode.SdkManagedByVfox => "Error_SdkManagedByVfox",
        WinRackErrorCode.SelfUpdateRequiresExternalShell => "Error_SelfUpdateRequiresExternalShell",
        WinRackErrorCode.LockBusy => "Error_LockBusy",
        WinRackErrorCode.AliasShadowed => "Error_AliasShadowed",
        WinRackErrorCode.ReservedCommandConflict => "Error_ReservedCommandConflict",
        WinRackErrorCode.VfoxNotFound => "Error_VfoxNotFound",
        WinRackErrorCode.VfoxVersionTooOld => "Error_VfoxVersionTooOld",
        WinRackErrorCode.DeveloperModeDisabled => "Error_DeveloperModeDisabled",
        WinRackErrorCode.UnsupportedShortcutTarget => "Error_UnsupportedShortcutTarget",
        WinRackErrorCode.ProcessTimeout => "Error_ProcessTimeout",
        WinRackErrorCode.UnsupportedSchemaVersion => "Error_UnsupportedSchemaVersion",
        WinRackErrorCode.ConfigCorrupted => "Error_ConfigCorrupted",
        WinRackErrorCode.SnapshotConflict => "Error_SnapshotConflict",
        WinRackErrorCode.NetworkError => "Error_NetworkError",
        WinRackErrorCode.GeneralError => "Error_GeneralError",
        WinRackErrorCode.Cancelled => "Error_Cancelled",
        _ => "Error_GeneralError",
    };
}
