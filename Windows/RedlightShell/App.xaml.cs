using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Redlight.Client;

namespace RedlightShell;

public sealed partial class RedlightApp : Application
{
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    private RedlightWindow? window;
    private TrayPopup? popup;
    private Mutex? instance;
    private Process? watchedHost;
    private readonly List<EventWaitHandle> signals = [];
    private readonly List<RegisteredWaitHandle> listeners = [];

    public RedlightApp()
    {
        int identityResult = SetCurrentProcessExplicitAppUserModelID("Cinesomatic.Redlight");
        if (identityResult < 0)
            Trace.TraceWarning("Could not set the Redlight AppUserModelID (HRESULT 0x{0:X8}).", identityResult);
        UnhandledException += (_, e) => LogFailure(e.Exception);
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        PopupTiming.Log.Milestone("ShellLaunched");
        try { OpenPanel(); }
        catch (Exception error)
        {
            LogFailure(error);
            throw;
        }
    }

    internal static void LogFailure(Exception error)
    {
        // Windows may report only the WinRT HRESULT for an unpackaged startup failure.
        try
        {
            var directory = ProductProfile.SettingsDirectory;
            Directory.CreateDirectory(directory);
            const int maximumLength = 16 * 1024;
            var detail = error.ToString();
            File.WriteAllText(Path.Combine(directory, "shell-error.log"),
                detail.Length <= maximumLength ? detail : detail[..maximumLength]);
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
        window.ExitRequested += popup.Close;
        window.HostIdentified += popup.OnHostIdentified;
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
        window.HostIdentified += pid => WatchHost(pid, queue);
        foreach (var request in Enum.GetValues<LaunchAction>())
        {
            listeners.Add(ThreadPool.RegisterWaitForSingleObject(signals[(int)request],
                (_, _) => queue.TryEnqueue(() => ActivateWindow(request)), null, Timeout.Infinite, false));
        }
        ActivateWindow(action);
    }

    private void WatchHost(int pid, DispatcherQueue queue)
    {
        if (watchedHost?.Id == pid)
            return;

        Process? process = null;
        try
        {
            process = Process.GetProcessById(pid);
            if (!string.Equals(process.ProcessName, Path.GetFileNameWithoutExtension(RedlightClient.HostExecutable),
                    StringComparison.OrdinalIgnoreCase))
                return;
            Process host = process;
            host.Exited += (_, _) => queue.TryEnqueue(() =>
            {
                if (ReferenceEquals(watchedHost, host))
                    window?.HostExited();
            });
            host.EnableRaisingEvents = true;
            watchedHost?.Dispose();
            watchedHost = host;
            process = null;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception)
        {
            Trace.TraceWarning(error.Message);
        }
        finally { process?.Dispose(); }
    }

    private enum LaunchAction { Open, Settings, Tray, Exit, TrayToggle }

    private void ActivateWindow(LaunchAction action)
    {
        if (window is null || popup is null) return;
        if (action == LaunchAction.Exit)
        {
            popup.Close();
            return;
        }

        if (action == LaunchAction.TrayToggle && popup.IsOpen)
        {
            popup.Hide();
            return;
        }

        if (action == LaunchAction.Settings)
            window.OpenSettings();
        popup.Show();
    }

    private void ReleaseHandles()
    {
        watchedHost?.Dispose();
        watchedHost = null;
        foreach (var listener in listeners) listener.Unregister(null);
        foreach (var signal in signals) signal.Dispose();
        instance?.Dispose();
    }
}
