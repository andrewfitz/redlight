using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Redlight.Engine;
using Redlight.Output;

if (args is ["crash-writer", var crashDirectory, var crashStage])
{
    RunCrashWriter(crashDirectory, crashStage);
    return;
}

EmergencyGammaResetTests.Run();
HdrPhysicalSequenceTests.Run();
Check(Marshal.SizeOf<DisplayConfiguration.Path>() == 72, "Win32 CCD path ABI size");
Check(Marshal.SizeOf<DisplayConfiguration.Mode>() == 64, "Win32 CCD mode ABI size");
Check(Marshal.SizeOf<DisplayConfiguration.TargetName>() == 420, "Win32 CCD target info ABI size");
Check(GammaWindowsEndpoint.IsEligiblePath(1, true, 5, 0), "physical HDMI path");
Check(!GammaWindowsEndpoint.IsEligiblePath(2, true, 5, 0), "shared desktop source");
Check(!GammaWindowsEndpoint.IsEligiblePath(1, false, 5, 0), "unavailable target");
Check(!GammaWindowsEndpoint.IsEligiblePath(1, true, 5, 0x20), "head-mounted output");
foreach (uint technology in new uint[] { 15, 16, 17, uint.MaxValue })
    Check(!GammaWindowsEndpoint.IsEligiblePath(1, true, technology, 0), "wireless, indirect or unknown output");
Check(GammaWindowsEndpoint.IsConfirmedSdr(0, 0x10), "HDR support alone does not activate HDR");
Check(!GammaWindowsEndpoint.IsConfirmedSdr(2, 0), "HDR mode");
Check(!GammaWindowsEndpoint.IsConfirmedSdr(0, 2), "advanced color active");
Check(!GammaWindowsEndpoint.IsConfirmedSdr(uint.MaxValue, 0), "unknown color mode");

const string Source = @"\\.\DISPLAY1";
var requested = new DisplayEffect("one", true, 83, 75, 100, false);
var original = GammaRamp.Compose(null, 1, 1, false);
for (int i = 0; i < GammaRamp.Samples; i++)
{
    original[i] = (ushort)(i * 243);
    original[GammaRamp.Samples + i] = (ushort)(i * 253);
}
var fake = new FakeGamma(original);
using (var gamma = new NativeGammaOutput(fake.Open))
{
    Check(gamma.TryApply(Source, requested, out _), "apply");
    Check(fake.Ramp.SequenceEqual(GammaRamp.Compose(original, .83f, .8125f, false)), "calibrated composition");
    var retarget = requested with { Color = 72 };
    Check(gamma.TryApply(Source, retarget, out _), "retarget");
    Check(fake.Ramp.SequenceEqual(GammaRamp.Compose(original, .72f, .8125f, false)), "no repeated composition");
    Check(fake.Writes == 2, "expected writes");
    Check(gamma.TryApply(Source, retarget, out _) && fake.Writes == 2, "avoid identical setter");
    fake.Ramp = original.ToArray();
    Check(gamma.TryApply(Source, retarget, out _) && fake.Writes == 3, "reapply after an OS baseline reset");
    Check(gamma.TryApply(Source, retarget with { Enabled = false }, out _), "pause");
    Check(original.SequenceEqual(fake.Ramp) && fake.Writes == 4, "restore calibration on pause");
    Check(gamma.TryApply(Source, requested, out _), "resume");
}
Check(original.SequenceEqual(fake.Ramp) && fake.Writes == 6, "restore calibration on exit");

fake = new(original) { Eligible = false };
using (var gamma = new NativeGammaOutput(fake.Open))
{
    Check(!gamma.TryApply(Source, requested, out _) && fake.Writes == 0, "ineligible path");
    fake.Eligible = true;
    Check(!gamma.TryApply(Source, requested with { Saturation = 50 }, out _) && fake.Writes == 0, "cross-channel demand");
    fake.MonitorPath = "different";
    Check(!gamma.TryApply(Source, requested, out _) && fake.Writes == 0, "stale display routing");
}

fake = new(original);
using (var gamma = new NativeGammaOutput(fake.Open))
{
    Check(gamma.TryApply(Source, requested, out _), "apply before foreign edit");
    fake.Ramp = GammaRamp.Compose(null, .75f, .8f, false);
    Check(!gamma.TryApply(Source, requested, out _) && !gamma.HasPendingRestore(Source), "yield ownership");
    Check(gamma.Restore(Source, out _) && fake.Writes == 1, "preserve foreign ramp");
}

fake = new(original);
using (var gamma = new NativeGammaOutput(fake.Open))
{
    Check(gamma.TryApply(Source, requested, out _), "apply before mode change");
    fake.Context = 2;
    Check(!gamma.TryApply(Source, requested, out _) && gamma.HasPendingRestore(Source),
        "avoid stacking when a changed context retains the previous ramp");
    Check(!gamma.Restore(Source, out _) && fake.Writes == 1, "never restore across changed mode");
    fake.Ramp = original.ToArray();
    Check(gamma.TryApply(Source, requested, out _) && gamma.HasPendingRestore(Source),
        "retire an old context and apply against freshly read calibration");
    Check(gamma.Restore(Source, out _) && fake.Writes == 3 && fake.Ramp.SequenceEqual(original),
        "restore newly acquired calibration");
}

fake = new(new ushort[GammaRamp.Words]);
using (var gamma = new NativeGammaOutput(fake.Open))
{
    Check(!gamma.TryApply(Source, requested, out _) && fake.Writes == 0, "reject blank baseline readback");
}

fake = new(original) { ReportSuccessWithoutWriting = true };
using (var gamma = new NativeGammaOutput(fake.Open))
{
    Check(!gamma.TryApply(Source, requested, out _) && !gamma.HasPendingRestore(Source), "setter success is insufficient");
    Check(!gamma.TryApply(Source, requested, out _) && fake.Writes == 1, "do not retry driver rejection each frame");
    fake.ReportSuccessWithoutWriting = false;
    Check(gamma.TryApply(Source, requested with { Color = 89 }, out _) && fake.Writes == 2,
        "a driver rejection does not block a different ramp");
}

fake = new(original);
using (var gamma = new NativeGammaOutput(fake.Open))
{
    fake.BeforeOpen = count =>
    {
        if (count == 2)
            fake.Ramp = GammaRamp.Compose(null, .75f, 1, false);
    };
    Check(!gamma.TryApply(Source, requested, out _) && fake.Writes == 0, "check baseline immediately before write");
}

fake = new(original) { ReturnFalseAfterWriting = true };
using (var gamma = new NativeGammaOutput(fake.Open))
{
    Check(!gamma.TryApply(Source, requested, out _) && fake.Writes == 2, "restore failed setter with exact matching ramp");
    Check(!gamma.HasPendingRestore(Source) && fake.Ramp.SequenceEqual(original), "verify restoration independently of setter");
}

fake = new(original);
using (var gamma = new NativeGammaOutput(fake.Open))
{
    fake.BeforeOpen = count =>
    {
        if (count == 3)
            fake.Unreadable = true;
    };
    Check(!gamma.TryApply(Source, requested, out _) && gamma.HasPendingRestore(Source), "preserve uncertain ownership");
    fake.Unreadable = false;
    Check(!gamma.TryApply(Source, requested, out _) && !gamma.HasPendingRestore(Source) && fake.Writes == 2,
        "restore uncertain ramp before falling back");
}

fake = new(original);
using (var gamma = new NativeGammaOutput(fake.Open, () => null))
{
    Check(!gamma.TryApply(Source, requested, out _) && fake.Writes == 0, "honor exclusive writer");
}

fake = new(original);
using (var gamma = new NativeGammaOutput(fake.Open))
{
    Check(gamma.TryApply(Source, requested, out _), "apply before failed restoration");
    fake.ReportSuccessWithoutWriting = true;
    Check(!gamma.Restore(Source, out _) && gamma.HasPendingRestore(Source), "restoration requires matching readback");
    fake.ReportSuccessWithoutWriting = false;
    Check(gamma.Restore(Source, out _) && !gamma.HasPendingRestore(Source) && fake.Ramp.SequenceEqual(original),
        "retry failed restoration");
}

fake = new(original);
bool unlocked = true;
using (var gamma = new NativeGammaOutput(source => unlocked ? fake.Open(source) : null, openForRestore: fake.Open))
{
    Check(gamma.TryApply(Source, requested, out _), "apply before a session lock");
    unlocked = false;
    Check(!gamma.TryApply(Source, requested, out _) && fake.Writes == 1, "no new tint while locked");
    Check(gamma.Restore(Source, out _) && fake.Writes == 2 && fake.Ramp.SequenceEqual(original),
        "an exactly owned ramp can be restored through the restore-only endpoint");
}

var left = new FakeGamma(original);
var right = new FakeGamma(GammaRamp.Compose(null, 1, 1, false));
using (var gamma = new NativeGammaOutput(source => source == Source ? left.Open(source) : right.Open(source)))
{
    const string other = @"\\.\DISPLAY2";
    Check(gamma.TryApply(Source, requested, out _), "apply first source");
    Check(gamma.TryApply(other, requested with { Whitepoint = 90 }, out _), "apply second source");
    var rightBefore = right.Ramp.ToArray();
    Check(gamma.Restore(Source, out _) && left.Ramp.SequenceEqual(original), "restore just the first source");
    Check(right.Ramp.SequenceEqual(rightBefore) && right.Writes == 1, "preserve independently owned second source");
}

CheckJournal();
CheckCrashRestart();

var fixtureFolder = Path.Combine(AppContext.BaseDirectory, "Fixtures");
using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(fixtureFolder, "manifest.json")));
var fixtures = manifest.RootElement.GetProperty("ramps");
int fixturesChecked = 0;
foreach (var fixture in fixtures.EnumerateArray())
{
    if (!fixture.TryGetProperty("intensity", out var intensity))
        continue;

    string name = fixture.GetProperty("file").GetString()!;
    float whitepoint = fixture.GetProperty("whitepoint").GetSingle();
    bool inverted = fixture.GetProperty("invert").GetBoolean();
    var expected = File.ReadAllBytes(Path.Combine(fixtureFolder, name));
    var actual = GammaRamp.Compose(null, intensity.GetSingle(), whitepoint, inverted);
    Check(expected.Length == actual.Length * sizeof(ushort), name + " size");
    for (int i = 0; i < actual.Length; i++)
    {
        var expectedWord = BinaryPrimitives.ReadUInt16LittleEndian(expected.AsSpan(i * sizeof(ushort)));
        Check(actual[i] == expectedWord, name + " word " + i);
    }
    fixturesChecked++;
}
Check(fixturesChecked == 10, "all production composer fixtures");
Console.WriteLine($"Gamma ownership tests and {fixturesChecked} exact Mac ramp fixtures passed.");

static GammaOwnershipJournal CrashJournal(string directory) =>
    new(directory, () => new string('A', 64), bytes => bytes, bytes => bytes);

static void RunCrashWriter(string directory, string stage)
{
    const string source = @"\\.\DISPLAY1";
    var baseline = GammaRamp.Compose(null, 1, 1, false);
    var fake = new FakeGamma(baseline);
    fake.BeforeWrite = requested =>
    {
        var samples = stage == "after-setter" ? requested : baseline;
        var bytes = new byte[samples.Length * sizeof(ushort)];
        Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
        File.WriteAllBytes(Path.Combine(directory, "live-ramp"), bytes);
        Environment.Exit(77); // No Dispose and no candidate promotion.
    };
    var writer = new NativeGammaOutput(fake.Open, journal: CrashJournal(directory));
    writer.TryApply(source, new("display", true, 83, 75, 100, false), out _);
    throw new InvalidOperationException("Crash simulation never reached the native write boundary.");
}

static void CheckCrashRestart()
{
    string exe = Environment.ProcessPath ?? throw new InvalidOperationException("Missing test process path.");
    foreach (string stage in new[] { "before-setter", "after-setter" })
    {
        string directory = Path.Combine(Path.GetTempPath(), "redlight-gamma-crash-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var start = new ProcessStartInfo(exe) { UseShellExecute = false };
            if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
            start.ArgumentList.Add("crash-writer");
            start.ArgumentList.Add(directory);
            start.ArgumentList.Add(stage);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start crash writer.");
            if (!process.WaitForExit(15000))
            {
                process.Kill();
                throw new InvalidOperationException("Crash writer timed out.");
            }
            Check(process.ExitCode == 77, stage + " subprocess exited at native write boundary");

            byte[] live = File.ReadAllBytes(Path.Combine(directory, "live-ramp"));
            var ramp = new ushort[GammaRamp.Words];
            Buffer.BlockCopy(live, 0, ramp, 0, live.Length);
            var fake = new FakeGamma(ramp);
            using var recovered = new NativeGammaOutput(fake.Open, journal: CrashJournal(directory));
            Check(recovered.Recover().Count == 0 && fake.Writes == (stage == "after-setter" ? 1 : 0),
                stage + " durable restart recovery");
            Check(fake.Ramp.SequenceEqual(GammaRamp.Compose(null, 1, 1, false)), stage + " recovered calibration");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}

static void CheckJournal()
{
    const string source = @"\\.\DISPLAY1";
    string context = new('B', 64);
    string boot = new('A', 64);
    byte[] key = RandomNumberGenerator.GetBytes(32);
    string directory = Path.Combine(Path.GetTempPath(), "redlight-gamma-" + Guid.NewGuid().ToString("N"));
    var journal = new GammaOwnershipJournal(directory, () => boot, Seal, Unseal);
    string file = Path.Combine(directory, "sdr-gamma-ownership.bin");
    var baseline = GammaRamp.Compose(null, 1, 1, false);
    var last = GammaRamp.Compose(baseline, .78f, .85f, false);
    var candidate = GammaRamp.Compose(baseline, .64f, .81f, false);
    var foreign = GammaRamp.Compose(baseline, .54f, .70f, false);
    var lease = new GammaLease(context, baseline, candidate, last);
    var effect = new DisplayEffect("display", true, 83, 75, 100, false);

    try
    {
        foreach (var live in new[] { candidate, last, baseline, foreign })
        {
            Seed(lease);
            var fake = new FakeGamma(live);
            using var restarted = new NativeGammaOutput(fake.Open, journal: journal);
            Check(restarted.Recover().Count == 0, "recovery retires resolved journal");
            bool shouldRestore = live == candidate || live == last;
            Check(fake.Writes == (shouldRestore ? 1 : 0), "crash recovery exact ownership");
            Check(fake.Ramp.SequenceEqual(shouldRestore ? baseline : live), "preserve foreign and already-restored ramps");
            Check(journal.Read()?.Count == 0, "recovery persisted teardown");
        }

        Seed(lease);
        var disconnected = new FakeGamma(last) { Context = 2 };
        bool present = false;
        using (var restarted = new NativeGammaOutput(source => present ? disconnected.Open(source) : null, journal: journal))
        {
            Check(restarted.Recover().SequenceEqual([source]) && journal.Read()?.Count == 1,
                "retain absent display recovery data");
            present = true;
            Check(restarted.Recover().SequenceEqual([source]) && disconnected.Writes == 0,
                "do not restore a different context");
            disconnected.Context = 1;
            Check(restarted.Restore(source, out _) && disconnected.Ramp.SequenceEqual(baseline), "restore after matching reconnect");
        }

        Seed(lease);
        boot = new('C', 64);
        var previousBoot = new FakeGamma(candidate);
        using (var restarted = new NativeGammaOutput(previousBoot.Open, journal: journal))
        {
            Check(restarted.Recover().Count == 0 && previousBoot.Writes == 0, "a different boot invalidates recovery ownership");
        }
        boot = new('A', 64);

        // The installed v1 format stamps the login and has no calibration-context field.
        var legacy = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Version = 1,
            Session = new string('D', 64),
            Items = new Dictionary<string, object> { [source] = new { Context = context, Baseline = baseline, Owned = candidate, Previous = last } }
        });
        File.WriteAllBytes(file, Seal(legacy));
        var differentLogin = new FakeGamma(candidate);
        using (var restarted = new NativeGammaOutput(differentLogin.Open, journal: journal))
        {
            Check(restarted.Recover().Count == 0 && differentLogin.Writes == 1 &&
                differentLogin.Ramp.SequenceEqual(baseline), "a legacy journal can restore an exactly owned ramp after login");
        }

        Seed(lease);
        byte[] protectedSnapshot = File.ReadAllBytes(file);
        protectedSnapshot[^1] ^= 1;
        File.WriteAllBytes(file, protectedSnapshot);
        var tampered = new FakeGamma(candidate);
        using (var restarted = new NativeGammaOutput(tampered.Open, journal: journal))
        {
            Check(restarted.Recover().Count == 0 && tampered.Writes == 0, "tampered journal cannot restore");
            Check(!restarted.TryApply(source, effect, out _) && tampered.Writes == 0, "tampered journal blocks new writes");
        }

        File.WriteAllBytes(file, new byte[512 * 1024 + 1]);
        using (var restarted = new NativeGammaOutput(tampered.Open, journal: journal))
        {
            Check(!restarted.TryApply(source, effect, out _) && tampered.Writes == 0, "oversized journal rejected");
        }

        using (var guard = journal.Acquire())
        {
            Check(guard is not null && journal.Quarantine(), "quarantine a corrupt snapshot under its guard");
            Check(journal.Read()?.Count == 0 && File.Exists(file + ".unreadable"),
                "quarantine preserves the old file and unblocks recovery");
        }

        int prepares = 0;
        var countingJournal = new GammaOwnershipJournal(directory, () => boot, bytes =>
        {
            prepares++;
            return Seal(bytes);
        }, Unseal);
        File.WriteAllText(Path.Combine(directory, "sdr-gamma-ownership.tmp"), "partial snapshot");
        var tracked = new FakeGamma(baseline);
        int nonRestoreWrites = 0;
        tracked.BeforeWrite = ramp =>
        {
            if (ramp.SequenceEqual(baseline))
                return;
            var records = journal.Read();
            Check(records is not null && records.TryGetValue(source, out var entry) &&
                entry.Baseline.SequenceEqual(baseline) && entry.Owned.SequenceEqual(ramp) &&
                (nonRestoreWrites == 0 ? entry.Previous is null : entry.Previous?.SequenceEqual(tracked.Ramp) == true),
                "sync exact candidate and last-owned samples before native write");
            nonRestoreWrites++;
        };
        using (var writer = new NativeGammaOutput(tracked.Open, journal: countingJournal))
        {
            Check(writer.TryApply(source, effect, out _), "journaled write despite abandoned temporary snapshot");
            Check(writer.TryApply(source, effect with { Color = 69 }, out _), "journaled retarget");
            Check(journal.Read()?[source].Previous is not null && nonRestoreWrites == 2 && prepares == 2,
                "one durable prepare per ramp covers both sides of a crash");
        }

        Seed(null);
        var inaccessible = new GammaOwnershipJournal(directory, () => boot, _ => null, Unseal);
        tracked = new FakeGamma(baseline);
        using (var writer = new NativeGammaOutput(tracked.Open, journal: inaccessible))
        {
            Check(!writer.TryApply(source, effect, out _) && tracked.Writes == 0, "failed persistence prevents a hardware write");
        }

        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(Path.Combine(directory, "dpapi"));
            var native = GammaOwnershipJournal.ForDirectory(Path.Combine(directory, "dpapi"));
            using var guard = native.Acquire();
            Check(guard is not null && native.Write(new Dictionary<string, GammaLease> { [source] = lease }) &&
                native.Read()?[source].Owned.SequenceEqual(candidate) == true,
                "native session identity, DPAPI, and atomic replacement");
        }
    }
    finally
    {
        if (Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);
    }

    void Seed(GammaLease? value)
    {
        using var guard = journal.Acquire();
        Check(guard is not null, "hold exclusive recovery lock");
        var entries = new Dictionary<string, GammaLease>();
        if (value is not null)
            entries[source] = value;
        Check(journal.Write(entries), "persist crash trial snapshot");
    }

    byte[] Seal(byte[] bytes) => [.. HMACSHA256.HashData(key, bytes), .. bytes];
    byte[]? Unseal(byte[] encoded)
    {
        if (encoded.Length < 32)
            return null;
        var payload = encoded[32..];
        return CryptographicOperations.FixedTimeEquals(encoded.AsSpan(0, 32), HMACSHA256.HashData(key, payload))
            ? payload : null;
    }
}

static void Check(bool condition, string name)
{
    if (!condition)
        throw new InvalidOperationException(name);
}

sealed class FakeGamma(ushort[] original)
{
    internal ushort[] Ramp = original.ToArray();
    internal int Writes;
    internal int Context = 1;
    internal bool Eligible = true;
    internal string? MonitorPath;
    internal bool ReportSuccessWithoutWriting;
    internal bool ReturnFalseAfterWriting;
    internal bool Unreadable;
    internal Action<int>? BeforeOpen;
    internal Action<ushort[]>? BeforeWrite;
    private int openCount;

    internal IGammaEndpoint Open(string source)
    {
        BeforeOpen?.Invoke(++openCount);
        return new Endpoint(this);
    }

    private sealed class Endpoint(FakeGamma fake) : IGammaEndpoint
    {
        public string Context { get; } = new((char)('A' + fake.Context), 64);
        public bool Eligible => fake.Eligible;
        public string? MonitorPath => fake.MonitorPath;
        public ushort[]? Read() => fake.Unreadable ? null : fake.Ramp.ToArray();
        public bool Write(ushort[] ramp)
        {
            fake.BeforeWrite?.Invoke(ramp);
            fake.Writes++;
            if (!fake.ReportSuccessWithoutWriting)
                fake.Ramp = ramp.ToArray();
            return !fake.ReturnFalseAfterWriting;
        }
        public void Dispose() { }
    }
}
