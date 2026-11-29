using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;
using Redlight.Engine;

namespace Redlight.Automation;

public sealed class SwiftAutoCalculator : ILearnedAutoCalculator, ISolarTimelinePredictor, IDisposable
{
    private readonly AutomationHandle context;
    private readonly object gate = new();
    private static readonly JsonSerializerOptions WireOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    // Local time is supplied as an IANA identifier because Windows and Swift may return
    // different identifiers for the same local zone.
    private readonly Func<TimeZoneInfo>? timeZone;

    // One Windows zone spans several countries. The user's region picks the zone's city
    // there, which is the coordinate Auto follows until a device or manual location is set.
    private readonly Func<string?> region;

    public SwiftAutoCalculator(Func<TimeZoneInfo>? timeZone = null, Func<string?>? region = null)
    {
        this.timeZone = timeZone;
        this.region = region ?? CurrentRegion;
        uint version = Native.Version();
        if (version != 1)
            throw new InvalidOperationException($"Unsupported Redlight automation ABI version {version}.");
        context = Native.Create();
        if (context.IsInvalid)
        {
            context.Dispose();
            throw new InvalidOperationException("Redlight automation did not create a calculation session.");
        }
    }

    public AutoSample Calculate(AutoInput input) =>
        Call("calculate", input).Sample ?? throw new InvalidOperationException("Missing solar sample.");

    public DateTimeOffset? NextSunrise(AutoInput input) => ResolveSunrise(input).Sunrise;

    public (DateTimeOffset? Sunrise, GeoCoordinate? Location) ResolveSunrise(AutoInput input)
    {
        var reply = Call("sunrise", input);
        return (reply.Sunrise is { } seconds ? DateTimeOffset.UnixEpoch.AddSeconds(seconds) : null, reply.Location);
    }

    public LearnedAutoResult EvaluateLearning(AutoInput input, string? state, LearningAction action) =>
        Call("learn", input, state, action).Learned ?? throw new InvalidOperationException("Missing learning result.");

    public SolarTimelinePrediction? PredictTimeline(AutoInput input, string? state, LearningAction context)
    {
        // Old ABI v1 libraries ignore the optional flag and return a plain calculate sample.
        var timeline = Call("calculate", input, state, context, timeline: true).Timeline;
        return timeline is null ? null : new SolarTimelinePrediction(timeline.Points.Select(point =>
            new SolarSampleStatus(DateTimeOffset.UnixEpoch.AddSeconds(point.EpochSeconds), point.Elevation, Whole(point.Color))
            {
                Whitepoint = Whole(point.Whitepoint),
            }).ToArray(), timeline.NextSunset is double time ? DateTimeOffset.UnixEpoch.AddSeconds(time) : null);
    }

    private static int Whole(double percent) => (int)Math.Round(percent, MidpointRounding.AwayFromZero);

    private unsafe WireReply Call(string operation, AutoInput input, string? state = null, LearningAction? action = null,
        bool? timeline = null)
    {
        string local = timeZone?.Invoke().Id ?? CurrentTimeZoneId();
        string zone = IanaZone(local, region());
        var request = new WireRequest(operation, new WireInput(
            (input.Now - DateTimeOffset.UnixEpoch).TotalSeconds, zone, input.Latitude, input.Longitude,
            input.Bedtime, input.Wake, input.Presets.Select(item =>
                new WirePreset(item.Name, item.Color, item.Whitepoint)).ToArray(), input.Limits),
            state, action, timeline);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(request, WireOptions);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(context.IsClosed, this);
            IntPtr response = Native.Call(context, bytes, bytes.Length, out int size);
            if (response == IntPtr.Zero)
                throw new InvalidOperationException("Redlight automation did not return a response.");
            try
            {
                if (size is <= 0 or > 4_194_304)
                    throw new InvalidOperationException("Redlight automation returned an invalid response size.");
                // The Swift buffer remains valid until Native.Free below.
                var output = new ReadOnlySpan<byte>(response.ToPointer(), size);
                var reply = JsonSerializer.Deserialize<WireReply>(output, WireOptions)
                    ?? throw new InvalidOperationException("Redlight automation returned an empty response.");
                if (reply.Error is { } error)
                    throw new InvalidOperationException($"Redlight automation could not calculate the target. {error}");
                return reply;
            }
            finally
            {
                Native.Free(response);
            }
        }
    }

    /// <summary>
    /// The IANA zone for a Windows zone in a two-letter region, such as Europe/Rome for
    /// "W. Europe Standard Time" in IT. Falls back to the Windows zone's default city.
    /// </summary>
    public static string IanaZone(string windowsZone, string? region)
    {
        if (!string.IsNullOrWhiteSpace(region)
            && TimeZoneInfo.TryConvertWindowsIdToIanaId(windowsZone, region, out var regional))
            return regional;
        return TimeZoneInfo.TryConvertWindowsIdToIanaId(windowsZone, out var iana) ? iana : windowsZone;
    }

    private static unsafe string? CurrentRegion()
    {
        if (OperatingSystem.IsWindows())
        {
            // Settings > Time & language > Country or region, independent of the display language.
            try
            {
                char* name = stackalloc char[16];
                int length = Native.GetUserDefaultGeoName(name, 16);
                if (length > 1)
                    return new string(name, 0, length - 1);
            }
            catch (EntryPointNotFoundException)
            {
            }
        }
        try { return System.Globalization.RegionInfo.CurrentRegion.TwoLetterISORegionName; }
        catch (ArgumentException) { return null; }
    }

    private static string CurrentTimeZoneId()
    {
        string cached = TimeZoneInfo.Local.Id;
        if (!OperatingSystem.IsWindows()
            || Native.GetDynamicTimeZoneInformation(out var zone) == uint.MaxValue
            || string.IsNullOrEmpty(zone.TimeZoneKeyName))
            return cached;

        // .NET caches the local zone until its cache is cleared. Keep wall-clock
        // scheduling and the solar arc on the new clock when a user travels.
        if (!string.Equals(cached, zone.TimeZoneKeyName, StringComparison.OrdinalIgnoreCase))
            TimeZoneInfo.ClearCachedData();
        return zone.TimeZoneKeyName;
    }

    public void Dispose()
    {
        lock (gate)
            context.Dispose();
    }

    private sealed record WireRequest(string Operation, WireInput Input, string? State, LearningAction? Action, bool? Timeline);
    private sealed record WireInput(double EpochSeconds, string TimeZone, double? Latitude, double? Longitude,
        string? Bedtime, string? Wake, IReadOnlyList<WirePreset> Presets, LimitStatus Limits);
    private sealed record WirePreset(string Name, int ColorPercent, int WhitepointPercent);
    private sealed record WireReply(AutoSample? Sample, double? Sunrise, LearnedAutoResult? Learned, string? Error,
        WireTimeline? Timeline, GeoCoordinate? Location);
    private sealed record WireTimeline(IReadOnlyList<WirePoint> Points, double? NextSunset);
    private readonly record struct WirePoint(double EpochSeconds, double Elevation, double Color, double Whitepoint);

    private sealed class AutomationHandle() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle()
        {
            Native.Destroy(handle);
            return true;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemTime
    {
        public ushort Year, Month, DayOfWeek, Day, Hour, Minute, Second, Milliseconds;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DynamicTimeZone
    {
        public int Bias;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string StandardName;
        public SystemTime StandardDate;
        public int StandardBias;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DaylightName;
        public SystemTime DaylightDate;
        public int DaylightBias;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string TimeZoneKeyName;
        public byte DynamicDaylightTimeDisabled;
    }

    private static class Native
    {
        private const string Library = "RedlightAutomation";

        [DllImport(Library, EntryPoint = "redlight_automation_abi_version", CallingConvention = CallingConvention.Cdecl)]
        internal static extern uint Version();

        [DllImport(Library, EntryPoint = "redlight_automation_create", CallingConvention = CallingConvention.Cdecl)]
        internal static extern AutomationHandle Create();

        [DllImport(Library, EntryPoint = "redlight_automation_destroy", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void Destroy(IntPtr context);

        [DllImport(Library, EntryPoint = "redlight_automation_call", CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr Call(AutomationHandle context, [In] byte[] bytes, int length, out int responseLength);

        [DllImport(Library, EntryPoint = "redlight_automation_free", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void Free(IntPtr response);

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        internal static extern uint GetDynamicTimeZoneInformation(out DynamicTimeZone timeZoneInformation);

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        internal static extern unsafe int GetUserDefaultGeoName(char* geoName, int geoNameCount);
    }
}
