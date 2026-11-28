using Redlight.Engine;

namespace Redlight.Output;

internal readonly record struct OverlayTint(byte Alpha, uint ColorRef)
{
    internal const byte MaximumOpacity = 217;

    internal static OverlayTint For(DisplayEffect effect)
    {
        if (!effect.Enabled)
            return default;

        double color = Math.Clamp(effect.Color, 0, 100) / 100.0;
        double whitepoint = 0.25 + 0.75 * Math.Clamp(effect.Whitepoint, 0, 100) / 100.0;
        double red = whitepoint;
        double green = color * whitepoint;
        double blue = Math.Max(0, 2 * color - 1) * whitepoint;
        double alpha = 1 - blue;

        // Approximate the reference white patch, retaining contrast for the underlying desktop.
        byte opacity = Math.Min(Quantize(alpha), MaximumOpacity);
        if (opacity == 0)
            return default;

        double opacityFraction = opacity / (double)byte.MaxValue;
        double contribution = 1 - opacityFraction;
        uint tintRed = Quantize((red - contribution) / opacityFraction);
        uint tintGreen = Quantize((green - contribution) / opacityFraction);
        uint tintBlue = Quantize((blue - contribution) / opacityFraction);
        return new(opacity, tintRed | (tintGreen << 8) | (tintBlue << 16));
    }

    private static byte Quantize(double fraction) =>
        (byte)Math.Round(Math.Clamp(fraction, 0, 1) * byte.MaxValue, MidpointRounding.AwayFromZero);
}
