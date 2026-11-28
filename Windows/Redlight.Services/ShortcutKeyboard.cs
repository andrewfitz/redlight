using System.Runtime.InteropServices;

namespace Redlight.Services;

internal static class ShortcutKeyboard
{
    internal static bool IsDown(int key) => GetAsyncKeyState(key) < 0;

    internal static bool IsDown(HotkeyBinding binding)
    {
        var mods = binding.Modifiers;
        return IsDown((int)binding.VirtualKey)
            && (!mods.HasFlag(HotkeyModifiers.Control) || IsDown(0x11))
            && (!mods.HasFlag(HotkeyModifiers.Alt) || IsDown(0x12))
            && (!mods.HasFlag(HotkeyModifiers.Shift) || IsDown(0x10))
            && (!mods.HasFlag(HotkeyModifiers.Windows) || IsDown(0x5b) || IsDown(0x5c));
    }

    internal static (int Delay, int Interval) Repeat()
    {
        int delay = SystemParametersInfo(0x0016, 0, out uint rawDelay, 0) ? (int)Math.Min(rawDelay, 3) : 1;
        int speed = SystemParametersInfo(0x000a, 0, out uint rawSpeed, 0) ? (int)Math.Min(rawSpeed, 31) : 31;
        // Windows exposes four delays (250–1000 ms) and speeds between 2.5 and 30 steps per second.
        return (250 * (delay + 1), (int)Math.Round(1000 / (2.5 + speed * 27.5 / 31)));
    }

    [DllImport("user32")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32")] private static extern bool SystemParametersInfo(uint action, uint parameter, out uint value, uint flags);
}
