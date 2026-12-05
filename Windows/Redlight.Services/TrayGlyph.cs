using System.Buffers.Binary;

namespace Redlight.Services;

public enum TrayLevel
{
    Off, Clear, Low, Mid, Deep, Inverted
}

/// <summary>The sun and sea from the Mac menu-bar icon, drawn into a Windows icon image.</summary>
public static class TrayGlyph
{
    public static TrayLevel Level(bool showsTint, bool inverted, int colorPercent)
    {
        if (!showsTint)
            return inverted ? TrayLevel.Inverted : TrayLevel.Off;

        return colorPercent switch
        {
            <= 33 => TrayLevel.Deep,
            <= 66 => TrayLevel.Mid,
            <= 99 => TrayLevel.Low,
            _ => TrayLevel.Clear
        };
    }

    internal static string Description(TrayLevel level) => level switch
    {
        TrayLevel.Clear => "Active, no color filter",
        TrayLevel.Low => "Active, light filter",
        TrayLevel.Mid => "Active, medium filter",
        TrayLevel.Deep => "Active, deepest filter",
        TrayLevel.Inverted => "Active, colors inverted",
        _ => "Inactive"
    };

    private const int HeaderSize = 40;
    private const int Samples = 8;

    internal static byte[] Draw(TrayLevel level, int size, uint foreground, double peekMix = 0, double gaze = 0)
    {
        // An RT_ICON image contains a 32-bit bottom-up BGRA DIB and a 1-bit AND mask.
        int maskStride = (size + 31) / 32 * 4;
        int maskStart = HeaderSize + size * size * 4;
        var image = new byte[maskStart + maskStride * size];
        BinaryPrimitives.WriteInt32LittleEndian(image, HeaderSize);
        BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(4), size);
        BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(8), size * 2);
        BinaryPrimitives.WriteInt16LittleEndian(image.AsSpan(12), 1);
        BinaryPrimitives.WriteInt16LittleEndian(image.AsSpan(14), 32);

        int lines = level switch { TrayLevel.Low => 1, TrayLevel.Mid => 2, TrayLevel.Deep => 3, _ => 0 };
        double sunRadius = lines == 0 ? 7.5 : 7.25 - 0.5 * lines;
        double seaReach = 7.5 + 0.5 * lines;
        double sunBottom = lines == 0 ? 0 : 5.5 + (lines - 1) * 3;

        double shown = peekMix * peekMix * (3 - 2 * peekMix);
        double sunScale = 1 / (1 - 0.4 * shown);
        double eyeScale = 1 / (0.6 + 0.4 * shown);

        for (int row = 0; row < size; row++)
        for (int column = 0; column < size; column++)
        {
            double alpha = 0;
            for (int sy = 0; sy < Samples; sy++)
            for (int sx = 0; sx < Samples; sx++)
            {
                double x = Coordinate(column, sx);
                double y = Coordinate(row, sy);
                double sampleOpacity = 0;
                if (shown < 1)
                {
                    double dx = (x - 9) * sunScale;
                    double dy = (y - 9) * sunScale;
                    double sunY = dy + 9;
                    if (sunY >= sunBottom)
                    {
                        if (dx * dx + dy * dy <= sunRadius * sunRadius)
                            sampleOpacity = 1 - shown;
                    }
                    else if ((sunY < 4 || (sunY - 4) % 3 >= 1.5)
                        && dx * dx / (seaReach * seaReach) + dy * dy / (7.5 * 7.5) <= 1)
                    {
                        sampleOpacity = (1 - shown) * 0.4;
                    }
                }

                if (shown > 0)
                {
                    double eyeX = (x - 9) * eyeScale + (x < 9 ? 4.4 : -4.4);
                    double eyeY = (y - 9) * eyeScale;
                    double eye = eyeX * eyeX / (3.6 * 3.6) + eyeY * eyeY / (5.75 * 5.75);
                    double pupilX = eyeX - gaze * 1.1;
                    double pupilY = eyeY + 0.9;
                    if (eye <= 1 && pupilX * pupilX + pupilY * pupilY > 1.9 * 1.9)
                        sampleOpacity += (1 - sampleOpacity) * shown;
                }
                alpha += sampleOpacity;
            }

            byte opacity = (byte)Math.Round(alpha * 255 / (Samples * Samples));
            if (opacity == 0)
            {
                image[maskStart + row * maskStride + column / 8] |= (byte)(0x80 >> (column % 8));
                continue;
            }

            int pixel = HeaderSize + (row * size + column) * 4;
            // GetSysColor and the taskbar palette use COLORREF (0x00BBGGRR).
            image[pixel] = (byte)(foreground >> 16);
            image[pixel + 1] = (byte)(foreground >> 8);
            image[pixel + 2] = (byte)foreground;
            image[pixel + 3] = opacity;
        }
        return image;

        double Coordinate(int pixel, int sample) => (pixel + (sample + 0.5) / Samples) * 18 / size;
    }
}
