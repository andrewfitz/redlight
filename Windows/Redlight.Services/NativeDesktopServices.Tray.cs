using System.Runtime.InteropServices;

namespace Redlight.Services;

public sealed partial class NativeDesktopServices
{
    private const uint TrayCallback = 0x8001;
    private const uint NotifyAdd = 0, NotifyModify = 1, NotifyDelete = 2, NotifyVersion = 4;

    private readonly bool enableTray;
    private readonly string? iconPath;
    private readonly Action<nint, uint>? onTrayWindowCreated;
    private readonly Action<nint>? onTrayWindowDestroyed;
    private uint taskbarCreated;
    private nint icon;
    private bool ownsIcon, trayAdded, trayV4;
    private TrayLevel trayLevel;
    private (TrayLevel Level, int Size, uint Foreground)? renderedIcon;
    private string tooltip = "Redlight";
    private string? trayError;

    /// <summary>The most recent tray registration error. The service retries when Explorer returns.</summary>
    public string? TrayError => Volatile.Read(ref trayError);

    public void UpdateTray(TrayLevel level, string? status = null)
    {
        if (!enableTray)
            return;

        string caption = $"Redlight — {TrayGlyph.Description(level)}";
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
            bool changed = UpdateTrayIcon();
            if (!changed && tooltip == caption && trayAdded)
                return;
            tooltip = caption;
            PublishTray();
        });
    }

    private bool UpdateTrayIcon()
    {
        nint taskbar = Native.FindWindow("Shell_TrayWnd", null);
        uint dpi = taskbar == 0 ? 96 : Native.GetDpiForWindow(taskbar);
        int pixels = Math.Clamp(Native.GetSystemMetricsForDpi(49, dpi == 0 ? 96 : dpi), 16, 256); // SM_CXSMICON
        uint foreground = WindowsAppearance.TaskbarForeground;
        var appearance = (trayLevel, pixels, foreground);
        if (appearance == renderedIcon)
            return false;

        byte[] image = TrayGlyph.Draw(trayLevel, pixels, foreground);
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

    private Native.NotifyIcon TrayData() => new()
    {
        Size = (uint)Marshal.SizeOf<Native.NotifyIcon>(),
        Window = window, Id = TrayNotification.IconId, Flags = 1 | 2 | 4 | 0x80, Callback = TrayCallback,
        Icon = icon, Tooltip = tooltip, Info = "", Title = "", Version = 4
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
