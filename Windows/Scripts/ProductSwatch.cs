using System;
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
        private struct ProcessMachineInformation
        {
            internal ushort Machine;
            private ushort reserved;
            internal uint Attributes;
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

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out Point point);

        [DllImport("user32.dll")]
        private static extern bool SetCursorPos(int x, int y);

        [DllImport("user32.dll")]
        private static extern void mouse_event(uint flags, uint x, uint y, uint data, UIntPtr extraInfo);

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
            if (WindowFromPoint(new Point { X = x, Y = y }) != swatch || !GetCursorPos(out previous))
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
