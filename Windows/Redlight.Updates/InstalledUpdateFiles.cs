using Redlight.Security;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Redlight.Updates;

// Locks the canonical install directories and signed file handles before a child resolves its script path.
internal sealed class InstalledUpdateFiles : IDisposable
{
    private const uint ReadAttributes = 0x80;
    private const uint GenericRead = 0x80000000;
    private const uint OpenExisting = 3;
    private const int FileAttributeTagInfo = 9;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint BackupSemantics = 0x02000000;
    private readonly List<SafeFileHandle> handles = [];

    internal string ScriptPath { get; }
    internal bool IsVerified { get; }

    internal InstalledUpdateFiles(string hostPath)
    {
        string install = Path.GetDirectoryName(hostPath)!;
        ScriptPath = Path.Combine(install, "Update-Redlight.ps1");
        try
        {
            Open(Path.GetDirectoryName(install)!, directory: true);
            Open(install, directory: true);
            var host = Open(hostPath, directory: false);
            var script = Open(ScriptPath, directory: false);
            IsVerified = Authenticode.SameVerifiedPublisher(hostPath, host, ScriptPath, script);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private SafeFileHandle Open(string path, bool directory)
    {
        var handle = CreateFile(path, directory ? ReadAttributes : GenericRead,
            directory ? FileShare.ReadWrite : FileShare.Read, 0, OpenExisting, OpenReparsePoint | BackupSemantics, 0);
        handles.Add(handle);
        if (handle.IsInvalid || !GetFileInformationByHandleEx(handle, FileAttributeTagInfo, out var info, (uint)Marshal.SizeOf<FileTagInfo>()))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        if (info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.Attributes.HasFlag(FileAttributes.Directory) != directory)
            throw new IOException("The installed updater path is redirected.");
        return handle;
    }

    public void Dispose()
    {
        for (int i = handles.Count - 1; i >= 0; i--)
            handles[i].Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTagInfo
    {
        public FileAttributes Attributes;
        public uint Tag;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, nint securityAttributes,
        uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out FileTagInfo info, uint size);
}
