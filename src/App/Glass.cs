using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Screen = System.Windows.Forms.Screen;

namespace Octus
{
    // Draws on a see-through window above everything. Clicks pass through it to the app below.
    internal sealed class Glass : IGlass, IDisposable
    {
        static readonly Brush Pen = View.Color("#FF4A1C"), Dark = View.Color("#2B140C");
        readonly Window view;
        readonly Canvas marks = new(), sketch = new();
        readonly DispatcherTimer markTimer = new(), sketchTimer = new() { Interval = TimeSpan.FromSeconds(60) };
        readonly bool still;
        Spot[] shown = new Spot[0];
        Rect[] controls = new Rect[0]; // the other buttons and fields, which labels should not hide
        volatile bool hasSketch;
        bool closed;

        public Glass(bool still = false, bool capturable = false)
        {
            this.still = still;
            var root = new Grid { IsHitTestVisible = false };
            root.Children.Add(sketch);
            root.Children.Add(marks);
            view = new Window
            {
                Title = "Octus marks", WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent,
                ShowActivated = false, Focusable = false, ShowInTaskbar = false, ResizeMode = ResizeMode.NoResize, Topmost = true,
                WindowStartupLocation = WindowStartupLocation.Manual, Content = root, FontFamily = new FontFamily("Segoe UI")
            };
            Overlay.Configure(view, true, capturable);
            markTimer.Tick += (s, e) => Clear(false);
            sketchTimer.Tick += (s, e) => Clear(true);
        }

        internal FrameworkElement Surface => (FrameworkElement)view.Content;
        public bool HasSketch => hasSketch;
        public Spot[] Spots => shown;

        void Ui(Action work)
        {
            if (view.Dispatcher.CheckAccess()) work();
            else view.Dispatcher.BeginInvoke(new Action(() => { if (!closed) work(); }));
        }

        void Cover(Box near)
        {
            Overlay.Cover(view, Screen.FromRectangle(new System.Drawing.Rectangle(near.X, near.Y, Math.Max(1, near.Width), Math.Max(1, near.Height))));
            view.UpdateLayout();
        }

        Point At(double x, double y) => view.PointFromScreen(new Point(x, y));

        public void Show(Spot[] spots, Box[] others) => Ui(() =>
        {
            marks.Children.Clear();
            markTimer.Stop();
            shown = spots;
            if (spots.Length == 0) { HideIfEmpty(); return; }
            Cover(spots[0].Bounds);
            var taken = new List<Rect>();
            var rings = spots.Select(s =>
            {
                var r = new Rect(At(s.Bounds.X, s.Bounds.Y), At(s.Bounds.X + s.Bounds.Width, s.Bounds.Y + s.Bounds.Height));
                r.Inflate(10, 10);
                return r;
            }).ToArray();
            taken.AddRange(rings);
            controls = others.Select(b => new Rect(At(b.X, b.Y), At(b.X + b.Width, b.Y + b.Height))).ToArray();
            for (int i = 0; i < spots.Length; i++) Draw(spots[i], rings[i], taken, i * 450);
        });

        // After the last step nobody clears the marks, so they leave by themselves.
        public void Expire(double ms) => Ui(() =>
        {
            markTimer.Interval = TimeSpan.FromMilliseconds(ms);
            markTimer.Start();
        });

        public bool Hit(int x, int y) => shown.Any(s => x >= s.Bounds.X - 12 && y >= s.Bounds.Y - 12 &&
            x <= s.Bounds.X + s.Bounds.Width + 12 && y <= s.Bounds.Y + s.Bounds.Height + 12);

        void Draw(Spot spot, Rect ring, List<Rect> taken, int delay)
        {
            string shape = spot.Shape == "circle" && (ring.Width > 420 || ring.Height > 260) ? "box" : spot.Shape;
            var hand = new Hand(shape + spot.Text + spot.Id);
            var outline = shape switch
            {
                "circle" => new[] { hand.Circle(Middle(ring), Math.Max(26, ring.Width / 2 * 1.12), Math.Max(26, ring.Height / 2 * 1.2)) },
                "box" => new[] { hand.Box(ring) },
                "underline" => new[] { hand.Line(new Point(ring.X, ring.Bottom), new Point(ring.Right, ring.Bottom), 0.015) },
                "cross" => new[] { hand.Line(ring.TopLeft, ring.BottomRight), hand.Line(ring.TopRight, ring.BottomLeft) },
                _ => null
            };
            if (outline != null) Ink(marks, outline, Pen, 3, 620, delay, true);
            var target = ring;
            foreach (var point in (outline ?? new Point[0][]).SelectMany(l => l)) target.Union(point);
            Rect from;
            if (spot.Text.Length > 0)
            {
                var label = new Border
                {
                    Background = Dark, CornerRadius = new CornerRadius(14), BorderBrush = Pen, BorderThickness = new Thickness(1.5),
                    Padding = new Thickness(18, 10, 18, 12),
                    Child = new TextBlock { Text = spot.Text, Foreground = Brushes.White, FontSize = 27, FontWeight = FontWeights.SemiBold,
                        TextWrapping = TextWrapping.Wrap, MaxWidth = 420 }
                };
                label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                from = Room(target, label.DesiredSize, taken);
                Canvas.SetLeft(label, from.X);
                Canvas.SetTop(label, from.Y);
                Fade(label, delay);
                marks.Children.Add(label);
                taken.Add(from);
            }
            else if (shape == "arrow") from = Room(target, new Size(2, 2), taken, 110);
            else return;
            Arrow(hand, Edge(from, Middle(target)), Edge(target, Middle(from)), delay + 500);
        }

        static Point Middle(Rect r) => new Point(r.X + r.Width / 2, r.Y + r.Height / 2);

        // Below, above, right or left of the target. Covering another button could lead to the wrong click,
        // so the place that hides the fewest controls wins, counting the path of the arrow.
        Rect Room(Rect target, Size size, List<Rect> taken, double gap = 62)
        {
            double width = view.ActualWidth, height = view.ActualHeight;
            var middle = Middle(target);
            double Fit(double v, double length, double limit) => Math.Max(12, Math.Min(v, limit - length - 12));
            double x = Fit(middle.X - size.Width / 2, size.Width, width), y = Fit(middle.Y - size.Height / 2, size.Height, height);
            var places = new[]
            {
                new Rect(new Point(x, target.Bottom + gap), size), new Rect(new Point(x, target.Y - gap - size.Height), size),
                new Rect(new Point(target.Right + gap, y), size), new Rect(new Point(target.X - gap - size.Width, y), size)
            };
            var screen = new Rect(8, 8, Math.Max(0, width - 16), Math.Max(0, height - 16));
            int Hidden(Rect place)
            {
                var arrow = new Rect(Edge(place, middle), Edge(target, Middle(place)));
                arrow.Inflate(12, 12);
                // An arrow across another button is worse than a label on top of one.
                return controls.Where(k => !k.Contains(target) && !target.Contains(k)).Sum(k => k.IntersectsWith(arrow) ? 3 : k.IntersectsWith(place) ? 1 : 0);
            }
            var free = places.Where(p => screen.Contains(p) && !taken.Any(t => t.IntersectsWith(p))).OrderBy(Hidden).ToArray();
            if (free.Length > 0) return free[0];
            foreach (var place in places)
                if (screen.Contains(place) && !target.IntersectsWith(place)) return place;
            // A target that fills the screen gets its label inside.
            return new Rect(new Point(x, Fit(target.Y + 24, size.Height, height)), size);
        }

        static Point Edge(Rect r, Point to)
        {
            var c = Middle(r);
            var d = to - c;
            if (d.Length < 1) return c;
            double k = Math.Min(Math.Abs(d.X) < 0.01 ? 1e9 : r.Width / 2 / Math.Abs(d.X), Math.Abs(d.Y) < 0.01 ? 1e9 : r.Height / 2 / Math.Abs(d.Y));
            return c + d * Math.Min(1, k);
        }

        void Arrow(Hand hand, Point a, Point b, int delay)
        {
            var d = b - a;
            if (d.Length < 18) return;
            d.Normalize();
            Ink(marks, hand.Arrow(a, b - d * 5), Pen, 3, 420, delay);
        }

        static Geometry Lines(bool fill, Point[][] lines)
        {
            var g = new StreamGeometry();
            using (var c = g.Open())
                foreach (var line in lines)
                {
                    c.BeginFigure(line[0], fill, fill);
                    c.PolyLineTo(line.Length > 1 ? line.Skip(1).ToArray() : new[] { line[0] + new Vector(0.1, 0) }, true, true);
                }
            return g;
        }

        void Ink(Canvas on, Point[][] lines, Brush color, double width, double ms, int delay, bool pulse = false) =>
            Ink(on, Lines(false, lines), lines.Max(Length), color, width, ms, delay, pulse);

        static double Length(Point[] line) => line.Skip(1).Zip(line, (a, b) => (a - b).Length).Sum();

        // length is at least that of the longest line, so one dash covers it while it is being drawn.
        void Ink(Canvas on, Geometry shape, double length, Brush color, double width, double ms, int delay, bool pulse)
        {
            var path = new Path
            {
                Data = shape, Stroke = color, StrokeThickness = width,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round
            };
            on.Children.Add(path);
            if (still) return;
            double units = length / path.StrokeThickness + 2;
            path.StrokeDashArray = new DoubleCollection { units, units };
            path.StrokeDashOffset = units;
            path.Visibility = Visibility.Hidden; // a round cap would show as a dot before its turn
            var show = new ObjectAnimationUsingKeyFrames { BeginTime = TimeSpan.FromMilliseconds(delay) };
            show.KeyFrames.Add(new DiscreteObjectKeyFrame(Visibility.Visible, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            path.BeginAnimation(UIElement.VisibilityProperty, show);
            var draw = new DoubleAnimation(units, 0, TimeSpan.FromMilliseconds(ms))
                { BeginTime = TimeSpan.FromMilliseconds(delay), EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } };
            draw.Completed += (s, e) => path.StrokeDashArray = null;
            path.BeginAnimation(Shape.StrokeDashOffsetProperty, draw);
            if (pulse)
                path.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1, 0.35, TimeSpan.FromMilliseconds(500))
                    { BeginTime = TimeSpan.FromMilliseconds(delay + ms + 300), AutoReverse = true, RepeatBehavior = new RepeatBehavior(4) });
        }

        void Fade(UIElement e, int delay)
        {
            if (still) return;
            e.Opacity = 0;
            e.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220))
                { BeginTime = TimeSpan.FromMilliseconds(delay) });
        }

        static Brush Colour(string text)
        {
            try { return text != null && ColorConverter.ConvertFromString(text) is Color c ? new SolidColorBrush(Color.FromRgb(c.R, c.G, c.B)) : Pen; }
            catch (FormatException) { return Pen; }
        }

        public async Task InkAsync(Stroke stroke, Picture frame, CancellationToken ct)
        {
            double ms = await view.Dispatcher.InvokeAsync(() => closed ? 0 : Add(stroke, frame), DispatcherPriority.Normal, ct);
            if (ms > 0 && !still) await Task.Delay((int)ms, ct).ConfigureAwait(false);
        }

        double Add(Stroke stroke, Picture frame)
        {
            if (!hasSketch) Cover(frame.Area);
            Point Map(double x, double y) { var p = frame.ToScreen(x, y); return At(p.X, p.Y); }
            double zoom = (Map(100, 0) - Map(0, 0)).Length / 100;
            hasSketch = true;
            sketchTimer.Stop();
            sketchTimer.Start();
            var color = Colour(stroke.Color);
            if (stroke.Write != null)
            {
                var text = new TextBlock
                {
                    Text = stroke.Write, Foreground = color, FontFamily = new FontFamily("Segoe Print"), FontWeight = FontWeights.Bold,
                    FontSize = Math.Max(16, Math.Min(stroke.Size <= 0 ? 40 : stroke.Size * zoom, 160)), TextWrapping = TextWrapping.Wrap
                };
                var at = Map(stroke.At[0], stroke.At[1]);
                text.MaxWidth = Math.Max(120, view.ActualWidth - at.X - 12);
                text.Measure(new Size(text.MaxWidth, double.PositiveInfinity));
                Canvas.SetLeft(text, at.X);
                Canvas.SetTop(text, Math.Max(0, Math.Min(at.Y, view.ActualHeight - text.DesiredSize.Height)));
                // Nobody writes perfectly level on a board.
                text.RenderTransform = new RotateTransform(-1 - stroke.Write.Length % 3 * 0.6);
                sketch.Children.Add(text);
                double time = Math.Min(1500, 120 + 45 * stroke.Write.Length);
                if (!still)
                {
                    var clip = new RectangleGeometry(new Rect(-10, -10, 0, text.DesiredSize.Height + 20));
                    text.Clip = clip;
                    clip.BeginAnimation(RectangleGeometry.RectProperty, new RectAnimation(clip.Rect,
                        new Rect(-10, -10, text.DesiredSize.Width + 20, text.DesiredSize.Height + 20), TimeSpan.FromMilliseconds(time)));
                }
                return time;
            }
            var hand = new Hand(stroke.Path);
            var lines = Drawing.Lines(stroke.Path).Select(l => hand.Wobble(l.Select(p => Map(p.X, p.Y)).ToArray(), 2.2)).ToArray();
            if (lines.Length == 0) return 0;
            double length = lines.Sum(Length);
            double pace = Math.Max(90, Math.Min(length / 2.5, 450));
            if (stroke.Fill)
            {
                var body = new Path { Data = Geometry.Combine(Lines(true, lines), Geometry.Empty, GeometryCombineMode.Union, null), Fill = color };
                Fade(body, 0);
                sketch.Children.Add(body);
            }
            Ink(sketch, lines, color, Math.Max(1.5, Math.Min(stroke.Size <= 0 ? 3 : stroke.Size * zoom, 40)), pace, 0);
            return pace;
        }

        public void Clear(bool all) => Ui(() =>
        {
            markTimer.Stop();
            marks.Children.Clear();
            shown = new Spot[0];
            if (all)
            {
                sketchTimer.Stop();
                sketch.Children.Clear();
                hasSketch = false;
            }
            HideIfEmpty();
        });

        void HideIfEmpty() { if (marks.Children.Count == 0 && sketch.Children.Count == 0) view.Hide(); }

        public void Dispose()
        {
            closed = true;
            markTimer.Stop();
            sketchTimer.Stop();
            view.Close();
        }
    }
}
