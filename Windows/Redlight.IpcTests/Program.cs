using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Redlight.Cli;
using Redlight.Client;

DesktopPreferenceTests.Run();

CheckCommand(["preset", "late"], """{"preset":{"_0":"deep-red"}}""");
CheckCommand(["color", "down", "1.5", "--json"], """{"step":{"_0":"color","_1":-1.5}}""");
CheckCommand(["pause", "until", "sunrise"], """{"pauseFor":{"_0":{"untilSunrise":{}}}}""");
CheckCommand(["display", "2", "invert", "toggle"],
    """{"invert":{"_0":{"number":{"_0":2}},"_1":"toggle"}}""");
CheckCommand(["apps", "set", "App.exe", "shift", "-5", "+15", "8"],
    """{"apps":{"_0":{"set":{"_0":"App.exe","_1":{"shift":{"color":-5,"whitepoint":15,"saturation":8}}}}}}""");
CheckCommand(["apps", "set", "sublime_text.exe", "colored"],
    """{"apps":{"_0":{"set":{"_0":"sublime_text.exe","_1":{"colored":{}}}}}}""");
CheckCommand(["adaptive", "wake", "07:30"], """{"wake":{"_0":{"at":{"hour":7,"minute":30}}}}""");
CheckCommand(["limits", "color", "1800k", "3000K"], """{"limitsKelvin":{"min":1800,"max":3000}}""");
CheckCommand(["peek", "renew"], """{"peek":{"_0":"renew"}}""");
CheckCommand(["quit", "--maintenance"], """{"maintenanceQuit":{}}""");
AssertThrows<ArgumentException>(() => CommandLine.Parse(["saturation", "NaN"]));
AssertThrows<ArgumentException>(() => CommandLine.Parse(["pause", "1441"]));
AssertThrows<ArgumentException>(() => CommandLine.Parse(["location", "180", "0"]));

using (var status = JsonDocument.Parse("""
    {"running":true,"locationSource":"manual","latitude":41.2,"longitude":-87.4,
     "effectiveLocation":{"latitude":41.2},"foregroundAppId":"Private.exe","foregroundProcessId":42,
     "hostProcessId":43,"activeApp":{"bundleID":"Private.exe"},"currentApp":{},"appRules":[{}],
     "statusLine":"Private.exe: pause"}
    """))
{
    using var output = new MemoryStream();
    using (var writer = new Utf8JsonWriter(output))
        CliStatus.WriteRedacted(writer, status.RootElement);
    using var redacted = JsonDocument.Parse(output.ToArray());
    using var expected = JsonDocument.Parse("""{"running":true,"locationSource":"manual"}""");
    Assert(JsonElement.DeepEquals(redacted.RootElement, expected.RootElement), "CLI status exposed private fields.");
}

await CliDiagnosticsTests.RunAsync();

using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
var token = deadline.Token;
using (var stream = new MemoryStream())
{
    var frame = new byte[PipeProtocol.MaximumFrameBytes];
    Random.Shared.NextBytes(frame);
    await PipeProtocol.WriteAsync(stream, frame, token);
    stream.Position = 0;
    var received = await PipeProtocol.ReadAsync(stream, token);
    Assert(frame.AsSpan().SequenceEqual(received), "Exact-limit frame changed.");
}

var pipeName = "RL." + Guid.NewGuid().ToString("N")[..12];
int count = 0;
var quitReplyReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
var pipeServer = new PipeServer(pipeName, request =>
{
    var text = Encoding.UTF8.GetString(request.Span);
    Interlocked.Increment(ref count);
    if (text == "slow")
        Thread.Sleep(TimeSpan.FromMilliseconds(3200));
    return new(request.ToArray(), text == "quit" ? () => quitReplyReceived.TrySetResult() : null);
});
var listening = pipeServer.RunAsync(stop.Token);

using (var stalled = await Connect())
{
    // A client that has sent part of its header must not block other sessions.
    await stalled.WriteAsync(new byte[] { 4 }, token);
    var responses = await Task.WhenAll(Enumerable.Range(0, 12).Select(index => Exchange($"request-{index}")));
    Assert(responses.SequenceEqual(Enumerable.Range(0, 12).Select(index => $"request-{index}")),
        "Concurrent command responses crossed client connections.");
}

using (var oversized = await Connect())
{
    var header = new byte[4];
    BinaryPrimitives.WriteInt32LittleEndian(header, PipeProtocol.MaximumFrameBytes + 1);
    await oversized.WriteAsync(header, token);
    using var reply = JsonDocument.Parse(await PipeProtocol.ReadAsync(oversized, token));
    Assert(reply.RootElement.GetProperty("v").GetInt32() == 9, "Invalid frame reply used the wrong protocol version.");
    Assert(reply.RootElement.GetProperty("error").GetProperty("code").GetString() == "invalidInput",
        "Oversized frame did not receive invalidInput.");
    await oversized.WriteAsync(new byte[] { 0 }, token);
}

Assert(await Exchange("slow") == "slow", "Handler execution consumed the reply deadline.");
Assert(await Exchange("quit") == "quit", "Quit payload was lost on close.");
await quitReplyReceived.Task.WaitAsync(token);
Assert(Volatile.Read(ref count) == 14, "Malformed or incomplete frames reached the command handler.");
stop.Cancel();
await listening.WaitAsync(token);
await DesktopStatusTests.RunAsync(token);

if (OperatingSystem.IsWindows())
{
    var occupiedName = "RL.Occupied." + Guid.NewGuid().ToString("N");
    using (var occupied = new NamedPipeServerStream(occupiedName, PipeDirection.InOut, 4,
        PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
    {
        var duplicate = new PipeServer(occupiedName, _ => throw new InvalidOperationException("Unexpected request."));
        try
        {
            await duplicate.RunAsync(token).WaitAsync(TimeSpan.FromSeconds(2), token);
            throw new InvalidOperationException("The command server joined an existing named pipe.");
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException) { }
    }

    string isolated = Path.Combine(Path.GetTempPath(), "Redlight.IpcTests." + Guid.NewGuid().ToString("N"));
    Environment.SetEnvironmentVariable(ProductProfile.DirectoryVariable, isolated);
    var client = new RedlightClient();
    var command = new { command = "status" };
    try
    {
        await client.SendAsync(command, startIfMissing: false, token);
        throw new InvalidOperationException("A missing pipe unexpectedly returned a reply.");
    }
    catch (HostUnavailableException)
    {
    }

    using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
    int unexpectedCommands = 0;
    var endpoint = new PipeServer(ProductProfile.PipeName, _ =>
    {
        Interlocked.Increment(ref unexpectedCommands);
        return new(Encoding.UTF8.GetBytes("""{"v":9,"ok":true,"status":{"running":true}}"""));
    });
    var serving = endpoint.RunAsync(cancel.Token);
    try
    {
        try
        {
            await client.SendAsync(command, startIfMissing: false, token);
            throw new InvalidOperationException("The product client accepted a pipe from an unrelated executable.");
        }
        catch (UnauthorizedAccessException)
        {
        }
        Assert(Volatile.Read(ref unexpectedCommands) == 0, "The product client sent data before validating the host image.");
    }
    finally
    {
        cancel.Cancel();
        await serving.WaitAsync(token);
        Environment.SetEnvironmentVariable(ProductProfile.DirectoryVariable, null);
    }
}
Console.WriteLine("Redlight CLI wire shapes and bounded IPC passed.");

async Task<NamedPipeClientStream> Connect()
{
    var options = OperatingSystem.IsWindows() ? PipeOptions.Asynchronous :
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
    var connection = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
        options);
    await connection.ConnectAsync(token);
    if (OperatingSystem.IsWindows())
    {
        using var identity = WindowsIdentity.GetCurrent();
        var owner = connection.GetAccessControl().GetOwner(typeof(SecurityIdentifier));
        Assert(identity.User?.Equals(owner) == true, $"Pipe owner {owner} did not match account SID {identity.User}.");
    }
    return connection;
}

async Task<string> Exchange(string command)
{
    using var connection = await Connect();
    await PipeProtocol.WriteAsync(connection, Encoding.UTF8.GetBytes(command), token);
    var reply = Encoding.UTF8.GetString(await PipeProtocol.ReadAsync(connection, token));
    await connection.WriteAsync(new byte[] { 0 }, token);
    return reply;
}

static void CheckCommand(string[] args, string expected)
{
    var (_, command) = CommandLine.Parse(args);
    using var document = JsonDocument.Parse(expected);
    var actual = JsonSerializer.SerializeToElement(command, PipeProtocol.JsonOptions);
    Assert(JsonElement.DeepEquals(actual, document.RootElement), $"Unexpected wire command {actual}.");
}

static void Assert(bool passed, string message)
{
    if (!passed)
        throw new InvalidOperationException(message);
}

static void AssertThrows<T>(Action evaluate) where T : Exception
{
    try { evaluate(); }
    catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}
