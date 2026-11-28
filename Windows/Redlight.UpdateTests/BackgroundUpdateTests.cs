using Redlight.Updates;

internal static class BackgroundUpdateTests
{
    internal static async Task Run(UpdateResult release)
    {
        var root = Directory.CreateTempSubdirectory("Redlight-Updates-");
        try
        {
            bool signed = false, verified = false;
            var operations = new List<string>();
            var response = new TaskCompletionSource<UpdateResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var current = release;
            int checks = 0;

            BackgroundUpdates New(bool defaultProfile) => new(root.FullName, defaultProfile,
                async token =>
                {
                    Interlocked.Increment(ref checks);
                    await response.Task.WaitAsync(token);
                    return current;
                },
                (mode, version, _) =>
                {
                    operations.Add(mode);
                    return Task.FromResult(mode == "Probe" ? signed : verified && version == release.AvailableVersion);
                }, version =>
                {
                    operations.Add($"Install {version}");
                    return true;
                });

            using (var custom = New(false))
            {
                custom.Start();
                Assert(checks == 0 && !custom.Snapshot.Checking, "No background discovery for test profiles.");
                var manual = custom.RequestCheck();
                Assert(ReferenceEquals(manual, custom.RequestCheck()) && custom.Snapshot.Checking,
                    "Manual and scheduled checks must share one request.");
                response.SetResult(release);
                await manual;
                Assert(custom.Snapshot.Status == "available" && !custom.TryInstallOnQuit() && operations.Count == 0,
                    "A manual check can badge a portable profile without running helpers.");
            }

            using (var host = New(true))
            {
                await host.RequestCheck();
                Assert(host.Snapshot.AvailableVersion == release.AvailableVersion && !host.Snapshot.CanInstallOnQuit &&
                    !host.TryInstallOnQuit() && operations.SequenceEqual(["Probe"]),
                    "Unsigned installed builds discover updates without staging.");
                signed = true;
                await host.RequestCheck();
                Assert(host.Snapshot.CanInstallOnQuit && host.Snapshot.StagedVersion is null && !host.TryInstallOnQuit(),
                    "A failed payload verification cannot authorize install.");
                verified = true;
                await host.RequestCheck();
                Assert(host.Snapshot.StagedVersion == release.AvailableVersion, "A verified package becomes ready.");
                current = release with { Status = UpdateStatus.Failed, AvailableVersion = null, ReleasePage = null };
                await host.RequestCheck();
                Assert(host.TryInstallOnQuit() && operations[^1] == $"Install {release.AvailableVersion}",
                    "A transient metadata failure preserves the authenticated queued release.");
                host.SetAutomatic(false);
                Assert(!host.TryInstallOnQuit(), "Opting out disarms a previously staged install.");
            }
            current = release;
            using (var restarted = New(true))
            {
                operations.Clear();
                await restarted.RequestCheck();
                Assert(!restarted.Snapshot.Automatic && restarted.Snapshot.AvailableVersion == release.AvailableVersion &&
                    operations.SequenceEqual(["Probe"]), "Opt-out survives restart while background discovery stays active.");
            }
        }
        finally { root.Delete(recursive: true); }
    }

    private static void Assert(bool value, string reason)
    {
        if (!value) throw new InvalidOperationException(reason);
    }
}
