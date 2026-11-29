using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Redlight.Colorimetry;

var white = new Chromaticity(.3127, .3290);
var srgb = new DisplayChromaticities(new(.64, .33), new(.30, .60), new(.15, .06), white);
var p3 = new DisplayChromaticities(new(.68, .32), new(.265, .690), new(.15, .06), white);
var rec2020 = new DisplayChromaticities(new(.708, .292), new(.170, .797), new(.131, .046), white);
CheckReference(KelvinScale.FromChromaticities(srgb), KelvinScale.Dxgi, 990);
CheckReference(KelvinScale.FromChromaticities(p3), KelvinScale.Dxgi, 820);
CheckReference(KelvinScale.FromChromaticities(rec2020), KelvinScale.Dxgi, 609);

Require(KelvinScale.FromChromaticities(srgb with { Red = srgb.Green }) is null, "Singular primaries");
Require(KelvinScale.FromChromaticities(srgb with { Blue = new(double.NaN, .50) }) is null, "Nonfinite primaries");
Require(KelvinScale.FromChromaticities(srgb with { White = new(.7, .2) }) is null, "White outside the gamut");
Require(KelvinScale.CorrelatedTemperature(0, 0, 0) is null, "Black has no correlated temperature");
Require(KelvinScale.CorrelatedTemperature(.3, 1, .1) is null, "Reject chromaticity far from the blackbody curve");

var v4 = ReferenceIcc(4, SrgbCurve());
CheckReference(KelvinScale.FromIcc(v4), KelvinScale.Icc, 990);
CheckReference(KelvinScale.FromIcc(ReferenceIcc(2, SrgbCurve())), KelvinScale.Icc, 990);
CheckReference(KelvinScale.FromIcc(ReferenceIcc(4, TableCurve(0, 10000, 32000, 65535))), KelvinScale.Icc, 990);
CheckReference(KelvinScale.FromIcc(ReferenceIcc(4, TableCurve(563))), KelvinScale.Icc, 990);
Require(KelvinScale.FromIcc(ReferenceIcc(4, TableCurve(0, 32000, 10000, 65535))) is null, "Non-monotonic curve");
Require(KelvinScale.FromIcc(v4.AsSpan(0, v4.Length - 1)) is null, "Truncated profile");
var invalid = v4.ToArray();
BinaryPrimitives.WriteUInt32BigEndian(invalid.AsSpan(136), uint.MaxValue);
Require(KelvinScale.FromIcc(invalid) is null, "Out-of-bounds tag");
invalid = v4.ToArray();
invalid[16] = (byte)'C';
Require(KelvinScale.FromIcc(invalid) is null, "Non-RGB profile");
Require(new DisplayColorProfiles().Get(@"\\.\DISPLAY65535") is null, "Missing display");
DriverReportedHdrProfileTests.Run(p3, srgb);
Console.WriteLine("Colorimetry references and invalid inputs passed.");

if (args.Length > 1 && args[0] == "--inventory-benchmark")
{
    Require(OperatingSystem.IsWindows(), "The DXGI inventory benchmark requires Windows.");
    string[] names = args[1..].Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    var profiles = new DisplayColorProfiles();
    var batchedDescriptions = DxgiDisplay.ReadOutputs(names.ToHashSet(StringComparer.OrdinalIgnoreCase));
    foreach (string name in names)
    {
        var single = DxgiDisplay.Find(name);
        Require(single is not null && batchedDescriptions.TryGetValue(name, out var batched) && single == batched,
            $"The batched DXGI metadata differs or is unavailable for {name}.");
    }

    var batchedScales = profiles.GetForDisplays(names);
    foreach (string name in names)
        Require(ReferenceEquals(batchedScales[name], profiles.Get(name)), $"The profile cache differed for {name}.");

    const int iterations = 100;
    var clock = Stopwatch.StartNew();
    for (int iteration = 0; iteration < iterations; iteration++)
    {
        foreach (string name in names)
            profiles.Get(name);
    }
    var individual = clock.Elapsed;
    clock.Restart();
    for (int iteration = 0; iteration < iterations; iteration++)
        profiles.GetForDisplays(names);
    Console.WriteLine($"{iterations} warm inventories of {names.Length} DXGI outputs: " +
        $"individual {individual.TotalMilliseconds:F2} ms, batched {clock.Elapsed.TotalMilliseconds:F2} ms.");
    return;
}

if (args.Length > 0)
{
    var profiles = new DisplayColorProfiles();
    if (args.Contains("--require-dxgi", StringComparer.Ordinal))
    {
        var output = DxgiDisplay.Find(args[0]);
        Require(output is { Sdr: true }, "Active SDR DXGI output found");
        Require(KelvinScale.FromChromaticities(output!.Value.Colors) is not null, "DXGI supplied valid chromaticities");
        Console.WriteLine($"DXGI native metadata matched {args[0]}, default sRGB: {output.Value.Colors.IsDefaultSrgb()}.");
        using var registered = new ManualResetEventSlim();
        using var subscription = profiles.WatchChanges(registered.Set);
        Require(subscription is not null && registered.Wait(TimeSpan.FromSeconds(5)), "Windows profile notification registered");
        Console.WriteLine("Windows profile notification registered.");
    }

    var native = profiles.Get(args[0]);
    var second = profiles.Get(args[0]);
    if (OperatingSystem.IsWindows())
        Require(ReferenceEquals(native, second), "Unchanged display colorimetry uses cache");
    profiles.Invalidate();
    var refreshed = profiles.Get(args[0]);
    Require(native?.Source == refreshed?.Source && native?.Maximum == refreshed?.Maximum, "Invalidating preserves a stable profile");
    Console.WriteLine($"Windows={OperatingSystem.IsWindows()} Process={RuntimeInformation.ProcessArchitecture} Display={args[0]} Source={native?.Source ?? "unavailable"} WhiteKelvin={native?.Kelvins[^1]}");
    if (args.Length > 1)
        Require((native?.Source ?? "unavailable") == args[1], $"Expected source {args[1]}");
}

static void CheckReference(KelvinScale? scale, string source, double expectedRed)
{
    Require(scale is { Kelvins.Count: 101 } && scale.Source == source, source + " scale");
    Require(Math.Abs(scale?.Kelvins[0] - expectedRed ?? double.NaN) < 12, $"{source} red reference expected {expectedRed}, got {scale?.Kelvins[0]}");
    Require(scale?.Kelvins[100] is > 6470 and < 6550, $"{source} D65 white got {scale?.Kelvins[100]}");
    Require(scale?.Minimum < scale?.Maximum, source + " range");
}

static void Require(bool condition, string name)
{
    if (!condition)
        throw new InvalidOperationException(name);
}

static byte[] ReferenceIcc(byte version, byte[] curve)
{
    // Standard sRGB colorants in D50 PCS, with either the v4 chad or legacy native white.
    var tags = new Dictionary<string, byte[]>
    {
        ["rXYZ"] = Tag("XYZ ", .4360747, .2225045, .0139322),
        ["gXYZ"] = Tag("XYZ ", .3850649, .7168786, .0971045),
        ["bXYZ"] = Tag("XYZ ", .1430804, .0606169, .7141733),
        ["wtpt"] = version == 4 ? Tag("XYZ ", .9642, 1, .8249) : Tag("XYZ ", .95047, 1, 1.08883)
    };
    if (version == 4)
        tags["chad"] = Tag("sf32", 1.0478112, .0228866, -.0501270,
            .0295424, .9904844, -.0170491, -.0092345, .0150436, .7521316);
    foreach (var channel in new[] { "rTRC", "gTRC", "bTRC" })
        tags[channel] = curve;

    var offset = 132 + tags.Count * 12;
    var profile = new byte[offset + tags.Values.Sum(value => value.Length)];
    BinaryPrimitives.WriteInt32BigEndian(profile, profile.Length);
    profile[8] = version;
    Encoding.ASCII.GetBytes("mntrRGB XYZ ", profile.AsSpan(12));
    Encoding.ASCII.GetBytes("acsp", profile.AsSpan(36));
    BinaryPrimitives.WriteInt32BigEndian(profile.AsSpan(128), tags.Count);
    var entry = 132;
    foreach (var (signature, data) in tags)
    {
        Encoding.ASCII.GetBytes(signature, profile.AsSpan(entry));
        BinaryPrimitives.WriteInt32BigEndian(profile.AsSpan(entry + 4), offset);
        BinaryPrimitives.WriteInt32BigEndian(profile.AsSpan(entry + 8), data.Length);
        data.CopyTo(profile, offset);
        entry += 12;
        offset += data.Length;
    }
    return profile;
}

static byte[] SrgbCurve()
{
    var curve = new byte[40];
    Encoding.ASCII.GetBytes("para", curve);
    BinaryPrimitives.WriteUInt16BigEndian(curve.AsSpan(8), 4);
    double[] parameters = [2.4, 1 / 1.055, .055 / 1.055, 1 / 12.92, .04045, 0, 0];
    WriteFixed(curve.AsSpan(12), parameters);
    return curve;
}

static byte[] TableCurve(params ushort[] samples)
{
    var bytes = new byte[12 + samples.Length * 2];
    Encoding.ASCII.GetBytes("curv", bytes);
    BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(8), samples.Length);
    for (var index = 0; index < samples.Length; index++)
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(12 + index * 2), samples[index]);
    return bytes;
}

static byte[] Tag(string signature, params double[] values)
{
    var bytes = new byte[8 + values.Length * 4];
    Encoding.ASCII.GetBytes(signature, bytes);
    WriteFixed(bytes.AsSpan(8), values);
    return bytes;
}

static void WriteFixed(Span<byte> bytes, double[] values)
{
    for (var index = 0; index < values.Length; index++)
        BinaryPrimitives.WriteInt32BigEndian(bytes[(index * 4)..], (int)Math.Round(values[index] * 65536));
}
