using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChonkyBird.WinRack.App.Views.Controls;

/// <summary>
/// Shared PowerShell <c>$PROFILE</c> and multi-shell snippet preview section used across Terminal Tools and SDK Settings,
/// unifying path/status badges, monospace snippet rendering (<see cref="CodePreviewBox"/>), read-only shell notes,
/// and page-specific option and action slots.
/// </summary>
public sealed partial class ProfileIntegrationSection : UserControl
{
    /// <summary>
    /// Identifies the <see cref="IsPowerShellSelected"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty IsPowerShellSelectedProperty =
        DependencyProperty.Register(
            nameof(IsPowerShellSelected),
            typeof(bool),
            typeof(ProfileIntegrationSection),
            new PropertyMetadata(true));

    /// <summary>
    /// Identifies the <see cref="HasManagedBlock"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty HasManagedBlockProperty =
        DependencyProperty.Register(
            nameof(HasManagedBlock),
            typeof(bool),
            typeof(ProfileIntegrationSection),
            new PropertyMetadata(false));

    /// <summary>
    /// Identifies the <see cref="ProfilePathDisplay"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty ProfilePathDisplayProperty =
        DependencyProperty.Register(
            nameof(ProfilePathDisplay),
            typeof(string),
            typeof(ProfileIntegrationSection),
            new PropertyMetadata(string.Empty));

    /// <summary>
    /// Identifies the <see cref="ManagedBlockBadgeText"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty ManagedBlockBadgeTextProperty =
        DependencyProperty.Register(
            nameof(ManagedBlockBadgeText),
            typeof(string),
            typeof(ProfileIntegrationSection),
            new PropertyMetadata(string.Empty));

    /// <summary>
    /// Identifies the <see cref="ExecutionPolicyBadgeText"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty ExecutionPolicyBadgeTextProperty =
        DependencyProperty.Register(
            nameof(ExecutionPolicyBadgeText),
            typeof(string),
            typeof(ProfileIntegrationSection),
            new PropertyMetadata(string.Empty));

    /// <summary>
    /// Identifies the <see cref="SnippetPreview"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty SnippetPreviewProperty =
        DependencyProperty.Register(
            nameof(SnippetPreview),
            typeof(string),
            typeof(ProfileIntegrationSection),
            new PropertyMetadata(string.Empty));

    /// <summary>
    /// Identifies the <see cref="NonPowerShellNotes"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty NonPowerShellNotesProperty =
        DependencyProperty.Register(
            nameof(NonPowerShellNotes),
            typeof(string),
            typeof(ProfileIntegrationSection),
            new PropertyMetadata(string.Empty));

    /// <summary>
    /// Identifies the <see cref="OptionsContent"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty OptionsContentProperty =
        DependencyProperty.Register(
            nameof(OptionsContent),
            typeof(object),
            typeof(ProfileIntegrationSection),
            new PropertyMetadata(null));

    /// <summary>
    /// Identifies the <see cref="ActionsContent"/> dependency property.
    /// </summary>
    public static readonly DependencyProperty ActionsContentProperty =
        DependencyProperty.Register(
            nameof(ActionsContent),
            typeof(object),
            typeof(ProfileIntegrationSection),
            new PropertyMetadata(null));

    /// <summary>
    /// Initializes a new instance of the <see cref="ProfileIntegrationSection"/> class.
    /// </summary>
    public ProfileIntegrationSection()
    {
        InitializeComponent();
    }

    /// <summary>
    /// Gets or sets a value indicating whether the active shell tab targets PowerShell <c>$PROFILE</c>.
    /// </summary>
    public bool IsPowerShellSelected
    {
        get => (bool)GetValue(IsPowerShellSelectedProperty);
        set => SetValue(IsPowerShellSelectedProperty, value);
    }

    /// <summary>
    /// Gets or sets a value indicating whether WinRack's fenced block is currently active in <c>$PROFILE</c>.
    /// </summary>
    public bool HasManagedBlock
    {
        get => (bool)GetValue(HasManagedBlockProperty);
        set => SetValue(HasManagedBlockProperty, value);
    }

    /// <summary>
    /// Gets or sets the resolved local PowerShell <c>$PROFILE</c> display path.
    /// </summary>
    public string ProfilePathDisplay
    {
        get => (string)GetValue(ProfilePathDisplayProperty);
        set => SetValue(ProfilePathDisplayProperty, value);
    }

    /// <summary>
    /// Gets or sets the localized status badge text describing WinRack's managed block state.
    /// </summary>
    public string ManagedBlockBadgeText
    {
        get => (string)GetValue(ManagedBlockBadgeTextProperty);
        set => SetValue(ManagedBlockBadgeTextProperty, value);
    }

    /// <summary>
    /// Gets or sets the localized PowerShell execution policy badge text.
    /// </summary>
    public string ExecutionPolicyBadgeText
    {
        get => (string)GetValue(ExecutionPolicyBadgeTextProperty);
        set => SetValue(ExecutionPolicyBadgeTextProperty, value);
    }

    /// <summary>
    /// Gets or sets the monospace snippet displayed inside the preview box.
    /// </summary>
    public string SnippetPreview
    {
        get => (string)GetValue(SnippetPreviewProperty);
        set => SetValue(SnippetPreviewProperty, value);
    }

    /// <summary>
    /// Gets or sets optional read-only guidance shown for non-PowerShell shells.
    /// </summary>
    public string NonPowerShellNotes
    {
        get => (string)GetValue(NonPowerShellNotesProperty);
        set => SetValue(NonPowerShellNotesProperty, value);
    }

    /// <summary>
    /// Gets or sets optional page-specific option controls rendered above the code preview.
    /// </summary>
    public object? OptionsContent
    {
        get => GetValue(OptionsContentProperty);
        set => SetValue(OptionsContentProperty, value);
    }

    /// <summary>
    /// Gets or sets page-owned action buttons rendered below the snippet preview.
    /// </summary>
    public object? ActionsContent
    {
        get => GetValue(ActionsContentProperty);
        set => SetValue(ActionsContentProperty, value);
    }
}
