using Redlight.Services;

if (args is ["--keyboard-layouts"])
{
    if (!OperatingSystem.IsWindows())
        throw new PlatformNotSupportedException("The native shortcut layout fixture requires Windows.");
    ShortcutKeyboardLayoutTests.Run();
    return;
}

TrayTests.Run();
if (OperatingSystem.IsWindows())
    LoginStartupTests.Run();
DeviceLocationRefreshTests.Run();
TrayPopupPlacementTests.Run();
PagerCurveTests.Run();
PauseCountdownTests.Run();

var pause = HotkeyBinding.Suggested.Single(binding => binding.Action == DesktopAction.TogglePause);
var warmer = HotkeyBinding.Suggested.Single(binding => binding.Action == DesktopAction.Warmer);
var toggle = HotkeyBinding.Suggested.Single(binding => binding.Action == DesktopAction.Toggle);
var down = new HashSet<HotkeyBinding>();
var actual = new List<ShortcutEvent>();
long now = 0;
bool escape = false;
var detector = new ShortcutGestures(actual.Add, () => now, down.Contains, () => escape, () => (250, 40));

void Expect(params ShortcutGesture[] expected)
{
    if (!actual.Select(item => item.Gesture).SequenceEqual(expected))
        throw new Exception($"Expected [{string.Join(", ", expected)}], received [{string.Join(", ", actual)}].");
    actual.Clear();
}

void Press(int id, HotkeyBinding binding)
{
    down.Add(binding);
    detector.Press(id, binding);
}

void Release(HotkeyBinding binding, int elapsed)
{
    down.Remove(binding);
    now += elapsed;
    detector.Watch();
}

// A queued WM_HOTKEY can arrive after the complete key press.
detector.Press(1, pause);
detector.Press(2, warmer);
detector.Press(3, pause with { Action = DesktopAction.Toggle });
Expect(ShortcutGesture.PauseTap, ShortcutGesture.Step, ShortcutGesture.Perform);
if (detector.Active)
    throw new Exception("Completed chords must not start a repeat or hold timer.");

if (HotkeyBinding.Suggested.Any(binding => binding.ValidationError(checkKeyboardLayout: false) is not null)
    || new HotkeyBinding(DesktopAction.Toggle, HotkeyModifiers.Shift, 'X').ValidationError(false) is null
    || new HotkeyBinding(DesktopAction.Toggle, HotkeyModifiers.Control, 'X').ValidationError(false, allowPreviouslySupportedModifiers: true) is not null
    || new HotkeyBinding(DesktopAction.Toggle, 0, 0x7c).ValidationError(false) is not null
    || new HotkeyBinding(DesktopAction.Toggle, HotkeyModifiers.Control | HotkeyModifiers.Alt, 0x2e).ValidationError(false) is null)
    throw new Exception("The shared hotkey validator accepted a reserved chord or rejected a supported chord.");

Press(1, pause);
Press(1, pause);
Release(pause, ShortcutGestures.TapThreshold - 1);
Expect(ShortcutGesture.PeekBegin, ShortcutGesture.PeekTap);
if (detector.Active)
    throw new Exception("The release timer must be idle after key-up.");

Press(1, pause);
Release(pause, ShortcutGestures.TapThreshold);
Expect(ShortcutGesture.PeekBegin, ShortcutGesture.PeekEnd);

Press(1, pause);
for (int i = 0; i < 5; ++i)
{
    now += 1000;
    detector.Watch();
}
Release(pause, 10);
Expect(ShortcutGesture.PeekBegin, ShortcutGesture.PeekRenew, ShortcutGesture.PeekRenew,
    ShortcutGesture.PeekRenew, ShortcutGesture.PeekRenew, ShortcutGesture.PeekRenew, ShortcutGesture.PeekEnd);

Press(1, pause);
escape = true;
detector.Watch();
escape = false;
Press(1, pause);
Release(pause, 10);
Expect(ShortcutGesture.PeekBegin, ShortcutGesture.PeekEnd);

Press(1, pause);
detector.Cancel();
Release(pause, 10);
Expect(ShortcutGesture.PeekBegin, ShortcutGesture.PeekEnd);

Press(1, pause);
detector.Complete(actual.Single(), false);
Release(pause, 100);
Expect(ShortcutGesture.PeekBegin);

Press(2, warmer);
now += 249;
detector.Watch();
detector.Complete(actual.Single(), true);
Expect(ShortcutGesture.Step);
now += 1;
detector.Watch();
now += 400;
detector.Watch(); // Backpressure while the writer is busy.
detector.Complete(actual.Single(), true);
Expect(ShortcutGesture.Step);
detector.Watch();
detector.Complete(actual.Single(), false); // Limit reached.
Expect(ShortcutGesture.Step);
now += 1000;
detector.Watch();
Expect();
Release(warmer, 10);

Press(2, warmer);
var oldStep = actual.Single();
Expect(ShortcutGesture.Step);
detector.Cancel();
Press(4, warmer);
var newStep = actual.Single();
Expect(ShortcutGesture.Step);
detector.Complete(oldStep, false);
detector.Complete(newStep, true);
now += 250;
detector.Watch();
Expect(ShortcutGesture.Step);
Release(warmer, 10);

Press(3, toggle);
Press(3, toggle);
Release(toggle, 400);
Expect(ShortcutGesture.Perform);
if (detector.Active)
    throw new Exception("The release timer remains active without a hold.");

Console.WriteLine("Shortcut gesture tests passed.");

PresencePolicyTests.Run();
