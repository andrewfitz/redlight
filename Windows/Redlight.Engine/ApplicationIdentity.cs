namespace Redlight.Engine;

/// <summary>Identity of an executable inside a versioned application install.</summary>
public static class ApplicationIdentity
{
    public static string StablePath(string path)
    {
        int executable = path.LastIndexOf('\\');
        if (executable <= 0)
            return path;

        int parent = path.LastIndexOf('\\', executable - 1);
        if (parent < 0)
            return path;

        var folder = path.AsSpan(parent + 1, executable - parent - 1);
        if (!folder.StartsWith("app-", StringComparison.OrdinalIgnoreCase))
            return path;
        var release = folder[4..];
        int suffix = release.IndexOfAny('-', '+');
        var version = suffix < 0 ? release : release[..suffix];
        // Squirrel installs each release in a sibling app-<version> folder.
        return Version.TryParse(version, out _) ? path[..(parent + 1)] + "app-*" + path[executable..] : path;
    }
}
