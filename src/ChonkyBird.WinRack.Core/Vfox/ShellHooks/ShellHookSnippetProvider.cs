using System.Globalization;
using ChonkyBird.WinRack.Core.Foundation.Localization;
using ChonkyBird.WinRack.Core.Vfox.Models;

namespace ChonkyBird.WinRack.Core.Vfox.ShellHooks;

/// <summary>
/// Provides strictly read-only <c>vfox activate</c> shell profile snippets for copy-paste setup.
/// WinRack never modifies <c>$PROFILE</c>, <c>~/.bashrc</c>, or CMD <c>AutoRun</c>.
/// </summary>
public sealed class ShellHookSnippetProvider
{
    private sealed record SnippetDescriptor(
        ShellHookKind Kind,
        string ShellDisplayName,
        bool SupportsNativeHook,
        string? SnippetCommand,
        string NotesResourceKey);

    private readonly IReadOnlyList<SnippetDescriptor> _descriptors =
    [
        new(
            ShellHookKind.PowerShell,
            "PowerShell (5.1 / 7+)",
            SupportsNativeHook: true,
            SnippetCommand: "Invoke-Expression \"$(vfox activate pwsh)\"",
            NotesResourceKey: "Vfox_ShellHook_PowerShell_Notes"),
        new(
            ShellHookKind.GitBash,
            "Git Bash / MSYS2",
            SupportsNativeHook: true,
            SnippetCommand: "eval \"$(vfox activate bash)\"",
            NotesResourceKey: "Vfox_ShellHook_GitBash_Notes"),
        new(
            ShellHookKind.Nushell,
            "Nushell (nu)",
            SupportsNativeHook: true,
            SnippetCommand: "vfox activate nu | save -f ~/.cache/vfox.nu\nsource ~/.cache/vfox.nu",
            NotesResourceKey: "Vfox_ShellHook_Nushell_Notes"),
        new(
            ShellHookKind.CmdClink,
            "CMD + Clink",
            SupportsNativeHook: true,
            SnippetCommand: "load(io.popen(\"vfox activate clink\"):read(\"*a\"))()",
            NotesResourceKey: "Vfox_ShellHook_CmdClink_Notes"),
        new(
            ShellHookKind.Cmd,
            "Command Prompt (cmd.exe)",
            SupportsNativeHook: false,
            SnippetCommand: null,
            NotesResourceKey: "Vfox_ShellHook_Cmd_Notes"),
    ];

    /// <summary>
    /// Returns all shell hook guidance entries ordered for desktop display, localized for <paramref name="culture"/>.
    /// </summary>
    /// <param name="culture">Optional UI culture override; defaults to <see cref="CultureInfo.CurrentUICulture"/>.</param>
    /// <returns>Read-only collection of <see cref="ShellHookSnippet"/>.</returns>
    public IReadOnlyList<ShellHookSnippet> GetSnippets(CultureInfo? culture = null)
        => _descriptors.Select(descriptor => ToSnippet(descriptor, culture)).ToArray();

    /// <summary>
    /// Returns the shell hook snippet for the requested <paramref name="kind"/>, localized for <paramref name="culture"/>.
    /// </summary>
    /// <param name="kind">Target shell family.</param>
    /// <param name="culture">Optional UI culture override; defaults to <see cref="CultureInfo.CurrentUICulture"/>.</param>
    /// <returns>The matching <see cref="ShellHookSnippet"/>.</returns>
    public ShellHookSnippet GetSnippet(ShellHookKind kind, CultureInfo? culture = null)
        => ToSnippet(_descriptors.First(descriptor => descriptor.Kind == kind), culture);

    private static ShellHookSnippet ToSnippet(SnippetDescriptor descriptor, CultureInfo? culture)
        => new(
            descriptor.Kind,
            descriptor.ShellDisplayName,
            descriptor.SupportsNativeHook,
            descriptor.SnippetCommand,
            CoreErrorMessageProvider.GetString(descriptor.NotesResourceKey, culture));
}
