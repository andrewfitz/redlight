using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace Redlight.Output;

internal interface IHdrProfiles
{
    HdrProfileTarget? Resolve(string monitorPath, bool requireHdr);
    bool UsesCurrentUserScope(HdrProfileTarget target);
    bool SupportsHardwareCalibration(HdrProfileTarget target);
    string? Default(HdrProfileTarget target, bool currentUser = true);
    string[] Associations(HdrProfileTarget target);
    byte[]? Read(string profileName);
    void Install(string fullPath);
    void AddAndSelect(HdrProfileTarget target, string profileName);
    void Select(HdrProfileTarget target, string profileName);
    void Remove(HdrProfileTarget target, string profileName);
    void Uninstall(string profileName);
}

internal sealed class WindowsHdrProfiles : IHdrProfiles
{
    private const int CurrentUser = 1;
    private const int SystemWide = 0;
    private const int Icc = 0;
    private const int Extended = 8;
    private const int MicrosoftHardwareColorV2 = 2;
    internal const int MaximumProfileBytes = 16 * 1024 * 1024;

    public HdrProfileTarget? Resolve(string monitorPath, bool requireHdr) =>
        !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100) ? null :
        requireHdr ? DisplayConfiguration.FindHdrProfileTarget(monitorPath) :
            DisplayConfiguration.FindProfileTarget(monitorPath);

    public bool UsesCurrentUserScope(HdrProfileTarget target)
    {
        Check(ColorProfileGetDisplayUserScope(target.TargetAdapter, target.SourceId, out int scope));
        return scope == CurrentUser;
    }

    public bool SupportsHardwareCalibration(HdrProfileTarget target)
    {
        // Layout and discriminant from Icm.h, WCS_DEVICE_MHC2_CAPABILITIES.
        var caps = new Mhc2Capabilities { Size = (uint)Marshal.SizeOf<Mhc2Capabilities>() };
        Check(ColorProfileGetDeviceCapabilities(CurrentUser, target.TargetAdapter, target.SourceId,
            MicrosoftHardwareColorV2, ref caps));
        return caps.Supported != 0 && caps.LutEntries >= 2 && caps.MatrixRows >= 3 && caps.MatrixColumns >= 3;
    }

    // Build 26100 returns HRESULT_FROM_WIN32(ERROR_FILE_NOT_FOUND) for an empty
    // default. Some configurations use ERROR_NOT_FOUND. Other failures must propagate.
    internal static bool IsMissingDefault(int result) =>
        result is unchecked((int)0x80070002) or unchecked((int)0x80070490);

    public string? Default(HdrProfileTarget target, bool currentUser = true)
    {
        int hr = ColorProfileGetDisplayDefault(currentUser ? CurrentUser : SystemWide, target.TargetAdapter,
            target.SourceId, Icc, Extended, out nint name);
        try
        {
            if (name == 0 && IsMissingDefault(hr))
                return null;
            Check(hr);
            string? value = Marshal.PtrToStringUni(name);
            return string.IsNullOrEmpty(value) ? null : FileName(value);
        }
        finally
        {
            if (name != 0)
                LocalFree(name);
        }
    }

    public string[] Associations(HdrProfileTarget target)
    {
        int hr = ColorProfileGetDisplayList(CurrentUser, target.TargetAdapter, target.SourceId,
            out nint list, out uint count);
        try
        {
            Check(hr);
            if (count > 4096 || (count != 0 && list == 0))
                throw new IOException("Windows returned an invalid display profile list.");
            var names = new string[count];
            for (int index = 0; index < names.Length; index++)
                names[index] = FileName(Marshal.PtrToStringUni(Marshal.ReadIntPtr(list, index * IntPtr.Size))
                    ?? throw new IOException("Windows returned an invalid display profile name."));
            return names;
        }
        finally
        {
            if (list != 0)
                LocalFree(list);
        }
    }

    public byte[]? Read(string profileName)
    {
        uint size = 32768;
        var directory = new StringBuilder((int)size);
        if (!GetColorDirectory(null, directory, ref size))
            throw NativeFailure("locate the color profile directory");

        try
        {
            using var stream = File.OpenRead(Path.Combine(directory.ToString(), FileName(profileName)));
            if (stream.Length is < 132 or > MaximumProfileBytes)
                throw new IOException("The Windows color profile length is invalid.");
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            return bytes;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    public void Install(string fullPath)
    {
        if (!InstallColorProfile(null, fullPath))
            throw NativeFailure("install the HDR color profile");
    }

    public void AddAndSelect(HdrProfileTarget target, string profileName) =>
        Check(ColorProfileAddDisplayAssociation(CurrentUser, profileName, target.TargetAdapter,
            target.SourceId, true, true));

    public void Select(HdrProfileTarget target, string profileName) =>
        Check(ColorProfileSetDisplayDefaultAssociation(CurrentUser, profileName, Icc, Extended,
            target.TargetAdapter, target.SourceId));

    public void Remove(HdrProfileTarget target, string profileName) =>
        Check(ColorProfileRemoveDisplayAssociation(CurrentUser, profileName, target.TargetAdapter, target.SourceId, true));

    public void Uninstall(string profileName)
    {
        if (!UninstallColorProfile(null, profileName, true))
            throw NativeFailure("uninstall the HDR color profile");
    }

    private static string FileName(string value) =>
        string.IsNullOrEmpty(Path.GetFileName(value)) ? throw new IOException("Invalid Windows color profile name.") :
        Path.GetFileName(value);

    private static IOException NativeFailure(string action) =>
        new($"Windows could not {action}. {new Win32Exception(Marshal.GetLastPInvokeError()).Message}");

    private static void Check(int hr)
    {
        if (hr != 0)
            throw new IOException($"Windows color profile operation failed (0x{hr:X8}).");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Mhc2Capabilities
    {
        internal uint Size;
        internal int Supported;
        internal uint LutEntries, MatrixRows, MatrixColumns;
    }

    [DllImport("mscms.dll", ExactSpelling = true)]
    private static extern int ColorProfileGetDeviceCapabilities(int scope, DisplayConfiguration.Luid adapter, uint source,
        int capabilitiesType, ref Mhc2Capabilities capabilities);

    [DllImport("mscms.dll", ExactSpelling = true)]
    private static extern int ColorProfileGetDisplayUserScope(DisplayConfiguration.Luid adapter, uint source, out int scope);

    [DllImport("mscms.dll", ExactSpelling = true)]
    private static extern int ColorProfileGetDisplayDefault(int scope, DisplayConfiguration.Luid adapter, uint source,
        int profileType, int subType, out nint name);

    [DllImport("mscms.dll", ExactSpelling = true)]
    private static extern int ColorProfileGetDisplayList(int scope, DisplayConfiguration.Luid adapter, uint source,
        out nint list, out uint count);

    [DllImport("mscms.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int ColorProfileAddDisplayAssociation(int scope, string name, DisplayConfiguration.Luid adapter,
        uint source, [MarshalAs(UnmanagedType.Bool)] bool setDefault, [MarshalAs(UnmanagedType.Bool)] bool advanced);

    [DllImport("mscms.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int ColorProfileSetDisplayDefaultAssociation(int scope, string name, int profileType,
        int subType, DisplayConfiguration.Luid adapter, uint source);

    [DllImport("mscms.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int ColorProfileRemoveDisplayAssociation(int scope, string name,
        DisplayConfiguration.Luid adapter, uint source, [MarshalAs(UnmanagedType.Bool)] bool advanced);

    [DllImport("mscms.dll", EntryPoint = "GetColorDirectoryW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetColorDirectory(string? machine, StringBuilder buffer, ref uint size);

    [DllImport("mscms.dll", EntryPoint = "InstallColorProfileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InstallColorProfile(string? machine, string path);

    [DllImport("mscms.dll", EntryPoint = "UninstallColorProfileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UninstallColorProfile(string? machine, string name,
        [MarshalAs(UnmanagedType.Bool)] bool delete);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint LocalFree(nint pointer);
}
