using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Octus
{
    internal static class Input
    {
        // Marks input sent by this app, so it is not mistaken for the person taking over.
        internal const int Tag = 0x0D17E5;

        // INPUT on x64. Keyboard and mouse fields share the same bytes.
        [StructLayout(LayoutKind.Explicit, Size = 40)]
        struct Packet
        {
            [FieldOffset(0)] public uint Type;
            [FieldOffset(8)] public ushort Key;
            [FieldOffset(10)] public ushort Scan;
            [FieldOffset(12)] public uint KeyFlags;
            [FieldOffset(24)] public IntPtr KeyTag;
            [FieldOffset(8)] public int X;
            [FieldOffset(12)] public int Y;
            [FieldOffset(16)] public int Wheel;
            [FieldOffset(20)] public uint MouseFlags;
            [FieldOffset(32)] public IntPtr MouseTag;
        }
        [StructLayout(LayoutKind.Sequential)] struct Place { public int X, Y; }
        [DllImport("user32.dll")] static extern uint SendInput(uint count, Packet[] inputs, int size);
        [DllImport("user32.dll")] static extern uint MapVirtualKey(uint code, uint type);
        [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Place p);
        [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr h, uint flags);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);

        static void Send(params Packet[] inputs)
        {
            if (SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(Packet))) != inputs.Length)
                throw new OctusException("input_failed", "Windows refused the input.");
        }

        static Packet Key(ushort code, bool up)
        {
            bool extended = code >= 33 && code <= 46;
            return new Packet { Type = 1, Key = code, Scan = (ushort)MapVirtualKey(code, 0),
                KeyFlags = (up ? 2u : 0) | (extended ? 1u : 0), KeyTag = new IntPtr(Tag) };
        }

        static Packet Unit(char c, bool up) =>
            new Packet { Type = 1, Scan = c, KeyFlags = 4u | (up ? 2u : 0), KeyTag = new IntPtr(Tag) };

        static Packet Mouse(uint flags) => new Packet { Type = 0, MouseFlags = flags, MouseTag = new IntPtr(Tag) };

        static void Check(IntPtr hwnd, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (Native.GetForegroundWindow() != hwnd) throw new OctusException("stale", "Another window came to the front.");
            if (Native.ModifierDown()) throw new OctusException("cancelled", "Stopped. You have control.");
        }

        public static void Chord(IntPtr hwnd, ushort[] keys, CancellationToken ct)
        {
            Check(hwnd, ct);
            Send(keys.Select(k => Key(k, false)).Concat(keys.Reverse().Select(k => Key(k, true))).ToArray());
        }

        public static async Task Type(IntPtr hwnd, string text, CancellationToken ct)
        {
            text = text.Replace("\r\n", "\n").Replace('\r', '\n');
            for (int i = 0; i < text.Length;)
            {
                Check(hwnd, ct);
                var batch = new List<Packet>();
                for (int n = 0; n < 16 && i < text.Length; n++, i++)
                {
                    char c = text[i];
                    // Shift+Enter is a line break in editors and does not send in chat boxes.
                    if (c == '\n') batch.AddRange(new[] { Key(16, false), Key(13, false), Key(13, true), Key(16, true) });
                    else if (c == '\t') batch.AddRange(new[] { Unit(' ', false), Unit(' ', true) });
                    else if (!char.IsControl(c)) batch.AddRange(new[] { Unit(c, false), Unit(c, true) });
                }
                if (batch.Count > 0) Send(batch.ToArray());
                await Task.Delay(15, ct).ConfigureAwait(false);
            }
        }

        static void Aim(IntPtr hwnd, Box b, CancellationToken ct)
        {
            Check(hwnd, ct);
            var p = new Place { X = b.X + b.Width / 2, Y = b.Y + b.Height / 2 };
            Clear(hwnd, p);
            if (!SetCursorPos(p.X, p.Y)) throw new OctusException("input_failed", "Windows refused the pointer move.");
        }

        static void Clear(IntPtr hwnd, Place p)
        {
            var under = WindowFromPoint(p);
            // The root owner also accepts a menu that belongs to the window.
            if (under == IntPtr.Zero || (GetAncestor(under, 2) != hwnd && GetAncestor(under, 3) != GetAncestor(hwnd, 3)))
                throw new OctusException("stale", "Something covers that control.");
        }

        public static void Click(IntPtr hwnd, Box b, bool twice, CancellationToken ct)
        {
            Aim(hwnd, b, ct);
            var press = new[] { Mouse(2), Mouse(4) };
            Send(twice ? press.Concat(press).ToArray() : press);
        }

        static Packet Move(System.Windows.Point p)
        {
            int left = GetSystemMetrics(76), top = GetSystemMetrics(77), width = GetSystemMetrics(78), height = GetSystemMetrics(79);
            var packet = Mouse(0x1 | 0x8000 | 0x4000); // move, absolute, all monitors
            packet.X = (int)Math.Ceiling((Math.Round(p.X) - left) * 65536 / width);
            packet.Y = (int)Math.Ceiling((Math.Round(p.Y) - top) * 65536 / height);
            return packet;
        }

        // One pen line. The button is always released, also when the person takes over halfway.
        public static void Drag(IntPtr hwnd, System.Windows.Point[] line, CancellationToken ct)
        {
            Check(hwnd, ct);
            Clear(hwnd, new Place { X = (int)line[0].X, Y = (int)line[0].Y });
            Send(Move(line[0]));
            Pause(6);
            Check(hwnd, ct);
            Send(Mouse(2));
            try
            {
                Pause(6);
                foreach (var p in line.Skip(1))
                {
                    Check(hwnd, ct);
                    Send(Move(p));
                    Pause(2.5); // apps merge moves that arrive too fast, which would cut corners
                }
                Pause(6);
            }
            finally { Send(Mouse(4)); }
            Pause(6);
        }

        // Windows rounds a short Sleep up to about 15 ms while this app has no visible window.
        static void Pause(double ms)
        {
            double end = Time.Now + ms;
            while (Time.Now < end) Thread.Yield();
        }

        public static void Wheel(IntPtr hwnd, Box b, int notches, CancellationToken ct)
        {
            Aim(hwnd, b, ct);
            var packet = Mouse(0x800);
            packet.Wheel = notches * 120;
            Send(packet);
        }

        public static bool Activate(IntPtr hwnd)
        {
            if (Native.GetForegroundWindow() == hwnd) return true;
            Send(Mouse(1)); // a zero move lets this process hand over the foreground
            SetForegroundWindow(hwnd);
            for (int i = 0; i < 15 && Native.GetForegroundWindow() != hwnd; i++) Thread.Sleep(20);
            return Native.GetForegroundWindow() == hwnd;
        }
    }
}
