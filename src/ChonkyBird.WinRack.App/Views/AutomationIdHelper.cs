using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace ChonkyBird.WinRack.App.Views;

/// <summary>
/// Attached-property helper propagating deterministic <see cref="AutomationProperties.AutomationIdProperty"/> values
/// onto the nested <see cref="Expander"/> inside CommunityToolkit's <c>SettingsExpander</c> template so automated UI
/// verification and assistive technologies never encounter anonymous interactive buttons.
/// </summary>
public static class AutomationIdHelper
{
    /// <summary>
    /// Identifies the <c>ExpanderToggleAutomationId</c> attached dependency property.
    /// </summary>
    public static readonly DependencyProperty ExpanderToggleAutomationIdProperty =
        DependencyProperty.RegisterAttached(
            "ExpanderToggleAutomationId",
            typeof(string),
            typeof(AutomationIdHelper),
            new PropertyMetadata(null, OnExpanderToggleAutomationIdChanged));

    /// <summary>
    /// Gets the <see cref="AutomationProperties.AutomationIdProperty"/> assigned to a <c>SettingsExpander</c>'s nested <see cref="Expander"/>.
    /// </summary>
    /// <param name="element">Target <c>SettingsExpander</c> element.</param>
    /// <returns>Configured automation identifier, or <see langword="null"/> if unset.</returns>
    public static string? GetExpanderToggleAutomationId(DependencyObject element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return (string?)element.GetValue(ExpanderToggleAutomationIdProperty);
    }

    /// <summary>
    /// Sets the <see cref="AutomationProperties.AutomationIdProperty"/> propagated to a <c>SettingsExpander</c>'s nested <see cref="Expander"/>.
    /// </summary>
    /// <param name="element">Target <c>SettingsExpander</c> element.</param>
    /// <param name="value">Deterministic automation identifier for the nested expander header button.</param>
    public static void SetExpanderToggleAutomationId(DependencyObject element, string? value)
    {
        ArgumentNullException.ThrowIfNull(element);
        element.SetValue(ExpanderToggleAutomationIdProperty, value);
    }

    private static void OnExpanderToggleAutomationIdChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element)
        {
            return;
        }

        element.Loaded -= OnTargetElementLoaded;
        if (e.NewValue is string id && !string.IsNullOrWhiteSpace(id))
        {
            element.Loaded += OnTargetElementLoaded;
            if (element.IsLoaded)
            {
                ApplyWhenReady(element, id);
            }
        }
    }

    private static void OnTargetElementLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element &&
            GetExpanderToggleAutomationId(element) is { Length: > 0 } id)
        {
            ApplyWhenReady(element, id);
        }
    }

    private static void ApplyWhenReady(FrameworkElement element, string automationId)
    {
        if (TryApplyNestedExpanderMetadata(element, automationId))
        {
            return;
        }

        if (element is Control control)
        {
            _ = control.ApplyTemplate();
            if (TryApplyNestedExpanderMetadata(element, automationId))
            {
                return;
            }
        }

        _ = element.DispatcherQueue?.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (element.IsLoaded && GetExpanderToggleAutomationId(element) is { Length: > 0 } currentId)
            {
                _ = TryApplyNestedExpanderMetadata(element, currentId);
            }
        });
    }

    private static bool TryApplyNestedExpanderMetadata(DependencyObject root, string automationId)
    {
        var nestedExpander = FindDescendantExpander(root, maxDepth: 8);
        if (nestedExpander is null)
        {
            return false;
        }

        AutomationProperties.SetAutomationId(nestedExpander, automationId);
        if (string.IsNullOrWhiteSpace(AutomationProperties.GetName(nestedExpander)))
        {
            var rootName = AutomationProperties.GetName(root);
            if (!string.IsNullOrWhiteSpace(rootName))
            {
                AutomationProperties.SetName(nestedExpander, rootName);
            }
        }

        return true;
    }

    private static Expander? FindDescendantExpander(DependencyObject current, int maxDepth)
    {
        if (maxDepth <= 0)
        {
            return null;
        }

        var count = VisualTreeHelper.GetChildrenCount(current);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(current, i);
            if (child is Expander expander)
            {
                return expander;
            }

            var nested = FindDescendantExpander(child, maxDepth - 1);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }
}
