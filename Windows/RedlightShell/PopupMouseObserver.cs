using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace RedlightShell;

// Low-level hooks are called on the thread that installed them. Keep WinUI
// layout and all tray queries off that thread so they cannot hold up input.
internal sealed class PopupMouseObserver : IDisposable
{
    private readonly object gate = new();
    private uint threadId;
    private bool stopped;

    internal void Start(Action<nuint, int, int, nint> observe)
    {
        var thread = new Thread(() => Run(observe)) { IsBackground = true, Name = "Redlight popup mouse observer" };
        thread.Start();
    }

    private void Run(Action<nuint, int, int, nint> observe)
    {
        const uint quit = 0x0012;
        PeekMessage(out _, 0, 0, 0, 0); // Create this thread's Win32 message queue.
        lock (gate)
        {
            if (stopped)
                return;
            threadId = GetCurrentThreadId();
        }

        nint MouseButton(int code, nuint message, nint data)
        {
            if (code >= 0 && message is 0x0201 or 0x0202 or 0x0204 or 0x0207 or 0x020b)
            {
                // MSLLHOOKSTRUCT begins with a point in physical screen coordinates.
                var point = Marshal.PtrToStructure<Point>(data);
                observe(message, point.X, point.Y, WindowFromPoint(point));
            }
            return CallNextHookEx(0, code, message, data);
        }

        MouseProcedure callback = MouseButton;
        var hook = SetWindowsHookEx(14, callback, GetModuleHandle(null), 0); // WH_MOUSE_LL
        try
        {
            if (hook == 0)
            {
                Trace.TraceError("Could not monitor popup mouse buttons: {0}",
                    new Win32Exception(Marshal.GetLastWin32Error()).Message);
                return;
            }
            while (GetMessage(out var message, 0, 0, 0) > 0 && message.Id != quit)
                DispatchMessage(ref message);
        }
        finally
        {
            if (hook != 0)
                UnhookWindowsHookEx(hook);
            GC.KeepAlive(callback);
            lock (gate)
                threadId = 0;
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            stopped = true;
            if (threadId != 0)
                PostThreadMessage(threadId, 0x0012, 0, 0); // WM_QUIT
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Point(int X, int Y);

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public nint Window;
        public uint Id;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public Point Point;
        public uint Private;
    }

    private delegate nint MouseProcedure(int code, nuint message, nint data);

    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint SetWindowsHookEx(int id, MouseProcedure callback, nint module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, nuint message, nint data);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(Point point);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool PeekMessage(out Message message, nint hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetMessage(out Message message, nint hwnd, uint min, uint max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint DispatchMessage(ref Message message);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool PostThreadMessage(uint thread, uint message, nuint wParam, nint lParam);
}
