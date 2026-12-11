using System.ComponentModel;
using ChonkyBird.WinRack.Core.Vfox.Models;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.ViewModels.Terminal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace ChonkyBird.WinRack.App.Views.Pages;

/// <summary>
/// First-level Terminal Tools workbench page managing Windows Terminal, PowerShell 7,
/// optional terminal productivity kit components, Starship presets, and fenced PowerShell <c>$PROFILE</c> blocks.
/// </summary>
public sealed partial class TerminalToolsPage : Page, IRefreshablePage, IDeepLinkTarget
{
    private readonly IServiceScope _serviceScope;
    private TerminalNavigationRequest? _pendingRequest;
    private bool _isSyncingShellSelector;
    private bool _isSyncingStarshipPreset;
    private bool _subscribed;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="TerminalToolsPage"/> class.
    /// </summary>
    public TerminalToolsPage()
    {
        _serviceScope = App.CurrentInstance.Services.CreateScope();
        ViewModel = _serviceScope.ServiceProvider.GetRequiredService<TerminalToolsViewModel>();

        InitializeComponent();
        SyncStarshipPresetSelection();
        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    /// <summary>
    /// Gets the backing Terminal Tools ViewModel.
    /// </summary>
    public TerminalToolsViewModel ViewModel { get; }

    /// <inheritdoc />
    public Task RefreshAsync()
        => !_disposed && ViewModel.RefreshCommand.CanExecute(null)
            ? ViewModel.RefreshCommand.ExecuteAsync(null)
            : Task.CompletedTask;

    /// <inheritdoc />
    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is TerminalNavigationRequest request)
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
        if (parameter is not TerminalNavigationRequest request || string.IsNullOrWhiteSpace(request.FocusSection))
        {
            return;
        }

        _pendingRequest = null;
        var section = request.FocusSection.Trim();
        if (string.Equals(section, "profile", StringComparison.OrdinalIgnoreCase))
        {
            ProfileSection.StartBringIntoView();
        }
        else if (string.Equals(section, "kit", StringComparison.OrdinalIgnoreCase))
        {
            KitSection.StartBringIntoView();
        }
        else if (string.Equals(section, "infra", StringComparison.OrdinalIgnoreCase))
        {
            InfraSection.StartBringIntoView();
        }
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        if (!_subscribed)
        {
            ViewModel.PropertyChanged += OnViewModelPropertyChanged;
            _subscribed = true;
        }

        SyncShellSelector(ViewModel.SelectedShellTab);
        SyncStarshipPresetSelection();
        if (ViewModel.LoadCommand.CanExecute(null))
        {
            _ = ViewModel.LoadCommand.ExecuteAsync(null);
        }

        if (_pendingRequest is { } pending)
        {
            ApplyNavigationParameter(pending);
        }
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnPageLoaded;
        Unloaded -= OnPageUnloaded;
        if (_subscribed)
        {
            ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _subscribed = false;
        }

        if (!_disposed)
        {
            _disposed = true;
            ViewModel.LoadCommand.Cancel();
            ViewModel.RefreshCommand.Cancel();
            _serviceScope.Dispose();
        }
    }

    private void OnInstallKitItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: TerminalKitItemViewModel item } &&
            ViewModel.InstallKitItemCommand.CanExecute(item))
        {
            _ = ViewModel.InstallKitItemCommand.ExecuteAsync(item);
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.Equals(e.PropertyName, nameof(TerminalToolsViewModel.SelectedStarshipPreset), StringComparison.Ordinal))
        {
            SyncStarshipPresetSelection();
        }
    }

    private void SyncStarshipPresetSelection()
    {
        _isSyncingStarshipPreset = true;
        try
        {
            if (StarshipPresetCombo.SelectedItem is not string selected ||
                !string.Equals(selected, ViewModel.SelectedStarshipPreset, StringComparison.Ordinal))
            {
                StarshipPresetCombo.SelectedItem = ViewModel.SelectedStarshipPreset;
            }
        }
        finally
        {
            _isSyncingStarshipPreset = false;
        }
    }

    private void OnStarshipPresetSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingStarshipPreset)
        {
            return;
        }

        if (sender is ComboBox { SelectedItem: string preset } &&
            !string.Equals(ViewModel.SelectedStarshipPreset, preset, StringComparison.Ordinal))
        {
            ViewModel.SelectedStarshipPreset = preset;
        }
    }

    private void OnShellSelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_isSyncingShellSelector || sender.SelectedItem?.Tag is not string tag)
        {
            return;
        }

        var shellKind = tag switch
        {
            "GitBash" => ShellHookKind.GitBash,
            "Nushell" => ShellHookKind.Nushell,
            "CmdClink" => ShellHookKind.CmdClink,
            _ => ShellHookKind.PowerShell,
        };
        ViewModel.SelectShellTabCommand.Execute(shellKind);
    }

    private void SyncShellSelector(ShellHookKind shellKind)
    {
        _isSyncingShellSelector = true;
        try
        {
            var expectedTag = shellKind.ToString();
            var match = ShellSelectorBar.Items
                .FirstOrDefault(item => string.Equals(item.Tag as string, expectedTag, StringComparison.Ordinal));
            if (match is not null)
            {
                ShellSelectorBar.SelectedItem = match;
            }
        }
        finally
        {
            _isSyncingShellSelector = false;
        }
    }
}
