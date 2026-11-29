using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace RedlightAcceptance
{
    public static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Point
        {
            internal int X;
            internal int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Rect
        {
            internal int Left, Top, Right, Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessMachineInformation
        {
            internal ushort Machine;
            private ushort reserved;
            internal uint Attributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct AdapterId { public uint Low; public int High; }

        [StructLayout(LayoutKind.Sequential)]
        private struct DisplayPath
        {
            public AdapterId Source;
            public uint SourceId, SourceMode, SourceFlags;
            public AdapterId Target;
            public uint TargetId, TargetMode, Technology, Rotation, Scaling, RefreshNumerator, RefreshDenominator, Scanline;
            public int Available;
            public uint TargetFlags, Flags;
        }

        [StructLayout(LayoutKind.Sequential, Size = 64)]
        private struct DisplayMode { public uint Type; }

        [StructLayout(LayoutKind.Sequential)]
        private struct DisplayInfoHeader
        {
            public uint Type, Size;
            public AdapterId Adapter;
            public uint Id;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DisplaySourceName
        {
            public DisplayInfoHeader Header;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string Name;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DisplayColorInfo
        {
            public DisplayInfoHeader Header;
            public uint Flags, Encoding, BitsPerChannel, Mode;
        }

        [DllImport("user32.dll")]
        private static extern int GetDisplayConfigBufferSizes(uint flags, out uint pathCount, out uint modeCount);

        [DllImport("user32.dll")]
        private static extern int QueryDisplayConfig(uint flags, ref uint pathCount, [Out] DisplayPath[] paths,
            ref uint modeCount, [Out] DisplayMode[] modes, IntPtr topology);

        [DllImport("user32.dll")]
        private static extern int DisplayConfigGetDeviceInfo(ref DisplaySourceName name);

        [DllImport("user32.dll")]
        private static extern int DisplayConfigGetDeviceInfo(ref DisplayColorInfo color);

        public static string[] ExtendedSdrSources()
        {
            const uint OnlyActivePaths = 2;
            const uint GetSourceName = 1;
            const uint GetAdvancedColorInfo2 = 15;
            const uint AdvancedColorActive = 2;
            const int InsufficientBuffer = 122;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                uint pathCount, modeCount;
                int result = GetDisplayConfigBufferSizes(OnlyActivePaths, out pathCount, out modeCount);
                if (result != 0) throw new Win32Exception(result);
                var paths = new DisplayPath[pathCount];
                var modes = new DisplayMode[modeCount];
                result = QueryDisplayConfig(OnlyActivePaths, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
                if (result == InsufficientBuffer) continue;
                if (result != 0) throw new Win32Exception(result);

                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var eligible = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int index = 0; index < pathCount; index++)
                {
                    var path = paths[index];
                    var source = new DisplaySourceName
                    {
                        Header = new DisplayInfoHeader
                        {
                            Type = GetSourceName, Size = (uint)Marshal.SizeOf(typeof(DisplaySourceName)),
                            Adapter = path.Source, Id = path.SourceId
                        }
                    };
                    if (DisplayConfigGetDeviceInfo(ref source) != 0 || string.IsNullOrEmpty(source.Name))
                        throw new InvalidOperationException("An active display source could not be identified.");
                    if (!seen.Add(source.Name))
                    {
                        eligible.Remove(source.Name);
                        continue;
                    }
                    var color = new DisplayColorInfo
                    {
                        Header = new DisplayInfoHeader
                        {
                            Type = GetAdvancedColorInfo2, Size = (uint)Marshal.SizeOf(typeof(DisplayColorInfo)),
                            Adapter = path.Target, Id = path.TargetId
                        }
                    };
                    if (path.Available != 0 && DisplayConfigGetDeviceInfo(ref color) == 0 &&
                        (color.Flags & AdvancedColorActive) == 0 && color.Mode == 0)
                        eligible.Add(source.Name);
                }
                var sources = new string[eligible.Count];
                eligible.CopyTo(sources);
                return sources;
            }
            throw new InvalidOperationException("The active display topology did not stabilize.");
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool IsWow64Process2(IntPtr process, out ushort image, out ushort host);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessInformation(IntPtr process, int informationClass,
            out ProcessMachineInformation information, uint size);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder name, ref int length);

        [DllImport("kernel32.dll")]
        public static extern uint SetThreadExecutionState(uint flags);

        public static uint KeepDisplayAwake()
        {
            const uint Continuous = 0x80000000;
            const uint DisplayRequired = 0x00000002;
            return SetThreadExecutionState(Continuous | DisplayRequired);
        }

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);

        [DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(Point point);

        private delegate bool WindowCallback(IntPtr window, IntPtr data);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(WindowCallback callback, IntPtr data);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr window);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr window, StringBuilder text, int length);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr window, StringBuilder name, int length);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr window, out Rect bounds);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        public static extern uint WindowStyle(IntPtr window, int index);

        [DllImport("user32.dll")]
        public static extern uint GetDpiForWindow(IntPtr window);

        [DllImport("user32.dll")]
        private static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extraInfo);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out Point point);

        [DllImport("user32.dll")]
        private static extern bool SetCursorPos(int x, int y);

        [DllImport("user32.dll")]
        private static extern void mouse_event(uint flags, uint x, uint y, uint data, UIntPtr extraInfo);

        public static string DescribeWindow(IntPtr window)
        {
            if (window == IntPtr.Zero) return "no window";
            uint pid;
            GetWindowThreadProcessId(window, out pid);
            var title = new StringBuilder(256);
            var name = new StringBuilder(256);
            GetWindowText(window, title, title.Capacity);
            GetClassName(window, name, name.Capacity);
            Rect bounds;
            var rect = GetWindowRect(window, out bounds)
                ? string.Format("({0}, {1})–({2}, {3})", bounds.Left, bounds.Top, bounds.Right, bounds.Bottom)
                : "unavailable";
            string image = "unavailable";
            try
            {
                using (var process = System.Diagnostics.Process.GetProcessById((int)pid))
                    image = ProcessImage(process.Handle);
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
            return string.Format("HWND 0x{0:X}, PID {1}, title '{2}', class '{3}', bounds {4}, image '{5}'",
                window.ToInt64(), pid, title, name, rect, image);
        }

        public static IntPtr HitWindow(int x, int y)
        {
            return WindowFromPoint(new Point { X = x, Y = y });
        }

        public static IntPtr VisibleWindow(uint processId, string title)
        {
            IntPtr found = IntPtr.Zero;
            var caption = new StringBuilder(256);
            EnumWindows((window, data) =>
            {
                uint process;
                GetWindowThreadProcessId(window, out process);
                if (process != processId || !IsWindowVisible(window)) return true;
                GetWindowText(window, caption, caption.Capacity);
                if (caption.ToString() != title) return true;
                found = window;
                return false;
            }, IntPtr.Zero);
            return found;
        }

        public static bool ClickProcess(uint processId, int x, int y)
        {
            uint process;
            GetWindowThreadProcessId(HitWindow(x, y), out process);
            if (process != processId || !SetCursorPos(x, y)) return false;
            mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero);
            mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero);
            return true;
        }

        private static bool dragging;
        private static Point dragOrigin;

        public static bool BeginDrag(uint processId, int x, int y)
        {
            uint owner;
            GetWindowThreadProcessId(HitWindow(x, y), out owner);
            if (dragging || owner != processId || !GetCursorPos(out dragOrigin) || !SetCursorPos(x, y)) return false;
            mouse_event(2, 0, 0, 0, UIntPtr.Zero);
            dragging = true;
            return true;
        }

        public static bool DragTo(int x, int y)
        {
            return dragging && SetCursorPos(x, y);
        }

        public static void EndDrag()
        {
            if (!dragging) return;
            mouse_event(4, 0, 0, 0, UIntPtr.Zero);
            dragging = false;
            SetCursorPos(dragOrigin.X, dragOrigin.Y);
        }

        public static void PressEscape()
        {
            const byte Escape = 0x1b;
            keybd_event(Escape, 0, 0, UIntPtr.Zero);
            keybd_event(Escape, 0, 2, UIntPtr.Zero);
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, UIntPtr wParam,
            string lParam, uint flags, uint timeout, out UIntPtr result);

        [DllImport("user32.dll")]
        private static extern IntPtr GetDC(IntPtr window);

        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr window, IntPtr dc);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateCompatibleDC(IntPtr dc);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int width, int height);

        [DllImport("gdi32.dll")]
        private static extern IntPtr SelectObject(IntPtr dc, IntPtr item);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern bool BitBlt(IntPtr dst, int dx, int dy, int width, int height,
            IntPtr src, int sx, int sy, uint operation);

        [DllImport("gdi32.dll")]
        private static extern uint GetPixel(IntPtr dc, int x, int y);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr item);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteDC(IntPtr dc);

        [DllImport("gdi32.dll")]
        private static extern bool GetDeviceGammaRamp(IntPtr dc, [Out] ushort[] sample);

        public static uint[] ProcessMachines(IntPtr process)
        {
            ushort image, host;
            if (!IsWow64Process2(process, out image, out host))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            const int ProcessMachineTypeInfo = 9;
            ProcessMachineInformation machine;
            if (!GetProcessInformation(process, ProcessMachineTypeInfo, out machine,
                (uint)Marshal.SizeOf(typeof(ProcessMachineInformation))))
                return new uint[] { image, host, 0, (uint)Marshal.GetLastWin32Error() };
            return new uint[] { image, host, machine.Machine, 0 };
        }

        public static string ProcessImage(IntPtr process)
        {
            var path = new StringBuilder(32768);
            int length = path.Capacity;
            if (!QueryFullProcessImageName(process, 0, path, ref length))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return path.ToString();
        }

        public static void RefreshTheme()
        {
            UIntPtr result;
            SendMessageTimeout(new IntPtr(0xffff), 0x001a, UIntPtr.Zero, "ImmersiveColorSet", 0x0002, 100, out result);
        }

        public static bool ClickSwatch(IntPtr swatch, int x, int y)
        {
            Point previous;
            if (HitWindow(x, y) != swatch || !GetCursorPos(out previous))
                return false;
            if (!SetCursorPos(x, y))
                return false;
            try
            {
                mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero);
                mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero);
                return true;
            }
            finally
            {
                SetCursorPos(previous.X, previous.Y);
            }
        }

        public static int[] ScreenPixel(int x, int y)
        {
            IntPtr screen = GetDC(IntPtr.Zero);
            IntPtr buffer = CreateCompatibleDC(screen);
            IntPtr bitmap = CreateCompatibleBitmap(screen, 1, 1);
            IntPtr original = SelectObject(buffer, bitmap);
            try
            {
                const uint CaptureLayeredWindows = 0x40000000;
                const uint SourceCopy = 0x00cc0020;
                if (!BitBlt(buffer, 0, 0, 1, 1, screen, x, y, CaptureLayeredWindows | SourceCopy))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                uint pixel = GetPixel(buffer, 0, 0);
                if (pixel == uint.MaxValue) throw new InvalidOperationException("CAPTUREBLT pixel could not be read.");
                return new int[] { (int)(pixel & 255), (int)((pixel >> 8) & 255), (int)((pixel >> 16) & 255) };
            }
            finally
            {
                SelectObject(buffer, original);
                DeleteObject(bitmap);
                DeleteDC(buffer);
                ReleaseDC(IntPtr.Zero, screen);
            }
        }

        public static ushort[] PrimaryGamma()
        {
            var samples = new ushort[3 * 256];
            IntPtr screen = GetDC(IntPtr.Zero);
            try { return GetDeviceGammaRamp(screen, samples) ? samples : null; }
            finally { ReleaseDC(IntPtr.Zero, screen); }
        }
    }
}
