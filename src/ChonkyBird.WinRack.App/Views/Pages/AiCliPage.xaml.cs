using System.ComponentModel;
using ChonkyBird.WinRack.App.Services;
using ChonkyBird.WinRack.Core.Foundation.Diagnostics;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.ViewModels.AiCli;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace ChonkyBird.WinRack.App.Views.Pages;

/// <summary>
/// Displays headless CLI (<c>winrack.exe</c>) readiness, <c>L0</c>–<c>L3</c> policy guardrails,
/// <c>SKILL.md</c> preview/copy/export controls, and a dedicated Cross-Role Audit Log tab.
/// </summary>
public sealed partial class AiCliPage : Page, ISearchablePage, IRefreshablePage, IDeepLinkTarget
{
    private readonly IServiceScope _serviceScope;
    private readonly IClipboardService _clipboardService;
    private AiCliNavigationRequest? _pendingRequest;
    private bool _isSyncingRoleFilter;
    private bool _subscribed;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="AiCliPage"/> class.
    /// </summary>
    public AiCliPage()
    {
        _serviceScope = App.CurrentInstance.Services.CreateScope();
        var services = _serviceScope.ServiceProvider;
        ViewModel = services.GetRequiredService<AiCliViewModel>();
        _clipboardService = services.GetRequiredService<IClipboardService>();

        var localization = services.GetRequiredService<ILocalizationService>();
        AuditSearchLabel = localization.GetStringOrFallback("AiCli_AuditSearch_AutomationName", "Filter audit log entries");

        InitializeComponent();

        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    /// <summary>
    /// Gets the ViewModel backing this page.
    /// </summary>
    public AiCliViewModel ViewModel { get; }

    /// <summary>
    /// Gets accessible label for the audit log search box.
    /// </summary>
    public string AuditSearchLabel { get; }

    /// <inheritdoc />
    public void FocusSearchBox()
    {
        SelectTab(AiCliSubTab.AuditLog);
        _ = FindName(nameof(AuditLogPanel));
        AuditSearchBox?.Focus(FocusState.Programmatic);
    }

    /// <inheritdoc />
    public Task RefreshAsync()
        => !_disposed && ViewModel.LoadCommand.CanExecute(null)
            ? ViewModel.LoadCommand.ExecuteAsync(null)
            : Task.CompletedTask;

    /// <inheritdoc />
    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is AiCliNavigationRequest request)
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
        if (parameter is not AiCliNavigationRequest request)
        {
            return;
        }

        _pendingRequest = null;
        SelectTab(request.Tab);
    }

    private void SelectTab(AiCliSubTab tab)
    {
        var tag = tab == AiCliSubTab.AuditLog ? "AuditLog" : "Reference";
        var match = AiCliSelectorBar.Items
            .FirstOrDefault(item => string.Equals(item.Tag as string, tag, StringComparison.Ordinal));
        if (match is not null)
        {
            AiCliSelectorBar.SelectedItem = match;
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

        if (_pendingRequest is { } pending)
        {
            ApplyNavigationParameter(pending);
        }

        if (ViewModel.LoadCommand.CanExecute(null))
        {
            _ = ViewModel.LoadCommand.ExecuteAsync(null);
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
            ViewModel.ExportSkillCommand.Cancel();
            _serviceScope.Dispose();
        }
    }

    private void OnStatusInfoBarClosed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        if (!_disposed && args.Reason == InfoBarCloseReason.CloseButton)
        {
            ViewModel.StatusMessage = null;
        }
    }

    private void OnSectionSelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (ReferencePanel is null)
        {
            return;
        }

        var tag = sender.SelectedItem?.Tag as string ?? "Reference";
        if (tag == "AuditLog")
        {
            var wasUnloaded = AuditLogPanel is null;
            _ = FindName(nameof(AuditLogPanel));
            if (wasUnloaded)
            {
                SyncRoleFilterSelection();
            }
        }

        ReferencePanel.Visibility = tag == "Reference" ? Visibility.Visible : Visibility.Collapsed;
        if (AuditLogPanel is not null)
        {
            AuditLogPanel.Visibility = tag == "AuditLog" ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.Equals(e.PropertyName, nameof(AiCliViewModel.SelectedRoleFilter), StringComparison.Ordinal))
        {
            SyncRoleFilterSelection();
        }
    }

    private void OnRoleFilterBarSelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_isSyncingRoleFilter || sender.SelectedItem?.Tag is not string tag)
        {
            return;
        }

        if (Enum.TryParse<AuditRoleFilter>(tag, out var parsed) && ViewModel.SelectedRoleFilter != parsed)
        {
            ViewModel.SelectedRoleFilter = parsed;
        }
    }

    private void SyncRoleFilterSelection()
    {
        if (RoleFilterBar is null)
        {
            return;
        }

        _isSyncingRoleFilter = true;
        try
        {
            var tag = ViewModel.SelectedRoleFilter.ToString();
            var match = RoleFilterBar.Items
                .FirstOrDefault(item => string.Equals(item.Tag as string, tag, StringComparison.Ordinal));
            if (match is not null)
            {
                RoleFilterBar.SelectedItem = match;
            }
        }
        finally
        {
            _isSyncingRoleFilter = false;
        }
    }

    private void OnAuditEntryCopySummaryClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: AuditLogEntry entry })
        {
            return;
        }

        var meta = ViewBindHelpers.FormatAuditEntryMeta(entry.TimestampUtc, entry.Role, entry.Outcome, entry.ErrorCode);
        var summary = string.IsNullOrWhiteSpace(entry.Detail)
            ? $"{entry.Operation} {entry.Target} ({meta})".Trim()
            : $"{entry.Operation} {entry.Target} ({meta}) — {entry.Detail}".Trim();
        _clipboardService.SetText(summary);
    }

    private void OnAuditEntryOpenFolderClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.OpenAuditFolderCommand.CanExecute(null))
        {
            ViewModel.OpenAuditFolderCommand.Execute(null);
        }
    }
}
