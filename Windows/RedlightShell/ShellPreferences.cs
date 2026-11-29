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

    private static readonly Dictionary<string, Task<string?>> Drafts = [];
    private static readonly Dictionary<string, Task> PendingWrites = [];

    public static Task LoadScheduleDrafts()
    {
        foreach (var command in new[] { "bedtime", "wake" })
            if (!Drafts.ContainsKey(command))
                Drafts[command] = Task.Run(() => ReadScheduleDraft(command));
        return Task.WhenAll(Drafts.Values);
    }

    public static string? ScheduleDraft(string command) =>
        Drafts.TryGetValue(command, out var draft) && draft.IsCompletedSuccessfully ? draft.Result : null;

    private static string? ReadScheduleDraft(string command)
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

    public static Task RememberScheduleDraft(string command, string time)
    {
        Drafts[command] = Task.FromResult<string?>(time);
        var previous = PendingWrites.GetValueOrDefault(command) ?? Task.CompletedTask;
        return PendingWrites[command] = previous.ContinueWith(_ => WriteScheduleDraft(command, time),
            CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private static void WriteScheduleDraft(string command, string time)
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
