using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;
using Redlight.Client;
using Redlight.Engine;
using Redlight.Host;
using Redlight.Output;
using Redlight.Services;

internal static class DesktopStatusTests
{
    internal static async Task RunAsync(CancellationToken token)
    {
        CheckStatusWireContract();
        CheckAppCandidates();
        await CheckBoundedDiagnostics(token);

        var root = Directory.CreateTempSubdirectory("Redlight.DesktopStatusTests-");
        try
        {
            using var engine = new ProductEngine(root.FullName, new TestOutput());
            engine.SetDisplays([new("monitor", "Test Display", true)]);
            var binding = new HotkeyBinding(DesktopAction.Toggle, HotkeyModifiers.Control, 82);
            var reports = new[]
            {
                new DisplayOutputReport("monitor", "partial", "Win32 layered overlay", true, true, false, false,
                    "Per-display inversion and saturation are unavailable.", "hdr", "unsupported")
            };
            var name = "RL.status." + Guid.NewGuid().ToString("N")[..10];
            var afterQuit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            var server = new PipeServer(name, bytes =>
            {
                using var document = JsonDocument.Parse(bytes);
                var request = document.RootElement;
                bool quitting = request.GetProperty("command").GetProperty("command").GetString() == "quit";
                byte[] payload = DesktopStatusResponse.Encode(engine.Execute(request),
                    quitting ? [] : [binding], [new(binding, "Reserved chord")], reports,
                    new(PreferSdrGamma: true), "Tray unavailable", "Shortcut settings unavailable",
                    "Output settings unavailable", new("available", "2.0.0", "2.1.0", null, "Update available",
                        false, false, "Portable build", false, null));
                return new(payload, quitting ? () => afterQuit.TrySetResult() : null);
            });
            var listening = server.RunAsync(stop.Token);
            try
            {
                await Exchange("status", expectedShortcuts: 1);
                await Exchange("quit", expectedShortcuts: 0);
                await afterQuit.Task.WaitAsync(token);
            }
            finally
            {
                stop.Cancel();
                await listening.WaitAsync(token);
            }

            async Task Exchange(string command, int expectedShortcuts)
            {
                using var connection = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
                await connection.ConnectAsync(token);
                await PipeProtocol.WriteAsync(connection, JsonSerializer.SerializeToUtf8Bytes(
                    new { v = PipeProtocol.Version, command = new { command } }), token);
                using var document = JsonDocument.Parse(await PipeProtocol.ReadAsync(connection, token));
                var reply = document.RootElement;
                Require(reply.GetProperty("v").GetInt32() == PipeProtocol.Version && reply.GetProperty("ok").GetBoolean(),
                    $"Invalid {command} envelope");
                var status = reply.GetProperty("status");
                var updates = status.GetProperty("updates");
                Require(updates.GetProperty("availableVersion").GetString() == "2.1.0" &&
                    !updates.GetProperty("canInstallOnQuit").GetBoolean(), "Update state was lost");
                var shortcuts = status.GetProperty("hotkeys");
                Require(shortcuts.GetArrayLength() == expectedShortcuts, "Shortcut array was lost");
                if (expectedShortcuts != 0)
                    Require(shortcuts[0].GetProperty("action").GetString() == "Toggle", "Shortcut enum wire shape changed");
                var failure = status.GetProperty("hotkeyFailures")[0];
                Require(failure.GetProperty("binding").GetProperty("virtualKey").GetInt32() == 82
                    && failure.GetProperty("reason").GetString() == "Reserved chord", "Shortcut failure was lost");
                var report = status.GetProperty("outputReports")[0];
                Require(report.GetProperty("key").GetString() == "monitor" &&
                    report.GetProperty("state").GetString() == "partial" &&
                    report.GetProperty("displayMode").GetString() == "hdr" &&
                    report.GetProperty("profileState").GetString() == "unsupported" &&
                    report.GetProperty("detail").GetString() == reports[0].Detail, "Display output report was lost");
                Require(status.GetProperty("outputPreferences").GetProperty("preferSdrGamma").GetBoolean() &&
                    status.GetProperty("trayError").GetString() == "Tray unavailable" &&
                    status.GetProperty("hotkeyError").GetString() == "Shortcut settings unavailable" &&
                    status.GetProperty("outputPreferenceError").GetString() == "Output settings unavailable",
                    "Host output preferences or diagnostics were lost");
                Require(!afterQuit.Task.IsCompleted, "Quit ran before the client acknowledged the response");
                await connection.WriteAsync(new byte[1], token);
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static void CheckStatusWireContract()
    {
        var snapshot = new ProductStatus
        {
            StatusLine = "Warm · 夜",
            PausedUntil = DateTimeOffset.UnixEpoch,
            AppRules = [new("app", "App", JsonSerializer.SerializeToElement(new { pause = new { } }))]
        };
        var binding = new HotkeyBinding(DesktopAction.Toggle, HotkeyModifiers.Control | HotkeyModifiers.Alt, 82);
        var reply = new CommandReply(true, snapshot);
        var baseline = JsonSerializer.SerializeToNode(reply, CommandReply.JsonOptions)!.AsObject();
        var status = baseline["status"]!.AsObject();
        status["hostProcessId"] = Environment.ProcessId;
        status["hotkeys"] = JsonSerializer.SerializeToNode(new[] { binding }, DesktopStatusResponse.ShortcutJsonOptions);
        status["hotkeyFailures"] = new JsonArray();
        status["outputReports"] = new JsonArray();
        status["outputPreferences"] = JsonSerializer.SerializeToNode(new OutputPreferences(), CommandReply.JsonOptions);
        var encoded = DesktopStatusResponse.Encode(reply, [binding], [], [], new());
        Require(JsonNode.DeepEquals(baseline, JsonNode.Parse(encoded)), "Host status changed the v9 wire contract.");

        var error = new CommandReply(false, Error: new("invalidInput", "Invalid command"));
        Require(DesktopStatusResponse.Encode(error, [], [], [], new()).AsSpan().SequenceEqual(
            JsonSerializer.SerializeToUtf8Bytes(error, CommandReply.JsonOptions)), "Error added a status payload.");
    }

    private static void CheckAppCandidates()
    {
        var payload = DesktopStatusResponse.EncodeAppCandidates(
        [
            new("one.exe", "A10"),
            new("two.exe", "A2"),
            new("ONE.EXE", "Duplicate"),
            new("", "Invalid"),
            new("pkg_family", "Packaged") { ExecutablePath = @"C:\Apps\Recent.exe" },
            new("zero.exe", "Z")
        ], "PKG_FAMILY");
        using var reply = JsonDocument.Parse(payload);
        var envelope = reply.RootElement;
        Require(envelope.GetProperty("v").GetInt32() == PipeProtocol.Version && envelope.GetProperty("ok").GetBoolean(),
            "App candidates reply lost its envelope");
        var candidates = envelope.GetProperty("candidates");
        Require(candidates.EnumerateArray().Select(app => app.GetProperty("bundleID").GetString())
            .SequenceEqual(["pkg_family", "two.exe", "one.exe", "zero.exe"]), "App candidates are not recent-first and deduplicated");
        Require(candidates[0].GetProperty("executablePath").GetString() == @"C:\Apps\Recent.exe",
            "Packaged app candidate lost its executable path");
        var longValue = new string('界', 1000);
        var large = DesktopStatusResponse.EncodeAppCandidates(Enumerable.Range(0, 64)
            .Select(index => new ForegroundApp(longValue + index, longValue) { ExecutablePath = longValue }), null);
        Require(large.Length < PipeProtocol.MaximumFrameBytes, "App candidate inventory exceeded its IPC frame");
    }

    private static async Task CheckBoundedDiagnostics(CancellationToken token)
    {
        var longText = new string('界', 4096);
        const string privateMarker = "private-user-data";
        var snapshot = new ProductStatus
        {
            Version = "2.0.0", On = true, Latitude = 12, Longitude = 34,
            PausedUntil = DateTimeOffset.UnixEpoch, Peeking = true, StatusLine = privateMarker,
            SettingsError = privateMarker, Learning = new(true, 1, [privateMarker], 1, 1, 0),
            AppRules = Enumerable.Range(0, 1000)
                .Select(index => new AppStatus(privateMarker + index, privateMarker + new string('a', 512),
                    JsonSerializer.SerializeToElement(new { pause = new { } }))).ToArray(),
            Displays = Enumerable.Range(1, 70).Select(number => new DisplayStatus(
                privateMarker + number, number, longText, true, false, null, null, null)
                { KelvinSource = longText }).ToArray(),
        };
        var reports = Enumerable.Range(1, 140).Select(number => new DisplayOutputReport(
            privateMarker + number, number == 1 ? "partial" : longText, longText,
            true, true, false, false, privateMarker, "hdr", "unsupported")).ToArray();
        Require(DesktopStatusResponse.Encode(new(true, snapshot), [], [], [], new()).Length > PipeProtocol.MaximumFrameBytes,
            "The oversized profile fixture did not exceed the normal status frame limit.");
        byte[] payload = DesktopStatusResponse.EncodeDiagnostics(snapshot, reports, true, true, false, false);
        using var frame = new MemoryStream();
        await PipeProtocol.WriteAsync(frame, payload, token);
        frame.Position = 0;
        byte[] result = await PipeProtocol.ReadAsync(frame, token);
        using var document = JsonDocument.Parse(result);
        Require(!document.RootElement.GetRawText().Contains(privateMarker, StringComparison.Ordinal),
            "Diagnostics transmitted private metadata or output device paths.");
        var status = document.RootElement.GetProperty("status");
        Require(status.GetProperty("displays").GetArrayLength() == 64 &&
            status.GetProperty("outputReports").GetArrayLength() == 128 &&
            status.GetProperty("paused").GetBoolean() && status.GetProperty("peeking").GetBoolean(),
            "Diagnostics lost bounded display data or current state.");
        Require(status.GetProperty("issues").EnumerateArray().Select(issue => issue.GetString()).SequenceEqual(
            ["settingsError", "trayError", "hotkeyFailures", "truncatedOutputs"]),
            "Diagnostics lost an issue indicator.");
        var output = status.GetProperty("outputReports")[0];
        Require(output.GetProperty("number").GetInt32() == 1 && output.GetProperty("state").GetString() == "partial" &&
            output.GetProperty("displayMode").GetString() == "hdr" &&
            output.GetProperty("profileState").GetString() == "unsupported" &&
            output.GetProperty("supportsColor").GetBoolean(), "Diagnostics lost the display association or capability.");
        Require(status.EnumerateObject().Select(property => property.Name).SequenceEqual(
            ["running", "version", "on", "paused", "peeking", "issues", "displays", "outputReports"]),
            "Diagnostics status transmitted unrelated fields.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class TestOutput : IDisplayOutput
    {
        public void Apply(IReadOnlyList<DisplayEffect> displays) { }
        public void Dispose() { }
    }
}
