using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Redlight.Output;
using static Redlight.Output.NativeMethods;

[SupportedOSPlatform("windows10.0.15063")]
internal sealed class DesktopSwatch : IDisposable
{
    private const int Origin = 48;
    private const int Size = 32;
    private readonly WindowProcedure procedure;
    private readonly string name = $"Redlight.Output.Tests.WhitePatch.{Guid.NewGuid():N}";
    private readonly nint instance = GetModuleHandle(0);
    private readonly nint previousDpiContext;
    private readonly nint window;
    private readonly int originX, originY;
    private uint color = 0xffffff;
    private bool leftDown;
    private int clicks;

    internal DesktopSwatch(bool startOffscreen = false, int originX = Origin, int originY = Origin)
    {
        this.originX = originX;
        this.originY = originY;
        procedure = WindowProc;
        previousDpiContext = SetThreadDpiAwarenessContext(-4);
        if (previousDpiContext == 0)
            throw new InvalidOperationException("The white patch could not enter per-monitor DPI awareness.");
        var registration = new WindowClass
        {
            Procedure = procedure, Instance = instance, Name = name, Brush = GetStockObject(0)
        };
        if (RegisterClass(in registration) == 0)
            throw new InvalidOperationException("The white patch could not register a window.");
        const uint showWithoutFocus = 0x08000080;
        int x = startOffscreen ? -30000 : originX;
        window = CreateWindowEx(showWithoutFocus, name, "Redlight output white patch", Popup,
            x, originY, Size, Size, 0, 0, instance, 0);
        if (window == 0 || !SetWindowPos(window, Topmost, x, originY, Size, Size, ShowWithoutActivating))
        {
            Dispose();
            throw new InvalidOperationException("The white patch could not be shown.");
        }
        UpdateWindow(window);
    }

    internal nint WaitForFilterAbove(string filterTitle, int processId)
    {
        var timer = Stopwatch.StartNew();
        var title = new System.Text.StringBuilder(64);
        do
        {
            var visited = new HashSet<nint>();
            for (nint above = GetWindow(window, 3); above != 0 && visited.Add(above); above = GetWindow(above, 3))
            {
                GetWindowThreadProcessId(above, out uint process);
                if (process != processId || GetWindowText(above, title, title.Capacity) == 0 ||
                    title.ToString() != filterTitle)
                    continue;
                return above;
            }
            Thread.Sleep(25);
        } while (timer.Elapsed < TimeSpan.FromSeconds(4));
        throw new InvalidOperationException("The filter did not regain its position above the topmost swatch.");
    }

    internal void MoveIntoFilteredArea(string filterTitle, int processId)
    {
        // Let the offscreen show notification settle. The move preserves Z-order
        // so the filter has to react when the existing window enters its area.
        Thread.Sleep(400);
        const uint noActivateOrReorder = 0x0014;
        if (!SetWindowPos(window, 0, originX, originY, Size, Size, noActivateOrReorder))
            throw new InvalidOperationException("The offscreen swatch could not move into the sample.");
        WaitForFilterAbove(filterTitle, processId);
    }

    internal static void RunClickTarget(int filterProcess)
    {
        using var swatch = new DesktopSwatch(startOffscreen: true);
        swatch.SetColor(ClickTargetColor);
        swatch.MoveIntoFilteredArea("Redlight display tint", filterProcess);
        Console.WriteLine(swatch.window);
        while (swatch.clicks == 0 && GetMessage(out var message, 0, 0, 0) > 0)
            DispatchMessage(in message);
        Console.WriteLine(swatch.clicks);
    }

    internal const uint ClickTargetColor = 0x00dca050;

    internal static void ClickTarget(nint target, Action waitForDelivery)
    {
        var point = new Point(Origin + Size / 2, Origin + Size / 2);
        if (!GetCursorPos(out var previous))
            throw new InvalidOperationException("The fixture could not read the cursor position.");
        try
        {
            if (WindowFromPoint(point) != target || !SetCursorPos(point.X, point.Y))
                throw new InvalidOperationException("The tint changed the cross-process swatch hit-test target.");
            const uint leftButtonDown = 0x0002, leftButtonUp = 0x0004;
            mouse_event(leftButtonDown, 0, 0, 0, 0);
            mouse_event(leftButtonUp, 0, 0, 0, 0);
            waitForDelivery();
        }
        finally { SetCursorPos(previous.X, previous.Y); }
    }

    internal void SetColor(uint colorRef)
    {
        color = colorRef;
        InvalidateRect(window, 0, true);
        UpdateWindow(window);
    }

    private nint WindowProc(nint handle, uint message, nuint wParam, nint lParam)
    {
        const uint leftButtonDown = 0x0201, leftButtonUp = 0x0202;
        if (message == leftButtonDown)
            leftDown = true;
        if (message == leftButtonUp && leftDown)
        {
            leftDown = false;
            clicks++;
        }
        if (message == WmEraseBackground)
        {
            nint dc = (nint)wParam;
            var bounds = new Rect(0, 0, Size, Size);
            SetDCBrushColor(dc, color);
            FillRect(dc, in bounds, GetStockObject(18));
            return 1;
        }
        return DefWindowProc(handle, message, wParam, lParam);
    }

    internal uint WaitFor(Func<uint, bool> expected)
    {
        var timeout = Stopwatch.StartNew();
        uint pixel;
        do
        {
            DwmFlush();
            pixel = Capture();
            if (expected(pixel))
                return pixel;
            Thread.Sleep(30);
        }
        while (timeout.Elapsed < TimeSpan.FromSeconds(4));
        throw new InvalidOperationException($"Desktop capture did not show the expected effect. Last COLORREF was 0x{pixel:X8}.");
    }

    private uint Capture()
    {
        nint desktop = GetDC(0);
        nint copy = CreateCompatibleDC(desktop);
        nint bitmap = CreateCompatibleBitmap(desktop, 1, 1);
        nint before = SelectObject(copy, bitmap);
        try
        {
            const uint captureLayeredWindows = 0x40CC0020;
            int x = originX + Size / 2, y = originY + Size / 2;
            if (!BitBlt(copy, 0, 0, 1, 1, desktop, x, y, captureLayeredWindows))
                throw new InvalidOperationException("CAPTUREBLT could not sample the white patch.");
            return GetPixel(copy, 0, 0);
        }
        finally
        {
            SelectObject(copy, before);
            DeleteObject(bitmap);
            DeleteDC(copy);
            ReleaseDC(0, desktop);
        }
    }

    public void Dispose()
    {
        if (window != 0)
            DestroyWindow(window);
        UnregisterClass(name, instance);
        SetThreadDpiAwarenessContext(previousDpiContext);
    }

    [DllImport("user32.dll")]
    internal static extern nint GetForegroundWindow();

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Point(int X, int Y);

    [DllImport("user32.dll")]
    internal static extern bool IsWindow(nint window);
    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(Point point);
    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")]
    private static extern void mouse_event(uint flags, uint x, uint y, uint data, nuint extraInfo);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint window, System.Text.StringBuilder title, int count);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint process);

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();
    [DllImport("user32.dll")]
    private static extern nint GetDC(nint window);
    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint window, nint dc);
    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleBitmap(nint dc, int width, int height);
    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint dc, nint value);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint value);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")]
    private static extern uint GetPixel(nint dc, int x, int y);
    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(nint dest, int x, int y, int width, int height, nint source, int sx, int sy, uint op);
}
