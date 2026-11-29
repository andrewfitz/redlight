using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Redlight.Services;

/// <summary>A reusable, nonactivating readout on the pointer's monitor.</summary>
[SupportedOSPlatform("windows")]
internal sealed class ValueHud : IDisposable
{
    private const string WindowClass = "Redlight.ValueHud";
    private const uint LayoutAfterDpiChange = 0x8010;
    private const nuint FadeTimer = 1;
    private const int FadeDuration = 250;
    private const uint LabelFlags = 0x0810; // WORDBREAK | NOPREFIX
    private readonly Native.WindowProcedure procedure;
    private nint window, instance;
    private bool registered, visible, dark, captureExcluded;
    private long? fadeStartedAt;
    private string text = "";
    private double? level;
    private int dpi = 96;
    private nint lastMonitor;
    private Rect lastBounds;

    internal ValueHud() => procedure = WindowProc;

    internal bool Show(string caption, double? percent, bool excludeFromCapture)
    {
        if (window == 0 && !Create())
            return false;

        bool announce = !visible || text != caption;
        text = caption;
        level = percent;
        if (announce)
            SetWindowText(window, caption);
        dark = WindowsAppearance.IsDark;

        Native.GetCursorPos(out var pointer);
        nint monitor = MonitorFromPoint(pointer, 2); // MONITOR_DEFAULTTONEAREST
        if (captureExcluded != excludeFromCapture)
        {
            uint affinity = excludeFromCapture ? 0x11u : 0u;
            if (!SetWindowDisplayAffinity(window, affinity))
            {
                Hide();
                return false;
            }
            captureExcluded = excludeFromCapture;
        }
        if (!Position(monitor))
        {
            Hide();
            return false;
        }
        CancelFade();
        InvalidateRect(window, 0, false);
        visible = true;
        return announce;
    }

    private bool Position(nint monitor)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info))
            return false;
        int workWidth = info.Work.Right - info.Work.Left;
        int workHeight = info.Work.Bottom - info.Work.Top;
        if (monitor != lastMonitor &&
            !SetWindowPos(window, 0, info.Work.Left + workWidth / 2, info.Work.Top + workHeight / 2,
                1, 1, 0x0014)) // NOZORDER | NOACTIVATE
            return false;
        uint windowDpi = Native.GetDpiForWindow(window);
        dpi = windowDpi > 0 ? (int)windowDpi : 96;

        int width = Math.Min(Scale(318), workWidth);
        int height = Math.Min(workHeight, Math.Max(Scale(level is null ? 56 : 68),
            MeasureLabel(width) + Scale(level is null ? 24 : 42)));
        int x = info.Work.Left + (workWidth - width) / 2;
        int y = Math.Max(info.Work.Top, info.Work.Bottom - (int)(workHeight * .16) - height);
        var bounds = new Rect(x, y, x + width, y + height);
        if (!visible || monitor != lastMonitor || lastBounds != bounds)
        {
            nint region = CreateRoundRectRgn(0, 0, width + 1, height + 1, Scale(24), Scale(24));
            if (region != 0 && SetWindowRgn(window, region, false) == 0)
                DeleteObject(region);
            if (!SetWindowPos(window, -1, x, y, width, height, 0x0050)) // TOPMOST | SHOWWINDOW | NOACTIVATE
                return false;
            lastBounds = bounds;
            lastMonitor = monitor;
        }
        return true;
    }

    internal void Announce()
    {
        if (!visible)
            return;

        nint provider = 0;
        try
        {
            if (UiaClientsAreListening() && UiaHostProviderFromHwnd(window, out provider) >= 0 && provider != 0
                && UiaRaiseNotificationEvent(provider, 4, 3, text, "Redlight.Shortcut") >= 0)
                return;
        }
        finally
        {
            if (provider != 0)
                Marshal.Release(provider);
        }
        NotifyWinEvent(0x800c, window, 0, 0); // EVENT_OBJECT_NAMECHANGE, OBJID_WINDOW, CHILDID_SELF
    }

    internal void Hide(bool fade = false)
    {
        if (!visible)
            return;
        if (fade && SystemParametersInfo(0x1042, 0, out int animations, 0) && animations != 0 &&
            Native.SetTimer(window, FadeTimer, 16, 0) != 0)
        {
            fadeStartedAt = Environment.TickCount64;
            return;
        }
        ShowWindow(window, 0);
        visible = false;
        CancelFade();
    }

    private void CancelFade()
    {
        if (fadeStartedAt is null)
            return;
        fadeStartedAt = null;
        Native.KillTimer(window, FadeTimer);
        SetLayeredWindowAttributes(window, 0, 255, 2);
    }

    private bool Create()
    {
        instance = Native.GetModuleHandle(null);
        if (!registered)
        {
            var definition = new Native.WindowClass
            {
                Size = (uint)Marshal.SizeOf<Native.WindowClass>(), Instance = instance,
                Name = WindowClass, Procedure = procedure
            };
            registered = Native.RegisterClassEx(ref definition) != 0;
        }
        if (!registered)
            return false;

        // NOACTIVATE | LAYERED | TOOLWINDOW | TRANSPARENT. A layered transparent window passes
        // all mouse input through to the underlying application, including across processes.
        window = Native.CreateWindowEx(0x080800a0, WindowClass, "Redlight", 0x80000000,
            0, 0, 0, 0, 0, 0, instance, 0);
        if (window == 0)
            return false;
        SetLayeredWindowAttributes(window, 0, 255, 2);
        return true;
    }

    private int Scale(int logical) => (logical * dpi + 48) / 96;

    private nint CreateLabelFont() =>
        CreateFont(-Scale(15), 0, 0, 0, 500, 0, 0, 0, 1, 0, 0, 0, 0, "Segoe UI");

    private int MeasureLabel(int width)
    {
        nint dc = GetDC(window);
        if (dc == 0)
            return Scale(18);
        nint font = CreateLabelFont();
        nint oldFont = font != 0 ? SelectObject(dc, font) : 0;
        var label = new Rect(0, 0, Math.Max(1, width - Scale(24)), 0);
        int height = DrawText(dc, text, text.Length, ref label, LabelFlags | 0x0400); // CALCRECT
        if (oldFont != 0)
            SelectObject(dc, oldFont);
        if (font != 0)
            DeleteObject(font);
        ReleaseDC(window, dc);
        return height;
    }

    private nint WindowProc(nint handle, uint message, nuint wParam, nint lParam)
    {
        switch (message)
        {
            case 0x000f: // WM_PAINT
                Paint(handle);
                return 0;
            case 0x0014: return 1; // WM_ERASEBKGND
            case 0x0021: return 3; // WM_MOUSEACTIVATE → MA_NOACTIVATE
            case 0x0084: return -1; // WM_NCHITTEST → HTTRANSPARENT
            case 0x0113 when wParam == FadeTimer && fadeStartedAt is long started: // WM_TIMER
                long elapsed = Environment.TickCount64 - started;
                if (elapsed >= FadeDuration)
                    Hide();
                else
                    SetLayeredWindowAttributes(window, 0, (byte)(255 * (FadeDuration - elapsed) / FadeDuration), 2);
                return 0;
            case 0x02e0: // WM_DPICHANGED
                Native.PostMessage(handle, LayoutAfterDpiChange, 0, 0);
                return 0;
            case LayoutAfterDpiChange:
                if (visible && Native.GetDpiForWindow(handle) != dpi && Position(lastMonitor))
                    InvalidateRect(handle, 0, false);
                return 0;
            case 0x0015: // WM_SYSCOLORCHANGE
            case 0x001a: // WM_SETTINGCHANGE
            case 0x031a: // WM_THEMECHANGED
                dark = WindowsAppearance.IsDark;
                InvalidateRect(handle, 0, false);
                return 0;
        }
        return Native.DefWindowProc(handle, message, wParam, lParam);
    }

    private void Paint(nint handle)
    {
        nint dc = BeginPaint(handle, out var paint);
        if (dc == 0)
            return;
        try
        {
            GetClientRect(handle, out var bounds);
            var contrast = new HighContrast { Size = Marshal.SizeOf<HighContrast>() };
            bool highContrast = SystemParametersInfo(0x0042, (uint)contrast.Size, ref contrast, 0)
                && (contrast.Flags & 1) != 0;
            Fill(dc, bounds, highContrast ? GetSysColor(5) : dark ? 0x262124u : 0xfaf6f7u);
            SetTextColor(dc, highContrast ? GetSysColor(8) : dark ? 0xfaf6f7u : 0x262124u);
            SetBkMode(dc, 1);
            nint font = CreateLabelFont();
            nint oldFont = font != 0 ? SelectObject(dc, font) : 0;
            var label = new Rect(Scale(12), 0, bounds.Right - Scale(12),
                level is null ? bounds.Bottom : Math.Max(0, bounds.Bottom - Scale(22)));
            var measured = label;
            DrawText(dc, text, text.Length, ref measured, LabelFlags | 0x0400); // CALCRECT
            label.Top = Math.Max(0, (label.Bottom - measured.Bottom) / 2);
            DrawText(dc, text, text.Length, ref label, LabelFlags | 0x8001); // CENTER | END_ELLIPSIS
            if (oldFont != 0)
                SelectObject(dc, oldFont);
            if (font != 0)
                DeleteObject(font);

            if (level is double value)
            {
                int width = Math.Clamp(label.Right - label.Left, 0, Scale(180));
                int left = (bounds.Right - width) / 2;
                var track = new Rect(left, label.Bottom, left + width, label.Bottom + Scale(4));
                Fill(dc, track, highContrast ? GetSysColor(16) : dark ? 0x51494eu : 0xe1d9dfu);
                track.Right = left + (int)Math.Round(width * Math.Clamp(value, 0, 1));
                Fill(dc, track, highContrast ? GetSysColor(13) : dark ? 0xa591ffu : 0x4a35a5u);
            }
        }
        finally
        {
            EndPaint(handle, ref paint);
        }
    }

    private static void Fill(nint dc, Rect bounds, uint color)
    {
        nint brush = CreateSolidBrush(color);
        if (brush == 0)
            return;
        FillRect(dc, ref bounds, brush);
        DeleteObject(brush);
    }

    public void Dispose()
    {
        if (window != 0)
        {
            CancelFade();
            Native.DestroyWindow(window);
        }
        if (registered)
            Native.UnregisterClass(WindowClass, instance);
    }

    [StructLayout(LayoutKind.Sequential)]
    private record struct Rect(int Left, int Top, int Right, int Bottom);
    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        internal int Size;
        internal Rect Monitor, Work;
        internal uint Flags;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct PaintState
    {
        internal nint DC;
        internal int Erase;
        internal Rect Bounds;
        internal int Restore, Incremental;
        internal int Reserved1, Reserved2, Reserved3, Reserved4, Reserved5, Reserved6, Reserved7, Reserved8;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct HighContrast
    {
        internal int Size, Flags;
        internal nint DefaultScheme;
    }

    [DllImport("user32")] private static extern bool SetLayeredWindowAttributes(nint window, uint key, byte alpha, uint flags);
    [DllImport("user32")] private static extern bool SetWindowDisplayAffinity(nint window, uint affinity);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool SetWindowText(nint window, string text);
    [DllImport("user32")] private static extern nint MonitorFromPoint(Native.Point point, uint flags);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32")] private static extern int SetWindowRgn(nint window, nint region, bool redraw);
    [DllImport("user32")] private static extern bool ShowWindow(nint window, int command);
    [DllImport("user32")] private static extern bool InvalidateRect(nint window, nint rect, bool erase);
    [DllImport("user32")] private static extern bool GetClientRect(nint window, out Rect rect);
    [DllImport("user32")] private static extern nint GetDC(nint window);
    [DllImport("user32")] private static extern int ReleaseDC(nint window, nint dc);
    [DllImport("user32")] private static extern nint BeginPaint(nint window, out PaintState paint);
    [DllImport("user32")] private static extern bool EndPaint(nint window, ref PaintState paint);
    [DllImport("user32")] private static extern int FillRect(nint dc, ref Rect rect, nint brush);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int DrawText(nint dc, string text, int length, ref Rect rect, uint flags);
    [DllImport("user32")] private static extern uint GetSysColor(int index);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool SystemParametersInfo(uint action, uint size, ref HighContrast contrast, uint flags);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool SystemParametersInfo(uint action, uint size, out int value, uint flags);
    [DllImport("user32")] private static extern void NotifyWinEvent(uint eventId, nint window, int objectId, int childId);
    [DllImport("UIAutomationCore")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool UiaClientsAreListening();
    [DllImport("UIAutomationCore")] private static extern int UiaHostProviderFromHwnd(nint window, out nint provider);
    [DllImport("UIAutomationCore", ExactSpelling = true)] private static extern int UiaRaiseNotificationEvent(nint provider,
        int kind, int processing, [MarshalAs(UnmanagedType.BStr)] string text, [MarshalAs(UnmanagedType.BStr)] string activityId);
    [DllImport("gdi32")] private static extern nint CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);
    [DllImport("gdi32")] private static extern nint CreateSolidBrush(uint color);
    [DllImport("gdi32")] private static extern bool DeleteObject(nint value);
    [DllImport("gdi32")] private static extern nint SelectObject(nint dc, nint value);
    [DllImport("gdi32")] private static extern uint SetTextColor(nint dc, uint color);
    [DllImport("gdi32")] private static extern int SetBkMode(nint dc, int mode);
    [DllImport("gdi32", CharSet = CharSet.Unicode)] private static extern nint CreateFont(int height, int width, int escapement,
        int orientation, int weight, uint italic, uint underline, uint strikeout, uint characterSet, uint precision,
        uint clip, uint quality, uint pitch, string face);
}
