using Redlight.Host;

internal static class DeviceLocationRefreshTests
{
    private static readonly DeviceLocationFix Fix = new(52.52, 13.4, DateTimeOffset.UnixEpoch);

    public static void Run()
    {
        PermissionRecovery();
        CallbackLifetime();
        MissingNotificationFallback();
    }

    private static void PermissionRecovery()
    {
        using var fake = new Harness(DeviceLocationAccess.Denied);
        fake.Advance(0);
        var watcher = fake.Watchers.Single();
        for (int tick = 1; tick < 500; ++tick)
            fake.Advance(tick);
        Check(watcher.Checks == 1 && fake.Requests.Count == 0 && fake.Wakes == 0,
            "A denied location permission should stay idle between access notifications.");
        watcher.Changed();
        watcher.Changed();
        fake.Advance(501);
        Check(watcher.Checks == 2 && fake.Requests.Count == 0 && fake.Wakes == 1,
            "Repeated denial notifications should not cause repeated location requests.");

        fake.Access = DeviceLocationAccess.Allowed;
        watcher.Changed();
        fake.Advance(502);
        var request = fake.Requests.Single();
        fake.Advance(503);
        Check(fake.Requests.Count == 1 && fake.Accepted.Count == 0, "Only one recovery request should be in flight.");
        request.Result.SetResult(Fix);
        Check(fake.Wakes == 3, "Grant and request completion should wake the host promptly.");
        fake.Advance(504);
        watcher.Changed();
        fake.Advance(505);
        Check(fake.Accepted.SequenceEqual([(Fix, 3600)]) && fake.Requests.Count == 1,
            "The granted fix should be accepted once, and duplicate granted notifications must not start another request.");

        fake.Access = DeviceLocationAccess.Denied;
        watcher.Changed();
        fake.Advance(506);
        fake.Access = DeviceLocationAccess.Allowed;
        watcher.Changed();
        fake.Advance(507);
        var revoked = fake.Requests.Last();
        fake.Access = DeviceLocationAccess.Denied;
        watcher.Changed();
        fake.Advance(508);
        revoked.Result.SetResult(Fix);
        fake.Advance(509);
        Check(revoked.Cancellation.IsCancellationRequested && fake.Accepted.Count == 1,
            "Revocation must cancel a pending fix and discard any late completion.");
    }

    private static void CallbackLifetime()
    {
        using var fake = new Harness(DeviceLocationAccess.Allowed);
        fake.Advance(0);
        var oldWatcher = fake.Watchers.Single();
        var oldRequest = fake.Requests.Single();
        fake.Advance(1, offset: null);
        oldWatcher.Changed();
        oldRequest.Result.SetResult(Fix);
        Check(oldWatcher.Disposed && oldRequest.Cancellation.IsCancellationRequested && fake.Wakes == 0,
            "Disable must disarm the access callback, detach it, and cancel the one-shot fix.");

        fake.Advance(2);
        oldWatcher.Changed();
        fake.Advance(3, desktopAvailable: false);
        var away = fake.Requests.Last();
        away.Result.SetResult(Fix);
        fake.Advance(4, desktopAvailable: false);
        Check(away.Cancellation.IsCancellationRequested && fake.Wakes == 0 && fake.Accepted.Count == 0,
            "Unavailable desktops must cancel a fix and ignore stale callbacks.");

        fake.Refresh.Invalidate();
        fake.Advance(5);
        var resumed = fake.Requests.Last();
        fake.Advance(6, offset: 7200);
        Check(resumed.Cancellation.IsCancellationRequested && fake.Watchers[1].Disposed && fake.Requests.Count == 4,
            "A zone offset change must release the old watch and obtain a fix for the new zone.");
        resumed.Result.SetResult(Fix);
        var pending = fake.Requests.Last();
        var newWatcher = fake.Watchers.Last();
        fake.Refresh.Dispose();
        newWatcher.Changed();
        pending.Result.SetResult(Fix);
        fake.Advance(7);
        Check(newWatcher.Disposed && pending.Cancellation.IsCancellationRequested
            && fake.Wakes == 0 && fake.Accepted.Count == 0 && fake.Requests.Count == 4,
            "Quit must prevent late signals or refresh calls from restarting location acquisition.");
    }

    private static void MissingNotificationFallback()
    {
        using var denied = new Harness(DeviceLocationAccess.Denied);
        denied.Advance(0);
        for (int hour = 1; hour <= 3; ++hour)
            denied.Advance(hour * DeviceLocationRefresh.IntervalMilliseconds);
        Check(denied.Requests.Count == 0 && denied.Watchers.Single().Checks == 4 && denied.Wakes == 0,
            "Persistent denial must recognize the hourly status backstop without activating geolocation.");
        denied.Access = DeviceLocationAccess.Allowed;
        denied.Advance(4 * DeviceLocationRefresh.IntervalMilliseconds);
        Check(denied.Requests.Count == 1, "The hourly status check should recover a missed permission event.");

        using var fake = new Harness(DeviceLocationAccess.Unknown);
        fake.Advance(0);
        fake.Requests.Single().Result.SetResult(null);
        fake.Advance(1);
        fake.Advance(DeviceLocationRefresh.IntervalMilliseconds - 1);
        Check(fake.Requests.Count == 1, "An unavailable fix should retain the ordinary hourly backoff.");
        fake.Advance(DeviceLocationRefresh.IntervalMilliseconds);
        Check(fake.Requests.Count == 2, "An unavailable permission observer should retain the fallback acquisition.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }

    private sealed class Harness : IDisposable
    {
        public DeviceLocationRefresh Refresh { get; }
        public List<Watcher> Watchers { get; } = [];
        public List<(CancellationToken Cancellation, TaskCompletionSource<DeviceLocationFix?> Result)> Requests { get; } = [];
        public List<(DeviceLocationFix Fix, int Offset)> Accepted { get; } = [];
        public DeviceLocationAccess Access { get; set; }
        public int Wakes { get; private set; }

        public Harness(DeviceLocationAccess access)
        {
            Access = access;
            Refresh = new(Watch, Locate, () => Wakes++);
        }

        private IDeviceLocationAccess? Watch(Action changed)
        {
            if (Access == DeviceLocationAccess.Unknown)
                return null;
            var watcher = new Watcher(changed, () => Access);
            Watchers.Add(watcher);
            return watcher;
        }

        private Task<DeviceLocationFix?> Locate(CancellationToken cancellation)
        {
            var result = new TaskCompletionSource<DeviceLocationFix?>();
            Requests.Add((cancellation, result));
            return result.Task;
        }

        public void Advance(long now, int? offset = 3600, bool desktopAvailable = true) =>
            Refresh.Advance(offset, desktopAvailable, now, (fix, zone) => Accepted.Add((fix, zone)));

        public void Dispose() => Refresh.Dispose();
    }

    private sealed class Watcher(Action changed, Func<DeviceLocationAccess> access) : IDeviceLocationAccess
    {
        public Action Changed => changed; // Tests can deliver callbacks captured before unregistering.
        public bool Disposed { get; private set; }
        public int Checks { get; private set; }
        public DeviceLocationAccess Check()
        {
            ++Checks;
            return access();
        }

        public void Dispose() => Disposed = true;
    }
}
