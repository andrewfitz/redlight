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
            var cleaned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var current = release;
            var clock = new TestClock();
            int checks = 0;

            BackgroundUpdates New(bool defaultProfile, bool installedCopy = true) => new(root.FullName, defaultProfile,
                async token =>
                {
                    Interlocked.Increment(ref checks);
                    await response.Task.WaitAsync(token);
                    return current;
                },
                (mode, version, _) =>
                {
                    operations.Add(mode);
                    if (mode == "Cleanup")
                        cleaned.TrySetResult();
                    return Task.FromResult(mode switch
                    {
                        "Probe" => signed,
                        "Stage" => verified && version == release.AvailableVersion,
                        "Cleanup" => true,
                        _ => throw new InvalidOperationException($"Unexpected updater operation: {mode}")
                    });
                }, (version, relaunch) =>
                {
                    operations.Add(relaunch ? $"Install and relaunch {version}" : $"Install {version}");
                    return true;
                }, clock, installedCopy);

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
                Assert(custom.Snapshot.ReleaseNotes == release.ReleaseNotes, "Release notes reach the host snapshot.");
            }

            using (var portable = New(true, installedCopy: false))
            {
                await portable.RequestCheck();
                Assert(portable.Snapshot.Status == "available" && !portable.Snapshot.CanInstallOnQuit &&
                    portable.Snapshot.EligibilityReason?.Contains("portable copy", StringComparison.Ordinal) == true &&
                    operations.Count == 0, "Portable copies discover releases without probing or staging updates.");
            }

            using (var host = New(true))
            {
                await host.RequestCheck();
                Assert(host.Snapshot.AvailableVersion == release.AvailableVersion && !host.Snapshot.CanInstallOnQuit &&
                    !host.TryInstallOnQuit() && operations.SequenceEqual(["Probe"]) &&
                    host.Snapshot.EligibilityReason?.Contains("verified signature", StringComparison.Ordinal) == true,
                    "Unsigned installed builds discover updates without staging.");
                signed = true;
                clock.Advance(TimeSpan.FromMinutes(11));
                await host.RequestCheck();
                Assert(host.Snapshot.CanInstallOnQuit && host.Snapshot.StagedVersion is null && !host.TryInstallOnQuit(),
                    "A failed payload verification cannot authorize install.");
                verified = true;
                await host.RequestCheck();
                Assert(operations.Count(operation => operation == "Stage") == 1 && host.Snapshot.StagedVersion is null,
                    "Repeated metadata checks cannot bypass staging backoff.");
            }

            using (var host = New(true))
            {
                await host.RequestCheck();
                Assert(operations.Count(operation => operation == "Stage") == 1,
                    "Staging backoff survives restart.");
                clock.Advance(TimeSpan.FromDays(1));
                await host.RequestCheck();
                Assert(host.Snapshot.StagedVersion == release.AvailableVersion, "A verified package becomes ready.");
                current = release with
                {
                    Status = UpdateStatus.Failed, AvailableVersion = null, ReleasePage = null, ReleaseNotes = null
                };
                await host.RequestCheck();
                Assert(host.Snapshot.ReleaseNotes == release.ReleaseNotes, "A staged update keeps its notes after a failed check.");
                Assert(host.Snapshot.CanInstallNow && host.TryInstallNow() &&
                    operations[^1] == $"Install and relaunch {release.AvailableVersion}" && !host.TryInstallOnQuit(),
                    "A transient metadata failure preserves the authenticated queued release.");
            }

            current = release;
            using (var host = New(true))
            {
                await host.RequestCheck();
                Assert(host.TryInstallOnQuit() && operations[^1] == $"Install {release.AvailableVersion}",
                    "A regular Quit can install a verified package without reopening Redlight.");
            }

            using (var host = New(true))
            {
                await host.RequestCheck();
                Assert(host.Snapshot.CanInstallNow, "Automatic staging exposes the install action.");
                host.SetAutomatic(false);
                host.SetCheckAutomatically(false);
                await cleaned.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert(!host.Snapshot.CanInstallNow && !host.TryInstallOnQuit(),
                    "Opting out disarms installation and requests cleanup.");
            }

            using (var restarted = New(true))
            {
                operations.Clear();
                int previousChecks = checks;
                restarted.Start();
                Assert(!restarted.Snapshot.CheckAutomatically && checks == previousChecks,
                    "Disabling automatic checks survives restart and prevents discovery on startup.");
                await restarted.RequestCheck();
                Assert(!restarted.Snapshot.Automatic && restarted.Snapshot.AvailableVersion == release.AvailableVersion &&
                    operations.SequenceEqual(["Probe"]), "Disabling automatic staging still allows an explicit update check.");
            }
        }
        finally { root.Delete(recursive: true); }
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => now;
        internal void Advance(TimeSpan elapsed) => now += elapsed;
    }

    private static void Assert(bool value, string reason)
    {
        if (!value) throw new InvalidOperationException(reason);
    }
}
