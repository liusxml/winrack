using ChonkyBird.WinRack.Core.Foundation.Elevation;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using WinRT;

namespace ChonkyBird.WinRack.App;

/// <summary>
/// Entry point for the WinRack desktop application and elevated UAC worker host.
/// </summary>
public static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (ElevationHelper.IsElevatedWorkerInvocation(args))
        {
            return ElevationHelper.RunElevatedWorkerHost(args);
        }

        ComWrappersSupport.InitializeComWrappers();
        Application.Start(static _ =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            var app = new App();
            GC.KeepAlive(app);
        });

        return 0;
    }
}
