using Microsoft.UI.Xaml;

namespace RedlightShell;

public sealed partial class RedlightApp : Application
{
    private Window? window;

    public RedlightApp()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        window = new RedlightWindow();
        window.Activate();
    }
}
