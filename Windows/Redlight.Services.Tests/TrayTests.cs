using Redlight.Services;

internal static class TrayTests
{
    internal static void Run()
    {
        Check(TrayGlyph.Level(false, false, 0) == TrayLevel.Off, "A hidden tint must be off.");
        Check(TrayGlyph.Level(false, true, 0) == TrayLevel.Inverted, "Inversion alone must show a whole sun.");
        foreach (var (percent, expected) in new[]
        {
            (100, TrayLevel.Clear), (99, TrayLevel.Low), (67, TrayLevel.Low),
            (66, TrayLevel.Mid), (34, TrayLevel.Mid), (33, TrayLevel.Deep), (0, TrayLevel.Deep)
        })
            Check(TrayGlyph.Level(true, true, percent) == expected, $"Wrong tray level at {percent}%.");

        CheckPeekAnimation();
        CheckPeekGeometry();
        CheckPeekFrameReuse();

        foreach (int size in new[] { 16, 20, 24, 32, 48 })
        {
            var off = TrayGlyph.Draw(TrayLevel.Off, size, 0xffffff);
            var eyes = TrayGlyph.Draw(TrayLevel.Off, size, 0xffffff, peekMix: 1);
            Check(!off.SequenceEqual(eyes), "Peeking replaces the sun with eyes.");
            foreach (var level in new[] { TrayLevel.Clear, TrayLevel.Inverted })
                Check(off.SequenceEqual(TrayGlyph.Draw(level, size, 0xffffff)), "Whole suns must share a silhouette.");

            var light = TrayGlyph.Draw(TrayLevel.Deep, size, 0xffffff);
            var dark = TrayGlyph.Draw(TrayLevel.Deep, size, 0);
            int offset = 40 + ((size * 5 / 6) * size + size / 2) * 4;
            Check(off[offset + 3] > 200, $"The whole sun lost its crown at {size}px.");
            offset = 40 + ((size * 3 / 4) * size + size / 2) * 4;
            Check(light[offset] == 255 && dark[offset] == 0 && light[offset + 3] == dark[offset + 3],
                $"Foreground color changed the {size}px silhouette.");
            for (int slit = 0; slit < 3; slit++)
            {
                double center = (4.75 + 3 * slit) * size / 18;
                int row = (int)center;
                offset = 40 + (row * size + size / 2) * 4 + 3;
                Check(light[offset] <= 32, $"The {size}px sun lost slit {slit + 1}.");
            }
            int mask = 40 + size * size * 4;
            Check((light[mask] & 0x80) != 0, $"The {size}px icon mask must hide the transparent corner.");
        }

        Check(TrayNotification.IsActivation(true, 0, 0x10400), "Primary selection must toggle a V4 icon.");
        Check(TrayNotification.IsActivation(true, 0, 0x10401), "Keyboard selection must toggle a V4 icon.");
        Check(TrayNotification.IsActivation(false, 1, 0x202), "Legacy left-button release must toggle the icon.");
        foreach (int message in new[] { 0x202, 0x204, 0x205, 0x7b, 0x207, 0x208 })
            Check(!TrayNotification.IsActivation(true, 0, 0x10000 | message), "Raw clicks and context menus must not toggle a V4 icon.");
        Check(!TrayNotification.IsActivation(true, 0, 0x20400), "Events for another icon must be ignored.");
        Check(!TrayNotification.IsActivation(false, 2, 0x202), "Legacy events for another icon must be ignored.");
        Check(!TrayNotification.IsActivation(false, 1, 0x205), "Legacy right-button release must not toggle.");
        Check(TrayNotification.IsContextMenu(false, 1, 0x205), "Legacy right-button release opens the menu.");
        Check(TrayNotification.IsContextMenu(true, 0, 0x1007b), "V4 WM_CONTEXTMENU opens the menu.");
        Check(!TrayNotification.IsContextMenu(true, 0, 0x2007b), "Context menus for another icon are ignored.");
    }

    private static void CheckPeekAnimation()
    {
        var peek = new TrayPeekAnimation();
        Check(!peek.IsRunning && peek.Frame == (0, 0), "An idle tray needs no animation.");
        peek.Set(true, true, 0);
        peek.Tick(50);
        Check(peek.Frame == (0.25, 0.375), "At 50 ms the sun should still be visible and the pupils should be moving right.");
        foreach (var (time, gaze) in new (long, double)[]
        {
            (200, 0.875), (450, 1), (900, 0), (1350, -1),
            (1800, 0), (2250, 1), (2700, 0), (3150, -1)
        })
        {
            peek.Tick(time);
            Check(peek.IsRunning && peek.Frame == (1, gaze), $"Unexpected held Peek frame at {time} ms.");
        }

        peek.Set(false, true, 3150);
        peek.Tick(3200);
        Check(peek.Frame == (0.75, -1), "Release must hold the pupils' last direction through the swap.");
        peek.Set(true, true, 3200);
        Check(peek.Frame == (0.75, -1), "A quick reversal must preserve the visible frame.");
        peek.Tick(3250);
        Check(peek.Frame == (1, -1), "Re-entering from 75% must take only the remaining 50 ms.");
        peek.Set(false, true, 3250);
        peek.Tick(3450);
        Check(!peek.IsRunning && peek.Frame == (0, 0), "The release must stop the timer when the sun is back.");
        peek.Set(true, true, 3500);
        peek.Tick(3550);
        Check(peek.Frame == (0.25, 0.375), "A new peek should start its gaze from the center.");
        peek.Set(false, true, 3550);
        peek.Tick(3600);
        Check(!peek.IsRunning && peek.Frame == (0, 0), "A partial entrance must reverse at the same speed.");

        peek.Set(true, false, 3650);
        Check(!peek.IsRunning && peek.Frame == (1, 0), "Reduce Motion should show centered eyes immediately.");
        peek.Set(false, false, 3651);
        Check(!peek.IsRunning && peek.Frame == (0, 0), "Reduce Motion should restore the sun immediately.");
        peek.Set(true, true, 3700);
        peek.Tick(4150);
        peek.Set(true, false, 4150);
        Check(!peek.IsRunning && peek.Frame == (1, 0), "Enabling Reduce Motion during Peek must center the pupils and stop the timer.");
    }

    private static void CheckPeekGeometry()
    {
        const int size = 72;
        const uint white = 0xffffff;
        byte[] sun = TrayGlyph.Draw(TrayLevel.Off, size, white);
        byte[] early = TrayGlyph.Draw(TrayLevel.Off, size, white, peekMix: 0.25);
        byte[] middle = TrayGlyph.Draw(TrayLevel.Off, size, white, peekMix: 0.5);
        byte[] centered = TrayGlyph.Draw(TrayLevel.Off, size, white, peekMix: 1);
        byte[] right = TrayGlyph.Draw(TrayLevel.Off, size, white, peekMix: 1, gaze: 1);
        byte[] left = TrayGlyph.Draw(TrayLevel.Off, size, white, peekMix: 1, gaze: -1);
        Check(Alpha(early, 36, 57) == 215 && Alpha(middle, 36, 57) == 128,
            "The sun opacity should follow smoothstep instead of a linear crossfade.");
        Check(Alpha(sun, 36, 63) == 255 && Alpha(middle, 36, 63) == 0,
            "The sun should shrink inward during the swap.");
        Check(Alpha(centered, 18, 56) == 255 && Alpha(middle, 18, 56) == 0,
            "The eyes should grow outward during the swap.");
        Check(Alpha(right, 28, 32) == 0 && Alpha(left, 28, 32) == 255,
            "The transparent pupil should follow the gaze direction.");

        static byte Alpha(byte[] image, int column, int row) => image[40 + (row * size + column) * 4 + 3];
    }

    private static void CheckPeekFrameReuse()
    {
        var frames = new TrayPeekFrames();
        foreach (int size in new[] { 16, 32, 48, TrayPeekFrames.MaximumSize })
        foreach (uint foreground in new uint[] { 0x001A7BF2, 0x00F0E0D0 })
        {
            for (int step = -TrayPeekAnimation.GazeSteps; step <= TrayPeekAnimation.GazeSteps; step++)
            {
                double gaze = (double)step / TrayPeekAnimation.GazeSteps;
                byte[] cached = frames.Render(size, foreground, gaze);
                foreach (var level in Enum.GetValues<TrayLevel>())
                {
                    byte[] original = TrayGlyph.Draw(level, size, foreground, peekMix: 1, gaze: gaze);
                    Check(cached.AsSpan().SequenceEqual(original), $"Cached {size}px Peek gaze {gaze} changed RT_ICON bytes for {level}.");
                }
                Check(ReferenceEquals(cached, frames.Render(size, foreground, gaze)), "A repeated full Peek frame should reuse its image buffer.");
            }
        }

        var center = frames.Render(16, 0x00F0E0D0, 0);
        Check(ReferenceEquals(center, frames.Render(16, 0x00F0E0D0, -0d)), "Signed zero must share the center gaze slot.");
        _ = frames.Render(32, 0x00F0E0D0, 0);
        Check(!ReferenceEquals(center, frames.Render(16, 0x00F0E0D0, 0)), "Changing DPI should evict the previous size.");

        center = frames.Render(16, 0x00F0E0D0, 0);
        _ = frames.Render(16, 0x001A7BF2, 0);
        Check(!ReferenceEquals(center, frames.Render(16, 0x00F0E0D0, 0)), "Changing the taskbar foreground should evict the previous palette.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }
}
