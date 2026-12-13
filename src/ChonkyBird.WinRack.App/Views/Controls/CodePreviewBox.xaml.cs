using ChonkyBird.WinRack.Presentation.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace ChonkyBird.WinRack.App.Views.Controls;

/// <summary>
/// Displays a selectable monospace code, command, or configuration snippet inside a Fluent secondary surface
/// with optional header label and built-in one-click copy feedback.
/// </summary>
public sealed partial class CodePreviewBox : UserControl
{
    /// <summary>
    /// Identifies the <see cref="Header"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty HeaderProperty = DependencyProperty.Register(
        nameof(Header),
        typeof(string),
        typeof(CodePreviewBox),
        new PropertyMetadata(null, OnVisualPropertyChanged));

    /// <summary>
    /// Identifies the <see cref="CodeText"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty CodeTextProperty = DependencyProperty.Register(
        nameof(CodeText),
        typeof(string),
        typeof(CodePreviewBox),
        new PropertyMetadata(string.Empty, OnVisualPropertyChanged));

    /// <summary>
    /// Identifies the <see cref="ShowCopyButton"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty ShowCopyButtonProperty = DependencyProperty.Register(
        nameof(ShowCopyButton),
        typeof(bool),
        typeof(CodePreviewBox),
        new PropertyMetadata(false, OnVisualPropertyChanged));

    /// <summary>
    /// Identifies the <see cref="CopyButtonAutomationId"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty CopyButtonAutomationIdProperty = DependencyProperty.Register(
        nameof(CopyButtonAutomationId),
        typeof(string),
        typeof(CodePreviewBox),
        new PropertyMetadata(null, OnVisualPropertyChanged));

    /// <summary>
    /// Identifies the <see cref="CopyTooltip"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty CopyTooltipProperty = DependencyProperty.Register(
        nameof(CopyTooltip),
        typeof(string),
        typeof(CodePreviewBox),
        new PropertyMetadata(null, OnVisualPropertyChanged));

    /// <summary>
    /// Identifies the <see cref="MaxCodeHeight"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty MaxCodeHeightProperty = DependencyProperty.Register(
        nameof(MaxCodeHeight),
        typeof(double),
        typeof(CodePreviewBox),
        new PropertyMetadata(double.PositiveInfinity, OnVisualPropertyChanged));

    private DispatcherQueueTimer? _feedbackTimer;

    /// <summary>
    /// Initializes a new instance of the <see cref="CodePreviewBox"/> class.
    /// </summary>
    public CodePreviewBox()
    {
        InitializeComponent();
        Unloaded += OnControlUnloaded;
        ApplyVisuals();
    }

    /// <summary>
    /// Raised after the built-in copy button copies <see cref="CodeText"/>.
    /// </summary>
    public event RoutedEventHandler? CopyRequested;

    /// <summary>
    /// Gets or sets an optional header caption displayed above the code block.
    /// </summary>
    public string? Header
    {
        get => (string?)GetValue(HeaderProperty);
        set => SetValue(HeaderProperty, value);
    }

    /// <summary>
    /// Gets or sets the monospace code or snippet content.
    /// </summary>
    public string? CodeText
    {
        get => (string?)GetValue(CodeTextProperty);
        set => SetValue(CodeTextProperty, value);
    }

    /// <summary>
    /// Gets or sets a value indicating whether an inline one-click copy icon button is displayed.
    /// </summary>
    public bool ShowCopyButton
    {
        get => (bool)GetValue(ShowCopyButtonProperty);
        set => SetValue(ShowCopyButtonProperty, value);
    }

    /// <summary>
    /// Gets or sets the UI Automation identifier assigned to the copy button.
    /// </summary>
    public string? CopyButtonAutomationId
    {
        get => (string?)GetValue(CopyButtonAutomationIdProperty);
        set => SetValue(CopyButtonAutomationIdProperty, value);
    }

    /// <summary>
    /// Gets or sets the tooltip and accessible name assigned to the copy button.
    /// </summary>
    public string? CopyTooltip
    {
        get => (string?)GetValue(CopyTooltipProperty);
        set => SetValue(CopyTooltipProperty, value);
    }

    /// <summary>
    /// Gets or sets the maximum scrollable height of the code viewport.
    /// </summary>
    public double MaxCodeHeight
    {
        get => (double)GetValue(MaxCodeHeightProperty);
        set => SetValue(MaxCodeHeightProperty, value);
    }

    private static void OnVisualPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is CodePreviewBox box)
        {
            box.ApplyVisuals();
        }
    }

    private void OnControlUnloaded(object sender, RoutedEventArgs e)
        => StopFeedbackTimer();

    private void ApplyVisuals()
    {
        var hasHeader = !string.IsNullOrWhiteSpace(Header);
        HeaderTextBlock.Text = Header ?? string.Empty;
        HeaderTextBlock.Visibility = hasHeader ? Visibility.Visible : Visibility.Collapsed;
        CopyButton.Visibility = ShowCopyButton ? Visibility.Visible : Visibility.Collapsed;
        HeaderBar.Visibility = hasHeader || ShowCopyButton ? Visibility.Visible : Visibility.Collapsed;

        var label = !string.IsNullOrWhiteSpace(CopyTooltip) ? CopyTooltip : "Copy";
        ToolTipService.SetToolTip(CopyButton, label);
        AutomationProperties.SetName(CopyButton, label);
        if (!string.IsNullOrWhiteSpace(CopyButtonAutomationId))
        {
            AutomationProperties.SetAutomationId(CopyButton, CopyButtonAutomationId);
        }

        CodeScrollViewer.MaxHeight = MaxCodeHeight;
        CodeTextBlock.Text = CodeText ?? string.Empty;
    }

    private void OnCopyButtonClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(CodeText))
        {
            var clipboard = (Application.Current as App)?.Services.GetService<IClipboardService>();
            clipboard?.SetText(CodeText);
        }

        CopyButtonGlyph.Glyph = "\uE73E";
        StartFeedbackTimer();
        CopyRequested?.Invoke(this, e);
    }

    private void StartFeedbackTimer()
    {
        StopFeedbackTimer();
        if (DispatcherQueue is null)
        {
            return;
        }

        _feedbackTimer = DispatcherQueue.CreateTimer();
        _feedbackTimer.Interval = TimeSpan.FromMilliseconds(1500);
        _feedbackTimer.IsRepeating = false;
        _feedbackTimer.Tick += OnFeedbackTimerTick;
        _feedbackTimer.Start();
    }

    private void OnFeedbackTimerTick(DispatcherQueueTimer sender, object args)
    {
        CopyButtonGlyph.Glyph = "\uE8C8";
        StopFeedbackTimer();
    }

    private void StopFeedbackTimer()
    {
        if (_feedbackTimer is not null)
        {
            _feedbackTimer.Stop();
            _feedbackTimer.Tick -= OnFeedbackTimerTick;
            _feedbackTimer = null;
        }
    }
}
