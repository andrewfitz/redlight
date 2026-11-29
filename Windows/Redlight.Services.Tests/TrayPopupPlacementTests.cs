using RedlightShell;

internal static class TrayPopupPlacementTests
{
    public static void Run()
    {
        var screen = new ScreenBounds(0, 0, 1920, 1080);
        Check("bottom taskbar",
            Fit(screen, new(0, 0, 1920, 1032), new(1780, 1042, 1804, 1066), new(0, 1032, 1920, 1080)),
            new(1615, 580, 1915, 1027), TrayEdge.Bottom);

        Check("left taskbar on negative-coordinate display at 150% DPI",
            Fit(new(-1280, -160, 0, 864), new(-1224, -160, 0, 864), new(-1272, 698, -1236, 734),
                new(-1280, -160, -1224, 864), width: 450, height: 600, inset: 8),
            new(-1216, 256, -766, 856), TrayEdge.Left);

        Check("top overflow icon falls back to the work-area corner",
            Fit(screen, new(0, 52, 1920, 1080), new(1720, 155, 1744, 179), new(0, 0, 1920, 52)),
            new(1615, 57, 1915, 504), TrayEdge.Top);

        Check("right auto-hide taskbar is preferred over an app bar on the bottom",
            Fit(screen, new(0, 0, 1920, 1030), new(1900, 932, 1920, 956), new(1890, 0, 1920, 1080)),
            new(1600, 578, 1900, 1025), TrayEdge.Right);

        Check("anchor takes precedence when taskbar bounds are unavailable",
            Fit(screen, new(0, 0, 1920, 1030), new(1900, 932, 1920, 956), null),
            new(1600, 578, 1900, 1025), TrayEdge.Right);

        Check("short display clips viewport before covering taskbar",
            Fit(new(0, 0, 800, 300), new(0, 0, 800, 260), new(680, 265, 704, 289), new(0, 260, 800, 300)),
            new(495, 5, 795, 255), TrayEdge.Bottom);

        Check("no tray information falls back to the work-area edge",
            Fit(screen, new(0, 0, 1880, 1080), null, null),
            new(1575, 628, 1875, 1075), TrayEdge.Right);
    }

    private static TrayPopupPlacement Fit(ScreenBounds screen, ScreenBounds work, ScreenBounds? icon,
        ScreenBounds? taskbar, int width = 300, int height = 447, int inset = 5)
        => TrayPopupPlacement.Fit(screen, work, icon, taskbar, width, height, inset);

    private static void Check(string description, TrayPopupPlacement got, ScreenBounds bounds, TrayEdge edge)
    {
        var expected = new TrayPopupPlacement(bounds, edge);
        if (got != expected)
            throw new InvalidOperationException($"{description}: got {got}, expected {expected}.");
    }
}
