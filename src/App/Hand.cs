using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;

namespace Octus
{
    // Turns exact shapes into lines that look drawn by hand with a marker. The same seed gives the
    // same drawing, so a mark does not change its look when it follows a moving window.
    internal sealed class Hand
    {
        const double Step = 5;
        readonly Random random;
        public Hand(string seed)
        {
            int hash = 17;
            foreach (char c in seed) hash = unchecked(hash * 31 + c);
            random = new Random(hash);
        }

        double Between(double low, double high) => low + random.NextDouble() * (high - low);

        // A round that starts near the top, drifts outwards and passes its own start. It never cuts into what it surrounds.
        public Point[] Circle(Point center, double rx, double ry)
        {
            double from = Between(-2.2, -1.7), turn = 2 * Math.PI + Between(0.35, 0.65), phase = Between(0, 6), drift = Between(5, 9);
            int n = Math.Max(40, (int)((rx + ry) * 3.3 / Step));
            return Enumerable.Range(0, n + 1).Select(i =>
            {
                double t = (double)i / n, a = from + turn * t;
                double wide = 1.5 + drift * t + 1.6 * Math.Sin(2 * a + phase) + 1.2 * Math.Sin(3 * a - phase);
                return new Point(center.X + (rx + wide) * Math.Cos(a), center.Y + (ry + wide * 0.8) * Math.Sin(a));
            }).ToArray();
        }

        // One line around the corner points, with soft corners and a short overlap at the end.
        public Point[] Box(Rect r)
        {
            double Off() => Between(-1, 3.5);
            var a = new Point(r.X - Off(), r.Y - Off());
            var b = new Point(r.Right + Off(), r.Y - Off());
            var c = new Point(r.Right + Off(), r.Bottom + Off());
            var d = new Point(r.X - Off(), r.Bottom + Off());
            var end = new Point(Math.Min(r.Right, a.X + Between(22, 40)), a.Y - Between(3, 6));
            return Wobble(Soften(new[] { a, b, c, d, new Point(a.X - Between(0, 3), a.Y - Between(2, 5)), end }, 9), 1.8);
        }

        // A slightly bowed line, the way an arm swings.
        public Point[] Line(Point a, Point b, double bow = 0.05)
        {
            var d = b - a;
            if (d.Length < 2) return new[] { a, b };
            var side = new Vector(-d.Y, d.X) * (random.Next(2) == 0 ? -1 : 1) * Between(bow * 0.6, bow);
            var pull = a + d * Between(0.4, 0.6) + side * 2;
            int n = Math.Max(4, (int)(d.Length / Step));
            return Wobble(Enumerable.Range(0, n + 1).Select(i =>
            {
                double t = (double)i / n, u = 1 - t;
                return new Point(u * u * a.X + 2 * u * t * pull.X + t * t * b.X, u * u * a.Y + 2 * u * t * pull.Y + t * t * b.Y);
            }).ToArray(), 0.9);
        }

        public Point[][] Arrow(Point a, Point tip)
        {
            var shaft = Line(a, tip, 0.11);
            // The head follows the end of the curve, not the straight direction.
            var d = tip - shaft[Math.Max(0, shaft.Length - 4)];
            if (d.Length < 0.1) d = tip - a;
            d.Normalize();
            var side = new Vector(-d.Y, d.X);
            Point Wing(int way) => tip - d * Between(15, 20) + side * way * Between(9, 13);
            return new[] { shaft, Soften(new[] { Wing(1), tip + d * Between(0, 2), Wing(-1) }, 2) };
        }

        // Slow waves along the line. The ends stay put and short details move less, so faces and letters keep their shape.
        public Point[] Wobble(Point[] line, double strength)
        {
            var p = Even(line);
            double length = (p.Length - 1) * Step;
            if (p.Length < 4) return line;
            double size = Math.Min(strength, length * 0.012 + 0.2), one = Between(170, 260), two = Between(60, 95), x = Between(0, 6), y = Between(0, 6);
            var moved = new Point[p.Length];
            for (int i = 0; i < p.Length; i++)
            {
                var along = p[Math.Min(i + 1, p.Length - 1)] - p[Math.Max(i - 1, 0)];
                if (along.Length < 0.01) { moved[i] = p[i]; continue; }
                along.Normalize();
                double at = i * Step, ease = Math.Min(1, Math.Min(at, length - at) / 20);
                double wave = Math.Sin(at / one * 6.28 + x) + 0.45 * Math.Sin(at / two * 6.28 + y);
                moved[i] = p[i] + new Vector(-along.Y, along.X) * wave * size * ease;
            }
            return moved;
        }

        static Point[] Even(Point[] line)
        {
            var result = new List<Point> { line[0] };
            double left = Step;
            for (int i = 1; i < line.Length; i++)
            {
                var from = line[i - 1];
                var d = line[i] - from;
                double length = d.Length;
                if (length < 0.001) continue;
                d /= length;
                double at = left;
                for (; at < length; at += Step) result.Add(from + d * at);
                left = at - length;
            }
            result.Add(line[line.Length - 1]);
            return result.ToArray();
        }

        static Point[] Soften(Point[] corners, double radius)
        {
            var line = new List<Point> { corners[0] };
            for (int i = 1; i < corners.Length - 1; i++)
            {
                Vector back = corners[i - 1] - corners[i], on = corners[i + 1] - corners[i];
                double r = Math.Min(radius, Math.Min(back.Length, on.Length) / 2);
                if (r < 0.5) { line.Add(corners[i]); continue; }
                back.Normalize();
                on.Normalize();
                Point a = corners[i] + back * r, b = corners[i] + on * r;
                for (int k = 0; k <= 5; k++)
                {
                    double t = k / 5.0, u = 1 - t;
                    line.Add(new Point(u * u * a.X + 2 * u * t * corners[i].X + t * t * b.X, u * u * a.Y + 2 * u * t * corners[i].Y + t * t * b.Y));
                }
            }
            line.Add(corners[corners.Length - 1]);
            return line.ToArray();
        }
    }
}
