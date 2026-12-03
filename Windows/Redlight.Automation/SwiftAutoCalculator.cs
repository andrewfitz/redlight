using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;
using Redlight.Engine;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace Redlight.Automation;

public sealed class SwiftAutoCalculator : ILearnedAutoCalculator, ISolarTimelinePredictor, IAutoTimeZoneSource, IDisposable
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
    private (string Id, int StandardOffsetSeconds, bool FixedOffset)? windowsZone;
    private long nextTimeZoneCheck;
    private string? nativeState;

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
        var (sunrise, location, _) = ResolveEnvironment(input);
        return (sunrise, location);
    }

    public (DateTimeOffset? Sunrise, GeoCoordinate? Location, double? Elevation) ResolveEnvironment(AutoInput input)
    {
        var reply = Call("sunrise", input);
        var sunrise = reply.Sunrise is { } seconds ? DateTimeOffset.UnixEpoch.AddSeconds(seconds) : (DateTimeOffset?)null;
        return (sunrise, reply.Location, reply.Elevation);
    }

    public GeoCoordinate? ResolveApproximateLocation(AutoInput input,
        (string Id, int StandardOffsetSeconds, bool FixedOffset) zone) =>
        Call("sunrise", input with { Latitude = null, Longitude = null }, zoneOverride: zone).Location;

    public LearnedAutoResult EvaluateLearning(AutoInput input, string? state, LearningAction action)
    {
        var result = Call("learn", input, state, action).Learned ?? throw new InvalidOperationException("Missing learning result.");
        return new(result.Sample, result.Limits, result.State ?? throw new InvalidOperationException("Missing learned state."),
            result.Learning, result.ColorOffset, result.WhitepointOffset, result.StateUnavailable, result.DayClosed);
    }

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
        bool? timeline = null, (string Id, int StandardOffsetSeconds, bool FixedOffset)? zoneOverride = null)
    {
        var local = zoneOverride ?? LocalTimeZone();
        string zone = IanaZone(local.Id, region());
        var wireInput = new WireInput((input.Now - DateTimeOffset.UnixEpoch).TotalSeconds, zone,
            local.FixedOffset ? local.StandardOffsetSeconds : null, input.Latitude, input.Longitude,
            input.Bedtime, input.Wake, input.Presets.Select(item =>
                new WirePreset(item.Name, item.Color, item.Whitepoint)).ToArray(), input.Limits);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(context.IsClosed, this);
            // Native ABI v1 historically required the full state every time. Reuse it
            // only when the library explicitly confirms it retained the previous reply.
            bool reuseState = state is not null && state == nativeState;
            var request = new WireRequest(operation, wireInput, reuseState ? null : state, action, timeline,
                reuseState ? true : null);
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(request, WireOptions);
            if (operation == "learn")
                nativeState = null;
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
                if (reply.Learned is { } learned)
                {
                    if (learned.StateUnchanged && reuseState)
                    {
                        learned = learned with { State = state };
                        reply = reply with { Learned = learned };
                    }
                    if (learned.UsesCachedState)
                        nativeState = learned.State;
                }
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

    public (string Id, int StandardOffsetSeconds, bool FixedOffset) LocalTimeZone()
    {
        if (timeZone != null || !OperatingSystem.IsWindows())
            return DescribeTimeZone(timeZone?.Invoke() ?? TimeZoneInfo.Local);

        lock (gate)
        {
            var now = Environment.TickCount64;
            if (windowsZone is { } previous && now < nextTimeZoneCheck)
                return previous;
            nextTimeZoneCheck = now + 1000;
            var current = TimeZoneInfo.Local;
            if (Native.GetDynamicTimeZoneInformation(out var native) == uint.MaxValue)
            {
                windowsZone = DescribeTimeZone(current);
                return windowsZone.Value;
            }

            var id = string.IsNullOrEmpty(native.TimeZoneKeyName) ? current.Id : native.TimeZoneKeyName;
            var fixedOffset = native.DynamicDaylightTimeDisabled != 0;
            var updated = (id, -(native.Bias + native.StandardBias) * 60, fixedOffset);
            // Clear .NET's cached wall clock after a move or a change in Windows DST policy.
            if (!string.Equals(current.Id, id, StringComparison.OrdinalIgnoreCase)
                || (windowsZone is { } prior && prior != updated)
                || (windowsZone is null && fixedOffset && current.SupportsDaylightSavingTime))
                TimeZoneInfo.ClearCachedData();
            windowsZone = updated;
            return updated;
        }
    }

    private static (string Id, int StandardOffsetSeconds, bool FixedOffset) DescribeTimeZone(TimeZoneInfo zone) =>
        (zone.Id, (int)zone.BaseUtcOffset.TotalSeconds, !zone.SupportsDaylightSavingTime);

    public void Dispose()
    {
        lock (gate)
            context.Dispose();
    }

    private sealed record WireRequest(string Operation, WireInput Input, string? State, LearningAction? Action, bool? Timeline, bool? ReuseState);
    private sealed record WireInput(double EpochSeconds, string TimeZone, int? FixedOffsetSeconds, double? Latitude, double? Longitude,
        string? Bedtime, string? Wake, IReadOnlyList<WirePreset> Presets, LimitStatus Limits);
    private sealed record WirePreset(string Name, int ColorPercent, int WhitepointPercent);
    private sealed record WireReply(AutoSample? Sample, double? Sunrise, WireLearned? Learned, string? Error,
        WireTimeline? Timeline, GeoCoordinate? Location, double? Elevation);
    private sealed record WireLearned(AutoSample Sample, LimitStatus Limits, string? State, LearningStatus Learning,
        double ColorOffset, double WhitepointOffset, bool StateUnavailable, bool DayClosed, bool UsesCachedState, bool StateUnchanged);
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

        // The installer stages the Swift runtime DLLs beside the automation library.
        private const DllImportSearchPath SwiftSearchPaths = DllImportSearchPath.AssemblyDirectory
            | DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.System32;

        [DefaultDllImportSearchPaths(SwiftSearchPaths)]
        [DllImport(Library, EntryPoint = "redlight_automation_abi_version", CallingConvention = CallingConvention.Cdecl)]
        internal static extern uint Version();

        [DefaultDllImportSearchPaths(SwiftSearchPaths)]
        [DllImport(Library, EntryPoint = "redlight_automation_create", CallingConvention = CallingConvention.Cdecl)]
        internal static extern AutomationHandle Create();

        [DefaultDllImportSearchPaths(SwiftSearchPaths)]
        [DllImport(Library, EntryPoint = "redlight_automation_destroy", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void Destroy(IntPtr context);

        [DefaultDllImportSearchPaths(SwiftSearchPaths)]
        [DllImport(Library, EntryPoint = "redlight_automation_call", CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr Call(AutomationHandle context, [In] byte[] bytes, int length, out int responseLength);

        [DefaultDllImportSearchPaths(SwiftSearchPaths)]
        [DllImport(Library, EntryPoint = "redlight_automation_free", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void Free(IntPtr response);

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        internal static extern uint GetDynamicTimeZoneInformation(out DynamicTimeZone timeZoneInformation);

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        internal static extern unsafe int GetUserDefaultGeoName(char* geoName, int geoNameCount);
    }
}
