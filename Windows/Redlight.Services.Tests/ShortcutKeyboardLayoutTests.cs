using System.Runtime.InteropServices;
using Redlight.Services;

internal static class ShortcutKeyboardLayoutTests
{
    private const HotkeyModifiers AltGr = HotkeyModifiers.Control | HotkeyModifiers.Alt;
    private const string AltGrError = "This shortcut types a character with AltGr on the active keyboard layout.";

    internal static void Run()
    {
        if (!Environment.UserInteractive)
            throw new InvalidOperationException("Run this opt-in fixture on a disposable interactive Windows desktop.");

        nint foreground = GetForegroundWindow();
        uint foregroundThread = GetWindowThreadProcessId(foreground, out _);
        nint foregroundLayout = GetKeyboardLayout(foregroundThread);
        nint window = CreateWindowEx(0, "STATIC", "Redlight keyboard layout fixture", 0x10cf0000,
            40, 40, 400, 140, 0, 0, 0, 0);
        Require(window != 0, "Could not create the independent keyboard fixture window.");
        try
        {
            SetForegroundWindow(window);
            for (int attempt = 0; GetForegroundWindow() != window && attempt < 20; attempt++)
                Thread.Sleep(25);
            Require(GetForegroundWindow() == window, "Fixture window could not acquire foreground focus. No layouts were loaded.");
            TestLayouts(window);
        }
        finally
        {
            if (foreground != 0)
                SetForegroundWindow(foreground);
            DestroyWindow(window);
            Require(GetKeyboardLayout(foregroundThread) == foregroundLayout,
                "The original foreground thread's keyboard layout changed.");
        }
    }

    private static void TestLayouts(nint window)
    {
        nint baseline = GetKeyboardLayout(0);
        var initialLayouts = Layouts();
        Console.WriteLine($"Initial active layout 0x{baseline:X}; loaded layouts: {FormatLayouts(initialLayouts)}.");
        foreach (var (name, id, character) in new[]
        {
            ("US", "00000409", (char?)null),
            ("German", "00000407", '@'),
            ("Polish (Programmers)", "00000415", 'ą'),
            ("US-International", "00020409", 'á')
        })
        {
            Require(GetForegroundWindow() == window, "The fixture lost focus before loading a layout.");
            nint layout = LoadKeyboardLayout(id, 0);
            if (layout == 0)
                throw new InvalidOperationException($"{name} keyboard layout {id} could not be loaded ({Marshal.GetLastPInvokeError()}).");
            try
            {
                if (GetKeyboardLayout(0) != layout)
                    Require(ActivateKeyboardLayout(layout, 0) != 0, $"Could not activate fixture layout {name}.");
                Require(GetForegroundWindow() == window && GetKeyboardLayout(GetWindowThreadProcessId(window, out _)) == layout,
                    $"The fixture does not own the expected foreground layout {name}.");
                if (character is { } text)
                {
                    short encoded = VkKeyScanEx(text, layout);
                    Require(encoded != -1 && ((encoded >> 8) & 6) == 6, $"{name} does not map U+{(int)text:X4} through AltGr.");
                    var modifiers = AltGr | ((encoded & 0x100) != 0 ? HotkeyModifiers.Shift : 0);
                    var binding = new HotkeyBinding(DesktopAction.Toggle, modifiers, (uint)(encoded & 0xff));
                    Require(binding.ValidationError() == AltGrError, $"{name} allowed AltGr U+{(int)text:X4}.");
                }
                else
                {
                    Require(new HotkeyBinding(DesktopAction.Toggle, AltGr, 'A').ValidationError() is null,
                        "US rejected Ctrl+Alt+A even though AltGr does not type a character.");
                }

                Require(new HotkeyBinding(DesktopAction.Toggle, AltGr, 0x79).ValidationError() is null,
                    $"{name} rejected Ctrl+Alt+F10, which has no character translation.");
                foreach (var binding in HotkeyBinding.Suggested)
                    Require(binding.ValidationError() is null, $"{name} rejected suggested action {binding.Action}.");
                Console.WriteLine($"{name} ({id}, HKL 0x{layout:X}): AltGr policy and {HotkeyBinding.Suggested.Count} suggested bindings passed.");
            }
            finally
            {
                if (GetKeyboardLayout(0) != baseline)
                    Require(ActivateKeyboardLayout(baseline, 0) != 0, $"Could not restore layout 0x{baseline:X}.");
                if (!initialLayouts.Contains(layout) && Layouts().Contains(layout))
                    Require(UnloadKeyboardLayout(layout), $"Could not release fixture layout {name} ({Marshal.GetLastPInvokeError()}).");
                Require(GetKeyboardLayout(0) == baseline && Layouts().ToHashSet().SetEquals(initialLayouts),
                    "The fixture changed the active layout or left a loaded layout behind.");
            }
        }

        Console.WriteLine($"Restored active layout 0x{GetKeyboardLayout(0):X}; loaded layouts: {FormatLayouts(Layouts())}.");
    }

    private static string FormatLayouts(IEnumerable<nint> layouts) => string.Join(", ", layouts.Select(layout => $"0x{layout:X}"));

    private static nint[] Layouts()
    {
        var layouts = new nint[GetKeyboardLayoutList(0, null)];
        int count = GetKeyboardLayoutList(layouts.Length, layouts);
        return layouts[..count];
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    [DllImport("user32", EntryPoint = "LoadKeyboardLayoutW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern nint LoadKeyboardLayout(string id, uint flags);
    [DllImport("user32", SetLastError = true)]
    private static extern bool UnloadKeyboardLayout(nint layout);
    [DllImport("user32")]
    private static extern nint ActivateKeyboardLayout(nint layout, uint flags);
    [DllImport("user32")]
    private static extern nint GetKeyboardLayout(uint threadId);
    [DllImport("user32")]
    private static extern int GetKeyboardLayoutList(int count, [Out] nint[]? layouts);
    [DllImport("user32", EntryPoint = "VkKeyScanExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern short VkKeyScanEx(char character, nint layout);
    [DllImport("user32")]
    private static extern nint GetForegroundWindow();
    [DllImport("user32")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
    [DllImport("user32", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint CreateWindowEx(uint exStyle, string className, string title, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);
    [DllImport("user32")]
    private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32")]
    private static extern bool DestroyWindow(nint window);
}
