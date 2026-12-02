using System.Runtime.InteropServices;

namespace Redlight.Services;

public sealed partial class NativeDesktopServices
{
    private const nuint TrayAnimationTimer = 6;
    private const uint GetClientAreaAnimation = 0x1042;
    private const uint TrayCallback = 0x8001;
    private const uint NotifyAdd = 0, NotifyModify = 1, NotifyDelete = 2, NotifyVersion = 4;

    private readonly bool enableTray;
    private readonly string? iconPath;
    private readonly Action<nint, uint>? onTrayWindowCreated;
    private readonly Action<nint>? onTrayWindowDestroyed;
    private uint taskbarCreated, popupVisibilityMessage;
    private nint openPopup;
    private bool peeking, trayTimerRunning;
    private readonly TrayPeekAnimation trayPeek = new();
    private TrayPeekFrames? trayPeekFrames;
    private nint icon;
    private bool ownsIcon, trayAdded, trayV4;
    private TrayLevel trayLevel;
    private (TrayLevel Level, int Size, uint Foreground, double PeekMix, double Gaze)? renderedIcon;
    private string tooltip = "Redlight";
    private string? trayError;

    /// <summary>The most recent tray registration error. The service retries when Explorer returns.</summary>
    public string? TrayError => Volatile.Read(ref trayError);

    public void UpdateTray(TrayLevel level, string? status = null, bool peeking = false)
    {
        if (!enableTray)
            return;

        string caption = $"Redlight — {(peeking ? "Peeking" : TrayGlyph.Description(level))}";
        if (!string.IsNullOrWhiteSpace(status))
            caption += " · " + status;
        if (caption.Length > 127)
        {
            int limit = char.IsHighSurrogate(caption[126]) ? 126 : 127;
            caption = caption[..limit];
        }

        Post(() =>
        {
            trayLevel = level;
            SetTrayPeeking(peeking);
            bool changed = UpdateTrayIcon();
            if (!changed && tooltip == caption && trayAdded)
                return;
            tooltip = caption;
            PublishTray();
        });
    }

    private void SetTrayPeeking(bool value)
    {
        if (peeking == value)
            return;
        peeking = value;
        UpdateTrayMotion();
    }

    private void UpdateTrayMotion()
    {
        if (!peeking && !trayTimerRunning && trayPeek.Frame.Amount == 0)
            return;
        long now = Environment.TickCount64;
        bool animate = SystemParametersInfo(GetClientAreaAnimation, 0, out bool enabled, 0) && enabled;
        trayPeek.Set(peeking, animate, now);

        if (trayPeek.IsRunning && !trayTimerRunning)
        {
            trayTimerRunning = Native.SetTimer(window, TrayAnimationTimer, 33, 0) != 0;
            if (!trayTimerRunning)
                trayPeek.Set(peeking, false, now);
        }
        if (!peeking || !trayPeek.IsRunning)
            trayPeekFrames = null;
        StopTrayTimerIfIdle();
    }

    private void AnimateTrayIcon()
    {
        if (!trayTimerRunning)
            return;
        var previous = trayPeek.Frame;
        trayPeek.Tick(Environment.TickCount64);
        StopTrayTimerIfIdle();
        if (previous != trayPeek.Frame && UpdateTrayIcon())
            PublishTray();
    }

    private void StopTrayTimerIfIdle()
    {
        if (!trayTimerRunning || trayPeek.IsRunning)
            return;
        Native.KillTimer(window, TrayAnimationTimer);
        trayTimerRunning = false;
    }

    [DllImport("user32")] private static extern bool SystemParametersInfo(uint action, uint parameter,
        [MarshalAs(UnmanagedType.Bool)] out bool enabled, uint flags);

    private bool UpdateTrayIcon()
    {
        nint taskbar = Native.FindWindow("Shell_TrayWnd", null);
        uint dpi = taskbar == 0 ? 96 : Native.GetDpiForWindow(taskbar);
        int pixels = Math.Clamp(Native.GetSystemMetricsForDpi(49, dpi == 0 ? 96 : dpi), 16, 256); // SM_CXSMICON
        uint foreground = WindowsAppearance.TaskbarForeground;
        var (peekMix, gaze) = trayPeek.Frame;
        var appearance = (trayLevel, pixels, foreground, peekMix, gaze);
        if (appearance == renderedIcon)
            return false;

        byte[] image = peeking && trayPeek.IsRunning && peekMix == 1 && pixels <= TrayPeekFrames.MaximumSize
            ? (trayPeekFrames ??= new()).Render(pixels, foreground, gaze)
            : TrayGlyph.Draw(trayLevel, pixels, foreground, peekMix, gaze);
        nint replacement = Native.CreateIconFromResourceEx(image, (uint)image.Length, true, 0x00030000, pixels, pixels, 0);
        if (replacement == 0 && icon != 0)
            return false;

        if (ownsIcon)
            Native.DestroyIcon(icon);
        icon = replacement;
        if (icon == 0 && iconPath is not null)
            icon = Native.LoadImage(0, iconPath, 1, pixels, pixels, 0x10); // LR_LOADFROMFILE
        ownsIcon = icon != 0;
        if (icon == 0)
            icon = Native.LoadIcon(0, 32512); // IDI_APPLICATION
        if (replacement != 0)
            renderedIcon = appearance;
        return true;
    }

    private void UpdatePopupVisibility(nint popup, bool visible)
    {
        if (popup == 0 || (visible && !Native.IsWindowVisible(popup)) || (!visible && openPopup != popup))
            return;
        var nextPopup = visible ? popup : 0;
        if (openPopup == nextPopup)
            return;
        openPopup = nextPopup;
        PublishTray();
        UpdateMaintenanceTimer();
    }

    private void ShowTrayMenu(nuint wParam)
    {
        Native.GetCursorPos(out var position);
        if (trayV4)
        {
            int x = unchecked((short)wParam);
            int y = unchecked((short)(wParam >> 16));
            if (x != -1 || y != -1)
                position = new Native.Point { X = x, Y = y };
        }
        nint menu = CreatePopupMenu();
        if (menu == 0)
            return;
        try
        {
            AppendMenu(menu, 0, 1, "&Open Redlight");
            AppendMenu(menu, 0, 2, "&Settings");
            AppendMenu(menu, 0x0800, 0, null); // MF_SEPARATOR
            AppendMenu(menu, 0, 3, "&Quit Redlight");
            SetForegroundWindow(window);
            uint choice = TrackPopupMenuEx(menu, 0x0102, position.X, position.Y, window, 0); // RETURNCMD | RIGHTBUTTON
            Native.PostMessage(window, 0, 0, 0);
            switch (choice)
            {
                case 1: onAction(DesktopAction.Open); break;
                case 2: onAction(DesktopAction.Settings); break;
                case 3: onAction(DesktopAction.Quit); break;
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    [DllImport("user32")] private static extern nint CreatePopupMenu();
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool AppendMenu(nint menu, uint flags, nuint item, string? text);
    [DllImport("user32")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32")] private static extern uint TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint window, nint parameters);
    [DllImport("user32")] private static extern bool DestroyMenu(nint menu);

    private Native.NotifyIcon TrayData() => new()
    {
        Size = (uint)Marshal.SizeOf<Native.NotifyIcon>(),
        Window = window, Id = TrayNotification.IconId, Flags = 1 | 2 | 4 | (openPopup == 0 ? 0x80u : 0), Callback = TrayCallback,
        Icon = icon, Tooltip = openPopup == 0 ? tooltip : "", Info = "", Title = "", Version = 4
    };

    private void PublishTray()
    {
        var data = TrayData();
        if (!trayAdded || !Native.Shell_NotifyIcon(NotifyModify, ref data))
            InstallTray();
    }

    private void InstallTray()
    {
        UpdateTrayIcon();
        var data = TrayData();
        trayAdded = Native.Shell_NotifyIcon(NotifyAdd, ref data);
        if (!trayAdded)
            trayAdded = Native.Shell_NotifyIcon(NotifyModify, ref data);
        trayV4 = trayAdded && Native.Shell_NotifyIcon(NotifyVersion, ref data);
        Volatile.Write(ref trayError, trayAdded ? null : "Explorer is unavailable or refused the Redlight notification icon.");
        UpdateMaintenanceTimer();
    }

    private void RemoveTray()
    {
        trayPeekFrames = null;
        onTrayWindowDestroyed?.Invoke(window);
        if (trayAdded)
        {
            var data = TrayData();
            Native.Shell_NotifyIcon(NotifyDelete, ref data);
        }
        if (ownsIcon)
            Native.DestroyIcon(icon);
    }
}
