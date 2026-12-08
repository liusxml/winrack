using Microsoft.UI.Xaml.Controls;

namespace ChonkyBird.WinRack.App.Views.Dialogs;

/// <summary>
/// Modal confirmation <see cref="ContentDialog"/> with localized confirm/cancel button text.
/// </summary>
public sealed partial class ConfirmActionDialog : ContentDialog
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ConfirmActionDialog"/> class.
    /// </summary>
    /// <param name="title">Dialog header text.</param>
    /// <param name="message">Confirmation prompt body.</param>
    /// <param name="primaryButtonText">Primary confirmation button text.</param>
    /// <param name="closeButtonText">Cancel/dismiss button text.</param>
    public ConfirmActionDialog(
        string title,
        string message,
        string primaryButtonText,
        string closeButtonText)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        ArgumentException.ThrowIfNullOrWhiteSpace(primaryButtonText);
        ArgumentException.ThrowIfNullOrWhiteSpace(closeButtonText);

        InitializeComponent();
        Title = title;
        PrimaryButtonText = primaryButtonText;
        CloseButtonText = closeButtonText;
        MessageTextBlock.Text = message;
    }
}
