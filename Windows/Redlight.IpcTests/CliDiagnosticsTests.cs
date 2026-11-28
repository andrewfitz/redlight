using System.Runtime.InteropServices;
using System.Text.Json;
using Redlight.Cli;
using Redlight.Client;

internal static class CliDiagnosticsTests
{
    internal static async Task RunAsync()
    {
        var reply = JsonSerializer.SerializeToElement(new
        {
            v = PipeProtocol.Version,
            ok = true,
            status = new
            {
                running = true, version = "2.0.0", on = false, peeking = false,
                displays = new[] { new { key = "private-display-path", number = 1, name = "Display model", enabled = false } },
                outputReports = new[]
                {
                    new { key = "private-display-path", state = "inactive", backend = "overlay",
                        supportsColor = true, supportsWhitepoint = true, supportsSaturation = false, supportsInvert = false },
                    new { key = "private-stale-path", state = "error", backend = "gamma",
                        supportsColor = true, supportsWhitepoint = true, supportsSaturation = false, supportsInvert = false }
                },
                latitude = 12.345, currentApp = "private-app", settingsError = "/Users/private/settings"
            }
        });
        var host = await CliDiagnostics.ReadHostAsync(new StubClient(() => reply));
        Require(host.Running && host.StatusCheck.Passed && host.Protocol == PipeProtocol.Version, "A healthy host reply was rejected.");
        Require(host.Outputs is [{ Number: 1, State: "inactive", Color: true }, { Number: null, State: "error" }],
            "Output capabilities or a detached output report were lost.");
        var report = JsonSerializer.Serialize(host);
        Require(!report.Contains("private", StringComparison.Ordinal) && !report.Contains("12.345", StringComparison.Ordinal),
            "Diagnostics included private host status fields.");

        host = await CliDiagnostics.ReadHostAsync(new StubClient(() => throw new HostUnavailableException()));
        Require(!host.Running && !host.StatusCheck.Passed && host.StatusCheck.Detail.Contains("stopped"), "A stopped host passed.");

        var mismatch = JsonSerializer.SerializeToElement(new { v = PipeProtocol.Version - 1, ok = true });
        host = await CliDiagnostics.ReadHostAsync(new StubClient(() => mismatch));
        Require(!host.StatusCheck.Passed && host.StatusCheck.Detail.Contains("protocol"), "An incompatible protocol passed.");

        var malformed = JsonSerializer.SerializeToElement(new { v = PipeProtocol.Version, ok = true, status = new { running = true } });
        host = await CliDiagnostics.ReadHostAsync(new StubClient(() => malformed));
        Require(!host.StatusCheck.Passed && host.StatusCheck.Detail.Contains("malformed"), "A malformed status passed.");

        var directory = Directory.CreateTempSubdirectory("Redlight.DiagnosticsTests.");
        try
        {
            File.WriteAllText(Path.Combine(directory.FullName, "redlight.exe"), "bad executable");
            var files = CliDiagnostics.PackageChecks(directory.FullName, Architecture.Arm64);
            Require(files.All(file => !file.Passed) && files.Single(file => file.Id == "redlight.exe").Detail.Contains("Windows executable image")
                && files.Single(file => file.Id == "swiftCore.dll").Detail.Contains("missing"),
                "Missing and corrupt package files did not fail with useful details.");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class StubClient(Func<JsonElement> reply) : IProductClient
    {
        public Task<JsonElement> SendAsync(object command, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Diagnostics tried to use the host-starting overload.");

        public Task<JsonElement> SendAsync(object command, bool startIfMissing, CancellationToken cancellationToken = default)
        {
            if (startIfMissing || JsonSerializer.Serialize(command) != """{"command":"diagnostics"}""")
                throw new InvalidOperationException("Diagnostics tried to send a command that could change display state.");
            return Task.FromResult(reply());
        }
    }
}
