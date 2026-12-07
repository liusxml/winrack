using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using WinRT;

namespace ChonkyBird.WinRack.App;

/// <summary>
/// Entry point for the WinRack desktop application.
/// </summary>
public static class Program
{
    [STAThread]
    private static void Main()
    {
        ComWrappersSupport.InitializeComWrappers();
        Application.Start(static _ =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            var app = new App();
            GC.KeepAlive(app);
        });
    }
}
