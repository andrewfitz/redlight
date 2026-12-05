using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Redlight.Services;

/// <summary>Windows desktop integrations for the current interactive user session.</summary>
[SupportedOSPlatform("windows")]
public sealed partial class NativeDesktopServices : IDisposable
{
    private const uint RunWork = 0x8002;
    private const uint StopMessageLoop = 0x8003;
    private const uint Close = 0x0010;
    private const uint Timer = 0x0113;
    private const uint Hotkey = 0x0312;
    private const uint NoRepeat = 0x4000;
    private const nuint MaintenanceTimer = 1, GestureTimer = 2, RecordingTimer = 3, HudHideTimer = 4, HudAnnounceTimer = 5;
    private static readonly Guid SessionDisplayStatus = new("2b84c20e-ad23-4ddf-93db-05ffbd7efca5");
    private const HotkeyModifiers AllModifiers =
        HotkeyModifiers.Alt | HotkeyModifiers.Control | HotkeyModifiers.Shift | HotkeyModifiers.Windows;

    private readonly Action<DesktopAction> onAction;
    private readonly Action<DesktopChange> onChange;
    private readonly ShortcutGestures shortcuts;
    private readonly ValueHud hud = new();
    private HotkeyBinding[] configuredHotkeys = [];
    private int nextHotkey;
    private bool watchingShortcuts, recording;
    private long recordingUntil, hudHideAt, hudAnnounceAt;
    private readonly Native.WindowProcedure windowProcedure;
    private readonly Native.EventProcedure foregroundProcedure;
    private readonly ConcurrentQueue<Action> work = new();
    private readonly TaskCompletionSource<bool> opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Thread thread;
    private readonly Dictionary<int, HotkeyBinding> registered = new();
    private nint window, foregroundHook, powerNotification, lastForeground;
    private bool wtsRegistered, maintenanceTimer;
    private int disposed;
    private bool? displaysAwake;
    private IReadOnlyList<HotkeyRegistrationFailure> hotkeyFailures = [];

    public IReadOnlyList<HotkeyRegistrationFailure> HotkeyFailures => Volatile.Read(ref hotkeyFailures);

    /// <summary>Callbacks execute on the native message thread. Queue application commands to their owner.</summary>
    public NativeDesktopServices(Action<DesktopAction> onAction, Action<DesktopChange> onChange,
        string? iconPath = null, bool enableTray = true, Action<ShortcutEvent>? onShortcut = null,
        Action<nint, uint>? onTrayWindowCreated = null, Action<nint>? onTrayWindowDestroyed = null)
    {
        this.onAction = onAction ?? throw new ArgumentNullException(nameof(onAction));
        this.onChange = onChange ?? throw new ArgumentNullException(nameof(onChange));
        shortcuts = new(onShortcut ?? (gesture =>
        {
            if (gesture.Gesture is ShortcutGesture.Perform or ShortcutGesture.Step or ShortcutGesture.PeekTap or ShortcutGesture.PauseTap)
                onAction(gesture.Action);
            shortcuts!.Complete(gesture, true);
        }), () => Environment.TickCount64, ShortcutKeyboard.IsDown,
            () => ShortcutKeyboard.IsDown(0x1b), ShortcutKeyboard.Repeat);
        this.iconPath = iconPath;
        this.enableTray = enableTray;
        this.onTrayWindowCreated = onTrayWindowCreated;
        this.onTrayWindowDestroyed = onTrayWindowDestroyed;
        windowProcedure = HandleMessage;
        foregroundProcedure = (_, _, handle, _, _, _, _) => ReportForeground(handle);
        thread = new Thread(Run) { IsBackground = true, Name = "Redlight Windows desktop events" };
        thread.Start();
        opened.Task.GetAwaiter().GetResult();
    }

    public IReadOnlyList<HotkeyRegistrationFailure> ConfigureHotkeys(IReadOnlyList<HotkeyBinding> bindings)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        var snapshot = bindings.ToArray();
        return OnDesktopThread(() =>
        {
            configuredHotkeys = snapshot;
            CancelShortcuts();
            return recording ? HotkeyFailures : RegisterConfiguredHotkeys();
        });
    }

    public IReadOnlyList<HotkeyRegistrationFailure> SetHotkeyRecording(bool active) => OnDesktopThread(() =>
    {
        if (active)
        {
            recordingUntil = Environment.TickCount64 + 15000;
            if (Native.SetTimer(window, RecordingTimer, 15000, 0) == 0)
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        else
        {
            Native.KillTimer(window, RecordingTimer);
        }
        if (recording == active)
            return HotkeyFailures;
        recording = active;
        CancelShortcuts();
        if (active)
        {
            ApplyHotkeys([]);
            return HotkeyFailures;
        }
        return RegisterConfiguredHotkeys();
    });

    public void CompleteShortcut(ShortcutEvent gesture, bool canContinue, string? message = null, double? level = null,
        bool excludeFromCapture = false)
    {
        Post(() =>
        {
            shortcuts.Complete(gesture, canContinue);
            if (message is null || recording || gesture.Sequence <= cancelledThrough)
                return;
            if (hud.Show(message, level, excludeFromCapture))
            {
                hudAnnounceAt = Environment.TickCount64 + 180;
                Native.SetTimer(window, HudAnnounceTimer, 180, 0);
            }
            hudHideAt = Environment.TickCount64 + 1200;
            if (Native.SetTimer(window, HudHideTimer, 1200, 0) == 0)
                hud.Hide();
        });
    }

    private T OnDesktopThread<T>(Func<T> operation)
    {
        if (Thread.CurrentThread == thread)
            return operation();

        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        int state = 0; // Pending, running, or abandoned.
        try
        {
            Post(() =>
            {
                if (Interlocked.CompareExchange(ref state, 1, 0) != 0)
                    return;
                try { result.SetResult(operation()); }
                catch (Exception error) { result.SetException(error); }
            });
            return result.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        }
        catch (Exception error) when (error is TimeoutException or Win32Exception)
        {
            if (Interlocked.CompareExchange(ref state, 2, 0) == 0)
                throw;
            return result.Task.GetAwaiter().GetResult();
        }
    }

    private long cancelledThrough;

    private void CancelShortcuts()
    {
        shortcuts.Cancel();
        cancelledThrough = shortcuts.LastSequence;
        UpdateGestureTimer();
        HideHud();
    }

    private void HideHud(bool fade = false)
    {
        Native.KillTimer(window, HudHideTimer);
        Native.KillTimer(window, HudAnnounceTimer);
        hud.Hide(fade);
    }

    private void UpdateGestureTimer()
    {
        if (shortcuts.Active == watchingShortcuts)
            return;
        if (shortcuts.Active)
        {
            watchingShortcuts = Native.SetTimer(window, GestureTimer, 15, 0) != 0;
            if (!watchingShortcuts)
                shortcuts.Cancel();
        }
        else
        {
            Native.KillTimer(window, GestureTimer);
            watchingShortcuts = false;
        }
    }

    private IReadOnlyList<HotkeyRegistrationFailure> RegisterConfiguredHotkeys()
    {
        var failures = ApplyHotkeys(configuredHotkeys);
        Volatile.Write(ref hotkeyFailures, failures);
        return failures;
    }

    private IReadOnlyList<HotkeyRegistrationFailure> ApplyHotkeys(IReadOnlyList<HotkeyBinding> bindings)
    {
        var desired = new Dictionary<DesktopAction, HotkeyBinding>();
        var combinations = new HashSet<(HotkeyModifiers, uint)>();
        var failures = new List<HotkeyRegistrationFailure>();

        foreach (var binding in bindings)
        {
            var reason = binding.ValidationError(allowPreviouslySupportedModifiers: true);
            if (reason is null && (desired.ContainsKey(binding.Action) || !combinations.Add((binding.Modifiers, binding.VirtualKey))))
                reason = "This action or key combination is assigned more than once.";
            if (reason is not null)
                failures.Add(new(binding, reason));
            else
                desired.Add(binding.Action, binding);
        }

        foreach (var (id, current) in registered.ToArray())
        {
            if (desired.GetValueOrDefault(current.Action) == current)
                continue;
            Native.UnregisterHotKey(window, id);
            registered.Remove(id);
        }

        foreach (var binding in desired.Values)
        {
            if (registered.ContainsValue(binding))
                continue;

            // A different registration ID prevents queued presses for an old chord from being replayed.
            do { nextHotkey = nextHotkey % 0xbfff + 1; }
            while (registered.ContainsKey(nextHotkey));
            if (Native.RegisterHotKey(window, nextHotkey, (uint)binding.Modifiers | NoRepeat, binding.VirtualKey))
                registered.Add(nextHotkey, binding);
            else
            {
                int error = Marshal.GetLastWin32Error();
                failures.Add(new(binding, error == 1409
                    ? "This shortcut is already registered by Windows or another app."
                    : new Win32Exception(error).Message));
            }
        }

        return failures.AsReadOnly();
    }

    private void Post(Action callback)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        work.Enqueue(callback);
        if (!Native.PostMessage(window, RunWork, 0, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    private void Run()
    {
        string windowClass = $"Redlight.Desktop.{Guid.NewGuid():N}";
        nint instance = Native.GetModuleHandle(null);
        bool classRegistered = false;

        try
        {
            Native.SetThreadDpiAwarenessContext(-4); // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2
            var definition = new Native.WindowClass
            {
                Size = (uint)Marshal.SizeOf<Native.WindowClass>(),
                Instance = instance,
                Name = windowClass,
                Procedure = windowProcedure
            };
            if (Native.RegisterClassEx(ref definition) == 0)
                throw new Win32Exception(Marshal.GetLastWin32Error());
            classRegistered = true;

            // A hidden top-level window receives system broadcasts that message-only windows miss.
            window = Native.CreateWindowEx(0x80, windowClass, "Redlight desktop integration", 0x80000000,
                0, 0, 0, 0, 0, 0, instance, 0);
            if (window == 0)
                throw new Win32Exception(Marshal.GetLastWin32Error());

            taskbarCreated = Native.RegisterWindowMessage("TaskbarCreated");
            wtsRegistered = Native.WTSRegisterSessionNotification(window, 0);
            var displayState = SessionDisplayStatus;
            powerNotification = Native.RegisterPowerSettingNotification(window, ref displayState, 0);
            foregroundHook = Native.SetWinEventHook(3, 3, 0, foregroundProcedure, 0, 0, 0);

            if (enableTray)
            {
                popupVisibilityMessage = Native.RegisterWindowMessage("Redlight.Shell.PopupVisibility");
                onTrayWindowCreated?.Invoke(window, TrayNotification.IconId);
                InstallTray();
            }

            UpdateMaintenanceTimer();
            opened.SetResult(true);
            ReportForeground(Native.GetForegroundWindow());

            int result;
            while ((result = Native.GetMessage(out var message, 0, 0, 0)) > 0)
            {
                Native.TranslateMessage(ref message);
                Native.DispatchMessage(ref message);
            }
            if (result < 0)
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        catch (Exception error)
        {
            if (!opened.TrySetException(error))
            {
                Volatile.Write(ref trayError, error.Message);
                Trace.TraceError(error.ToString());
            }
        }
        finally
        {
            if (window != 0)
            {
                CancelShortcuts();
                hud.Dispose();
                Native.KillTimer(window, RecordingTimer);
                if (enableTray)
                    RemoveTray();
                foreach (int id in registered.Keys)
                    Native.UnregisterHotKey(window, id);
                if (wtsRegistered)
                    Native.WTSUnRegisterSessionNotification(window);
                if (powerNotification != 0)
                    Native.UnregisterPowerSettingNotification(powerNotification);
                if (foregroundHook != 0)
                    Native.UnhookWinEvent(foregroundHook);
                if (maintenanceTimer)
                    Native.KillTimer(window, MaintenanceTimer);
                Native.DestroyWindow(window);
                window = 0;
            }
            if (classRegistered)
                Native.UnregisterClass(windowClass, instance);
        }
    }

    private nint HandleMessage(nint handle, uint message, nuint wParam, nint lParam)
    {
        try
        {
            if (message != 0 && message == taskbarCreated && enableTray)
            {
                trayAdded = false;
                InstallTray();
                return 0;
            }

            if (message != 0 && message == popupVisibilityMessage)
            {
                UpdatePopupVisibility((nint)wParam, lParam == 1);
                return 0;
            }
            switch (message)
            {
                case Close:
                    onChange(DesktopChange.CloseRequested);
                    return 0;
                case StopMessageLoop when Volatile.Read(ref disposed) != 0:
                    Native.PostQuitMessage(0);
                    return 0;
                case RunWork:
                    while (work.TryDequeue(out var callback))
                        callback();
                    return 0;
                case Timer when wParam == GestureTimer:
                    if (watchingShortcuts)
                    {
                        shortcuts.Watch();
                        UpdateGestureTimer();
                    }
                    return 0;
                case Timer when wParam == RecordingTimer:
                    if (recording && Environment.TickCount64 >= recordingUntil)
                        SetHotkeyRecording(false);
                    return 0;
                case Timer when wParam == HudHideTimer:
                    if (Environment.TickCount64 >= hudHideAt)
                        HideHud(fade: true);
                    return 0;
                case Timer when wParam == HudAnnounceTimer:
                    if (Environment.TickCount64 >= hudAnnounceAt)
                    {
                        Native.KillTimer(window, HudAnnounceTimer);
                        hud.Announce();
                    }
                    return 0;
                case Timer when wParam == TrayAnimationTimer:
                    AnimateTrayIcon();
                    return 0;
                case Timer when wParam == MaintenanceTimer:
                    if (openPopup != 0 && !Native.IsWindowVisible(openPopup))
                        UpdatePopupVisibility(openPopup, false);
                    if (enableTray && !trayAdded)
                        InstallTray();
                    if (!wtsRegistered)
                        wtsRegistered = Native.WTSRegisterSessionNotification(window, 0);
                    if (foregroundHook == 0)
                    {
                        foregroundHook = Native.SetWinEventHook(3, 3, 0, foregroundProcedure, 0, 0, 0);
                        ReportForeground(Native.GetForegroundWindow());
                    }
                    UpdateMaintenanceTimer();
                    return 0;
                case TrayCallback:
                    if (trayAdded && TrayNotification.IsActivation(trayV4, wParam, lParam))
                        onAction(DesktopAction.TrayToggle);
                    else if (trayAdded && TrayNotification.IsContextMenu(trayV4, wParam, lParam))
                        ShowTrayMenu(wParam);
                    return 0;
                case Hotkey:
                    uint encoded = (uint)lParam;
                    if (registered.TryGetValue((int)wParam, out var binding)
                        && (encoded & (uint)AllModifiers) == (uint)binding.Modifiers
                        && encoded >> 16 == binding.VirtualKey)
                    {
                        shortcuts.Press((int)wParam, binding);
                        UpdateGestureTimer();
                    }
                    return 0;
                case 0x0011: // WM_QUERYENDSESSION
                    return 1;
                case 0x0016 when wParam != 0: // WM_ENDSESSION
                    CancelShortcuts();
                    onChange(DesktopChange.SessionEnding);
                    return 0;
                case 0x001a: // WM_SETTINGCHANGE
                    if (enableTray)
                        UpdateTrayMotion();
                    goto case 0x0015;
                case 0x0015: // WM_SYSCOLORCHANGE
                case 0x02e0: // WM_DPICHANGED
                case 0x031a: // WM_THEMECHANGED
                    WindowsAppearance.InvalidateTheme();
                    if (enableTray && UpdateTrayIcon())
                        PublishTray();
                    break;
                case 0x007e: // WM_DISPLAYCHANGE
                case 0x0219 when wParam == 7: // DBT_DEVNODES_CHANGED
                    if (enableTray && UpdateTrayIcon())
                        PublishTray();
                    onChange(DesktopChange.DisplayChanged);
                    return 0;
                case 0x0218: // WM_POWERBROADCAST
                    ReportPower(wParam, lParam);
                    return 1;
                case 0x02b1: // WM_WTSSESSION_CHANGE
                    ReportSession(wParam);
                    return 0;
            }
        }
        catch (Exception error)
        {
            Trace.TraceError(error.ToString());
        }

        return Native.DefWindowProc(handle, message, wParam, lParam);
    }

    private void ReportForeground(nint foreground)
    {
        if (foreground == 0 || foreground == lastForeground || foreground == window)
            return;
        lastForeground = foreground;
        try { onChange(DesktopChange.ForegroundChanged); }
        catch (Exception error) { Trace.TraceError(error.ToString()); }
    }

    private void ReportPower(nuint state, nint details)
    {
        switch (state)
        {
            case 4: // PBT_APMSUSPEND
                CancelShortcuts();
                onChange(DesktopChange.Suspend);
                break;
            case 18: // PBT_APMRESUMEAUTOMATIC
                onChange(DesktopChange.Resume);
                break;
            case 0x8013 when details != 0 && Marshal.PtrToStructure<Guid>(details) == SessionDisplayStatus
                && Marshal.ReadInt32(details, 16) >= sizeof(int):
                bool awake = Marshal.ReadInt32(details, 20) != 0;
                if (displaysAwake != awake)
                {
                    displaysAwake = awake;
                    if (!awake)
                        CancelShortcuts();
                    onChange(awake ? DesktopChange.DisplayAwake : DesktopChange.DisplaySleeping);
                }
                break;
        }
    }

    private void ReportSession(nuint reason)
    {
        switch (reason)
        {
            case 1 or 3:
                onChange(DesktopChange.SessionConnected);
                break;
            case 2 or 4:
                CancelShortcuts();
                onChange(DesktopChange.SessionDisconnected);
                break;
            case 7:
                CancelShortcuts();
                onChange(DesktopChange.SessionLock);
                break;
            case 8:
                onChange(DesktopChange.SessionUnlock);
                break;
        }
    }

    private void UpdateMaintenanceTimer()
    {
        bool needed = (enableTray && (!trayAdded || openPopup != 0)) || !wtsRegistered || foregroundHook == 0;
        if (needed == maintenanceTimer)
            return;
        if (needed)
            maintenanceTimer = Native.SetTimer(window, MaintenanceTimer, 1500, 0) != 0;
        else
        {
            Native.KillTimer(window, MaintenanceTimer);
            maintenanceTimer = false;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        if (window != 0)
            Native.PostMessage(window, StopMessageLoop, 0, 0);
        if (Thread.CurrentThread != thread)
            thread.Join(TimeSpan.FromSeconds(5));
    }
}
