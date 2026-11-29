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

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }
}
