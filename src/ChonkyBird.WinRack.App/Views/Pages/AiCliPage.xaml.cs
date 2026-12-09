using System.ComponentModel;
using ChonkyBird.WinRack.App.Services;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.ViewModels.AiCli;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChonkyBird.WinRack.App.Views.Pages;

/// <summary>
/// Display option pairing an <see cref="AuditRoleFilter"/> value with its localized label.
/// </summary>
/// <param name="Value">Audit role filter enum value.</param>
/// <param name="Label">Localized display label.</param>
public sealed record AuditRoleFilterOption(AuditRoleFilter Value, string Label);

/// <summary>
/// Displays headless CLI (<c>winrack.exe</c>) readiness, <c>SKILL.md</c> preview/copy/export controls,
/// <c>L0</c>–<c>L3</c> policy guardrails, and the merged cross-role audit browser.
/// </summary>
public sealed partial class AiCliPage : Page, ISearchablePage, IRefreshablePage
{
    private bool _isSyncingRoleFilter;
    private bool _subscribed;

    /// <summary>
    /// Initializes a new instance of the <see cref="AiCliPage"/> class.
    /// </summary>
    public AiCliPage()
    {
        var services = App.CurrentInstance.Services;
        ViewModel = services.GetRequiredService<AiCliViewModel>();

        var localization = services.GetRequiredService<ILocalizationService>();
        AuditSearchLabel = localization.GetStringOrFallback("AiCli_AuditSearch_AutomationName", "Filter audit log entries");
        AuditRoleFilterLabel = localization.GetStringOrFallback("AiCli_AuditRoleFilter_AutomationName", "Filter audit log by process role");
        RoleFilterOptions =
        [
            new AuditRoleFilterOption(AuditRoleFilter.All, localization.GetStringOrFallback("AiCli_AuditRole_All", "All roles")),
            new AuditRoleFilterOption(AuditRoleFilter.Gui, localization.GetStringOrFallback("AiCli_AuditRole_Gui", "Desktop (GUI)")),
            new AuditRoleFilterOption(AuditRoleFilter.Cli, localization.GetStringOrFallback("AiCli_AuditRole_Cli", "Headless (CLI)")),
            new AuditRoleFilterOption(AuditRoleFilter.Uac, localization.GetStringOrFallback("AiCli_AuditRole_Uac", "Elevation (UAC)")),
        ];

        InitializeComponent();
        SyncRoleFilterSelection();

        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    /// <summary>
    /// Gets the ViewModel backing this page.
    /// </summary>
    public AiCliViewModel ViewModel { get; }

    /// <summary>
    /// Gets the localized audit role filter selector options.
    /// </summary>
    public IReadOnlyList<AuditRoleFilterOption> RoleFilterOptions { get; }

    /// <summary>
    /// Gets accessible label for the audit log search box.
    /// </summary>
    public string AuditSearchLabel { get; }

    /// <summary>
    /// Gets accessible label for the audit process role filter combo box.
    /// </summary>
    public string AuditRoleFilterLabel { get; }

    /// <inheritdoc />
    public void FocusSearchBox()
    {
        AuditSearchBox.Focus(FocusState.Programmatic);
        AuditSearchBox.SelectAll();
    }

    /// <inheritdoc />
    public Task RefreshAsync()
        => ViewModel.LoadCommand.CanExecute(null)
            ? ViewModel.LoadCommand.ExecuteAsync(null)
            : Task.CompletedTask;

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        if (!_subscribed)
        {
            ViewModel.PropertyChanged += OnViewModelPropertyChanged;
            _subscribed = true;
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

        ViewModel.LoadCommand.Cancel();
        ViewModel.ExportSkillCommand.Cancel();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.Equals(e.PropertyName, nameof(AiCliViewModel.SelectedRoleFilter), StringComparison.Ordinal))
        {
            SyncRoleFilterSelection();
        }
    }

    private void OnRoleFilterSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingRoleFilter)
        {
            return;
        }

        if (RoleFilterComboBox.SelectedItem is AuditRoleFilterOption option &&
            ViewModel.SelectedRoleFilter != option.Value)
        {
            ViewModel.SelectedRoleFilter = option.Value;
        }
    }

    private void SyncRoleFilterSelection()
    {
        _isSyncingRoleFilter = true;
        try
        {
            RoleFilterComboBox.SelectedItem = RoleFilterOptions.FirstOrDefault(o => o.Value == ViewModel.SelectedRoleFilter)
                ?? RoleFilterOptions[0];
        }
        finally
        {
            _isSyncingRoleFilter = false;
        }
    }
}
