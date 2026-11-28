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
    ForegroundChanged, SessionDisconnected, SessionConnected, DisplaySleeping, DisplayAwake
}

[Flags]
public enum HotkeyModifiers : uint
{
    Alt = 1, Control = 2, Shift = 4, Windows = 8
}

public sealed record HotkeyBinding(DesktopAction Action, HotkeyModifiers Modifiers, uint VirtualKey)
{
    public static IReadOnlyList<HotkeyBinding> Suggested { get; } = Array.AsReadOnly(new HotkeyBinding[]
    {
        new(DesktopAction.Toggle, HotkeyModifiers.Control | HotkeyModifiers.Alt, 'R'),
        new(DesktopAction.TogglePause, HotkeyModifiers.Control | HotkeyModifiers.Alt, 'P'),
        new(DesktopAction.Warmer, HotkeyModifiers.Control | HotkeyModifiers.Alt, 0xdb),
        new(DesktopAction.Cooler, HotkeyModifiers.Control | HotkeyModifiers.Alt, 0xdd),
        new(DesktopAction.Dimmer, HotkeyModifiers.Control | HotkeyModifiers.Alt, 0xbd),
        new(DesktopAction.Brighter, HotkeyModifiers.Control | HotkeyModifiers.Alt, 0xbb),
        new(DesktopAction.ToggleAppearance, HotkeyModifiers.Control | HotkeyModifiers.Alt, 'A')
    });
}

public sealed record HotkeyRegistrationFailure(HotkeyBinding Binding, string Reason);
