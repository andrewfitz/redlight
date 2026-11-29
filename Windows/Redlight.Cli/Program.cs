using System.Reflection;
using System.Text;
using System.Text.Json;
using Redlight.Client;
using Redlight.Cli;

Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
bool json = args.Contains("--json");
if (args.Contains("--help") || args.Contains("-h"))
{
    Console.WriteLine(CommandLine.Help);
    return 0;
}

string[] arguments = args.Where(value => value != "--json").ToArray();
if (arguments is ["--version"])
{
    var version = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
        .InformationalVersion.Split('+')[0] ?? "development";
    Console.WriteLine(version);
    return 0;
}

try
{
    if (arguments is ["restore-hdr"])
        return CliEmergencyReset.Print(CliEmergencyReset.Run(hdrOnly: true), json);
    if (CommandLine.IsEmergencyReset(arguments))
        return CliEmergencyReset.Print(CliEmergencyReset.Run(), json);

    if (arguments is ["diagnostics"] or ["self-test"])
        return await CliDiagnostics.RunAsync(arguments[0], json);

    if (arguments is ["update"] or ["update", "--open"])
        return await CliUpdates.RunAsync(arguments.Length == 2, json);
    if (arguments is ["popover"] or ["show"])
    {
        var result = await new RedlightClient().SendAsync(new { command = "show", value = arguments[0] });
        return PrintResult(arguments[0], result);
    }

    var (verb, command) = CommandLine.Parse(args);
    var client = new RedlightClient();
    bool startHost = verb is not ("status" or "quit" or "off" or "pause" or "peek");
    try
    {
        var reply = verb == "toggle"
            ? await client.SendWithStartupCommandAsync(command, CommandLine.Parse(["on"]).Command)
            : await client.SendAsync(command, startHost);
        return PrintResult(verb, reply);
    }
    catch (HostUnavailableException)
    {
        PrintStatus(verb, JsonSerializer.SerializeToElement(new { running = false }));
        return 0;
    }
}
catch (ArgumentException error)
{
    return Failed("invalidInput", error.Message, 1);
}
catch (Exception error) when (error is IOException or InvalidDataException or TimeoutException or InvalidOperationException or
    UnauthorizedAccessException or PlatformNotSupportedException or JsonException)
{
    var code = error is TimeoutException or FileNotFoundException or HostDesktopInUseException ? "unreachable" : "system";
    return Failed(code, error.Message, 2);
}

int PrintResult(string verb, JsonElement result)
{
    if (!result.GetProperty("ok").GetBoolean())
    {
        var error = result.GetProperty("error");
        Console.Error.WriteLine(json ? result.GetRawText() : error.GetProperty("message").GetString());
        return error.GetProperty("code").GetString() == "invalidInput" ? 1 : 2;
    }

    PrintStatus(verb, result.GetProperty("status"));
    return 0;
}

void PrintStatus(string verb, JsonElement status)
{
    if (json)
    {
        Console.WriteLine(status.GetRawText());
        return;
    }
    if (verb == "status")
    {
        if (!status.GetProperty("running").GetBoolean())
        {
            Console.WriteLine("Redlight is not running.");
            return;
        }

        var version = status.GetProperty("version").GetString();
        var master = status.GetProperty("on").GetBoolean() ? "on" : "off";
        var pause = status.TryGetProperty("pausedUntil", out var until)
            ? $" — paused until {until.GetDateTimeOffset().ToLocalTime():g}"
            : "";
        Console.WriteLine($"Redlight {version} — {master}{pause}");
        foreach (var (channel, label) in new[] { ("color", "Color temp"), ("whitepoint", "White point"), ("saturation", "Saturation") })
        {
            var level = status.GetProperty(channel);
            string detail = "";
            if (channel == "color" && status.TryGetProperty("colorKelvin", out var kelvin))
            {
                var current = Kelvin(kelvin, "set");
                var target = Kelvin(kelvin, "target");
                detail = current == target ? $", {current}" : $", {current}, target {target}";
            }
            if (channel == "saturation")
                detail = status.GetProperty("saturationEnabled").GetBoolean() ? ", on" : ", off";
            Console.WriteLine($"{label} — {level.GetProperty("set")}% (target {level.GetProperty("target")}%){detail}");
        }

        var preset = status.TryGetProperty("activePreset", out var selected) ? selected.GetString() : "custom";
        if (preset == "deep-red")
            preset = "late";
        var adaptive = status.GetProperty("adaptive").GetBoolean() ? "on" : "off";
        var limits = status.GetProperty("limits");
        Console.WriteLine($"Limits — color temp {Band(limits.GetProperty("color"))}, white point {Band(limits.GetProperty("whitepoint"))}");
        Console.Write($"Preset — {preset}    Auto — {adaptive}");
        foreach (string field in new[] { "bedtime", "wake" })
            if (status.TryGetProperty(field, out var time))
                Console.Write($", {field} {time.GetString()}");
        if (status.GetProperty("fading").GetBoolean())
            Console.Write(", fading");
        Console.WriteLine();
        if (status.TryGetProperty("learning", out var learning) && learning.GetProperty("enabled").GetBoolean())
        {
            var summary = string.Join(" ", learning.GetProperty("summary").EnumerateArray().Select(item => item.GetString()));
            if (summary.Length == 0)
                summary = learning.GetProperty("anchors").GetInt32() > 0 ? "your settings match Auto's own so far" : "nothing yet";
            Console.WriteLine($"Learned — {summary}");
        }
        var elevation = status.TryGetProperty("elevation", out var angle) ? $"{angle}°" : "unavailable";
        Console.WriteLine($"Elevation — {elevation}");
        var appearance = status.GetProperty("appearance").GetString();
        var loginSettings = status.GetProperty("login");
        var login = loginSettings.GetProperty("enabled").GetBoolean() ? "on" : "off";
        if (loginSettings.GetProperty("requiresApproval").GetBoolean())
            login += " (approval required)";
        Console.WriteLine($"Appearance — {appearance}    Launch at login — {login}");
        if (status.GetProperty("statusLine").GetString() is { Length: > 0 } line)
            Console.WriteLine(line);
    }
    if (verb is "status" or "displayList" && status.TryGetProperty("displays", out var displays))
    {
        foreach (var display in displays.EnumerateArray())
        {
            string enabled = display.GetProperty("enabled").GetBoolean() ? "on" : "off";
            string inverted = display.GetProperty("inverted").GetBoolean() ? "on" : "off";
            Console.WriteLine($"{display.GetProperty("number")}: {display.GetProperty("name")} — {enabled}, invert {inverted} [{display.GetProperty("key")}]");
        }
    }
    if (verb == "appsList" && status.TryGetProperty("appRules", out var rules))
    {
        foreach (var application in rules.EnumerateArray())
        {
            var id = application.GetProperty("bundleID").GetString();
            var name = application.GetProperty("name").GetString();
            var rule = application.GetProperty("rule").EnumerateObject().Single();
            var values = rule.Value.EnumerateObject().Select(field =>
            {
                string label = field.Name switch { "color" => "color temp", "whitepoint" => "white point", _ => field.Name };
                var amount = field.Value.GetInt32();
                string sign = amount > 0 && rule.Name == "shift" ? "+" : "";
                return $"{label} {sign}{amount}%";
            });
            string target = name == id ? id! : $"{id} ({name})";
            Console.WriteLine($"{target}: {rule.Name} {string.Join(", ", values)}".TrimEnd());
        }
    }
}

static string Kelvin(JsonElement kelvin, string field) =>
    kelvin.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Number
        ? $"{Math.Round(value.GetDouble() / 10, MidpointRounding.AwayFromZero) * 10:N0} K" : "< 500 K";

static string Band(JsonElement band)
{
    var min = band.GetProperty("min").GetDouble();
    var max = band.GetProperty("max").GetDouble();
    return min == max ? $"fixed at {min:F1}%" : $"{min:F1}–{max:F1}%";
}

int Failed(string code, string message, int exitCode)
{
    Console.Error.WriteLine(json ? Encoding.UTF8.GetString(PipeServer.Diagnostic(code, message)) : message);
    return exitCode;
}
