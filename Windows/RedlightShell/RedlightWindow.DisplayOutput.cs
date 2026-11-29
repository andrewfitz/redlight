using System.Text.Json;

namespace RedlightShell;

internal sealed partial class RedlightWindow
{
    private LevelOutput GetLevelOutput()
    {
        var displayList = Get(status, "displays");
        var reportList = Get(status, "outputReports");
        var capabilities = Get(status, "capabilities");
        var reports = reportList.ValueKind == JsonValueKind.Array
            ? reportList.EnumerateArray().ToArray()
            : [];
        var enabled = displayList.ValueKind == JsonValueKind.Array
            ? displayList.EnumerateArray().Where(display => Bool(display, "enabled")).ToArray()
            : [];

        LevelSupport Support(string feature, bool fallback)
        {
            // With output off, the controls edit saved levels and Auto limits for the next activation.
            if (enabled.Length == 0)
                return new(fallback, false);
            int supported = enabled.Count(display =>
            {
                var report = reports.FirstOrDefault(item =>
                    string.Equals(Text(item, "key"), Text(display, "key"), StringComparison.OrdinalIgnoreCase));
                return report.ValueKind == JsonValueKind.Object ? Bool(report, feature) : fallback;
            });
            return new(supported > 0, supported < enabled.Length);
        }

        return new(enabled.Length > 0, Support("supportsColor", true), Support("supportsWhitepoint", true),
            Support("supportsSaturation", Bool(capabilities, "saturation")));
    }

    private readonly record struct LevelSupport(bool Supported, bool Limited);

    private readonly record struct LevelOutput(bool HasEnabledDisplays, LevelSupport Color, LevelSupport Whitepoint,
        LevelSupport Saturation)
    {
        public string Describe(bool desktopWideSaturation)
        {
            if (!HasEnabledDisplays)
                return "";

            var limits = new List<string>();
            void Add(string name, LevelSupport support)
            {
                if (support.Limited)
                    limits.Add(support.Supported
                        ? $"{name} is available on some enabled displays."
                        : $"{name} is unavailable on the enabled displays.");
            }

            Add("Color temp", Color);
            Add("White point", Whitepoint);
            if (desktopWideSaturation)
                limits.Add("Desktop-wide saturation requires matching settings across all active displays.");
            else
                Add("Saturation", Saturation);
            return string.Join(" ", limits);
        }
    }
}
