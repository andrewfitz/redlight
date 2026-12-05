namespace Redlight.Services;

public enum ShortcutGesture { Perform, Step, PeekBegin, PeekRenew, PeekTap, PeekEnd, PauseTap }
public readonly record struct ShortcutEvent(DesktopAction Action, ShortcutGesture Gesture, long Sequence);

/// <summary>Runs on the desktop thread. Only successful hotkey registrations can start gestures.</summary>
internal sealed class ShortcutGestures(Action<ShortcutEvent> emit, Func<long> milliseconds,
    Func<HotkeyBinding, bool> chordDown, Func<bool> escapeDown, Func<(int Delay, int Interval)> keyboardRepeat)
{
    internal const int TapThreshold = 350;
    private const int RenewInterval = 1000;
    private readonly Dictionary<int, Hold> held = new();
    private Hold? repeating;
    private long sequence;

    private sealed class Hold(HotkeyBinding binding, long sequence, long now)
    {
        internal HotkeyBinding Binding { get; } = binding;
        internal long Sequence { get; } = sequence;
        internal long StartedAt { get; } = now;
        internal long NextAt { get; set; }
        internal int RepeatInterval { get; set; }
        internal bool StepPending { get; set; }
        internal bool Peeking { get; set; }
    }

    internal long LastSequence => sequence;
    internal bool Active => held.Count != 0;

    internal void Press(int id, HotkeyBinding binding)
    {
        if (held.ContainsKey(id) || (binding.VirtualKey != 0x1b && escapeDown()))
            return;

        long now = milliseconds();
        var hold = new Hold(binding, ++sequence, now);
        bool adjustsValue = binding.Action is DesktopAction.Warmer or DesktopAction.Cooler
            or DesktopAction.Dimmer or DesktopAction.Brighter;
        if (!chordDown(binding))
        {
            Send(hold, binding.Action == DesktopAction.TogglePause ? ShortcutGesture.PauseTap
                : adjustsValue ? ShortcutGesture.Step : ShortcutGesture.Perform);
            return;
        }

        held.Add(id, hold);
        if (binding.Action == DesktopAction.TogglePause)
        {
            hold.Peeking = true;
            hold.NextAt = now + RenewInterval;
            Send(hold, ShortcutGesture.PeekBegin);
        }
        else if (adjustsValue)
        {
            repeating = hold;
            var (delay, interval) = keyboardRepeat();
            hold.NextAt = now + delay;
            hold.RepeatInterval = interval;
            Step(hold);
        }
        else
        {
            Send(hold, ShortcutGesture.Perform);
        }
    }

    internal void Watch()
    {
        long now = milliseconds();
        bool escapePressed = escapeDown();
        foreach (var (id, hold) in held.ToArray())
        {
            bool down = chordDown(hold.Binding);
            bool escape = escapePressed && hold.Binding.VirtualKey != 0x1b;
            if (!down)
            {
                held.Remove(id);
                if (hold == repeating)
                    repeating = null;
                if (hold.Peeking)
                    Send(hold, !escape && now - hold.StartedAt < TapThreshold ? ShortcutGesture.PeekTap : ShortcutGesture.PeekEnd);
            }
            else if (escape)
            {
                // Keep the chord suppressed until release, even if Escape is released first.
                End(hold);
                if (hold == repeating)
                    repeating = null;
            }
            else if (now >= hold.NextAt)
            {
                if (hold.Peeking)
                {
                    hold.NextAt = now + RenewInterval;
                    Send(hold, ShortcutGesture.PeekRenew);
                }
                else if (hold == repeating && !hold.StepPending)
                {
                    hold.NextAt = now + hold.RepeatInterval;
                    Step(hold);
                }
            }
        }
    }

    internal void Complete(ShortcutEvent gesture, bool canContinue)
    {
        if (repeating is { } repeat && repeat.Sequence == gesture.Sequence)
        {
            if (canContinue)
                repeat.StepPending = false;
            else
                repeating = null;
        }

        if (!canContinue && gesture.Gesture == ShortcutGesture.PeekBegin)
        {
            foreach (var hold in held.Values)
                if (hold.Sequence == gesture.Sequence)
                    hold.Peeking = false;
        }
    }

    internal void Cancel()
    {
        foreach (var hold in held.Values)
            End(hold);
        repeating = null;
        held.Clear();
    }

    private void End(Hold hold)
    {
        if (!hold.Peeking)
            return;
        hold.Peeking = false;
        Send(hold, ShortcutGesture.PeekEnd);
    }

    private void Step(Hold hold)
    {
        hold.StepPending = true;
        Send(hold, ShortcutGesture.Step);
    }

    private void Send(Hold hold, ShortcutGesture kind) => emit(new(hold.Binding.Action, kind, hold.Sequence));
}
