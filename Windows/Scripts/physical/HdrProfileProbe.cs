using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace RedlightAcceptance
{
    // Independent CCD and WCS readback for the physical harness.
    public static class HdrProfileProbe
    {
        private const uint ActivePaths = 2;
        private const int InsufficientBuffer = 122;
        private const uint AdvancedColorActive = 2;

        public sealed class Display
        {
            public string Source { get; set; }
            public string Name { get; set; }
            public string MonitorPath { get; set; }
            public string PathId { get; set; }
            public uint Connector { get; set; }
            public string Mode { get; set; }
            public uint BitsPerColorChannel { get; set; }
            public int ScopeResult { get; set; }
            public int Scope { get; set; }
            public int CalibrationResult { get; set; }
            public bool SupportsMhc2 { get; set; }
            public uint CalibrationLutEntries { get; set; }
            public uint CalibrationMatrixRows { get; set; }
            public uint CalibrationMatrixColumns { get; set; }
            public ProfileScope System { get; set; }
            public ProfileScope User { get; set; }
        }

        public sealed class ProfileScope
        {
            public int AssociationResult { get; set; }
            public string[] Associations { get; set; }
            public Profile Standard { get; set; }
            public Profile Extended { get; set; }
        }

        public sealed class Profile
        {
            public int Result { get; set; }
            public string Name { get; set; }
            public string Sha256 { get; set; }
        }

        public static Display[] Read()
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                uint paths, modes;
                int result = GetDisplayConfigBufferSizes(ActivePaths, out paths, out modes);
                if (result != 0) throw new Win32Exception(result);
                if (paths == 0 || paths > 128 || modes > 512)
                    throw new InvalidOperationException("Unexpected active display inventory size.");
                var active = new PathInfo[paths];
                var modeBuffer = new ModeInfo[modes];
                result = QueryDisplayConfig(ActivePaths, ref paths, active, ref modes, modeBuffer, IntPtr.Zero);
                if (result == InsufficientBuffer) continue;
                if (result != 0) throw new Win32Exception(result);

                var displays = new Display[paths];
                for (int index = 0; index < displays.Length; index++)
                    displays[index] = ReadDisplay(active[index]);
                Array.Sort(displays, (first, second) => string.CompareOrdinal(first.PathId, second.PathId));
                return displays;
            }
            throw new InvalidOperationException("Display configuration changed while reading the active paths.");
        }

        private static Display ReadDisplay(PathInfo path)
        {
            var source = new SourceName { Header = Header.Create<SourceName>(1, path.Source.Adapter, path.Source.Id) };
            var target = new TargetName { Header = Header.Create<TargetName>(2, path.Target.Adapter, path.Target.Id) };
            var color = new ColorInfo { Header = Header.Create<ColorInfo>(15, path.Target.Adapter, path.Target.Id) };
            int result = DisplayConfigGetDeviceInfo(ref source);
            if (result != 0) throw new Win32Exception(result);
            result = DisplayConfigGetDeviceInfo(ref target);
            if (result != 0) throw new Win32Exception(result);
            bool colorKnown = path.Target.Available != 0 && DisplayConfigGetDeviceInfo(ref color) == 0;
            bool active = (color.Flags & AdvancedColorActive) != 0;
            string mode = "unknown";
            if (colorKnown && color.Mode == 2 && active) mode = "hdr";
            if (colorKnown && color.Mode == 1 && active) mode = "advancedColor";
            if (colorKnown && color.Mode == 0 && !active) mode = "sdr";
            int scope;
            int scopeResult = ColorProfileGetDisplayUserScope(path.Target.Adapter, path.Source.Id, out scope);
            var capabilities = new CalibrationCapabilities { Size = (uint)Marshal.SizeOf(typeof(CalibrationCapabilities)) };
            int calibrationResult = ColorProfileGetDeviceCapabilities(1, path.Target.Adapter, path.Source.Id, 2, ref capabilities);
            return new Display
            {
                Source = source.Name,
                Name = target.Name,
                MonitorPath = target.MonitorPath,
                PathId = string.Format("{0:X8}:{1:X8}/{2}>{3:X8}:{4:X8}/{5}",
                    path.Source.Adapter.High, path.Source.Adapter.Low, path.Source.Id,
                    path.Target.Adapter.High, path.Target.Adapter.Low, path.Target.Id),
                Connector = path.Target.Technology,
                Mode = mode,
                BitsPerColorChannel = color.Bits,
                ScopeResult = scopeResult,
                Scope = scope,
                CalibrationResult = calibrationResult,
                SupportsMhc2 = capabilities.SupportsMhc2 != 0,
                CalibrationLutEntries = capabilities.LutEntries,
                CalibrationMatrixRows = capabilities.MatrixRows,
                CalibrationMatrixColumns = capabilities.MatrixColumns,
                System = ReadScope(0, path.Target.Adapter, path.Source.Id),
                User = ReadScope(1, path.Target.Adapter, path.Source.Id)
            };
        }

        private static ProfileScope ReadScope(int scope, Luid adapter, uint source)
        {
            IntPtr list;
            uint count;
            int result = ColorProfileGetDisplayList(scope, adapter, source, out list, out count);
            var names = new List<string>();
            try
            {
                if (result == 0 && count > 4096)
                    throw new InvalidOperationException("Unexpected count of associated profiles.");
                if (result == 0 && count != 0 && list == IntPtr.Zero)
                    throw new InvalidOperationException("Windows returned a null associated profile list.");
                if (result == 0)
                {
                    for (int index = 0; index < count; index++)
                        names.Add(Path.GetFileName(Marshal.PtrToStringUni(Marshal.ReadIntPtr(list, index * IntPtr.Size))));
                    names.Sort(StringComparer.OrdinalIgnoreCase);
                }
            }
            finally
            {
                if (list != IntPtr.Zero) LocalFree(list);
            }
            return new ProfileScope
            {
                AssociationResult = result,
                Associations = names.ToArray(),
                Standard = ReadDefault(scope, adapter, source, 7),
                Extended = ReadDefault(scope, adapter, source, 8)
            };
        }

        private static Profile ReadDefault(int scope, Luid adapter, uint source, int subtype)
        {
            IntPtr name;
            int result = ColorProfileGetDisplayDefault(scope, adapter, source, 0, subtype, out name);
            try
            {
                string filename = result == 0 && name != IntPtr.Zero ? Marshal.PtrToStringUni(name) : null;
                return new Profile { Result = result, Name = Path.GetFileName(filename), Sha256 = HashProfile(filename) };
            }
            finally
            {
                if (name != IntPtr.Zero) LocalFree(name);
            }
        }

        private static string HashProfile(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            string path = ProfilePath(name);
            try
            {
                using (var stream = File.OpenRead(path))
                using (var hash = SHA256.Create())
                    return BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", "");
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        public static string[] InstalledRedlightProfiles()
        {
            var files = Directory.GetFiles(ColorDirectory(), "Redlight-HDR-*.icc");
            for (int index = 0; index < files.Length; index++)
                files[index] = Path.GetFileName(files[index]);
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            return files;
        }

        private static string ProfilePath(string name)
        {
            return Path.Combine(ColorDirectory(), Path.GetFileName(name));
        }

        private static string ColorDirectory()
        {
            uint size = 32768;
            var directory = new StringBuilder((int)size);
            if (!GetColorDirectory(null, directory, ref size)) throw new Win32Exception(Marshal.GetLastWin32Error());
            return directory.ToString();
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Luid { internal uint Low; internal int High; }
        [StructLayout(LayoutKind.Sequential)]
        private struct SourcePath { internal Luid Adapter; internal uint Id, ModeIndex, Status; }
        [StructLayout(LayoutKind.Sequential)]
        private struct TargetPath
        {
            internal Luid Adapter;
            internal uint Id, ModeIndex, Technology, Rotation, Scaling, RefreshNumerator, RefreshDenominator, Scanline;
            internal int Available;
            internal uint Status;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct PathInfo { internal SourcePath Source; internal TargetPath Target; internal uint Flags; }
        // DISPLAYCONFIG_MODE_INFO is 16 header bytes plus a 48-byte union.
        [StructLayout(LayoutKind.Sequential, Size = 64)]
        private struct ModeInfo { internal ulong Alignment; }

        [StructLayout(LayoutKind.Sequential)]
        private struct Header
        {
            internal uint Type, Size;
            internal Luid Adapter;
            internal uint Id;
            internal static Header Create<T>(uint type, Luid adapter, uint id)
            {
                return new Header { Type = type, Size = (uint)Marshal.SizeOf(typeof(T)), Adapter = adapter, Id = id };
            }
        }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SourceName
        {
            internal Header Header;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] internal string Name;
        }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct TargetName
        {
            internal Header Header;
            internal uint Flags, Technology;
            internal ushort Manufacturer, Product;
            internal uint Connector;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] internal string Name;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string MonitorPath;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct ColorInfo { internal Header Header; internal uint Flags, Encoding, Bits, Mode; }
        [StructLayout(LayoutKind.Sequential)]
        private struct CalibrationCapabilities
        {
            internal uint Size;
            internal int SupportsMhc2;
            internal uint LutEntries, MatrixRows, MatrixColumns;
        }

        [DllImport("user32.dll")]
        private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
        [DllImport("user32.dll")]
        private static extern int QueryDisplayConfig(uint flags, ref uint paths, [Out] PathInfo[] pathBuffer,
            ref uint modes, [Out] ModeInfo[] modeBuffer, IntPtr topology);
        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern int DisplayConfigGetDeviceInfo(ref SourceName request);
        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern int DisplayConfigGetDeviceInfo(ref TargetName request);
        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern int DisplayConfigGetDeviceInfo(ref ColorInfo request);
        [DllImport("mscms.dll", ExactSpelling = true)]
        private static extern int ColorProfileGetDisplayUserScope(Luid adapter, uint source, out int scope);
        [DllImport("mscms.dll", ExactSpelling = true)]
        private static extern int ColorProfileGetDisplayDefault(
            int scope, Luid adapter, uint source, int type, int subtype, out IntPtr name);
        [DllImport("mscms.dll", ExactSpelling = true)]
        private static extern int ColorProfileGetDisplayList(
            int scope, Luid adapter, uint source, out IntPtr list, out uint count);
        [DllImport("mscms.dll", ExactSpelling = true)]
        private static extern int ColorProfileGetDeviceCapabilities(
            int scope, Luid adapter, uint source, int type, ref CalibrationCapabilities capabilities);
        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern IntPtr LocalFree(IntPtr memory);
        [DllImport("mscms.dll", EntryPoint = "GetColorDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetColorDirectory(string machine, StringBuilder buffer, ref uint size);
    }
}
