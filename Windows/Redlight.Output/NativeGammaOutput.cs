using Redlight.Engine;

namespace Redlight.Output;

internal static class GammaRamp
{
    internal const int Samples = 256;
    internal const int Words = 3 * Samples;

    internal static bool IsUsableBaseline(ushort[] ramp)
    {
        if (ramp.Length != Words)
            return false;

        for (int offset = 0; offset < ramp.Length; offset += Samples)
        {
            if (ramp[offset] >= ramp[offset + Samples - 1])
                return false;

            for (int i = 1; i < Samples; i++)
            {
                if (ramp[offset + i] < ramp[offset + i - 1])
                    return false;
            }
        }

        return true;
    }

    internal static ushort[] Compose(ushort[]? baseline, float intensity, float whitepoint, bool inverted)
    {
        var result = new ushort[Words];
        float reduction = 1 - whitepoint;
        float[] gains = [1, intensity, Math.Max(0, 2 * intensity - 1)];
        for (int channel = 0; channel < gains.Length; channel++)
        {
            int offset = channel * Samples;
            for (int i = 0; i < Samples; i++)
            {
                float position = (float)i / (Samples - 1);
                float sample = baseline is null
                    ? (inverted ? 1 - position : position)
                    : (float)baseline[offset + (inverted ? Samples - 1 - i : i)] / ushort.MaxValue;
                float oneMinusSample = 1 - sample;
                float output = gains[channel] * (sample * (whitepoint + reduction * oneMinusSample * oneMinusSample));
                result[offset + i] = (ushort)Math.Round((double)Math.Clamp(output, 0, 1) * ushort.MaxValue,
                    MidpointRounding.AwayFromZero);
            }
        }
        return result;
    }
}

internal interface IGammaEndpoint : IDisposable
{
    string Context { get; }
    bool Eligible => true;
    string? MonitorPath => null;
    string? CalibrationContext => null;
    ushort[]? Read();
    bool Write(ushort[] ramp);
}

internal sealed class NativeGammaOutput(Func<string, IGammaEndpoint?> open,
    Func<IDisposable?>? acquire = null, GammaOwnershipJournal? journal = null, Func<string, IGammaEndpoint?>? openForRestore = null) : IDisposable
{
    internal const string OptInVariable = "REDLIGHT_WINDOWS_SDR_GAMMA";
    private readonly Dictionary<string, GammaLease> leases = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Context, DisplayEffect Effect)> rejected = new(StringComparer.OrdinalIgnoreCase);

    private IDisposable? exclusive;
    private IDisposable? journalGuard;

    internal NativeGammaOutput() : this(GammaWindowsEndpoint.Open, GammaWindowsEndpoint.AcquireExclusive,
        GammaOwnershipJournal.ForCurrentUser(), GammaWindowsEndpoint.OpenForRestore) { }

    internal IReadOnlyList<string> Recover()
    {
        try
        {
            if (AcquireOwnership(out _))
            {
                foreach (var source in leases.Keys.ToArray())
                    TryRestore(source, out _);
            }
            return leases.Keys.ToArray();
        }
        finally
        {
            ReleaseIfIdle();
        }
    }

    internal IEnumerable<string> RetainedSources => leases.Keys;

    internal bool HasRetainedLease(string source) => leases.ContainsKey(source);

    // Pending includes both verified ramps and previous writes whose readback is unavailable.
    internal bool HasPendingRestore(string source) =>
        leases.TryGetValue(source, out var lease) && !lease.Dormant;

    internal bool TryApply(string source, DisplayEffect effect, out string detail)
    {
        if (!effect.Enabled || (effect.Color >= 100 && effect.Whitepoint >= 100 && !effect.Inverted))
            return Restore(source, out detail);

        if (effect.Saturation < 100)
        {
            bool restored = Restore(source, out detail);
            if (restored)
                detail = "A gamma ramp cannot change saturation.";
            return false;
        }

        try
        {
            return AcquireOwnership(out detail) && TryWrite(source, effect, out detail);
        }
        finally
        {
            ReleaseIfIdle();
        }
    }

    private bool AcquireOwnership(out string detail)
    {
        detail = "";
        if (acquire is not null && exclusive is null && (exclusive = acquire()) is null)
        {
            detail = "Another Redlight gamma writer is active in this session.";
            return false;
        }

        if (journal is null || journalGuard is not null)
            return true;

        var guard = journal.Acquire();
        if (guard is null)
        {
            detail = "The SDR gamma recovery journal is busy or inaccessible.";
            return false;
        }

        var snapshot = journal.Read();
        if (snapshot is null)
        {
            guard.Dispose();
            detail = "The SDR gamma recovery journal could not be authenticated or read.";
            return false;
        }

        journalGuard = guard;
        foreach (var item in snapshot)
            leases.Add(item.Key, item.Value);
        return true;
    }

    private bool TryWrite(string source, DisplayEffect effect, out string detail)
    {
        using var endpoint = open(source);
        if (endpoint is null)
        {
            detail = "No eligible local SDR gamma context.";
            return false;
        }

        if (leases.TryGetValue(source, out var lease))
        {
            if (!Equals(lease.Context, endpoint.Context))
            {
                if (!CheckChangedContext(source, endpoint, lease, out detail))
                    return false;
                lease = null;
            }
            else
                leases[source] = lease = lease with { Dormant = false };
            if (lease?.Recovery == true)
            {
                if (TryRestore(source, out detail))
                    detail = "Recovered the previous SDR gamma baseline.";
                return false;
            }
        }

        if (!endpoint.Eligible)
        {
            detail = "The display path is ineligible for SDR gamma.";
            return false;
        }

        if (rejected.TryGetValue(source, out var previous) && previous == (endpoint.Context, effect))
        {
            if (TryRestore(source, out detail))
                detail = "The gamma context declined a previous change.";
            return false;
        }

        if (endpoint.MonitorPath is string target &&
            !string.Equals(effect.Key, "windows:monitor:" + target, StringComparison.OrdinalIgnoreCase))
        {
            if (TryRestore(source, out detail))
                detail = "The gamma path does not match the requested display.";
            return false;
        }

        var current = endpoint.Read();
        if (current is null)
        {
            detail = "Gamma readback is unavailable.";
            return false;
        }

        if (lease is not null && !Same(current, lease.Owned) && !Same(current, lease.Baseline))
        {
            rejected[source] = (endpoint.Context, effect);
            ForgetLease(source, lease, "The active ramp changed outside Redlight.", out detail);
            return false;
        }

        if (lease is null && !GammaRamp.IsUsableBaseline(current))
        {
            detail = "The driver did not return a usable calibration baseline.";
            return false;
        }

        var baseline = lease?.Baseline ?? current;
        float color = (float)(Math.Clamp(effect.Color, 0, 100) / 100);
        float whitepoint = (float)(0.25 + 0.75 * (Math.Clamp(effect.Whitepoint, 0, 100) / 100.0));
        var requested = GammaRamp.Compose(baseline, color, whitepoint, effect.Inverted);
        if (Same(current, requested))
        {
            detail = lease is null ? "The baseline already matches the requested ramp." : "Gamma readback matches.";
            return true;
        }

        var candidate = new GammaLease(endpoint.Context, baseline, requested,
            Same(current, baseline) ? null : current) { CalibrationContext = endpoint.CalibrationContext };
        if (!Commit(source, candidate))
        {
            detail = "The SDR gamma recovery journal could not be saved.";
            return false;
        }

        // Check again after the durable commit. Recovery can distinguish a crash on
        // either side of the write by checking the exact previous and requested samples.
        using var confirmed = open(source);
        if (confirmed is null || !Equals(endpoint.Context, confirmed.Context) || !Same(confirmed.Read(), current))
        {
            if (!Commit(source, lease))
                leases[source] = candidate with { Recovery = true };
            detail = "The gamma context or baseline changed before writing.";
            return false;
        }

        bool accepted = confirmed.Write(requested);
        using var afterWrite = open(source);
        if (afterWrite is not null && Equals(candidate.Context, afterWrite.Context) &&
            accepted && Same(afterWrite.Read(), requested))
        {
            leases[source] = candidate with { Previous = null };
            rejected.Remove(source);
            detail = "Gamma write and digital readback match.";
            return true;
        }

        rejected[source] = (endpoint.Context, effect);
        leases[source] = candidate with { Recovery = true };
        var restore = TryRestore(source, out var restoreDetail);
        detail = restore ? "The driver did not verify the requested gamma ramp." : restoreDetail;
        return false;
    }

    internal bool IsRejected(string source, DisplayEffect effect) =>
        rejected.TryGetValue(source, out var entry) && entry.Effect == effect;

    internal void ClearRejections() => rejected.Clear();
    internal void ClearRejection(string source) => rejected.Remove(source);

    internal bool Restore(string source, out string detail)
    {
        ClearRejection(source);
        bool restored = TryRestore(source, out detail);
        ReleaseIfIdle();
        return restored;
    }

    private bool TryRestore(string source, out string detail)
    {
        detail = "";
        if (!leases.TryGetValue(source, out var lease))
            return true;

        using var endpoint = (openForRestore ?? open)(source);
        if (endpoint is null)
        {
            detail = "The previous gamma context is unavailable for restoration.";
            return false;
        }

        if (!Equals(lease.Context, endpoint.Context))
        {
            return CheckChangedContext(source, endpoint, lease, out detail) || !endpoint.Eligible;
        }

        leases[source] = lease = lease with { Dormant = false };
        var current = endpoint.Read();
        if (current is null)
        {
            detail = "Gamma readback is unavailable for restoration.";
            return false;
        }

        if (Same(current, lease.Baseline))
        {
            return ForgetLease(source, lease, "", out detail);
        }

        if (!Same(current, lease.Owned) && !Same(current, lease.Previous))
        {
            return ForgetLease(source, lease, "The active ramp changed outside Redlight.", out detail);
        }

        using var confirmed = (openForRestore ?? open)(source);
        if (confirmed is null || !Equals(lease.Context, confirmed.Context) || !Same(confirmed.Read(), current))
        {
            detail = "The gamma context or active ramp changed before restoration.";
            return false;
        }

        confirmed.Write(lease.Baseline);
        using var afterRestore = (openForRestore ?? open)(source);
        if (afterRestore is not null && Equals(lease.Context, afterRestore.Context) &&
            Same(afterRestore.Read(), lease.Baseline))
        {
            return ForgetLease(source, lease, "", out detail);
        }

        detail = "Baseline gamma restoration could not be verified.";
        return false;
    }

    private bool ForgetLease(string source, GammaLease lease, string reason, out string detail)
    {
        detail = reason;
        if (Commit(source, null))
            return true;

        leases[source] = lease with { Dormant = true, Recovery = true };
        detail = "The SDR gamma state is clear, but recovery data could not be retired.";
        return false;
    }

    private bool Commit(string source, GammaLease? lease)
    {
        if (journal is not null)
        {
            var snapshot = new Dictionary<string, GammaLease>(leases, StringComparer.OrdinalIgnoreCase);
            if (lease is null)
                snapshot.Remove(source);
            else
                snapshot[source] = lease;
            if (!journal.Write(snapshot))
                return false;
        }

        if (lease is null)
            leases.Remove(source);
        else
            leases[source] = lease;
        return true;
    }

    private bool CheckChangedContext(string source, IGammaEndpoint endpoint, GammaLease lease, out string detail)
    {
        // A mode or profile change can leave old samples active on an eligible SDR path.
        // Never restore across contexts, or stack a second effect over possibly owned samples.
        var current = endpoint.Eligible ? endpoint.Read() : null;
        if (current is not null && !Same(current, lease.Owned) && !Same(current, lease.Previous))
            return ForgetLease(source, lease, "The previous gamma context was retired.", out detail);

        leases[source] = lease with { Dormant = !endpoint.Eligible };
        detail = endpoint.Eligible ? "The previous gamma context changed and its ramp may still be active." :
            "The previous gamma context is currently ineligible.";
        return false;
    }

    private static bool Same(ushort[]? first, ushort[]? second) =>
        first is not null && second is not null && first.AsSpan().SequenceEqual(second);

    private void ReleaseIfIdle()
    {
        if (leases.Count == 0)
            ReleaseExclusive();
    }

    private void ReleaseExclusive()
    {
        journalGuard?.Dispose();
        journalGuard = null;
        exclusive?.Dispose();
        exclusive = null;
    }

    public void Dispose()
    {
        try
        {
            foreach (var source in leases.Keys.ToArray())
                Restore(source, out _);
        }
        finally
        {
            ReleaseExclusive();
        }
    }
}
