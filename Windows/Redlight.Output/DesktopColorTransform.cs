using Redlight.Engine;
using Redlight.MonitorEffects;
using System.Text.Json;

namespace Redlight.Output;

internal readonly record struct ColorTransformDemand(double Saturation, bool Inverted, double Color = 100, double Whitepoint = 100)
{
    internal bool IsNeutral => Color == 100 && Whitepoint == 100 && Saturation == 100 && !Inverted;

    internal static ColorTransformDemand For(DisplayEffect effect) => effect.Enabled
        ? new(Math.Clamp(effect.Saturation, 0, 100), effect.Inverted, Math.Clamp(effect.Color, 0, 100),
            Math.Clamp(effect.Whitepoint, 0, 100))
        : new(100, effect.Inverted);

    internal float[] Matrix()
    {
        var matrix = new float[MonitorColorMatrix.CoefficientCount];
        MonitorColorMatrix.Write(new DisplayEffect("", true, Color, Whitepoint, Saturation, Inverted), matrix);
        return matrix;
    }
}

internal interface IDesktopColorTransformNative : IDisposable
{
    bool Available { get; }
    uint? LocalSession();
    uint? LocalSessionForRestore();
    string? SessionIdentity() => null;
    string? BlockReason(uint session, IReadOnlyCollection<string> activeOutputKeys);
    string? TopologyError(IReadOnlyCollection<string> activeOutputKeys);
    bool HasExclusiveAccess();
    void ReleaseExclusiveAccess();
    float[]? Read();
    bool Write(float[] matrix);
}

internal sealed class DesktopColorTransform(IDesktopColorTransformNative native, IDesktopMatrixRecovery? recovery = null) : IDisposable
{
    private static readonly float[] Identity = new ColorTransformDemand(100, false).Matrix();
    private uint? ownerSession;
    private DesktopMatrixLease? lease;
    private float[]? owned;
    private float[]? unverified;
    private bool disposed;
    private bool locked;
    private bool recoveryChecked;
    private bool savedRecord;

    internal bool Available => native.Available && (recovery is null || native.SessionIdentity() is not null);
    internal bool HasPendingRestore => owned is not null || unverified is not null;
    internal bool HasPendingRecovery => savedRecord && !recoveryChecked;
    internal bool IsActive => owned is not null && Error is null;
    internal string? Error { get; private set; }

    internal bool Recover(IReadOnlyCollection<string> activeOutputKeys)
    {
        if (recovery is null || recoveryChecked)
            return true;

        Error = null;
        try
        {
            var record = recovery.Read();
            savedRecord = record is not null;
            if (record is null)
                return recoveryChecked = true;

            if (native.LocalSession() is not uint session || native.SessionIdentity() is not { } stamp)
            {
                Error = "Redlight cannot yet verify the desktop session for color transform recovery.";
                return false;
            }
            if (!string.Equals(stamp, record.Session, StringComparison.Ordinal))
                return ClearRecovery();

            if (native.BlockReason(session, activeOutputKeys) is { } block)
            {
                Error = block;
                return false;
            }
            if (!native.HasExclusiveAccess())
            {
                Error = "Another Redlight desktop-wide color transform is active.";
                return false;
            }

            try
            {
                var current = native.Read();
                if (current is null)
                {
                    Error = "Windows could not read the desktop color transform for recovery.";
                    return false;
                }
                if (!Matches(current, record.VerifiedMatrix) || Matches(current, Identity))
                    return ClearRecovery();

                if (!record.OutputKeys.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(activeOutputKeys))
                {
                    Error = "The active displays changed. Redlight cannot verify its previous desktop color transform.";
                    return false;
                }
                if (native.LocalSession() != session || native.BlockReason(session, activeOutputKeys) is not null ||
                    !Matches(native.Read(), current) || !native.Write(Identity) || !Matches(native.Read(), Identity))
                {
                    Error = "Windows did not confirm recovery of the previous desktop color transform.";
                    return false;
                }
                return ClearRecovery();
            }
            finally
            {
                native.ReleaseExclusiveAccess();
            }
        }
        catch (Exception error) when (IsRecoveryError(error))
        {
            savedRecord = true;
            Error = "Redlight could not read or clear its saved desktop color state.";
            return false;
        }
    }

    internal void Apply(IReadOnlyList<DisplayEffect> effects, IReadOnlyCollection<string> activeOutputKeys)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        Error = null;
        if (!Recover(activeOutputKeys))
            return;
        var demand = effects.Select(ColorTransformDemand.For).FirstOrDefault(value => !value.IsNeutral,
            new ColorTransformDemand(100, false));
        if (demand.IsNeutral)
        {
            Restore();
            return;
        }

        var requestedKeys = effects.Select(effect => effect.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (requestedKeys.Count != effects.Count || requestedKeys.Count == 0 ||
            !requestedKeys.SetEquals(activeOutputKeys) || effects.Any(effect => ColorTransformDemand.For(effect) != demand))
        {
            Restore("The desktop-wide filter requires matching effects on every active display.");
            return;
        }

        if (!native.Available || native.LocalSession() is not uint session)
        {
            Restore("Desktop-wide color transforms require a supported local Windows desktop.");
            return;
        }
        if (ownerSession is uint owner && owner != session)
        {
            Restore("The desktop changed while a color transform was active.");
            return;
        }
        if (lease is not null && !requestedKeys.SetEquals(lease.OutputKeys))
        {
            Restore();
            if (HasPendingRestore || Error is not null)
                return;
        }

        var blockReason = native.BlockReason(session, activeOutputKeys);
        if (blockReason is not null)
        {
            Restore(blockReason);
            return;
        }
        if (!locked)
        {
            locked = native.HasExclusiveAccess();
            if (!locked)
            {
                Error = "Another Redlight desktop-wide color transform is active.";
                return;
            }
        }

        var current = native.Read();
        if (Matches(current, unverified))
        {
            owned = unverified;
            unverified = null;
            if (!SaveRecovery(owned!))
            {
                Restore(Error);
                return;
            }
        }
        var previous = owned ?? Identity;
        if (!Matches(current, previous) && !Matches(current, Identity))
        {
            Error = "Windows is using another desktop-wide color transform, or its state could not be read.";
            if (current is not null || !HasPendingRestore)
            {
                if (current is not null && lease is not null)
                    ClearRecovery();
                ForgetOwnership();
            }
            return;
        }

        var requested = demand.Matrix();
        if (Matches(current, requested))
            return;

        if (recovery is not null && lease is null)
        {
            if (native.SessionIdentity() is not { } stamp)
            {
                Restore("Redlight could not verify the desktop session for crash recovery.");
                return;
            }
            lease = new(stamp, requestedKeys.ToArray(), Identity);
            if (!SaveRecovery(Identity))
            {
                Restore(Error);
                return;
            }
        }

        // Topology and accessibility can change between preflight and a new write.
        blockReason = native.BlockReason(session, activeOutputKeys);
        if (blockReason is not null)
        {
            Restore(blockReason);
            return;
        }
        if (native.LocalSession() != session || !Matches(native.Read(), current))
        {
            Restore("The desktop color state changed before the transform could be applied.");
            return;
        }

        if (!native.Write(requested))
        {
            // A failed setter cannot establish ownership. Restore only a previously verified matrix.
            Restore("Windows could not apply the desktop-wide color transform.");
            return;
        }

        if (native.LocalSession() != session)
        {
            unverified = requested;
            ownerSession = session;
            Error = "The local desktop changed before Redlight could confirm the color transform.";
            return;
        }

        var readback = native.Read();
        if (readback is null)
        {
            // A successful setter may have taken effect even when readback is temporarily unavailable.
            // Require a future exact read before claiming or restoring the requested matrix.
            unverified = requested;
            ownerSession = session;
        }
        if (Matches(readback, requested))
        {
            owned = requested;
            unverified = null;
            ownerSession = session;
            if (!SaveRecovery(requested))
                Restore(Error);
            else if (native.TopologyError(activeOutputKeys) is { } changed)
                Restore(changed);
            return;
        }
        Restore("Windows did not confirm the desktop-wide color transform.");
    }

    private void Restore(string? reason = null)
    {
        Error = reason;
        if (HasPendingRestore)
        {
            if (native.LocalSessionForRestore() != ownerSession)
            {
                Error = "The local desktop is unavailable, so the previous color transform could not be restored.";
                return;
            }
            var current = native.Read();
            if (current is null)
            {
                Error = "Windows could not read the desktop color transform before restoring it.";
                return;
            }
            if (Matches(current, owned) || Matches(current, unverified))
            {
                // Read before writing so a later change made by Windows or another app is preserved.
                if (native.LocalSessionForRestore() != ownerSession ||
                    !Matches(native.Read(), current) || !native.Write(Identity) || !Matches(native.Read(), Identity))
                {
                    Error = "Windows did not confirm restoration of the desktop color transform.";
                    return;
                }
            }
        }
        if (lease is not null)
            ClearRecovery();
        ForgetOwnership();
    }

    private void ForgetOwnership()
    {
        owned = null;
        unverified = null;
        ownerSession = null;
        lease = null;
        if (locked)
        {
            native.ReleaseExclusiveAccess();
            locked = false;
        }
    }

    private bool SaveRecovery(float[] matrix)
    {
        if (recovery is null || lease is null)
            return true;

        try
        {
            var updated = lease with { VerifiedMatrix = matrix };
            recovery.Save(updated);
            lease = updated;
            return true;
        }
        catch (Exception error) when (IsRecoveryError(error))
        {
            Error = "Redlight could not save its desktop color state for crash recovery.";
            return false;
        }
    }

    private bool ClearRecovery()
    {
        try
        {
            recovery?.Clear();
            savedRecord = false;
            return recoveryChecked = true;
        }
        catch (Exception error) when (IsRecoveryError(error))
        {
            Error = "Redlight could not clear its saved desktop color state.";
            recoveryChecked = false;
            savedRecord = true;
            return false;
        }
    }

    private static bool IsRecoveryError(Exception error) =>
        error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException;

    private static bool Matches(float[]? actual, float[]? expected) =>
        actual is not null && expected is not null && actual.AsSpan().SequenceEqual(expected);

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        if (!HasPendingRecovery || HasPendingRestore)
            Restore();
        ForgetOwnership();
        native.Dispose();
    }
}
