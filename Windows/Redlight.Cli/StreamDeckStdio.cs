using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Redlight.Client;

namespace Redlight.Cli;

internal static class ProductCommand
{
    public static async Task<JsonElement> SendAsync(RedlightClient client, string verb, object command)
    {
        if (verb == "toggle")
            return await client.SendWithStartupCommandAsync(command, CommandLine.Parse(["on"]).Command);
        if (verb == "status")
            return await client.ReadExistingStatusAsync();

        var reply = await client.SendAsync(command, startIfMissing: verb is not ("quit" or "off" or "pause" or "peek"));
        if (verb != "appsList" || !reply.GetProperty("ok").GetBoolean() ||
            !reply.GetProperty("status").TryGetProperty("appRulesTruncated", out var truncated) ||
            truncated.ValueKind != JsonValueKind.True)
            return reply;

        List<JsonElement> rules = [];
        int offset = 0;
        Guid? revision = null;
        while (true)
        {
            var page = await client.SendAsync(new { command = "appRulesPage", offset, revision }, startIfMissing: false);
            if (!page.GetProperty("ok").GetBoolean())
                return page;
            var status = page.GetProperty("status");
            revision = status.GetProperty("revision").GetGuid();
            rules.AddRange(status.GetProperty("appRules").EnumerateArray());
            var next = status.GetProperty("nextOffset");
            if (next.ValueKind == JsonValueKind.Null)
                break;
            int nextOffset = next.GetInt32();
            if (nextOffset <= offset)
                throw new InvalidDataException("Redlight returned an invalid app rule page.");
            offset = nextOffset;
        }

        var complete = JsonNode.Parse(reply.GetRawText())!.AsObject();
        var completeStatus = complete["status"]!.AsObject();
        completeStatus["appRules"] = JsonSerializer.SerializeToNode(rules);
        completeStatus.Remove("appRulesTruncated");
        return JsonSerializer.SerializeToElement(complete);
    }

}

internal static class StreamDeckStdio
{
    // One argument array per input line and one status or diagnostic envelope per output line.
    public static async Task<int> RunAsync(TextReader input, TextWriter output)
    {
        var client = new RedlightClient();
        while (await input.ReadLineAsync() is { } line)
        {
            string response;
            try
            {
                var args = JsonSerializer.Deserialize<string[]>(line);
                if (args is null || args.Any(value => value is null))
                    throw new ArgumentException("Expected an array of command arguments.");

                var (verb, command) = CommandLine.Parse(args);
                var reply = await ProductCommand.SendAsync(client, verb, command);
                if (reply.GetProperty("ok").GetBoolean())
                    response = Status(reply.GetProperty("status"), includeAppRules: verb == "appsList");
                else
                    response = Error(reply.GetProperty("error").GetProperty("code").GetString() == "invalidInput" ? 1 : 2, reply);
            }
            catch (HostUnavailableException)
            {
                response = JsonSerializer.Serialize(new { status = new { running = false } });
            }
            catch (ArgumentException error)
            {
                response = Error("invalidInput", error.Message, 1);
            }
            catch (JsonException)
            {
                response = Error("invalidInput", "Expected a JSON array of command arguments.", 1);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or TimeoutException or
                InvalidOperationException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                var code = error is TimeoutException or FileNotFoundException or HostDesktopInUseException ? "unreachable" : "system";
                response = Error(code, error.Message, 2);
            }

            await output.WriteLineAsync(response);
            await output.FlushAsync();
        }

        return 0;
    }

    private static string Status(JsonElement status, bool includeAppRules)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WritePropertyName("status");
        CliStatus.WriteRedacted(writer, status, includeAppRules);
        writer.WriteEndObject();
        writer.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static string Error(int exitCode, JsonElement diagnostic) =>
        JsonSerializer.Serialize(new { exitCode, diagnostic });

    private static string Error(string code, string message, int exitCode)
    {
        using var document = JsonDocument.Parse(PipeServer.Diagnostic(code, message));
        return Error(exitCode, document.RootElement);
    }
}
