using RedlightShell;

internal static class PagerCurveTests
{
    public static void Run()
    {
        if (PagerCurve.Travel(300, forward: true) != 300 || PagerCurve.Travel(240, forward: false) != -240)
            throw new InvalidOperationException("Pager travel must cover one measured pane width in each direction.");

        if (PagerCurve.Ease(0) != 0 || PagerCurve.Ease(1) != 1 || Math.Abs(PagerCurve.Ease(0.5) - 0.9567376) > 0.00001)
            throw new InvalidOperationException("Popup height must track the pane's cubic timing curve and settle at its exact endpoint.");

        double previous = 0;
        for (int frame = 1; frame <= 20; frame++)
        {
            double progress = PagerCurve.Ease(frame / 20d);
            if (progress <= previous || progress > 1)
                throw new InvalidOperationException("Pager motion must advance without overshooting the target height.");
            previous = progress;
        }
    }
}
