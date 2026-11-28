using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;

using Microsoft.UI.Xaml.Media;
using Redlight.Client;
using Windows.Graphics;

namespace RedlightShell;

internal sealed class RedlightWindow : Window
{
    private readonly IProductClient client;
    private readonly EmberPalette palette = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim connection = new(1);
    private readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer writes = new() { Interval = TimeSpan.FromMilliseconds(85) };
    private readonly Dictionary<string, object> pending = [];
    private readonly Dictionary<SettingsDraftKey, object> settingsDrafts = [];
    private readonly HashSet<string> inFlight = [];
    private readonly ScrollViewer scroll;
    private readonly StackPanel controls = new() { Spacing = 12 };
    private readonly StackPanel displays = new();
    private readonly Grid presets = new() { ColumnSpacing = 5 };
    private readonly StackPanel manual = new() { Spacing = 8 };
    private readonly StackPanel automatic = new() { Spacing = 5 };
    private readonly TextBlock stateLine;
    private readonly TextBlock unavailable;
    private readonly TextBlock error;
    private readonly Button location;
    private readonly Button rules;
    private readonly Button settingsLink;
    private readonly TextBlock rulesCaption;
    private readonly Button pause;
    private readonly Button pauseOptions;
    private readonly Button retry;
    private readonly Button peek;
    private readonly Button appearance;
    private readonly FontIcon appearanceGlyph;
    private readonly Button save;
    private readonly ModeSegment auto;
    private readonly ModeSegment manualMode;
    private readonly EmberToggle master;
    private readonly EmberLevel color;
    private readonly EmberLevel whitepoint;
    private readonly EmberLevel saturation;
    private readonly SolarArc arc;
    private readonly Dictionary<string, (double Low, double High)> editedLimits = [];
    private SettingsPage? settings;
    private Control? controlsReturnFocus;
    private JsonElement status;
    private bool connected;
    private bool updating;
    private bool savingPreset;
    private long lastSolarMinute;
    private string displaySignature = "";
    private string presetSignature = "";

    public RedlightWindow(IProductClient client)
    {
        this.client = client;
        Title = "Redlight";
        ExtendsContentIntoTitleBar = true;
        Activated += (_, args) =>
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated)
                settings?.CancelShortcutRecording();
        };

        var root = new Grid { Background = palette.Background, RequestedTheme = ElementTheme.Dark };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(30) });
        root.RowDefinitions.Add(new RowDefinition());
        var drag = new Border { Background = palette.Background };
        root.Children.Add(drag);

        var page = new StackPanel { Padding = new Thickness(14, 1, 14, 14), Spacing = 7, MaxWidth = 370 };
        scroll = new ScrollViewer
        {
            Content = page,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        page.Children.Add(controls);
        error = EmberControls.Label("", palette.Warning, 12);
        error.TextWrapping = TextWrapping.Wrap;
        error.Visibility = Visibility.Collapsed;
        AutomationProperties.SetAutomationId(error, "CommandError");
        AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Polite);
        page.Children.Add(error);
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);
        Content = root;
        SetTitleBar(drag);
        ResizeForDisplay();

        var title = EmberControls.Label("Redlight", palette.Text, 15, true);
        EmberControls.Heading(title, AutomationHeadingLevel.Level1);
        var header = Row(6, GridLength.Auto, GridLength.Auto, GridLength.Auto, GridLength.Auto);
        EmberControls.Column(header, title, 0);

        pause = EmberControls.Button(palette, "Ⅱ", "Pause", "Pause Redlight");
        pause.Click += async (_, _) => await Send(new { command = "pause", value = !Paused });
        pauseOptions = EmberControls.Button(palette, "⌄", "PauseOptions", "Pause lengths");
        pauseOptions.Padding = new Thickness(5, 3, 5, 3);
        pauseOptions.Flyout = PauseMenu();
        var pauseGroup = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 1 };
        pauseGroup.Children.Add(pause);
        pauseGroup.Children.Add(pauseOptions);
        EmberControls.Column(header, pauseGroup, 1);

        peek = EmberControls.Button(palette, "◉", "Peek", "Peek at unfiltered colors");
        ToolTipService.SetToolTip(peek, "Peek at unfiltered colors for four seconds");
        peek.Click += async (_, _) => await Send(new { command = "peek", value = Bool(status, "peeking") ? "off" : "on" });
        EmberControls.Column(header, peek, 2);
        appearance = EmberControls.Button(palette, "", "Appearance", "Switch to light appearance");
        appearanceGlyph = new FontIcon
        {
            FontFamily = new FontFamily("Segoe Fluent Icons"), FontSize = 13, Foreground = palette.Text,
        };
        AutomationProperties.SetAccessibilityView(appearanceGlyph, AccessibilityView.Raw);
        appearance.Content = appearanceGlyph;
        appearance.Click += async (_, _) => await Send(new { command = "appearance", value = palette.IsDark ? "light" : "dark" });
        EmberControls.Column(header, appearance, 3);
        master = new EmberToggle(palette, "Master", "Enable Redlight");
        WireToggle(master.Input, value => new { command = "master", value });
        EmberControls.Column(header, master, 4);
        controls.Children.Add(header);

        stateLine = EmberControls.Label("", palette.Warning, 12);
        stateLine.TextWrapping = TextWrapping.Wrap;
        AutomationProperties.SetAutomationId(stateLine, "EngineStatus");
        AutomationProperties.SetLiveSetting(stateLine, AutomationLiveSetting.Polite);
        controls.Children.Add(stateLine);
        retry = EmberControls.Button(palette, "Reconnect", "Reconnect");
        retry.Visibility = Visibility.Collapsed;
        retry.Click += async (_, _) => await Refresh(true);
        controls.Children.Add(retry);
        controls.Children.Add(Card(displays));

        var mode = new Grid { Padding = new Thickness(2), ColumnSpacing = 2 };
        mode.ColumnDefinitions.Add(new ColumnDefinition());
        mode.ColumnDefinitions.Add(new ColumnDefinition());
        auto = ModeButton("Auto", "ModeAuto", true);
        manualMode = ModeButton("Manual", "ModeManual", false);
        EmberControls.Column(mode, auto.View, 0);
        EmberControls.Column(mode, manualMode.View, 1);
        controls.Children.Add(Card(mode));

        arc = new SolarArc(palette);
        automatic.Children.Add(arc);
        location = NavigationButton("Set location for Auto", "OpenLocation");
        location.Click += (_, _) => OpenSettings(section: "location", returnFocus: location);
        automatic.Children.Add(location);
        controls.Children.Add(automatic);

        manual.Children.Add(presets);
        save = EmberControls.Button(palette, "Save to a preset", "SavePreset");
        save.Click += (_, _) =>
        {
            savingPreset = !savingPreset;
            ShowPresets();
        };
        save.HorizontalAlignment = HorizontalAlignment.Left;
        controls.Children.Add(manual);

        color = new EmberLevel(palette, "color", "Color temp", QueueLevel, QueueLimit, ResetChannel);
        whitepoint = new EmberLevel(palette, "whitepoint", "White point", QueueLevel, QueueLimit, ResetChannel);
        saturation = new EmberLevel(palette, "saturation", "Saturation", QueueLevel, QueueLimit, ResetChannel);
        WireToggle(saturation.Toggle!.Input, value => new { command = "saturationEnabled", value });
        unavailable = EmberControls.Label("", palette.Muted, 11);
        unavailable.TextWrapping = TextWrapping.Wrap;
        AutomationProperties.SetAutomationId(unavailable, "SaturationStatus");
        saturation.Children.Add(unavailable);
        controls.Children.Add(color);
        controls.Children.Add(whitepoint);
        controls.Children.Add(saturation);
        controls.Children.Add(save);

        rules = NavigationButton("Per-app", "OpenAppRules");
        rulesCaption = (TextBlock)((Grid)rules.Content).Children[0];
        rules.Click += (_, _) => OpenSettings(section: "rules", returnFocus: rules);
        controls.Children.Add(rules);

        settingsLink = NavigationButton("Settings", "OpenSettings");
        settingsLink.Click += (_, _) => OpenSettings();
        controls.Children.Add(settingsLink);

        root.Loaded += async (_, _) =>
        {
            await Refresh(true);
            if (!lifetime.IsCancellationRequested)
                poll.Start();
        };
        poll.Tick += async (_, _) => await Refresh();
        writes.Tick += async (_, _) => await FlushWrites();
        Closed += (_, _) =>
        {
            poll.Stop();
            writes.Stop();
            lifetime.Cancel();
            ShellPreferences.UnitsChanged -= OnUnitsChanged;
        };
        ShellPreferences.UnitsChanged += OnUnitsChanged;
        ApplyStatus();
    }

    private void ResizeForDisplay()
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var scale = Math.Max(96, GetDpiForWindow(hwnd)) / 96.0;
        var workArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        var width = Math.Min(workArea.Width, (int)Math.Round(338 * scale));
        var height = Math.Min(workArea.Height, (int)Math.Round(572 * scale));
        AppWindow.ResizeClient(new SizeInt32(width, height));
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);

    private bool Paused => Timestamp(status, "pausedUntil") > DateTimeOffset.Now;

    private void OnUnitsChanged()
    {
        if (DispatcherQueue.HasThreadAccess)
            ApplyStatus();
        else
            DispatcherQueue.TryEnqueue(ApplyStatus);
    }

    private async Task Refresh(bool initial = false)
    {
        if (lifetime.IsCancellationRequested || pending.Count != 0 || !connection.Wait(0))
            return;
        try
        {
            var reply = await client.SendAsync(new { command = "status" }, startIfMissing: initial, cancellationToken: lifetime.Token);
            if (Bool(reply, "ok") && Get(reply, "status").ValueKind == JsonValueKind.Object)
                Accept(Get(reply, "status"));
            else
                Disconnect(ErrorMessage(reply) ?? "The Redlight engine did not return its current settings.");
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Disconnect(initial ? $"Connecting to the Redlight engine failed. {ex.Message}" : "The Redlight engine is unavailable.");
        }
        finally { connection.Release(); }
    }

    private async Task<string?> SendSettingsCommand(object command, Func<bool>? clearSubmitted)
    {
        string? failure = null;
        return await Send(command, settingsError: message => failure = message, onSuccess: () =>
        {
            if (clearSubmitted?.Invoke() == true)
                settings?.InvalidateDrafts();
        })
            ? null : failure ?? "Redlight could not apply this change.";
    }

    private async Task<bool> Send(object command, string? writing = null, Action<string>? settingsError = null,
        Action? onSuccess = null)
    {
        void ReportFailure(string message)
        {
            if (settingsError is null)
                ShowError(message);
            else
                settingsError(message);
        }

        try
        {
            await connection.WaitAsync(lifetime.Token);
            try
            {
                var reply = await client.SendAsync(command, startIfMissing: false, cancellationToken: lifetime.Token);
                if (!Bool(reply, "ok"))
                {
                    ReportFailure(ErrorMessage(reply) ?? "Redlight could not complete the adjustment.");
                    return false;
                }
                onSuccess?.Invoke();
                var next = Get(reply, "status");
                if (next.ValueKind != JsonValueKind.Object)
                    next = Get(await client.SendAsync(new { command = "status" }, startIfMissing: false, cancellationToken: lifetime.Token), "status");
                if (writing is not null)
                    inFlight.Remove(writing);
                if (next.ValueKind == JsonValueKind.Object)
                    Accept(next);
                ShowError(null);
                return true;
            }
            finally { connection.Release(); }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return false; }
        catch (Exception ex)
        {
            Disconnect("The Redlight engine is unavailable.");
            ReportFailure(ex.Message);
            return false;
        }
        finally
        {
            if (writing is not null)
                inFlight.Remove(writing);
            if (!lifetime.IsCancellationRequested)
                ApplyStatus();
        }
    }

    private void Accept(JsonElement next)
    {
        if (lifetime.IsCancellationRequested)
            return;
        var minute = DateTimeOffset.Now.ToUnixTimeSeconds() / 60;
        if (connected && JsonElement.DeepEquals(status, next) && !Paused &&
            palette.HighContrast == EmberPalette.IsHighContrastEnabled() &&
            (!Bool(status, "adaptive") || minute == lastSolarMinute))
            return;
        status = next;
        connected = true;
        retry.Visibility = Visibility.Collapsed;
        lastSolarMinute = minute;
        ApplyStatus();
    }

    private void Disconnect(string reason)
    {
        if (lifetime.IsCancellationRequested)
            return;
        connected = false;
        ApplyStatus();
        stateLine.Text = $"Engine disconnected. {reason}";
        stateLine.Visibility = Visibility.Visible;
        retry.Visibility = Visibility.Visible;
    }

    private void ShowError(string? message)
    {
        if (lifetime.IsCancellationRequested)
            return;
        error.Text = message ?? "";
        error.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ApplyStatus()
    {
        updating = true;
        var on = Bool(status, "enabled") || Bool(status, "on");
        var inAuto = Bool(status, "adaptive");
        var peeking = Bool(status, "peeking");
        var paused = Paused;
        var remaining = Timestamp(status, "pausedUntil") - DateTimeOffset.Now;
        var seconds = Math.Max(1, (int)Math.Ceiling(remaining?.TotalSeconds ?? 0));
        var countdown = seconds < 60 ? $"{seconds}s" : $"{(int)Math.Ceiling(seconds / 60.0)}m";
        var kelvin = Number(Get(status, "colorKelvin"), "set");
        var shownWhitepoint = ReadLevel("whitepoint");
        var shownColor = pending.TryGetValue("color", out var command) && command is LevelCommand value
            ? value.value : ReadLevel("color");
        var highContrast = EmberPalette.IsHighContrastEnabled();
        var dark = Text(status, "appearance") switch
        {
            "light" => false,
            "dark" => true,
            _ => Application.Current.RequestedTheme == ApplicationTheme.Dark,
        };
        palette.Update(dark, on && !paused && !peeking ? shownColor : 100, highContrast);
        var root = (Grid)Content;
        root.RequestedTheme = highContrast ? ElementTheme.Default : dark ? ElementTheme.Dark : ElementTheme.Light;
        ApplyTitleBar();

        pause.IsEnabled = connected && (on || paused);
        pauseOptions.IsEnabled = connected && on && !paused;
        pause.Content = paused ? $"▶  {countdown}" : "Ⅱ";
        AutomationProperties.SetName(pause, paused ? $"Resume Redlight, {countdown} left" : "Pause Redlight");
        peek.IsEnabled = connected && (on || peeking);
        peek.Background = peeking ? palette.Raised : palette.Surface;
        AutomationProperties.SetName(peek, peeking ? "End Peek" : "Peek at unfiltered colors");
        appearance.IsEnabled = connected;
        appearanceGlyph.Glyph = dark ? "\uE708" : "\uE706";
        AutomationProperties.SetName(appearance, dark ? "Switch to light appearance" : "Switch to dark appearance");
        master.Input.IsEnabled = connected;
        master.Input.IsChecked = on;
        master.Repaint();
        PaintMode(auto, inAuto);
        PaintMode(manualMode, !inAuto);
        automatic.Visibility = inAuto ? Visibility.Visible : Visibility.Collapsed;
        manual.Visibility = inAuto ? Visibility.Collapsed : Visibility.Visible;
        save.Visibility = inAuto ? Visibility.Collapsed : Visibility.Visible;
        if (inAuto)
            savingPreset = false;

        var currentAppName = Text(Get(status, "currentApp"), "name");
        rulesCaption.Text = string.IsNullOrWhiteSpace(currentAppName) ? "Per-app" : $"Per-app · {currentAppName}";
        rulesCaption.TextTrimming = TextTrimming.CharacterEllipsis;
        rules.Visibility = connected && (!string.IsNullOrWhiteSpace(currentAppName) ||
            Get(status, "appRules") is { ValueKind: JsonValueKind.Array } items && items.GetArrayLength() > 0)
            ? Visibility.Visible : Visibility.Collapsed;
        var activeApp = Get(status, "activeApp");
        var pausedForApp = Get(Get(activeApp, "rule"), "pause").ValueKind == JsonValueKind.Object;
        var outputError = Text(status, "outputError");
        stateLine.Text = !connected ? "Connecting to the Redlight engine…" :
            !string.IsNullOrEmpty(outputError) ? outputError :
            peeking ? "Peeking at unfiltered colors" :
            pausedForApp ? $"Off for {Text(activeApp, "name")}" : "";
        stateLine.Visibility = string.IsNullOrEmpty(stateLine.Text) ? Visibility.Collapsed : Visibility.Visible;

        var capabilities = Get(status, "capabilities");
        ShowDisplays(capabilities);
        ShowPresets();
        arc.Update(status, connected);
        var solar = Get(status, "solarTimeline");
        var hasSolarPosition = solar.ValueKind == JsonValueKind.Array && solar.GetArrayLength() > 1;
        var needsLocation = Number(status, "latitude") is null && !hasSolarPosition;
        location.Visibility = connected && needsLocation ? Visibility.Visible : Visibility.Collapsed;

        var scale = Get(status, "kelvins");
        var colorIndex = (int)Math.Clamp(Math.Round(shownColor), 0, 100);
        if (kelvin is null && scale.ValueKind == JsonValueKind.Array && colorIndex < scale.GetArrayLength() &&
            scale[colorIndex].ValueKind == JsonValueKind.Number && scale[colorIndex].TryGetDouble(out var calibrated))
            kelvin = calibrated;
        var kelvinText = ShellPreferences.UseKelvin
            ? kelvin is > 0 ? $"{kelvin.Value:N0} K" : null
            : null;
        UpdateLevel(color, "color", shownColor, connected, true, inAuto, kelvinText);
        UpdateLevel(whitepoint, "whitepoint", shownWhitepoint, connected, true, inAuto, null);
        var desktopWideSaturation = Bool(capabilities, "desktopWideColorTransform") && !Bool(capabilities, "saturation");
        var canSaturate = connected && (Bool(capabilities, "saturation") || desktopWideSaturation);
        var saturationOn = Bool(status, "saturationEnabled");
        saturation.Toggle!.Input.IsEnabled = canSaturate;
        saturation.Toggle.Input.IsChecked = saturationOn;
        saturation.Toggle.Repaint();
        UpdateLevel(saturation, "saturation", Number(Get(status, "saturation"), "set") ?? 0,
            canSaturate, saturationOn && canSaturate, false, null);
        unavailable.Text = desktopWideSaturation ? "Desktop-wide. All active displays must use the same settings." :
            !canSaturate ? "Unavailable with the current display output." : "";
        unavailable.Visibility = connected && unavailable.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        settings?.Update(connected ? status : default);
        updating = false;
    }

    private void ApplyTitleBar()
    {
        var titleBar = AppWindow.TitleBar;
        titleBar.ButtonBackgroundColor = palette.Background.Color;
        titleBar.ButtonInactiveBackgroundColor = palette.Background.Color;
        titleBar.ButtonForegroundColor = palette.Text.Color;
        titleBar.ButtonInactiveForegroundColor = palette.Muted.Color;
        titleBar.ButtonHoverBackgroundColor = palette.Raised.Color;
        titleBar.ButtonHoverForegroundColor = palette.Text.Color;
        titleBar.ButtonPressedBackgroundColor = palette.Raised.Color;
        titleBar.ButtonPressedForegroundColor = palette.Text.Color;
    }

    private void UpdateLevel(EmberLevel level, string channel, double value, bool enabled, bool vivid,
        bool showLimits, string? formatted)
    {
        var band = Get(Get(status, "limits"), channel);
        var min = Number(band, "min");
        var max = Number(band, "max");
        var factoryMin = channel == "whitepoint" ? 50 : 0;
        var changed = Get(status, $"{channel}IsDefault").ValueKind == JsonValueKind.False;
        var reset = channel != "saturation" && connected &&
            (min != factoryMin || max != 100 || ((showLimits || Text(status, "activePreset") is null) &&
                (changed || (!showLimits && value != 100))));
        if (showLimits && editedLimits.TryGetValue(channel, out var local))
            (min, max) = local;
        level.Update(value, enabled, vivid, reset, showLimits ? min : null, showLimits ? max : null,
            formatted, PendingChannel(channel));
    }

    private bool PendingChannel(string channel) => pending.ContainsKey(channel) || inFlight.Contains(channel)
        || pending.ContainsKey($"limits-{channel}") || inFlight.Contains($"limits-{channel}");

    private double ReadLevel(string channel) => Number(Get(status, channel), "set") ?? 100;

    private void QueueLevel(string channel, double value)
    {
        if (updating || !connected)
            return;
        pending[channel] = new LevelCommand(channel, value, true);
        if (channel == "color")
        {
            if (!palette.HighContrast)
                palette.Accent.Color = EmberPalette.Tint(value);
            whitepoint.Repaint();
            saturation.Repaint();
        }
        writes.Start();
    }

    private void QueueLimit(string channel, bool upper, double value)
    {
        if (updating || !connected)
            return;
        if (!editedLimits.TryGetValue(channel, out var band))
        {
            var saved = Get(Get(status, "limits"), channel);
            band = (Number(saved, "min") ?? 0, Number(saved, "max") ?? 100);
        }
        band = upper ? (band.Low, value) : (value, band.High);
        editedLimits[channel] = band;
        pending[$"limits-{channel}"] = new { command = "limits", channel, min = band.Low, max = band.High };
        writes.Start();
    }

    private async void ResetChannel(string channel)
    {
        pending.Remove(channel);
        pending.Remove($"limits-{channel}");
        editedLimits.Remove(channel);
        await Send(new { command = "reset", value = channel });
    }

    private async Task FlushWrites()
    {
        writes.Stop();
        if (inFlight.Count > 0)
        {
            writes.Start();
            return;
        }
        if (pending.Count == 0)
            return;
        var (key, command) = pending.First();
        pending.Remove(key);
        inFlight.Add(key);
        await Send(command, key);
        if (key.StartsWith("limits-", StringComparison.Ordinal) && !pending.ContainsKey(key))
            editedLimits.Remove(key[7..]);
        if (pending.Count > 0 && !lifetime.IsCancellationRequested)
            writes.Start();
    }

    private void ShowDisplays(JsonElement capabilities)
    {
        var list = Get(status, "displays");
        var canFilter = Bool(capabilities, "perDisplayFilter");
        var canInvert = Bool(capabilities, "perDisplayInvert");
        var reports = Get(status, "outputReports");
        var invertible = reports.ValueKind == JsonValueKind.Array
            ? reports.EnumerateArray().Select(report => (Key: Text(report, "key"), Supports: Bool(report, "supportsInvert")))
                .Where(report => report.Key is not null)
                .GroupBy(report => report.Key!, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Any(report => report.Supports), StringComparer.Ordinal)
            : [];
        var signature = $"{connected}:{canFilter}:{canInvert}:{palette.HighContrast}:{Raw(list)}:{string.Join(",", invertible)}";
        if (signature == displaySignature)
            return;
        displaySignature = signature;
        displays.Children.Clear();
        if (!connected || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0)
        {
            var note = EmberControls.Label(connected ? "No displays detected" : "Displays unavailable", palette.Muted);
            note.Margin = new Thickness(12, 8, 12, 8);
            displays.Children.Add(note);
            return;
        }

        foreach (var item in list.EnumerateArray())
        {
            var key = Text(item, "key") ?? "";
            var name = Text(item, "name") ?? "Display";
            var number = Number(item, "number") ?? displays.Children.Count + 1;
            var enabled = Bool(item, "enabled");
            var row = Row(3, GridLength.Auto, GridLength.Auto, GridLength.Auto);
            row.Margin = new Thickness(8, 3, 7, 3);
            var glyph = new FontIcon { Glyph = "\uE7F4", FontFamily = new FontFamily("Segoe Fluent Icons"), FontSize = 14, Foreground = palette.Text };
            AutomationProperties.SetAccessibilityView(glyph, AccessibilityView.Raw);
            EmberControls.Column(row, glyph, 0);

            // The first column is the monitor symbol; let the name take any remaining space.
            row.ColumnDefinitions[0].Width = new GridLength(19);
            row.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);
            var detail = EmberControls.Button(palette, "", $"DisplayDetails-{number:0}", $"Settings for {name}");
            detail.Padding = new Thickness(3, 4, 2, 4);
            detail.HorizontalAlignment = HorizontalAlignment.Stretch;
            detail.HorizontalContentAlignment = HorizontalAlignment.Left;
            var nameText = EmberControls.Label(name, enabled ? palette.Text : palette.Muted);
            nameText.TextTrimming = TextTrimming.CharacterEllipsis;
            detail.Content = nameText;
            ToolTipService.SetToolTip(detail, name);
            detail.Click += (_, _) => OpenSettings(displayKey: key, returnFocus: detail);
            EmberControls.Column(row, detail, 1);

            var canInvertHere = canInvert && (!invertible.TryGetValue(key, out var supportsInvert) || supportsInvert);
            var invert = new ToggleButton { Content = "Invert", IsChecked = Bool(item, "inverted"), IsEnabled = canInvertHere };
            EmberControls.Style(invert, palette, $"DisplayInvert-{number:0}", $"Invert colors on {name}");
            invert.Background = palette.Raised;
            invert.FontSize = 11;
            invert.Padding = new Thickness(7, 1, 7, 2);
            invert.MinHeight = 23;
            ToolTipService.SetToolTip(invert, canInvertHere ? $"Invert colors on {name}" : "Inversion is unavailable with the current display output");
            WireToggle(invert, value => new { command = "invert", selector = key, value },
                () => Bool(item, "inverted"));
            EmberControls.Column(row, invert, 2);

            var toggle = new EmberToggle(palette, $"DisplayEnabled-{number:0}", $"Enable Redlight on {name}");
            toggle.Input.IsChecked = enabled;
            toggle.Input.IsEnabled = canFilter;
            WireToggle(toggle.Input, value => new { command = "display", selector = key, value }, () => enabled);
            EmberControls.Column(row, toggle, 3);

            if (displays.Children.Count > 0)
                displays.Children.Add(new Border { Height = 1, Background = palette.Line, Opacity = 0.35, Margin = new Thickness(10, 0, 10, 0) });
            displays.Children.Add(row);
        }
    }

    private void ShowPresets()
    {
        var list = Get(status, "presets");
        var active = Text(status, "activePreset");
        var signature = $"{connected}:{savingPreset}:{palette.IsDark}:{palette.HighContrast}:{active}:{Raw(list)}";
        if (signature == presetSignature)
            return;
        presetSignature = signature;
        save.Content = savingPreset ? "Cancel" : "Save to a preset";
        AutomationProperties.SetName(save, savingPreset ? "Cancel saving a preset" : "Save to a preset");
        presets.Children.Clear();
        presets.ColumnDefinitions.Clear();
        save.IsEnabled = connected && list.ValueKind == JsonValueKind.Array && list.GetArrayLength() > 0;
        if (!save.IsEnabled)
            return;
        var index = 0;
        foreach (var item in list.EnumerateArray())
        {
            var id = Text(item, "id") ?? "";
            var name = Text(item, "name") ?? id;
            var level = Number(item, "color") ?? 100;
            var button = EmberControls.Button(palette, "", $"Preset-{id}",
                savingPreset ? $"Overwrite {name} preset" : id == active ? $"{name}, selected preset" : name);
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.Padding = new Thickness(0);
            button.MinWidth = 0;
            button.Background = palette.Background;
            var swatch = new Border
            {
                Height = 33, CornerRadius = new CornerRadius(10), Background = new SolidColorBrush(palette.Swatch(level)),
                BorderThickness = new Thickness(!palette.IsDark && level > 90 ? 1 : 0), BorderBrush = palette.Line,
            };
            if (id == active || savingPreset)
            {
                var sign = EmberControls.Label(savingPreset ? "↓" : "✓", palette.AccentInk, 13, true);
                sign.HorizontalAlignment = HorizontalAlignment.Center;
                swatch.Child = sign;
            }
            var text = EmberControls.Label(name, id == active ? palette.Text : palette.Muted, 11, id == active);
            text.HorizontalAlignment = HorizontalAlignment.Center;
            text.TextTrimming = TextTrimming.CharacterEllipsis;
            button.Content = new StackPanel { Spacing = 3, Children = { swatch, text } };
            button.Click += async (_, _) =>
            {
                var overwriting = savingPreset;
                if (!await WritePendingInputs())
                    return;
                if (await Send(new { command = overwriting ? "savePreset" : "preset", value = id }))
                {
                    savingPreset = false;
                    ShowPresets();
                }
            };
            ToolTipService.SetToolTip(button, savingPreset ? $"Overwrite {name} preset" : name);
            presets.ColumnDefinitions.Add(new ColumnDefinition());
            EmberControls.Column(presets, button, index++);
        }
    }

    private ModeSegment ModeButton(string label, string id, bool automaticMode)
    {
        var value = EmberControls.Label(label, palette.Text, 13, true);
        value.HorizontalAlignment = HorizontalAlignment.Center;
        AutomationProperties.SetAccessibilityView(value, AccessibilityView.Raw);
        var tile = new Border
        {
            CornerRadius = new CornerRadius(9), Child = value,
            BorderBrush = palette.Line, IsHitTestVisible = false,
        };
        var transparent = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        var button = new ToggleButton
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Opacity = 0.01,
        };
        EmberControls.Style(button, palette, id, label, transparent);
        button.GotFocus += (_, _) =>
        {
            if (button.FocusState == FocusState.Keyboard)
                tile.BorderThickness = new Thickness(2);
        };
        button.LostFocus += (_, _) => tile.BorderThickness = new Thickness(0);
        button.Checked += async (_, _) =>
        {
            if (!updating && connected && Bool(status, "adaptive") != automaticMode)
            {
                if (await WritePendingInputs())
                    await Send(new { command = "adaptive", value = automaticMode });
            }
        };
        button.Unchecked += (_, _) =>
        {
            if (!updating && connected && Bool(status, "adaptive") == automaticMode)
                ApplyStatus();
        };
        ToolTipService.SetToolTip(button, automaticMode ? "Adjust color and white point with the sun" : "Set color and white point manually");
        var view = new Grid { MinHeight = 28, Children = { tile, button } };
        return new ModeSegment(button, view, tile, value);
    }

    private void PaintMode(ModeSegment mode, bool selected)
    {
        mode.Button.IsEnabled = connected;
        mode.Button.IsChecked = selected;
        mode.Tile.Background = selected ? palette.Raised : palette.Surface;
        mode.Tile.Opacity = connected ? 1 : 0.65;
        mode.Label.Foreground = selected ? palette.Text : palette.Muted;
    }

    private void WireToggle(ToggleButton toggle, Func<bool, object> command, Func<bool>? fallback = null)
    {
        var restoring = false;
        async void Changed(object sender, RoutedEventArgs args)
        {
            if (updating || restoring || !connected || !toggle.IsEnabled)
                return;
            if (!await Send(command(toggle.IsChecked == true)) && fallback is not null)
            {
                restoring = true;
                toggle.IsChecked = fallback();
                restoring = false;
            }
        }
        toggle.Checked += Changed;
        toggle.Unchecked += Changed;
    }

    private async Task<bool> WritePendingInputs()
    {
        var batch = pending.ToArray();
        pending.Clear();
        foreach (var (key, command) in batch)
        {
            var applied = await Send(command);
            if (key.StartsWith("limits-", StringComparison.Ordinal) && !pending.ContainsKey(key))
                editedLimits.Remove(key[7..]);
            if (!applied)
                return false;
        }
        return true;
    }

    private MenuFlyout PauseMenu()
    {
        var flyout = new MenuFlyout();
        foreach (var (text, minutes) in new[] { ("30 minutes", 30), ("1 hour", 60), ("2 hours", 120), ("Until sunrise", 0) })
        {
            var item = new MenuFlyoutItem { Text = text };
            AutomationProperties.SetAutomationId(item, $"PauseFor-{minutes}");
            item.Click += async (_, _) => await Send(new { command = "pauseFor", value = minutes == 0 ? "sunrise" : (object)minutes });
            flyout.Items.Add(item);
        }
        flyout.Opening += (_, _) =>
        {
            for (var i = 0; i < flyout.Items.Count; i++)
                flyout.Items[i].IsEnabled = connected && Bool(status, "on") && !Paused &&
                    (i < flyout.Items.Count - 1 || Timestamp(status, "nextSunrise").HasValue);
        };
        return flyout;
    }

    public void OpenSettings() => OpenSettings(returnFocus: settingsLink);

    private void OpenSettings(string? displayKey = null, string? section = null, Control? returnFocus = null)
    {
        if (scroll.Content is not StackPanel page || settings is not null)
            return;
        controlsReturnFocus = returnFocus;
        ShowError(null);
        settings = new SettingsPage(palette, SendSettingsCommand, CloseSettings, () => Refresh(true), settingsDrafts,
            displayKey, AppWindow.Id);
        if (section is not null)
            settings.ShowSection(section, direct: true);
        if (connected)
            settings.Update(status);
        controls.Visibility = Visibility.Collapsed;
        settings.Loaded += (sender, _) =>
        {
            if (sender is FrameworkElement element && FocusManager.FindFirstFocusableElement(element) is Control first)
                first.Focus(FocusState.Programmatic);
        };
        page.Children.Insert(1, settings);
        scroll.ChangeView(null, 0, null);
    }

    private void CloseSettings()
    {
        if (scroll.Content is not StackPanel page || settings is null)
            return;
        settings.CancelShortcutRecording();
        page.Children.Remove(settings);
        settings = null;
        controls.Visibility = Visibility.Visible;
        scroll.ChangeView(null, 0, null);
        if (controlsReturnFocus?.Focus(FocusState.Programmatic) != true)
            settingsLink.Focus(FocusState.Programmatic);
        controlsReturnFocus = null;
    }

    private Border Card(UIElement child) => new()
    {
        Background = palette.Surface,
        CornerRadius = new CornerRadius(12),
        Child = child,
    };

    private Button NavigationButton(string label, string id)
    {
        var button = EmberControls.Button(palette, "", id, label);
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.Padding = new Thickness(12, 6, 12, 6);
        button.MinHeight = 34;
        var row = Row(4, GridLength.Auto);
        EmberControls.Column(row, EmberControls.Label(label, palette.Text, 13, true), 0);
        EmberControls.Column(row, EmberControls.Label("›", palette.Muted, 17), 1);
        button.Content = row;
        return button;
    }

    private static Grid Row(double gap, params GridLength[] columns)
    {
        var row = new Grid { ColumnSpacing = gap };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        foreach (var width in columns)
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        return row;
    }

    internal static JsonElement Get(JsonElement from, string property) =>
        from.ValueKind == JsonValueKind.Object && from.TryGetProperty(property, out var value) ? value : default;
    internal static bool Bool(JsonElement from, string property) => Get(from, property).ValueKind == JsonValueKind.True;
    internal static string? Text(JsonElement from, string property) =>
        Get(from, property) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
    internal static double? Number(JsonElement from, string property) =>
        Get(from, property) is { ValueKind: JsonValueKind.Number } v && v.TryGetDouble(out var value) && double.IsFinite(value)
            ? value : null;
    private static string Raw(JsonElement value) => value.ValueKind == JsonValueKind.Undefined ? "" : value.GetRawText();
    internal static DateTimeOffset? Timestamp(JsonElement from, string property) =>
        DateTimeOffset.TryParse(Text(from, property), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var value)
            ? value : null;
    private static string? ErrorMessage(JsonElement reply) => Text(Get(reply, "error"), "message") ?? Text(reply, "error");

    private sealed record ModeSegment(ToggleButton Button, Grid View, Border Tile, TextBlock Label);
    private sealed record LevelCommand(string command, double value, bool slider);
}
