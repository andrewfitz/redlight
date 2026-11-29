using System.IO.Pipes;
using System.Text.Json;

namespace Redlight.Client;

public sealed class PipeServer(string pipeName, Func<ReadOnlyMemory<byte>, PipeResponse> reply)
{
    private const int Workers = 4;
    private static readonly TimeSpan FrameTimeout = TimeSpan.FromSeconds(3);

    public async Task RunAsync(CancellationToken stoppingToken)
    {
        using var workersStopping = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var listeners = new List<NamedPipeServerStream>(Workers);
        try
        {
            // Establish all listeners before serving so a create failure immediately reaches the host.
            for (var worker = 0; worker < Workers && !stoppingToken.IsCancellationRequested; worker++)
                listeners.Add(OperatingSystem.IsWindows()
                    ? WindowsPipeAccess.Listen(pipeName, Workers, firstInstance: worker == 0)
                    : new NamedPipeServerStream(pipeName, PipeDirection.InOut, Workers,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly));
            var workers = listeners.Select(pipe => ServeAsync(pipe, workersStopping.Token)).ToArray();
            if (workers.Length == 0)
                return;
            try
            {
                await Task.WhenAny(workers).ConfigureAwait(false);
            }
            finally
            {
                workersStopping.Cancel();
                await Task.WhenAll(workers).ConfigureAwait(false);
            }
        }
        finally
        {
            foreach (var listener in listeners)
                listener.Dispose();
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await pipe.WaitForConnectionAsync(stoppingToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (IOException error) when (OperatingSystem.IsWindows() && WindowsPipeAccess.ResetAbortedConnection(pipe, error))
            {
                // The client disconnected before the accept completed.
                continue;
            }
            try
            {
                if (OperatingSystem.IsWindows() && !WindowsPipeAccess.IsCurrentClientSession(pipe))
                    continue;
                PipeResponse response;
                try
                {
                    using var reading = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    reading.CancelAfter(FrameTimeout);
                    var request = await PipeProtocol.ReadAsync(pipe, reading.Token).ConfigureAwait(false);
                    response = reply(request);
                }
                catch (InvalidDataException error)
                {
                    response = new(Diagnostic("invalidInput", error.Message));
                }

                try
                {
                    using var writing = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    writing.CancelAfter(FrameTimeout);
                    var payload = response.Payload.Length <= PipeProtocol.MaximumFrameBytes
                        ? response.Payload
                        : Diagnostic("system", "Command reply exceeds 256 KiB.");
                    await PipeProtocol.WriteAsync(pipe, payload, writing.Token).ConfigureAwait(false);
                    // Ack before disconnecting keeps the reply available on Windows even
                    // when the command stops the host.
                    var acknowledgement = new byte[1];
                    await pipe.ReadExactlyAsync(acknowledgement, writing.Token).ConfigureAwait(false);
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
                // Host stopped, or the client did not complete a frame in time.
            }
            finally
            {
                pipe.Disconnect();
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
