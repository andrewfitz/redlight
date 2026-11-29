using System.Reflection;

namespace Redlight.Client;

public static class ProductVersion
{
    public static string Describe(Assembly assembly)
    {
        var buildVersion = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(buildVersion))
            return assembly.GetName().Version?.ToString(3) ?? "development";

        var parts = buildVersion.Split('+', 2);
        if (parts.Length == 1 || parts[1].Length == 0)
            return parts[0];

        return $"{parts[0]} ({parts[1][..Math.Min(12, parts[1].Length)]})";
    }
}
