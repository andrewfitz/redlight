using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Redlight.Client;

[SupportedOSPlatform("windows")]
internal static class WindowsPipeAccess
{
    private static readonly Lazy<PipeSecurity> Security = new(CreateSecurity);
    private static readonly uint Session = CurrentSession();

    internal static NamedPipeServerStream Listen(string name, int instances) =>
        NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, instances, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 0, 0, Security.Value, HandleInheritability.None);

    internal static bool IsMissing(string name)
    {
        const int FileNotFound = 2;
        const int PathNotFound = 3;
        return !WaitNamedPipeW(@"\\.\pipe\" + name, 1) &&
            Marshal.GetLastPInvokeError() is FileNotFound or PathNotFound;
    }

    internal static bool IsCurrentClientSession(NamedPipeServerStream pipe) =>
        GetNamedPipeClientSessionId(pipe.SafePipeHandle, out var session) && session == Session;

    internal static bool IsOwnedByCurrentUser(NamedPipeClientStream pipe)
    {
        // PipeOptions.CurrentUserOnly compares against the token's default owner,
        // which can be Administrators for an elevated process. The host DACL
        // explicitly uses the user's account SID, independent of elevation.
        using var identity = WindowsIdentity.GetCurrent();
        var owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier));
        return identity.User is { } user && user.Equals(owner);
    }

    internal static bool IsExpectedServer(NamedPipeClientStream pipe, string expectedPath) =>
        GetNamedPipeServerSessionId(pipe.SafePipeHandle, out var session) && session == Session &&
        GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var pid) && HasImagePath(pid, expectedPath);

    internal static bool HasImagePath(uint pid, string expectedPath)
    {
        const uint QueryLimitedInformation = 0x1000;
        using var process = OpenProcess(QueryLimitedInformation, false, pid);
        if (process.IsInvalid)
            return false;

        var path = new StringBuilder(Math.Max(expectedPath.Length + 1, 512));
        var size = (uint)path.Capacity;
        return QueryFullProcessImageNameW(process, 0, path, ref size) &&
            string.Equals(path.ToString(), expectedPath, StringComparison.OrdinalIgnoreCase);
    }

    private static PipeSecurity CreateSecurity()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var owner = identity.User ?? throw new InvalidOperationException("Cannot identify the current Windows user.");
        var security = new PipeSecurity();
        security.SetOwner(owner);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var network = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);
        security.AddAccessRule(new PipeAccessRule(network, PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(owner, PipeAccessRights.FullControl, AccessControlType.Allow));
        return security;
    }

    private static uint CurrentSession()
    {
        using var process = Process.GetCurrentProcess();
        return (uint)process.SessionId;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WaitNamedPipeW(string pipe, uint timeoutMilliseconds);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint session);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint process);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerSessionId(SafePipeHandle pipe, out uint session);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint process);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, StringBuilder path, ref uint size);
}
