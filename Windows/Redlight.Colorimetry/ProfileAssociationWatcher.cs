using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Redlight.Colorimetry;

[SupportedOSPlatform("windows")]
internal sealed class ProfileAssociationWatcher : IDisposable
{
    // WCS signals per-user and system-wide default-profile changes in these registry trees.
    private const string MonitorClass = "{4d36e96e-e325-11ce-bfc1-08002be10318}";
    private const string UserKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ICM\ProfileAssociations\Display\" + MonitorClass;
    private const string SystemKey = @"SYSTEM\CurrentControlSet\Control\Class\" + MonitorClass;
    private const int MissingKeyRetryMilliseconds = 2000;
    private const int NotificationDelayMilliseconds = 250;
    private const uint NamesAndValues = 0x00000001 | 0x00000004;
    private readonly ManualResetEvent stop = new(false);
    private readonly Action callback;
    private readonly Thread thread;
    private int disposed;

    private ProfileAssociationWatcher(Action callback)
    {
        this.callback = callback;
        thread = new(Watch) { IsBackground = true, Name = "Redlight color profile notifications" };
        thread.Start();
    }

    internal static IDisposable Start(Action callback) => new ProfileAssociationWatcher(callback);

    private void Watch()
    {
        using var user = new Notification(Registry.CurrentUser, UserKey);
        using var system = new Notification(Registry.LocalMachine, SystemKey);
        user.Arm();
        system.Arm();

        // Refresh once the registrations are active to close the startup race.
        Notify();
        WaitHandle[] handles = [stop, user.Changed, system.Changed];
        long retryAt = Environment.TickCount64 + MissingKeyRetryMilliseconds;
        long? notifyAt = null;
        while (true)
        {
            long now = Environment.TickCount64;
            long deadline = user.Armed && system.Armed ? long.MaxValue : retryAt;
            if (notifyAt is long pending)
                deadline = Math.Min(deadline, pending);
            int timeout = deadline == long.MaxValue ? Timeout.Infinite : (int)Math.Max(0, deadline - now);
            int signaled = WaitHandle.WaitAny(handles, timeout);
            if (signaled == 0)
                return;

            now = Environment.TickCount64;
            if (signaled is 1 or 2)
            {
                // RegNotifyChangeKeyValue signals once per registration.
                (signaled == 1 ? user : system).Arm();
                notifyAt ??= now + NotificationDelayMilliseconds;
            }
            if (now >= retryAt)
            {
                // Poll only the exact keys, which may be created or recreated later.
                bool reopened = (!user.Armed && user.Arm()) | (!system.Armed && system.Arm());
                if (reopened)
                    notifyAt ??= now + NotificationDelayMilliseconds;
                retryAt = now + MissingKeyRetryMilliseconds;
            }
            if (notifyAt is long due && now >= due)
            {
                notifyAt = null;
                Notify();
            }
        }
    }

    private void Notify()
    {
        if (stop.WaitOne(0))
            return;

        try { callback(); }
        catch (Exception error) { System.Diagnostics.Trace.TraceError(error.ToString()); }
    }

    private sealed class Notification(RegistryKey root, string path) : IDisposable
    {
        private RegistryKey? key;

        public AutoResetEvent Changed { get; } = new(false);

        public bool Armed { get; private set; }

        public bool Arm()
        {
            if (key is not null && Register())
                return Armed = true;

            key?.Dispose();
            Changed.Reset();
            key = OpenExactKey(root, path);
            return Armed = Register();
        }

        private bool Register() => key is not null && RegNotifyChangeKeyValue(
            key.Handle, true, NamesAndValues, Changed.SafeWaitHandle, true) == 0;

        public void Dispose()
        {
            key?.Dispose();
            Changed.Dispose();
        }
    }

    private static RegistryKey? OpenExactKey(RegistryKey root, string path)
    {
        try { return root.OpenSubKey(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0)
        {
            stop.Set();
            thread.Join();
            stop.Dispose();
        }
    }

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern int RegNotifyChangeKeyValue(SafeRegistryHandle key,
        [MarshalAs(UnmanagedType.Bool)] bool watchSubtree, uint filter, SafeWaitHandle changed,
        [MarshalAs(UnmanagedType.Bool)] bool asynchronous);
}
