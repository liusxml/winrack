using ChonkyBird.WinRack.Presentation.ViewModels.Shell;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChonkyBird.WinRack.App.Views.Controls;

/// <summary>
/// Selects a lightweight single-element template for standard task log lines and a semantic error template
/// (danger icon plus <c>[ERR]</c> prefix) for stderr entries without duplicating visual trees per row.
/// </summary>
public sealed class TaskLogTemplateSelector : DataTemplateSelector
{
    /// <summary>
    /// Gets or sets the <see cref="DataTemplate"/> used for standard output entries.
    /// </summary>
    public DataTemplate? StandardTemplate { get; set; }

    /// <summary>
    /// Gets or sets the <see cref="DataTemplate"/> used for error output entries.
    /// </summary>
    public DataTemplate? ErrorTemplate { get; set; }

    /// <inheritdoc />
    protected override DataTemplate SelectTemplateCore(object item)
        => (item is TaskLogEntry { IsError: true } ? ErrorTemplate : StandardTemplate)
            ?? StandardTemplate
            ?? base.SelectTemplateCore(item);

    /// <inheritdoc />
    protected override DataTemplate SelectTemplateCore(object item, DependencyObject container)
        => SelectTemplateCore(item);
}
