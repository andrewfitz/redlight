using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Redlight.Client;

[SupportedOSPlatform("windows")]
public static class ShellActivation
{
    public static string Scope => @"Local\Redlight.Shell." + ProductProfile.InstanceScope;
    private static string WindowProperty => "Redlight.Shell." + ProductProfile.InstanceScope;

    private static string TrayProperty => WindowProperty + ".TrayIcon";

    public static void IdentifyTrayWindow(nint hwnd, uint iconId) => SetPropW(hwnd, TrayProperty, (nint)iconId);

    public static void ForgetTrayWindow(nint hwnd) => RemovePropW(hwnd, TrayProperty);

    public static (int Left, int Top, int Right, int Bottom)? GetTrayIconBounds()
    {
        var (host, iconId) = FindWindow(TrayProperty, RedlightClient.HostExecutable);
        if (host == 0)
            return null;

        var icon = new NotifyIconIdentifier
        {
            Size = (uint)Marshal.SizeOf<NotifyIconIdentifier>(),
            Window = host,
            Id = (uint)iconId
        };
        if (Shell_NotifyIconGetRect(ref icon, out var bounds) < 0 ||
            bounds.Right <= bounds.Left || bounds.Bottom <= bounds.Top)
            return null;
        return (bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
    }

    private static readonly Lazy<uint> PopupVisibilityMessage =
        new(() => RegisterWindowMessageW("Redlight.Shell.PopupVisibility"));

    public static bool ReportPopupVisibility(nint hwnd, bool visible)
    {
        var (host, _) = FindWindow(TrayProperty, RedlightClient.HostExecutable);
        var message = PopupVisibilityMessage.Value;
        return host != 0 && message != 0 && PostMessageW(host, message, hwnd, visible ? 1 : 0);
    }

    // This session/profile can have several Redlight processes, but only one panel HWND.
    public static void IdentifyWindow(nint hwnd) => SetPropW(hwnd, WindowProperty, 1);

    public static void ForgetWindow(nint hwnd) => RemovePropW(hwnd, WindowProperty);

    public static bool TryActivate(string? argument)
    {
        var suffix = argument switch
        {
            "--settings" => ".Settings",
            "--tray" => ".Tray",
            "--tray-toggle" => ".TrayToggle",
            _ => ".Open"
        };
        if (!EventWaitHandle.TryOpenExisting(Scope + suffix, out var signal))
            return false;
        using (signal)
        {
            var (panel, _) = FindWindow(WindowProperty, "RedlightShell.exe");
            if (panel == 0)
                return false;

            GetWindowThreadProcessId(panel, out var panelProcess);
            // Windows foreground activation permission can belong to the tray
            // callback or the second launcher rather than to the existing panel.
            AllowSetForegroundWindow(panelProcess);
            PopupTiming.Log.Milestone("ActivationSignal");
            return signal.Set();
        }
    }

    private static (nint Hwnd, nint Property) FindWindow(string property, string executable)
    {
        (nint, nint) result = default;
        var image = Path.Combine(AppContext.BaseDirectory, executable);
        EnumWindows((hwnd, _) =>
        {
            var value = GetPropW(hwnd, property);
            if (value == 0)
                return true;
            GetWindowThreadProcessId(hwnd, out var process);
            if (!WindowsPipeAccess.HasImagePath(process, image))
                return true;
            result = (hwnd, value);
            return false;
        }, 0);
        return result;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NotifyIconIdentifier
    {
        public uint Size;
        public nint Window;
        public uint Id;
        public Guid Guid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("shell32.dll")]
    private static extern int Shell_NotifyIconGetRect(ref NotifyIconIdentifier icon, out Rect bounds);

    private delegate bool WindowCallback(nint hwnd, nint data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, nint data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool SetPropW(nint hwnd, string name, nint value);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetPropW(nint hwnd, string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint RemovePropW(nint hwnd, string name);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint process);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint RegisterWindowMessageW(string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool PostMessageW(nint hwnd, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(uint process);
}
