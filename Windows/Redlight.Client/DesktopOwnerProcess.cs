using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Redlight.Client;

[SupportedOSPlatform("windows")]
public static class DesktopOwnerProcess
{
    private static string ClaimName => ProductProfile.EmergencyStopEvent + ".OwnerProcess";
    private const int ClaimSize = sizeof(int) + sizeof(long);

    // The host holds the claim only while it owns the desktop mutex, including during display restoration.
    public static IDisposable Register()
    {
        using var process = Process.GetCurrentProcess();
        if (!GetProcessTimes(process.SafeHandle, out var creation, out _, out _, out _))
            throw new InvalidOperationException("Could not identify the Redlight desktop owner.");
        var claim = MemoryMappedFile.CreateNew(ClaimName, ClaimSize);
        try
        {
            using var view = claim.CreateViewAccessor();
            view.Write(0, creation);
            view.Write(sizeof(long), process.Id);
            return claim;
        }
        catch
        {
            claim.Dispose();
            throw;
        }
    }

    // Call while the emergency stop event is signaled so another host cannot claim the desktop.
    public static bool TryTerminate()
    {
        int pid;
        long creation;
        try
        {
            using var claim = MemoryMappedFile.OpenExisting(ClaimName, MemoryMappedFileRights.Read);
            using var view = claim.CreateViewAccessor(0, ClaimSize, MemoryMappedFileAccess.Read);
            creation = view.ReadInt64(0);
            pid = view.ReadInt32(sizeof(long));
        }
        catch (IOException)
        {
            return false;
        }
        if (pid <= 0 || pid == Environment.ProcessId)
            return false;

        const uint QueryLimitedInformation = 0x1000;
        const uint Terminate = 0x0001;
        const uint Synchronize = 0x00100000;
        using var candidate = OpenProcess(QueryLimitedInformation | Terminate | Synchronize, false, (uint)pid);
        if (candidate.IsInvalid ||
            !GetProcessTimes(candidate, out var actualCreation, out _, out _, out _) || actualCreation != creation)
            return false;

        using var current = Process.GetCurrentProcess();
        if (!ProcessIdToSessionId((uint)pid, out var session) || session != current.SessionId)
            return false;
        var expectedPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, RedlightClient.HostExecutable));
        if (!WindowsPipeAccess.HasImagePath(candidate, expectedPath) || !IsCurrentUser(candidate))
            return false;
        return TerminateProcess(candidate, 2) && WaitForSingleObject(candidate, 5000) == 0;
    }

    private static bool IsCurrentUser(SafeProcessHandle process)
    {
        const uint TokenQuery = 0x0008;
        if (!OpenProcessToken(process, TokenQuery, out var token))
            return false;
        using (token)
        using (var owner = new WindowsIdentity(token.DangerousGetHandle()))
        using (var current = WindowsIdentity.GetCurrent())
            return current.User is { } user && owner.User is { } ownerUser && user.Equals(ownerUser);
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit,
        out long kernel, out long user);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ProcessIdToSessionId(uint pid, out uint session);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle process, uint timeoutMilliseconds);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);
}
