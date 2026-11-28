using System.Globalization;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;

using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using Point = global::Windows.Foundation.Point;
using Size = global::Windows.Foundation.Size;
using Redlight.Client;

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
    private readonly ModePane modePane = new();
    private readonly TextBlock stateLine;
    private readonly TextBlock unavailable;
    private readonly TextBlock error;
    private readonly Button location;
    private readonly EmberAppRules rules;
    private readonly Button settingsLink;
    private readonly Button pause;
    private readonly Button pauseOptions;
    private readonly Button retry;
    private readonly MenuFlyoutItem peek;
    private readonly Button appearance;
    private readonly UIElement moon;
    private readonly FontIcon sun;
    private readonly Button save;
    private readonly StackPanel savePanel;
    private readonly TextBlock saveHint;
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
        Activated += (_, args) =>
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated)
                settings?.CancelShortcutRecording();
        };

        var root = new Grid { Background = palette.Background, RequestedTheme = ElementTheme.Dark };
        var page = new StackPanel { Padding = new Thickness(14), Spacing = 7, MaxWidth = 300 };
        scroll = new ScrollViewer
        {
            Content = page,
            VerticalContentAlignment = VerticalAlignment.Top,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        page.Children.Add(controls);
        error = EmberControls.PopoverLabel("", palette.Warning, 12);
        error.TextWrapping = TextWrapping.Wrap;
        error.Visibility = Visibility.Collapsed;
        AutomationProperties.SetAutomationId(error, "CommandError");
        AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Polite);
        page.Children.Add(error);
        root.Children.Add(scroll);
        Content = root;

        var title = EmberControls.PopoverLabel("Redlight", palette.Text, 14, true);
        EmberControls.Heading(title, AutomationHeadingLevel.Level1);
        var header = Row(6, GridLength.Auto, GridLength.Auto, GridLength.Auto);
        header.Height = 26;
        EmberControls.Column(header, title, 0);

        var clear = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        pause = HeaderButton("Pause", "Pause Redlight");
        pause.Background = clear;
        pause.Width = 24;
        pause.Click += async (_, _) => await Send(new { command = "pause", value = !Paused });
        pauseOptions = HeaderButton("PauseOptions", "Pause lengths");
        pauseOptions.Background = clear;
        pauseOptions.Width = 22;
        pauseOptions.CornerRadius = new CornerRadius(0, 13, 13, 0);
        pauseOptions.Content = EmberControls.Symbol("\uE70D", palette.Tertiary, 10);
        peek = new MenuFlyoutItem();
        AutomationProperties.SetAutomationId(peek, "Peek");
        peek.Click += async (_, _) => await Send(new { command = "peek", value = Bool(status, "peeking") ? "off" : "on" });
        pauseOptions.Flyout = PauseMenu();
        var pauseGroup = new StackPanel { Orientation = Orientation.Horizontal };
        pauseGroup.Children.Add(pause);
        pauseGroup.Children.Add(pauseOptions);
        EmberControls.Column(header, new Border
        {
            CornerRadius = new CornerRadius(13), Background = palette.Surface, Child = pauseGroup,
        }, 1);

        appearance = HeaderButton("Appearance", "Switch to light appearance");
        appearance.Width = 26;
        moon = CrescentMoon();
        sun = EmberControls.Symbol("\uE706", palette.Text, 13);
        appearance.Content = new Grid { Width = 13, Height = 13, Children = { moon, sun } };
        appearance.Click += async (_, _) => await Send(new { command = "appearance", value = palette.IsDark ? "light" : "dark" });
        EmberControls.Column(header, appearance, 2);
        master = new EmberToggle(palette, "Master", "Enable Redlight") { Margin = new Thickness(2, 0, 0, 0) };
        master.Input.MinHeight = 26;
        WireToggle(master.Input, value => new { command = "master", value });
        EmberControls.Column(header, master, 3);
        controls.Children.Add(header);

        stateLine = EmberControls.PopoverLabel("", palette.Warning, 12);
        stateLine.TextWrapping = TextWrapping.Wrap;
        AutomationProperties.SetAutomationId(stateLine, "EngineStatus");
        AutomationProperties.SetLiveSetting(stateLine, AutomationLiveSetting.Polite);
        controls.Children.Add(stateLine);
        retry = EmberControls.Button(palette, "Reconnect", "Reconnect");
        retry.Visibility = Visibility.Collapsed;
        retry.Click += async (_, _) => await Refresh(true);
        controls.Children.Add(retry);
        controls.Children.Add(new Border
        {
            Background = palette.Surface, CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12, 2, 12, 2), Child = displays,
        });

        var mode = new Grid { Padding = new Thickness(2) };
        mode.ColumnDefinitions.Add(new ColumnDefinition());
        mode.ColumnDefinitions.Add(new ColumnDefinition());
        auto = ModeButton("Auto", "ModeAuto", true);
        manualMode = ModeButton("Manual", "ModeManual", false);
        EmberControls.Column(mode, auto.View, 0);
        EmberControls.Column(mode, manualMode.View, 1);
        controls.Children.Add(new Border
        {
            Background = palette.Trough, CornerRadius = new CornerRadius(10), Child = mode,
        });

        arc = new SolarArc(palette);
        automatic.Children.Add(arc);
        location = NavigationButton("Set location for Auto", "OpenLocation");
        location.Click += (_, _) => OpenSettings(section: "location", returnFocus: location);
        automatic.Children.Add(location);
        modePane.Content.Children.Add(automatic);

        manual.Children.Add(presets);
        save = EmberControls.Button(palette, "Save to a preset…", "SavePreset", "Save to a preset");
        save.Background = clear;
        save.Foreground = palette.Muted;
        save.FontSize = 12;
        save.FontWeight = Microsoft.UI.Text.FontWeights.Medium;
        save.MinHeight = 0;
        save.Height = 16;
        save.Padding = new Thickness(0);
        save.Click += (_, _) =>
        {
            savingPreset = !savingPreset;
            ShowPresets();
        };
        save.HorizontalAlignment = HorizontalAlignment.Left;
        saveHint = EmberControls.PopoverLabel("", palette.Tertiary, 12);
        saveHint.Visibility = Visibility.Collapsed;
        saveHint.TextTrimming = TextTrimming.CharacterEllipsis;
        var saveRow = Row(8);
        saveRow.ColumnDefinitions[0].Width = GridLength.Auto;
        saveRow.ColumnDefinitions.Add(new ColumnDefinition());
        EmberControls.Column(saveRow, save, 0);
        EmberControls.Column(saveRow, saveHint, 1);
        var presetCaption = EmberControls.PopoverLabel("Presets are also the stops Auto moves through.", palette.Tertiary, 11);
        presetCaption.Height = 13;
        presetCaption.TextTrimming = TextTrimming.CharacterEllipsis;
        ToolTipService.SetToolTip(presetCaption, presetCaption.Text);
        savePanel = new StackPanel { Spacing = 3, Children = { saveRow, presetCaption } };
        modePane.Content.Children.Add(manual);

        color = new EmberLevel(palette, "color", "Color temp", QueueLevel, QueueLimit, ResetChannel);
        whitepoint = new EmberLevel(palette, "whitepoint", "White point", QueueLevel, QueueLimit, ResetChannel);
        saturation = new EmberLevel(palette, "saturation", "Saturation", QueueLevel, QueueLimit, ResetChannel);
        WireToggle(saturation.Toggle!.Input, value => new { command = "saturationEnabled", value });
        unavailable = EmberControls.PopoverLabel("", palette.Muted, 11);
        unavailable.TextWrapping = TextWrapping.Wrap;
        AutomationProperties.SetAutomationId(unavailable, "SaturationStatus");
        saturation.Children.Add(unavailable);
        modePane.Content.Children.Add(color);
        modePane.Content.Children.Add(whitepoint);
        modePane.Content.Children.Add(saturation);
        modePane.Content.Children.Add(savePanel);
        controls.Children.Add(modePane);

        rules = new EmberAppRules(palette, command => Send(command),
            () => client.SendAsync(new { command = "appsCandidates" }, startIfMissing: false, cancellationToken: lifetime.Token));
        controls.Children.Add(rules);

        settingsLink = NavigationButton("Settings", "OpenSettings");
        settingsLink.Click += (_, _) => OpenSettings();
        controls.Children.Add(settingsLink);

        root.Loaded += async (_, _) =>
        {
            await Refresh(true);
            if (popupVisible && !lifetime.IsCancellationRequested)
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

    private bool popupVisible;

    internal FrameworkElement PopupContent => (FrameworkElement)scroll.Content;

    internal double MeasurePopupContent(double width)
    {
        var page = PopupContent;
        page.Measure(new global::Windows.Foundation.Size(width, double.PositiveInfinity));
        return page.DesiredSize.Height;
    }

    internal void SetPopupChrome(Thickness arrowMargin) => scroll.Margin = arrowMargin;

    internal void SetPopupVisible(bool visible)
    {
        popupVisible = visible;
        if (!visible)
        {
            modePane.FinishSlide();
            settings?.CancelShortcutRecording();
            poll.Stop();
        }
        else if (PopupContent.IsLoaded)
        {
            _ = Refresh(true);
            poll.Start();
        }
    }

    internal void ReturnToControls()
    {
        if (settings is not null)
            CloseSettings();
    }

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

        pause.IsEnabled = connected && (on || paused);
        pauseOptions.IsEnabled = connected && on && !paused;
        pauseOptions.Visibility = paused ? Visibility.Collapsed : Visibility.Visible;
        pause.Width = paused ? double.NaN : 24;
        pause.CornerRadius = paused ? new CornerRadius(13) : new CornerRadius(13, 0, 0, 13);
        pause.Padding = paused ? new Thickness(10, 0, 10, 0) : new Thickness(4, 0, 0, 0);
        pause.Content = paused
            ? new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 5,
                Children = { EmberControls.Symbol("\uE768", palette.Accent, 9), EmberControls.PopoverLabel(countdown, palette.Text, 12) },
            }
            : peeking ? EmberControls.Symbol("\uE7B3", palette.Text, 10) : PauseGlyph();
        AutomationProperties.SetName(pause, paused ? $"Resume Redlight, {countdown} left" : "Pause Redlight");
        peek.IsEnabled = connected && (on || peeking);
        peek.Text = peeking ? "End Peek" : "Peek at unfiltered colors";
        appearance.IsEnabled = connected;
        sun.Visibility = dark ? Visibility.Visible : Visibility.Collapsed;
        moon.Visibility = dark ? Visibility.Collapsed : Visibility.Visible;
        AutomationProperties.SetName(appearance, dark ? "Switch to light appearance" : "Switch to dark appearance");
        master.Input.IsEnabled = connected;
        master.Input.IsChecked = on;
        master.Repaint();
        PaintMode(auto, inAuto);
        PaintMode(manualMode, !inAuto);
        automatic.Visibility = inAuto ? Visibility.Visible : Visibility.Collapsed;
        manual.Visibility = inAuto ? Visibility.Collapsed : Visibility.Visible;
        savePanel.Visibility = inAuto ? Visibility.Collapsed : Visibility.Visible;
        modePane.Select(inAuto, connected, popupVisible && settings is null);
        if (inAuto)
            savingPreset = false;

        rules.Update(status, connected);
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

    private void UpdateLevel(EmberLevel level, string channel, double value, bool enabled, bool vivid,
        bool showLimits, string? formatted)
    {
        var band = Get(Get(status, "limits"), channel);
        var min = Number(band, "min");
        var max = Number(band, "max");
        var autoDefaults = Get(status, $"{channel}AutoSettingsAreDefault");
        var autoChanged = autoDefaults.ValueKind == JsonValueKind.False ||
            autoDefaults.ValueKind == JsonValueKind.Undefined && (min != (channel == "whitepoint" ? 50 : 0) || max != 100);
        var changed = Get(status, $"{channel}IsDefault").ValueKind == JsonValueKind.False;
        var reset = connected && (autoChanged || changed && (showLimits || Text(status, "activePreset") is null));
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
        var signature = $"{connected}:{canFilter}:{canInvert}:{palette.IsDark}:{palette.HighContrast}:{Raw(list)}:{string.Join(",", invertible)}";
        if (signature == displaySignature)
            return;
        displaySignature = signature;
        displays.Children.Clear();
        if (!connected || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0)
        {
            var note = EmberControls.PopoverLabel(connected ? "No displays detected" : "Displays unavailable", palette.Muted);
            note.Height = 30;
            displays.Children.Add(note);
            return;
        }

        foreach (var item in list.EnumerateArray())
        {
            var key = Text(item, "key") ?? "";
            var name = Text(item, "name") ?? "Display";
            var number = Number(item, "number") ?? displays.Children.Count + 1;
            var enabled = Bool(item, "enabled");
            var row = Row(6, GridLength.Auto, GridLength.Auto, GridLength.Auto);
            row.Height = 30;
            var glyph = EmberControls.Symbol("\uE7F4", enabled ? palette.Text : palette.Tertiary, 14);
            EmberControls.Column(row, glyph, 0);

            // The first column is the monitor symbol; let the name take any remaining space.
            row.ColumnDefinitions[0].Width = new GridLength(17);
            row.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);
            var detail = EmberControls.Button(palette, "", $"DisplayDetails-{number:0}", $"Settings for {name}");
            detail.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            detail.Padding = new Thickness(0);
            detail.MinWidth = 0;
            detail.HorizontalAlignment = HorizontalAlignment.Stretch;
            detail.HorizontalContentAlignment = HorizontalAlignment.Left;
            var nameText = EmberControls.PopoverLabel(name, enabled ? palette.Text : palette.Tertiary);
            // A short fit adjustment preserves names that just miss the available width.
            nameText.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var nameWidth = nameText.DesiredSize.Width;
            nameText.TextTrimming = TextTrimming.CharacterEllipsis;
            detail.SizeChanged += (_, args) =>
            {
                if (nameWidth > 0)
                    nameText.FontSize = 13 * Math.Clamp(args.NewSize.Width / nameWidth, 0.92, 1);
            };
            detail.Content = nameText;
            ToolTipService.SetToolTip(detail, name);
            detail.Click += (_, _) => OpenSettings(displayKey: key, returnFocus: detail);
            EmberControls.Column(row, detail, 1);

            var canInvertHere = canInvert && (!invertible.TryGetValue(key, out var supportsInvert) || supportsInvert);
            var invert = new ToggleButton { Content = "Invert", IsChecked = Bool(item, "inverted"), IsEnabled = canInvertHere };
            EmberControls.Style(invert, palette, $"DisplayInvert-{number:0}", $"Invert colors on {name}");
            invert.Background = invert.IsChecked == true ? palette.Accent : palette.Band;
            invert.Foreground = invert.IsChecked == true ? palette.AccentInk : palette.Muted;
            invert.FontSize = 11.5;
            invert.FontWeight = Microsoft.UI.Text.FontWeights.Medium;
            invert.Padding = new Thickness(7, 0, 7, 0);
            invert.MinHeight = 0;
            invert.Height = 20;
            invert.CornerRadius = new CornerRadius(10);
            // Match the applying surface across the native toggle's checked states.
            foreach (var state in new[] { "", "PointerOver", "Pressed", "Disabled" })
            {
                invert.Resources[$"ToggleButtonBackgroundChecked{state}"] = palette.Accent;
                invert.Resources[$"ToggleButtonForegroundChecked{state}"] = palette.AccentInk;
                invert.Resources[$"ToggleButtonBackground{state}"] = palette.Band;
            }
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
            {
                row.BorderBrush = palette.Line;
                row.BorderThickness = new Thickness(0, 1, 0, 0);
                row.Padding = new Thickness(0, 0, 0, 1);
            }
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
        save.Content = savingPreset ? "Cancel" : "Save to a preset…";
        saveHint.Text = savingPreset ? "Pick a preset to overwrite" : "";
        saveHint.Visibility = savingPreset ? Visibility.Visible : Visibility.Collapsed;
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
            button.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            var swatch = new Border
            {
                Height = 34, CornerRadius = new CornerRadius(12), Background = new SolidColorBrush(palette.Swatch(level)),
                BorderThickness = new Thickness(!palette.IsDark && level > 90 ? 1 : 0), BorderBrush = palette.Band,
            };
            if (id == active || savingPreset)
            {
                var sign = EmberControls.PopoverLabel(id == active ? "✓" : "↓", palette.AccentInk, 13, true);
                sign.HorizontalAlignment = HorizontalAlignment.Center;
                swatch.Child = sign;
            }
            var text = EmberControls.PopoverLabel(name, id == active ? palette.Text : palette.Muted, 10.5, id == active);
            text.HorizontalAlignment = HorizontalAlignment.Center;
            text.Height = 13;
            text.TextTrimming = TextTrimming.CharacterEllipsis;
            button.Content = new StackPanel { Spacing = 5, Children = { swatch, text } };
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
        var value = EmberControls.PopoverLabel(label, palette.Text, 12.5);
        value.HorizontalAlignment = HorizontalAlignment.Center;
        AutomationProperties.SetAccessibilityView(value, AccessibilityView.Raw);
        var tile = new Border
        {
            CornerRadius = new CornerRadius(9), Child = value,
            BorderBrush = palette.Text, IsHitTestVisible = false,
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
        button.MinHeight = 0;
        var view = new Grid { Height = 24, Children = { tile, button } };
        return new ModeSegment(button, view, tile, value);
    }

    private void PaintMode(ModeSegment mode, bool selected)
    {
        mode.Button.IsEnabled = connected;
        mode.Button.IsChecked = selected;
        mode.Tile.Background = selected ? palette.Raised : null;
        mode.Tile.Opacity = connected ? 1 : 0.65;
        mode.Label.Foreground = selected ? palette.Text : palette.Muted;
        mode.Label.FontWeight = selected ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.SemiBold;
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
        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(peek);
        flyout.Opening += (_, _) =>
        {
            for (var i = 0; i < 4; i++)
                flyout.Items[i].IsEnabled = connected && Bool(status, "on") && !Paused &&
                    (i < 3 || Timestamp(status, "nextSunrise").HasValue);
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
        modePane.FinishSlide();
        controls.Visibility = Visibility.Collapsed;
        settings.Loaded += (sender, _) =>
        {
            if (sender is FrameworkElement element && FocusManager.FindFirstFocusableElement(element) is Control first)
                first.Focus(FocusState.Programmatic);
        };
        settings.Transitions = PageEntrance(56);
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
        controls.Transitions = PageEntrance(-56);
        controls.Visibility = Visibility.Visible;
        scroll.ChangeView(null, 0, null);
        if (controlsReturnFocus?.Focus(FocusState.Programmatic) != true)
            settingsLink.Focus(FocusState.Programmatic);
        controlsReturnFocus = null;
    }

    private static TransitionCollection PageEntrance(double offset) => new()
    {
        new EntranceThemeTransition { FromHorizontalOffset = offset, FromVerticalOffset = 0, IsStaggeringEnabled = false },
    };

    private Button HeaderButton(string id, string label)
    {
        var button = EmberControls.Button(palette, "", id, label);
        button.Height = 26;
        button.MinHeight = 0;
        button.MinWidth = 0;
        button.Padding = new Thickness(0);
        button.CornerRadius = new CornerRadius(13);
        return button;
    }

    private UIElement CrescentMoon()
    {
        var silhouette = new PathFigure { StartPoint = new Point(4.8, 0.45), IsClosed = true };
        silhouette.Segments.Add(Curve(1.4, 1.35, 0.2, 3.8, 0.3, 6.65));
        silhouette.Segments.Add(Curve(0.4, 10.15, 3.3, 12.7, 6.7, 12.7));
        silhouette.Segments.Add(Curve(9.6, 12.7, 11.8, 11.0, 12.6, 8.4));
        silhouette.Segments.Add(Curve(12.75, 7.9, 12.4, 7.7, 12.0, 7.9));
        silhouette.Segments.Add(Curve(9.6, 9.05, 7.15, 8.5, 5.73, 6.92));
        silhouette.Segments.Add(Curve(4.0, 5.0, 4.1, 2.65, 5.22, 1.05));
        silhouette.Segments.Add(Curve(5.45, 0.65, 5.22, 0.38, 4.8, 0.45));
        var path = new Microsoft.UI.Xaml.Shapes.Path
        {
            Fill = palette.Text, IsHitTestVisible = false,
            Data = new PathGeometry { Figures = { silhouette } },
        };
        AutomationProperties.SetAccessibilityView(path, AccessibilityView.Raw);
        return path;
    }

    private static BezierSegment Curve(double firstX, double firstY, double secondX, double secondY, double endX, double endY) =>
        new() { Point1 = new Point(firstX, firstY), Point2 = new Point(secondX, secondY), Point3 = new Point(endX, endY) };

    private UIElement PauseGlyph()
    {
        var bars = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 1.5 };
        for (var i = 0; i < 2; i++)
        {
            bars.Children.Add(new Border
            {
                Background = palette.Text, Width = 2.6, Height = 9,
                CornerRadius = new CornerRadius(0.7),
            });
        }
        AutomationProperties.SetAccessibilityView(bars, AccessibilityView.Raw);
        return bars;
    }

    private Button NavigationButton(string label, string id)
    {
        var button = EmberControls.Button(palette, "", id, label);
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.Padding = new Thickness(12, 0, 12, 0);
        button.MinHeight = 34;
        button.CornerRadius = new CornerRadius(12);
        var row = Row(4, GridLength.Auto);
        EmberControls.Column(row, EmberControls.PopoverLabel(label, palette.Text), 0);
        EmberControls.Column(row, EmberControls.Symbol("\uE76C", palette.Muted, 10), 1);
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
