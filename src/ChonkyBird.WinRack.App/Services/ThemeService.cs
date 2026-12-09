using ChonkyBird.WinRack.Core.Foundation.Persistence;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace ChonkyBird.WinRack.App.Services;

/// <summary>
/// Applies Fluent Light/Dark/System themes, selects Windows 11 <see cref="MicaBackdrop"/> or
/// Windows 10 <see cref="DesktopAcrylicBackdrop"/> with solid fallback, and synchronizes title-bar button colors.
/// </summary>
public sealed class ThemeService : IDisposable
{
    private readonly List<SecondaryWindowEntry> _secondaryWindows = [];
    private Window? _window;
    private FrameworkElement? _rootElement;
    private WinRackTheme _activeTheme = WinRackTheme.System;
    private bool _disposed;

    /// <summary>
    /// Gets the currently configured <see cref="WinRackTheme"/> preference.
    /// </summary>
    public WinRackTheme ActiveTheme => _activeTheme;

    /// <summary>
    /// Attaches the host window and configures system backdrop support.
    /// </summary>
    /// <param name="window">Desktop shell window.</param>
    public void Attach(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        DetachRootListener();
        _window = window;

        if (window.Content is FrameworkElement root)
        {
            _rootElement = root;
            _rootElement.ActualThemeChanged += OnRootActualThemeChanged;
        }

        ApplySystemBackdrop(window);
        UpdateTitleBarCaptionColors(_window, _rootElement, _activeTheme);
    }

    /// <summary>
    /// Applies backdrop, active <see cref="WinRackTheme"/>, and transparent caption bar styling to a secondary window
    /// and tracks live theme transitions until closed.
    /// </summary>
    /// <param name="window">Secondary desktop window such as the onboarding wizard.</param>
    public void ConfigureSecondaryWindow(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (_disposed)
        {
            return;
        }

        DetachSecondaryWindow(window);
        ApplySystemBackdrop(window);

        var entry = new SecondaryWindowEntry(this, window);
        entry.Attach();
        entry.ApplyTheme(_activeTheme);
        _secondaryWindows.Add(entry);
    }

    /// <summary>
    /// Applies the specified <see cref="WinRackTheme"/> immediately to the attached window and active secondary windows.
    /// </summary>
    /// <param name="theme">Target theme preference.</param>
    public void ApplyTheme(WinRackTheme theme)
    {
        _activeTheme = theme;
        if (_window is not null)
        {
            if (_rootElement is null && _window.Content is FrameworkElement lateRoot)
            {
                _rootElement = lateRoot;
                _rootElement.ActualThemeChanged += OnRootActualThemeChanged;
            }

            if (_rootElement is not null)
            {
                _rootElement.RequestedTheme = ToElementTheme(theme);
            }

            UpdateTitleBarCaptionColors(_window, _rootElement, _activeTheme);
        }

        foreach (var entry in _secondaryWindows)
        {
            entry.ApplyTheme(theme);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        DetachRootListener();
        _window = null;

        foreach (var entry in _secondaryWindows)
        {
            entry.Detach();
        }

        _secondaryWindows.Clear();
    }

    private static void ApplySystemBackdrop(Window window)
    {
        if (MicaController.IsSupported())
        {
            window.SystemBackdrop = new MicaBackdrop();
            return;
        }

        if (DesktopAcrylicController.IsSupported())
        {
            window.SystemBackdrop = new DesktopAcrylicBackdrop();
            return;
        }

        window.SystemBackdrop = null;
    }

    private void OnRootActualThemeChanged(FrameworkElement sender, object args)
        => UpdateTitleBarCaptionColors(_window, _rootElement, _activeTheme);

    private static ElementTheme ToElementTheme(WinRackTheme theme) => theme switch
    {
        WinRackTheme.Light => ElementTheme.Light,
        WinRackTheme.Dark => ElementTheme.Dark,
        _ => ElementTheme.Default,
    };

    private static void UpdateTitleBarCaptionColors(
        Window? window,
        FrameworkElement? rootElement,
        WinRackTheme activeTheme)
    {
        if (window is null || !AppWindowTitleBar.IsCustomizationSupported())
        {
            return;
        }

        var titleBar = window.AppWindow.TitleBar;
        titleBar.ButtonBackgroundColor = Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;

        var effectiveTheme = activeTheme switch
        {
            WinRackTheme.Light => ElementTheme.Light,
            WinRackTheme.Dark => ElementTheme.Dark,
            _ => rootElement?.ActualTheme ?? ElementTheme.Default,
        };

        titleBar.ButtonForegroundColor = effectiveTheme switch
        {
            ElementTheme.Dark => Colors.White,
            ElementTheme.Light => Colors.Black,
            _ => null,
        };
    }

    private void DetachRootListener()
    {
        if (_rootElement is not null)
        {
            _rootElement.ActualThemeChanged -= OnRootActualThemeChanged;
            _rootElement = null;
        }
    }

    private void DetachSecondaryWindow(Window window)
    {
        for (var i = _secondaryWindows.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(_secondaryWindows[i].Window, window))
            {
                _secondaryWindows[i].Detach();
                _secondaryWindows.RemoveAt(i);
            }
        }
    }

    private void OnSecondaryWindowClosed(SecondaryWindowEntry entry)
    {
        entry.Detach();
        _secondaryWindows.Remove(entry);
    }

    private sealed class SecondaryWindowEntry(ThemeService owner, Window window)
    {
        private FrameworkElement? _root;
        private bool _attached;

        public Window Window => window;

        public void Attach()
        {
            if (_attached)
            {
                return;
            }

            _attached = true;
            if (window.Content is FrameworkElement root)
            {
                _root = root;
                _root.ActualThemeChanged += OnActualThemeChanged;
            }

            window.Closed += OnWindowClosed;
        }

        public void ApplyTheme(WinRackTheme theme)
        {
            if (_root is null && window.Content is FrameworkElement lateRoot)
            {
                _root = lateRoot;
                _root.ActualThemeChanged += OnActualThemeChanged;
            }

            if (_root is not null)
            {
                _root.RequestedTheme = ToElementTheme(theme);
            }

            UpdateTitleBarCaptionColors(window, _root, theme);
        }

        public void Detach()
        {
            if (!_attached)
            {
                return;
            }

            _attached = false;
            window.Closed -= OnWindowClosed;
            if (_root is not null)
            {
                _root.ActualThemeChanged -= OnActualThemeChanged;
                _root = null;
            }
        }

        private void OnActualThemeChanged(FrameworkElement sender, object args)
            => UpdateTitleBarCaptionColors(window, _root, owner._activeTheme);

        private void OnWindowClosed(object sender, WindowEventArgs args)
            => owner.OnSecondaryWindowClosed(this);
    }
}
