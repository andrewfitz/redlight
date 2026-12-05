using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Redlight.Updates;

internal static class CliUpdates
{
    public static async Task<int> RunAsync(bool open, bool json)
    {
        using var checker = new ReleaseChecker();
        var result = await checker.CheckAsync().ConfigureAwait(false);
        bool opened = false;
        string? error = null;
        if (open && result.Status == UpdateStatus.Available)
        {
            try
            {
                ReleaseChecker.OpenReleasePage(result);
                opened = true;
            }
            catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
            {
                error = "Could not open the Redlight release page in the default browser.";
            }
        }

        if (error is not null)
            throw new IOException(error);
        if (result.Status is UpdateStatus.Failed or UpdateStatus.UnsupportedBuild)
            throw new IOException(result.Message);

        if (json)
        {
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
            Console.WriteLine(JsonSerializer.Serialize(new { result.Status, result.CurrentVersion,
                result.AvailableVersion, result.ReleasePage, result.Message, opened, error = (string?)null }, options));
        }
        else
        {
            Console.WriteLine(result.Message);
            if (result.ReleasePage is not null)
                Console.WriteLine(result.ReleasePage);
        }

        return 0;
    }
}
