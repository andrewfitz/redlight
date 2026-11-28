using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Redlight.Client;

[SupportedOSPlatform("windows")]
public static class ShellActivation
{
    public static string Scope => @"Local\Redlight.Shell." + ProductProfile.InstanceScope;
    private static string WindowProperty => "Redlight.Shell." + ProductProfile.InstanceScope;

    // This session/profile can have several Redlight processes, but only one panel HWND.
    public static void IdentifyWindow(nint hwnd) => SetPropW(hwnd, WindowProperty, 1);

    public static void ForgetWindow(nint hwnd) => RemovePropW(hwnd, WindowProperty);

    public static bool TryActivate(string? argument)
    {
        var suffix = argument switch { "--settings" => ".Settings", "--tray" => ".Tray", _ => ".Open" };
        if (!EventWaitHandle.TryOpenExisting(Scope + suffix, out var signal))
            return false;
        using (signal)
        {
            uint panelProcess = 0;
            string property = WindowProperty;
            EnumWindows((hwnd, _) =>
            {
                if (GetPropW(hwnd, property) != 1)
                    return true;

                GetWindowThreadProcessId(hwnd, out panelProcess);
                return false;
            }, 0);
            if (panelProcess == 0 || !WindowsPipeAccess.HasImagePath(panelProcess,
                    Path.Combine(AppContext.BaseDirectory, "RedlightShell.exe")))
                return false;

            // Windows foreground activation permission can belong to the tray
            // callback or the second launcher rather than to the existing panel.
            AllowSetForegroundWindow(panelProcess);
            return signal.Set();
        }
    }

    private delegate bool WindowCallback(nint hwnd, nint data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, nint data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool SetPropW(nint hwnd, string name, nint value);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetPropW(nint hwnd, string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint RemovePropW(nint hwnd, string name);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint process);
    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(uint process);
}
