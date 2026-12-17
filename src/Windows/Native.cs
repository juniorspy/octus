using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace Octus
{
    internal static class Native
    {
        [DllImport("user32.dll")] internal static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] internal static extern bool IsWindow(IntPtr hwnd);
        [DllImport("user32.dll")] internal static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")] internal static extern bool IsIconic(IntPtr hwnd);
        [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr hwnd, StringBuilder text, int count);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
        [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr hwnd, IntPtr dc, uint flags);
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr process, uint rights, out SafeFileHandle token);
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool GetTokenInformation(SafeFileHandle token, int tokenClass, out int value, int length, out int returned);
        [StructLayout(LayoutKind.Sequential)] struct Rect { public int Left, Top, Right, Bottom; }

        public static bool Elevated(Process process)
        {
            if (!OpenProcessToken(process.Handle, 8, out var token)) return true;
            using (token) return !GetTokenInformation(token, 20, out int elevated, sizeof(int), out _) || elevated != 0;
        }

        public static bool IsExplorer(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !IsWindowVisible(hwnd) || IsIconic(hwnd)) return false;
            var cn = new StringBuilder(128);
            GetClassName(hwnd, cn, cn.Capacity);
            if (cn.ToString() != "CabinetWClass" && cn.ToString() != "ExploreWClass") return false;
            GetWindowThreadProcessId(hwnd, out int pid);
            try
            {
                using var app = Process.GetProcessById(pid);
                return string.Equals(app.MainModule.FileName,
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
                    StringComparison.OrdinalIgnoreCase) && !Elevated(app);
            }
            catch (Exception e) when (e is Win32Exception || e is ArgumentException || e is InvalidOperationException)
            { return false; }
        }

        public static Box Bounds(IntPtr hwnd)
        {
            if (!GetWindowRect(hwnd, out Rect r)) throw LostFocus();
            return new Box(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
        }

        public static OctusException LostFocus() =>
            new OctusException("focus_lost", "Control returned to you. Focus File Explorer and try again.");

        [StructLayout(LayoutKind.Explicit, Size = 40)]
        struct KeyInput
        {
            [FieldOffset(0)] public uint Type;
            [FieldOffset(8)] public ushort Key;
            [FieldOffset(12)] public uint Flags;
            [FieldOffset(24)] public IntPtr Extra;
        }
        [DllImport("user32.dll")] internal static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")] static extern uint SendInput(uint count, KeyInput[] inputs, int size);
        internal static bool ModifierDown() => GetAsyncKeyState(16) < 0 || GetAsyncKeyState(17) < 0 ||
            GetAsyncKeyState(18) < 0 || GetAsyncKeyState(91) < 0 || GetAsyncKeyState(92) < 0;

        internal static void Shortcut(IntPtr hwnd, Op op)
        {
            ushort[] chord = op switch
            {
                Op.FocusSearch => new ushort[] { 17, 'E' },
                Op.FocusAddress => new ushort[] { 18, 'D' },
                Op.NewFolder => new ushort[] { 17, 16, 'N' },
                _ => throw new OctusException("shortcut", "Shortcut unavailable.")
            };
            var inputs = new KeyInput[chord.Length * 2];
            for (int i = 0; i < chord.Length; i++)
            {
                inputs[i] = new KeyInput { Type = 1, Key = chord[i], Extra = new IntPtr(Input.Tag) };
                inputs[inputs.Length - i - 1] = new KeyInput { Type = 1, Key = chord[i], Flags = 2, Extra = new IntPtr(Input.Tag) };
            }
            if (!IsExplorer(hwnd) || ModifierDown() || GetForegroundWindow() != hwnd) throw LostFocus();
            if (SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(KeyInput))) != inputs.Length)
                throw new OctusException("shortcut_failed", "Windows refused the shortcut.");
        }

        public static byte[] Capture(IntPtr hwnd, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (GetForegroundWindow() != hwnd) throw LostFocus();
            Box b = Bounds(hwnd);
            if (b.Width <= 0 || b.Height <= 0 || (long)b.Width * b.Height > 32000000)
                throw new OctusException("capture_size", "Resize the window before capturing.");
            using var bitmap = Snap(hwnd, b);
            ct.ThrowIfCancellationRequested();
            if (GetForegroundWindow() != hwnd) throw LostFocus();
            using var stream = new MemoryStream();
            bitmap.Save(stream, ImageFormat.Png);
            return stream.ToArray();
        }

        static Bitmap Snap(IntPtr hwnd, Box b)
        {
            var bitmap = new Bitmap(b.Width, b.Height, PixelFormat.Format24bppRgb);
            try
            {
                using var graphics = Graphics.FromImage(bitmap);
                IntPtr dc = graphics.GetHdc();
                try
                {
                    if (!PrintWindow(hwnd, dc, 2))
                        throw new OctusException("capture_failed", "Windows could not capture this window.");
                }
                finally { graphics.ReleaseHdc(dc); }
                return bitmap;
            }
            catch (Exception) { bitmap.Dispose(); throw; }
        }

        // For checks on this PC. Nothing is encoded or sent.
        public static Pixels Grab(IntPtr hwnd)
        {
            Box b = Bounds(hwnd);
            if (b.Width <= 0 || b.Height <= 0 || (long)b.Width * b.Height > 32000000)
                throw new OctusException("capture_size", "Resize the window before capturing.");
            using var whole = Snap(hwnd, b);
            if (GetForegroundWindow() != hwnd) throw LostFocus();
            var data = whole.LockBits(new Rectangle(0, 0, b.Width, b.Height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                var bytes = new byte[data.Stride * b.Height];
                System.Runtime.InteropServices.Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
                return new Pixels(bytes, b.Width, b.Height, data.Stride, b);
            }
            finally { whole.UnlockBits(data); }
        }

        // Only this window is captured, never what is behind or above it. The longest side stays within 1400 pixels.
        public static Picture Look(IntPtr hwnd, Box? part)
        {
            Box b = Bounds(hwnd);
            if (b.Width <= 0 || b.Height <= 0 || (long)b.Width * b.Height > 32000000)
                throw new OctusException("capture_size", "Resize the window before capturing.");
            var area = part.HasValue ? Drawing.Overlap(part.Value, b) : b;
            if (area.Width < 20 || area.Height < 20) area = b;
            double scale = Math.Min(part.HasValue && area.Width < 700 && area.Height < 700 ? 2 : 1, 1400.0 / Math.Max(area.Width, area.Height));
            int width = Math.Max(1, (int)Math.Round(area.Width * scale)), height = Math.Max(1, (int)Math.Round(area.Height * scale));
            using var whole = Snap(hwnd, b);
            using var small = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            using (var graphics = Graphics.FromImage(small))
            {
                graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                graphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                graphics.DrawImage(whole, new Rectangle(0, 0, width, height),
                    new Rectangle(area.X - b.X, area.Y - b.Y, area.Width, area.Height), GraphicsUnit.Pixel);
            }
            if (GetForegroundWindow() != hwnd) throw LostFocus();
            using var stream = new MemoryStream();
            small.Save(stream, ImageFormat.Png);
            if (stream.Length < 1500000) return new Picture(stream.ToArray(), "image/png", area, width, height);
            using var photo = new MemoryStream();
            small.Save(photo, ImageFormat.Jpeg);
            return new Picture(photo.ToArray(), "image/jpeg", area, width, height);
        }
    }
}
