using RedlightShell;

internal static class TrayPopupPlacementTests
{
    public static void Run()
    {
        var screen = new ScreenBounds(0, 0, 1920, 1080);
        Check("bottom taskbar",
            Fit(screen, new(0, 0, 1920, 1032), new(1780, 1042, 1804, 1066)),
            new(1615, 572, 1915, 1027), TrayEdge.Bottom, 177);

        Check("left taskbar on negative-coordinate display at 150% DPI",
            Fit(new(-1280, -160, 0, 864), new(-1224, -160, 0, 864), new(-1272, 698, -1236, 734),
                width: 450, height: 600, arrow: 12, radius: 18, halfArrow: 14, inset: 8),
            new(-1216, 256, -754, 856), TrayEdge.Left, 460);

        Check("top taskbar overflow icon",
            Fit(screen, new(0, 52, 1920, 1080), new(1720, 155, 1744, 179)),
            new(1582, 179, 1882, 634), TrayEdge.Top, 150);

        Check("right auto-hide taskbar with icon near the lower corner",
            Fit(screen, screen, new(1900, 1050, 1920, 1074)),
            new(1592, 628, 1900, 1075), TrayEdge.Right, 426);

        Check("short display clips viewport before covering taskbar",
            Fit(new(0, 0, 800, 300), new(0, 0, 800, 260), new(680, 265, 704, 289)),
            new(495, 5, 795, 255), TrayEdge.Bottom, 197);
    }

    private static TrayPopupPlacement Fit(ScreenBounds screen, ScreenBounds work, ScreenBounds icon,
        int width = 300, int height = 447, int arrow = 8, int radius = 12, int halfArrow = 9, int inset = 5)
        => TrayPopupPlacement.Fit(screen, work, icon, width, height, arrow, radius, halfArrow, inset);

    private static void Check(string description, TrayPopupPlacement got, ScreenBounds bounds, TrayEdge edge, int center)
    {
        var expected = new TrayPopupPlacement(bounds, edge, center);
        if (got != expected)
            throw new InvalidOperationException($"{description}: got {got}, expected {expected}.");
    }
}
