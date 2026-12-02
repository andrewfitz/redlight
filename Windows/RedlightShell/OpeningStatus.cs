using System.Text.Json;

namespace RedlightShell;

internal sealed class OpeningStatus
{
    private bool startupRequested;

    internal async Task<JsonElement> ReadAsync(Func<bool, CancellationToken, Task<JsonElement>> read,
        Action<TimeoutException> retrying, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Reopening a panel that was hidden during startup must join its previous launch.
        if (startupRequested) return await read(false, token);
        startupRequested = true;
        try { return await read(true, token); }
        catch (TimeoutException timeout)
        {
            token.ThrowIfCancellationRequested();
            retrying(timeout);
            return await read(false, token);
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            // A later user-initiated opening may try again after a definite failure.
            startupRequested = false;
            throw;
        }
    }
}
