using Redlight.Engine;
using Redlight.MonitorEffects;

internal static class MonitorColorMatrixTests
{
    internal static void Run()
    {
        var neutral = new DisplayEffect("source", true, 100, 100, 100, false);
        var input = new[] { .8f, .4f, .2f, .7f, 1f };
        float gray = .2126f * input[0] + .7152f * input[1] + .0722f * input[2];
        Require(!MonitorColorMatrix.IsNeeded(neutral), "Identity takes no compositor surface.");
        Check(neutral, input, input);

        var tint = neutral with { Color = 75, Whitepoint = 40 };
        Check(tint, [1, 1, 1, 1, 1], [.55f, .4125f, .275f, 1, 1]);
        Check(tint, [0, 0, 0, .7f, 1], [0, 0, 0, .7f, 1]);
        Check(tint, input, [.55f * input[0], .4125f * input[1], .275f * input[2], input[3], 1]);
        Check(tint with { Saturation = 0 }, input, [.55f * gray, .4125f * gray, .275f * gray, input[3], 1]);
        Check(tint with { Saturation = 0, Inverted = true }, input,
            [.55f * (1 - gray), .4125f * (1 - gray), .275f * (1 - gray), input[3], 1]);

        const float fractionalSaturation = .9975f;
        var nearNeutral = tint with { Saturation = 99.75 };
        float Mix(float value) => value * fractionalSaturation + gray * (1 - fractionalSaturation);
        Check(nearNeutral, input, [.55f * Mix(input[0]), .4125f * Mix(input[1]), .275f * Mix(input[2]), input[3], 1]);
        Check(nearNeutral, [0, 0, 0, .7f, 1], [0, 0, 0, .7f, 1]);

        var paused = tint with { Enabled = false, Saturation = 0 };
        Require(!MonitorColorMatrix.IsNeeded(paused), "Pausing clears tint, whitepoint and saturation.");
        Check(paused, input, input);
        var pausedInverted = paused with { Inverted = true };
        Require(MonitorColorMatrix.IsNeeded(pausedInverted), "Paused displays retain their inversion setting.");
        Check(pausedInverted, input, [1 - input[0], 1 - input[1], 1 - input[2], input[3], 1]);
        Console.WriteLine("Per-display compositor matrices passed.");
    }

    private static void Check(DisplayEffect effect, ReadOnlySpan<float> input, ReadOnlySpan<float> expected)
    {
        Span<float> matrix = stackalloc float[MonitorColorMatrix.CoefficientCount];
        MonitorColorMatrix.Write(effect, matrix);
        for (int channel = 0; channel < 5; channel++)
        {
            float value = 0;
            for (int component = 0; component < 5; component++)
                value += input[component] * matrix[component * 5 + channel];
            Require(Math.Abs(value - expected[channel]) < .00001f,
                $"Unexpected compositor channel {channel} for {effect}: expected {expected[channel]}, received {value}.");
        }
    }

    private static void Require(bool pass, string message)
    {
        if (!pass)
            throw new InvalidOperationException(message);
    }
}
