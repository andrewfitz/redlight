using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace RedlightShell;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(_args =>
        {
            var dispatcher = DispatcherQueue.GetForCurrentThread();
            SynchronizationContext.SetSynchronizationContext(
                new DispatcherQueueSynchronizationContext(dispatcher));
            _ = new RedlightApp();
        });
    }
}

internal sealed class RedlightApp : Application
{
    private Window? window;

    public RedlightApp()
    {
        Resources.MergedDictionaries.Add(new Microsoft.UI.Xaml.Controls.XamlControlsResources());
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        window = new RedlightWindow();
        window.Activate();
    }
}
