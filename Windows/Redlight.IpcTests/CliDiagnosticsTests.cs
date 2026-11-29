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
                running = true, version = "2.0.0", on = false, paused = false, peeking = false,
                displays = new[] { new { number = 1, name = "Display model", enabled = false } },
                outputReports = new[]
                {
                    new { number = (int?)1, state = "inactive", backend = "overlay", displayMode = "hdr", profileState = (string?)"missing",
                        supportsColor = true, supportsWhitepoint = true, supportsSaturation = false, supportsInvert = false },
                    new { number = (int?)null, state = "error", backend = "gamma", displayMode = "unknown", profileState = (string?)null,
                        supportsColor = true, supportsWhitepoint = true, supportsSaturation = false, supportsInvert = false }
                },
                issues = new[] { "settingsError" }
            }
        });
        var host = await CliDiagnostics.ReadHostAsync(new StubClient(() => reply));
        Require(host.Running && host.StatusCheck.Passed && host.Protocol == PipeProtocol.Version, "A healthy host reply was rejected.");
        Require(host.Outputs is
            [{ Number: 1, State: "inactive", Color: true, DisplayMode: "hdr", ProfileState: "missing" },
             { Number: null, State: "error", ProfileState: null }],
            "Output capabilities or a detached output report were lost.");
        Require(host.Issues.SequenceEqual(["settingsError"]), "Diagnostics lost the settings error indicator.");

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
