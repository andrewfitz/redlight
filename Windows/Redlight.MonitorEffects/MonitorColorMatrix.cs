using Redlight.Engine;

namespace Redlight.MonitorEffects;

public static class MonitorColorMatrix
{
    public const int CoefficientCount = 25;

    public static void Write(DisplayEffect effect, Span<float> matrix)
    {
        if (matrix.Length != CoefficientCount)
            throw new ArgumentException("A Windows color effect has 25 coefficients.", nameof(matrix));

        matrix.Clear();
        float color = effect.Enabled ? (float)(Math.Clamp(effect.Color, 0, 100) / 100) : 1;
        float whitepoint = effect.Enabled ? .25f + .75f * (float)(Math.Clamp(effect.Whitepoint, 0, 100) / 100) : 1;
        float saturation = effect.Enabled ? (float)(Math.Clamp(effect.Saturation, 0, 100) / 100) : 1;
        ReadOnlySpan<float> luma = [.2126f, .7152f, .0722f];
        Span<float> gains = [whitepoint, color * whitepoint, Math.Max(0, 2 * color - 1) * whitepoint];
        float direction = effect.Inverted ? -1 : 1;

        // Windows uses row vectors: saturation precedes inversion and channel gain.
        for (int output = 0; output < 3; output++)
        {
            for (int input = 0; input < 3; input++)
            {
                float coefficient = luma[input] * (1 - saturation);
                if (input == output)
                    coefficient += saturation;
                matrix[input * 5 + output] = coefficient * gains[output] * direction;
            }
            if (effect.Inverted)
                matrix[20 + output] = gains[output];
        }
        matrix[18] = matrix[24] = 1;
    }

    public static bool IsNeeded(DisplayEffect effect) =>
        effect.Inverted || (effect.Enabled && (effect.Color < 100 || effect.Whitepoint < 100 || effect.Saturation < 100));
}
