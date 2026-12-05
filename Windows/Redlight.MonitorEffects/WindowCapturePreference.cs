using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Redlight.MonitorEffects;

public static class WindowCapturePreference
{
    public static string? Apply(nint window, bool exclude)
    {
        if (exclude && !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            return "Capture exclusion requires Windows 10 version 2004 or later.";

        uint affinity = exclude ? 0x11u : 0u;
        if (!NativeMethods.SetWindowDisplayAffinity(window, affinity) ||
            !NativeMethods.GetWindowDisplayAffinity(window, out uint actual))
            return "Windows could not confirm the filter's capture preference. " +
                new Win32Exception(Marshal.GetLastWin32Error()).Message;
        return actual == affinity ? null : "Windows did not apply the filter's capture preference.";
    }
}
