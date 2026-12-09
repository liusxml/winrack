using ChonkyBird.WinRack.Core.Vfox.Models;

namespace ChonkyBird.WinRack.Core.Vfox.ShellHooks;

/// <summary>
/// Provides strictly read-only <c>vfox activate</c> shell profile snippets for copy-paste setup.
/// WinRack never modifies <c>$PROFILE</c>, <c>~/.bashrc</c>, or CMD <c>AutoRun</c>.
/// </summary>
public sealed class ShellHookSnippetProvider
{
    private readonly IReadOnlyList<ShellHookSnippet> _snippets = CreateSnippets();

    /// <summary>
    /// Returns all shell hook guidance entries ordered for desktop display.
    /// </summary>
    /// <returns>Read-only collection of <see cref="ShellHookSnippet"/>.</returns>
    public IReadOnlyList<ShellHookSnippet> GetSnippets() => _snippets;

    /// <summary>
    /// Returns the shell hook snippet for the requested <paramref name="kind"/>.
    /// </summary>
    /// <param name="kind">Target shell family.</param>
    /// <returns>The matching <see cref="ShellHookSnippet"/>.</returns>
    public ShellHookSnippet GetSnippet(ShellHookKind kind)
        => _snippets.First(snippet => snippet.Kind == kind);

    private static IReadOnlyList<ShellHookSnippet> CreateSnippets()
        =>
        [
            new(
                ShellHookKind.PowerShell,
                "PowerShell (5.1 / 7+)",
                SupportsNativeHook: true,
                SnippetCommand: "Invoke-Expression \"$(vfox activate pwsh)\"",
                Notes: "Add to $PROFILE for automatic project-level .vfox.toml directory switching."),
            new(
                ShellHookKind.GitBash,
                "Git Bash / MSYS2",
                SupportsNativeHook: true,
                SnippetCommand: "eval \"$(vfox activate bash)\"",
                Notes: "Add to ~/.bashrc for automatic project-level .vfox.toml directory switching."),
            new(
                ShellHookKind.Cmd,
                "Command Prompt (cmd.exe)",
                SupportsNativeHook: false,
                SnippetCommand: null,
                Notes: "cmd.exe has no native shell hook; rely on global mode (vfox use -g) and open a new CMD session after WM_SETTINGCHANGE."),
        ];
}
