using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Text;
using static System.Runtime.InteropServices.CharSet;

namespace Redlight.Services;

internal static class Native
{
    internal delegate nint WindowProcedure(nint window, uint message, nuint wParam, nint lParam);
    internal delegate bool ChildWindowProcedure(nint child, nint data);
    internal delegate void EventProcedure(nint hook, uint type, nint window, int objectId, int child, uint thread, uint time);

    [StructLayout(LayoutKind.Sequential, CharSet = Unicode)]
    internal struct WindowClass
    {
        internal uint Size, Style;
        internal WindowProcedure Procedure;
        internal int ClassExtra, WindowExtra;
        internal nint Instance, Icon, Cursor, Background;
        internal string? Menu;
        internal string Name;
        internal nint SmallIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Point { internal int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Message
    {
        internal nint Window;
        internal uint Type;
        internal nuint WParam;
        internal nint LParam;
        internal uint Time;
        internal Point Position;
        internal uint Private;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = Unicode)]
    internal struct NotifyIcon
    {
        internal uint Size;
        internal nint Window;
        internal uint Id, Flags, Callback;
        internal nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string Tooltip;
        internal uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] internal string Info;
        internal uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] internal string Title;
        internal uint InfoFlags;
        internal Guid Guid;
        internal nint BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct LastInput { internal uint Size, Tick; }

    [DllImport("kernel32", CharSet = Unicode)] internal static extern nint GetModuleHandle(string? module);
    [DllImport("user32", CharSet = Unicode, SetLastError = true)] internal static extern ushort RegisterClassEx(ref WindowClass windowClass);
    [DllImport("user32", CharSet = Unicode)] internal static extern bool UnregisterClass(string name, nint instance);
    [DllImport("user32", CharSet = Unicode, SetLastError = true)] internal static extern nint CreateWindowEx(uint exStyle, string className, string name, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);
    [DllImport("user32")] internal static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("user32")] internal static extern bool DestroyWindow(nint window);
    [DllImport("user32", CharSet = Unicode)] internal static extern nint DefWindowProc(nint window, uint message, nuint wParam, nint lParam);
    [DllImport("user32", CharSet = Unicode, SetLastError = true)] internal static extern int GetMessage(out Message message, nint window, uint min, uint max);
    [DllImport("user32")] internal static extern bool TranslateMessage(ref Message message);
    [DllImport("user32", CharSet = Unicode)] internal static extern nint DispatchMessage(ref Message message);
    [DllImport("user32", CharSet = Unicode, SetLastError = true)] internal static extern bool PostMessage(nint window, uint message, nuint wParam, nint lParam);
    [DllImport("user32")] internal static extern void PostQuitMessage(int exit);
    [DllImport("user32", CharSet = Unicode)] internal static extern uint RegisterWindowMessage(string name);
    [DllImport("shell32")] internal static extern int SHQueryUserNotificationState(out NotificationState state);
    [DllImport("shell32", CharSet = Unicode)] internal static extern bool Shell_NotifyIcon(uint message, ref NotifyIcon icon);
    [DllImport("user32", CharSet = Unicode)] internal static extern nint LoadImage(nint instance, string name, uint type, int width, int height, uint flags);
    [DllImport("user32", CharSet = Unicode)] internal static extern nint LoadIcon(nint instance, nint name);
    [DllImport("user32")] internal static extern bool DestroyIcon(nint icon);
    [StructLayout(LayoutKind.Sequential)]
    internal struct HighContrast
    {
        internal uint Size, Flags;
        internal nint DefaultScheme;
    }

    [DllImport("user32", CharSet = Unicode)] internal static extern nint FindWindow(string className, string? name);
    [DllImport("user32")] internal static extern uint GetDpiForWindow(nint window);
    [DllImport("user32")] internal static extern int GetSystemMetricsForDpi(int index, uint dpi);
    [DllImport("user32")] internal static extern uint GetSysColor(int index);
    [DllImport("user32", CharSet = Unicode)] internal static extern bool SystemParametersInfo(uint action, uint parameter, ref HighContrast value, uint flags);
    [DllImport("user32")] internal static extern nint CreateIconFromResourceEx(byte[] bits, uint size,
        bool icon, uint version, int width, int height, uint flags);
    [DllImport("user32")] internal static extern bool GetCursorPos(out Point point);
    [DllImport("user32", SetLastError = true)] internal static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint key);
    [DllImport("user32")] internal static extern bool UnregisterHotKey(nint window, int id);
    [DllImport("user32")] internal static extern nint SetWinEventHook(uint min, uint max, nint module, EventProcedure callback, uint process, uint thread, uint flags);
    [DllImport("user32")] internal static extern bool UnhookWinEvent(nint hook);
    [DllImport("user32")] internal static extern nint GetForegroundWindow();
    [DllImport("user32")] internal static extern bool EnumWindows(ChildWindowProcedure callback, nint data);
    [DllImport("user32")] internal static extern bool IsWindowVisible(nint window);
    [DllImport("user32")] internal static extern nint GetWindow(nint window, uint command);
    [DllImport("user32", CharSet = CharSet.Unicode)] internal static extern int GetWindowTextLength(nint window);
    [DllImport("dwmapi")] internal static extern int DwmGetWindowAttribute(nint window, int attribute, out int value, int size);
    [DllImport("user32", CharSet = Unicode)] internal static extern int GetClassName(nint window, StringBuilder name, int size);
    [DllImport("user32")] internal static extern bool EnumChildWindows(nint window, ChildWindowProcedure callback, nint data);
    [DllImport("user32")] internal static extern uint GetWindowThreadProcessId(nint window, out uint processId);
    [DllImport("user32", SetLastError = true)] internal static extern bool GetLastInputInfo(ref LastInput input);
    [DllImport("user32", SetLastError = true)] internal static extern nint SetTimer(nint window, nuint timer, uint milliseconds, nint callback);
    [DllImport("user32")] internal static extern bool KillTimer(nint window, nuint timer);
    [DllImport("user32")] internal static extern nint RegisterPowerSettingNotification(nint window, ref Guid setting, uint flags);
    [DllImport("user32")] internal static extern bool UnregisterPowerSettingNotification(nint handle);
    [DllImport("wtsapi32", SetLastError = true)] internal static extern bool WTSRegisterSessionNotification(nint window, uint flags);
    [DllImport("wtsapi32")] internal static extern bool WTSUnRegisterSessionNotification(nint window);
    [DllImport("kernel32", SetLastError = true)] internal static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint process);
    [DllImport("kernel32")] internal static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint exitCode);
    [DllImport("kernel32", CharSet = Unicode, SetLastError = true)] internal static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder name, ref uint size);
    [DllImport("kernel32", CharSet = Unicode, ExactSpelling = true)] internal static extern int GetPackageFamilyName(SafeProcessHandle process, ref uint size, StringBuilder? name);
    [DllImport("user32", CharSet = Unicode)] internal static extern nint SendMessageTimeout(nint window, uint message, nuint wParam, string lParam, uint flags, uint timeout, out nuint result);
}
