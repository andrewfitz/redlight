using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Redlight.Client;

[SupportedOSPlatform("windows")]
public sealed class DetachedProcess : IDisposable
{
    private readonly ProcessExitHandle exited;

    private DetachedProcess(nint process) => exited = new ProcessExitHandle(process);

    public static DetachedProcess Start(string executable, string? argument = null, bool breakAwayFromJob = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        if (!Path.IsPathFullyQualified(executable) || executable.Contains('"'))
            throw new ArgumentException("The executable must be an absolute Windows path.", nameof(executable));
        if (argument is not null && (argument.Length < 3 || !argument.StartsWith("--", StringComparison.Ordinal) ||
            argument.Any(character => !char.IsAsciiLetter(character) && character != '-')))
            throw new ArgumentException("Only a single launch switch is supported.", nameof(argument));

        var command = "\"" + executable + "\"" + (argument is null ? "" : " " + argument);
        var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
        const uint CreateNoWindow = 0x08000000;
        // A new process must inherit zero handles, including any caller stdout
        // or stderr streams still flagged inheritable by PowerShell or Node.
        const uint CreateBreakawayFromJob = 0x01000000;
        const int AccessDenied = 5;
        uint flags = breakAwayFromJob ? CreateNoWindow | CreateBreakawayFromJob : CreateNoWindow;
        if (!Launch(flags, out var result))
        {
            int error = Marshal.GetLastPInvokeError();
            if (!breakAwayFromJob || error != AccessDenied)
                throw new Win32Exception(error);
            // A job that disallows breakaway can still supervise a normally created child.
            if (!Launch(CreateNoWindow, out result))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        CloseHandle(result.Thread);
        return new DetachedProcess(result.Process);

        bool Launch(uint creationFlags, out ProcessInformation information) =>
            CreateProcessW(executable, new StringBuilder(command), 0, 0, false, creationFlags, 0,
                Path.GetDirectoryName(executable), ref startup, out information);
    }

    public async Task WaitForExitAsync(CancellationToken cancellationToken)
    {
        while (!exited.WaitOne(0))
            await Task.Delay(25, cancellationToken).ConfigureAwait(false);
    }

    public int ExitCode
    {
        get
        {
            if (!GetExitCodeProcess(exited.SafeWaitHandle, out var exitCode))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            return unchecked((int)exitCode);
        }
    }

    public void Dispose() => exited.Dispose();

    private sealed class ProcessExitHandle : WaitHandle
    {
        public ProcessExitHandle(nint process) => SafeWaitHandle = new SafeWaitHandle(process, ownsHandle: true);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public uint X, Y, XSize, YSize, XCharacters, YCharacters, FillAttribute, Flags;
        public ushort ShowWindow, ReservedLength;
        public nint ReservedBytes, StandardInput, StandardOutput, StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public nint Process, Thread;
        public uint ProcessId, ThreadId;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(string application, StringBuilder commandLine, nint processAttributes,
        nint threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags, nint environment,
        string? workingDirectory, ref StartupInfo startup, out ProcessInformation process);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeWaitHandle process, out uint exitCode);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);
}
