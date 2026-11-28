using Redlight.Host;

internal static class DesktopPreferenceTests
{
    internal static void Run()
    {
        var directory = Directory.CreateTempSubdirectory("redlight-preference-test-");
        try
        {
            var outputPath = Path.Combine(directory.FullName, "output.json");
            var shortcutPath = Path.Combine(directory.FullName, "hotkeys.json");
            var oversizedOutput = new string(' ', 16 * 1024) + "{}";
            var oversizedShortcuts = new string(' ', 64 * 1024) + "[]";
            File.WriteAllText(outputPath, oversizedOutput);
            File.WriteAllText(shortcutPath, oversizedShortcuts);

            var output = new OutputSettings(directory.FullName);
            output.Load();
            var shortcuts = new HotkeySettings(directory.FullName);
            if (shortcuts.Load() || shortcuts.Error?.Contains("64 KiB") != true ||
                output.Error?.Contains("16 KiB") != true || output.Current != new OutputPreferences() ||
                shortcuts.Bindings.Count != 0)
                throw new Exception("Oversized desktop settings must leave defaults available and identify each damaged file.");
            if (File.ReadAllText(outputPath) != oversizedOutput || File.ReadAllText(shortcutPath) != oversizedShortcuts)
                throw new Exception("Opening a damaged preference file must preserve the original.");

            File.WriteAllText(outputPath, """{"useMonitorCompositor":true}""");
            File.WriteAllText(shortcutPath, "[]");
            output = new OutputSettings(directory.FullName);
            output.Load();
            if (output.Error is not null || !output.Current.UseMonitorCompositor || !shortcuts.Load() ||
                shortcuts.Error is not null)
                throw new Exception("The desktop host must load corrected preferences normally.");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
