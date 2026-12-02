using System.Runtime.InteropServices;
using Redlight.Engine;
using Redlight.Output;

internal static class DesktopColorTransformTests
{
    internal static void Run()
    {
        Check(Marshal.SizeOf<DisplayConfiguration.Path>() == 72 && Marshal.SizeOf<DisplayConfiguration.Mode>() == 64 &&
            Marshal.SizeOf<DisplayConfiguration.TargetName>() == 420 && Marshal.SizeOf<DisplayConfiguration.ColorInfo>() == 36,
            "DisplayConfig interop structures must match the Windows SDK layouts");

        const string first = "Display A";
        const string second = "Display B";
        var identity = new ColorTransformDemand(100, false).Matrix();
        var inverse = new ColorTransformDemand(100, true).Matrix();
        var gray = new ColorTransformDemand(0, false).Matrix();

        CheckColor(identity, [0.8f, 0.4f, 0.2f, 0.7f], [0.8f, 0.4f, 0.2f, 0.7f, 1]);
        CheckColor(inverse, [0.8f, 0.4f, 0.2f, 0.7f], [0.2f, 0.6f, 0.8f, 0.7f, 1]);
        CheckColor(gray, [1, 0, 0, 1], [0.2126f, 0.2126f, 0.2126f, 1, 1]);
        CheckColor(gray, [0, 1, 0, 1], [0.7152f, 0.7152f, 0.7152f, 1, 1]);
        CheckColor(gray, [0, 0, 1, 1], [0.0722f, 0.0722f, 0.0722f, 1, 1]);
        CheckColor(new ColorTransformDemand(50, true).Matrix(), [1, 0, 0, 0.5f],
            [0.3937f, 0.8937f, 0.8937f, 0.5f, 1]);

        using (var desktop = new DesktopColorTransform(new FakeNative()))
        {
            var warm = Effect(first, 100) with { Color = 60, Whitepoint = 80 };
            var secondWarm = warm with { Key = second };
            var demand = ColorTransformDemand.For(warm);
            Check(!demand.IsNeutral, "Warmth and white point alone require a desktop-wide effect");
            CheckColor(demand.Matrix(), [1, 1, 1, 1], [.85f, .51f, .17f, 1, 1]);
            CheckColor(demand.Matrix(), [0, 0, 0, .5f], [0, 0, 0, .5f, 1]);
            desktop.Apply([warm, secondWarm], [first, second]);
            Check(desktop.IsActive, "Matching warmth and dimming apply without saturation or inversion");
            foreach (var different in new[] { secondWarm with { Color = 70 }, secondWarm with { Whitepoint = 90 },
                secondWarm with { Enabled = false } })
            {
                desktop.Apply([warm, different], [first, second]);
                Check(!desktop.HasPendingRestore && !desktop.IsActive && desktop.Error is not null,
                    "Different warmth, white point or enablement must release the shared filter");
            }
            desktop.Apply([warm with { Enabled = false }], [first]);
            Check(!desktop.IsActive && desktop.Error is null, "Disabling the only display removes warmth and dimming");
        }

        var native = new FakeNative();
        using var output = new DesktopColorTransform(native);
        output.Apply([Effect(first, 50)], [first, second]);
        Check(output.Error is not null && native.Writes == 0, "Untargeted display blocks a desktop-wide request");
        output.Apply([Effect(first, 50), Effect(second, 50, enabled: false)], [first, second]);
        Check(output.Error is not null && native.Writes == 0, "Disabled display does not inherit saturation");
        output.Apply([Effect(first, 50), Effect(second, 50, inverted: true)], [first, second]);
        Check(output.Error is not null && native.Writes == 0, "Mixed inversion blocks a desktop-wide request");
        output.Apply([Effect(first, 50), Effect(first, 50)], [first, second]);
        Check(output.Error is not null && native.Writes == 0, "Duplicate output requests cannot satisfy coverage");

        native.Blocked = "Color filters are active";
        output.Apply([Effect(first, 50), Effect(second, 50)], [first, second]);
        Check(output.Error == native.Blocked && native.Writes == 0, "Accessibility blocks initial application");

        native.Blocked = null;
        native.AllowLock = false;
        output.Apply([Effect(first, 50), Effect(second, 50)], [first, second]);
        Check(output.Error is not null && native.Writes == 0, "A competing probe blocks initial application");

        native.AllowLock = true;
        native.Current = gray;
        output.Apply([Effect(first, 0), Effect(second, 0)], [first, second]);
        Check(output.Error is not null && native.Writes == 0 && !native.HasLock,
            "A preexisting nonidentity matrix is foreign even if it matches the request");

        native.Current = identity;
        output.Apply([Effect(first, 50, true), Effect(second, 50, true)], [first, second]);
        Check(output.Error is null && native.Writes == 1 && native.HasLock &&
            native.Current.AsSpan().SequenceEqual(new ColorTransformDemand(50, true).Matrix()),
            "Every display can share one combined transform");
        output.Apply([Effect(first, 50, true), Effect(second, 50, true)], [first, second]);
        Check(native.Writes == 1, "Repeated identical requests do not rewrite the matrix");
        output.Apply([Effect(first, 50, true)], [first, second]);
        Check(output.Error is not null && native.Writes == 2 && native.Current.AsSpan().SequenceEqual(identity),
            "A subset request restores the previous owned effect");

        output.Apply([Effect(first, 50, true, false), Effect(second, 50, true, false)], [first, second]);
        Check(output.Error is null && native.Writes == 3 && native.Current.AsSpan().SequenceEqual(inverse),
            "Pausing saturation leaves inversion enabled");

        native.Blocked = "Magnifier started";
        output.Apply([Effect(first, 100, true), Effect(second, 100, true)], [first, second]);
        Check(output.Error == native.Blocked && native.Writes == 4 && native.Current.AsSpan().SequenceEqual(identity),
            "Accessibility takeover restores a still-owned Redlight effect");
        native.Blocked = null;

        output.Apply([Effect(first, 0)], [first]);
        native.Current = inverse;
        output.Apply([], [first]);
        Check(native.Writes == 5 && !native.HasLock && native.Current.AsSpan().SequenceEqual(inverse),
            "Restore preserves a foreign matrix");

        native.Current = identity;
        native.FailWrite = true;
        output.Apply([Effect(first, 0)], [first]);
        Check(native.Writes == 6 && !native.HasLock && output.Error is not null, "A failed initial write establishes no ownership");
        native.FailWrite = false;

        output.Apply([Effect(first, 0)], [first]);
        native.Session = null;
        output.Apply([], [first]);
        Check(native.Writes == 7 && native.HasLock && output.Error is not null,
            "A desktop change prevents a write to another session");
        native.Session = 1;
        output.Dispose();
        Check(native.Writes == 8 && !native.HasLock && native.Current.AsSpan().SequenceEqual(identity),
            "Exit restores only the original session's owned matrix");

        var lockScreen = new FakeNative { Stamp = "console-1" };
        var lockRecovery = new FakeRecovery();
        using var lockOutput = new DesktopColorTransform(lockScreen, lockRecovery);
        lockOutput.Apply([Effect(first, 0)], [first]);
        Check(lockRecovery.Record is not null, "Applying a transform records its original session");
        lockScreen.DefaultDesktopHasInput = false;
        lockOutput.Apply([], [first]);
        Check(lockScreen.Writes == 2 && !lockOutput.HasPendingRestore && !lockScreen.HasLock &&
            lockRecovery.Record is null && lockScreen.Current.SequenceEqual(identity),
            "Lock restores an owned matrix and clears recovery state in the original console session");
        lockOutput.Apply([Effect(first, 0)], [first]);
        Check(lockScreen.Writes == 2 && !lockOutput.IsActive, "Lock prevents a new color transform");
        lockScreen.DefaultDesktopHasInput = true;
        lockOutput.Apply([Effect(first, 0)], [first]);
        Check(lockOutput.IsActive && lockScreen.Current.SequenceEqual(gray), "Unlock reapplies the requested transform");
        lockScreen.DefaultDesktopHasInput = false;
        lockScreen.Current = inverse;
        lockOutput.Apply([], [first]);
        Check(lockScreen.Writes == 3 && !lockOutput.HasPendingRestore && lockScreen.Current.SequenceEqual(inverse),
            "Restore while locked preserves a matrix set by Windows or another app");

        var transient = new FakeNative { LoseReadbackAfterWrite = true };
        using var recoverable = new DesktopColorTransform(transient);
        recoverable.Apply([Effect(first, 0)], [first]);
        Check(recoverable.Error is not null && recoverable.HasPendingRestore && !recoverable.IsActive &&
            transient.Current.AsSpan().SequenceEqual(gray), "An unreadable setter result does not claim active status");
        transient.LoseReadbackAfterWrite = false;
        transient.CanRead = true;
        recoverable.Apply([], [first]);
        Check(transient.Writes == 2 && !recoverable.HasPendingRestore && transient.Current.AsSpan().SequenceEqual(identity),
            "The pending transform can be restored when readback confirms ownership");

        var changing = new FakeNative { OnPreflight = call => call == 2 ? "Topology changed" : null };
        using var preflight = new DesktopColorTransform(changing);
        preflight.Apply([Effect(first, 0)], [first]);
        Check(preflight.Error == "Topology changed" && changing.Writes == 0 && !changing.HasLock,
            "A topology change between preflight and apply blocks the write");

        var afterWrite = new FakeNative { ChangedAfterWrite = "Clone target changed during apply" };
        using var raced = new DesktopColorTransform(afterWrite);
        raced.Apply([Effect(first, 0)], [first]);
        Check(!raced.IsActive && !raced.HasPendingRestore && afterWrite.Writes == 2 &&
            afterWrite.Current.SequenceEqual(identity), "A post-write topology change rolls back the verified transform");

        CheckCloneKeys();
        CheckRecovery(first, second, identity, inverse, gray);
        Console.WriteLine("Desktop color transform tests passed.");
    }

    private static void CheckCloneKeys()
    {
        var source = new DisplayConfiguration.Luid(1, 2);
        var modes = new[] { new DisplayConfiguration.Mode(), new DisplayConfiguration.Mode { Type = 1, Id = 4, Adapter = source } };
        var sourcePath = new DisplayConfiguration.SourcePath { Adapter = source, Id = 4, ModeIndex = 1 };
        Check(DisplayConfiguration.HasSourceMode(modes, sourcePath, 0) &&
            !DisplayConfiguration.HasSourceMode(modes, sourcePath, 8) &&
            DisplayConfiguration.HasSourceMode(modes, sourcePath with { ModeIndex = (1u << 16) | 7 }, 8),
            "Virtual source modes must resolve the high index and never treat the clone group ID as a mode index");
        var reported = sourcePath with { ModeIndex = 0x0001ffff };
        Check(DisplayConfiguration.HasSourceMode(modes, reported, 1) &&
            !DisplayConfiguration.HasSourceMode(modes, reported with { Id = 5 }, 1) &&
            !DisplayConfiguration.HasSourceMode(modes, reported with { Adapter = new(9, 1) }, 1) &&
            !DisplayConfiguration.HasSourceMode(modes, reported with { ModeIndex = 0x00010005 }, 1) &&
            !DisplayConfiguration.HasSourceMode(modes, reported with { ModeIndex = 0xffffffff }, 1),
            "The observed active-only packed sentinel must resolve the exact source mode in a mixed clone topology");
        var a = new DisplayConfiguration.Output("Path#A", "", DisplayConfiguration.ColorMode.Sdr, false, source, 4, source, 10);
        var b = a with { MonitorPath = "Path#B", TargetId = 11 };
        var key = DisplayConfiguration.MatrixKey([a, b], ["PATH#b", "path#a"]);
        Check(key?.StartsWith("windows:clone:", StringComparison.Ordinal) == true &&
            key == DisplayConfiguration.MatrixKey([b, a]), "Clone membership is physical, case- and order-insensitive");
        Check(key != DisplayConfiguration.MatrixKey([a, b with { MonitorPath = "Path#C" }]) &&
            key != DisplayConfiguration.MatrixKey([a with { SourceId = 5 }, b with { SourceId = 5 }]),
            "Replacing a clone member or moving its source invalidates its recovery identity");
        Check(DisplayConfiguration.MatrixKey([a], []) == "windows:monitor:PATH#A" &&
            DisplayConfiguration.MatrixKey([a], [""]) == "windows:monitor:PATH#A" &&
            DisplayConfiguration.MatrixKey([a], ["Path#C"]) == null &&
            DisplayConfiguration.MatrixKey([a], ["path#a"]) == "windows:monitor:PATH#A",
            "Independent displays keep their v1 journal keys");
        Check(DisplayConfiguration.MatrixKey([a, b], ["Path#A"]) == null &&
            DisplayConfiguration.MatrixKey([a, b], ["Path#A", "Path#C"]) == null &&
            DisplayConfiguration.MatrixKey([a, a]) == null &&
            DisplayConfiguration.MatrixKey([a, b with { Mode = DisplayConfiguration.ColorMode.Hdr }]) == null &&
            DisplayConfiguration.MatrixKey([a, b with { Mode = DisplayConfiguration.ColorMode.Unknown }]) == null,
            "GDI disagreement, duplicate targets, HDR and unknown modes cannot authorize a clone matrix");

        using var matrix = new DesktopColorTransform(new FakeNative());
        matrix.Apply([Effect(key!, 40)], [key!]);
        Check(matrix.IsActive, "One logical effect covers the verified uniform SDR clone");
        matrix.Apply([Effect(key!, 40), Effect("extended", 40, enabled: false)], [key!, "extended"]);
        Check(!matrix.IsActive, "A neutral extended display prevents a global clone effect");
    }

    private static void CheckRecovery(string first, string second, float[] identity, float[] inverse, float[] gray)
    {
        const string session = "current logon and boot";
        var durable = new FakeRecovery();
        var crashed = new FakeNative { Stamp = session };
        // Simulate a host that disappeared after its exact native readback but before Dispose.
        new DesktopColorTransform(crashed, durable).Apply([Effect(first, 0)], [first]);
        Check(durable.Record?.VerifiedMatrix.AsSpan().SequenceEqual(gray) == true,
            "Crash recovery remembers the exact confirmed matrix");
        crashed.ReleaseExclusiveAccess();

        using var recovered = new DesktopColorTransform(crashed, durable);
        Check(!recovered.Recover([second]) && recovered.HasPendingRecovery && crashed.Writes == 1,
            "Recovery waits when the same matrix survives with a different active display set");
        crashed.Blocked = "Accessibility is active";
        Check(!recovered.Recover([first]) && recovered.HasPendingRecovery && crashed.Writes == 1,
            "A matching saved matrix cannot override accessibility");
        crashed.Blocked = null;
        Check(recovered.Recover([first]) && !recovered.HasPendingRecovery && durable.Record is null &&
            crashed.Writes == 2 && crashed.Current.AsSpan().SequenceEqual(identity),
            "An exact surviving matrix with the same eligible desktop is restored at startup");

        var record = new DesktopMatrixLease(session, [first], gray);
        var changed = new FakeNative { Current = inverse, Stamp = session };
        var foreign = new FakeRecovery { Record = record };
        using var leaveForeign = new DesktopColorTransform(changed, foreign);
        Check(leaveForeign.Recover([first]) && foreign.Record is null && changed.Writes == 0 &&
            changed.Current.AsSpan().SequenceEqual(inverse), "Startup recovery preserves a foreign matrix");

        var newLogon = new FakeNative { Current = gray, Stamp = "a different logon" };
        using var leaveStale = new DesktopColorTransform(newLogon, new FakeRecovery { Record = record });
        Check(leaveStale.Recover([first]) && newLogon.Writes == 0,
            "An unrelated logon's recovery record never authorizes writes");

        var unavailable = new FakeNative { Stamp = session };
        var unwritable = new FakeRecovery { WritesAtSave = _ => throw new IOException("Storage unavailable") };
        using var dontApply = new DesktopColorTransform(unavailable, unwritable);
        dontApply.Apply([Effect(first, 0)], [first]);
        Check(dontApply.Error is not null && unavailable.Writes == 0 && !unavailable.HasLock,
            "Desktop-wide writes are disabled when recovery storage is unavailable");

        var storageLost = new FakeNative { Stamp = session };
        var lostAfterApply = new FakeRecovery
        {
            WritesAtSave = lease =>
            {
                if (!lease.VerifiedMatrix.AsSpan().SequenceEqual(identity))
                    throw new IOException("Storage became unavailable");
            }
        };
        using var revertUnrecorded = new DesktopColorTransform(storageLost, lostAfterApply);
        revertUnrecorded.Apply([Effect(first, 0)], [first]);
        Check(revertUnrecorded.Error is not null && !revertUnrecorded.IsActive && storageLost.Writes == 2 &&
            storageLost.Current.AsSpan().SequenceEqual(identity),
            "A newly verified effect is immediately restored if its recovery record cannot be published");
    }

    private static DisplayEffect Effect(string key, int saturation, bool inverted = false, bool enabled = true) =>
        new(key, enabled, 100, 100, saturation, inverted);

    private static void CheckColor(float[] matrix, float[] rgba, float[] expected)
    {
        for (int column = 0; column < 5; column++)
        {
            float actual = matrix[20 + column];
            for (int row = 0; row < 4; row++)
                actual += rgba[row] * matrix[row * 5 + column];
            Check(MathF.Abs(expected[column] - actual) < 0.00001f, $"Unexpected color component {column}");
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class FakeNative : IDesktopColorTransformNative
    {
        public bool Available => true;
        public bool HasLock { get; private set; }
        public bool AllowLock { get; set; } = true;
        public uint? Session { get; set; } = 1;
        public bool DefaultDesktopHasInput { get; set; } = true;
        public string? Stamp { get; init; }
        public string? Blocked { get; set; }
        public Func<int, string?>? OnPreflight { get; init; }
        public string? ChangedAfterWrite { get; init; }
        public string? TopologyError(IReadOnlyCollection<string> activeOutputKeys) => ChangedAfterWrite;
        public bool FailWrite { get; set; }
        public bool LoseReadbackAfterWrite { get; set; }
        public bool CanRead { get; set; } = true;
        public int Writes { get; private set; }
        private int preflights;
        public float[] Current { get; set; } = new ColorTransformDemand(100, false).Matrix();

        public uint? LocalSession() => DefaultDesktopHasInput ? Session : null;
        public uint? LocalSessionForRestore() => Session;
        public string? SessionIdentity() => Stamp;
        public string? BlockReason(uint session, IReadOnlyCollection<string> activeOutputKeys) =>
            OnPreflight?.Invoke(++preflights) ?? Blocked;
        public bool HasExclusiveAccess() => HasLock = AllowLock;
        public void ReleaseExclusiveAccess() => HasLock = false;
        public float[]? Read() => CanRead ? Current.ToArray() : null;
        public bool Write(float[] matrix)
        {
            Writes++;
            if (FailWrite)
                return false;
            Current = matrix.ToArray();
            CanRead = !LoseReadbackAfterWrite;
            return true;
        }

        public void Dispose() { }
    }

    private sealed class FakeRecovery : IDesktopMatrixRecovery
    {
        public DesktopMatrixLease? Record { get; set; }
        public Action<DesktopMatrixLease>? WritesAtSave { get; set; }
        public DesktopMatrixLease? Read() => Record;
        public void Save(DesktopMatrixLease lease)
        {
            WritesAtSave?.Invoke(lease);
            Record = lease;
        }
        public void Clear() => Record = null;
    }
}
