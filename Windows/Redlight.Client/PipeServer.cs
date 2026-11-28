using System.IO.Pipes;
using System.Text.Json;

namespace Redlight.Client;

public sealed class PipeServer(string pipeName, Func<ReadOnlyMemory<byte>, PipeResponse> reply)
{
    private const int Workers = 4;

    public Task RunAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(Enumerable.Range(0, Workers).Select(_ => ServeAsync(stoppingToken)));

    private async Task ServeAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            using var pipe = OperatingSystem.IsWindows()
                ? WindowsPipeAccess.Listen(pipeName, Workers)
                : new NamedPipeServerStream(pipeName, PipeDirection.InOut, Workers,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

            try
            {
                await pipe.WaitForConnectionAsync(stoppingToken).ConfigureAwait(false);
                if (OperatingSystem.IsWindows() && !WindowsPipeAccess.IsCurrentClientSession(pipe))
                    continue;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(3));
                PipeResponse response;
                try
                {
                    var request = await PipeProtocol.ReadAsync(pipe, deadline.Token).ConfigureAwait(false);
                    response = reply(request);
                }
                catch (InvalidDataException error)
                {
                    response = new(Diagnostic("invalidInput", error.Message));
                }

                try
                {
                    var payload = response.Payload.Length <= PipeProtocol.MaximumFrameBytes
                        ? response.Payload
                        : Diagnostic("system", "Command reply exceeds 256 KiB.");
                    await PipeProtocol.WriteAsync(pipe, payload, deadline.Token).ConfigureAwait(false);
                    // Ack before closing keeps the final reply available on Windows even
                    // when the command stops the whole host.
                    var acknowledgement = new byte[1];
                    await pipe.ReadExactlyAsync(acknowledgement, deadline.Token).ConfigureAwait(false);
                }
                finally
                {
                    response.AfterReply?.Invoke();
                }
            }
            catch (IOException)
            {
                // Client disconnected before completing its exchange.
            }
            catch (OperationCanceledException)
            {
                // Host stopped, or this connection exceeded its deadline.
            }
        }
    }

    public static byte[] Diagnostic(string code, string message) =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            v = PipeProtocol.Version,
            ok = false,
            error = new { code, message }
        }, PipeProtocol.JsonOptions);
}

public sealed record PipeResponse(byte[] Payload, Action? AfterReply = null);
