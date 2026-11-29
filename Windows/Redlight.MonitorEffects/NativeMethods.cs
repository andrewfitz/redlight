using System.Runtime.InteropServices;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace Redlight.MonitorEffects;

internal static class NativeMethods
{
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate nint WindowProcedure(nint window, uint message, nuint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Rect(int Left, int Top, int Right, int Bottom)
    {
        internal int Width => Right - Left;
        internal int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct WindowClass
    {
        internal uint Style;
        internal WindowProcedure Procedure;
        internal int ClassExtra, WindowExtra;
        internal nint Instance, Icon, Cursor, Background;
        internal string? Menu;
        internal string Name;
    }

    [DllImport("kernel32.dll")]
    internal static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll")]
    internal static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW")]
    internal static extern nint GetModuleHandle(nint name);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool IsWow64Process2(nint process, out ushort processMachine, out ushort nativeMachine);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

    [DllImport("kernel32.dll")]
    internal static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("user32.dll")]
    internal static extern nint GetThreadDesktop(uint threadId);

    [DllImport("user32.dll", EntryPoint = "GetUserObjectInformationW", SetLastError = true)]
    internal static extern bool GetUserObjectInformation(nint handle, uint index, out int information, uint bytes,
        out uint needed);

    [DllImport("user32.dll", EntryPoint = "RegisterClassW", SetLastError = true)]
    internal static extern ushort RegisterClass(in WindowClass registration);

    [DllImport("user32.dll", EntryPoint = "UnregisterClassW", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern bool UnregisterClass(string name, nint instance);

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern nint CreateWindowEx(uint extendedStyle, string className, string title, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameters);

    [DllImport("user32.dll", EntryPoint = "DefWindowProcW")]
    internal static extern nint DefWindowProc(nint window, uint message, nuint wParam, nint lParam);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool DestroyWindow(nint window);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern nuint SetTimer(nint window, nuint id, uint interval, nint callback);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool KillTimer(nint window, nuint id);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool InvalidateRect(nint window, nint update, bool erase);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool SetLayeredWindowAttributes(nint window, uint color, byte alpha, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool SetWindowDisplayAffinity(nint window, uint affinity);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool GetWindowDisplayAffinity(nint window, out uint affinity);

    [DllImport("user32.dll")]
    internal static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    internal static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll")]
    internal static extern bool IsIconic(nint window);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool GetWindowRect(nint window, out Rect bounds);

    [DllImport("dwmapi.dll")]
    internal static extern int DwmGetWindowAttribute(nint window, uint attribute, out uint value, uint size);

    [DllImport("Magnification.dll", SetLastError = true)]
    internal static extern bool MagInitialize();

    [DllImport("Magnification.dll", SetLastError = true)]
    internal static extern bool MagUninitialize();

    [DllImport("Magnification.dll", SetLastError = true)]
    internal static extern unsafe bool MagSetWindowTransform(nint window, float* coefficients);

    [DllImport("Magnification.dll", SetLastError = true)]
    internal static extern bool MagSetWindowSource(nint window, Rect source);

    [DllImport("Magnification.dll", SetLastError = true)]
    internal static extern unsafe bool MagSetWindowFilterList(nint window, uint mode, int count, nint* windows);

    [DllImport("Magnification.dll", SetLastError = true)]
    internal static extern unsafe bool MagSetColorEffect(nint window, float* coefficients);
}
