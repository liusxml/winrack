using System.Runtime.InteropServices;
using ChonkyBird.WinRack.Core.Foundation.Localization;
using ChonkyBird.WinRack.Core.Foundation.Persistence;
using ChonkyBird.WinRack.Presentation.Localization;
using WinUiResourceContext = Microsoft.Windows.ApplicationModel.Resources.ResourceContext;
using WinUiResourceManager = Microsoft.Windows.ApplicationModel.Resources.ResourceManager;
using WinUiResourceMap = Microsoft.Windows.ApplicationModel.Resources.ResourceMap;

namespace ChonkyBird.WinRack.App.Services;

/// <summary>
/// Reads unpackaged <c>resources.pri</c> localization strings using Windows App SDK MRT Core.
/// </summary>
public sealed class WinUiLocalizationService : ILocalizationService
{
    private readonly WinUiResourceMap? _resourcesMap;
    private readonly WinUiResourceContext? _resourceContext;

    /// <summary>
    /// Initializes a new <see cref="WinUiLocalizationService"/> configured from persisted startup settings.
    /// </summary>
    /// <param name="settingsStore">Settings store supplying the persisted language preference.</param>
    public WinUiLocalizationService(WinRackSettingsStore settingsStore)
    {
        ArgumentNullException.ThrowIfNull(settingsStore);

        var loaded = Program.InitialSettingsLoadResult ?? settingsStore.LoadSync();
        CurrentLanguage = loaded.TryGetSuccess(out var result)
            ? result.Settings.Language
            : WinRackLanguage.System;

        var effectiveCulture = CurrentLanguage.ResolveCulture();

        try
        {
            var manager = new WinUiResourceManager();
            _resourceContext = manager.CreateResourceContext();
            _resourceContext.QualifierValues["Language"] = effectiveCulture.Name;
            _resourcesMap = manager.MainResourceMap.TryGetSubtree("Resources");
        }
        catch (Exception ex) when (ex is COMException or FileNotFoundException or UnauthorizedAccessException)
        {
            // Keep key fallback behavior if PRI resources cannot be loaded in constrained environments.
            _resourcesMap = null;
            _resourceContext = null;
        }
    }

    /// <inheritdoc />
    public WinRackLanguage CurrentLanguage { get; }

    /// <inheritdoc />
    public string GetString(string resourceKey)
    {
        if (string.IsNullOrWhiteSpace(resourceKey) || _resourcesMap is null)
        {
            return resourceKey;
        }

        var resolved = TryResolveKey(resourceKey);
        if (string.IsNullOrEmpty(resolved) && resourceKey.Contains('.', StringComparison.Ordinal))
        {
            // MRT Core compiles dotted .resw x:Uid keys (e.g. Dialog.Title) into nested PRI paths (Dialog/Title).
            resolved = TryResolveKey(resourceKey.Replace('.', '/'));
        }

        return string.IsNullOrEmpty(resolved) ? resourceKey : resolved;
    }

    private string? TryResolveKey(string lookupKey)
    {
        if (_resourcesMap is null)
        {
            return null;
        }

        try
        {
            var candidate = _resourceContext is null
                ? _resourcesMap.TryGetValue(lookupKey)
                : _resourcesMap.TryGetValue(lookupKey, _resourceContext);
            return candidate?.ValueAsString;
        }
        catch (Exception ex) when (ex is COMException or ArgumentException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public string Format(string resourceKey, params object[] args)
    {
        ArgumentNullException.ThrowIfNull(args);

        var template = GetString(resourceKey);
        if (string.Equals(template, resourceKey, StringComparison.Ordinal) || args.Length == 0)
        {
            return template;
        }

        try
        {
            return string.Format(CurrentLanguage.ResolveCulture(), template, args);
        }
        catch (FormatException)
        {
            return template;
        }
    }
}
