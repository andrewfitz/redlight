using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Redlight.Client;
using VirtualKey = global::Windows.System.VirtualKey;

namespace RedlightShell;

internal sealed class TrayPopup : IDisposable
{
    private const int PanelWidth = 300;
    private const int ArrowDepth = 8;
    private const int ArrowHalfWidth = 9;
    private const int CornerRadius = 12;
    private const int WorkAreaInset = 5;
    private const uint PositionWithoutActivation = 0x0010;
    private const uint PreserveZOrder = 0x0004;
    private const int WindowStyle = -16;
    private const int ExtendedStyle = -20;
    private const uint Popup = 0x80000000;
    private const uint CaptionSystemMenuAndResize = 0x00cf0000;
    private const uint ToolWindow = 0x80;
    private const uint AppWindowAndFrameEdges = 0x00060301;
    private readonly RedlightWindow panel;
    private readonly FrameworkElement root;
    private readonly nint hwnd;
    private readonly WindowProcedure windowProcedure;
    private readonly MouseProcedure mouseProcedure;
    private readonly DispatcherQueueTimer heightTimer;
    private long heightStarted;
    private double heightDelta;
    private nint mouseHook;
    private ScreenBounds? anchor;
    private (TrayEdge Edge, int Width, int Height, int Center, uint Dpi)? outline;
    private bool activated;
    private bool layoutQueued;
    private bool trayPress;

    public TrayPopup(RedlightWindow panel)
    {
        this.panel = panel;
        hwnd = WinRT.Interop.WindowNative.GetWindowHandle(panel);
        root = (FrameworkElement)panel.Content;
        root.IsTabStop = true;
        root.UseSystemFocusVisuals = false;
        var presenter = OverlappedPresenter.CreateForToolWindow();
        presenter.SetBorderAndTitleBar(false, false);
        presenter.IsMinimizable = false;
        presenter.IsMaximizable = false;
        presenter.IsResizable = false;
        presenter.IsAlwaysOnTop = true;
        panel.AppWindow.SetPresenter(presenter);
        panel.AppWindow.IsShownInSwitchers = false;
        windowProcedure = HandleWindowMessage;
        mouseProcedure = HandleMouseMessage;
        SetWindowSubclass(hwnd, windowProcedure, 1, 0);
        ApplyNativeChrome();
        root.KeyDown += OnKeyDown;
        root.Loaded += OnLoaded;
        panel.PopupContent.SizeChanged += OnContentSizeChanged;
        heightTimer = panel.DispatcherQueue.CreateTimer();
        heightTimer.Interval = TimeSpan.FromMilliseconds(16);
        heightTimer.Tick += (_, _) => UpdateLayout();
        panel.PagerHeightChanging += StartHeightGlide;
        panel.PagerHeightSettled += FinishHeightGlide;
    }

    public bool IsOpen { get; private set; }

    public void Show()
    {
        bool opening = !IsOpen;
        trayPress = false;
        if (opening)
        {
            IsOpen = true;
            anchor = TrayBounds();
            panel.SetPopupVisible(true);
            UpdateLayout();
            // The hook sees button presses that don't change the foreground window.
            // It only observes mouse buttons while the panel is visible.
            mouseHook = SetWindowsHookEx(14, mouseProcedure, GetModuleHandle(null), 0);
        }

        if (activated)
            panel.AppWindow.Show(activateWindow: true);
        else
        {
            panel.Activate();
            activated = true;
        }
        // WinUI can restore non-client style bits during its initial activation.
        ApplyNativeChrome();
        SetForegroundWindow(hwnd);
        // Activation can reorder the HWND even when its bounds have not changed.
        SetWindowPos(hwnd, PopupOrder(), 0, 0, 0, 0, PositionWithoutActivation | 0x0203);


        if (opening && root.IsLoaded)
            FocusPanel();
        QueueLayout();
    }

    private void ApplyNativeChrome()
    {
        var style = (uint)GetWindowLongPtr(hwnd, WindowStyle);
        var extended = (uint)GetWindowLongPtr(hwnd, ExtendedStyle);
        var popup = PopupStyle(WindowStyle, style);
        var tool = PopupStyle(ExtendedStyle, extended);
        if (popup == style && tool == extended)
            return;

        SetWindowLongPtr(hwnd, WindowStyle, (nint)popup);
        SetWindowLongPtr(hwnd, ExtendedStyle, (nint)tool);
        SetWindowPos(hwnd, 0, 0, 0, 0, 0,
            PositionWithoutActivation | 0x0027); // SWP_FRAMECHANGED | SWP_NOZORDER | SWP_NOMOVE | SWP_NOSIZE
    }

    private static uint PopupStyle(int index, uint flags) => index == WindowStyle
        ? (flags & ~CaptionSystemMenuAndResize) | Popup
        : (flags & ~AppWindowAndFrameEdges) | ToolWindow;

    public void Hide()
    {
        if (!IsOpen)
            return;

        IsOpen = false;
        heightTimer.Stop();
        trayPress = false;
        StopMouseHook();
        panel.AppWindow.Hide();
        panel.SetPopupVisible(false);
    }

    public void Dispose()
    {
        IsOpen = false;
        heightTimer.Stop();
        panel.PagerHeightChanging -= StartHeightGlide;
        panel.PagerHeightSettled -= FinishHeightGlide;
        StopMouseHook();
        RemoveWindowSubclass(hwnd, windowProcedure, 1);
        root.KeyDown -= OnKeyDown;
        root.Loaded -= OnLoaded;
        panel.PopupContent.SizeChanged -= OnContentSizeChanged;
    }

    private void StopMouseHook()
    {
        if (mouseHook == 0)
            return;
        UnhookWindowsHookEx(mouseHook);
        mouseHook = 0;
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != VirtualKey.Escape || args.Handled)
            return;
        args.Handled = true;
        Hide();
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        FocusPanel();
        QueueLayout();
    }

    private void FocusPanel()
    {
        // The surface receives Escape and the first Tab without highlighting an action.
        if (!root.Focus(FocusState.Programmatic) && root.XamlRoot is not null &&
            FocusManager.GetFocusedElement(root.XamlRoot) is null &&
            FocusManager.FindFirstFocusableElement(root) is Control first)
            first.Focus(FocusState.Programmatic);
    }

    private void OnContentSizeChanged(object sender, SizeChangedEventArgs args) => QueueLayout();

    private void StartHeightGlide(double delta)
    {
        if (!IsOpen || Math.Abs(delta) < 0.5)
            return;

        heightDelta = delta;
        heightStarted = Stopwatch.GetTimestamp();
        heightTimer.Start();
        UpdateLayout();
    }

    private void FinishHeightGlide()
    {
        heightTimer.Stop();
        QueueLayout();
    }

    private void QueueLayout()
    {
        if (!IsOpen || layoutQueued)
            return;

        layoutQueued = panel.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            layoutQueued = false;
            if (IsOpen)
                UpdateLayout();
        });
    }

    private static ScreenBounds? TrayBounds() => ShellActivation.GetTrayIconBounds() is { } icon
        ? new(icon.Left, icon.Top, icon.Right, icon.Bottom) : null;

    private void UpdateLayout()
    {
        // Explorer can close the overflow panel as the popup takes focus. Keep the
        // opening rectangle so the popup doesn't jump to the overflow chevron.
        anchor ??= TrayBounds();
        GetCursorPos(out var cursor);
        var point = anchor is { } icon ? new Point(icon.CenterX, icon.CenterY) : cursor;
        var monitor = MonitorFromPoint(point, 2); // MONITOR_DEFAULTTONEAREST
        var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info))
            return;

        // Move the hidden HWND to the icon's monitor first so WinUI receives the
        // appropriate per-monitor DPI before we measure the viewport.
        if (MonitorFromWindow(hwnd, 2) != monitor)
            SetWindowPos(hwnd, 0, info.Work.Left, info.Work.Top, 0, 0,
                PositionWithoutActivation | 0x0005); // SWP_NOSIZE | SWP_NOZORDER
        var dpi = Math.Max(96u, GetDpiForWindow(hwnd));
        double scale = dpi / 96.0;
        int Pixels(double dips) => (int)Math.Ceiling(dips * scale);

        var work = new ScreenBounds(info.Work.Left, info.Work.Top, info.Work.Right, info.Work.Bottom);
        if (work.Width < 1 || work.Height < 1)
            return;

        var screen = new ScreenBounds(info.Monitor.Left, info.Monitor.Top, info.Monitor.Right, info.Monitor.Bottom);
        int arrow = anchor is null ? 0 : Pixels(ArrowDepth);
        int halfArrow = Pixels(ArrowHalfWidth);
        int radius = Pixels(CornerRadius);
        int inset = Pixels(WorkAreaInset);
        int available = Math.Max(1, work.Width - 2 * inset);
        int width = Math.Min(Pixels(PanelWidth), available);
        // A vertical taskbar consumes horizontal space for the arrow. Measure the
        // actual content width even on an unusually narrow display or viewport.
        var placement = TrayPopupPlacement.Fit(screen, work, anchor, width, work.Height,
            arrow, radius, halfArrow, inset);
        bool horizontal = placement.Edge is TrayEdge.Top or TrayEdge.Bottom;
        var measureWidth = Math.Max(1, placement.Bounds.Width - (horizontal ? 0 : arrow)) / scale;
        double contentHeight = panel.MeasurePopupContent(measureWidth);
        if (heightTimer.IsRunning)
        {
            double progress = Stopwatch.GetElapsedTime(heightStarted) / PopupPager.Duration;
            if (progress >= 1)
                heightTimer.Stop();
            else
                contentHeight += heightDelta * (1 - PagerCurve.Ease(progress));
        }
        int height = Pixels(Math.Max(1, contentHeight));
        placement = TrayPopupPlacement.Fit(screen, work, anchor, width, height,
            arrow, radius, halfArrow, inset);

        double margin = arrow / scale;
        panel.SetPopupChrome(placement.Edge switch
        {
            TrayEdge.Top => new Thickness(0, margin, 0, 0),
            TrayEdge.Bottom => new Thickness(0, 0, 0, margin),
            TrayEdge.Left => new Thickness(margin, 0, 0, 0),
            _ => new Thickness(0, 0, margin, 0),
        });
        var bounds = placement.Bounds;
        if (GetWindowRect(hwnd, out var current) &&
            (current.Left != bounds.Left || current.Top != bounds.Top ||
             current.Right != bounds.Right || current.Bottom != bounds.Bottom))
            SetWindowPos(hwnd, 0, bounds.Left, bounds.Top, bounds.Width, bounds.Height,
                PositionWithoutActivation | PreserveZOrder);

        var shape = (placement.Edge, bounds.Width, bounds.Height, arrow == 0 ? -1 : placement.ArrowCenter, dpi);
        if (outline != shape && UpdateRegion(placement, arrow, radius, halfArrow))
            outline = shape;
    }

    private bool UpdateRegion(TrayPopupPlacement placement, int depth, int radius, int halfWidth)
    {
        int width = placement.Bounds.Width;
        int height = placement.Bounds.Height;
        int center = placement.ArrowCenter;
        nint body = CreateRoundRectRgn(
            placement.Edge == TrayEdge.Left ? depth : 0,
            placement.Edge == TrayEdge.Top ? depth : 0,
            width - (placement.Edge == TrayEdge.Right ? depth : 0) + 1,
            height - (placement.Edge == TrayEdge.Bottom ? depth : 0) + 1,
            radius * 2, radius * 2);
        if (body == 0)
            return false;

        if (depth > 0)
        {
            Point[] points = placement.Edge switch
            {
                TrayEdge.Top => [new(center, 0), new(center - halfWidth, depth + 1), new(center + halfWidth, depth + 1)],
                TrayEdge.Bottom => [new(center, height), new(center - halfWidth, height - depth - 1), new(center + halfWidth, height - depth - 1)],
                TrayEdge.Left => [new(0, center), new(depth + 1, center - halfWidth), new(depth + 1, center + halfWidth)],
                _ => [new(width, center), new(width - depth - 1, center - halfWidth), new(width - depth - 1, center + halfWidth)],
            };
            var triangle = CreatePolygonRgn(points, points.Length, 1);
            if (triangle != 0)
            {
                CombineRgn(body, body, triangle, 2); // RGN_OR
                DeleteObject(triangle);
            }
        }

        if (SetWindowRgn(hwnd, body, true) != 0)
            return true; // The system takes ownership of the region on success.
        DeleteObject(body);
        return false;
    }

    // A topmost app may cover the tray's work area. Place the popup ahead of that
    // app while leaving the actual per-monitor layered or Magnifier surface above it.
    private nint PopupOrder()
    {
        var monitor = MonitorFromWindow(hwnd, 2);
        nint after = -1; // HWND_TOPMOST when this monitor has no filter window.
        var name = new StringBuilder(128);
        EnumWindows((candidate, _) =>
        {
            if (candidate == hwnd || !IsWindowVisible(candidate) ||
                MonitorFromWindow(candidate, 0) != monitor ||
                ((long)GetWindowLongPtr(candidate, ExtendedStyle) & 8) == 0)
                return true;

            if (GetClassName(candidate, name, name.Capacity) == 0) return true;
            var className = name.ToString();
            if (!className.StartsWith("Redlight.Output.", StringComparison.Ordinal) &&
                !className.StartsWith("Redlight.MonitorEffects.", StringComparison.Ordinal))
                return true;
            GetWindowThreadProcessId(candidate, out var pid);
            if (RedlightClient.IsHostProcess(pid)) after = candidate;
            return true; // Enumeration is front to back. Keep the lowest matching filter.
        }, 0);
        return after;
    }

    private nint HandleWindowMessage(nint window, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
        const uint Activate = 0x0006;
        const uint StyleChanging = 0x007c;
        const uint DisplayChange = 0x007e;
        const uint SettingChange = 0x001a;
        const uint DpiChanged = 0x02e0;

        var result = DefSubclassProc(window, message, wParam, lParam);
        if (message == StyleChanging && (int)wParam is WindowStyle or ExtendedStyle)
        {
            // WinUI updates its styles after the initial activation as part of layout.
            // STYLESTRUCT contains the previous style followed by the proposed style.
            const int ProposedStyleOffset = sizeof(uint);
            var proposed = (uint)Marshal.ReadInt32(lParam, ProposedStyleOffset);
            Marshal.WriteInt32(lParam, ProposedStyleOffset, (int)PopupStyle((int)wParam, proposed));
        }

        if (!IsOpen)
            return result;

        if (message == 0x0046) // WM_WINDOWPOSCHANGING
        {
            var pos = Marshal.PtrToStructure<WindowPosition>(lParam);
            if ((pos.Flags & PreserveZOrder) == 0 && (pos.After == 0 || pos.After == -1))
            {
                // Intercept WinUI's activation raise before Windows presents it. Size
                // animations carry SWP_NOZORDER and never enumerate desktop windows.
                var after = PopupOrder();
                if (after != -1) Marshal.WriteIntPtr(lParam, IntPtr.Size, after);
            }
        }

        if (message is DpiChanged or DisplayChange or SettingChange)
            QueueLayout();
        if (message == Activate && (wParam & 0xffff) == 0 && !trayPress)
            panel.DispatcherQueue.TryEnqueue(() =>
            {
                if (IsOpen && !trayPress && !IsPanelWindow(GetForegroundWindow()))
                    Hide();
            });
        return result;
    }

    private nint HandleMouseMessage(int code, nuint message, nint data)
    {
        const nuint LeftDown = 0x0201;
        const nuint LeftUp = 0x0202;
        const nuint RightDown = 0x0204;
        const nuint MiddleDown = 0x0207;
        const nuint ExtraButtonDown = 0x020b;
        if (code >= 0 && IsOpen && message is LeftDown or LeftUp or RightDown or MiddleDown or ExtraButtonDown)
        {
            // MSLLHOOKSTRUCT starts with the pointer in physical screen coordinates.
            var point = Marshal.PtrToStructure<Point>(data);
            bool insideIcon = anchor?.Contains(point.X, point.Y) == true;
            if (message == LeftDown && insideIcon)
            {
                // Explorer may deactivate the panel before sending its tray click.
                // Keep it visible until the host's toggle request consumes the press.
                trayPress = true;
            }
            else if (message != LeftUp || trayPress && !insideIcon)
            {
                trayPress = false;
                if (!IsPanelWindow(WindowFromPoint(point)))
                    panel.DispatcherQueue.TryEnqueue(Hide);
            }
        }
        return CallNextHookEx(0, code, message, data);
    }

    private static bool IsPanelWindow(nint candidate)
    {
        if (candidate == 0)
            return false;
        GetWindowThreadProcessId(candidate, out var process);
        // Native WinUI menu and combo-box flyouts can own their own HWNDs.
        return process == Environment.ProcessId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Point(int X, int Y);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPosition { public nint Window, After; public int X, Y, Width, Height; public uint Flags; }

    private delegate bool WindowEnumerator(nint window, nint data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowEnumerator callback, nint data);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint window, StringBuilder name, int size);

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public uint Size; public Rect Monitor, Work; public uint Flags; }

    private delegate nint WindowProcedure(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data);
    private delegate nint MouseProcedure(int code, nuint message, nint data);
    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(nint hwnd, WindowProcedure callback, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(nint hwnd, WindowProcedure callback, nuint id);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint hwnd, uint message, nuint wParam, nint lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? name);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern nint SetWindowLongPtr(nint hwnd, int index, nint value);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint process);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(Point point, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint SetWindowsHookEx(int id, MouseProcedure callback, nint module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, nuint message, nint data);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(nint hwnd, nint region, bool redraw);
    [DllImport("gdi32.dll")] private static extern nint CreateRoundRectRgn(int left, int top, int right, int bottom, int ellipseWidth, int ellipseHeight);
    [DllImport("gdi32.dll")] private static extern nint CreatePolygonRgn(Point[] points, int count, int fill);
    [DllImport("gdi32.dll")] private static extern int CombineRgn(nint destination, nint first, nint second, int mode);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint value);
}
