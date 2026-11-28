using Microsoft.Win32;

namespace RedlightShell;

internal static class ShellPreferences
{
    private const string Key = @"Software\Redlight\WindowsShell";
    private const string Units = "TemperatureUnits";

    public static bool UseKelvin { get; private set; } = ReadUseKelvin();

    public static event Action? UnitsChanged;

    private static bool ReadUseKelvin()
    {
        try
        {
            return Registry.GetValue($@"HKEY_CURRENT_USER\{Key}", Units, "Percent") as string == "Kelvin";
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.IO.IOException or System.Security.SecurityException)
        {
            return false;
        }
    }

    public static void SetUseKelvin(bool enabled)
    {
        if (UseKelvin == enabled)
            return;

        using var key = Registry.CurrentUser.CreateSubKey(Key);
        key.SetValue(Units, enabled ? "Kelvin" : "Percent", RegistryValueKind.String);
        UseKelvin = enabled;
        UnitsChanged?.Invoke();
    }
}
