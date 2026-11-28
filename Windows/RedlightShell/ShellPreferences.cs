using Microsoft.Win32;

namespace RedlightShell;

internal static class ShellPreferences
{
    private const string Key = @"Software\Redlight\WindowsShell";
    private const string Units = "TemperatureUnits";

    public static bool UseKelvin { get; private set; } = ReadUseKelvin();

    public static event Action? UnitsChanged;

    private static string SchedulePath(string command) =>
        Path.Combine(Redlight.Client.ProductProfile.SettingsDirectory, $"{command}-draft.txt");

    public static string? ScheduleDraft(string command)
    {
        try
        {
            var time = File.ReadAllText(SchedulePath(command));
            return TimeOnly.TryParseExact(time, "HH:mm", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out _) ? time : null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            return null;
        }
    }

    public static void RememberScheduleDraft(string command, string time)
    {
        var path = SchedulePath(command);
        Directory.CreateDirectory(Redlight.Client.ProductProfile.SettingsDirectory);
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, time);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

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
