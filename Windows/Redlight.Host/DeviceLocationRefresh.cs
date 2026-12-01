namespace Redlight.Host;

internal readonly record struct DeviceLocationFix(double Latitude, double Longitude, DateTimeOffset AcquiredAt);

internal enum DeviceLocationAccess { Unknown, Denied, Allowed }

internal interface IDeviceLocationAccess : IDisposable
{
    DeviceLocationAccess Check();
}

internal sealed class DeviceLocationRefresh(
    Func<Action, IDeviceLocationAccess?> watchAccess,
    Func<CancellationToken, Task<DeviceLocationFix?>> locate,
    Action wake) : IDisposable
{
    internal const long IntervalMilliseconds = 60 * 60 * 1000;

    // Advance and dispose are serialized by the desktop writer. Native callbacks
    // only signal it, and each activation owns a separate, revocable signal.
    private Session? session;
    private int? offset;
    private bool disposed;

    public void Advance(int? offset, bool desktopAvailable, long now,
        Action<DeviceLocationFix, int> accept)
    {
        if (disposed)
            return;
        if (this.offset != offset)
        {
            CloseSession();
            this.offset = offset;
        }
        if (offset is not int currentOffset)
            return;
        if (!desktopAvailable)
        {
            if (session is { Request: not null } interrupted)
            {
                interrupted.CancelRequest();
                interrupted.Due = 0;
            }
            return;
        }
        var current = session ??= new Session(watchAccess, wake);
        bool changed = current.ConsumeAccessChange();
        if (changed || now >= current.Due)
        {
            var access = current.Watcher?.Check() ?? DeviceLocationAccess.Unknown;
            if (access == DeviceLocationAccess.Allowed && current.Access != access)
                current.Due = now;
            current.Access = access;
            if (access == DeviceLocationAccess.Denied)
            {
                current.CancelRequest();
                if (now >= current.Due)
                    current.Due = now + IntervalMilliseconds;
                return;
            }
        }

        if (current.Request is { IsCompleted: true } finished)
        {
            current.FinishRequest();
            if (finished.GetAwaiter().GetResult() is { } coordinate)
                accept(coordinate, currentOffset);
        }

        if (current.Request is null && now >= current.Due)
        {
            current.Due = now + IntervalMilliseconds;
            current.StartRequest(locate);
        }
    }

    public void Invalidate()
    {
        if (session is { } current)
            current.Due = 0;
    }

    public void CloseSession()
    {
        var previous = session;
        session = null;
        offset = null;
        previous?.Dispose();
    }

    public void Dispose()
    {
        disposed = true;
        CloseSession();
    }

    private sealed class Session : IDisposable
    {
        private readonly object signal = new();
        private Action? wake;
        private bool accessChanged;
        private CancellationTokenSource? cancellation;

        public Session(Func<Action, IDeviceLocationAccess?> watchAccess, Action wake)
        {
            this.wake = wake;
            Watcher = watchAccess(OnAccessChanged);
        }

        public IDeviceLocationAccess? Watcher { get; }
        public DeviceLocationAccess Access { get; set; }
        public long Due { get; set; }
        public Task<DeviceLocationFix?>? Request { get; private set; }

        private void OnAccessChanged()
        {
            lock (signal)
            {
                if (wake is null || accessChanged)
                    return;
                accessChanged = true;
                wake();
            }
        }

        public bool ConsumeAccessChange()
        {
            if (!Volatile.Read(ref accessChanged))
                return false;
            lock (signal)
            {
                bool changed = accessChanged;
                accessChanged = false;
                return changed;
            }
        }

        public void StartRequest(Func<CancellationToken, Task<DeviceLocationFix?>> locate)
        {
            var source = cancellation = new CancellationTokenSource();
            Request = locate(source.Token);
            _ = Request.ContinueWith(Complete, source, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        private void Complete(Task<DeviceLocationFix?> request, object? state)
        {
            // Observe failures from abandoned operations as well as active ones.
            _ = request.Exception;
            lock (signal)
            {
                if (ReferenceEquals(state, cancellation))
                    wake?.Invoke();
            }
        }

        public void FinishRequest()
        {
            lock (signal)
            {
                cancellation?.Dispose();
                cancellation = null;
                Request = null;
            }
        }

        public void CancelRequest()
        {
            var request = Request;
            if (request is null)
                return;
            CancellationTokenSource source;
            lock (signal)
            {
                source = cancellation!;
                cancellation = null;
                Request = null;
            }
            // A WinRT cancellation callback can call back into the platform.
            // Keep it off the desktop writer and retain the source until it settles.
            _ = Task.WhenAll(source.CancelAsync(), request).ContinueWith(completed =>
            {
                _ = completed.Exception;
                source.Dispose();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        public void Dispose()
        {
            lock (signal)
                wake = null;
            CancelRequest();
            Watcher?.Dispose();
        }
    }
}
