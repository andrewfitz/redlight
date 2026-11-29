using System.Security.Cryptography;
using System.Text.Json;

namespace Redlight.Output;

internal sealed class HdrProfileSession : IDisposable
{
    private const string Prefix = "Redlight-HDR-";
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private readonly IHdrProfiles profiles;
    private readonly string directory;
    private readonly bool exclusive;
    private FileStream? writer;
    private readonly HashSet<string> yielded = new(Names);
    private Dictionary<string, Lease>? leases;
    internal static string DefaultDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Redlight", "State", "Hdr");
    internal const string JournalName = "ownership.json";
    private string JournalPath => Path.Combine(directory, JournalName);

    internal HdrProfileSession() : this(new WindowsHdrProfiles(),
        DefaultDirectory, exclusive: OperatingSystem.IsWindows())
    {
    }

    internal HdrProfileSession(IHdrProfiles profiles, string directory, bool exclusive = false)
    {
        this.profiles = profiles;
        this.directory = directory;
        this.exclusive = exclusive;
    }

    public void Dispose()
    {
        writer?.Dispose();
        writer = null;
    }

    internal string? Error { get; private set; }

    internal IReadOnlyCollection<string> PendingMonitors
    {
        get
        {
            return EnsureReadable() ? leases!.Keys.ToArray() : [];
        }
    }

    internal bool HasPendingRestore(string monitorPath) =>
        !EnsureReadable() || leases!.ContainsKey(monitorPath);

    internal void ResetInactive(IEnumerable<string> kept)
    {
        if (yielded.Count != 0)
        {
            var active = kept.ToHashSet(Names);
            yielded.RemoveWhere(path => !active.Contains(path));
        }
    }

    internal bool TryGetBaseline(HdrProfileTarget target, out byte[]? profile)
    {
        byte[]? result = null;
        bool available = Try(() =>
        {
            EnsureLoaded();
            var current = RequireOriginalTarget(target);
            result = ReadBaseline(GetBaseline(current, out _, cleanUp: false));
            return true;
        });
        profile = result;
        return available;
    }

    internal bool Apply(HdrProfileTarget target, Func<byte[]?, byte[]?> build)
    {
        string path = target.MonitorPath;
        return Try(() =>
        {
            EnsureLoaded(forWrite: true);
            var current = RequireOriginalTarget(target);
            string? baseline = GetBaseline(current, out string? active, cleanUp: true);
            var previous = leases!.GetValueOrDefault(path);

            byte[]? bytes = build(ReadBaseline(baseline));
            if (bytes is not { Length: >= 132 and <= WindowsHdrProfiles.MaximumProfileBytes })
                throw new IOException("The display has no usable HDR calibration profile.");

            string hash = Hash(bytes);
            var ownedActive = previous?.Owned.FirstOrDefault(candidate => Names.Equals(candidate.Name, active));
            if (ownedActive is not null && ownedActive.Hash == hash)
            {
                RequireOwned(ownedActive);
                KeepOnly(current, previous!, ownedActive);
                return true;
            }

            // Keep at most the active generation and the candidate. An interrupted installation
            // remains in the journal until recovery can inspect it.
            if (previous is not null && ownedActive is not null)
                KeepOnly(current, previous, ownedActive);

            var candidate = new Candidate(Prefix + Guid.NewGuid().ToString("N") + ".icc", hash);
            var lease = new Lease(baseline, ownedActive is null ? [candidate] : [ownedActive, candidate]);
            string stagedPath = Path.Combine(directory, candidate.Name);
            Update(path, lease);
            try
            {
                using (var staged = new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    staged.Write(bytes);
                profiles.Install(stagedPath);
                RequireOwned(candidate);

                current = RequireOriginalTarget(target);
                if (!Names.Equals(active, profiles.Default(current)))
                {
                    yielded.Add(path);
                    throw new IOException("Windows changed the active HDR color profile.");
                }
                profiles.AddAndSelect(current, candidate.Name);
                if (RequireTarget(path, requireHdr: true) != current || !Names.Equals(profiles.Default(current), candidate.Name))
                    throw new IOException("Windows did not confirm the requested HDR color profile.");
                KeepOnly(current, lease, candidate);
                return true;
            }
            catch (Exception error) when (IsExpected(error))
            {
                if (!Try(() => RestoreCore(path)))
                    throw new IOException($"{error.Message} HDR profile restoration is pending. {Error}");
                throw;
            }
            finally
            {
                File.Delete(stagedPath);
            }
        });
    }

    internal bool Restore(string monitorPath) => Try(() =>
    {
        EnsureLoaded();
        return RestoreCore(monitorPath);
    });

    internal bool Recover() => RestoreAll();

    internal bool RestoreAll() => Try(() =>
    {
        EnsureLoaded();
        string? failure = null;
        foreach (string path in leases!.Keys.ToArray())
        {
            if (!Restore(path))
                failure ??= Error;
        }
        if (failure is not null)
            throw new IOException(failure);
        return true;
    });

    private string? GetBaseline(HdrProfileTarget current, out string? active, bool cleanUp)
    {
        string path = current.MonitorPath;
        if (yielded.Contains(path))
            throw new IOException("Windows changed the active HDR color profile.");

        active = profiles.Default(current);
        if (leases!.TryGetValue(path, out var lease))
        {
            string? selected = active;
            if (lease.Owned.FirstOrDefault(candidate => Names.Equals(selected, candidate.Name)) is not { } candidate)
            {
                yielded.Add(path);
                if (cleanUp)
                    RestoreCore(path);
                throw new IOException("Windows changed the active HDR color profile.");
            }
            RequireOwned(candidate);
            return lease.Baseline;
        }

        if (active?.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) == true)
            throw new IOException("The active Redlight HDR color profile has no ownership record.");

        // An extended association becomes the default when it's the first one
        // in its scope, even if added without explicit selection. Only inspect
        // extended defaults so that separate standard profiles do not block HDR.
        if (active is null && profiles.Default(current, currentUser: false) is not null)
            throw new IOException("Windows has no unambiguous default HDR color profile.");
        return active;
    }

    private byte[]? ReadBaseline(string? baseline) => baseline is null ? null :
        profiles.Read(baseline) ?? throw new IOException("The default HDR color profile could not be read.");

    private HdrProfileTarget RequireOriginalTarget(HdrProfileTarget target)
    {
        var current = RequireTarget(target.MonitorPath, requireHdr: true);
        if (!Names.Equals(target.MonitorPath, current.MonitorPath) ||
            target.TargetAdapter != current.TargetAdapter || target.SourceId != current.SourceId)
            throw new IOException("Windows display topology changed before HDR profile activation.");
        if (!profiles.SupportsHardwareCalibration(current))
            throw new IOException("The display driver does not support MHC2 hardware calibration.");
        return current;
    }

    private HdrProfileTarget RequireTarget(string path, bool requireHdr)
    {
        var current = profiles.Resolve(path, requireHdr)
            ?? throw new IOException("The HDR display must be connected and individually addressable.");
        if (!profiles.UsesCurrentUserScope(current))
            throw new IOException("Open Windows Color Management (colorcpl), select this monitor on the Devices tab, " +
                "and select Use my settings for this device to enable per-user HDR profiles.");
        return current;
    }

    private bool RestoreCore(string path)
    {
        if (!leases!.TryGetValue(path, out var lease))
            return true;

        var current = RequireTarget(path, requireHdr: false);
        string? active = profiles.Default(current);
        var owned = lease.Owned.FirstOrDefault(candidate => Names.Equals(active, candidate.Name));
        if (owned is not null)
        {
            RequireOwned(owned);
            if (lease.Baseline is not null)
            {
                _ = ReadBaseline(lease.Baseline);
                if (RequireTarget(path, requireHdr: false) != current || !Names.Equals(profiles.Default(current), active))
                    throw new IOException("Windows changed the active HDR color profile during restoration.");
                profiles.Select(current, lease.Baseline);
                if (!Names.Equals(profiles.Default(current), lease.Baseline))
                    throw new IOException("Windows did not confirm the original HDR color profile.");
            }
        }

        foreach (var candidate in lease.Owned.OrderBy(candidate => Names.Equals(candidate.Name, active)))
            RemoveOwned(current, candidate, mayRemoveDefault: owned == candidate && lease.Baseline is null);

        Update(path, null);
        return true;
    }

    private void KeepOnly(HdrProfileTarget target, Lease lease, Candidate keep)
    {
        if (lease.Owned.Length == 1)
            return;
        foreach (var candidate in lease.Owned.Where(candidate => candidate != keep))
            RemoveOwned(target, candidate, mayRemoveDefault: false);
        Update(target.MonitorPath, lease with { Owned = [keep] });
    }

    private void RemoveOwned(HdrProfileTarget target, Candidate candidate, bool mayRemoveDefault)
    {
        // Resolve again before each display operation. LUID/source pairs can be reused
        // after hot-plug, and a user may select another calibration while we run.
        if (RequireTarget(target.MonitorPath, requireHdr: false) != target)
            throw new IOException("Windows display topology changed during HDR profile cleanup.");

        string? active = profiles.Default(target);
        bool removingDefault = Names.Equals(active, candidate.Name);
        if (removingDefault && !mayRemoveDefault)
            throw new IOException("The HDR color profile became active during cleanup.");

        if (profiles.Read(candidate.Name) is { } installed)
        {
            if (Hash(installed) != candidate.Hash)
                throw new IOException("The installed Redlight HDR color profile was changed outside Redlight.");

            // GetDisplayList omits extended associations, including inactive ones.
            // Explicitly remove the extended association before deleting our ICC.
            profiles.Remove(target, candidate.Name);
            string? expected = removingDefault ? null : active;
            if (RequireTarget(target.MonitorPath, requireHdr: false) != target ||
                !Names.Equals(profiles.Default(target), expected))
                throw new IOException("Windows changed the active HDR color profile during cleanup.");

            RequireOwned(candidate);
            profiles.Uninstall(candidate.Name);
            if (profiles.Read(candidate.Name) is not null)
                throw new IOException("Windows did not uninstall the HDR color profile.");
        }
        else if (removingDefault)
        {
            throw new IOException("The active Redlight HDR color profile could not be verified.");
        }
        File.Delete(Path.Combine(directory, candidate.Name));
    }

    private void RequireOwned(Candidate candidate)
    {
        if (profiles.Read(candidate.Name) is not { } installed || Hash(installed) != candidate.Hash)
            throw new IOException("The installed Redlight HDR color profile could not be verified.");
    }

    private bool EnsureReadable()
    {
        try
        {
            EnsureLoaded();
            return true;
        }
        catch (Exception error) when (IsExpected(error))
        {
            Error = error.Message;
            return false;
        }
    }

    private void EnsureLoaded(bool forWrite = false)
    {
        if (!Path.IsPathFullyQualified(directory))
            throw new IOException("The HDR profile recovery folder is unavailable.");

        // The existing desktop mutex is scoped to a Windows session, whereas WCS
        // current-user associations and the local profile directory span sessions.
        if (exclusive && writer is null && (forWrite || File.Exists(JournalPath)))
        {
            Directory.CreateDirectory(directory);
            try
            {
                writer = new FileStream(Path.Combine(directory, "ownership.lock"), FileMode.OpenOrCreate,
                    FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException error)
            {
                throw new IOException("Another Windows session owns HDR color profile changes.", error);
            }
            leases = null;
        }

        if (leases is not null)
            return;

        var entries = new Dictionary<string, Lease>(Names);
        if (Directory.Exists(directory))
        {
            try
            {
                using var file = File.OpenRead(JournalPath);
                if (file.Length is <= 0 or > 65536 ||
                    JsonSerializer.Deserialize<Dictionary<string, Lease>>(file) is not { Count: <= 128 } loaded)
                    throw new IOException("The HDR profile recovery journal is invalid.");
                foreach (var (path, lease) in loaded)
                {
                    if (path.Length is 0 or > 512 || lease is null || !ValidLease(lease) || !entries.TryAdd(path, lease))
                        throw new IOException("The HDR profile recovery journal is invalid.");
                }
            }
            catch (FileNotFoundException)
            {
            }
        }
        leases = entries;
    }

    private void Update(string path, Lease? lease)
    {
        var next = new Dictionary<string, Lease>(leases!, Names);
        if (lease is null)
            next.Remove(path);
        else
            next[path] = lease;

        if (next.Count == 0)
        {
            File.Delete(JournalPath);
            leases = next;
            return;
        }

        if (next.Count > 128 || (lease is not null && (path.Length is 0 or > 512 || !ValidLease(lease))))
            throw new IOException("The HDR profile recovery journal could not record this display.");

        Directory.CreateDirectory(directory);
        using (var file = new FileStream(JournalPath + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(file, next);
            file.Flush(flushToDisk: true);
        }
        File.Move(JournalPath + ".tmp", JournalPath, overwrite: true);
        leases = next;
    }

    private static bool ValidLease(Lease lease) =>
        (lease.Baseline is null || (lease.Baseline.Length is > 0 and <= 256 &&
            !lease.Baseline.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) &&
            !lease.Baseline.Contains('/') && !lease.Baseline.Contains('\\') && !lease.Baseline.Contains(':'))) &&
        lease.Owned is { Length: >= 1 and <= 2 } &&
        lease.Owned.All(candidate => candidate is { Name.Length: 49, Hash.Length: 64 } &&
            candidate.Name.StartsWith(Prefix, StringComparison.Ordinal) &&
            candidate.Name.EndsWith(".icc", StringComparison.Ordinal) &&
            Guid.TryParseExact(candidate.Name.AsSpan(Prefix.Length, 32), "N", out _) &&
            candidate.Hash.All(Uri.IsHexDigit));

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private bool Try(Func<bool> operation)
    {
        try
        {
            Error = null;
            return operation();
        }
        catch (Exception error) when (IsExpected(error))
        {
            Error = error.Message;
            return false;
        }
        finally
        {
            if (leases is { Count: 0 })
            {
                writer?.Dispose();
                writer = null;
            }
        }
    }

    private static bool IsExpected(Exception error) =>
        error is IOException or UnauthorizedAccessException or JsonException or EntryPointNotFoundException or
            DllNotFoundException;

    private sealed record Candidate(string Name, string Hash);
    private sealed record Lease(string? Baseline, Candidate[] Owned);
}

public sealed record HdrProfileRecoveryResult(int RestoredMonitors, int PendingMonitors, string? Error);

public static class HdrProfileRecovery
{
    public static bool HasRecoveryData => Path.IsPathFullyQualified(HdrProfileSession.DefaultDirectory) &&
        File.Exists(Path.Combine(HdrProfileSession.DefaultDirectory, HdrProfileSession.JournalName));

    // Call under the shared desktop writer lock after stopping the host.
    public static HdrProfileRecoveryResult Restore()
    {
        using var session = new HdrProfileSession();
        int before = session.PendingMonitors.Count;
        bool restored = session.Recover();
        string? error = session.Error;
        int after = session.PendingMonitors.Count;
        return new(before - after, after, restored ? null : error);
    }
}
