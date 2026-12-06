using System.Text.Json;
using Redlight.Engine;

var root = Path.Combine(Path.GetTempPath(), "Redlight.Engine.Tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    ManualAndPersistence(Path.Combine(root, "manual"));
    ManualSmokeSequence(Path.Combine(root, "native-manual-sequence"));
    PresetFadeMatchesMac(Path.Combine(root, "preset-fade"));
    DisplayPanelInventory(Path.Combine(root, "panel-inventory"));
    StableStatus(Path.Combine(root, "stable-status"));
    RulesAndPause(Path.Combine(root, "rules"));
    AppRuleModeTransitions(Path.Combine(root, "rule-mode-transitions"));
    VersionedAppRule(Path.Combine(root, "versioned-rule"));
    SaturationUnavailable(Path.Combine(root, "saturation-unavailable"));
    PopupRuleSliders(Path.Combine(root, "rule-sliders"));
    SaturationDragPreview(Path.Combine(root, "saturation-preview"));
    ColoredRuleKeepsTheTint(Path.Combine(root, "colored-rule"));
    AutoAndSunrise(Path.Combine(root, "auto"));
    DeviceLocationTravel(Path.Combine(root, "device-location"));
    DeviceLocationChoice(Path.Combine(root, "device-choice"));
    DeviceFixBeforeZoneNotice(Path.Combine(root, "device-before-zone-notice"));
    LearnedAutomation(Path.Combine(root, "learning"));
    RefreshScheduleTests.Run(Path.Combine(root, "refresh"));
    DwellPersistence(Path.Combine(root, "dwell"));
    LegacyAndFutureSchema(Path.Combine(root, "versions"));
    SettingsRecoveryTests.Run(Path.Combine(root, "settings-recovery"));
    Console.WriteLine("Redlight.Engine checks passed.");
}
finally
{
    Directory.Delete(root, recursive: true);
}

static ProductStatus Send(ProductEngine engine, string json)
{
    using var document = JsonDocument.Parse(json);
    var result = engine.Execute(document.RootElement);
    Check(result.Ok, result.Error?.Message ?? json);
    return result.Status ?? throw new Exception("Expected a status.");
}

static bool TryPreview(ProductEngine engine, string json)
{
    using var document = JsonDocument.Parse(json);
    return engine.Execute(document.RootElement).Ok;
}

static CommandError Reject(ProductEngine engine, string json)
{
    using var document = JsonDocument.Parse(json);
    var result = engine.Execute(document.RootElement);
    Check(!result.Ok, $"Unexpected success for {json}");
    return result.Error ?? throw new Exception("Expected an error.");
}

static void Check(bool expected, string message)
{
    if (!expected)
        throw new Exception(message);
}

static DisplayDescriptor[] Displays() =>
[
    new("desk", "Wide Monitor", true)
    {
        Kelvins = Enumerable.Range(0, 101).Select(i => (double?)(1000 + i * 55)).ToArray(),
        KelvinSource = "icc"
    },
    new("mobile", "Wide Companion")
];

static void DisplayPanelInventory(string path)
{
    using var engine = new ProductEngine(path, new TestOutput(), clock: new ManualClock());
    var panel = new DisplayDescriptor("internal", "Generic Monitor") { InternalPanel = true };
    var external = new DisplayDescriptor("external", "Generic Monitor", true) { InternalPanel = false };
    engine.SetDisplays([external, panel]);
    var first = engine.Snapshot().Displays;
    Check(first[0].InternalPanel == false && first[1].InternalPanel == true, "Display class must follow connector identity, even with identical names and an external primary display.");

    engine.SetDisplays([panel, external with { InternalPanel = null }]);
    var reconnected = JsonSerializer.SerializeToElement(engine.Snapshot().Displays, CommandReply.JsonOptions);
    Check(reconnected[0].GetProperty("key").GetString() == "internal" && reconnected[0].GetProperty("internalPanel").GetBoolean(),
        "A reordered built-in panel must keep its connector class on the wire.");
    Check(!reconnected[1].TryGetProperty("internalPanel", out _), "A new unknown connector must not keep its former classification.");
}

static void StableStatus(string path)
{
    using var engine = new ProductEngine(path, new TestOutput(), new TestAuto(), new ManualClock());
    var kelvins = Enumerable.Range(0, 101).Select(i => (double?)(1500 + 50 * i)).ToArray();
    engine.SetDisplays([new("desk", "Desk") { Kelvins = kelvins }]);
    engine.SetForegroundApp(new("editor.exe", "Editor"));
    Send(engine, """{"command":"master","value":true}""");
    var initial = Send(engine, """{"command":"adaptive","value":"on"}""");
    var later = engine.Snapshot(false);
    Check(initial.SolarTimeline.Count > 1 && ReferenceEquals(initial.SolarTimeline, later.SolarTimeline),
        "An unchanged solar arc should be reused between status replies.");
    Check(initial.Displays is IList<DisplayStatus> { IsReadOnly: true }
        && initial.Kelvins is IList<double?> { IsReadOnly: true }
        && initial.Presets is IList<PresetStatus> { IsReadOnly: true }
        && initial.SolarTimeline is IList<SolarSampleStatus> { IsReadOnly: true },
        "Shared status collections should be read-only.");
    kelvins[0] = 2300;
    Check(engine.Snapshot(false).KelvinRange?.Min == 1500 && initial.Kelvins?[0] == 1500,
        "The installed calibration must be isolated from changes to the source inventory.");
    var nudged = Send(engine, """{"command":"color","value":5,"slider":true}""");
    Check(!ReferenceEquals(initial.SolarTimeline, nudged.SolarTimeline)
        && initial.SolarTimeline[0].Color != nudged.SolarTimeline[0].Color,
        "A manual Auto adjustment should immediately change the chart values without altering older snapshots.");
    var ruled = Send(engine, """{"command":"appsSet","bundleID":"editor.exe","rule":{"pause":{}}}""");
    Check(initial.AppRules.Count == 0 && ruled.ActiveApp?.Name == "Editor" && ruled.AppRules.Count == 1,
        "Saving an app rule should update the foreground and saved rules in the next status.");
    engine.SetForegroundApp(new("editor.exe", "An updated name"));
    var renamed = engine.Snapshot(false);
    Check(renamed.AppRules[0].Name == "An updated name" && ruled.AppRules[0].Name == "Editor",
        "A foreground name change should invalidate app status without changing an earlier response.");
}

static void SaturationDragPreview(string path)
{
    var output = new TestOutput();
    var clock = new ManualClock();
    using var engine = new ProductEngine(path, output, clock: clock);
    engine.SetDisplays(Displays());
    Send(engine, """{"command":"master","value":true}""");
    clock.Advance(TimeSpan.FromSeconds(3));
    var before = Send(engine, """{"command":"saturation","value":24}""");
    Check(!before.SaturationEnabled && output.Effects[0].Saturation == 100, "Disabled Saturation must be neutral.");
    Check(TryPreview(engine, """{"command":"saturationPreview","value":24}""") && output.Effects[0].Saturation == 24 &&
        engine.Snapshot().Saturation == new LevelStatus(24, 100), "Holding the slider must preview without enabling the switch.");
    Send(engine, """{"command":"saturation","value":48}""");
    Check(output.Effects[0].Saturation == 48, "The temporary output must follow the stored global slider value.");
    Check(TryPreview(engine, """{"command":"saturationPreview","value":null}""") && output.Effects[0].Saturation == 100,
        "Releasing the slider must restore the neutral output.");
    TryPreview(engine, """{"command":"saturationPreview","value":10}""");
    clock.Advance(TimeSpan.FromSeconds(2));
    engine.Refresh();
    Check(output.Effects[0].Saturation == 100 && engine.Snapshot().Saturation.Set == 48,
        "Losing the shell must release only the temporary preview.");
    engine.SetForegroundApp(new("editor.exe", "Editor"));
    Send(engine, """{"command":"appsSet","bundleID":"editor.exe","rule":{"hold":{"color":70,"whitepoint":80,"saturation":58}}}""");
    clock.Advance(TimeSpan.FromSeconds(2));
    TryPreview(engine, """{"command":"saturationPreview","value":0}""");
    Check(output.Effects[0].Saturation == 58, "An app saturation override takes priority over the global preview.");
}

// A Colored rule keeps the global tint and leaves out the saturation pass, which slows
// apps that redraw with OpenGL under the compositor overlay.
static void ColoredRuleKeepsTheTint(string path)
{
    var output = new TestOutput();
    var clock = new ManualClock();
    using var engine = new ProductEngine(path, output, clock: clock);
    engine.SetDisplays(Displays());
    Send(engine, """{"command":"master","value":true}""");
    Send(engine, """{"command":"color","value":55}""");
    Send(engine, """{"command":"saturation","value":30}""");
    Send(engine, """{"command":"saturationEnabled","value":true}""");
    clock.Advance(TimeSpan.FromSeconds(3));
    engine.Refresh();
    Check(output.Effects[0].Saturation == 30, "Global saturation must reach the output before the rule applies.");
    engine.SetForegroundApp(new("sublime_text.exe", "Sublime Text"));
    var colored = Send(engine, """{"command":"appsSet","bundleID":"sublime_text.exe","rule":{"colored":{}}}""");
    clock.Advance(TimeSpan.FromSeconds(3));
    engine.Refresh();
    Check(colored.Color.Target == colored.Color.Set && colored.Saturation.Target == 100,
        "A Colored rule must keep the tint and show full color.");
    Check(output.Effects[0].Saturation == 100, "A Colored rule must leave the saturation pass out.");
    Check(colored.AppRules.Single().Rule.TryGetProperty("colored", out var stored) &&
          stored.EnumerateObject().Count() == 0, "A Colored rule is stored without amounts.");
    engine.SetForegroundApp(new("explorer.exe", "Explorer"));
    clock.Advance(TimeSpan.FromSeconds(3));
    engine.Refresh();
    Check(output.Effects[0].Saturation == 30, "Leaving the app must restore global saturation.");
}

static void PopupRuleSliders(string path)
{
    using var engine = new ProductEngine(path, new TestOutput(), auto: new TestAuto());
    const string foreground = @"C:\Apps\editor.exe";
    engine.SetDisplays(Displays());
    engine.SetForegroundApp(new(foreground, "Editor") { ProcessId = 123 });
    Send(engine, """{"command":"master","value":true}""");
    Send(engine, """{"command":"color","value":60}""");
    Send(engine, """{"command":"whitepoint","value":81}""");
    Send(engine, """{"command":"appsSet","bundleID":"editor.exe","rule":{"hold":{"color":30,"whitepoint":77}}}""");

    ProductStatus Adjust(string channel, int value)
    {
        var request = JsonSerializer.Serialize(new
        {
            command = "appsAdjust", bundleID = "editor.exe", foregroundAppId = foreground,
            foregroundProcessId = 123, channel, value,
        });
        return Send(engine, request);
    }

    var held = Adjust("color", 43);
    Check(held.ForegroundAppId == foreground && held.ForegroundProcessId == 123 &&
          held.Color == new LevelStatus(60, 43) && held.Whitepoint.Target == 77,
        "Popup Hold adjustment must preserve global values and other app channels.");
    var saturated = Adjust("saturation", 37);
    Check(!saturated.SaturationEnabled && saturated.Saturation.Target == 37,
        "App saturation must be independent of the global switch.");
    Check(Adjust("saturation", 100).Saturation.Target == 100, "Full popup saturation must clear the app override.");

    Send(engine, """{"command":"appsSet","bundleID":"editor.exe","rule":{"shift":{"color":10,"whitepoint":-4}}}""");
    var shifted = Adjust("whitepoint", 75);
    Check(shifted.Whitepoint == new LevelStatus(81, 75) && shifted.Color.Target == 70,
        "Popup Shift adjustment must convert the displayed value to an offset and preserve color.");
    Send(engine, """{"command":"adaptive","value":true}""");
    Send(engine, """{"command":"limits","channel":"color","min":55,"max":55}""");
    var before = engine.Snapshot().CurrentApp!.Rule.GetProperty("shift").GetProperty("color").GetInt32();
    var fixedChannel = Adjust("color", 15);
    Check(fixedChannel.Color.Target == fixedChannel.Color.Set &&
          fixedChannel.CurrentApp!.Rule.GetProperty("shift").GetProperty("color").GetInt32() == before,
        "A fixed Auto Shift channel must preserve its saved offset.");

    engine.SetForegroundApp(new(foreground, "Editor") { ProcessId = 456 });
    var stale = Adjust("whitepoint", 2);
    Check(stale.CurrentApp!.Rule.GetProperty("shift").GetProperty("whitepoint").GetInt32() == -6,
        "An app relaunched in another process must ignore queued drag updates.");
    engine.SetForegroundApp(new(foreground, "Editor") { ProcessId = 123 });
    Send(engine, """{"command":"appsRemove","bundleID":"editor.exe"}""");
    Check(Adjust("whitepoint", 2).AppRules.Count == 0,
        "A queued edit must neither recreate a removed rule nor adjust global sliders.");
}

static void PresetFadeMatchesMac(string path)
{
    // The Mac fades a preset over DisplayManager.Defaults.adaptiveFadeDuration, two seconds.
    var clock = new ManualClock();
    var output = new TestOutput();
    using var engine = new ProductEngine(path, output, clock: clock);
    engine.SetDisplays(Displays());
    Send(engine, """{"command":"master","value":true}""");
    clock.Advance(TimeSpan.FromSeconds(5));
    engine.Refresh();
    Check(!engine.Snapshot().Fading, "The turn-on fade must finish before the preset is chosen.");

    Check(Send(engine, """{"command":"preset","value":"night"}""").Fading, "A preset must fade in.");
    clock.Advance(TimeSpan.FromSeconds(1));
    engine.Refresh();
    var midway = output.Effects.First(effect => effect.Enabled);
    Check(engine.Snapshot().Fading && midway.Color is > 25 and < 100,
        "A preset must still be fading one second after it is chosen.");
    clock.Advance(TimeSpan.FromSeconds(1.1));
    engine.Refresh();
    var landed = output.Effects.First(effect => effect.Enabled);
    Check(!engine.Snapshot().Fading && landed is { Color: 25, Whitepoint: 27 },
        "A preset must land two seconds after it is chosen.");
}

static void ManualAndPersistence(string path)
{
    var clock = new ManualClock();
    var output = new TestOutput();
    using (var engine = new ProductEngine(path, output, clock: clock))
    {
        engine.SetDisplays(Displays());
        Check(!Send(engine, """{"v":9,"command":{"command":"status"}}""").Enabled,
            "First-run output must be disabled and nested Windows commands must parse.");
        var active = Send(engine, """{"v":9,"command":{"master":{"_0":"on"}}}""");
        Check(active.On && active.Displays[0].Enabled && !active.Displays[1].Enabled, "Master did not select the primary display.");
        Check(active.ColorKelvin?.Set == 6500 && active.KelvinSource == "icc", "Display Kelvin calibration did not reach status.");
        var warm = Send(engine, """{"v":9,"command":{"preset":{"_0":"warm"}}}""");
        Check(warm.ActivePreset == "warm" && warm.Color.Set == 70 && warm.Whitepoint.Set == 80, "Warm preset mismatch.");
        var step = Send(engine, """{"v":9,"command":{"step":{"_0":"whitepoint","_1":-7.25}}}""");
        Check(step.Whitepoint.Set == 73 && step.ActivePreset == null, "Step must round the delta and leave the preset.");
        var kelvin = Send(engine, """{"command":"colorKelvin","value":3750}""");
        Check(kelvin.Color.Set == 50 && kelvin.ColorKelvin?.Target == 3750, "Kelvin interpolation failed.");
        Send(engine, """{"command":"savePreset","value":"late"}""");
        Check(Reject(engine, """{"command":"display","selector":"Wide","value":"on"}""").Code == "invalidInput",
            "Ambiguous display selector was accepted.");
        Send(engine, """{"v":9,"command":{"display":{"_0":{"number":{"_0":2}},"_1":"on"}}}""");
        Send(engine, """{"command":"displayOverride","selector":"mobile","channel":"color","value":24}""");
        clock.Advance(TimeSpan.FromSeconds(1));
        engine.Refresh();
        Check(output.Effects[1].Color == 24, "Display override did not reach output.");
        Send(engine, """{"command":"master","value":"off"}""");
        engine.SetDisplays([Displays()[0]]);
        Send(engine, """{"command":"master","value":"on"}""");
        engine.SetDisplays(Displays());
        Check(!engine.Snapshot().Displays[1].Enabled, "Master off did not clear a previously enabled display.");
    }
    Check(output.Disposed, "Dispose did not release the output.");

    using var reopened = new ProductEngine(path, new TestOutput(), clock: clock);
    reopened.SetDisplays(Displays());
    var saved = reopened.Snapshot();
    Check(saved.On && saved.ActivePreset == "deep-red" && saved.Presets[^1].Color == 50
        && saved.Displays[1].ColorOverride == 24, "Saved configuration was not restored.");
    var cleared = Send(reopened, """{"command":"displayOverride","selector":"mobile","channel":"color","value":null}""");
    Check(cleared.Displays[1].ColorOverride == null, "Explicit null should clear a display override.");
    Check(Reject(reopened, """{"v":8,"command":{"status":{}}}""").Code == "system", "Protocol version error mismatch.");
}

static void ManualSmokeSequence(string path)
{
    var clock = new ManualClock();
    var output = new TestOutput();
    using var engine = new ProductEngine(path, output, new TestAuto(), clock);
    const string key = @"windows:monitor:\\?\DISPLAY#DEFAULT_MONITOR#4&37A02407&0&UID0#{E6F07B5F-EE97-4A90-B076-33F57BF4EAA7}";
    engine.SetDisplays([new(key, "Generic Non-PnP Monitor", true)]);
    engine.SetPresence(true, false);
    engine.SetForegroundApp(new("Microsoft.PowerShell", "PowerShell"));
    Check(!Send(engine, """{"v":9,"command":{"status":{}}}""").On, "Fresh desktop must be off.");
    Send(engine, """{"v":9,"command":{"adaptive":{"_0":"off"}}}""");
    Send(engine, """{"v":9,"command":{"master":{"_0":"off"}}}""");
    clock.Advance(TimeSpan.FromMilliseconds(440));
    Send(engine, """{"v":9,"command":{"display":{"_0":{"all":{}},"_1":"on"}}}""");
    clock.Advance(TimeSpan.FromMilliseconds(465));
    Send(engine, """{"v":9,"command":{"color":{"_0":55}}}""");
    clock.Advance(TimeSpan.FromMilliseconds(350));
    Send(engine, """{"v":9,"command":{"whitepoint":{"_0":85}}}""");
    clock.Advance(TimeSpan.FromMilliseconds(355));
    Send(engine, """{"v":9,"command":{"master":{"_0":"on"}}}""");
    clock.Advance(TimeSpan.FromMilliseconds(430));
    var status = Send(engine, """{"v":9,"command":{"status":{}}}""");
    Check(status is { On: true, Fading: false, Peeking: false, PausedUntil: null }
        && status.Color.Target == 55 && status.Whitepoint.Target == 85,
        "Native manual smoke sequence did not reach its steady state.");
    Check(output.Effects.Single() == new DisplayEffect(key, true, 55, 85, 100, false),
        "Stable manual status did not match the last frame given to the output adapter.");

    var night = Send(engine, """{"command":"preset","value":"night"}""");
    Check(night.ActivePreset == "night" && night.Whitepoint.Set == 27 &&
        !night.WhitepointIsDefault && night.WhitepointAutoSettingsAreDefault &&
        night.Limits.Whitepoint == new BandStatus(50, 100),
        "Night must keep its own Manual white point without changing factory Auto limits.");
    var custom = Send(engine, """{"command":"limits","channel":"whitepoint","min":0,"max":100}""");
    Check(custom.ActivePreset == "night" && !custom.WhitepointAutoSettingsAreDefault,
        "A selected Manual preset must still report changes to the saved Auto settings.");
}

static void AppRuleModeTransitions(string path)
{
    var clock = new ManualClock();
    var output = new TestOutput();
    using var engine = new ProductEngine(path, output, new TestAuto(), clock);
    engine.SetDisplays([Displays()[0]]);
    Send(engine, """{"command":"master","value":"on"}""");
    Send(engine, """{"command":"adaptive","value":"on"}""");
    Send(engine, """{"command":"appsSet","bundleID":"hold.exe","rule":{"hold":{"color":20,"whitepoint":30}}}""");
    Send(engine, """{"command":"appsSet","bundleID":"pause.exe","rule":{"pause":{}}}""");
    Send(engine, """{"command":"appsSet","bundleID":"shift.exe","rule":{"shift":{"color":-20,"whitepoint":0}}}""");

    DisplayEffect Frame(double advance = 0)
    {
        clock.Advance(TimeSpan.FromSeconds(advance));
        engine.Refresh();
        return output.Effects.Single();
    }

    ProductStatus EnterHoldThenPause()
    {
        engine.SetForegroundApp(new("hold.exe", "Hold"));
        Check(Frame(3) is { Color: 20, Whitepoint: 30 }, "The Hold did not reach the display.");
        var model = engine.Snapshot();
        engine.SetForegroundApp(new("pause.exe", "Pause"));
        Check(Frame() is { Color: 20, Whitepoint: 30 }, "Pause jumped away from the displayed Hold.");
        Check(Frame(.2) is { Enabled: true, Color: > 20 and < 100, Whitepoint: > 30 and < 100 },
            "Pause must fade the held frame toward neutral.");
        return model;
    }

    var adaptiveModel = EnterHoldThenPause();
    var visible = Frame();
    var manual = Send(engine, """{"command":"adaptive","value":"off"}""");
    Check(manual.Color.Set == adaptiveModel.Color.Set && manual.Whitepoint.Set == adaptiveModel.Whitepoint.Set && Frame() == visible,
        "Auto off during app Pause saved the held frame or changed its fade.");
    Send(engine, """{"command":"adaptive","value":"on"}""");
    Check(Frame(.6) is { Enabled: false, Color: 100, Whitepoint: 100 }, "Changing modes restarted the app Pause fade.");
    manual = Send(engine, """{"command":"adaptive","value":"off"}""");
    Check(manual.Color.Set == adaptiveModel.Color.Set && manual.Whitepoint.Set == adaptiveModel.Whitepoint.Set,
        "Turning Auto on then off behind a Pause kept part of the Hold as Manual.");
    engine.FlushSettings();
    using (var reloaded = new ProductEngine(path, new TestOutput(), clock: clock))
    {
        var saved = reloaded.Snapshot();
        Check(!saved.Adaptive && saved.Color.Set == manual.Color.Set && saved.Whitepoint.Set == manual.Whitepoint.Set,
            "The unshifted Manual values did not survive reopening the settings.");
    }
    engine.SetForegroundApp(null);
    Check(Frame(1) is { Enabled: true } restored && restored.Color == manual.Color.Set && restored.Whitepoint == manual.Whitepoint.Set,
        "Leaving app Pause must reveal Manual's model values.");

    Send(engine, """{"command":"color","value":80}""");
    Send(engine, """{"command":"whitepoint","value":85}""");
    EnterHoldThenPause();
    visible = Frame();
    var preset = Send(engine, """{"command":"preset","value":"warm"}""");
    Check(preset.ActivePreset == "warm" && Frame() == visible, "Selecting a preset interrupted the held Pause frame.");
    Check(!Frame(.6).Enabled, "Selecting a preset extended the app Pause fade.");
    engine.SetForegroundApp(null);
    for (int i = 0; i < 8; ++i)
    {
        var frame = Frame(.1);
        Check(frame.Color >= Math.Min(80, preset.Color.Set) - 1e-6 &&
            frame.Whitepoint >= Math.Min(85, preset.Whitepoint.Set) - 1e-6,
            "Leaving app Pause showed part of the previous app's Hold.");
    }
    Check(Frame(3) is { Enabled: true } presetFrame && presetFrame.Color == preset.Color.Set &&
        presetFrame.Whitepoint == preset.Whitepoint.Set, "Leaving app Pause did not reveal the selected preset.");

    Send(engine, """{"command":"limits","channel":"color","min":60,"max":100}""");
    Send(engine, """{"command":"adaptive","value":"on"}""");
    engine.SetForegroundApp(new("shift.exe", "Shift"));
    var shiftedAuto = Frame(3);
    var autoColor = engine.Snapshot().Color.Set;
    Check(shiftedAuto.Color == Math.Max(60, autoColor - 20), "Auto Shift ignored its color band.");
    var shiftedManual = Send(engine, """{"command":"adaptive","value":"off"}""");
    Check(shiftedManual.Color.Set == autoColor && shiftedManual.Color.Target == autoColor - 20 &&
        shiftedManual.Fading && Frame().Color == shiftedAuto.Color,
        "Auto off under Shift must fade from its visible frame and keep the unshifted model.");
    var halfway = Frame(1).Color;
    Check(halfway < shiftedAuto.Color && halfway > shiftedManual.Color.Target && Frame(2).Color == shiftedManual.Color.Target,
        "Auto off under Shift must interpolate to the Manual target without overshooting.");

    Send(engine, """{"command":"limits","channel":"color","min":60,"max":60}""");
    Send(engine, """{"command":"color","value":70}""");
    Check(Frame().Color == 50, "Manual Shift must disregard the Auto pin.");
    var fixedAuto = Send(engine, """{"command":"adaptive","value":"on"}""");
    Check(fixedAuto.Color == new LevelStatus(60, 60) && fixedAuto.Fading && Frame().Color == 50 && Frame(3).Color == 60,
        "A Fixed Auto channel must fade from the visible Manual Shift to the unshifted pin.");
    Console.WriteLine($"App-rule transitions passed. Color/white point: Manual {manual.Color.Set}/{manual.Whitepoint.Set}, " +
        $"Warm {preset.Color.Set}/{preset.Whitepoint.Set}. Shift color: Auto to Manual {shiftedAuto.Color} → {halfway} → {shiftedManual.Color.Target}, " +
        "Manual to Fixed Auto 50 → 60.");
}

static void RulesAndPause(string path)
{
    var clock = new ManualClock();
    var output = new TestOutput();
    using (var engine = new ProductEngine(path, output, clock: clock))
    {
        engine.SetDisplays(Displays());
        Send(engine, """{"command":"master","value":"on"}""");
        Send(engine, """{"command":"invert","selector":"desk","value":"on"}""");
        Send(engine, """{"v":9,"command":{"apps":{"_0":{"set":{"_0":"notepad.exe","_1":{"hold":{"color":27.7,"whitepoint":63,"saturation":25}}}}}}}""");
        engine.SetForegroundApp(new("Microsoft.WindowsNotepad_test", "Notepad")
        {
            ExecutablePath = @"C:\Windows\System32\Notepad.exe"
        });
        var hold = engine.Snapshot();
        Check(hold.ActiveApp?.BundleID == "notepad.exe" && hold.Color == new LevelStatus(100, 28)
            && hold.Saturation == new LevelStatus(0, 25), "Hold failed to resolve by executable name.");
        Check(engine.TrayStatus() is { ShowsTint: true, Inverted: true, TargetColor: 28 },
            "The tray must show the Hold's effective color target while tint is visible.");
        Check(hold.ActiveApp!.Rule.TryGetProperty("hold", out _), "Rule must serialize as a Mac v9 enum.");
        var shortcut = Send(engine, """{"command":"shortcutStep","channel":"color","value":-5}""");
        Check(shortcut.Color == new LevelStatus(100, 23), "Foreground shortcut must edit the Hold, not the global slider.");
        var cli = Send(engine, """{"command":"step","channel":"color","value":-5}""");
        Check(cli.Color == new LevelStatus(95, 23), "CLI step must remain global under an app rule.");
        Send(engine, """{"command":"master","value":"off"}""");
        var offStep = Send(engine, """{"command":"shortcutStep","channel":"color","value":5}""");
        Check(!offStep.Enabled && offStep.ActiveApp == null && offStep.Color == new LevelStatus(95, 28),
            "A shortcut while off must still edit the foreground Hold without changing the global color.");
        Send(engine, """{"command":"master","value":"on"}""");
        Send(engine, """{"command":"appsSet","bundleID":"notepad.exe","rule":{"pause":{}}}""");
        clock.Advance(TimeSpan.FromSeconds(1));
        engine.Refresh();
        Check(engine.Snapshot().On && !output.Effects[0].Enabled && output.Effects[0].Inverted,
            "App Pause must conceal tint but preserve master selection and inversion.");
        Check(engine.TrayStatus() is { ShowsTint: false, Inverted: true },
            "After an app Pause completes, only inversion must remain in the tray state.");
        engine.SetForegroundApp(null);
        var peek = Send(engine, """{"command":"peek","value":"on"}""");
        Check(peek.Peeking && peek.On && engine.TrayStatus().PeekShowing, "Peek must preserve master status and show tray eyes.");
        engine.SetForegroundApp(new("notepad.exe", "Notepad"));
        Check(engine.Snapshot().Peeking && !engine.TrayStatus().PeekShowing, "App Pause must hide tray eyes during a held Peek.");
        engine.SetForegroundApp(null);
        Check(engine.TrayStatus().PeekShowing, "Leaving app Pause must restore eyes during a held Peek.");
        Send(engine, """{"command":"pauseFor","value":2}""");
        Send(engine, """{"command":"peek","value":"on"}""");
        Check(engine.Snapshot().Peeking && !engine.TrayStatus().PeekShowing, "Timed pause must hide tray eyes during a held Peek.");
        Send(engine, """{"command":"pause","value":"off"}""");
        Check(engine.TrayStatus().PeekShowing, "Resuming must restore eyes during a held Peek.");
        Send(engine, """{"command":"peek","value":"on","source":"shortcut"}""");
        Send(engine, """{"command":"peek","value":"off"}""");
        Check(engine.Snapshot().Peeking, "Releasing the CLI lease should not clear a shortcut lease.");
        Send(engine, """{"command":"peek","value":"off","source":"shortcut"}""");
        Check(!engine.Snapshot().Peeking, "Releasing every Peek lease must reveal tint.");
        Send(engine, """{"command":"peek","value":"on"}""");
        clock.Advance(TimeSpan.FromSeconds(3));
        Send(engine, """{"command":"peek","value":"renew"}""");
        clock.Advance(TimeSpan.FromSeconds(2));
        Check(engine.Snapshot().Peeking, "Peek lease renewal did not extend the hold.");
        clock.Advance(TimeSpan.FromSeconds(2));
        var beforeDiagnostics = output.Effects;
        var diagnostics = engine.Snapshot(refresh: false);
        Check(diagnostics.Peeking && ReferenceEquals(beforeDiagnostics, output.Effects),
            "A diagnostics snapshot applied a display effect after the Peek lease expired.");
        Check(!engine.Snapshot().Peeking, "Peek lease failed to expire without a client.");
        var pause = Send(engine, """{"v":9,"command":{"pauseFor":{"_0":{"minutes":{"_0":2}}}}}""");
        Check(!pause.On && pause.Enabled && pause.PausedUntil == clock.GetUtcNow().AddMinutes(2),
            "Timed pause did not preserve selected displays.");
        var before = engine.Snapshot().PausedUntil;
        Reject(engine, """{"command":"pauseFor","value":0}""");
        Check(engine.Snapshot().PausedUntil == before, "Invalid pause replaced a valid deadline.");
    }

    using var reopened = new ProductEngine(path, new TestOutput(), clock: clock);
    reopened.SetDisplays(Displays());
    Check(!reopened.Snapshot().On && reopened.Snapshot().PausedUntil.HasValue, "Pause failed to persist across restart.");
    Send(reopened, """{"command":"peek","value":"on"}""");
    Check(Send(reopened, """{"command":"peek","value":"tap"}""").On, "Tapping Peek during pause must resume.");
    Send(reopened, """{"command":"peek","value":"on","source":"shortcut"}""");
    var shortcutPause = Send(reopened, """{"command":"peek","value":"tap","source":"shortcut"}""");
    Check(shortcutPause.PausedUntil == clock.GetUtcNow().AddMinutes(30),
        "Tapping the Pause shortcut after a custom timer must use the default duration.");
    Send(reopened, """{"command":"pauseFor","value":1}""");
    clock.Advance(TimeSpan.FromMinutes(1));
    Check(reopened.Snapshot().On, "Timed pause failed to resume automatically.");
    Send(reopened, """{"command":"pauseFor","value":2}""");
    clock.SetWallClock(clock.GetUtcNow().AddMinutes(-1));
    Check(reopened.Snapshot().PausedUntil == clock.GetUtcNow().AddMinutes(2),
        "A wall-clock rewind must not extend a fixed-length pause.");
    Send(reopened, """{"command":"pause","value":"off"}""");
    Check(Send(reopened, """{"v":9,"command":{"apps":{"_0":{"remove":{"_0":"NOTEPAD.EXE"}}}}}""").AppRules.Count == 0,
        "App rule removal must be case-insensitive.");
}

static void DeviceLocationTravel(string path)
{
    var clock = new ManualClock();
    var auto = new TestAuto();
    var output = new TestOutput();
    using (var engine = new ProductEngine(path, output, auto, clock))
    {
        Send(engine, """{"command":"adaptive","value":true}""");
        Check(engine.DeviceLocationRefreshOffset() == -21600, "Auto must request a device fix in the current zone.");
        Send(engine, """{"command":"location","value":"device","latitude":41.88,"longitude":-87.63}""");
    }

    using var reopened = new ProductEngine(path, output, auto, clock);
    Check(reopened.Snapshot().LocationSource == "auto", "A same-zone device fix did not survive restart.");
    auto.Zone = ("W. Europe Standard Time", 3600, false);
    Check(reopened.Snapshot().LocationSource == "timeZone" && reopened.Snapshot().EffectiveLocation == null,
        "A device fix from the former zone must stop being used immediately.");
    reopened.SetAutomaticLocation(41.88, -87.63, -21600);
    Check(reopened.Snapshot().LocationSource == "timeZone", "An in-flight device fix from the former zone must be ignored.");
    reopened.SetAutomaticLocation(52.52, 13.4, 3600);
    Check(reopened.Snapshot().EffectiveLocation == new GeoCoordinate(52.52, 13.4), "A device fix for the new zone must take effect.");
    Send(reopened, """{"command":"location","value":"timezone"}""");
    Check(reopened.DeviceLocationRefreshOffset() == null, "Time-zone-only mode must disable device refresh.");
}

static void DeviceFixBeforeZoneNotice(string path)
{
    var chicago = new GeoCoordinate(41.88, -87.63);
    var edinburgh = new GeoCoordinate(55.95, -3.19);
    var oldZone = ("America/Chicago", -21600, false);
    var newZone = ("Europe/London", 0, false);

    void CheckMove(string name, GeoCoordinate fix, int ageMinutes, bool confirm, bool keep, bool estimate = true)
    {
        var directory = Path.Combine(path, name);
        var clock = new ManualClock();
        var auto = new TestAuto { Zone = oldZone };
        if (estimate)
        {
            auto.ZoneRepresentatives[oldZone.Item1] = chicago;
            auto.ZoneRepresentatives[newZone.Item1] = new(51.51, -0.13);
        }
        using (var engine = new ProductEngine(directory, new TestOutput(), auto, clock))
        {
            Send(engine, """{"command":"adaptive","value":true}""");
            engine.SetAutomaticLocation(fix.Latitude, fix.Longitude, oldZone.Item2, clock.GetUtcNow());
            clock.Advance(TimeSpan.FromMinutes(ageMinutes));
            if (confirm)
                engine.SetAutomaticLocation(fix.Latitude, fix.Longitude, oldZone.Item2, clock.GetUtcNow());
            var before = engine.Snapshot();
            Check(before.EffectiveLocation == fix, $"{name}: expected a fix before the zone changed.");

            auto.Zone = newZone;
            var after = engine.Snapshot();
            Check(after.LocationRevision != before.LocationRevision, $"{name}: a zone change must supersede the old chooser.");
            Check(keep ? after.LocationSource == "auto" && after.EffectiveLocation == fix : after.LocationSource == "timeZone",
                $"{name}: wrong location after the zone change.");
        }

        using var reopened = new ProductEngine(directory, new TestOutput(), auto, clock);
        Check(keep ? reopened.Snapshot().EffectiveLocation == fix : reopened.Snapshot().LocationSource == "timeZone",
            $"{name}: the zone change was not preserved across restart.");
    }

    CheckMove("fresh-arrival", edinburgh, 2, confirm: false, keep: true);
    CheckMove("stale-arrival", edinburgh, 15, confirm: false, keep: false);
    CheckMove("reconfirmed-arrival", edinburgh, 20, confirm: true, keep: true);
    CheckMove("fresh-old-side", chicago, 2, confirm: false, keep: false);
    CheckMove("missing-estimate", edinburgh, 2, confirm: false, keep: false, estimate: false);

    var raceClock = new ManualClock();
    var raceAuto = new TestAuto { Zone = oldZone };
    raceAuto.ZoneRepresentatives[oldZone.Item1] = chicago;
    raceAuto.ZoneRepresentatives[newZone.Item1] = new(51.51, -0.13);
    using var racing = new ProductEngine(Path.Combine(path, "zone-flips-during-choice"), new TestOutput(), raceAuto, raceClock);
    var revision = racing.Snapshot().LocationRevision;
    int reads = 0;
    raceAuto.BeforeZoneRead = () => { if (++reads == 2) raceAuto.Zone = newZone; };
    var reply = racing.Execute(JsonSerializer.SerializeToElement(new
    {
        command = "location", value = "device", latitude = chicago.Latitude, longitude = chicago.Longitude,
        locationRevision = revision, acquiredAt = raceClock.GetUtcNow()
    }));
    Check(reply.Ok && racing.Snapshot().LocationSource == "timeZone",
        "An old-side fix cannot bypass the carry test when the zone changes during its commit.");

}

static void DeviceLocationChoice(string path)
{
    var clock = new ManualClock();
    var auto = new TestAuto();
    using var engine = new ProductEngine(path, new TestOutput(), auto, clock);
    Send(engine, """{"command":"adaptive","value":true}""");

    CommandReply SubmitDevice(Guid revision, DateTimeOffset acquiredAt) => engine.Execute(JsonSerializer.SerializeToElement(new
    {
        command = "location", value = "device", latitude = 52.52, longitude = 13.4,
        locationRevision = revision, acquiredAt
    }));

    var beforeManual = engine.Snapshot().LocationRevision;
    Send(engine, """{"command":"location","value":"manual","latitude":41.88,"longitude":-87.63}""");
    Check(!SubmitDevice(beforeManual, clock.GetUtcNow()).Ok, "A late foreground device fix must not replace a manual choice.");
    engine.SetAutomaticLocation(52.52, 13.4, -21600, clock.GetUtcNow());
    Check(engine.Snapshot().LocationSource == "manual" && engine.Snapshot().Latitude == 41.88,
        "A late background device fix must not replace a manual choice.");

    var beforeEstimate = engine.Snapshot().LocationRevision;
    Send(engine, """{"command":"location","value":"timezone"}""");
    Check(!SubmitDevice(beforeEstimate, clock.GetUtcNow()).Ok && !engine.Snapshot().DeviceLocationEnabled,
        "A late foreground device fix must not re-enable device location after choosing the estimate.");

    var beforeTravel = engine.Snapshot().LocationRevision;
    var oldZoneFix = clock.GetUtcNow();
    clock.Advance(TimeSpan.FromSeconds(5));
    auto.Zone = ("W. Europe Standard Time", 3600, false);
    Check(!SubmitDevice(beforeTravel, clock.GetUtcNow()).Ok, "An in-flight choice from the former zone must be rejected.");
    var current = engine.Snapshot().LocationRevision;
    Check(!SubmitDevice(current, oldZoneFix).Ok, "A cached fix acquired before a zone change must be rejected.");
    Check(!SubmitDevice(current, clock.GetUtcNow().AddSeconds(1)).Ok, "A fix with a future acquisition time must be rejected.");
    Check(engine.Snapshot().LocationRevision == current, "Status and rejected attempts must preserve the current revision.");
    Check(SubmitDevice(current, clock.GetUtcNow()).Ok && engine.Snapshot().LocationSource == "auto",
        "A current foreground fix should activate Windows location.");
    Check(engine.Snapshot().LocationRevision != current, "A committed device choice must supersede a concurrent chooser.");

    clock.Advance(TimeSpan.FromMinutes(45));
    engine.SetAutomaticLocation(52.52, 13.4, 3600, clock.GetUtcNow().AddMinutes(-10));
    Check(!engine.Snapshot().DeviceLocationCached, "A valid recent cached reading should be marked current.");
    clock.Advance(TimeSpan.FromMinutes(50));
    Check(engine.Snapshot().DeviceLocationCached, "Freshness should expire from acquisition time, not receipt time.");
}

static void VersionedAppRule(string path)
{
    using var engine = new ProductEngine(path, new TestOutput(), clock: new ManualClock());
    engine.SetDisplays(Displays());
    Send(engine, """{"command":"master","value":true}""");
    Send(engine, """
        {"command":"appsSet","bundleID":"C:\\Users\\a\\Discord\\app-1.0.2\\Discord.exe","kind":"pause"}
        """);
    var updated = @"C:\Users\a\Discord\app-1.0.3\Discord.exe";
    engine.SetForegroundApp(new(ApplicationIdentity.StablePath(updated), "Discord") { ExecutablePath = updated });
    Check(engine.Snapshot(refresh: false).ActiveApp?.Name == "Discord",
        "An existing full-path rule should follow updates in its versioned install folder.");

    var distinct = @"C:\Users\a\Other\app-1.0.3\Discord.exe";
    engine.SetForegroundApp(new(ApplicationIdentity.StablePath(distinct), "Other Discord") { ExecutablePath = distinct });
    Check(engine.Snapshot(refresh: false).ActiveApp is null, "A rule for another install root should not match.");
}

static void SaturationUnavailable(string path)
{
    var output = new TestOutput();
    using var engine = new ProductEngine(path, output, clock: new ManualClock());
    engine.SetDisplays(Displays());
    Send(engine, """{"command":"master","value":true}""");
    Send(engine, """{"command":"appsSet","bundleID":"test.exe","kind":"hold","color":60,"whitepoint":70,"saturation":20}""");
    output.Capabilities = new(Saturation: false);
    engine.SetForegroundApp(new("test.exe", "Test"));
    Check(output.Effects.All(effect => effect.Saturation == 100),
        "Stored app rules must use neutral saturation on unsupported outputs.");
    Reject(engine, """{"command":"saturationEnabled","value":true}""");
    Reject(engine, """{"command":"saturation","value":20}""");
    Reject(engine, """{"command":"saturationStep","value":-5}""");
    Reject(engine, """{"command":"appsSet","bundleID":"other.exe","kind":"hold","color":60,"whitepoint":70,"saturation":20}""");
}

static void AutoAndSunrise(string path)
{
    var clock = new ManualClock();
    var auto = new TestAuto();
    var output = new TestOutput();
    using var engine = new ProductEngine(path, output, auto, clock);
    engine.SetDisplays(Displays());
    Check(Send(engine, """{"command":"master","value":true}""").Fading, "Master on did not start a fade.");
    Check(TryPreview(engine, """{"command":"limitPreview","channel":"color","value":null}""") &&
        engine.Snapshot().Fading, "Clearing a finished drag must not interrupt a different fade.");
    Check(TryPreview(engine, """{"command":"limitPreview","channel":"color","value":5}""") &&
        engine.Snapshot().Fading, "A late preview tick in Manual must not interrupt a fade.");
    var located = Send(engine, """{"command":"location","value":"device","latitude":35,"longitude":-110}""");
    Check(!located.Adaptive && located.Latitude is null && located.EffectiveLocation == new GeoCoordinate(35, -110),
        "Manual mode must report the effective device location separately from a manual override.");
    engine.SetAutomaticLocation(36, -109);
    Check(engine.Snapshot().EffectiveLocation == new GeoCoordinate(36, -109),
        "A new device fix must refresh Settings immediately.");
    var automatic = Send(engine, """{"command":"adaptive","value":true}""");
    Check(automatic.Adaptive && automatic.LocationSource == "auto" && automatic.Color.Set == 42
        && automatic.Whitepoint.Set == 63 && automatic.SolarTimeline.Count > 0, "Auto band or location failed.");
    Check(automatic.SolarTimeline.All(point => point.Color == 42 && point.Whitepoint == 63),
        "The solar timeline should carry both Auto channels.");
    clock.Advance(TimeSpan.FromSeconds(1));
    engine.Refresh();
    var midpoint = output.Effects.First();
    var manual = Send(engine, """{"command":"adaptive","value":false}""");
    Check(!manual.Fading && midpoint.Color > 42 && midpoint.Color < 100 && manual.Color.Set == Math.Round(midpoint.Color, MidpointRounding.AwayFromZero) &&
        manual.Whitepoint.Set == Math.Round(midpoint.Whitepoint, MidpointRounding.AwayFromZero), "Manual must freeze the visible mid-fade Auto levels.");
    Send(engine, """{"command":"adaptive","value":true}""");
    var dimmed = Send(engine, """{"command":"whitepoint","value":57}""");
    Check(dimmed.Whitepoint.Set == 57 && dimmed.SolarTimeline.All(point => point.Whitepoint == 57),
        "Changing the Auto white point should retint the cached solar timeline immediately.");
    Check(TryPreview(engine, """{"command":"limitPreview","channel":"color","value":5}""") &&
        output.Effects.First().Color == 5, "Color-limit preview did not take effect immediately.");
    Check(engine.Snapshot().Color.Set == 42 && engine.Snapshot().Limits.Color == new BandStatus(0, 100),
        "Preview must not change the calculated Auto value or saved limits.");
    Check(engine.NextRefreshDelay(TimeSpan.FromSeconds(5)) <= TimeSpan.FromSeconds(2),
        "A lost gesture must schedule preview expiration.");
    clock.Advance(TimeSpan.FromSeconds(2));
    Check(engine.Snapshot().Color.Set == 42 && output.Effects.First().Color == 42,
        "Preview expiry must restore the calculated Auto value.");
    Check(TryPreview(engine, """{"command":"limitPreview","channel":"whitepoint","value":82}""") &&
        output.Effects.First().Whitepoint == 82, "White-point preview did not take effect immediately.");
    Check(TryPreview(engine, """{"command":"limitPreview","channel":"whitepoint","value":null}""") &&
        output.Effects.First().Whitepoint == 57, "Cancelling the preview did not restore Auto white point.");
    Check(TryPreview(engine, """{"command":"limitPreview","channel":"color","value":40}"""),
        "Could not begin preview before testing release.");
    var limits = Send(engine, """{"v":9,"command":{"limits":{"_0":"color","min":40,"max":60}}}""");
    Check(limits.Limits.Color == new BandStatus(40, 60) && limits.Color.Set == 48 && !limits.ColorIsDefault &&
        Math.Abs(output.Effects.First().Color - 48.4) < 1e-9, "Releasing the preview did not immediately apply the new Auto band.");
    Check(Send(engine, """{"command":"color","value":20}""").Color.Set == 40,
        "CLI Auto adjustment should clamp to its band.");
    Check(Send(engine, """{"command":"color","value":20,"slider":true}""").Color.Set == 20,
        "A UI slider drag can expand the Auto band.");
    Check(Send(engine, """{"command":"limits","channel":"color","min":45,"max":45}""").Color.Set == 45,
        "A pinned channel should not follow the curve.");
    Check(Send(engine, """{"command":"color","value":55}""").Limits.Color == new BandStatus(55, 55),
        "A manual nudge must move both endpoints of a pin.");
    var unpinned = Send(engine, """{"command":"limits","channel":"color","min":20,"max":60}""");
    Check(unpinned.Color.Set == 20, "Unpinning the same band must restore the Auto nudge from before it was pinned.");
    var pause = Send(engine, """{"v":9,"command":{"pauseFor":{"_0":{"untilSunrise":{}}}}}""");
    Check(pause.PausedUntil == automatic.NextSunrise && pause.PauseMinutes ==
        (int)Math.Ceiling((automatic.NextSunrise!.Value - clock.GetUtcNow()).TotalMinutes),
        "Sunrise pause did not report the duration until the calculator deadline.");
    var schedule = Send(engine, """{"v":9,"command":{"bedtime":{"_0":{"at":{"hour":22,"minute":15}}}}}""");
    Check(schedule.Bedtime == "22:15", "Bedtime wire decode failed.");
    Check(Send(engine, """{"command":"location","value":"timezone"}""").LocationSource == "timeZone",
        "Timezone fallback did not clear device location.");
}

static void LearnedAutomation(string path)
{
    var clock = new ManualClock();
    var calculator = new TestLearning();
    using (var engine = new ProductEngine(path, new TestOutput(), calculator, clock))
    {
        engine.SetDisplays(Displays());
        Send(engine, """{"command":"master","value":true}""");
        engine.SetPresence(true, false);
        Send(engine, """{"command":"adaptive","value":true}""");
        Check(calculator.LastTick is { Active: true, Attended: true }, "Native learning missed initial attended tick.");

        var learned = Send(engine, """{"command":"color","value":25,"slider":true}""");
        Check(learned.Color.Set == 25 && learned.Learning?.Anchors == 1, "Native learned nudge did not set output.");
        var savedPreset = Send(engine, """{"command":"savePreset","value":"warm"}""");
        Check(calculator.PresetAction is { Value: 25 } && savedPreset.Presets[1].Color == 25,
            "Saving a preset did not rebase learning to the visible output.");
        Send(engine, """{"command":"learn","value":"reset"}""");
        Check(engine.Snapshot().Learning?.Backups == 1, "Learning reset did not keep a restore point.");
        Send(engine, """{"command":"adaptive","value":false}""");
        Check(calculator.LastTick is { Active: false }, "Native learning was not notified when Auto stopped.");
    }

    using var reopened = new ProductEngine(path, new TestOutput(), new TestLearning(), clock);
    Check(reopened.Snapshot().Learning?.Backups == 1, "Learning history did not reload in Manual.");
    var restored = Send(reopened, """{"command":"learn","value":"restore"}""");
    Check(restored.Learning?.Backups == 0 && restored.Learning?.Anchors == 1, "Native restore did not recover learned values.");
}

static void DwellPersistence(string path)
{
    var clock = new ManualClock();
    var calculator = new TestLearning { RecordDwell = true };
    var file = Path.Combine(path, "settings.json");
    using (var engine = new ProductEngine(path, new TestOutput(), calculator, clock))
    {
        engine.SetDisplays(Displays());
        Send(engine, """{"command":"master","value":"on"}""");
        engine.SetPresence(true, false);
        Send(engine, """{"command":"adaptive","value":"on"}""");
        clock.Advance(TimeSpan.FromMilliseconds(350));
        engine.Refresh();
        var afterInitialSave = File.ReadAllText(file);
        clock.Advance(TimeSpan.FromSeconds(5));
        engine.Refresh();
        Check(File.ReadAllText(file) == afterInitialSave,
            "Attended ticks should not write their dwell samples to disk every five seconds.");
        clock.Advance(TimeSpan.FromMinutes(10));
        engine.Refresh();
        Check(File.ReadAllText(file).Contains("dwell:3", StringComparison.Ordinal),
            "The accumulated dwell should persist on the ten-minute timer.");
        clock.Advance(TimeSpan.FromSeconds(5));
        engine.Refresh();
        Check(!File.ReadAllText(file).Contains("dwell:4", StringComparison.Ordinal),
            "The cooldown should restart after a regular dwell save.");
    }
    Check(File.ReadAllText(file).Contains("dwell:4", StringComparison.Ordinal),
        "Quitting should flush dwell accumulated since the last save.");
}

static void LegacyAndFutureSchema(string path)
{
    Directory.CreateDirectory(path);
    var file = Path.Combine(path, "settings.json");
    File.WriteAllText(file, """
        {"schemaVersion":1,"intensity":0.42,"whitepoint":0.625,"saturation":0.3,
         "presets":[{"name":"Day","intensity":0.42,"whitepoint":0.625}],"activePresetIndex":0,
         "appRules":{"version":1,"rules":[{"bundleID":"one.exe","rule":{"shift":{"color":-3.5,"whitepoint":8}}},
          {"bundleID":"ONE.EXE","rule":{"pause":{}}},{"bundleID":"bad.exe","rule":{"hold":{"color":150,"whitepoint":80}}}]}}
        """);
    using (var legacy = new ProductEngine(path, new TestOutput()))
    {
        var migrated = legacy.Snapshot();
        Check(migrated.Color.Set == 42 && migrated.Whitepoint.Set == 50 && migrated.Saturation.Set == 30
            && migrated.SaturationEnabled && migrated.ActivePreset == "day" && migrated.AppRules.Count == 1,
            "Legacy fractions/active preset/app rules did not migrate.");
        Check(File.ReadAllText(file).Contains("\"schemaVersion\":2", StringComparison.Ordinal), "Migration did not update disk.");
    }
    File.WriteAllText(file, """{"schemaVersion":3,"future":true}""");
    using var future = new ProductEngine(path, new TestOutput());
    Reject(future, """{"command":"color","value":42}""");
    Check(File.ReadAllText(file).Contains("\"future\":true", StringComparison.Ordinal), "Future settings were overwritten.");
}

internal sealed class TestOutput : IDisplayOutput
{
    public OutputCapabilities Capabilities { get; set; } = new();
    public bool Disposed { get; private set; }
    public IReadOnlyList<DisplayEffect> Effects { get; private set; } = [];
    public void Apply(IReadOnlyList<DisplayEffect> displays) => Effects = displays.ToArray();
    public void Dispose() => Disposed = true;
}

internal sealed class ManualClock : TimeProvider
{
    private DateTimeOffset now = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);
    private long timestamp;
    public override DateTimeOffset GetUtcNow() => now;
    public override long GetTimestamp() => timestamp;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public void Advance(TimeSpan delta)
    {
        now += delta;
        timestamp += delta.Ticks;
    }

    public void SetWallClock(DateTimeOffset date) => now = date;
}

internal sealed class TestAuto : IAutoCalculator, IAutoTimeZoneSource
{
    internal (string Id, int StandardOffsetSeconds, bool FixedOffset) Zone { get; set; } = ("Central Standard Time", -21600, false);
    internal Dictionary<string, GeoCoordinate> ZoneRepresentatives { get; } = [];
    internal Action? BeforeZoneRead { get; set; }
    public (string Id, int StandardOffsetSeconds, bool FixedOffset) LocalTimeZone()
    {
        BeforeZoneRead?.Invoke();
        return Zone;
    }
    public GeoCoordinate? ResolveApproximateLocation(AutoInput input,
        (string Id, int StandardOffsetSeconds, bool FixedOffset) zone) => ZoneRepresentatives.GetValueOrDefault(zone.Id);
    public AutoSample Calculate(AutoInput input) => new(42, 25, 15, "Following the sun", "timeZone");
    public DateTimeOffset? NextSunrise(AutoInput input) => input.Now.AddHours(2);
}

internal sealed class TestLearning : ILearnedAutoCalculator
{
    public bool RecordDwell { get; init; }
    public LearningAction? LastTick { get; private set; }
    public LearningAction? PresetAction { get; private set; }
    private int dwellRevision;

    public AutoSample Calculate(AutoInput input) => new(60, 65, 20, "Following the sun", "timeZone");
    public DateTimeOffset? NextSunrise(AutoInput input) => input.Now.AddHours(2);

    public LearnedAutoResult EvaluateLearning(AutoInput input, string? state, LearningAction action)
    {
        if (action.Kind == LearningActionKind.Tick)
            LastTick = action;
        if (action.Kind == LearningActionKind.Preset)
            PresetAction = action;
        state = action.Kind switch
        {
            LearningActionKind.Nudge or LearningActionKind.Restore => "trained",
            LearningActionKind.Reset => "backup",
            LearningActionKind.Tick when RecordDwell && action.Attended => $"dwell:{++dwellRevision}",
            _ => state ?? "empty"
        };
        var trained = state == "trained";
        var sample = Calculate(input) with { Color = trained ? 25 : 60 };
        var status = new LearningStatus(true, trained ? 1 : 0, [], trained ? 1 : 0, 0, state == "backup" ? 1 : 0);
        return new(sample, input.Limits, state, status, 0, 0);
    }
}
