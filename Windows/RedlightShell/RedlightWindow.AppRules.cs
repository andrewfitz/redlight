using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace RedlightShell;

internal sealed partial class RedlightWindow
{
    private TextBlock appRuleName = null!;
    private Button appRuleEdit = null!;
    private Grid appRuleLine = null!;
    private ForegroundRuleApp? openedOverApp;
    private bool capturingAppRuleContext;
    private bool editingGlobalLevels;
    private string? sliderGestureChannel;
    private ForegroundRuleApp? sliderGestureApp;
    private string? sliderGestureRule;
    private bool sliderGestureBeforeContext;

    private void AddAppRuleLine()
    {
        appRuleName = EmberControls.PopoverLabel("", palette.Text, 12, true);
        appRuleName.TextTrimming = TextTrimming.CharacterEllipsis;
        appRuleEdit = EmberControls.Button(palette, "", "SwitchRuleSliderTarget");
        appRuleEdit.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        appRuleEdit.Foreground = palette.Muted;
        appRuleEdit.Padding = new Thickness(0);
        appRuleEdit.FontSize = 12;
        appRuleEdit.MinHeight = 0;
        appRuleEdit.Height = 18;
        appRuleEdit.Click += (_, _) =>
        {
            editingGlobalLevels = !editingGlobalLevels;
            ApplyStatus();
        };

        appRuleLine = Row(8, GridLength.Auto);
        appRuleLine.Height = 18;
        appRuleLine.Visibility = Visibility.Collapsed;
        EmberControls.Column(appRuleLine, appRuleName, 0);
        EmberControls.Column(appRuleLine, appRuleEdit, 1);
        modePane.Body.Children.Add(appRuleLine);
    }

    internal void BeginAppRulePopupSession()
    {
        openedOverApp = null;
        editingGlobalLevels = false;
        capturingAppRuleContext = true;
        if (connected && appRuleLine.Visibility == Visibility.Visible)
            ApplyStatus();
    }

    internal void EndAppRulePopupSession()
    {
        openedOverApp = null;
        editingGlobalLevels = false;
        capturingAppRuleContext = false;
        sliderGestureChannel = null;
        sliderGestureApp = null;
        sliderGestureRule = null;
        sliderGestureBeforeContext = false;
        rules.ResetPopupSession();
    }

    // The first status after opening identifies the app that was in front before Redlight.
    // The host excludes its own windows and the taskbar from foreground tracking.
    private bool CaptureAppRuleContext(JsonElement next)
    {
        if (!capturingAppRuleContext)
            return false;
        openedOverApp = ReadForegroundRuleApp(next);
        capturingAppRuleContext = false;
        return true;
    }

    private static ForegroundRuleApp? ReadForegroundRuleApp(JsonElement value) =>
        Text(value, "foregroundAppId") is { Length: > 0 } id &&
        Get(value, "foregroundProcessId").ValueKind == JsonValueKind.Number &&
        Get(value, "foregroundProcessId").TryGetUInt32(out var process)
            ? new(id, process) : null;

    private EmberAppRules.Rule? AppRuleTarget()
    {
        if (!connected || openedOverApp is null || !openedOverApp.Matches(ReadForegroundRuleApp(status)))
            return null;
        var rule = EmberAppRules.ReadRule(Get(status, "currentApp"));
        return rule is { Kind: "hold" or "shift" } ? rule : null;
    }

    private void PaintAppRuleLine(EmberAppRules.Rule? target, bool automatic)
    {
        appRuleLine.Visibility = target is null ? Visibility.Collapsed : Visibility.Visible;
        if (target is null)
            return;
        appRuleName.Text = $"{target.Name}: {EmberAppRules.Title(target.Kind)}";
        appRuleName.Foreground = editingGlobalLevels ? palette.Muted : palette.Text;
        var mode = automatic ? "Auto" : "Manual";
        var kind = EmberAppRules.Title(target.Kind);
        ToolTipService.SetToolTip(appRuleName, editingGlobalLevels
            ? $"The sliders set {mode}; {target.Name} keeps its {kind}"
            : $"While {target.Name} is in front, the sliders set its {kind}");
        AutomationProperties.SetName(appRuleName, editingGlobalLevels
            ? $"{target.Name} has a {kind}; the sliders set {mode}"
            : $"The sliders set the {kind} for {target.Name}");
        var action = editingGlobalLevels ? $"Edit {target.Name}" : $"Edit {mode} instead";
        appRuleEdit.Content = action;
        AutomationProperties.SetName(appRuleEdit, action);
    }

    private void WireAppRuleSlider(EmberLevel level, string channel)
    {
        level.SliderInteractionStarted += () =>
        {
            sliderGestureChannel = channel;
            sliderGestureBeforeContext = capturingAppRuleContext;
            sliderGestureRule = editingGlobalLevels ? null : AppRuleTarget()?.Id;
            sliderGestureApp = sliderGestureRule is null ? null : openedOverApp;
        };
        level.SliderInteractionEnded += () =>
        {
            if (sliderGestureChannel == channel)
            {
                sliderGestureChannel = null;
                sliderGestureRule = null;
                sliderGestureApp = null;
                sliderGestureBeforeContext = false;
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!ReconcileInputStatus() && popupVisible && !level.DraggingValue && inFlight.Count == 0 && pending.Count == 0)
                        ApplyStatus();
                });
            }
        };
    }

    private bool RouteAppRuleLevel(string channel, double value)
    {
        if (capturingAppRuleContext)
            return true;
        var rule = editingGlobalLevels ? null : AppRuleTarget();
        if (sliderGestureChannel == channel)
        {
            if (sliderGestureBeforeContext && rule is not null)
                return true;
            if (sliderGestureRule is null)
                return false;
            if (sliderGestureApp?.Matches(openedOverApp) != true ||
                !string.Equals(sliderGestureRule, rule?.Id, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        if (rule is null || openedOverApp is null)
            return false;
        pending[AppRuleWriteKey(channel)] = new AppRuleLevelCommand(rule.Id, openedOverApp, channel, value);
        ScheduleInputWrite();
        return true;
    }

    private double DisplayedAppRuleLevel(EmberAppRules.Rule rule, string channel)
    {
        return pending.TryGetValue(AppRuleWriteKey(channel), out var command) &&
               command is AppRuleLevelCommand queued && queued.Matches(rule, openedOverApp)
            ? queued.Value : rule.ShownLevel(status, channel);
    }

    private bool AnyAppRuleWrite(string channel) =>
        pending.ContainsKey(AppRuleWriteKey(channel)) || inFlight.Contains(AppRuleWriteKey(channel));

    private static string AppRuleWriteKey(string channel) => $"app-rule-{channel}";

    private sealed record ForegroundRuleApp(string Id, uint ProcessId)
    {
        public bool Matches(ForegroundRuleApp? other) => other is not null && other.ProcessId == ProcessId &&
            string.Equals(Id, other.Id, StringComparison.OrdinalIgnoreCase);
    }

    private sealed record AppRuleLevelCommand(string RuleId, ForegroundRuleApp App, string Channel, double Value, bool IncludeStatus = true)
    {
        public bool Matches(EmberAppRules.Rule rule, ForegroundRuleApp? app) =>
            App.Matches(app) && string.Equals(RuleId, rule.Id, StringComparison.OrdinalIgnoreCase);

        public object Payload() => new
        {
            command = "appsAdjust",
            bundleID = RuleId,
            foregroundAppId = App.Id,
            foregroundProcessId = App.ProcessId,
            channel = Channel,
            value = Value,
            includeStatus = IncludeStatus,
        };
    }
}
