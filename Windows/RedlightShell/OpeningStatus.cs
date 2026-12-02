using System.Text.Json;

namespace RedlightShell;

internal static class OpeningStatus
{
    internal static async Task<JsonElement> ReadAsync(Func<bool, CancellationToken, Task<JsonElement>> read,
        Action<TimeoutException> retrying, CancellationToken token)
    {
        try { return await read(true, token); }
        catch (TimeoutException timeout)
        {
            token.ThrowIfCancellationRequested();
            retrying(timeout);
            return await read(false, token);
        }
    }
}
