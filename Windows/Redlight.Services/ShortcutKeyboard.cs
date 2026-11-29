using System.Runtime.InteropServices;
using System.Text;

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

    internal static bool ProducesAltGrCharacter(HotkeyBinding binding)
    {
        if ((binding.Modifiers & ~HotkeyModifiers.Shift) != (HotkeyModifiers.Control | HotkeyModifiers.Alt))
            return false;

        nint layout = ForegroundLayout();
        var keys = new byte[256];
        keys[0x11] = keys[0xa2] = keys[0x12] = keys[0xa5] = 0x80;
        if (binding.Modifiers.HasFlag(HotkeyModifiers.Shift))
            keys[0x10] = keys[0xa0] = 0x80;
        keys[(int)binding.VirtualKey] = 0x80;
        var characters = new char[8];
        int count = ToUnicodeEx(binding.VirtualKey, MapVirtualKeyEx(binding.VirtualKey, 0, layout),
            keys, characters, characters.Length, 4, layout); // Do not change keyboard state.
        if (count < 0)
            return true;
        return characters.Take(count).Any(character => !char.IsControl(character));
    }

    internal static string? KeyName(uint key)
    {
        uint scanCode = MapVirtualKeyEx(key, 4, ForegroundLayout()); // MAPVK_VK_TO_VSC_EX
        if (scanCode == 0)
            return null;
        var name = new StringBuilder(64);
        int keyData = (int)((scanCode & 0xff) << 16);
        if ((scanCode >> 8) != 0)
            keyData |= 1 << 24;
        return GetKeyNameText(keyData, name, name.Capacity) > 0 ? name.ToString() : null;
    }

    private static nint ForegroundLayout()
    {
        uint foregroundThread = Native.GetWindowThreadProcessId(Native.GetForegroundWindow(), out _);
        return GetKeyboardLayout(foregroundThread);
    }

    internal static (int Delay, int Interval) Repeat()
    {
        int delay = SystemParametersInfo(0x0016, 0, out uint rawDelay, 0) ? (int)Math.Min(rawDelay, 3) : 1;
        int speed = SystemParametersInfo(0x000a, 0, out uint rawSpeed, 0) ? (int)Math.Min(rawSpeed, 31) : 31;
        // Windows exposes four delays (250–1000 ms) and speeds between 2.5 and 30 steps per second.
        return (250 * (delay + 1), (int)Math.Round(1000 / (2.5 + speed * 27.5 / 31)));
    }

    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetKeyNameText(int keyData, StringBuilder name, int capacity);
    [DllImport("user32")] private static extern nint GetKeyboardLayout(uint threadId);
    [DllImport("user32", EntryPoint = "MapVirtualKeyExW")] private static extern uint MapVirtualKeyEx(uint key, uint mode, nint layout);
    [DllImport("user32", ExactSpelling = true, CharSet = CharSet.Unicode)] private static extern int ToUnicodeEx(uint key, uint scanCode,
        byte[] keyState, [Out] char[] result, int capacity, uint flags, nint layout);
    [DllImport("user32")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32")] private static extern bool SystemParametersInfo(uint action, uint parameter, out uint value, uint flags);
}
