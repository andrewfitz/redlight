using System.Text.Json;
using Redlight.Client;
using Redlight.Output;

namespace Redlight.Host;

internal sealed class OutputSettings(string directory)
{
    private const string Name = "output.json";

    public OutputPreferences Current { get; private set; } = new();
    public string? Error { get; private set; }

    public void Load()
    {
        var path = Path.Combine(directory, Name);
        try
        {
            if (File.Exists(path))
            {
                using var stream = File.OpenRead(path);
                if (stream.Length > 16 * 1024)
                    throw new InvalidDataException("Output settings exceed 16 KiB.");
                Current = JsonSerializer.Deserialize<OutputPreferences>(stream, PipeProtocol.JsonOptions) ?? new();
            }
            else
            {
                bool fresh = !File.Exists(Path.Combine(directory, "settings.json")) &&
                    !File.Exists(Path.Combine(directory, "hotkeys.json"));
                Current = new(Environment.GetEnvironmentVariable("REDLIGHT_WINDOWS_SDR_GAMMA") != "0",
                    Environment.GetEnvironmentVariable("REDLIGHT_WINDOWS_DESKTOP_TRANSFORM") != "0",
                    Environment.GetEnvironmentVariable("REDLIGHT_WINDOWS_MONITOR_COMPOSITOR") switch
                    {
                        "1" => true,
                        "0" => false,
                        _ => null
                    }, fresh && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041));
                if (Current.ExcludeCompositorFromCapture)
                {
                    // Record the first-launch choice before the engine creates its settings.
                    Directory.CreateDirectory(directory);
                    File.WriteAllBytes(path + ".new", JsonSerializer.SerializeToUtf8Bytes(Current, PipeProtocol.JsonOptions));
                    File.Move(path + ".new", path);
                }
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            Error = "Redlight could not load the display output settings. " + error.Message;
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0.15063")]
    public void Save(OutputPreferences next, WindowsDisplayOutput output)
    {
        if (next == Current)
            return;

        Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, Name);
        var temporary = target + ".new";
        File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(next, PipeProtocol.JsonOptions));
        // Keep the live backend and saved preferences consistent when reconfiguration
        // or replacing the file fails.
        try
        {
            output.Configure(next.PreferSdrGamma, next.AllowDesktopColorTransform, next.UseMonitorCompositor,
                next.ExcludeCompositorFromCapture);
            File.Move(temporary, target, overwrite: true);
            Current = next;
            Error = null;
        }
        catch
        {
            output.Configure(Current.PreferSdrGamma, Current.AllowDesktopColorTransform, Current.UseMonitorCompositor,
                Current.ExcludeCompositorFromCapture);
            throw;
        }
    }
}
