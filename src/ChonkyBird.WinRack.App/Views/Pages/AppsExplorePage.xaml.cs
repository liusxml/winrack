using ChonkyBird.WinRack.App.Services;
using ChonkyBird.WinRack.Core.Scoop.Models;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.ViewModels.Apps;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace ChonkyBird.WinRack.App.Views.Pages;

/// <summary>
/// Display option pairing a Scoop <c>--arch</c> parameter value with its localized label.
/// </summary>
/// <param name="Value">Scoop architecture token (<c>""</c> for auto, <c>64bit</c>, <c>32bit</c>, or <c>arm64</c>).</param>
/// <param name="Label">Localized display label.</param>
public sealed record ArchitectureOption(string Value, string Label);

/// <summary>
/// Displays the local indexed Scoop catalog with Master-Detail inspection, bucket filtering,
/// advanced install flags, runtime recommendations, and post-install Win+R binding prompts.
/// </summary>
public sealed partial class AppsExplorePage : Page, ISearchablePage, IRefreshablePage, IDeepLinkTarget
{
    private readonly IServiceScope _serviceScope;
    private readonly IClipboardService _clipboardService;
    private bool _isSyncingArch;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="AppsExplorePage"/> class.
    /// </summary>
    public AppsExplorePage()
    {
        _serviceScope = App.CurrentInstance.Services.CreateScope();
        var services = _serviceScope.ServiceProvider;
        ViewModel = services.GetRequiredService<AppsExploreViewModel>();
        _clipboardService = services.GetRequiredService<IClipboardService>();

        var localization = services.GetRequiredService<ILocalizationService>();
        ArchitectureOptions =
        [
            new ArchitectureOption(string.Empty, localization.GetStringOrFallback("AppsExplore_Arch_Auto", "Auto (default)")),
            new ArchitectureOption("64bit", "64bit"),
            new ArchitectureOption("32bit", "32bit"),
            new ArchitectureOption("arm64", "arm64"),
        ];

        InitializeComponent();
        SyncArchitectureSelection();
        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    /// <summary>
    /// Gets the transient Explore ViewModel backing this page.
    /// </summary>
    public AppsExploreViewModel ViewModel { get; }

    /// <summary>
    /// Gets localized architecture choices for advanced Scoop installs.
    /// </summary>
    public IReadOnlyList<ArchitectureOption> ArchitectureOptions { get; }

    /// <inheritdoc />
    public void FocusSearchBox() => SearchBox.Focus(FocusState.Programmatic);

    /// <inheritdoc />
    public Task RefreshAsync()
        => ViewModel.RefreshCatalogCommand.CanExecute(null)
            ? ViewModel.RefreshCatalogCommand.ExecuteAsync(null)
            : Task.CompletedTask;

    /// <inheritdoc />
    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is AppsNavigationRequest request)
        {
            ApplyNavigationParameter(request);
        }
    }

    /// <inheritdoc />
    public void ApplyNavigationParameter(object? parameter)
    {
        if (parameter is AppsNavigationRequest request)
        {
            ViewModel.ApplyNavigationRequest(request);
        }
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        if (!_disposed && ViewModel.SearchResults.Count == 0 && ViewModel.RefreshCatalogCommand.CanExecute(null))
        {
            _ = ViewModel.RefreshCatalogCommand.ExecuteAsync(null);
        }
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnPageLoaded;
        Unloaded -= OnPageUnloaded;
        if (!_disposed)
        {
            _disposed = true;
            ViewModel.RefreshCatalogCommand.Cancel();
            _serviceScope.Dispose();
        }
    }

    private void OnArchitectureComboLoaded(object sender, RoutedEventArgs e)
        => SyncArchitectureSelection();

    private void SyncArchitectureSelection()
    {
        if (ArchitectureComboBox is null)
        {
            return;
        }

        _isSyncingArch = true;
        try
        {
            ArchitectureComboBox.SelectedItem =
                ArchitectureOptions.FirstOrDefault(o => string.Equals(o.Value, ViewModel.InstallArchitecture, StringComparison.OrdinalIgnoreCase))
                ?? ArchitectureOptions[0];
        }
        finally
        {
            _isSyncingArch = false;
        }
    }

    private void OnArchitectureSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingArch || ArchitectureComboBox?.SelectedItem is not ArchitectureOption option)
        {
            return;
        }

        ViewModel.InstallArchitecture = option.Value;
    }

    private void OnClearBucketFilterClick(object sender, RoutedEventArgs e)
        => ViewModel.SelectedBucketFilter = null;

    private void OnInstallClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ScoopCatalogEntry entry } &&
            ViewModel.InstallPackageCommand.CanExecute(entry))
        {
            _ = ViewModel.InstallPackageCommand.ExecuteAsync(entry);
        }
    }

    private void OnRowHomepageClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ScoopCatalogEntry entry } &&
            ViewModel.OpenHomepageCommand.CanExecute(entry))
        {
            ViewModel.OpenHomepageCommand.Execute(entry);
        }
    }

    private void OnRowCopySpecClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ScoopCatalogEntry entry })
        {
            _clipboardService.SetText($"{entry.BucketName}/{entry.PackageName}");
        }
    }
}
