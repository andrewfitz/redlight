namespace RedlightShell;

internal enum TrayEdge { Bottom, Top, Left, Right }

internal readonly record struct ScreenBounds(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
    public int CenterX => Left + Width / 2;
    public int CenterY => Top + Height / 2;
    public bool Contains(int x, int y) => x >= Left && x < Right && y >= Top && y < Bottom;
}

internal readonly record struct TrayPopupPlacement(ScreenBounds Bounds, TrayEdge Edge)
{
    public static TrayPopupPlacement Fit(ScreenBounds monitor, ScreenBounds work, ScreenBounds? anchor,
        ScreenBounds? taskbar, int width, int height, int inset)
    {
        inset = Math.Min(inset, Math.Max(0, (Math.Min(work.Width, work.Height) - 1) / 2));
        var icon = anchor is { } candidate &&
            (taskbar is not { } bar || bar.Contains(candidate.CenterX, candidate.CenterY))
            ? anchor : null;
        var edge = icon is { } docked ? NearestEdge(monitor, docked) :
            taskbar is { } taskbarBounds ? TaskbarEdge(taskbarBounds, monitor) :
            work.Bottom < monitor.Bottom ? TrayEdge.Bottom :
            work.Top > monitor.Top ? TrayEdge.Top :
            work.Right < monitor.Right ? TrayEdge.Right :
            work.Left > monitor.Left ? TrayEdge.Left : TrayEdge.Bottom;

        var startX = work.Left + inset;
        var endX = work.Right - inset;
        var startY = work.Top + inset;
        var endY = work.Bottom - inset;
        if (icon is { } target)
        {
            // The icon can be inside the work area when the taskbar auto-hides.
            switch (edge)
            {
                case TrayEdge.Top when target.Bottom < endY: startY = Math.Max(startY, target.Bottom); break;
                case TrayEdge.Bottom when target.Top > startY: endY = Math.Min(endY, target.Top); break;
                case TrayEdge.Left when target.Right < endX: startX = Math.Max(startX, target.Right); break;
                case TrayEdge.Right when target.Left > startX: endX = Math.Min(endX, target.Left); break;
            }
        }

        width = Math.Clamp(width, 1, endX - startX);
        height = Math.Clamp(height, 1, endY - startY);
        int x = edge switch
        {
            TrayEdge.Left => startX,
            TrayEdge.Right => endX - width,
            _ => Math.Clamp(icon?.CenterX - width / 2 ?? endX - width, startX, endX - width),
        };
        int y = edge switch
        {
            TrayEdge.Top => startY,
            TrayEdge.Bottom => endY - height,
            _ => Math.Clamp(icon?.CenterY - height / 2 ?? endY - height, startY, endY - height),
        };
        return new(new(x, y, x + width, y + height), edge);
    }

    private static TrayEdge TaskbarEdge(ScreenBounds taskbar, ScreenBounds monitor) =>
        taskbar.Width >= taskbar.Height
            ? taskbar.CenterY < monitor.CenterY ? TrayEdge.Top : TrayEdge.Bottom
            : taskbar.CenterX < monitor.CenterX ? TrayEdge.Left : TrayEdge.Right;

    private static TrayEdge NearestEdge(ScreenBounds monitor, ScreenBounds icon)
    {
        var edge = TrayEdge.Bottom;
        var distance = Math.Abs(monitor.Bottom - icon.CenterY);
        if (Math.Abs(icon.CenterY - monitor.Top) < distance)
            (edge, distance) = (TrayEdge.Top, Math.Abs(icon.CenterY - monitor.Top));
        if (Math.Abs(icon.CenterX - monitor.Left) < distance)
            (edge, distance) = (TrayEdge.Left, Math.Abs(icon.CenterX - monitor.Left));
        if (Math.Abs(monitor.Right - icon.CenterX) < distance)
            edge = TrayEdge.Right;
        return edge;
    }
}
