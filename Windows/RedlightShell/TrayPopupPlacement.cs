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

internal readonly record struct TrayPopupPlacement(ScreenBounds Bounds, TrayEdge Edge, int ArrowCenter)
{
    public static TrayPopupPlacement Fit(ScreenBounds monitor, ScreenBounds work, ScreenBounds? anchor,
        int width, int height, int arrow, int radius, int halfArrow, int inset)
    {
        inset = Math.Min(inset, Math.Max(0, (Math.Min(work.Width, work.Height) - 1) / 2));
        // A reserved taskbar identifies the edge even when the icon sits in Explorer's overflow flyout.
        var edge = work.Bottom < monitor.Bottom ? TrayEdge.Bottom :
            work.Top > monitor.Top ? TrayEdge.Top :
            work.Right < monitor.Right ? TrayEdge.Right :
            work.Left > monitor.Left ? TrayEdge.Left :
            anchor is ScreenBounds icon ? NearestEdge(monitor, icon) : TrayEdge.Bottom;
        var target = anchor ?? new ScreenBounds(work.Right - inset, work.Bottom - inset,
            work.Right - inset, work.Bottom - inset);
        var horizontal = edge is TrayEdge.Top or TrayEdge.Bottom;
        var startX = work.Left + inset;
        var endX = work.Right - inset;
        var startY = work.Top + inset;
        var endY = work.Bottom - inset;
        switch (edge)
        {
            case TrayEdge.Top: startY = Math.Max(startY, target.Bottom); break;
            case TrayEdge.Bottom: endY = Math.Min(endY, target.Top); break;
            case TrayEdge.Left: startX = Math.Max(startX, target.Right); break;
            case TrayEdge.Right: endX = Math.Min(endX, target.Left); break;
        }

        // An edge can differ from the overflow flyout's location. Use the entire work area
        // rather than creating an unusable one-pixel window if that leaves no useful space.
        if (endX - startX < Math.Min(width / 2, work.Width - 2 * inset))
            (startX, endX) = (work.Left + inset, work.Right - inset);
        if (endY - startY < Math.Min(height / 3, work.Height - 2 * inset))
            (startY, endY) = (work.Top + inset, work.Bottom - inset);
        width = Math.Max(1, Math.Min(width + (horizontal ? 0 : arrow), endX - startX));
        height = Math.Max(1, Math.Min(height + (horizontal ? arrow : 0), endY - startY));
        int x = edge switch
        {
            TrayEdge.Left => startX,
            TrayEdge.Right => endX - width,
            _ => Math.Clamp(target.CenterX - width / 2, startX, endX - width),
        };
        int y = edge switch
        {
            TrayEdge.Top => startY,
            TrayEdge.Bottom => endY - height,
            _ => Math.Clamp(target.CenterY - height / 2, startY, endY - height),
        };

        int span = horizontal ? width : height;
        int cornerClearance = Math.Min(radius + halfArrow, span / 2);
        int center = horizontal ? target.CenterX - x : target.CenterY - y;
        return new(new(x, y, x + width, y + height), edge,
            Math.Clamp(center, cornerClearance, span - cornerClearance));
    }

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
