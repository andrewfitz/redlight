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
    private const int BrokenPipe = unchecked((int)0x8007006D); // ERROR_BROKEN_PIPE
    private const int PipeClosing = unchecked((int)0x800700E8); // ERROR_NO_DATA
    private const int PipeNotConnected = unchecked((int)0x800700E9); // ERROR_PIPE_NOT_CONNECTED
    private static readonly Lazy<PipeSecurity> Security = new(CreateSecurity);
    private static readonly uint Session = CurrentSession();

    internal static NamedPipeServerStream Listen(string name, int instances, bool firstInstance) =>
        NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, instances, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | (firstInstance ? PipeOptions.FirstPipeInstance : PipeOptions.None),
            0, 0, Security.Value, HandleInheritability.None);

    internal static bool IsMissing(string name)
    {
        const int FileNotFound = 2;
        const int PathNotFound = 3;
        return !WaitNamedPipeW(@"\\.\pipe\" + name, 1) &&
            Marshal.GetLastPInvokeError() is FileNotFound or PathNotFound;
    }

    internal static bool ResetAbortedConnection(NamedPipeServerStream pipe, IOException error) =>
        error.HResult == PipeClosing && DisconnectNamedPipe(pipe.SafePipeHandle);

    internal static bool IsDisconnected(IOException error) =>
        error is EndOfStreamException || error.HResult is BrokenPipe or PipeClosing or PipeNotConnected;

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

    private const uint QueryLimitedInformation = 0x1000;

    internal static SafeProcessHandle? OpenExpectedServer(NamedPipeClientStream pipe, string expectedPath)
    {
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var pid) ||
            !GetNamedPipeServerSessionId(pipe.SafePipeHandle, out var session) || session != Session)
            return null;

        const uint Synchronize = 0x00100000;
        var process = OpenProcess(QueryLimitedInformation | Synchronize, false, pid);
        if (!process.IsInvalid && HasImagePath(process, expectedPath))
            return process;
        process.Dispose();
        return null;
    }

    internal static async Task WaitForExitAsync(SafeProcessHandle process, CancellationToken token)
    {
        const uint WaitTimeout = 258;
        uint result;
        while ((result = WaitForSingleObject(process, 0)) == WaitTimeout)
            await Task.Delay(50, token).ConfigureAwait(false);
        if (result != 0)
            throw new IOException("Unable to wait for the Redlight command host to exit.");
    }

    internal static bool HasImagePath(uint pid, string expectedPath)
    {
        using var process = OpenProcess(QueryLimitedInformation, false, pid);
        return !process.IsInvalid && HasImagePath(process, expectedPath);
    }

    internal static bool HasImagePath(SafeProcessHandle process, string expectedPath)
    {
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
    private static extern bool DisconnectNamedPipe(SafePipeHandle pipe);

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
    private static extern uint WaitForSingleObject(SafeProcessHandle process, uint timeoutMilliseconds);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint process);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, StringBuilder path, ref uint size);
}
