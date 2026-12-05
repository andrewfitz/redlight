namespace RedlightShell;

internal static class InputWriteQueue
{
    internal static void SetPreview(this OrderedDictionary<string, object> pending, string key, object command, bool clearing)
    {
        if (clearing)
            pending.Remove(key);
        pending[key] = command;
    }
}
