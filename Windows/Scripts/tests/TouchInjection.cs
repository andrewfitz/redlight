using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;

namespace RedlightAcceptance
{
    // Native touch uses one stable contact ID through DOWN, UPDATE and UP.
    public sealed class TouchInjection : IDisposable
    {
        private const uint Touch = 2, InRange = 2, InContact = 4;
        private const uint Down = 0x10000, Update = 0x20000, Up = 0x40000;
        private const uint Canceled = 0x8000, ContactArea = 1, Pressure = 4;
        private const uint FeedbackNone = 3;
        private const int NotReady = 21;

        [StructLayout(LayoutKind.Sequential)]
        private struct Point
        {
            public int X, Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Rectangle
        {
            public int Left, Top, Right, Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PointerInfo
        {
            public uint Type, Id, FrameId, Flags;
            public IntPtr SourceDevice, WindowTarget;
            public Point Pixel, Himetric, PixelRaw, HimetricRaw;
            public uint Time, HistoryCount;
            public int InputData;
            public uint KeyStates;
            public ulong PerformanceCount;
            public uint ButtonChangeType;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TouchInfo
        {
            public PointerInfo Pointer;
            public uint TouchFlags, TouchMask;
            public Rectangle Contact, ContactRaw;
            public uint Orientation, Pressure;
        }

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool InitializeTouchInjection(uint maxCount, uint feedback);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool InjectTouchInput(uint count, ref TouchInfo contact);

        private readonly object gate = new object();
        private readonly Timer keepAlive;
        private bool active;
        private int x, y;
        private Exception keepAliveFailure;

        public TouchInjection()
        {
            if (!InitializeTouchInjection(1, FeedbackNone))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            keepAlive = new Timer(KeepContactAlive, null, Timeout.Infinite, Timeout.Infinite);
        }

        public void Press(int screenX, int screenY)
        {
            lock (gate)
            {
                if (active) throw new InvalidOperationException("A touch contact is already active.");
                keepAliveFailure = null;
                Send(screenX, screenY, Down | InRange | InContact);
                active = true;
                keepAlive.Change(15, 15);
            }
        }

        public void Move(int screenX, int screenY)
        {
            lock (gate)
            {
                if (keepAliveFailure != null) throw keepAliveFailure;
                if (!active) throw new InvalidOperationException("A touch contact has not started.");
                Send(screenX, screenY, Update | InRange | InContact);
            }
        }

        public void Release() { EndContact(false); }

        public void Cancel() { EndContact(true); }

        private void EndContact(bool cancel)
        {
            lock (gate)
            {
                if (!active) return;
                keepAlive.Change(Timeout.Infinite, Timeout.Infinite);
                active = false;
                if (keepAliveFailure != null) throw keepAliveFailure;
                Send(x, y, Update | InRange | InContact);
                Send(x, y, cancel ? Up | Canceled : Up);
            }
        }

        private void KeepContactAlive(object unused)
        {
            // Windows can cancel a touch contact after a 100 ms input gap.
            // Keep sending frames even while the acceptance script is in UIA.
            lock (gate)
            {
                if (!active || keepAliveFailure != null) return;
                try { Send(x, y, Update | InRange | InContact); }
                catch (Win32Exception error) { keepAliveFailure = error; }
            }
        }

        public void Dispose()
        {
            try { Cancel(); }
            finally { keepAlive.Dispose(); }
        }

        private void Send(int screenX, int screenY, uint flags)
        {
            var contact = new TouchInfo
            {
                Pointer = new PointerInfo
                {
                    Type = Touch, Id = 0, Flags = flags,
                    Pixel = new Point { X = screenX, Y = screenY }
                },
                TouchMask = ContactArea | Pressure,
                Contact = new Rectangle
                {
                    Left = screenX - 3, Top = screenY - 3,
                    Right = screenX + 3, Bottom = screenY + 3
                },
                Pressure = 512
            };
            for (var attempt = 0; attempt < 8; ++attempt)
            {
                if (InjectTouchInput(1, ref contact))
                {
                    x = screenX;
                    y = screenY;
                    return;
                }
                var error = Marshal.GetLastWin32Error();
                if (error != NotReady || attempt == 7)
                    throw new Win32Exception(error,
                        string.Format("InjectTouchInput at ({0}, {1}) failed with Win32 error {2}: {3}",
                            screenX, screenY, error, new Win32Exception(error).Message));
                Thread.Sleep(1);
            }
        }
    }
}
