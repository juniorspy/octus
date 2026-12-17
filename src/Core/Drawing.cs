using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;

namespace Octus
{
    // A view of part of the screen. The assistant gives positions in picture pixels, never in screen pixels.
    internal sealed record Picture(byte[] Data, string Type, Box Area, int Width, int Height)
    {
        public Point ToScreen(double x, double y) =>
            new Point(Area.X + x * Area.Width / Width, Area.Y + y * Area.Height / Height);

        public Box ToScreen(int[] box)
        {
            var a = ToScreen(box[0], box[1]);
            var b = ToScreen((double)box[0] + box[2], (double)box[1] + box[3]);
            return new Box((int)a.X, (int)a.Y, (int)(b.X - a.X), (int)(b.Y - a.Y));
        }

        public int[] FromScreen(Box b) => new[]
        {
            (int)Math.Ceiling((b.X - Area.X) * (double)Width / Area.Width), (int)Math.Ceiling((b.Y - Area.Y) * (double)Height / Area.Height),
            (int)(b.Width * (double)Width / Area.Width), (int)(b.Height * (double)Height / Area.Height)
        };
    }

    internal sealed record Stroke(string Path, string Pick)
    {
        // Only for writing on the screen.
        public string Write { get; init; }
        public int[] At { get; init; }
        public string Color { get; init; }
        public double Size { get; init; }
        public bool Fill { get; init; }
    }

    // Strokes are drawn while the assistant is still writing the rest of them.
    internal sealed class StrokeFeed
    {
        readonly Func<CancellationToken, Task<Stroke>> next;
        public StrokeFeed(Func<CancellationToken, Task<Stroke>> next) { this.next = next; }
        public int Drawn, Skipped;
        public string Note = "";
        public Task<Stroke> NextAsync(CancellationToken ct) => next(ct);
        public string Summary => "Drew " + Drawn + " strokes." + (Skipped > 0 ? " Skipped " + Skipped + ". " + Note : "");
    }

    internal static class Drawing
    {
        internal const int MaxStrokes = 150;
        static readonly HashSet<string> Studios = new(StringComparer.OrdinalIgnoreCase)
        {
            "mspaint", "paintdotnet", "krita", "gimp", "inkscape", "photoshop", "illustrator", "clipstudiopaint", "mypaint",
            "figma", "excalidraw", "microsoft.whiteboard", "sketchbook"
        };
        public static bool Studio(string app) =>
            Studios.Contains(app ?? "") || (app ?? "").StartsWith("gimp-", StringComparison.OrdinalIgnoreCase);

        public static int[] Numbers(object value, int count)
        {
            if (value is string || !(value is IEnumerable list)) return null;
            var all = list.Cast<object>().ToArray();
            if (all.Length != count || all.Any(v => !(v is int || v is decimal || v is double))) return null;
            var d = all.Select(Convert.ToDouble).ToArray();
            return d.Any(v => double.IsNaN(v) || Math.Abs(v) > 20000) ? null : d.Select(v => (int)Math.Round(v)).ToArray();
        }

        public static Stroke Parse(string line)
        {
            try
            {
                var o = Json.Object(line);
                string path = o.Str("d");
                string write = Text.Clean(o.Str("write"), 200);
                var at = Numbers(o.Get("at"), 2);
                if (path.Length > 8000 || (path.Length == 0 && (write.Length == 0 || at == null))) return null;
                string pick = o.Str("pick"), color = o.Str("color");
                return new Stroke(path, pick.Length == 0 ? null : pick)
                {
                    Write = path.Length == 0 ? write : null, At = at, Color = color.Length == 0 ? null : color, Size = o.Number("size") ?? 0,
                    Fill = o.Get("fill") is true
                };
            }
            catch (Exception e) when (e is ArgumentException || e is InvalidOperationException) { return null; }
        }

        // One list of points per pen drag, in picture pixels.
        public static List<Point[]> Lines(string path)
        {
            var lines = new List<Point[]>();
            Geometry shape;
            try { shape = Geometry.Parse(path); }
            catch (Exception e) when (e is FormatException || e is InvalidOperationException || e is ArgumentException || e is OverflowException)
            { return lines; }
            foreach (var figure in shape.GetFlattenedPathGeometry(0.4, ToleranceType.Absolute).Figures)
            {
                var points = new List<Point> { figure.StartPoint };
                foreach (var segment in figure.Segments)
                    if (segment is PolyLineSegment many) points.AddRange(many.Points);
                    else if (segment is LineSegment one) points.Add(one.Point);
                if (figure.IsClosed) points.Add(figure.StartPoint);
                if (points.Any(p => double.IsNaN(p.X) || double.IsNaN(p.Y) || double.IsInfinity(p.X) || double.IsInfinity(p.Y))) continue;
                lines.Add(points.ToArray());
            }
            return lines;
        }

        // Keeps the pen inside the canvas. A line that leaves it is cut there, not bent along the edge.
        public static List<Point[]> Inside(Point[] line, Box canvas)
        {
            var parts = new List<Point[]>();
            var now = new List<Point>();
            double left = canvas.X + 2, top = canvas.Y + 2, right = canvas.X + canvas.Width - 3, bottom = canvas.Y + canvas.Height - 3;
            void Cut() { if (now.Count > 0) parts.Add(Thin(now)); now.Clear(); }
            void Add(Point p) { if (p.X >= left && p.X <= right && p.Y >= top && p.Y <= bottom) now.Add(p); else Cut(); }
            if (line.Length == 0) return parts;
            Add(line[0]);
            double length = 0;
            for (int i = 1; i < line.Length && length < 60000; i++)
            {
                var step = line[i] - line[i - 1];
                length += step.Length;
                int n = Math.Max(1, (int)Math.Ceiling(Math.Min(step.Length, 60000) / 6));
                for (int k = 1; k <= n; k++) Add(line[i - 1] + step * ((double)k / n));
            }
            Cut();
            return parts;
        }

        // Apps join the points with straight lines, so the pen only needs to stop where the line bends.
        static Point[] Thin(List<Point> line)
        {
            const double bend = 0.6, reach = 80;
            var kept = new List<Point> { line[0] };
            int from = 0;
            for (int i = 2; i < line.Count; i++)
            {
                var along = line[i] - line[from];
                bool straight = along.Length <= reach && along.Length > 0;
                for (int k = from + 1; straight && k < i; k++)
                    straight = Math.Abs(Vector.CrossProduct(along, line[k] - line[from])) / along.Length <= bend &&
                        Vector.Multiply(along, line[k] - line[from]) >= 0;
                if (straight) continue;
                from = i - 1;
                kept.Add(line[from]);
            }
            if (line.Count > 1) kept.Add(line[line.Count - 1]);
            return kept.ToArray();
        }

        // True when every given place looks different in the new picture. Other movement, such as clocks, does not count.
        public static bool Changed(Scene before, Scene after, params int[][] places)
        {
            Picture a = before.Picture, b = after.Picture;
            if (a == null || b == null || before.Window != after.Window || !a.Area.Equals(b.Area) || a.Width != b.Width || a.Height != b.Height) return false;
            using var one = new System.Drawing.Bitmap(new System.IO.MemoryStream(a.Data));
            using var two = new System.Drawing.Bitmap(new System.IO.MemoryStream(b.Data));
            foreach (var at in places)
            {
                if (at == null) continue;
                int all = 0, different = 0;
                for (int x = Math.Max(0, at[0] - 14); x < Math.Min(a.Width, at[0] + 15); x++)
                    for (int y = Math.Max(0, at[1] - 14); y < Math.Min(a.Height, at[1] + 15); y++)
                    {
                        var p = one.GetPixel(x, y);
                        var q = two.GetPixel(x, y);
                        all++;
                        if (Math.Abs(p.R - q.R) + Math.Abs(p.G - q.G) + Math.Abs(p.B - q.B) > 60) different++;
                    }
                if (different * 10 < all) return false;
            }
            return true;
        }

        public static Box Overlap(Box a, Box b)
        {
            int x = Math.Max(a.X, b.X), y = Math.Max(a.Y, b.Y);
            return new Box(x, y, Math.Max(0, Math.Min(a.X + a.Width, b.X + b.Width) - x),
                Math.Max(0, Math.Min(a.Y + a.Height, b.Y + b.Height) - y));
        }
    }
}
