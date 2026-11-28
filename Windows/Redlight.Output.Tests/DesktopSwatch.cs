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
    private readonly WindowProcedure procedure = DefWindowProc;
    private readonly string name = $"Redlight.Output.Tests.WhitePatch.{Guid.NewGuid():N}";
    private readonly nint instance = GetModuleHandle(0);
    private readonly nint previousDpiContext;
    private readonly nint window;

    internal DesktopSwatch()
    {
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
        window = CreateWindowEx(showWithoutFocus, name, "Redlight output white patch", Popup,
            Origin, Origin, Size, Size, 0, 0, instance, 0);
        if (window == 0 || !SetWindowPos(window, Topmost, Origin, Origin, Size, Size, ShowWithoutActivating))
        {
            Dispose();
            throw new InvalidOperationException("The white patch could not be shown.");
        }
        UpdateWindow(window);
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

    private static uint Capture()
    {
        nint desktop = GetDC(0);
        nint copy = CreateCompatibleDC(desktop);
        nint bitmap = CreateCompatibleBitmap(desktop, 1, 1);
        nint before = SelectObject(copy, bitmap);
        try
        {
            const uint captureLayeredWindows = 0x40CC0020;
            int point = Origin + Size / 2;
            if (!BitBlt(copy, 0, 0, 1, 1, desktop, point, point, captureLayeredWindows))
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
