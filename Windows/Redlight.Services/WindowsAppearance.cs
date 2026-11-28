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

    public static bool IsDark
    {
        get
        {
            using var settings = Registry.CurrentUser.OpenSubKey(Personalize);
            return settings?.GetValue(AppsTheme) is int and 0;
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
        Native.SendMessageTimeout(0xffff, 0x001a, 0, "ImmersiveColorSet", 0x0002, 100, out _);
    }
}
