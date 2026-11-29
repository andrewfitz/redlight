using System.Text.Json;

namespace Redlight.Engine;

public sealed partial class ProductEngine
{
    private static readonly JsonElement EmptyRule = JsonSerializer.SerializeToElement<object?>(null);
    private DisplaySnapshot? displaySnapshot;
    private AppSnapshot? appSnapshot;
    private StoredRule[]? appRulePageSource;
    private Guid appRulePageRevision;
    private PresetStatus[]? snapshotPresetSource;
    private IReadOnlyList<PresetStatus> snapshotPresets = [];

    private sealed record DisplaySnapshot(DisplayDescriptor[] Inventory, Dictionary<string, DisplayPreference> Preferences,
        IReadOnlyList<DisplayStatus> Displays, DisplayStatus? KelvinDisplay, BandStatus? KelvinRange, bool Enabled);

    private sealed record AppSnapshot(StoredRule[] Source, ForegroundApp? Foreground, StoredRule? Rule,
        AppStatus? Current, IReadOnlyList<AppStatus> Rules, bool Truncated);

    private DisplaySnapshot SnapshotDisplays()
    {
        if (displaySnapshot is { } snapshot && snapshot.Inventory == displays && snapshot.Preferences == settings.Displays)
            return snapshot;

        var statuses = new DisplayStatus[displays.Length];
        DisplayStatus? firstEnabled = null;
        for (var index = 0; index < displays.Length; index++)
        {
            var display = displays[index];
            var preference = Preference(display.Key);
            var status = new DisplayStatus(display.Key, index + 1, display.Name, preference.Enabled, preference.Inverted,
                preference.ColorOverride, preference.WhitepointOverride, preference.SaturationOverride)
            {
                InternalPanel = display.InternalPanel,
                Kelvins = display.Kelvins,
                KelvinSource = display.KelvinSource
            };
            statuses[index] = status;
            if (preference.Enabled)
                firstEnabled ??= status;
        }

        var descriptor = firstEnabled ?? statuses.FirstOrDefault();
        var known = descriptor?.Kelvins?.OfType<double>().ToArray();
        return displaySnapshot = new(displays, settings.Displays, Array.AsReadOnly(statuses), descriptor,
            known is { Length: > 0 } ? new(known.Min(), known.Max()) : null, firstEnabled != null);
    }

    private AppSnapshot SnapshotApps()
    {
        if (appSnapshot is { } snapshot && snapshot.Source == settings.Rules && snapshot.Foreground == foreground)
            return snapshot;

        var activeRule = ActiveRule;
        var current = foreground == null ? null : activeRule?.ToStatus(foreground.Name)
            ?? new AppStatus(foreground.BundleID, foreground.Name, EmptyRule);
        var page = BuildAppRulesPage(0, activeRule);
        return appSnapshot = new(settings.Rules, foreground, activeRule, current, page.Rules,
            page.NextOffset.HasValue);
    }

    public (IReadOnlyList<AppStatus> Rules, int? NextOffset, Guid Revision) GetAppRulesPage(int offset,
        Guid? expectedRevision = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        lock (gate)
        {
            if (appRulePageSource != settings.Rules)
            {
                appRulePageSource = settings.Rules;
                appRulePageRevision = Guid.NewGuid();
            }
            if (expectedRevision is { } revision && revision != appRulePageRevision)
                throw new InvalidOperationException("App rules changed during listing. Run redlight apps list again.");
            var page = BuildAppRulesPage(offset, ActiveRule);
            return (page.Rules, page.NextOffset, appRulePageRevision);
        }
    }

    private (IReadOnlyList<AppStatus> Rules, int? NextOffset) BuildAppRulesPage(int offset, StoredRule? activeRule)
    {
        var rules = new List<AppStatus>();
        var remaining = AppRuleReplyBudget;
        while (offset < settings.Rules.Length)
        {
            var rule = settings.Rules[offset];
            var status = rule.ToStatus(activeRule == rule ? foreground?.Name : null);
            var bytes = RuleReplyBytes(status);
            if (bytes > remaining)
                return (rules.AsReadOnly(), offset);
            rules.Add(status);
            remaining -= bytes;
            offset++;
        }
        return (rules.AsReadOnly(), null);
    }

    private IReadOnlyList<PresetStatus> SnapshotPresets()
    {
        if (snapshotPresetSource != settings.Presets)
        {
            snapshotPresetSource = settings.Presets;
            snapshotPresets = Array.AsReadOnly((PresetStatus[])settings.Presets.Clone());
        }
        return snapshotPresets;
    }
}
