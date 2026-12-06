using System.Globalization;

namespace Redlight.Cli;

public static class CommandLine
{
    public const string Help = """
        Usage: redlight <command> [--json]
          on | off | toggle | status | resume
          pause [minutes|until sunrise]     (1–1440 minutes, default 30)
          peek <on|off|tap|renew>
          color <0-100|3400K> | whitepoint <0-100> | saturation <0-100>
          color <up|down> [step] | whitepoint <up|down> [step]
          saturation <up|down> [step] | saturation <on|off|toggle>
          reset <color|whitepoint>
          diagnostics | self-test          Inspect the running host without changing display state
          reset --force                      Restore owned HDR profiles and reset active SDR gamma ramps
          restore-hdr                        Recover owned HDR profiles with the host closed
          preset [save] <day|warm|sunset|night|late>
          adaptive <on|off|toggle>
          adaptive <bedtime|wake> <HH:MM|off>
          learn <on|off|toggle|reset|restore>
          location <latitude> <longitude> | location auto
          limits <color|whitepoint> <min> <max>   (color also accepts kelvin)
          display list
          display <number|name|all> [invert] <on|off|toggle>
          apps list | apps clear | apps remove <app-id>
          apps set <app-id> pause | colored | hold <color> <white> [saturation] | shift <±color> <±white> [±saturation]
          appearance <light|dark|toggle>
          login <on|off> | update [--open] | quit | popover | show
        Use --json for machine-readable output, --help for help, --version for version.
        """;

    internal static bool IsEmergencyReset(string[] arguments) => arguments is ["reset", "--force"];

    public static (string Verb, object Command) Parse(string[] args)
    {
        var input = args.Where(value => value != "--json").ToArray();
        if (input.Length == 0)
            throw new ArgumentException(Help);

        string command = input[0];
        string[] tail = input[1..];
        string first = tail.FirstOrDefault() ?? "";
        string last = tail.LastOrDefault() ?? "";

        object value = command switch
        {
            "on" or "off" or "toggle" when tail.Length == 0 => Case("master", command),
            "status" or "update" or "quit" when tail.Length == 0 => Case(command),
            "quit" when tail is ["--maintenance"] => Case("maintenanceQuit"),
            "resume" when tail.Length == 0 => Case("pause", "off"),
            "pause" when tail.Length == 0 => Case("pause", "on"),
            "pause" when tail is ["until", "sunrise"] => Case("pauseFor", Case("untilSunrise")),
            "pause" when tail.Length == 1 => Case("pauseFor", Case("minutes", Integer(first, 1, 1440))),
            "peek" when tail.Length == 1 => Case("peek", Choice(first, "on", "off", "tap", "renew")),
            "color" or "whitepoint" or "saturation" => ParseLevel(command, tail),
            "reset" when tail.Length == 1 => Case(command, Channel(first)),
            "preset" when tail.Length == 1 => Case(command, Preset(first)),
            "preset" when tail.Length == 2 && first == "save" => Case("savePreset", Preset(last)),
            "adaptive" when tail.Length == 1 => Case(command, Switch(first)),
            "adaptive" when tail.Length == 2 && first is "wake" or "bedtime" =>
                Case(first, ParseTime(last)),
            "learn" when tail.Length == 1 => Case(command, Choice(first, "on", "off", "toggle", "reset", "restore")),
            "location" when tail is ["auto"] => Case(command, Case("automatic")),
            "location" when tail.Length == 2 => Case(command, Named("manual", new
            {
                latitude = Number(first, -90, 90),
                longitude = Number(last, -180, 180)
            })),
            "limits" when tail.Length == 3 => ParseLimits(Channel(first), tail[1], last),
            "display" => ParseDisplay(tail),
            "apps" => ParseApps(tail),
            "appearance" when tail.Length == 1 => Case(command, Choice(first, "light", "dark", "toggle")),
            "login" when tail.Length == 1 => Case(command, Choice(first, "on", "off") == "on"),
            _ => throw new ArgumentException($"Invalid command arguments for '{command}'.{Environment.NewLine}{Help}")
        };

        string verb = (command, first) switch
        {
            ("display", "list") => "displayList",
            ("apps", "list") => "appsList",
            _ => command
        };
        return (verb, value);
    }

    private static object ParseLevel(string channel, string[] values)
    {
        if (values.Length == 0 || values.Length > 2)
            throw new ArgumentException($"Usage: redlight {channel} <value> or <up|down> [step]");

        var first = values[0];
        if (first is "up" or "down")
        {
            double step = values.Length == 2 ? Number(values[1], double.Epsilon, 100) : 5;
            if (first == "down")
                step = -step;

            return channel == "saturation" ? Case("saturationStep", step) : Case("step", channel, step);
        }

        if (values.Length != 1)
            throw new ArgumentException($"Usage: redlight {channel} <value>");

        if (channel == "saturation" && first is "on" or "off" or "toggle")
            return Case("saturationEnabled", first);
        if (channel == "color" && HasKelvinUnit(first))
            return Case("colorKelvin", Number(first[..^1], double.Epsilon, double.MaxValue));
        return Case(channel, Number(first, 0, 100));
    }

    private static object ParseLimits(string channel, string low, string high)
    {
        bool kelvin = channel == "color" && HasKelvinUnit(low) && HasKelvinUnit(high);
        var min = kelvin ? Number(low[..^1], double.Epsilon, double.MaxValue) : Number(low, 0, 100);
        var max = kelvin ? Number(high[..^1], double.Epsilon, double.MaxValue) : Number(high, 0, 100);
        if (min > max)
            throw new ArgumentException("Limits require min ≤ max.");
        return kelvin ? Named("limitsKelvin", new { min, max }) : Named("limits", new { _0 = channel, min, max });
    }

    private static object ParseDisplay(string[] words)
    {
        if (words is ["list"])
            return Case("displayList");
        if (words.Length != 2 && !(words.Length == 3 && words[1] == "invert"))
            throw new ArgumentException("Usage: redlight display <number|name|all> [invert] <on|off|toggle>, or display list");

        var input = words[0];
        var key = input.StartsWith("key:", StringComparison.Ordinal) ? input[4..] : input;
        if (string.IsNullOrWhiteSpace(key) || input.StartsWith('-'))
            throw new ArgumentException("Specify a display number, name, key or all. See display list.");

        object selector = input switch
        {
            "all" => Case("all"),
            _ when input != key => Case("key", key),
            _ when int.TryParse(input, NumberStyles.Integer, CultureInfo.InvariantCulture, out _) =>
                Case("number", Integer(input, 1, int.MaxValue)),
            _ => Case("name", input)
        };

        return Case(words.Length == 3 ? "invert" : "display", selector, Switch(words[^1]));
    }

    private static object ParseApps(string[] words)
    {
        if (words is ["list"])
            return Case("appsList");
        if (words is ["clear"])
            return Case("apps", Case("clear"));
        if (words is ["remove", var id])
            return Case("apps", Case("remove", AppId(id)));
        if (words is ["set", var target, "pause" or "colored"])
            return Case("apps", Case("set", AppId(target), Case(words[2])));
        if (words.Length is 5 or 6 && words[0] == "set" && words[2] is "hold" or "shift")
        {
            var kind = words[2];
            var min = kind == "shift" ? -100 : 0;
            var rule = new Dictionary<string, object>
            {
                ["color"] = Number(words[3], min, 100), ["whitepoint"] = Number(words[4], min, 100)
            };
            if (words.Length == 6)
                rule["saturation"] = Number(words[5], min, 100);
            return Case("apps", Case("set", AppId(words[1]), Named(kind, rule)));
        }
        throw new ArgumentException("Usage: redlight apps <list|clear|remove|set>. See --help for syntax.");
    }

    private static string AppId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 512 || id.Any(char.IsControl))
            throw new ArgumentException("Specify a Windows executable name, path or package family name.");
        return id;
    }

    private static object ParseTime(string value)
    {
        if (value == "off")
            return Case("off");
        if (!TimeOnly.TryParseExact(value, ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
            throw new ArgumentException("Use a 24-hour time such as 22:30, or off.");
        return Named("at", new { hour = time.Hour, minute = time.Minute });
    }

    private static object Named(string name, object parameters) =>
        new Dictionary<string, object> { [name] = parameters };

    private static object Case(string name, params object[] values)
    {
        var parameters = new Dictionary<string, object>();
        for (int index = 0; index < values.Length; index++)
            parameters.Add("_" + index.ToString(CultureInfo.InvariantCulture), values[index]);
        return Named(name, parameters);
    }

    private static string Switch(string input) => Choice(input, "on", "off", "toggle");
    private static string Channel(string input) => Choice(input, "color", "whitepoint");
    private static string Preset(string input) => input == "late" ? "deep-red" :
        Choice(input, "day", "warm", "sunset", "night", "deep-red");
    private static bool HasKelvinUnit(string input) => input.EndsWith('K') || input.EndsWith('k');

    private static string Choice(string input, params string[] allowed) =>
        allowed.Contains(input, StringComparer.Ordinal) ? input :
            throw new ArgumentException($"Invalid value '{input}'. Valid values are {string.Join(", ", allowed)}.");

    private static int Integer(string input, int min, int max) =>
        int.TryParse(input, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= min && value <= max
            ? value
            : throw new ArgumentException($"Expected a whole number from {min} to {max}.");

    private static double Number(string input, double min, double max) =>
        double.TryParse(input, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) &&
        double.IsFinite(value) && value >= min && value <= max
            ? value
            : throw new ArgumentException($"Invalid number '{input}'. {RangeDescription(min, max)}");

    private static string RangeDescription(double min, double max) => (min, max) switch
    {
        (double.Epsilon, double.MaxValue) => "Expected a finite value greater than zero.",
        (double.Epsilon, _) => FormattableString.Invariant($"Expected a value greater than zero and at most {max:g}."),
        _ => FormattableString.Invariant($"Expected a finite value from {min:g} to {max:g}.")
    };
}
