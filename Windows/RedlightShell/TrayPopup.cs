using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Redlight.Client;
using global::Windows.UI.ViewManagement;
using VirtualKey = global::Windows.System.VirtualKey;

namespace RedlightShell;

internal sealed class TrayPopup : IDisposable
{
    private const int PanelWidth = 300;
    private const int WorkAreaInset = 5;
    private const uint PositionWithoutActivation = 0x0010;
    private const uint PreserveZOrder = 0x0004;
    private const int WindowStyle = -16;
    private const int ExtendedStyle = -20;
    private const uint Popup = 0x80000000;
    private const uint CaptionSystemMenuAndResize = 0x00cf0000;
    private const uint ToolWindow = 0x80;
    private const uint AppWindowAndFrameEdges = 0x00060301;
    private readonly UISettings uiSettings = new();
    private readonly RedlightWindow panel;
    private readonly FrameworkElement root;
    private readonly nint hwnd;
    private readonly WindowProcedure windowProcedure;
    private readonly DispatcherQueueTimer dismissTimer;
    private PopupMouseObserver? mouseObserver;
    private double minimumTransitionHeight;
    private int externalDialogs;
    private int identifiedHost;
    private bool closing;
    private ScreenBounds? anchor;
    private bool activated;
    private bool heldForeground;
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
        SetWindowSubclass(hwnd, windowProcedure, 1, 0);
        ApplyNativeChrome();
        panel.BeginExternalDialog = BeginExternalDialog;
        panel.AppWindow.Closing += OnClosing;
        root.KeyDown += OnKeyDown;
        root.Loaded += OnLoaded;
        panel.PopupContent.SizeChanged += OnContentSizeChanged;
        dismissTimer = panel.DispatcherQueue.CreateTimer();
        dismissTimer.IsRepeating = false;
        dismissTimer.Tick += (_, _) =>
        {
            trayPress = false;
            DismissIfInactive();
        };
        panel.PagerHeightChanging += StartHeightGlide;
        panel.PagerHeightSettled += FinishHeightGlide;
        uiSettings.TextScaleFactorChanged += OnTextScaleFactorChanged;
    }

    public bool IsOpen { get; private set; }

    public void Show()
    {
        bool opening = !IsOpen;
        trayPress = false;
        dismissTimer.Stop();
        if (opening)
        {
            PopupTiming.Log.Milestone("ShowStarted");
            if (PopupTiming.Log.IsEnabled())
                CompositionTarget.Rendered += OnFirstFrame;
            IsOpen = true;
            heldForeground = false;
            anchor = TrayBounds();
            panel.SetPopupVisible(true);
            UpdateLayout();
            var observer = new PopupMouseObserver();
            mouseObserver = observer;
            observer.Start((message, x, y, candidate) => panel.DispatcherQueue.TryEnqueue(() =>
            {
                if (mouseObserver == observer)
                    ObserveClick(message, new Point(x, y), candidate);
            }));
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
        ObserveForeground();
        ShellActivation.ReportPopupVisibility(hwnd, true);
        // Activation can reorder the HWND even when its bounds have not changed.
        SetWindowPos(hwnd, PopupOrder(), 0, 0, 0, 0, PositionWithoutActivation | 0x0203);

        if (opening && root.IsLoaded)
            FocusPanel();
        QueueLayout();
        if (opening)
            PopupTiming.Log.Milestone("ShowCompleted");
    }

    private void OnFirstFrame(object? sender, RenderedEventArgs args)
    {
        CompositionTarget.Rendered -= OnFirstFrame;
        if (IsOpen)
            PopupTiming.Log.Milestone("FirstFrame");
    }

    internal void OnHostIdentified(int pid)
    {
        if (identifiedHost == pid || !IsOpen || !ShellActivation.ReportPopupVisibility(hwnd, true))
            return;

        identifiedHost = pid;
        if (anchor is null)
        {
            anchor = TrayBounds();
            QueueLayout();
        }
    }

    private void ApplyNativeChrome()
    {
        var style = (uint)GetWindowLongPtr(hwnd, WindowStyle);
        var extended = (uint)GetWindowLongPtr(hwnd, ExtendedStyle);
        var popup = PopupStyle(WindowStyle, style);
        var tool = PopupStyle(ExtendedStyle, extended);
        int roundCorners = 2; // DWMWCP_ROUND
        DwmSetWindowAttribute(hwnd, 33, ref roundCorners, sizeof(int)); // DWMWA_WINDOW_CORNER_PREFERENCE
        var frame = new Margins(1, 1, 1, 1);
        DwmExtendFrameIntoClientArea(hwnd, ref frame);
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
        PopupTiming.Log.Milestone("PopupHidden");
        CompositionTarget.Rendered -= OnFirstFrame;
        minimumTransitionHeight = 0;
        dismissTimer.Stop();
        trayPress = false;
        StopMouseObserver();
        panel.AppWindow.Hide();
        ShellActivation.ReportPopupVisibility(hwnd, false);
        panel.SetPopupVisible(false);
    }

    internal void Close()
    {
        closing = true;
        Hide();
        panel.Close();
    }

    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (closing)
            return;

        args.Cancel = true;
        Hide();
    }

    internal IDisposable BeginExternalDialog()
    {
        externalDialogs++;
        dismissTimer.Stop();
        trayPress = false;
        return new DialogScope(this);
    }

    private sealed class DialogScope(TrayPopup owner) : IDisposable
    {
        private bool disposed;

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            if (--owner.externalDialogs == 0 && owner.IsOpen)
                owner.CheckForegroundAfter(TimeSpan.FromMilliseconds(125));
        }
    }

    public void Dispose()
    {
        IsOpen = false;
        dismissTimer.Stop();
        panel.AppWindow.Closing -= OnClosing;
        panel.PagerHeightChanging -= StartHeightGlide;
        panel.PagerHeightSettled -= FinishHeightGlide;
        uiSettings.TextScaleFactorChanged -= OnTextScaleFactorChanged;
        StopMouseObserver();
        RemoveWindowSubclass(hwnd, windowProcedure, 1);
        root.KeyDown -= OnKeyDown;
        root.Loaded -= OnLoaded;
        panel.PopupContent.SizeChanged -= OnContentSizeChanged;
    }

    private void StopMouseObserver()
    {
        mouseObserver?.Dispose();
        mouseObserver = null;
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

        // The pager animates its own composition clip. Keep both endpoints inside
        // the native viewport until the compositor signals that the slide is done.
        minimumTransitionHeight = Math.Max(0, delta);
        UpdateLayout();
    }

    private void FinishHeightGlide()
    {
        minimumTransitionHeight = 0;
        QueueLayout();
    }

    private void OnTextScaleFactorChanged(UISettings sender, object args) =>
        panel.DispatcherQueue.TryEnqueue(QueueLayout);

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
        var tray = GetTaskbars();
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
        var taskbar = tray.FirstOrDefault(window => MonitorFromWindow(window, 2) == monitor);
        ScreenBounds? taskbarBounds = taskbar != 0 && GetWindowRect(taskbar, out var taskbarRect)
            ? new ScreenBounds(taskbarRect.Left, taskbarRect.Top, taskbarRect.Right, taskbarRect.Bottom)
            : null;
        int inset = Pixels(WorkAreaInset);
        int width = Math.Min(Pixels(PanelWidth * uiSettings.TextScaleFactor), Math.Max(1, work.Width - 2 * inset));
        int height = Pixels(Math.Max(1, panel.MeasurePopupContent(width / scale) + minimumTransitionHeight));
        var placement = TrayPopupPlacement.Fit(screen, work, anchor, taskbarBounds, width, height, inset);
        var bounds = placement.Bounds;
        if (GetWindowRect(hwnd, out var current) &&
            (current.Left != bounds.Left || current.Top != bounds.Top ||
             current.Right != bounds.Right || current.Bottom != bounds.Bottom))
            SetWindowPos(hwnd, 0, bounds.Left, bounds.Top, bounds.Width, bounds.Height,
                PositionWithoutActivation | PreserveZOrder);
    }

    private static List<nint> GetTaskbars()
    {
        var taskbars = new List<nint>();
        var name = new StringBuilder(128);
        EnumWindows((candidate, _) =>
        {
            if (GetClassName(candidate, name, name.Capacity) > 0 &&
                name.ToString() is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" && IsExplorerWindow(candidate))
                taskbars.Add(candidate);
            return true;
        }, 0);
        return taskbars;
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
        const uint SystemKeyDown = 0x0104;
        const int AltWasDown = 1 << 29;

        // The frameless presenter can omit WS_SYSMENU, which normally handles Alt+F4.
        if (IsOpen && message == SystemKeyDown && wParam == (nuint)VirtualKey.F4 &&
            ((long)lParam & AltWasDown) != 0)
        {
            Hide();
            return 0;
        }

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
        if (message == Activate)
        {
            if ((wParam & 0xffff) != 0)
                ObserveForeground();
            // Windows can deny an initial foreground request or send a transient inactive
            // notification during activation. Light-dismiss follows actual foreground loss.
            else if (heldForeground && externalDialogs == 0 && !trayPress)
                CheckForegroundAfter(TimeSpan.FromMilliseconds(125));
        }
        return result;
    }

    private void ObserveForeground()
    {
        if (!heldForeground && IsPanelWindow(GetForegroundWindow()))
        {
            heldForeground = true;
            PopupTiming.Log.Milestone("PopupForegroundAcquired");
        }
    }

    private void CheckForegroundAfter(TimeSpan delay)
    {
        dismissTimer.Stop();
        dismissTimer.Interval = delay;
        dismissTimer.Start();
    }

    private void DismissIfInactive()
    {
        if (IsOpen && externalDialogs == 0 && !IsPanelWindow(GetForegroundWindow()))
        {
            PopupTiming.Log.Milestone("PopupDismissedAfterForegroundChange");
            Hide();
        }
    }

    private void ObserveClick(nuint message, Point point, nint candidate)
    {
        const nuint LeftDown = 0x0201;
        const nuint LeftUp = 0x0202;
        if (!IsOpen || externalDialogs != 0)
            return;

        if (message == LeftUp)
        {
            if (trayPress)
                CheckForegroundAfter(TimeSpan.FromMilliseconds(400));
            return;
        }

        // The current bounds can differ from the opening anchor after an
        // overflow flyout closes or Explorer reflows the notification icons.
        if (message == LeftDown && IsExplorerWindow(candidate) &&
            TrayBounds()?.Contains(point.X, point.Y) == true)
        {
            trayPress = true;
            CheckForegroundAfter(TimeSpan.FromSeconds(2));
            return;
        }

        trayPress = false;
        if (!IsPanelWindow(candidate))
            Hide();
    }

    private static bool IsExplorerWindow(nint candidate)
    {
        if (candidate == 0)
            return false;
        GetWindowThreadProcessId(GetShellWindow(), out var shellProcess);
        GetWindowThreadProcessId(candidate, out var candidateProcess);
        return shellProcess != 0 && candidateProcess == shellProcess;
    }

    private bool IsPanelWindow(nint candidate)
    {
        if (candidate == 0)
            return false;
        const uint rootOwner = 3; // GA_ROOTOWNER
        if (GetAncestor(candidate, rootOwner) == hwnd)
            return true;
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
    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(nint hwnd, WindowProcedure callback, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(nint hwnd, WindowProcedure callback, nuint id);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint hwnd, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern nint SetWindowLongPtr(nint hwnd, int index, nint value);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint process);
    [DllImport("user32.dll")] private static extern nint GetShellWindow();
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint hwnd, uint flags);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(Point point, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Margins(int Left, int Right, int Top, int Bottom);

    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint hwnd, uint attribute, ref int value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmExtendFrameIntoClientArea(nint hwnd, ref Margins margins);
}
