using System.Buffers.Binary;
using Redlight.MhcLab;

var fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures");
foreach (var file in new[] { "offline-icc-v2.icc", "offline-icc-v4.icc" })
{
    var fixture = File.ReadAllBytes(Path.Combine(fixtures, file));
    var parsed = IccProfile.Parse(fixture);
    var lab = parsed.WithRamp([0, .25, .45, .75, 1], "Redlight-HDR-Lab-test");
    var measurements = IccProfile.Parse(lab).Validate();
    Check(measurements == (5, .125, 880, 450), "Unexpected ST.2086 metadata or ramp length.");

    foreach (var tag in new[] { "rXYZ", "gXYZ", "bXYZ", "wtpt", "lumi", "rTRC", "gTRC", "bTRC", "chad" })
        Check(Tag(fixture, tag).SequenceEqual(Tag(lab, tag)), $"ICC characterization tag {tag} changed.");
    Check(ReadInt(Tag(lab, "MHC2"), 20) == 0, "Unexpected MHC2 matrix.");
    foreach (var entry in new[] { 24, 28, 32 })
    {
        var mhc = Tag(lab, "MHC2");
        var offset = ReadInt(mhc, entry);
        Check(mhc.Slice(offset, 4).SequenceEqual("sf32"u8), "Incorrect ICC LUT signature.");
        Check(ReadInt(mhc, offset + 16) == 29491, "Incorrect fixed-point encoding of 0.45.");
    }

    Reject(() => parsed.WithRamp([0, .8, .3, 1], "test"), "descending input");
    Reject(() => parsed.WithRamp([0, double.NaN, 1], "test"), "nonfinite input");
    Reject(() => parsed.WithRamp([0, .95], "test"), "missing endpoint");
    Reject(() => parsed.WithRamp(new double[4097], "test"), "too many input samples");
    Reject(() => IccProfile.Parse(lab).WithRamp([0, 1], "test"), "nonidentity template");
    Reject(() => IccProfile.Parse(lab[..^1]), "truncated ICC");
    RejectModified(data => WriteInt(Tag(data, "MHC2"), 16, 400 << 16), "peak below full-frame");
    RejectModified(data => WriteInt(Tag(data, "MHC2"), 24, int.MaxValue), "invalid channel offset");
    RejectModified(data => WriteInt(Tag(data, "MHC2"), 20, 36), "explicit output matrix");
    RejectModified(data =>
    {
        var mhc = Tag(data, "MHC2");
        WriteInt(mhc, ReadInt(mhc, 28) + 16, 30000);
    }, "channel mismatch");
    RejectModified(data =>
    {
        var mhc = Tag(data, "MHC2");
        WriteInt(mhc, ReadInt(mhc, 24) + 16, 4000);
    }, "nonmonotonic stored samples");
    if (fixture[8] == 4)
        RejectModified(data => data[84] ^= 1, "incorrect v4 profile ID");

    void RejectModified(Action<byte[]> modify, string reason)
    {
        var data = (byte[])lab.Clone();
        modify(data);
        Reject(() => IccProfile.Parse(data).Validate(), reason);
    }

    Console.WriteLine($"Passed MHC2 format checks for {file}");
}

static Span<byte> Tag(byte[] bytes, string name)
{
    for (var index = 0; index < ReadInt(bytes, 128); index++)
    {
        var entry = 132 + index * 12;
        if (System.Text.Encoding.ASCII.GetString(bytes, entry, 4) == name)
            return bytes.AsSpan(ReadInt(bytes, entry + 4), ReadInt(bytes, entry + 8));
    }
    return [];
}

static int ReadInt(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadInt32BigEndian(bytes[offset..]);
static void WriteInt(Span<byte> bytes, int offset, int value) => BinaryPrimitives.WriteInt32BigEndian(bytes[offset..], value);

static void Check(bool condition, string message)
{
    if (!condition)
        throw new Exception(message);
}

static void Reject(Action action, string reason)
{
    try
    {
        action();
    }
    catch (InvalidDataException)
    {
        return;
    }
    throw new Exception($"Accepted {reason}.");
}
