using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Redlight.Client;

namespace RedlightShell;

public sealed partial class RedlightApp : Application
{
    private RedlightWindow? window;
    private TrayPopup? popup;
    private Mutex? instance;
    private readonly List<EventWaitHandle> signals = [];
    private readonly List<RegisteredWaitHandle> listeners = [];

    public RedlightApp()
    {
        UnhandledException += (_, e) => LogFailure(e.Exception);
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try { OpenPanel(); }
        catch (Exception error)
        {
            LogFailure(error);
            throw;
        }
    }

    private static void LogFailure(Exception error)
    {
        // Windows may report only the WinRT HRESULT for an unpackaged startup failure.
        try
        {
            var directory = ProductProfile.SettingsDirectory;
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "shell-error.log"), error.ToString());
        }
        catch (Exception logError) when (logError is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            System.Diagnostics.Trace.TraceError(error.ToString());
        }
    }

    private void OpenPanel()
    {
        var arguments = Environment.GetCommandLineArgs().Skip(1).ToArray();
        var argument = new[] { "--settings", "--tray-toggle", "--tray" }.FirstOrDefault(arguments.Contains);
        var action = argument switch
        {
            "--settings" => LaunchAction.Settings,
            "--tray" => LaunchAction.Tray,
            "--tray-toggle" => LaunchAction.TrayToggle,
            _ => LaunchAction.Open
        };
        var scope = ShellActivation.Scope;
        // Open the events before electing a primary instance. A request arriving
        // while the first window is still starting is retained by its event.
        foreach (var name in new[] { scope + ".Open", scope + ".Settings", scope + ".Tray", RedlightClient.ShellExitEventName, scope + ".TrayToggle" })
            signals.Add(new EventWaitHandle(false, EventResetMode.AutoReset, name));

        instance = new Mutex(false, scope + ".Instance", out var first);
        if (!first)
        {
            if (!ShellActivation.TryActivate(argument))
                signals[(int)action].Set();
            ReleaseHandles();
            Exit();
            return;
        }

        window = new RedlightWindow(new RedlightClient());
        popup = new TrayPopup(window);
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        ShellActivation.IdentifyWindow(hwnd);
        var icon = Path.Combine(AppContext.BaseDirectory, "Redlight.ico");
        if (File.Exists(icon)) window.AppWindow.SetIcon(icon);
        window.Closed += (_, _) =>
        {
            popup?.Dispose();
            popup = null;
            ShellActivation.ForgetWindow(hwnd);
            window = null;
            ReleaseHandles();
        };
        var queue = DispatcherQueue.GetForCurrentThread();
        foreach (var request in Enum.GetValues<LaunchAction>())
        {
            listeners.Add(ThreadPool.RegisterWaitForSingleObject(signals[(int)request],
                (_, _) => queue.TryEnqueue(() => ActivateWindow(request)), null, Timeout.Infinite, false));
        }
        ActivateWindow(action);
    }

    private enum LaunchAction { Open, Settings, Tray, Exit, TrayToggle }

    private void ActivateWindow(LaunchAction action)
    {
        if (window is null || popup is null) return;
        if (action == LaunchAction.Exit)
        {
            window.Close();
            return;
        }

        if (action == LaunchAction.TrayToggle && popup.IsOpen)
        {
            popup.Hide();
            return;
        }

        if (action == LaunchAction.Settings)
            window.OpenSettings();
        else if (!popup.IsOpen)
            window.ReturnToControls();
        popup.Show();
    }

    private void ReleaseHandles()
    {
        foreach (var listener in listeners) listener.Unregister(null);
        foreach (var signal in signals) signal.Dispose();
        instance?.Dispose();
    }
}
