using System.Runtime.InteropServices;
using Redlight.Engine;

namespace Redlight.Output;

/// <summary>The premultiplied RGBA pixel for the linear scRGB composition swap chain.</summary>
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct HdrTint(Half Red, Half Green, Half Blue, Half Alpha)
{
    // Keep every channel representable as a finite FP16 value even with malformed driver data.
    internal const uint MaximumSdrWhiteLevel = 65_504_000;

    internal bool IsTransparent => Alpha == (Half)0;

    internal static HdrTint For(DisplayEffect effect, uint sdrWhiteLevel)
    {
        if (!effect.Enabled || sdrWhiteLevel is 0 or > MaximumSdrWhiteLevel)
            return default;

        double color = Math.Clamp(effect.Color, 0, 100) / 100.0;
        double whitepoint = 0.25 + 0.75 * Math.Clamp(effect.Whitepoint, 0, 100) / 100.0;
        double red = Linearize(whitepoint);
        double green = Linearize(whitepoint * color);
        double blue = Linearize(whitepoint * Math.Max(0, 2 * color - 1));
        double alpha = Math.Min(1 - blue, OverlayTint.MaximumOpacity / 255.0);
        double transmission = 1 - alpha;
        double referenceWhite = sdrWhiteLevel / 1000.0; // scRGB 1.0 is 80 nits.

        // Solve source-over for a reference-white patch. The residual backdrop preserves
        // local contrast and highlight headroom, while the overlay adds only linear light.
        return new((Half)(Math.Max(0, red - transmission) * referenceWhite),
            (Half)(Math.Max(0, green - transmission) * referenceWhite),
            (Half)(Math.Max(0, blue - transmission) * referenceWhite), (Half)alpha);
    }

    private static double Linearize(double srgb) =>
        srgb <= 0.04045 ? srgb / 12.92 : Math.Pow((srgb + 0.055) / 1.055, 2.4);
}
