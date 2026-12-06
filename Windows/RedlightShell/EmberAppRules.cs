using System.Globalization;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage;
using Windows.Storage.FileProperties;

using static RedlightShell.RedlightWindow;

namespace RedlightShell;

internal sealed class EmberAppRules : UserControl
{
    private const int IconSize = 18;
    private const int Step = 5;
    private static readonly string[] Kinds = ["pause", "hold", "shift", "colored"];
    private static readonly IEqualityComparer<string> IgnoreCase = StringComparer.OrdinalIgnoreCase;

    private readonly EmberPalette palette;
    private readonly Func<object, Task<bool>> send;
    private readonly Func<Task<JsonElement>> loadCandidates;
    private readonly EmberDisclosureButton toggle;
    private readonly Grid summary;
    private readonly FontIcon chevron;
    private readonly StackPanel content = new() { Padding = new Thickness(12, 0, 12, 4) };
    private readonly Dictionary<(string Path, uint Size), Task<BitmapImage?>> icons = new();
    private readonly Queue<(string Path, uint Size)> iconOrder = new();
    private readonly Dictionary<string, Control> rowControls = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> savedIconPaths = new(StringComparer.OrdinalIgnoreCase);
    private Candidate[] candidates = [];
    private JsonElement status;
    private JsonElement rules;
    private string? signature;
    private bool connected;
    private bool expanded;
    private bool loading;
    private bool candidatesUnavailable;
    private bool writing;
    private int capture;

    public EmberAppRules(EmberPalette palette, Func<object, Task<bool>> send, Func<Task<JsonElement>> loadCandidates)
    {
        this.palette = palette;
        this.send = send;
        this.loadCandidates = loadCandidates;
        toggle = new EmberDisclosureButton(value => _ = SetExpanded(value));
        EmberControls.Style(toggle, palette, "OpenAppRules", "Per-App");
        toggle.HorizontalAlignment = HorizontalAlignment.Stretch;
        toggle.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        toggle.MinHeight = 34;
        toggle.Padding = new Thickness(12, 6, 12, 6);
        toggle.CornerRadius = new CornerRadius(12);
        ToolTipService.SetToolTip(toggle, "While one of these apps is in front: Pause hides the tint, Hold shows set values, Shift moves what Auto or Manual shows, Colored keeps the tint in full color without Saturation.");
        toggle.Click += async (_, _) => await SetExpanded(!expanded);

        var heading = Line(6, GridLength.Auto, Star, GridLength.Auto);
        EmberControls.Column(heading, EmberControls.PopoverLabel("Per-App", palette.Text), 0);
        summary = new Grid();
        summary.SizeChanged += (_, args) =>
        {
            if (!expanded && args.NewSize.Width != args.PreviousSize.Width)
                FillSummary(ReadRules());
        };
        EmberControls.Column(heading, summary, 1);
        chevron = Symbol("\uE70D", 9, palette.Muted);
        EmberControls.Column(heading, chevron, 2);
        toggle.Content = heading;
        Content = new Border
        {
            Background = palette.Surface,
            CornerRadius = new CornerRadius(12),
            Child = new StackPanel { Children = { toggle, content } },
        };
        Paint();
    }

    public void Update(JsonElement status, bool connected)
    {
        this.status = status;
        this.connected = connected;
        rules = Get(status, "appRules");
        Paint();
    }

    internal void ResetPopupSession()
    {
        capture++;
        expanded = false;
        loading = false;
        candidatesUnavailable = false;
        candidates = [];
        Paint();
    }

    private async Task SetExpanded(bool value)
    {
        expanded = value;
        var request = ++capture;
        if (!expanded)
        {
            loading = false;
            Paint();
            return;
        }

        loading = true;
        candidatesUnavailable = false;
        candidates = [];
        Paint();
        try
        {
            var reply = await loadCandidates();
            if (request != capture)
                return;
            var list = Get(reply, "candidates");
            candidates = ReadCandidates(list);
            candidatesUnavailable = !Bool(reply, "ok") || list.ValueKind != JsonValueKind.Array;
        }
        // The click handler is async void, so anything that escapes here ends the shell. A slow
        // host throws TimeoutException and a mismatched one InvalidDataException or JsonException.
        catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException
            or TimeoutException or InvalidDataException or JsonException)
        {
            if (request == capture)
                candidatesUnavailable = true;
        }
        finally
        {
            if (request == capture)
            {
                loading = false;
                Paint();
            }
        }
    }

    private static Candidate[] ReadCandidates(JsonElement list)
    {
        if (list.ValueKind != JsonValueKind.Array)
            return [];
        var result = new List<Candidate>();
        foreach (var entry in list.EnumerateArray())
        {
            if (Text(entry, "bundleID") is { Length: > 0 } id)
                result.Add(new(id, Text(entry, "name") ?? id, Text(entry, "executablePath")));
        }
        return result.ToArray();
    }

    private void Paint()
    {
        toggle.IsEnabled = connected;
        var next = $"{expanded}:{connected}:{capture}:" +
            (expanded ? $"{loading}:{candidatesUnavailable}:{CanSaturate}:{SaturationBaseline}:{palette.HighContrast}:" : "") +
            (rules.ValueKind == JsonValueKind.Array ? rules.GetRawText() : "");
        if (next == signature)
            return;
        signature = next;

        string? focusId = null;
        if (XamlRoot is { } root && FocusManager.GetFocusedElement(root) is Control focused)
        {
            var id = AutomationProperties.GetAutomationId(focused);
            if (rowControls.TryGetValue(id, out var old) && ReferenceEquals(old, focused))
                focusId = id;
        }

        var saved = ReadRules();
        foreach (var id in savedIconPaths.Keys.Except(saved.Select(rule => rule.Id), IgnoreCase).ToArray())
            savedIconPaths.Remove(id);
        foreach (var rule in saved)
        {
            if (candidates.FirstOrDefault(app => app.Matches(rule.Id))?.Path is { } path)
                savedIconPaths[rule.Id] = path;
        }
        var help = saved.Length == 0 ? "None" :
            string.Join(", ", saved.Select(rule => $"{rule.Name}: {Title(rule.Kind)}"));
        AutomationProperties.SetName(toggle, "Per-App");
        AutomationProperties.SetHelpText(toggle, help);
        toggle.SetExpanded(expanded);
        chevron.Glyph = expanded ? "\uE70E" : "\uE70D";
        summary.Children.Clear();
        if (!expanded)
            FillSummary(saved);

        EmberControls.SetDisclosureVisibility(content, animate: true, expand: expanded);
        content.Children.Clear();
        rowControls.Clear();
        if (!expanded)
            return;

        foreach (var rule in saved)
            AddSavedRule(rule);
        AddCandidates(saved);

        if (focusId is not null)
        {
            var destination = rowControls.GetValueOrDefault(focusId) ?? toggle;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (XamlRoot is { } currentRoot &&
                    FocusManager.GetFocusedElement(currentRoot) is not Control { FocusState: FocusState.Pointer })
                    destination.Focus(FocusState.Programmatic);
            });
        }
    }

    private Rule[] ReadRules() => rules.ValueKind == JsonValueKind.Array
        ? rules.EnumerateArray().Select(ReadRule).OfType<Rule>().ToArray() : [];

    internal static Rule? ReadRule(JsonElement entry)
    {
        if (Text(entry, "bundleID") is not { Length: > 0 } id)
            return null;
        var data = Get(entry, "rule");
        var kind = Kinds.FirstOrDefault(candidate => Get(data, candidate).ValueKind == JsonValueKind.Object);
        if (kind is null)
            return null;
        var values = Get(data, kind);
        return new(id, Text(entry, "name") ?? id, kind,
            (int)(Number(values, "color") ?? 0), (int)(Number(values, "whitepoint") ?? 0),
            (int?)Number(values, "saturation"));
    }

    private void FillSummary(Rule[] saved)
    {
        summary.Children.Clear();
        var stack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4,
            HorizontalAlignment = HorizontalAlignment.Right };
        summary.Children.Add(stack);
        if (saved.Length == 0)
        {
            stack.Children.Add(EmberControls.PopoverLabel("None", palette.Muted));
            return;
        }

        var (count, stride) = AppIconLayout.Fit(saved.Length, summary.ActualWidth);
        var iconsRow = new Grid { Width = IconSize + (count - 1) * stride, Height = IconSize };
        for (int index = count - 1; index >= 0; index--)
        {
            var app = saved[index];
            var icon = AppIcon(app.Id, KnownPath(app.Id));
            icon.HorizontalAlignment = HorizontalAlignment.Left;
            icon.Margin = new Thickness(index * stride, 0, 0, 0);
            iconsRow.Children.Add(icon);
        }
        stack.Children.Add(iconsRow);
        if (count < saved.Length)
            stack.Children.Add(EmberControls.Label($"+{saved.Length - count}", palette.Muted, 12));
    }

    private void AddSavedRule(Rule rule)
    {
        AddSeparator();
        var row = Line(8, GridLength.Auto, Star, GridLength.Auto, GridLength.Auto);
        row.MinHeight = 34;
        EmberControls.Column(row, AppIcon(rule.Id, KnownPath(rule.Id)), 0);
        var name = NameLabel(rule.Name);
        ToolTipService.SetToolTip(name, rule.Id);
        EmberControls.Column(row, name, 1);

        var kind = RowButton("", $"AppRuleKind-{rule.Id}", $"Rule for {rule.Name}, {Title(rule.Kind)}", 80, 22);
        kind.Background = palette.Raised;
        kind.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        kind.Padding = new Thickness(8, 4, 8, 4);
        var face = Line(4, Star, GridLength.Auto);
        EmberControls.Column(face, EmberControls.Label(Title(rule.Kind),
            rule.Kind == "pause" ? palette.Warning : palette.Text, 12), 0);
        EmberControls.Column(face, Symbol("\uE70D", 8, palette.Muted), 1);
        kind.Content = face;
        var menu = new MenuFlyout();
        foreach (var option in Kinds)
        {
            var item = new RadioMenuFlyoutItem { Text = Title(option), IsChecked = option == rule.Kind, GroupName = $"RuleKind-{rule.Id}" };
            AutomationProperties.SetAutomationId(item, $"AppRule-{rule.Id}-{option}");
            item.Click += async (_, _) =>
            {
                if (option != rule.Kind)
                    await Write(SetRule(ConvertRule(rule, option)));
            };
            menu.Items.Add(item);
        }
        menu.Closed += (_, _) =>
        {
            foreach (var item in menu.Items.OfType<RadioMenuFlyoutItem>())
                item.IsChecked = item.Text == Title(rule.Kind);
        };
        kind.Flyout = menu;
        ToolTipService.SetToolTip(kind, "Pause hides the tint. Hold shows set values. Shift adds them to what Auto or Manual shows. Colored keeps the tint in full color, without Saturation.");
        EmberControls.Column(row, kind, 2);
        var remove = RowButton("", $"AppRuleRemove-{rule.Id}", $"Remove the rule for {rule.Name}", 18, 18);
        remove.Content = new Border
        {
            Width = 12,
            Height = 12,
            CornerRadius = new CornerRadius(6),
            Background = palette.Muted,
            Child = Symbol("\uE738", 7, palette.Surface),
        };
        ToolTipService.SetToolTip(remove, $"Remove {rule.Name}");
        remove.Click += async (_, _) => await Write(new { command = "appsRemove", bundleID = rule.Id });
        EmberControls.Column(row, remove, 3);
        content.Children.Add(row);

        if (rule.Kind is "pause" or "colored")
            return;
        var shift = rule.Kind == "shift";
        AddAmount(rule, "Color temp", "color", rule.Color, shift, value => rule with { Color = value });
        AddAmount(rule, "White point", "whitepoint", rule.Whitepoint, shift, value => rule with { Whitepoint = value });
        if (CanSaturate)
        {
            AddAmount(rule, "Saturation", "saturation", DisplaySaturation(rule), false, value => rule with
            {
                Saturation = value == 100 ? null : shift ? value - SaturationBaseline : value
            }, "Set below 100% to adjust saturation for this app. At 100%, use global saturation.");
        }
    }

    private void AddAmount(Rule rule, string title, string channel, int amount, bool signed,
        Func<int, Rule> replace, string? help = null)
    {
        var minimum = signed ? -100 : 0;
        var row = Line(6, Star, GridLength.Auto, GridLength.Auto, GridLength.Auto);
        row.Margin = new Thickness(IconSize + 8, 0, 0, 0);
        row.MinHeight = 24;
        EmberControls.Column(row, EmberControls.Label(title, palette.Muted, 12), 0);
        var minus = CreateStep("−", "Decrease", -Step, amount > minimum);
        var value = EmberControls.Label(amount.ToString(signed ? "+0;−0;0" : "0", CultureInfo.InvariantCulture) + "%", palette.Text, 12, true);
        value.MinWidth = 38;
        value.TextAlignment = TextAlignment.Center;
        var plus = CreateStep("+", "Increase", Step, amount < 100);
        EmberControls.Column(row, minus, 1);
        EmberControls.Column(row, value, 2);
        EmberControls.Column(row, plus, 3);
        ToolTipService.SetToolTip(row, help ?? (signed
            ? $"Added to {title.ToLowerInvariant()} while {rule.Name} is in front, in steps of 5%"
            : $"{title} while {rule.Name} is in front, in steps of 5%"));
        var control = new AmountControl(amount, minimum, next => _ = Write(SetRule(replace(next))))
        {
            Content = row,
            IsTabStop = true,
            IsEnabled = connected,
            UseSystemFocusVisuals = true,
        };
        var id = $"AppRuleAmount-{rule.Id}-{channel}";
        AutomationProperties.SetAutomationId(control, id);
        AutomationProperties.SetName(control, $"{rule.Name} {title.ToLowerInvariant()} {rule.Kind}");
        AutomationProperties.SetItemStatus(control, value.Text);
        rowControls[id] = control;
        content.Children.Add(control);

        Button CreateStep(string face, string action, int delta, bool enabled)
        {
            var button = RowButton(face, $"AppRule{action}-{rule.Id}-{channel}",
                $"{action} {title} for {rule.Name}, {amount} percent", 18, 18);
            button.IsTabStop = false;
            AutomationProperties.SetAccessibilityView(button, AccessibilityView.Raw);
            button.IsEnabled = connected && enabled;
            button.Click += async (_, _) => await Write(SetRule(replace(Math.Clamp(amount + delta, minimum, 100))));
            return button;
        }
    }

    private sealed class AmountControl(int amount, int minimum, Action<int> change) : UserControl
    {
        protected override AutomationPeer OnCreateAutomationPeer() => new AmountPeer(this);

        protected override void OnKeyDown(KeyRoutedEventArgs args)
        {
            int delta = args.Key switch
            {
                Windows.System.VirtualKey.Up or Windows.System.VirtualKey.Right => Step,
                Windows.System.VirtualKey.Down or Windows.System.VirtualKey.Left => -Step,
                _ => 0,
            };
            if (delta == 0)
            {
                base.OnKeyDown(args);
                return;
            }
            SetAmount(Math.Clamp(amount + delta, minimum, 100));
            args.Handled = true;
        }

        private void SetAmount(int next)
        {
            if (next != amount && IsEnabled)
                change(next);
        }

        private sealed class AmountPeer(AmountControl owner) : FrameworkElementAutomationPeer(owner), IRangeValueProvider
        {
            protected override object GetPatternCore(PatternInterface pattern) =>
                pattern == PatternInterface.RangeValue ? this : base.GetPatternCore(pattern);
            protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Spinner;
            protected override string GetClassNameCore() => "AppRuleAmount";
            public bool IsReadOnly => !owner.IsEnabled;
            public double LargeChange => Step;
            public double SmallChange => Step;
            public double Minimum => owner.Minimum;
            public double Maximum => 100;
            public double Value => owner.Amount;
            public void SetValue(double value)
            {
                if (!double.IsFinite(value) || value < Minimum || value > Maximum)
                    throw new ArgumentOutOfRangeException(nameof(value));
                owner.SetAmount((int)Math.Round(value));
            }
        }

        private int Minimum => minimum;
        private int Amount => amount;
    }

    private void AddCandidates(Rule[] saved)
    {
        AddSeparator();
        var label = EmberControls.Label("Add an app", palette.Muted, 11);
        label.MinHeight = 24;
        EmberControls.Heading(label, AutomationHeadingLevel.Level2);
        content.Children.Add(label);

        var available = candidates.Where(app => !saved.Any(rule => app.Matches(rule.Id))).ToArray();
        var rows = new StackPanel();
        foreach (var app in available)
        {
            var button = RowButton("", $"AppRuleAdd-{app.Id}", $"Add {app.Name}, paused", 0, 28);
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.Padding = new Thickness(9, 5, 9, 5);
            var row = Line(8, GridLength.Auto, Star, GridLength.Auto);
            EmberControls.Column(row, AppIcon(app.Id, app.Path), 0);
            EmberControls.Column(row, NameLabel(app.Name), 1);
            EmberControls.Column(row, Symbol("\uE109", 11, palette.Muted), 2);
            button.Content = row;
            ToolTipService.SetToolTip(button, app.Id);
            button.Click += async (_, _) => await Write(SetRule(new(app.Id, app.Name, "pause", 0, 0, null), name: app.Name));
            rows.Children.Add(button);
        }

        if (available.Length == 0)
        {
            var empty = EmberControls.Label(loading ? "Finding running apps…" :
                candidatesUnavailable ? "Could not list running apps" : "No other apps are running", palette.Muted, 12);
            empty.MinHeight = 28;
            rows.Children.Add(empty);
        }

        content.Children.Add(new ScrollViewer
        {
            Content = rows,
            MaxHeight = 28 * 4,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            IsTabStop = false,
        });
    }

    private async Task Write(object command)
    {
        if (!connected || writing)
            return;
        writing = true;
        try { await send(command); }
        finally { writing = false; }
    }

    private static object SetRule(Rule rule, string? name = null)
    {
        var values = new Dictionary<string, int>();
        if (rule.Kind is not ("pause" or "colored"))
        {
            values.Add("color", rule.Color);
            values.Add("whitepoint", rule.Whitepoint);
            if (rule.Saturation.HasValue)
                values.Add("saturation", rule.Saturation.Value);
        }
        return new
        {
            command = "appsSet",
            bundleID = rule.Id,
            name,
            rule = new Dictionary<string, Dictionary<string, int>> { [rule.Kind] = values },
        };
    }

    private Rule ConvertRule(Rule old, string kind)
    {
        if (kind is "pause" or "colored")
            return old with { Kind = kind, Color = 0, Whitepoint = 0, Saturation = null };

        int Convert(string channel, int configured)
        {
            var baseline = (int)(Number(Get(status, channel), "set") ?? 100);
            var band = Get(Get(status, "limits"), channel);
            var min = (int)(Number(band, "min") ?? 0);
            var max = (int)(Number(band, "max") ?? 100);
            var adaptive = Bool(status, "adaptive");
            return AppRuleAmounts.Convert(old.Kind, kind, configured, baseline, adaptive, min, max);
        }

        var saturation = DisplaySaturation(old);
        return old with
        {
            Kind = kind,
            Color = Convert("color", old.Color),
            Whitepoint = Convert("whitepoint", old.Whitepoint),
            Saturation = saturation == 100 ? null : kind == "shift" ? saturation - SaturationBaseline : saturation,
        };
    }

    private bool CanSaturate
    {
        get
        {
            var capabilities = Get(status, "capabilities");
            return Bool(capabilities, "saturation") || Bool(capabilities, "desktopWideColorTransform");
        }
    }

    private int SaturationBaseline => Bool(status, "saturationEnabled")
        ? (int)(Number(Get(status, "saturation"), "set") ?? 100) : 100;

    private int DisplaySaturation(Rule rule) => rule.Saturation is not { } amount ? 100 :
        rule.Kind == "shift" ? Math.Clamp(SaturationBaseline + amount, 0, 100) : amount;

    private string? KnownPath(string id) => savedIconPaths.GetValueOrDefault(id);

    private Border AppIcon(string id, string? path)
    {
        var placeholder = Symbol("\uECAA", 12, palette.Muted);
        var icon = new Border { Width = IconSize, Height = IconSize, Child = placeholder, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
        var source = path ?? id;
        if (System.IO.Path.IsPathFullyQualified(source))
        {
            uint requestedSize = 0;
            XamlRoot? root = null;
            async void RefreshIcon()
            {
                uint size = (uint)Math.Ceiling(IconSize * (root?.RasterizationScale ?? 1));
                if (size == requestedSize)
                    return;

                requestedSize = size;
                var key = (source, size);
                if (!icons.TryGetValue(key, out var load))
                {
                    if (icons.Count == 128)
                        icons.Remove(iconOrder.Dequeue());
                    icons[key] = load = ReadIcon(source, size);
                    iconOrder.Enqueue(key);
                }

                if (await load is { } image && icon.IsLoaded && requestedSize == size)
                    icon.Child = new Image { Source = image, Width = IconSize, Height = IconSize };
            }

            void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => RefreshIcon();
            icon.Loaded += (_, _) =>
            {
                root = icon.XamlRoot;
                if (root is not null)
                    root.Changed += RootChanged;
                RefreshIcon();
            };
            icon.Unloaded += (_, _) =>
            {
                if (root is not null)
                    root.Changed -= RootChanged;
                root = null;
                requestedSize = 0;
            };
        }
        return icon;
    }

    private static async Task<BitmapImage?> ReadIcon(string path, uint size)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            using var thumbnail = await file.GetThumbnailAsync(ThumbnailMode.SingleItem, size, ThumbnailOptions.None);
            if (thumbnail is null)
                return null;
            var image = new BitmapImage();
            await image.SetSourceAsync(thumbnail);
            return image;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    private Button RowButton(string visual, string id, string name, double width, double height)
    {
        var button = EmberControls.Button(palette, visual, id, name);
        button.Padding = new Thickness(0);
        button.MinHeight = Math.Max(24, height);
        button.MinWidth = Math.Max(24, width);
        button.CornerRadius = new CornerRadius(7);
        button.IsEnabled = connected;
        rowControls[id] = button;
        return button;
    }

    private TextBlock NameLabel(string name)
    {
        var text = EmberControls.Label(name, palette.Text, 12);
        text.TextTrimming = TextTrimming.CharacterEllipsis;
        return text;
    }

    private void AddSeparator() => content.Children.Add(new Border
    {
        Height = 1, Background = palette.Line, Opacity = palette.HighContrast ? 1 : 0.35,
    });

    internal static string Title(string kind) => char.ToUpperInvariant(kind[0]) + kind[1..];

    private static FontIcon Symbol(string glyph, double size, Brush brush)
    {
        var symbol = new FontIcon
        {
            Glyph = glyph, FontSize = size, Foreground = brush, FontFamily = new FontFamily("Segoe Fluent Icons"),
        };
        AutomationProperties.SetAccessibilityView(symbol, AccessibilityView.Raw);
        return symbol;
    }

    private static GridLength Star => new(1, GridUnitType.Star);

    private static Grid Line(double gap, params GridLength[] widths)
    {
        var row = new Grid { ColumnSpacing = gap };
        foreach (var width in widths)
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        return row;
    }

    internal sealed record Rule(string Id, string Name, string Kind, int Color, int Whitepoint, int? Saturation)
    {
        public double ShownLevel(JsonElement status, string channel)
        {
            if (channel == "saturation")
            {
                var baselineSaturation = Bool(status, "saturationEnabled") ? Number(Get(status, channel), "set") ?? 100 : 100;
                return Saturation is not { } value ? 100 :
                    Kind == "hold" ? value : Math.Clamp(baselineSaturation + value, 0, 100);
            }

            var amount = channel == "color" ? Color : Whitepoint;
            if (Kind == "hold")
                return amount;
            var baseline = Number(Get(status, channel), "set") ?? 100;
            if (!Bool(status, "adaptive"))
                return Math.Clamp(baseline + amount, 0, 100);
            var band = Get(Get(status, "limits"), channel);
            var min = Number(band, "min") ?? 0;
            var max = Number(band, "max") ?? 100;
            return min == max ? baseline :
                Math.Clamp(baseline + amount, Math.Min(min, baseline), Math.Max(max, baseline));
        }
    }
    private sealed record Candidate(string Id, string Name, string? Path)
    {
        public bool Matches(string id) => IgnoreCase.Equals(id, Id) || IgnoreCase.Equals(id, Path) ||
            IgnoreCase.Equals(id, System.IO.Path.GetFileName(Path));
    }
}
