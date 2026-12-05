namespace Redlight.Services;

internal sealed class TrayPeekFrames
{
    // Bound the retained RT_ICON data to 17 × 16,936 bytes. Unusually large
    // taskbar icons still render through the regular path.
    internal const int MaximumSize = 64;

    private readonly byte[]?[] frames = new byte[2 * TrayPeekAnimation.GazeSteps + 1][];
    private (int Size, uint Foreground) appearance;

    // Callers pass a full-eye frame from TrayPeekAnimation. Its gaze is
    // quantized and the tint level does not affect the fully visible eyes.
    internal byte[] Render(int size, uint foreground, double gaze)
    {
        var nextAppearance = (size, foreground);
        if (nextAppearance != appearance)
        {
            Array.Clear(frames);
            appearance = nextAppearance;
        }

        int index = (int)(gaze * TrayPeekAnimation.GazeSteps) + TrayPeekAnimation.GazeSteps;
        return frames[index] ??= TrayGlyph.Draw(TrayLevel.Off, size, foreground, peekMix: 1, gaze: gaze);
    }
}
