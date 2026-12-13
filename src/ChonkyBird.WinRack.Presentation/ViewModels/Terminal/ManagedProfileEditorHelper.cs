using ChonkyBird.WinRack.Core.Foundation.Paths;
using ChonkyBird.WinRack.Core.Orchestration.Terminal;
using ChonkyBird.WinRack.Presentation.Localization;
using ChonkyBird.WinRack.Presentation.Services;
using ChonkyBird.WinRack.Presentation.ViewModels.Shell;

namespace ChonkyBird.WinRack.Presentation.ViewModels.Terminal;

internal static class ManagedProfileEditorHelper
{
    public static string DescribeComponents(ProfileSnippetSelection selection, string separator = " → ")
    {
        var names = new List<string>(4);
        if (selection.IncludePsReadLine)
        {
            names.Add("PSReadLine");
        }

        if (selection.IncludeStarship)
        {
            names.Add("Starship");
        }

        if (selection.IncludeVfox)
        {
            names.Add("vfox");
        }

        if (selection.IncludeZoxide)
        {
            names.Add("zoxide");
        }

        return string.Join(separator, names);
    }

    public static bool HasAnySelection(ProfileSnippetSelection selection)
        => selection.IncludePsReadLine ||
           selection.IncludeStarship ||
           selection.IncludeVfox ||
           selection.IncludeZoxide;

    public static ProfileSnippetSelection MergeWrittenSelection(
        ProfileSnippetSelection? existing,
        ProfileSnippetSelection added)
        => existing is null
            ? added
            : new ProfileSnippetSelection(
                IncludePsReadLine: existing.IncludePsReadLine || added.IncludePsReadLine,
                IncludeStarship: existing.IncludeStarship || added.IncludeStarship,
                IncludeVfox: existing.IncludeVfox || added.IncludeVfox,
                IncludeZoxide: existing.IncludeZoxide || added.IncludeZoxide);

    public static string FormatExecutionPolicyBadge(PowerShellExecutionPolicyStatus status, ILocalizationService loc)
        => status switch
        {
            PowerShellExecutionPolicyStatus.AlreadyReady => loc.GetStringOrFallback("Terminal_ExecPolicy_Ready", "Execution policy: Ready"),
            PowerShellExecutionPolicyStatus.UpdatedCurrentUser => loc.GetStringOrFallback("Terminal_ExecPolicy_Updated", "Execution policy: RemoteSigned (CurrentUser)"),
            PowerShellExecutionPolicyStatus.LockedByGroupPolicy => loc.GetStringOrFallback("Terminal_ExecPolicy_GpoLocked", "Execution policy: Restricted by Group Policy"),
            _ => loc.GetStringOrFallback("Terminal_ExecPolicy_Pending", "Execution policy: RemoteSigned (CurrentUser, no admin required)"),
        };

    public static string ResolveProfilePathDisplay(string? profilePath, ILocalizationService loc)
        => profilePath ?? loc.GetStringOrFallback(
            "Terminal_Profile_PathUnavailable",
            "Unable to resolve local PowerShell $PROFILE path");

    public static string ResolveOtherShellNotes(ILocalizationService loc)
        => loc.GetStringOrFallback(
            "Terminal_Profile_OtherShellNotes",
            "Read-only snippet for manual copy. WinRack never modifies Git Bash, Nushell, or CMD profile files automatically.");

    public static void RevealProfileOrParentDirectory(
        IShellLauncher? shellLauncher,
        bool profilePathResolved,
        string? profilePathDisplay)
    {
        if (shellLauncher is null ||
            !profilePathResolved ||
            !LocalPathGuard.TryNormalizeLocalPath(profilePathDisplay, out var safeProfilePath))
        {
            return;
        }

        if (File.Exists(safeProfilePath))
        {
            shellLauncher.RevealInExplorer(safeProfilePath);
            return;
        }

        var parentDir = Path.GetDirectoryName(safeProfilePath);
        if (!string.IsNullOrWhiteSpace(parentDir) && Directory.Exists(parentDir))
        {
            shellLauncher.RevealInExplorer(parentDir);
        }
    }

    public static string BuildMicrosoftStoreUrl(string productId)
        => new UriBuilder(Uri.UriSchemeHttps, "apps.microsoft.com", -1, $"/detail/{productId}").Uri.AbsoluteUri;

    public static async Task ExecuteTrackedWriteAsync(
        IUiDispatcher uiDispatcher,
        TaskDrawerViewModel? taskDrawer,
        Func<bool> isDisposed,
        Action<bool> setBusy,
        Action clearBanners,
        Func<CancellationToken, Task> writeAction,
        CancellationToken cancellationToken)
    {
        await uiDispatcher.EnqueueAsync(() =>
        {
            if (isDisposed())
            {
                return;
            }

            setBusy(true);
            clearBanners();
        }).ConfigureAwait(false);

        try
        {
            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var writeScope = taskDrawer?.TrackWriteOperation(writeCts);
            await writeAction(writeCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation triggered cleanly on window close or navigation unload.
        }
        finally
        {
            await uiDispatcher.TryEnqueueIgnoringShutdownAsync(() =>
            {
                if (!isDisposed())
                {
                    setBusy(false);
                }
            }).ConfigureAwait(false);
        }
    }
}
