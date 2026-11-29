using System.Diagnostics;
using System.Globalization;

namespace Redlight.Host;

internal sealed class HostLog(string directory) : TraceListener
{
    private const int MaximumBytes = 256 * 1024;
    private readonly object gate = new();

    public static void Install(string directory) => Trace.Listeners.Add(new HostLog(directory));

    public override void TraceEvent(TraceEventCache? eventCache, string source, TraceEventType eventType, int id, string? message)
    {
        if (eventType is TraceEventType.Critical or TraceEventType.Error or TraceEventType.Warning)
            WriteLine($"{eventType}: {message}");
    }

    public override void TraceEvent(TraceEventCache? eventCache, string source, TraceEventType eventType, int id,
        string? format, params object?[]? args) =>
        TraceEvent(eventCache, source, eventType, id,
            args is { Length: > 0 } && format is not null ? string.Format(CultureInfo.InvariantCulture, format, args) : format);

    public override void Write(string? message) => WriteLine(message);

    public override void WriteLine(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return;

        lock (gate)
        {
            try
            {
                Directory.CreateDirectory(directory);
                var path = Path.Combine(directory, "host-error.log");
                if (new FileInfo(path) is { Exists: true, Length: >= MaximumBytes })
                    File.Move(path, path + ".1", overwrite: true);
                File.AppendAllText(path, $"{DateTimeOffset.UtcNow:O} {message}{Environment.NewLine}");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Logging must keep the refresh supervisor running even when the disk is unavailable.
            }
        }
    }
}
