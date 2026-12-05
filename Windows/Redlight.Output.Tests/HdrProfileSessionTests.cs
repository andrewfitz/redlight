using Redlight.Output;

internal static class HdrProfileSessionTests
{
    private const string Monitor = "test-monitor-device-path";
    private const string Calibration = "calibration.icc";
    private const string Foreign = "foreign.icc";
    private static readonly HdrProfileTarget Target = new(Monitor, new(55, 0), 1);

    internal static void Run()
    {
        Require(WindowsHdrProfiles.IsMissingAssociation(unchecked((int)0x800707DF)) &&
                !WindowsHdrProfiles.IsMissingAssociation(unchecked((int)0x80070005)) &&
                !WindowsHdrProfiles.IsMissingAssociation(unchecked((int)0x80070002)) &&
                !WindowsHdrProfiles.IsMissingAssociation(unchecked((int)0x80070490)),
            "Accept only WCS's missing-association result during cleanup");

        Require(WindowsHdrProfiles.IsMissingDefault(unchecked((int)0x80070002)) &&
            WindowsHdrProfiles.IsMissingDefault(unchecked((int)0x80070490)) &&
            !WindowsHdrProfiles.IsMissingDefault(unchecked((int)0x80070005)) &&
            !WindowsHdrProfiles.IsMissingDefault(0), "Recognize empty Windows defaults without suppressing policy errors");

        WithProfiles((api, session, directory) =>
        {
            Require(session.TryGetBaseline(Target, out var baseline) && baseline!.SequenceEqual(Bytes(1)),
                "Read baseline calibration");
            Apply(session, 2);
            string first = api.Active!;
            Apply(session, 2);
            Require(api.Active == first && api.Installs == 1, "No replacement for identical effect");
            Apply(session, 3);
            Require(api.Active != first && !api.Files.ContainsKey(first) && !api.Associated.Contains(first),
                "Remove previous generation and its extended association using the explicit extended removal");

            api.Connected = false;
            var restarted = new HdrProfileSession(api, directory);
            Require(!restarted.Recover() && restarted.HasPendingRestore(Monitor), "Keep a detached lease");
            api.Connected = true;
            api.Hdr = false;
            api.Address = Target with { SourceId = 4 };
            Require(restarted.Recover() && api.Active == Calibration && api.Files.Count == 1,
                "Restore with fresh topology after HDR switches off");
            Require(!File.Exists(Path.Combine(directory, HdrProfileSession.JournalName)), "Remove resolved journal");
        });

        WithProfiles((api, session, _) =>
        {
            Apply(session, 2);
            api.Files[Foreign] = Bytes(9);
            api.Associated.Add(Foreign);
            api.Active = Foreign;
            Require(!session.Apply(Target, _ => Bytes(3)) && api.Active == Foreign &&
                api.Files.Count == 2 && !session.HasPendingRestore(Monitor), "Yield when Windows selects a foreign profile");
            Require(!session.Apply(Target, _ => Bytes(4)) && api.Active == Foreign, "Do not reapply during the same demand");
            session.ResetInactive([]);
            Require(session.Apply(Target, baseline => baseline!.SequenceEqual(Bytes(9)) ? Bytes(4) : null),
                "A later session starts from the new calibration");
            Require(session.Restore(Monitor) && api.Active == Foreign, "Restore the new calibration");
        });

        WithProfiles((api, session, _) =>
        {
            api.Active = null;
            api.Associated.Clear();
            api.Files.Clear();
            Require(session.TryGetBaseline(Target, out var empty) && empty is null, "Identify absent default");
            Apply(session, 2, null);
            Require(session.Restore(Monitor) && api.Active is null && api.Associated.Count == 0 &&
                api.Files.Count == 0, "Restore the unassociated driver default");
            api.SystemDefault = Calibration;
            Require(!session.TryGetBaseline(Target, out byte[]? _), "Reject an inherited or ambiguous system calibration");
            api.SystemDefault = null;
            api.Mhc2 = false;
            Require(!session.Apply(Target, _ => Bytes(2)) && api.Installs == 1, "Do not install on an unsupported driver");
            api.UserScope = false;
            Require(!session.Apply(Target, _ => Bytes(2)) && api.Installs == 1, "Preserve system scope");
        });

        WithProfiles((api, session, directory) =>
        {
            api.InstallFails = true;
            Require(!session.Apply(Target, _ => Bytes(2)) && api.Active == Calibration &&
                !session.HasPendingRestore(Monitor), "Policy-denied install leaves original calibration intact");
            api.InstallFails = false;
            api.FailAfterSelecting = true;
            Require(!session.Apply(Target, _ => Bytes(2)) && api.Active == Calibration && api.Files.Count == 1,
                "Restore after activation partly succeeds");
            api.FailAfterSelecting = false;
            api.SimulateExit = true;
            try
            {
                session.Apply(Target, _ => Bytes(2));
                throw new InvalidOperationException("Expected simulated abrupt host exit");
            }
            catch (SimulatedExit)
            {
            }
            api.SimulateExit = false;
            Require(api.Active != Calibration && new HdrProfileSession(api, directory).Recover() &&
                api.Active == Calibration && api.Files.Count == 1, "Recover after process terminates during selection");
        });

        WithProfiles((api, session, _) =>
        {
            Apply(session, 2);
            api.Files[api.Active!] = Bytes(9);
            Require(!session.Restore(Monitor) && session.HasPendingRestore(Monitor) && api.Active != Calibration,
                "Defer when an installed temporary profile is modified outside Redlight");
        });

        WithProfiles((api, session, directory) =>
        {
            Apply(session, 2);
            string owned = api.Active!;
            api.RemoveDenied = true;
            Require(!session.Restore(Monitor) && api.Active == Calibration && session.HasPendingRestore(Monitor) &&
                api.Files.ContainsKey(owned) && api.Associated.Contains(owned), "Do not uninstall after disassociation is denied");
            api.RemoveDenied = false;
            api.UninstallDenied = true;
            Require(!session.Restore(Monitor) && api.Files.ContainsKey(owned) && !api.Associated.Contains(owned),
                "Keep the installed candidate when uninstall is interrupted");
            api.UninstallDenied = false;
            using var restarted = new HdrProfileSession(api, directory);
            Require(restarted.Recover() && api.Active == Calibration && !api.Files.ContainsKey(owned),
                "Recover an installed profile whose extended association is already absent");
        });

        WithProfiles((api, _, directory) =>
        {
            using var first = new HdrProfileSession(api, directory, exclusive: true);
            Apply(first, 2);
            using var second = new HdrProfileSession(api, directory, exclusive: true);
            Require(!second.Recover() && api.Active != Calibration, "Concurrent Windows session preserves live ownership");
            first.Dispose();
            Require(second.Recover() && api.Active == Calibration, "Recover when the writer's ownership handle closes");
        });

        Console.WriteLine("HDR profile ownership, restoration, fallback and crash recovery verified.");
    }

    private static void WithProfiles(Action<Profiles, HdrProfileSession, string> test)
    {
        string directory = Path.Combine(Path.GetTempPath(), "redlight-hdr-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var api = new Profiles();
            test(api, new HdrProfileSession(api, directory), directory);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    private static void Apply(HdrProfileSession session, int value, int? baseline = 1)
    {
        Require(session.Apply(Target, original => baseline is int expected
            ? original!.SequenceEqual(Bytes(expected)) ? Bytes(value) : null
            : original is null ? Bytes(value) : null), session.Error ?? "Apply using the original calibration");
    }

    private static byte[] Bytes(int value) => Enumerable.Repeat((byte)value, 132).ToArray();

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class SimulatedExit : Exception;

    private sealed class Profiles : IHdrProfiles
    {
        internal bool Connected = true, Hdr = true, UserScope = true, Mhc2 = true;
        internal bool InstallFails, FailAfterSelecting, SimulateExit, RemoveDenied, UninstallDenied;
        internal int Installs;
        internal string? Active = Calibration;
        internal string? SystemDefault;
        internal HdrProfileTarget Address = Target;
        internal Dictionary<string, byte[]> Files { get; } = new() { [Calibration] = Bytes(1) };
        internal HashSet<string> Associated { get; } = new() { Calibration };

        public HdrProfileTarget? Resolve(string monitorPath, bool requireHdr) =>
            monitorPath == Monitor && Connected && (Hdr || !requireHdr) ? Address : null;
        public bool UsesCurrentUserScope(HdrProfileTarget target) => UserScope;
        public bool SupportsHardwareCalibration(HdrProfileTarget target) => Mhc2;
        public string? Default(HdrProfileTarget target, bool currentUser = true) => currentUser ? Active : SystemDefault;
        public byte[]? Read(string profileName) => Files.GetValueOrDefault(profileName);

        public void Install(string fullPath)
        {
            if (InstallFails)
                throw new IOException("Profile installation denied.");
            Files.Add(Path.GetFileName(fullPath), File.ReadAllBytes(fullPath));
            Installs++;
        }

        public void AddAndSelect(HdrProfileTarget target, string profileName)
        {
            Associated.Add(profileName);
            Select(target, profileName);
            if (SimulateExit)
                throw new SimulatedExit();
            if (FailAfterSelecting)
                throw new IOException("Profile activation failed after selection.");
        }

        public void Select(HdrProfileTarget target, string profileName) => Active = profileName;

        public void Remove(HdrProfileTarget target, string profileName)
        {
            if (RemoveDenied)
                throw new IOException("ICC disassociation denied.");
            Associated.Remove(profileName);
            if (Active == profileName)
                Active = Associated.FirstOrDefault();
        }

        public void Uninstall(string profileName)
        {
            if (UninstallDenied)
                throw new IOException("ICC uninstall denied.");
            if (Associated.Contains(profileName))
                throw new IOException("Uninstall attempted before removing the extended association.");
            Files.Remove(profileName);
        }
    }
}
