using Microsoft.Win32;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Redlight.Services;

[SupportedOSPlatform("windows")]
public static class WindowsAppearance
{
    private const string Personalize = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string AppsTheme = "AppsUseLightTheme";
    private const string SystemTheme = "SystemUsesLightTheme";

    private static readonly object themeLock = new();
    private static bool? cachedDark;
    private static bool broadcastRunning;
    private static bool broadcastRequested;

    internal static void InvalidateTheme()
    {
        lock (themeLock)
            cachedDark = null;
    }

    public static bool IsDark
    {
        get
        {
            lock (themeLock)
            {
                if (cachedDark is bool value)
                    return value;
                using var settings = Registry.CurrentUser.OpenSubKey(Personalize);
                bool dark = settings?.GetValue(AppsTheme) is int and 0;
                cachedDark = dark;
                return dark;
            }
        }
    }

    internal static uint TaskbarForeground
    {
        get
        {
            var contrast = new Native.HighContrast { Size = (uint)Marshal.SizeOf<Native.HighContrast>() };
            if (Native.SystemParametersInfo(0x0042, contrast.Size, ref contrast, 0) && (contrast.Flags & 1) != 0)
                return Native.GetSysColor(18); // COLOR_BTNTEXT

            using var settings = Registry.CurrentUser.OpenSubKey(Personalize);
            return settings?.GetValue(SystemTheme) is int and 1 ? 0x000000u : 0xffffffu;
        }
    }

    public static void SetDark(bool dark)
    {
        using var settings = Registry.CurrentUser.CreateSubKey(Personalize);
        int useLight = dark ? 0 : 1;
        settings.SetValue(AppsTheme, useLight, RegistryValueKind.DWord);
        settings.SetValue(SystemTheme, useLight, RegistryValueKind.DWord);
        // Commit both values before readers report the change. A hung top-level
        // window can delay a broadcast, so notify outside the command handler.
        lock (themeLock)
        {
            cachedDark = null;
            broadcastRequested = true;
            if (broadcastRunning) return;
            broadcastRunning = true;
        }
        ThreadPool.QueueUserWorkItem(_ => BroadcastChanges());
    }

    private static void BroadcastChanges()
    {
        while (true)
        {
            lock (themeLock)
            {
                if (!broadcastRequested)
                {
                    broadcastRunning = false;
                    return;
                }
                broadcastRequested = false;
            }
            Native.SendMessageTimeout(0xffff, 0x001a, 0, "ImmersiveColorSet", 0x0002, 100, out _);
        }
    }
}
