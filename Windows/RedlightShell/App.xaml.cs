using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Redlight.Client;
using Windows.Graphics;

namespace RedlightShell;

public sealed partial class RedlightApp : Application
{
    private RedlightWindow? window;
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
        var action = arguments.Contains("--settings") ? LaunchAction.Settings :
            arguments.Contains("--tray") ? LaunchAction.Tray : LaunchAction.Open;
        var scope = ShellActivation.Scope;
        // Open the events before electing a primary instance. A request arriving
        // while the first window is still starting is retained by its event.
        foreach (var name in new[] { scope + ".Open", scope + ".Settings", scope + ".Tray", RedlightClient.ShellExitEventName })
            signals.Add(new EventWaitHandle(false, EventResetMode.AutoReset, name));

        instance = new Mutex(false, scope + ".Instance", out var first);
        if (!first)
        {
            if (!ShellActivation.TryActivate(action == LaunchAction.Tray ? "--tray" :
                    action == LaunchAction.Settings ? "--settings" : null))
                signals[(int)action].Set();
            ReleaseHandles();
            Exit();
            return;
        }

        window = new RedlightWindow(new RedlightClient());
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        ShellActivation.IdentifyWindow(hwnd);
        var icon = Path.Combine(AppContext.BaseDirectory, "Redlight.ico");
        if (File.Exists(icon)) window.AppWindow.SetIcon(icon);
        window.Closed += (_, _) =>
        {
            ShellActivation.ForgetWindow(hwnd);
            window = null;
            ReleaseHandles();
        };
        if (action == LaunchAction.Tray && window.Content is FrameworkElement content)
        {
            // The panel selects its DPI-scaled size when its content loads.
            void AfterSizeKnown(object sender, RoutedEventArgs e)
            {
                content.Loaded -= AfterSizeKnown;
                if (window is not null) PositionAtTray(window);
            }
            content.Loaded += AfterSizeKnown;
        }
        var queue = DispatcherQueue.GetForCurrentThread();
        foreach (var request in Enum.GetValues<LaunchAction>())
        {
            listeners.Add(ThreadPool.RegisterWaitForSingleObject(signals[(int)request],
                (_, _) => queue.TryEnqueue(() => ActivateWindow(request)), null, Timeout.Infinite, false));
        }
        ActivateWindow(action);
    }

    private enum LaunchAction { Open, Settings, Tray, Exit }

    private void ActivateWindow(LaunchAction action)
    {
        if (window is null) return;
        if (action == LaunchAction.Exit)
        {
            window.Close();
            return;
        }

        if (action == LaunchAction.Settings) window.OpenSettings();
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        if (IsIconic(hwnd)) ShowWindow(hwnd, 9); // SW_RESTORE
        if (action == LaunchAction.Tray) PositionAtTray(window);
        window.Activate();
        SetForegroundWindow(hwnd);
    }

    private static void PositionAtTray(RedlightWindow panel)
    {
        if (!GetCursorPos(out var cursor)) return;
        var work = DisplayArea.GetFromPoint(new PointInt32(cursor.X, cursor.Y), DisplayAreaFallback.Nearest).WorkArea;
        var size = panel.AppWindow.Size;
        panel.AppWindow.Move(new PointInt32(
            Math.Clamp(cursor.X - size.Width / 2, work.X, Math.Max(work.X, work.X + work.Width - size.Width)),
            Math.Clamp(cursor.Y - size.Height, work.Y, Math.Max(work.Y, work.Y + work.Height - size.Height))));
    }

    private void ReleaseHandles()
    {
        foreach (var listener in listeners) listener.Unregister(null);
        foreach (var signal in signals) signal.Dispose();
        instance?.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorPoint { public int X, Y; }

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out CursorPoint point);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int command);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
}
