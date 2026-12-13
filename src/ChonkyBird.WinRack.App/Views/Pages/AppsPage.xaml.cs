using ChonkyBird.WinRack.Presentation.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;

namespace ChonkyBird.WinRack.App.Views.Pages;

/// <summary>
/// Top-level Apps hub page switching between Installed, Explore, Buckets, and Maintenance views.
/// </summary>
public sealed partial class AppsPage : Page, ISearchablePage, IRefreshablePage, IDeepLinkTarget
{
    private AppsNavigationRequest? _pendingRequest;
    private int _previousTabIndex = -1;

    /// <summary>
    /// Initializes a new instance of the <see cref="AppsPage"/> class.
    /// </summary>
    public AppsPage()
    {
        InitializeComponent();
        Loaded += OnPageLoaded;
    }

    /// <inheritdoc />
    public void FocusSearchBox()
    {
        if (SubPageFrame.Content is ISearchablePage searchable)
        {
            searchable.FocusSearchBox();
        }
    }

    /// <inheritdoc />
    public Task RefreshAsync()
        => SubPageFrame.Content is IRefreshablePage refreshable
            ? refreshable.RefreshAsync()
            : Task.CompletedTask;

    /// <inheritdoc />
    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is AppsNavigationRequest request)
        {
            _pendingRequest = request;
            if (IsLoaded)
            {
                ApplyNavigationParameter(request);
            }
        }
    }

    /// <inheritdoc />
    public void ApplyNavigationParameter(object? parameter)
    {
        if (parameter is not AppsNavigationRequest request)
        {
            return;
        }

        _pendingRequest = request;
        var targetTag = request.Tab switch
        {
            AppsSubTab.Explore => "Explore",
            AppsSubTab.Buckets => "Buckets",
            AppsSubTab.Maintenance => "Maintenance",
            _ => "Installed",
        };

        var match = AppsSelectorBar.Items
            .FirstOrDefault(item => string.Equals(item.Tag as string, targetTag, StringComparison.Ordinal));
        if (match is not null && !ReferenceEquals(AppsSelectorBar.SelectedItem, match))
        {
            // Changing SelectedItem synchronously invokes OnSelectorSelectionChanged,
            // which navigates and delivers _pendingRequest to the sub-page once.
            AppsSelectorBar.SelectedItem = match;
            return;
        }

        if (SubPageFrame.Content is IDeepLinkTarget subTarget)
        {
            _pendingRequest = null;
            subTarget.ApplyNavigationParameter(request);
        }
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        if (_pendingRequest is { } pending)
        {
            ApplyNavigationParameter(pending);
            return;
        }

        if (SubPageFrame.Content is null && AppsSelectorBar.Items.Count > 0)
        {
            AppsSelectorBar.SelectedItem = AppsSelectorBar.Items[0];
        }
    }

    private void OnSelectorSelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        var selectedItem = sender.SelectedItem;
        var selectedTag = selectedItem?.Tag as string;
        var destination = selectedTag switch
        {
            "Explore" => typeof(AppsExplorePage),
            "Buckets" => typeof(AppsBucketsPage),
            "Maintenance" => typeof(AppsMaintenancePage),
            _ => typeof(AppsInstalledPage),
        };

        var nextIndex = selectedItem is null ? 0 : sender.Items.IndexOf(selectedItem);
        var request = _pendingRequest;
        if (SubPageFrame.CurrentSourcePageType != destination)
        {
            NavigationTransitionInfo transition;
            if (_previousTabIndex < 0)
            {
                transition = new SuppressNavigationTransitionInfo();
            }
            else
            {
                var effect = nextIndex >= _previousTabIndex
                    ? SlideNavigationTransitionEffect.FromRight
                    : SlideNavigationTransitionEffect.FromLeft;
                transition = new SlideNavigationTransitionInfo { Effect = effect };
            }

            SubPageFrame.Navigate(destination, request, transition);
            SubPageFrame.BackStack.Clear();
        }
        else if (SubPageFrame.Content is IDeepLinkTarget subTarget && request is not null)
        {
            subTarget.ApplyNavigationParameter(request);
        }

        _previousTabIndex = nextIndex;
        _pendingRequest = null;
    }
}
