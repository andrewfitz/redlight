using System.Runtime.InteropServices;

namespace Redlight.Output;

internal static class NativeMethods
{
    internal const uint WmPaint = 0x000F;
    internal const uint WmEraseBackground = 0x0014;
    internal const uint WmSettingChange = 0x001A;
    internal const uint WmEndSession = 0x0016;
    internal const uint WmDisplayChange = 0x007E;
    internal const uint WmNcHitTest = 0x0084;
    internal const uint WmMouseActivate = 0x0021;
    internal const uint WmTimer = 0x0113;
    internal const uint WmDeviceChange = 0x0219;
    internal const uint WmPowerBroadcast = 0x0218;
    internal const uint WmDpiChanged = 0x02E0;
    internal const uint WmDwmCompositionChanged = 0x031E;
    internal const uint Dispatch = 0x8001;
    internal const uint RefreshDisplays = 0x8002;
    internal const uint Stop = 0x8003;
    internal const uint ProfilesChanged = 0x8004;
    internal const uint ReconcileOutputs = 0x8005;
    internal const uint Popup = 0x80000000;
    internal const uint OverlayStyle = 0x00080000 | 0x00000020 | 0x00000008 | 0x00000080 | 0x08000000;
    internal const int SmRemoteSession = 0x1000;
    internal const int SmRemoteControl = 0x2001;
    internal const uint NoRedirectionBitmap = 0x00200000;
    internal const uint ShowWithoutActivating = 0x0040 | 0x0010 | 0x0200;
    internal static readonly nint Topmost = -1;

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Rect(int Left, int Top, int Right, int Bottom)
    {
        internal int Width => Right - Left;
        internal int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Message
    {
        internal nint Window;
        internal uint Id;
        internal nuint WParam;
        internal nint LParam;
        internal uint Time;
        internal int X, Y;
        internal uint Private;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct Paint
    {
        internal nint Dc;
        internal int Erase;
        internal Rect UpdateRect;
        internal int Restore, Incremental;
        internal fixed byte Reserved[32];
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct MonitorInfo
    {
        internal uint Size;
        internal Rect Bounds, Work;
        internal uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] internal string Source;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct DisplayDevice
    {
        internal uint Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] internal string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string Description;
        internal uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string Interface;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string RegistryKey;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct WindowClass
    {
        internal uint Style;
        internal WindowProcedure Procedure;
        internal int ClassBytes, WindowBytes;
        internal nint Instance, Icon, Cursor, Brush;
        internal string? Menu, Name;
    }

    internal delegate nint WindowProcedure(nint window, uint message, nuint wParam, nint lParam);
    internal delegate int MonitorProcedure(nint monitor, nint dc, nint bounds, nint data);

    internal delegate void WinEventProcedure(nint hook, uint eventId, nint window, int objectId,
        int childId, uint threadId, uint time);

    [DllImport("user32.dll")]
    internal static extern nint SetWinEventHook(uint first, uint last, nint module, WinEventProcedure callback,
        uint process, uint thread, uint flags);

    [DllImport("user32.dll")]
    internal static extern bool UnhookWinEvent(nint hook);

    [DllImport("user32.dll")]
    internal static extern nint GetWindow(nint window, uint command);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    internal static extern int GetWindowLong(nint window, int index);

    [DllImport("user32.dll")]
    internal static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll")]
    internal static extern bool GetWindowRect(nint window, out Rect rect);

    [DllImport("dwmapi.dll")]
    internal static extern int DwmGetWindowAttribute(nint window, uint attribute, out int value, int size);

    [DllImport("user32.dll")]
    internal static extern nint GetAncestor(nint window, uint flags);

    [DllImport("user32.dll")]
    internal static extern nint GetDesktopWindow();

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW")]
    internal static extern nint GetModuleHandle(nint name);

    [DllImport("user32.dll")]
    internal static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool ValidateRect(nint window, nint rect);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern nint SetThreadDpiAwarenessContext(nint context);

    [DllImport("user32.dll", EntryPoint = "RegisterClassW", ExactSpelling = true, SetLastError = true)]
    internal static extern ushort RegisterClass(in WindowClass windowClass);

    [DllImport("user32.dll", EntryPoint = "UnregisterClassW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern bool UnregisterClass(string name, nint instance);

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    internal static extern nint CreateWindowEx(uint exStyle, string className, string title, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

    [DllImport("user32.dll", EntryPoint = "DefWindowProcW")]
    internal static extern nint DefWindowProc(nint window, uint message, nuint wParam, nint lParam);

    [DllImport("user32.dll", EntryPoint = "GetMessageW", SetLastError = true)]
    internal static extern int GetMessage(out Message message, nint window, uint min, uint max);

    [DllImport("user32.dll", EntryPoint = "DispatchMessageW")]
    internal static extern nint DispatchMessage(in Message message);

    [DllImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)]
    internal static extern bool PostMessage(nint window, uint message, nuint wParam = 0, nint lParam = 0);

    [DllImport("user32.dll")]
    internal static extern void PostQuitMessage(int exitCode);

    [DllImport("user32.dll")]
    internal static extern bool DestroyWindow(nint window);

    [DllImport("user32.dll")]
    internal static extern nuint SetTimer(nint window, nuint id, uint interval, nint callback);

    [DllImport("user32.dll")]
    internal static extern bool KillTimer(nint window, nuint id);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool SetLayeredWindowAttributes(nint window, uint key, byte alpha, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool SetWindowPos(nint window, nint order, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    internal static extern nint BeginPaint(nint window, out Paint paint);

    [DllImport("user32.dll")]
    internal static extern bool EndPaint(nint window, in Paint paint);

    [DllImport("user32.dll")]
    internal static extern bool InvalidateRect(nint window, nint rect, bool erase);

    [DllImport("user32.dll")]
    internal static extern bool UpdateWindow(nint window);

    [DllImport("user32.dll")]
    internal static extern int FillRect(nint dc, in Rect rect, nint brush);

    [DllImport("gdi32.dll")]
    internal static extern nint GetStockObject(int index);

    [DllImport("gdi32.dll")]
    internal static extern uint SetDCBrushColor(nint dc, uint color);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool EnumDisplayMonitors(nint dc, nint clip, MonitorProcedure callback, nint data);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", SetLastError = true)]
    internal static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

    [DllImport("user32.dll", EntryPoint = "EnumDisplayDevicesW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern bool EnumDisplayDevices(string device, uint index, ref DisplayDevice info, uint flags);
}
