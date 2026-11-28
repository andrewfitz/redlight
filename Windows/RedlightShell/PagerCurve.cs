namespace RedlightShell;

internal static class PagerCurve
{
    internal const float X1 = 0.2f;
    internal const float Y1 = 0.9f;
    internal const float X2 = 0.25f;

    internal static float Travel(double width, bool forward) => (float)(forward ? width : -width);

    internal static double Ease(double progress)
    {
        if (progress <= 0 || progress >= 1)
            return Math.Clamp(progress, 0, 1);

        // The window and its composition visuals follow the same cubic timing curve.
        double low = 0;
        double high = 1;
        for (int i = 0; i < 20; i++)
        {
            double midpoint = (low + high) / 2;
            if (Cubic(midpoint, X1, X2) < progress)
                low = midpoint;
            else
                high = midpoint;
        }
        return Cubic((low + high) / 2, Y1, 1);
    }

    private static double Cubic(double time, double first, double second)
    {
        double remaining = 1 - time;
        return 3 * remaining * remaining * time * first + 3 * remaining * time * time * second + time * time * time;
    }
}
