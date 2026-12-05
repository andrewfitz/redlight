using System.Runtime.InteropServices;
using System.Text;

namespace Redlight.Colorimetry;

/// <summary>Caches per-display scales, including unsupported profiles, until their inputs change.</summary>
public sealed class DisplayColorProfiles
{
    private const int MaximumProfileBytes = 16 * 1024 * 1024;
    private readonly object gate = new();
    private readonly Dictionary<string, CachedScale> cache = new(StringComparer.OrdinalIgnoreCase);

    public KelvinScale? Get(string gdiDeviceName, DisplayChromaticities? dxgi = null)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(gdiDeviceName))
            return dxgi is null ? null : KelvinScale.FromChromaticities(dxgi);

        lock (gate)
            return ReadScale(gdiDeviceName, DxgiDisplay.Find(gdiDeviceName), dxgi);
    }

    /// <summary>Looks up scales from one DXGI inventory snapshot for a set of display sources.</summary>
    public IReadOnlyDictionary<string, KelvinScale?> GetForDisplays(IEnumerable<string> gdiDeviceNames)
    {
        ArgumentNullException.ThrowIfNull(gdiDeviceNames);
        var devices = gdiDeviceNames.Where(name => !string.IsNullOrWhiteSpace(name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var scales = new Dictionary<string, KelvinScale?>(devices.Count, StringComparer.OrdinalIgnoreCase);
        if (!OperatingSystem.IsWindows() || devices.Count == 0)
            return scales;

        lock (gate)
        {
            var outputs = DxgiDisplay.ReadOutputs(devices);
            foreach (string device in devices)
            {
                DxgiDisplay.Description? output = outputs.TryGetValue(device, out var physical) ? physical : null;
                scales.Add(device, ReadScale(device, output));
            }
        }
        return scales;
    }

    private KelvinScale? ReadScale(string gdiDeviceName, DxgiDisplay.Description? output,
        DisplayChromaticities? dxgi = null)
    {
        if (output is { Sdr: false })
        {
            cache.Remove(gdiDeviceName);
            return null;
        }

        // DXGI can return synthetic sRGB primaries for missing or invalid EDID.
        // There is no flag to distinguish those from identical measured primaries.
        dxgi ??= output is { } available && !available.Colors.IsDefaultSrgb() ? available.Colors : null;
        var profile = FindProfile(gdiDeviceName);
        if (cache.TryGetValue(gdiDeviceName, out var cached) && cached.Profile == profile && cached.Dxgi == dxgi)
            return cached.Scale;

        var scale = profile is null ? null : ReadProfile(profile);
        if (scale is null && dxgi is not null)
            scale = KelvinScale.FromChromaticities(dxgi);
        cache[gdiDeviceName] = new(profile, dxgi, scale);
        return scale;
    }

    /// <summary>Observes Windows color-profile association changes. The callback runs off the UI thread.</summary>
    public IDisposable? WatchChanges(Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return OperatingSystem.IsWindows() ? ProfileAssociationWatcher.Start(callback) : null;
    }

    public void Invalidate()
    {
        lock (gate)
            cache.Clear();
    }

    private static ProfileFile? FindProfile(string gdiDeviceName)
    {
        var dc = CreateDC("DISPLAY", gdiDeviceName, null, 0);
        if (dc == 0)
            return null;
        try
        {
            var size = 260u;
            var path = new StringBuilder((int)size);
            if (!GetICMProfile(dc, ref size, path))
            {
                if (size is <= 260 or > 32768)
                    return null;
                path = new((int)size);
                if (!GetICMProfile(dc, ref size, path))
                    return null;
            }

            var profilePath = path.ToString();
            if (!Path.IsPathFullyQualified(profilePath) ||
                string.Equals(Path.GetFileName(profilePath), "sRGB Color Space Profile.icm", StringComparison.OrdinalIgnoreCase))
                return null;

            var info = new FileInfo(profilePath);
            return info.Exists && info.Length is >= 132 and <= MaximumProfileBytes
                ? new(info.FullName, info.Length, info.LastWriteTimeUtc)
                : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
        finally
        {
            DeleteDC(dc);
        }
    }

    private static KelvinScale? ReadProfile(ProfileFile profile)
    {
        try
        {
            using var stream = File.OpenRead(profile.Path);
            if (stream.Length != profile.Size)
                return null;
            var bytes = new byte[profile.Size];
            stream.ReadExactly(bytes);
            return KelvinScale.FromIcc(bytes);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private sealed record ProfileFile(string Path, long Size, DateTime LastWriteUtc);
    private sealed record CachedScale(ProfileFile? Profile, DisplayChromaticities? Dxgi, KelvinScale? Scale);

    [DllImport("gdi32.dll", EntryPoint = "CreateDCW", CharSet = CharSet.Unicode)]
    private static extern nint CreateDC(string driver, string device, string? port, nint initData);
    [DllImport("gdi32.dll", EntryPoint = "GetICMProfileW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetICMProfile(nint dc, ref uint size, [Out] StringBuilder filename);
    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(nint dc);
}
