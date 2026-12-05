namespace RedlightShell;

internal static class PaletteLuminance
{
    private static readonly double[] srgb = new double[256];
    private static readonly double[] late = new double[256];

    static PaletteLuminance()
    {
        // Late's 7% white point on the output scale (0.25 + 0.75 x 0.07), as on the Mac.
        const double lateWhitepoint = 0.3025;
        var lateWhite = Linear(lateWhitepoint);
        for (int channel = 0; channel < srgb.Length; channel++)
        {
            var encoded = channel / 255.0;
            srgb[channel] = Linear(encoded);
            // Late leaves only red and applies the preset's white-point curve.
            var rest = 1 - encoded;
            late[channel] = Linear(encoded * (lateWhitepoint + (1 - lateWhitepoint) * rest * rest)) / lateWhite;
        }
    }

    public static double Srgb(byte red, byte green, byte blue) =>
        0.2126 * srgb[red] + 0.7152 * srgb[green] + 0.0722 * srgb[blue];

    public static double Late(byte red) => late[red];

    private static double Linear(double value) =>
        value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
}
