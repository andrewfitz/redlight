using System.Text.Json;

namespace Redlight.Cli;

internal static class CliStatus
{
    internal static void WriteRedacted(Utf8JsonWriter writer, JsonElement status, bool includeAppRules = false)
    {
        bool hasActiveApp = status.TryGetProperty("activeApp", out var activeApp) && activeApp.ValueKind == JsonValueKind.Object;
        writer.WriteStartObject();
        foreach (var property in status.EnumerateObject())
        {
            if (property.Name is "latitude" or "longitude" or "effectiveLocation" or
                "foregroundAppId" or "foregroundProcessId" or "hostProcessId" or "activeApp" or "currentApp")
                continue;
            if (property.Name == "statusLine" && hasActiveApp)
                continue;
            if (property.Name == "appRules" && !includeAppRules)
                continue;
            property.WriteTo(writer);
        }
        writer.WriteEndObject();
    }
}
