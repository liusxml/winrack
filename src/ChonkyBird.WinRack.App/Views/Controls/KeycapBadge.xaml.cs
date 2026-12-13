using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChonkyBird.WinRack.App.Views.Controls;

/// <summary>
/// Renders a keyboard shortcut or accelerator label inside a theme-adaptive Fluent keycap pill.
/// </summary>
public sealed partial class KeycapBadge : UserControl
{
    /// <summary>
    /// Identifies the <see cref="Text"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text),
        typeof(string),
        typeof(KeycapBadge),
        new PropertyMetadata(string.Empty, OnVisualChanged));

    /// <summary>
    /// Identifies the <see cref="IsCompact"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty IsCompactProperty = DependencyProperty.Register(
        nameof(IsCompact),
        typeof(bool),
        typeof(KeycapBadge),
        new PropertyMetadata(false, OnVisualChanged));

    /// <summary>
    /// Initializes a new instance of the <see cref="KeycapBadge"/> class.
    /// </summary>
    public KeycapBadge()
    {
        InitializeComponent();
        ApplyVisual();
    }

    /// <summary>
    /// Gets or sets the keycap text (for example <c>Ctrl+K</c> or <c>Win+R</c>).
    /// </summary>
    public string? Text
    {
        get => (string?)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    /// <summary>
    /// Gets or sets a value indicating whether tighter horizontal padding is applied for dense chrome surfaces.
    /// </summary>
    public bool IsCompact
    {
        get => (bool)GetValue(IsCompactProperty);
        set => SetValue(IsCompactProperty, value);
    }

    private static void OnVisualChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is KeycapBadge badge)
        {
            badge.ApplyVisual();
        }
    }

    private void ApplyVisual()
    {
        KeycapText.Text = Text ?? string.Empty;
        KeycapBorder.Padding = IsCompact ? new Thickness(6, 1, 6, 1) : new Thickness(8, 2, 8, 2);
    }
}
