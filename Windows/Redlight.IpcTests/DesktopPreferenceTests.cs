using System.Text.Json;
using Redlight.Engine;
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
            var fresh = new OutputSettings(directory.FullName);
            fresh.Load();
            bool supported = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041);
            if (fresh.Error is not null || fresh.Current.ExcludeCompositorFromCapture != supported ||
                File.Exists(outputPath) != supported)
                throw new Exception("New profiles must persist capture exclusion on supported Windows versions.");
            File.Delete(outputPath);
            File.WriteAllText(Path.Combine(directory.FullName, "settings.json"), "{}");
            var legacy = new OutputSettings(directory.FullName);
            legacy.Load();
            if (legacy.Current.ExcludeCompositorFromCapture || File.Exists(outputPath))
                throw new Exception("Legacy profiles without output preferences must retain capture inclusion.");
            foreach (bool exclude in new[] { false, true })
            {
                File.WriteAllText(outputPath, JsonSerializer.Serialize(new { excludeCompositorFromCapture = exclude }));
                legacy.Load();
                if (legacy.Current.ExcludeCompositorFromCapture != exclude)
                    throw new Exception("Loading a saved capture preference must preserve the explicit choice.");
            }
            foreach (bool allow in new[] { false, true })
            {
                File.WriteAllText(outputPath, JsonSerializer.Serialize(new { allowDesktopColorTransform = allow }));
                legacy.Load();
                if (legacy.Current.AllowDesktopColorTransform != allow)
                    throw new Exception("An explicit desktop filter preference must survive upgrade.");
            }
            File.WriteAllText(outputPath, "{}");
            legacy.Load();
            if (!legacy.Current.AllowDesktopColorTransform)
                throw new Exception("Profiles without a desktop filter preference must enable shell coverage.");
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
            if (output.Error is not null || output.Current.UseMonitorCompositor != true || !shortcuts.Load() ||
                shortcuts.Error is not null)
                throw new Exception("The desktop host must load corrected preferences normally.");

            foreach (var (serialized, expected) in new (string, bool?)[]
            {
                ("""{"useMonitorCompositor":false}""", false),
                ("""{"useMonitorCompositor":null}""", null),
                ("""{"preferSdrGamma":true}""", null)
            })
            {
                File.WriteAllText(outputPath, serialized);
                output = new OutputSettings(directory.FullName);
                output.Load();
                if (output.Error is not null || output.Current.UseMonitorCompositor != expected || output.Current.ExcludeCompositorFromCapture)
                    throw new Exception($"Unexpected compositor preference when loading {serialized}.");

                var wire = JsonSerializer.SerializeToElement(output.Current, CommandReply.JsonOptions);
                var kind = expected is null ? JsonValueKind.Null : JsonValueKind.False;
                if (!wire.TryGetProperty("useMonitorCompositor", out var preference) || preference.ValueKind != kind)
                    throw new Exception("Status must distinguish automatic output from explicit layered tint.");
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
