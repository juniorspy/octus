using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Screen = System.Windows.Forms.Screen;

namespace Octus
{
    internal sealed class Overlay : IDisposable
    {
        readonly Window view = View.Load<Window>("Overlay.xaml");
        readonly DispatcherTimer hide = new();
        readonly Border ring;
        IntPtr target;
        System.Drawing.Rectangle work;
        double scale, settle;
        Box? menu;
        Window buttons;
        TaskCompletionSource<bool> reply;
        public bool WaitingForClick { get; private set; }

        [DllImport("user32.dll")] static extern long GetWindowLongPtrW(IntPtr h, int index);
        [DllImport("user32.dll")] static extern long SetWindowLongPtrW(IntPtr h, int index, long value);
        [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr h, uint value);
        [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr h);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr zorder, int x, int y, int w, int height, uint flags);

        internal static IntPtr Configure(Window window, bool passthrough, bool capturable = false)
        {
            var h = new WindowInteropHelper(window).EnsureHandle();
            long style = GetWindowLongPtrW(h, -20);
            style |= 0x08000000L | 0x80L | 0x80000L; // NOACTIVATE, TOOLWINDOW, LAYERED
            if (passthrough) style |= 0x20L;
            SetWindowLongPtrW(h, -20, style);
            if (!capturable) SetWindowDisplayAffinity(h, 0x11);
            return h;
        }

        // Placed twice, because the first move can change the monitor scaling.
        internal static void Cover(Window window, Screen screen)
        {
            var b = screen.Bounds;
            var h = new WindowInteropHelper(window).Handle;
            SetWindowPos(h, new IntPtr(-1), b.Left, b.Top, b.Width, b.Height, 0x0010);
            if (!window.IsVisible) window.Show();
            SetWindowPos(h, new IntPtr(-1), b.Left, b.Top, b.Width, b.Height, 0x0010);
        }

        // The message moves to the top when it would hide something that is being pointed at.
        public void Avoid(Spot[] spots)
        {
            if (!view.IsVisible) return;
            var toast = view.At<Border>("Toast");
            view.UpdateLayout();
            double height = toast.ActualHeight, left = (view.ActualWidth - toast.ActualWidth) / 2;
            var low = new Rect(left - 10, view.ActualHeight - height - 110, toast.ActualWidth + 20, height + 110);
            bool up = false;
            foreach (var s in spots)
                up |= low.IntersectsWith(new Rect(view.PointFromScreen(new Point(s.Bounds.X, s.Bounds.Y)),
                    view.PointFromScreen(new Point(s.Bounds.X + s.Bounds.Width, s.Bounds.Y + s.Bounds.Height))));
            // Next to the open Start menu, on the wider free side.
            bool beside = false;
            if (menu.HasValue)
            {
                var r = new Rect(view.PointFromScreen(new Point(menu.Value.X, menu.Value.Y)),
                    view.PointFromScreen(new Point(menu.Value.X + menu.Value.Width, menu.Value.Y + menu.Value.Height)));
                double before = r.X, after = view.ActualWidth - r.Right, room = Math.Max(before, after) - 36;
                if (beside = room >= 220)
                {
                    toast.Width = Math.Min(toast.Width, room);
                    toast.HorizontalAlignment = before >= after ? HorizontalAlignment.Left : HorizontalAlignment.Right;
                }
                up |= !beside;
            }
            if (!beside) { toast.HorizontalAlignment = HorizontalAlignment.Center; toast.Width = Math.Min(500, work.Width / scale - 24); }
            toast.RenderTransform = new TranslateTransform(beside ? toast.HorizontalAlignment == HorizontalAlignment.Left ? 18 : -18 : 0, up ? 22 : 0);
            toast.VerticalAlignment = up ? VerticalAlignment.Top : VerticalAlignment.Bottom;
        }

        // Where the message is, in screen pixels.
        internal Box Place
        {
            get
            {
                view.UpdateLayout();
                var toast = view.At<Border>("Toast");
                var a = toast.PointToScreen(new Point(0, 0));
                var b = toast.PointToScreen(new Point(toast.ActualWidth, toast.ActualHeight));
                return new Box((int)a.X, (int)a.Y, (int)(b.X - a.X), (int)(b.Y - a.Y));
            }
        }

        public Overlay()
        {
            ring = view.At<Border>("Ring");
            Configure(view, true);
            hide.Tick += (s, e) => Hide();
        }

        public void Start(IntPtr hwnd)
        {
            hide.Stop();
            target = hwnd;
            ring.Visibility = Visibility.Collapsed;
            var screen = Screen.FromHandle(hwnd);
            work = screen.WorkingArea;
            var bounds = screen.Bounds;
            var handle = new WindowInteropHelper(view).Handle;
            scale = Math.Max(96, GetDpiForWindow(hwnd)) / 96.0;
            view.At<Border>("Toast").Margin = new Thickness(0, 0, 0, (bounds.Bottom - work.Bottom) / scale + 22);
            view.At<Border>("Toast").Width = Math.Min(500, work.Width / scale - 24);
            SetWindowPos(handle, new IntPtr(-1), bounds.Left, bounds.Top, bounds.Width, bounds.Height, 0x0010);
            if (!view.IsVisible) view.Show();
            SetWindowPos(handle, new IntPtr(-1), bounds.Left, bounds.Top, bounds.Width, bounds.Height, 0x0010);
            view.Label("Action", "Listening");
            view.Label("Transcript", "Speak in English or Spanish");
            view.At<TextBlock>("Transcript").Visibility = Visibility.Visible;
        }

        public void Update(ProgressInfo p)
        {
            if (!view.IsVisible) return;
            if (p.Phase == "Transcript")
            {
                view.Label("Transcript", p.Detail);
                return;
            }
            bool guide = p.Phase == "Guide";
            var words = view.At<TextBlock>("Transcript");
            words.FontSize = guide ? 24 : 16;
            words.MaxHeight = guide ? 260 : 67;
            menu = guide ? p.Highlight : null;
            if (!guide || menu.HasValue) Avoid(new Spot[0]);
            view.Label("Action", guide ? "Octus" : p.Phase);
            view.Label("Transcript", p.Detail ?? "");
            words.Visibility = string.IsNullOrEmpty(p.Detail) ? Visibility.Collapsed : Visibility.Visible;
            if (p.Highlight.HasValue && !guide)
            {
                var bounds = p.Highlight.Value;
                var point = view.PointFromScreen(new Point(bounds.X, bounds.Y));
                var size = view.PointFromScreen(new Point(bounds.X + bounds.Width, bounds.Y + bounds.Height)) - point;
                Canvas.SetLeft(ring, point.X - 3);
                Canvas.SetTop(ring, point.Y - 3);
                ring.Width = Math.Max(0, size.X + 6);
                ring.Height = Math.Max(0, size.Y + 6);
                ring.Visibility = Visibility.Visible;
            }
            else if (p.Phase != "Done") ring.Visibility = Visibility.Collapsed;
        }

        public void Finish(string title, string text, int ms = 1550)
        {
            Update(new ProgressInfo(title, text));
            hide.Stop();
            hide.Interval = TimeSpan.FromMilliseconds(ms);
            hide.Start();
        }

        public Task<bool> Confirm(Consent request, CancellationToken ct)
        {
            if (!view.Dispatcher.CheckAccess())
                return view.Dispatcher.InvokeAsync(() => Confirm(request, ct)).Task.Unwrap();
            return Ask(request, ct);
        }

        async Task<bool> Ask(Consent request, CancellationToken ct)
        {
            if (reply != null) return false;
            // An open request can move between windows and monitors.
            if (request.Window != IntPtr.Zero && (request.Window != target || !view.IsVisible)) Start(request.Window);
            if (!view.IsVisible || Native.GetForegroundWindow() != target) return false;
            var tcs = reply = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            WaitingForClick = request.Risk == Risk.Destructive;
            var box = new StackPanel { Orientation = Orientation.Horizontal, Background = View.Color("#2B140C") };
            var cancel = new Button { Content = "Cancel", Background = Brushes.White, Margin = new Thickness(5), Focusable = false };
            cancel.Click += (s, e) => tcs.TrySetResult(false);
            box.Children.Add(cancel);
            if (WaitingForClick)
            {
                var yes = new Button { Content = request.Button, Background = View.Color("#BC3544"),
                    Foreground = Brushes.White, Margin = new Thickness(0, 5, 5, 5), Focusable = false };
                yes.Click += (s, e) => { settle = Time.Now + 800; tcs.TrySetResult(true); };
                box.Children.Add(yes);
            }
            buttons = new Window
            {
                WindowStyle = WindowStyle.None, ShowInTaskbar = false, ResizeMode = ResizeMode.NoResize, Focusable = false,
                Topmost = true, AllowsTransparency = true, Background = Brushes.Transparent, ShowActivated = false,
                Content = box, SizeToContent = SizeToContent.WidthAndHeight, Title = "Octus confirmation"
            };
            var h = Configure(buttons, false);
            using var token = ct.Register(() => tcs.TrySetCanceled());
            try
            {
                buttons.Show();
                buttons.UpdateLayout();
                int w = (int)Math.Ceiling(buttons.ActualWidth * scale);
                int height = (int)Math.Ceiling(buttons.ActualHeight * scale);
                if (!SetWindowPos(h, new IntPtr(-1), work.Left + (work.Width - w) / 2, work.Bottom - (int)(178 * scale),
                    w, height, 0x0010)) return false;
                for (int left = WaitingForClick ? 25 : request.Seconds; left > 0; left--)
                {
                    if (!buttons.IsVisible || !view.IsVisible || Native.GetForegroundWindow() != target) return false;
                    string title = WaitingForClick ? request.Title + " · confirm within " + left + " s" : request.Title + " in " + left + " s";
                    Update(new ProgressInfo(title, request.Target));
                    if (await Task.WhenAny(tcs.Task, Task.Delay(1000, ct)) == tcs.Task) return await tcs.Task;
                    ct.ThrowIfCancellationRequested();
                }
                return !WaitingForClick && !tcs.Task.IsCompleted && Native.GetForegroundWindow() == target;
            }
            finally
            {
                buttons.Close();
                buttons = null;
                reply = null;
                WaitingForClick = false;
            }
        }

        // The hand is still on the mouse just after a confirmation click.
        public bool Settling => Time.Now < settle;
        public bool PointerOverButtons => buttons?.IsMouseOver == true;
        public void Hide()
        {
            hide.Stop();
            reply?.TrySetResult(false);
            view.Hide();
        }

        public void Dispose()
        {
            hide.Stop();
            reply?.TrySetResult(false);
            buttons?.Close();
            view.Close();
        }
    }
}
