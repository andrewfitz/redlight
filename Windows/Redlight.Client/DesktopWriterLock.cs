using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Redlight.Client;

[SupportedOSPlatform("windows")]
public sealed class DesktopWriterLock : IDisposable
{
    // Local named objects are already scoped to the Terminal Services session.
    private static string SessionMutexName => ProductProfile.DesktopOwnerMutex;
    private const MutexRights WriterRights = MutexRights.Synchronize | MutexRights.Modify;
    private readonly Mutex sessionMutex;
    private readonly Mutex legacyMutex;

    private DesktopWriterLock(Mutex sessionMutex, Mutex legacyMutex)
    {
        this.sessionMutex = sessionMutex;
        this.legacyMutex = legacyMutex;
    }

    public static DesktopWriterLock Open()
    {
        var session = OpenSessionMutex();
        try
        {
            // Earlier Redlight versions only lock the display writer for their account.
            return new DesktopWriterLock(session, new Mutex(false, ProductProfile.LegacyDesktopOwnerMutex));
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    public static bool IsOwned()
    {
        using var writer = Open();
        if (!writer.TryAcquire(TimeSpan.Zero))
            return true;
        writer.Release();
        return false;
    }

    public bool TryAcquire(TimeSpan timeout)
    {
        var started = Stopwatch.GetTimestamp();
        if (!Take(sessionMutex, timeout))
            return false;
        var elapsed = Stopwatch.GetElapsedTime(started);
        try
        {
            if (Take(legacyMutex, elapsed >= timeout ? TimeSpan.Zero : timeout - elapsed))
                return true;
        }
        catch
        {
            sessionMutex.ReleaseMutex();
            throw;
        }
        sessionMutex.ReleaseMutex();
        return false;
    }

    public void Release()
    {
        try { legacyMutex.ReleaseMutex(); }
        finally { sessionMutex.ReleaseMutex(); }
    }

    public void Dispose()
    {
        legacyMutex.Dispose();
        sessionMutex.Dispose();
    }

    private static Mutex OpenSessionMutex()
    {
        if (MutexAcl.TryOpenExisting(SessionMutexName, WriterRights, out var existing))
            return existing;

        using var identity = WindowsIdentity.GetCurrent();
        var owner = identity.User ?? throw new InvalidOperationException("Cannot identify the current Windows user.");
        var permissions = new MutexSecurity();
        permissions.SetOwner(owner);
        permissions.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        permissions.AddAccessRule(new MutexAccessRule(owner, MutexRights.FullControl, AccessControlType.Allow));
        var interactive = new SecurityIdentifier(WellKnownSidType.InteractiveSid, null);
        permissions.AddAccessRule(new MutexAccessRule(interactive, WriterRights, AccessControlType.Allow));
        try
        {
            return MutexAcl.Create(false, SessionMutexName, out _, permissions);
        }
        catch (UnauthorizedAccessException)
        {
            // Another account may have created the object between TryOpenExisting and Create.
            if (MutexAcl.TryOpenExisting(SessionMutexName, WriterRights, out existing))
                return existing;
            throw;
        }
    }

    private static bool Take(Mutex mutex, TimeSpan timeout)
    {
        try { return mutex.WaitOne(timeout); }
        catch (AbandonedMutexException) { return true; }
    }
}
