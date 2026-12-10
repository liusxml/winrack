namespace ChonkyBird.WinRack.App.Views.Pages;

/// <summary>
/// Implemented by pages that support keyboard search-box focus (<c>Ctrl+F</c>).
/// </summary>
public interface ISearchablePage
{
    /// <summary>
    /// Moves keyboard focus into the active page's primary search input.
    /// </summary>
    void FocusSearchBox();
}

/// <summary>
/// Implemented by pages that support explicit keyboard refresh (<c>F5</c>).
/// </summary>
public interface IRefreshablePage
{
    /// <summary>
    /// Refreshes the active page's displayed state asynchronously.
    /// </summary>
    /// <returns>A task representing the asynchronous refresh operation.</returns>
    Task RefreshAsync();
}

/// <summary>
/// Implemented by pages that accept typed deep-link navigation payloads even when already active.
/// </summary>
public interface IDeepLinkTarget
{
    /// <summary>
    /// Applies a typed navigation payload to select a sub-tab, filter, or item.
    /// </summary>
    /// <param name="parameter">Navigation payload object.</param>
    void ApplyNavigationParameter(object? parameter);
}
