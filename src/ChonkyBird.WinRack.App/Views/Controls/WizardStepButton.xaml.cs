using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace ChonkyBird.WinRack.App.Views.Controls;

/// <summary>
/// Reusable stepper pill button displaying a numbered pending, active, or completed step badge with
/// synthesized UI Automation accessible naming.
/// </summary>
public sealed partial class WizardStepButton : UserControl
{
    /// <summary>
    /// Identifies the <see cref="StepNumber"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty StepNumberProperty = DependencyProperty.Register(
        nameof(StepNumber),
        typeof(int),
        typeof(WizardStepButton),
        new PropertyMetadata(1, OnVisualPropertyChanged));

    /// <summary>
    /// Identifies the <see cref="Text"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text),
        typeof(string),
        typeof(WizardStepButton),
        new PropertyMetadata(string.Empty, OnVisualPropertyChanged));

    /// <summary>
    /// Identifies the <see cref="IsActive"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.Register(
        nameof(IsActive),
        typeof(bool),
        typeof(WizardStepButton),
        new PropertyMetadata(false, OnVisualPropertyChanged));

    /// <summary>
    /// Identifies the <see cref="IsCompleted"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty IsCompletedProperty = DependencyProperty.Register(
        nameof(IsCompleted),
        typeof(bool),
        typeof(WizardStepButton),
        new PropertyMetadata(false, OnVisualPropertyChanged));

    /// <summary>
    /// Identifies the <see cref="IsStepEnabled"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty IsStepEnabledProperty = DependencyProperty.Register(
        nameof(IsStepEnabled),
        typeof(bool),
        typeof(WizardStepButton),
        new PropertyMetadata(true, OnVisualPropertyChanged));

    /// <summary>
    /// Identifies the <see cref="StepAutomationId"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty StepAutomationIdProperty = DependencyProperty.Register(
        nameof(StepAutomationId),
        typeof(string),
        typeof(WizardStepButton),
        new PropertyMetadata(string.Empty, OnVisualPropertyChanged));

    /// <summary>
    /// Initializes a new instance of the <see cref="WizardStepButton"/> class.
    /// </summary>
    public WizardStepButton()
    {
        InitializeComponent();
        ApplyVisuals();
    }

    /// <summary>
    /// Raised when the user activates this wizard step pill.
    /// </summary>
    public event RoutedEventHandler? Click;

    /// <summary>
    /// Gets or sets the 1-based step index rendered inside the step circle.
    /// </summary>
    public int StepNumber
    {
        get => (int)GetValue(StepNumberProperty);
        set => SetValue(StepNumberProperty, value);
    }

    /// <summary>
    /// Gets or sets the localized step label (compatible with <c>x:Uid</c> <c>.Text</c> resources).
    /// </summary>
    public string? Text
    {
        get => (string?)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    /// <summary>
    /// Gets or sets a value indicating whether this step is the currently active step.
    /// </summary>
    public bool IsActive
    {
        get => (bool)GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    /// <summary>
    /// Gets or sets a value indicating whether this step has been completed.
    /// </summary>
    public bool IsCompleted
    {
        get => (bool)GetValue(IsCompletedProperty);
        set => SetValue(IsCompletedProperty, value);
    }

    /// <summary>
    /// Gets or sets a value indicating whether clicking this step button is currently enabled.
    /// </summary>
    public bool IsStepEnabled
    {
        get => (bool)GetValue(IsStepEnabledProperty);
        set => SetValue(IsStepEnabledProperty, value);
    }

    /// <summary>
    /// Gets or sets the UI Automation identifier assigned to the inner trigger button.
    /// </summary>
    public string StepAutomationId
    {
        get => (string)GetValue(StepAutomationIdProperty);
        set => SetValue(StepAutomationIdProperty, value);
    }

    private static void OnVisualPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is WizardStepButton button)
        {
            button.ApplyVisuals();
        }
    }

    private void ApplyVisuals()
    {
        var numberText = StepNumber.ToString(CultureInfo.InvariantCulture);
        PendingNumberText.Text = numberText;
        ActiveNumberText.Text = numberText;
        StepTitleText.Text = Text ?? string.Empty;

        ActiveHighlightBorder.Visibility = IsActive ? Visibility.Visible : Visibility.Collapsed;
        CompletedCircle.Visibility = IsCompleted ? Visibility.Visible : Visibility.Collapsed;
        ActiveCircle.Visibility = IsActive && !IsCompleted ? Visibility.Visible : Visibility.Collapsed;
        PendingCircle.Visibility = !IsActive && !IsCompleted ? Visibility.Visible : Visibility.Collapsed;

        StepButton.IsEnabled = IsStepEnabled;
        if (!string.IsNullOrWhiteSpace(StepAutomationId))
        {
            AutomationProperties.SetAutomationId(StepButton, StepAutomationId);
        }

        var accessibleLabel = string.IsNullOrWhiteSpace(Text)
            ? numberText
            : $"{numberText}. {Text}";
        AutomationProperties.SetName(StepButton, accessibleLabel);
    }

    private void OnStepButtonClick(object sender, RoutedEventArgs e)
        => Click?.Invoke(this, e);
}
