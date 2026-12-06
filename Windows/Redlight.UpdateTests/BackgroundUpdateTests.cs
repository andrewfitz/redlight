using Redlight.Updates;
using System.Collections.Concurrent;

internal static class BackgroundUpdateTests
{
    internal static async Task Run(UpdateResult release)
    {
        var root = Directory.CreateTempSubdirectory("Redlight-Updates-");
        try
        {
            bool installed = false, verified = false;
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
                        "Probe" => installed,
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
                    !portable.RequestDownload(release.AvailableVersion) &&
                    portable.Snapshot.EligibilityReason?.Contains("portable copy", StringComparison.Ordinal) == true &&
                    operations.Count == 0, "Portable copies discover releases without probing or staging updates.");
            }

            using (var host = New(true))
            {
                await host.RequestCheck();
                Assert(host.Snapshot.AvailableVersion == release.AvailableVersion && !host.Snapshot.CanInstallOnQuit &&
                    !host.RequestDownload(release.AvailableVersion) &&
                    !host.TryInstallOnQuit() && operations.SequenceEqual(["Probe"]) &&
                    host.Snapshot.EligibilityReason?.Contains("Reinstall Redlight with Setup", StringComparison.Ordinal) == true,
                    "Installations whose updater fails its probe discover updates without staging.");
                installed = true;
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
                Assert(host.Snapshot.CanInstallNow, "A verified update is ready before withdrawal.");
                current = release with { HasUpdateManifest = false };
                await host.RequestCheck();
                Assert(!host.Snapshot.CanInstallNow && !host.TryInstallOnQuit() && !host.TryInstallNow(release.AvailableVersion),
                    "A successful check which no longer lists the manifest disarms the same staged version.");
                current = release;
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
        await ManualDownload(release);
        await DownloadAfterOptOut(release);
        await DownloadAfterOptOut(release, reenable: true);
    }

    private static async Task ManualDownload(UpdateResult release)
    {
        var root = Directory.CreateTempSubdirectory("Redlight-ManualUpdate-");
        try
        {
            File.WriteAllText(Path.Combine(root.FullName, "automatic-updates.txt"), "off");
            File.WriteAllText(Path.Combine(root.FullName, "check-updates.txt"), "off");
            var current = release with { HasUpdateManifest = false };
            var staging = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int checks = 0, stages = 0, installs = 0;
            using var host = new BackgroundUpdates(root.FullName, true,
                _ =>
                {
                    ++checks;
                    return Task.FromResult(current);
                },
                (mode, version, token) =>
                {
                    if (mode == "Probe") return Task.FromResult(true);
                    Assert(mode == "Stage" && version == release.AvailableVersion, "Only the verified release may be staged.");
                    ++stages;
                    entered.TrySetResult();
                    return staging.Task.WaitAsync(token);
                },
                (version, relaunch) =>
                {
                    ++installs;
                    return version == release.AvailableVersion && relaunch;
                });

            await host.RequestCheck();
            Assert(!host.Snapshot.CanDownload && !host.RequestDownload(release.AvailableVersion) && stages == 0,
                "A release without a confirmed update manifest must remain a link.");
            current = release;
            await host.RequestCheck();
            Assert(host.Snapshot.CanDownload && stages == 0 && !host.RequestDownload("0.0.1"),
                "Discovery alone does not stage, and a stale requested version is rejected.");
            Assert(host.RequestDownload(release.AvailableVersion), "An eligible installation can explicitly download.");
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var first = host.RequestCheck();
            Assert(host.Snapshot.Downloading && !host.RequestDownload(release.AvailableVersion),
                "Overlapping checks or downloads must share the pending work.");
            staging.SetResult(false);
            await first;
            Assert(stages == 1 && checks == 2 && host.Snapshot.CanDownload && !host.TryInstallNow() &&
                host.Snapshot.Message.Contains("try again"), "A failed manual download remains retryable and cannot install.");
            staging = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert(host.RequestDownload(release.AvailableVersion), "An explicit retry is accepted without toggling settings.");
            var retry = host.RequestCheck();
            staging.SetResult(true);
            await retry;
            Assert(stages == 2 && checks == 2 && host.Snapshot.CanInstallNow && !host.Snapshot.Automatic &&
                !host.TryInstallOnQuit() && installs == 0, "An explicit download must not arm ordinary Quit.");
            Assert(!host.TryInstallNow("0.0.1") && installs == 0, "A stale Install button cannot install a different staged version.");
            Assert(host.TryInstallNow(release.AvailableVersion) && installs == 1,
                "An explicit install can apply the verified manual download and relaunch.");
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task DownloadAfterOptOut(UpdateResult release, bool reenable = false)
    {
        var root = Directory.CreateTempSubdirectory("Redlight-OptOutUpdate-");
        try
        {
            var operations = new ConcurrentQueue<string>();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var downloaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int stages = 0;
            using var host = new BackgroundUpdates(root.FullName, true, _ => Task.FromResult(release),
                async (mode, _, token) =>
                {
                    operations.Enqueue(mode);
                    if (mode == "Cleanup")
                        await cleanup.Task.WaitAsync(token);
                    if (mode == "Stage")
                    {
                        if (++stages > 1)
                            return await downloaded.Task.WaitAsync(token);
                        started.TrySetResult();
                        await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    }
                    return true;
                }, (_, _) => throw new InvalidOperationException("Do not install on ordinary Quit."));
            var automatic = host.RequestCheck();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            host.SetAutomatic(false);
            if (reenable)
                host.SetAutomatic(true);
            await automatic.WaitAsync(TimeSpan.FromSeconds(5));
            Assert(!host.Snapshot.CanInstallNow, "Opting out cancels automatic staging.");
            if (!reenable)
                Assert(host.RequestDownload(release.AvailableVersion), "Opting out permits a user-authorized download.");
            else
                Assert(host.Snapshot.Checking, "Re-enabling automatic downloads queues a fresh metadata check.");
            var next = host.RequestCheck();
            Assert(stages == 1, "Staging must wait for cleanup.");
            cleanup.SetResult();
            downloaded.SetResult(true);
            await next.WaitAsync(TimeSpan.FromSeconds(5));
            Assert(operations.SequenceEqual(["Probe", "Stage", "Cleanup", "Stage"]) &&
                host.Snapshot.CanInstallNow && host.Snapshot.Automatic == reenable,
                "Cleanup and the new download run once in order and respect the current setting.");
            if (!reenable)
                Assert(!host.TryInstallOnQuit(), "Quit stays disarmed after the manual download.");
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
