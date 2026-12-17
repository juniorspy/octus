using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Octus
{
    internal sealed class Hotkey : IDisposable
    {
        const int Id = 0x4f44, F8 = 0x77, Input = 0xff, HotKey = 0x312;
        const uint InputSink = 0x100, Remove = 1;
        readonly HwndSource source;
        readonly DispatcherTimer release;
        readonly IntPtr buffer = Marshal.AllocHGlobal(128);
        bool held, escapeDown;
        double escapeAt;
        public bool Enabled { get; private set; }
        public event Action Down, Up, Pause;
        public event Action<bool> Interrupt; // true for Escape
        public event Action<bool> Pointer;

        [StructLayout(LayoutKind.Sequential)]
        struct Device { public ushort Page, Usage; public uint Flags; public IntPtr Target; }
        [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr window, int id);
        [DllImport("user32.dll")] static extern bool RegisterRawInputDevices(Device[] devices, uint count, uint size);
        [DllImport("user32.dll")] static extern uint GetRawInputData(IntPtr h, uint command, IntPtr data, ref uint size, uint headerSize);

        public Hotkey(Window window)
        {
            source = HwndSource.FromHwnd(new WindowInteropHelper(window).EnsureHandle());
            source.AddHook(Messages);
            release = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(35) };
            release.Tick += (s, e) => { if (Native.GetAsyncKeyState(F8) >= 0) Released(); };
        }

        bool Register(bool on)
        {
            IntPtr target = on ? source.Handle : IntPtr.Zero;
            uint flags = on ? InputSink : Remove;
            var devices = new[] {
                new Device { Page = 1, Usage = 2, Flags = flags, Target = target },
                new Device { Page = 1, Usage = 6, Flags = flags, Target = target }
            };
            return RegisterRawInputDevices(devices, 2, (uint)Marshal.SizeOf<Device>());
        }

        public bool Enable()
        {
            if (Enabled) return true;
            if (!RegisterHotKey(source.Handle, Id, 0x4000, F8)) return false;
            if (Register(true)) { Enabled = true; return true; }
            UnregisterHotKey(source.Handle, Id);
            return false;
        }

        public void Disable()
        {
            if (!Enabled) return;
            Enabled = false;
            escapeDown = false; escapeAt = 0;
            Released();
            Register(false);
            UnregisterHotKey(source.Handle, Id);
        }

        void Released()
        {
            if (!held) return;
            held = false;
            release.Stop();
            Up?.Invoke();
        }

        IntPtr Messages(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (!Enabled) return IntPtr.Zero;
            if (msg == HotKey && wParam.ToInt32() == Id)
            {
                handled = true;
                if (!held)
                {
                    held = true;
                    release.Start();
                    Down?.Invoke();
                }
            }
            if (msg != Input) return IntPtr.Zero;
            // Only distinguish local take-over, F8 release and a double Escape. No key log.
            uint length = 128;
            const int header = 24; // RAWINPUTHEADER on the x64 build
            uint read = GetRawInputData(lParam, 0x10000003, buffer, ref length, header);
            if (read == uint.MaxValue || read < header + 8) return IntPtr.Zero;
            int kind = Marshal.ReadInt32(buffer);
            if (kind == 0)
            {
                if (read >= header + 24 && Marshal.ReadInt32(buffer, header + 20) == Octus.Input.Tag) return IntPtr.Zero;
                if (read >= header + 20 && (Marshal.ReadInt32(buffer, header + 4) != 0 ||
                    Marshal.ReadInt32(buffer, header + 12) != 0 || Marshal.ReadInt32(buffer, header + 16) != 0))
                    Pointer?.Invoke(Marshal.ReadInt32(buffer, header + 4) != 0);
            }
            else if (kind == 1)
            {
                if (read >= header + 16 && Marshal.ReadInt32(buffer, header + 12) == Octus.Input.Tag) return IntPtr.Zero;
                bool up = (Marshal.ReadInt16(buffer, header + 2) & 1) != 0;
                int key = Marshal.ReadInt16(buffer, header + 6);
                if (key == F8) { if (up) Released(); return IntPtr.Zero; }
                if (key == 27)
                {
                    if (up) escapeDown = false;
                    else if (!escapeDown)
                    {
                        escapeDown = true;
                        var now = Time.Now;
                        if (now - escapeAt < 700) Pause?.Invoke();
                        else Interrupt?.Invoke(true);
                        escapeAt = now;
                    }
                }
                else if (!up) Interrupt?.Invoke(false);
            }
            return IntPtr.Zero;
        }

        public void Dispose()
        {
            Disable();
            source.RemoveHook(Messages);
            Marshal.FreeHGlobal(buffer);
        }
    }
}
