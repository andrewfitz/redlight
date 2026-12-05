namespace Redlight.Services;

public enum DesktopAction
{
    Open, Settings, TogglePause, Quit,
    Toggle, Warmer, Cooler, Dimmer, Brighter, ToggleAppearance, ToggleAdaptive,
    PresetDay, PresetWarm, PresetSunset, PresetNight, PresetLate,
    TrayToggle
}

public enum DesktopChange
{
    SessionEnding, SessionLock, SessionUnlock, DisplayChanged, Suspend, Resume,
    ForegroundChanged, SessionDisconnected, SessionConnected, DisplaySleeping, DisplayAwake, CloseRequested
}

[Flags]
public enum HotkeyModifiers : uint
{
    Alt = 1, Control = 2, Shift = 4, Windows = 8
}

public sealed record HotkeyBinding(DesktopAction Action, HotkeyModifiers Modifiers, uint VirtualKey)
{
    /// <summary>Gets the Windows key name from the foreground keyboard layout.</summary>
    public static string? LocalizedKeyName(uint virtualKey) =>
        OperatingSystem.IsWindows() ? ShortcutKeyboard.KeyName(virtualKey) : null;

    private const HotkeyModifiers AllModifiers =
        HotkeyModifiers.Alt | HotkeyModifiers.Control | HotkeyModifiers.Shift | HotkeyModifiers.Windows;

    public string? ValidationError(bool checkKeyboardLayout = true, bool allowPreviouslySupportedModifiers = false)
    {
        if (!Enum.IsDefined(Action) || Action is DesktopAction.Open or DesktopAction.Settings or DesktopAction.Quit or DesktopAction.TrayToggle)
            return "This action cannot be assigned a global shortcut.";
        bool functionKey = VirtualKey is >= 0x7c and <= 0x82;
        bool strongModifier = (Modifiers & (HotkeyModifiers.Control | HotkeyModifiers.Windows)) != 0;
        uint modifiers = (uint)Modifiers;
        bool enoughModifiers = strongModifier && (modifiers & (modifiers - 1)) != 0;
        bool allowedLegacyModifiers = allowPreviouslySupportedModifiers
            && ((Modifiers & (HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Windows)) != 0 || functionKey);
        if ((Modifiers & ~AllModifiers) != 0 || !enoughModifiers && !(functionKey && modifiers == 0) && !allowedLegacyModifiers)
            return "Use Control or the Windows key together with another modifier, or press F13–F19.";
        if (VirtualKey is < 0x08 or > 0xfe or 0x10 or 0x11 or 0x12 or 0x5b or 0x5c or 0x7b or >= 0xa0 and <= 0xa5)
            return "Choose a non-modifier key other than F12.";
        if ((VirtualKey, Modifiers) is (0x09 or 0x2e, HotkeyModifiers.Control | HotkeyModifiers.Alt)
            or (0x1b, HotkeyModifiers.Control | HotkeyModifiers.Shift)
            or (0x53, HotkeyModifiers.Windows | HotkeyModifiers.Shift))
            return "Windows reserves this shortcut.";
        if (checkKeyboardLayout && OperatingSystem.IsWindows() && ShortcutKeyboard.ProducesAltGrCharacter(this))
            return "This shortcut types a character with AltGr on the active keyboard layout.";
        return null;
    }

    public static IReadOnlyList<HotkeyBinding> Suggested { get; } = Array.AsReadOnly(new HotkeyBinding[]
    {
        new(DesktopAction.Toggle, HotkeyModifiers.Control | HotkeyModifiers.Shift, 'R'),
        new(DesktopAction.TogglePause, HotkeyModifiers.Control | HotkeyModifiers.Shift, 'P'),
        new(DesktopAction.Warmer, HotkeyModifiers.Control | HotkeyModifiers.Shift, 0xdb),
        new(DesktopAction.Cooler, HotkeyModifiers.Control | HotkeyModifiers.Shift, 0xdd),
        new(DesktopAction.Dimmer, HotkeyModifiers.Control | HotkeyModifiers.Shift, 0xbd),
        new(DesktopAction.Brighter, HotkeyModifiers.Control | HotkeyModifiers.Shift, 0xbb),
        new(DesktopAction.ToggleAppearance, HotkeyModifiers.Control | HotkeyModifiers.Shift, 'A')
    });
}

public sealed record HotkeyRegistrationFailure(HotkeyBinding Binding, string Reason);
