using System.IO.Pipes;
using System.Text.Json;
using Redlight.Client;
using Redlight.Engine;
using Redlight.Host;
using Redlight.Output;
using Redlight.Services;

internal static class DesktopStatusTests
{
    internal static async Task RunAsync(CancellationToken token)
    {
        var root = Directory.CreateTempSubdirectory("Redlight.DesktopStatusTests-");
        try
        {
            using var engine = new ProductEngine(root.FullName, new TestOutput());
            engine.SetDisplays([new("monitor", "Test Display", true)]);
            var binding = new HotkeyBinding(DesktopAction.Toggle, HotkeyModifiers.Control, 82);
            var reports = new[]
            {
                new DisplayOutputReport("monitor", "partial", "Win32 layered overlay", true, true, false, false,
                    "Per-display inversion and saturation are unavailable.")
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
                    "Output settings unavailable");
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
