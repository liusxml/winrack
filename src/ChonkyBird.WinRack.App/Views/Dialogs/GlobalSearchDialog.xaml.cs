using ChonkyBird.WinRack.Presentation.ViewModels.Shell;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace ChonkyBird.WinRack.App.Views.Dialogs;

/// <summary>
/// Offline <c>Ctrl+K</c> command palette dialog for instant jump-to-page, app, SDK, and Win+R shortcut navigation.
/// </summary>
public sealed partial class GlobalSearchDialog : ContentDialog
{
    /// <summary>
    /// Initializes a new instance of the <see cref="GlobalSearchDialog"/> class.
    /// </summary>
    /// <param name="viewModel">Global search ViewModel.</param>
    public GlobalSearchDialog(GlobalSearchViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ViewModel = viewModel;

        InitializeComponent();
        Opened += OnDialogOpened;
    }

    /// <summary>
    /// Gets the backing command palette ViewModel.
    /// </summary>
    public GlobalSearchViewModel ViewModel { get; }

    private void OnDialogOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        Opened -= OnDialogOpened;
        SearchInputBox.Focus(FocusState.Programmatic);
        _ = ViewModel.PrepareAsync();
    }

    private void OnSearchInputKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (ViewModel.Results.Count == 0)
        {
            return;
        }

        if (e.Key == VirtualKey.Down)
        {
            MoveSelection(1);
            e.Handled = true;
            return;
        }

        if (e.Key == VirtualKey.Up)
        {
            MoveSelection(-1);
            e.Handled = true;
            return;
        }

        if (e.Key == VirtualKey.Enter && ViewModel.SelectedResult is { } selected)
        {
            e.Handled = true;
            ExecuteAndClose(selected);
        }
    }

    private void OnSearchQuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        if (ViewModel.SelectedResult is { } selected)
        {
            ExecuteAndClose(selected);
        }
    }

    private void OnResultItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is GlobalSearchResultItem item)
        {
            ExecuteAndClose(item);
        }
    }

    private void MoveSelection(int delta)
    {
        var count = ViewModel.Results.Count;
        if (count == 0)
        {
            return;
        }

        var currentIndex = ViewModel.SelectedResult is null
            ? -1
            : ViewModel.Results.IndexOf(ViewModel.SelectedResult);
        var nextIndex = currentIndex < 0
            ? 0
            : Math.Clamp(currentIndex + delta, 0, count - 1);
        var nextItem = ViewModel.Results[nextIndex];
        ViewModel.SelectedResult = nextItem;
        ResultsListView.ScrollIntoView(nextItem);
    }

    private void ExecuteAndClose(GlobalSearchResultItem item)
    {
        Hide();
        ViewModel.ExecuteResultCommand.Execute(item);
    }
}
