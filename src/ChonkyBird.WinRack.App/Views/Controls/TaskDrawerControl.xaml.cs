using System.Collections.Specialized;
using ChonkyBird.WinRack.App.Services;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChonkyBird.WinRack.App.Views.Controls;

/// <summary>
/// Collapsible live command output drawer bound to <see cref="TaskDrawerViewModel"/>.
/// </summary>
public sealed partial class TaskDrawerControl : UserControl
{
    private readonly LogBatchDispatcher _logBatchDispatcher;
    private int _scrollPending;
    private bool _subscribed;

    /// <summary>
    /// Initializes a new instance of the <see cref="TaskDrawerControl"/> class.
    /// </summary>
    public TaskDrawerControl()
    {
        var services = App.CurrentInstance.Services;
        ViewModel = services.GetRequiredService<TaskDrawerViewModel>();
        _logBatchDispatcher = services.GetRequiredService<LogBatchDispatcher>();

        var localization = services.GetRequiredService<ILocalizationService>();
        CancelButtonLabel = localization.GetStringOrFallback("TaskDrawer_Action_Cancel", "Cancel task");
        CopyLogsButtonLabel = localization.GetStringOrFallback("TaskDrawer_Action_CopyLogs", "Copy logs");
        ClearLogsButtonLabel = localization.GetStringOrFallback("TaskDrawer_Action_ClearLogs", "Clear logs");
        ToggleDrawerButtonLabel = localization.GetStringOrFallback("TaskDrawer_Action_ToggleDrawer", "Expand or collapse task logs");
        CloseDrawerButtonLabel = localization.GetStringOrFallback("TaskDrawer_Action_CloseDrawer", "Dismiss task drawer");

        InitializeComponent();
        Loaded += OnControlLoaded;
        Unloaded += OnControlUnloaded;
    }

    /// <summary>
    /// Gets the backing task drawer ViewModel.
    /// </summary>
    public TaskDrawerViewModel ViewModel { get; }

    /// <summary>
    /// Gets the localized accessibility label for the cancel button.
    /// </summary>
    public string CancelButtonLabel { get; }

    /// <summary>
    /// Gets the localized accessibility label and tooltip for the copy-logs button.
    /// </summary>
    public string CopyLogsButtonLabel { get; }

    /// <summary>
    /// Gets the localized accessibility label and tooltip for the clear-logs button.
    /// </summary>
    public string ClearLogsButtonLabel { get; }

    /// <summary>
    /// Gets the localized accessibility label and tooltip for the expand/collapse button.
    /// </summary>
    public string ToggleDrawerButtonLabel { get; }

    /// <summary>
    /// Gets the localized accessibility label and tooltip for the dismiss-drawer button.
    /// </summary>
    public string CloseDrawerButtonLabel { get; }

    private void OnControlLoaded(object sender, RoutedEventArgs e)
    {
        if (!_subscribed)
        {
            ((INotifyCollectionChanged)ViewModel.LogEntries).CollectionChanged += OnLogEntriesCollectionChanged;
            _subscribed = true;
        }
    }

    private void OnControlUnloaded(object sender, RoutedEventArgs e)
    {
        if (_subscribed)
        {
            ((INotifyCollectionChanged)ViewModel.LogEntries).CollectionChanged -= OnLogEntriesCollectionChanged;
            _subscribed = false;
        }
    }

    private void OnLogEntriesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action is NotifyCollectionChangedAction.Add or NotifyCollectionChangedAction.Reset &&
            Interlocked.CompareExchange(ref _scrollPending, 1, 0) == 0)
        {
            _logBatchDispatcher.Enqueue(ScrollToLatestEntry);
        }
    }

    private void ScrollToLatestEntry()
    {
        Interlocked.Exchange(ref _scrollPending, 0);
        if (!IsLoaded || !ViewModel.IsExpanded || ViewModel.LogEntries.Count == 0 || LogListView is null)
        {
            return;
        }

        LogListView.ScrollIntoView(ViewModel.LogEntries[^1]);
    }

    private void OnHistoryItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: TaskHistoryItem item })
        {
            ViewModel.SelectHistoryTaskCommand.Execute(item);
        }
    }
}
