using System.ComponentModel;
using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Redlight.Client;
using Redlight.Output;

namespace Redlight.Cli;

internal static class CliDiagnostics
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal sealed record Check(string Id, bool Passed, string Detail);
    internal sealed record Output(int? Number, string? Name, string? KelvinSource, bool? Enabled, string State,
        string? Backend, bool Color, bool Whitepoint, bool Saturation, bool Invert, string? DisplayMode, string? ProfileState);
    internal sealed record Host(string? Version, int? Protocol, bool Running, bool? On, bool? Paused,
        bool? Peeking, string[] Issues, Output[] Outputs, [property: JsonIgnore] Check StatusCheck);

    internal static async Task<int> RunAsync(string command, bool json)
    {
        var version = typeof(CliDiagnostics).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion.Split('+')[0] ?? "development";
        var os = RuntimeInformation.OSDescription;
        var osArchitecture = RuntimeInformation.OSArchitecture;
        var processArchitecture = RuntimeInformation.ProcessArchitecture;
        var emulated = osArchitecture != processArchitecture;
        var runtime = RuntimeInformation.FrameworkDescription;
        bool supported = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100) &&
            (processArchitecture == osArchitecture && processArchitecture is Architecture.X64 or Architecture.Arm64 ||
                processArchitecture == Architecture.X64 && osArchitecture == Architecture.Arm64);
        var desktop = supported && EmergencyGammaReset.IsLocalDesktopAvailable();
        var files = PackageChecks(AppContext.BaseDirectory, processArchitecture);
        var host = await ReadHostAsync(new RedlightClient());
        var adapters = OperatingSystem.IsWindows() ? GraphicsAdapters.Read() : [];
        List<Check> checks =
        [
            new("platform", supported, supported
                ? "Supported Windows version and process architecture."
                : "Requires Windows 11 24H2 or later on x64 or Arm64."),
            new("runtime", Environment.Version.Major == 10, $"Running {runtime}."),
            ..files,
            host.StatusCheck,
        ];
        if (host.Running)
        {
            bool capable = host.Outputs.Any(output => output.Number.HasValue &&
                output.State is "active" or "inactive" or "partial" && output.Color && output.Whitepoint);
            checks.Add(new("hostVersion", version == host.Version, version == host.Version
                ? "Host and CLI product versions match."
                : "Host and CLI product versions differ. Restart from a complete copy of the same release."));
            checks.Add(new("desktop", desktop, desktop ? "The local desktop has active display sources."
                : "Active display sources are unavailable. Use the unlocked local Windows desktop."));
            checks.Add(new("outputInventory", !host.Issues.Contains("truncatedOutputs"),
                host.Issues.Contains("truncatedOutputs") ? "The display inventory or output reports exceeded the diagnostics limit."
                    : "The display inventory and output reports fit the diagnostics limit."));
            checks.Add(new("displayOutput", capable && !host.Issues.Contains("outputError") &&
                host.Outputs.All(output => output.State is "active" or "inactive" or "partial" or "unsupported"),
                !capable ? "No active display reports both color and white point capability."
                : host.Outputs.Any(output => output.State == "error") || host.Issues.Contains("outputError")
                    ? "The host reports a display output error."
                    : host.Outputs.Any(output => output.State is not ("active" or "inactive" or "partial" or "unsupported"))
                        ? "At least one display is missing a valid host output report."
                        : "At least one display reports color and white point capability."));
        }

        bool ok = checks.All(check => check.Passed);
        const string recovery = "notTested";
        if (json)
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                command, ok, version, platform = new { os, osArchitecture = osArchitecture.ToString(),
                    processArchitecture = processArchitecture.ToString(), emulated, runtime, desktop },
                host, adapters, checks, recovery
            }, JsonOptions));
        else
        {
            Console.WriteLine($"Redlight {version} on {os} ({processArchitecture} process / {osArchitecture} OS, {runtime})");
            foreach (var adapter in adapters)
                Console.WriteLine($"Graphics adapter {adapter.Name}, driver {adapter.DriverVersion ?? "unknown"}");
            foreach (var check in checks)
                Console.WriteLine($"{(check.Passed ? "OK" : "FAILED")} {check.Id} — {check.Detail}");
            foreach (var output in host.Outputs)
                Console.WriteLine($"Display {output.Number?.ToString() ?? "?"} {output.Name} — {output.Backend ?? "unknown backend"}, {output.State}" +
                    (output.DisplayMode is { } mode ? $", display mode {mode}" : "") +
                    (output.ProfileState is { } profile ? $", HDR profile {profile}" : "") +
                    $" (color {output.Color}, white point {output.Whitepoint}, saturation {output.Saturation}, invert {output.Invert})");
            if (host.Issues.Length > 0)
                Console.WriteLine($"Host reported issues ({string.Join(", ", host.Issues)}).");
            Console.WriteLine("Display recovery was not exercised.");
        }

        return command == "self-test" && !ok ? 2 : 0;
    }

    internal static IReadOnlyList<Check> PackageChecks(string directory, Architecture architecture)
    {
        Machine expected = architecture switch
        {
            Architecture.X64 => Machine.Amd64,
            Architecture.Arm64 => Machine.Arm64,
            _ => Machine.Unknown
        };
        return new[] { "redlight.exe", RedlightClient.HostExecutable, "RedlightShell.exe",
                "RedlightAutomation.dll", "swiftCore.dll", "coreclr.dll" }
            .Select(name => CheckImage(directory, name, expected)).ToArray();
    }

    private static Check CheckImage(string directory, string name, Machine expected)
    {
        try
        {
            using var image = new PEReader(File.OpenRead(Path.Combine(directory, name)));
            var actual = image.PEHeaders.CoffHeader.Machine;
            bool passed = expected != Machine.Unknown && actual == expected && image.PEHeaders.PEHeader is not null;
            return new(name, passed, passed ? $"{name} matches the CLI architecture ({expected})."
                : $"{name} has an incompatible Windows image ({actual}, expected {expected}).");
        }
        catch (FileNotFoundException) { return new(name, false, $"{name} is missing from the package."); }
        catch (Exception error) when (error is IOException or BadImageFormatException or UnauthorizedAccessException)
        {
            return new(name, false, $"{name} could not be read as a Windows executable image.");
        }
    }

    internal static async Task<Host> ReadHostAsync(IProductClient client)
    {
        try
        {
            var reply = await client.SendAsync(new { command = "diagnostics" }, startIfMissing: false);
            if (reply.GetProperty("v").GetInt32() != PipeProtocol.Version)
                throw new InvalidDataException();
            if (!reply.GetProperty("ok").GetBoolean())
                return Unavailable("The host rejected the read-only diagnostics request. Check that the host and CLI are from the same release.", PipeProtocol.Version);

            var status = reply.GetProperty("status");
            var version = status.GetProperty("version").GetString();
            if (!status.GetProperty("running").GetBoolean() || string.IsNullOrWhiteSpace(version))
                throw new InvalidDataException();
            var reports = status.GetProperty("outputReports").EnumerateArray()
                .ToLookup(report => report.TryGetProperty("number", out var number) && number.ValueKind != JsonValueKind.Null
                    ? number.GetInt32() : (int?)null);
            var outputs = new List<Output>();
            foreach (var display in status.GetProperty("displays").EnumerateArray())
            {
                int number = display.GetProperty("number").GetInt32();
                foreach (var report in reports[number].DefaultIfEmpty())
                    outputs.Add(OutputFromReport(report, number, display.GetProperty("name").GetString(),
                        StringProperty(display, "kelvinSource"), display.GetProperty("enabled").GetBoolean()));
            }
            // A pending restoration can be reported after its source leaves the active inventory.
            outputs.AddRange(reports[null].Select(report => OutputFromReport(report)));
            var issues = status.GetProperty("issues").EnumerateArray().Select(issue => issue.GetString()!).ToArray();
            return new(version, PipeProtocol.Version, true, status.GetProperty("on").GetBoolean(),
                status.GetProperty("paused").GetBoolean(), status.GetProperty("peeking").GetBoolean(),
                issues, outputs.ToArray(),
                new("hostProtocol", true, $"Running host answered diagnostics using protocol {PipeProtocol.Version}."));
        }
        catch (HostUnavailableException) { return Unavailable("Redlight's host is stopped. Open Redlight to check the running host."); }
        catch (TimeoutException) { return Unavailable("Redlight's host timed out while answering status."); }
        catch (UnauthorizedAccessException) { return Unavailable("The host endpoint could not be verified for this user and package."); }
        catch (PlatformNotSupportedException) { return Unavailable("The Redlight desktop host requires Windows."); }
        catch (Exception error) when (error is InvalidDataException or JsonException or KeyNotFoundException
            or InvalidOperationException or ArgumentException or FormatException or OverflowException)
        {
            return Unavailable("The running host returned an incompatible protocol or malformed status. Check that the host and CLI are from the same release.");
        }
        catch (Exception error) when (error is IOException or Win32Exception)
        {
            return Unavailable("The command connection failed before a complete host reply.");
        }
    }

    private static Host Unavailable(string detail, int? protocol = null) =>
        new(null, protocol, false, null, null, null, [], [], new("hostProtocol", false, detail));

    private static Output OutputFromReport(JsonElement report, int? number = null, string? name = null,
        string? kelvinSource = null, bool? enabled = null) => report.ValueKind == JsonValueKind.Object
        ? new(number, name, kelvinSource, enabled, report.GetProperty("state").GetString() ?? "unknown",
            report.GetProperty("backend").GetString(), report.GetProperty("supportsColor").GetBoolean(),
            report.GetProperty("supportsWhitepoint").GetBoolean(), report.GetProperty("supportsSaturation").GetBoolean(),
            report.GetProperty("supportsInvert").GetBoolean(), StringProperty(report, "displayMode"), StringProperty(report, "profileState"))
        : new(number, name, kelvinSource, enabled, "unknown", null, false, false, false, false, null, null);

    private static string? StringProperty(JsonElement source, string key) =>
        source.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
