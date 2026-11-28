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
        if (!user.Arm() & !system.Arm())
            return;

        // Refresh once the registrations are active to close the startup race.
        Notify();
        WaitHandle[] handles = [stop, user.Changed, system.Changed];
        int signaled;
        while ((signaled = WaitHandle.WaitAny(handles)) != 0)
        {
            // RegNotifyChangeKeyValue signals once per registration.
            var source = signaled == 1 ? user : system;
            source.Arm();
            Notify();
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

        public bool Arm()
        {
            if (Register())
                return true;

            key?.Dispose();
            Changed.Reset();
            key = OpenExisting(root, path);
            return Register();
        }

        private bool Register() => key is not null && RegNotifyChangeKeyValue(
            key.Handle, true, NamesAndValues, Changed.SafeWaitHandle, true) == 0;

        public void Dispose()
        {
            key?.Dispose();
            Changed.Dispose();
        }
    }

    private static RegistryKey? OpenExisting(RegistryKey root, string path)
    {
        try
        {
            // Per-user profile associations may have never been created on this machine.
            while (true)
            {
                if (root.OpenSubKey(path) is { } key)
                    return key;
                var parent = path.LastIndexOf('\\');
                if (parent < 0)
                    return null;
                path = path[..parent];
            }
        }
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
