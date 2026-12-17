using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Octus
{
    internal static partial class Tests
    {
        static void DrawingRules()
        {
            var lines = Drawing.Lines("M10 10 L110 10 M0 50 A25 25 0 1 0 50 50 Z");
            Assert(lines.Count == 2 && lines[0].Length == 2 && lines[1].Length > 8, "each M starts a pen line and arcs become points");
            Assert(Drawing.Lines("M10 nonsense").Count == 0 && Drawing.Lines("").Count == 0, "bad paths are dropped");
            var canvas = new Box(100, 100, 200, 200);
            var cut = Drawing.Inside(Drawing.Lines("M50 150 L350 150")[0], canvas);
            Assert(cut.Count == 1 && cut[0].All(p => p.X >= 100 && p.X <= 300), "the pen stays inside the canvas");
            cut = Drawing.Inside(Drawing.Lines("M150 150 L150 400 L250 400 L250 150")[0], canvas);
            Assert(cut.Count == 2, "a line that leaves the canvas lifts the pen");

            var round = Drawing.Lines("M100 200 A100 100 0 1 0 300 200 A100 100 0 1 0 100 200 Z")[0];
            var thin = Drawing.Inside(round, new Box(0, 0, 500, 500)).Single();
            Assert(thin.Length < 80 && thin.All(p => Math.Abs((p - new System.Windows.Point(200, 200)).Length - 100) < 1.5) &&
                (thin[0] - thin[thin.Length - 1]).Length < 1, "a circle keeps its shape with few points");
            Assert(Drawing.Inside(Drawing.Lines("M10 10 L410 10 L410 210")[0], new Box(0, 0, 500, 500)).Single()
                .Any(p => p.X == 410 && p.Y == 10), "corners are kept");

            var picture = new Picture(new byte[0], "image/png", new Box(200, 100, 800, 400), 400, 200);
            var point = picture.ToScreen(100, 50);
            Assert(point.X == 400 && point.Y == 200 && picture.FromScreen(new Box(400, 200, 80, 40)).SequenceEqual(new[] { 100, 50, 40, 20 }),
                "picture and screen positions convert both ways");

            string head = "{\"action\":\"draw\",\"text\":\"a cat\",\"risk\":\"safe\",\"area\":[0,0,300,150]}";
            Assert(!CliAgent.Drawn(head, false, out _, out _), "an unfinished first line waits");
            Assert(CliAgent.Drawn(head + "\n{\"d\":", false, out var draw, out int used) && used == head.Length + 1 && draw.Area.Length == 4,
                "drawing starts before the reply ends");
            Assert(!CliAgent.Drawn("{\"action\":\"type\",\"text\":\"draw\"}\n", true, out _, out _), "other steps wait for the whole reply");
            Assert(Drawing.Parse("{\"d\":\"M0 0L9 9\",\"pick\":\"c1\"}").Pick == "c1" && Drawing.Parse("{\"d\":5}") == null && Drawing.Parse("x") == null, "stroke lines");

            AgentStep Give(AgentStep s) => s with { Strokes = new StrokeFeed(_ => Task.FromResult<Stroke>(null)) };
            AgentStep At(int x, int y) => CliAgent.Parse("{\"action\":\"click_at\",\"text\":\"blue shape\",\"risk\":\"safe\",\"at\":[" + x + "," + y + "]}");
            Risk Review(Scene s, AgentStep step) => AgentSafety.Review(step, s, OpenKind.Unknown, false);
            var send = Control("c1", "Button", "Enviar") with { Bounds = new Box(220, 120, 40, 20) };
            var red = Control("c2", "ListItem", "Rojo") with { Bounds = new Box(300, 120, 40, 20) };
            var paint = Screen("mspaint", send, red) with { Picture = picture, Canvas = new Box(400, 200, 400, 200) };
            Assert(Review(paint, Give(draw)) == Risk.Reversible, "drawing in Paint runs directly");
            Assert(AgentSafety.DrawArea(draw, paint).X == 400 && AgentSafety.DrawArea(draw, paint).Width == 400, "the area is limited to the canvas");
            Assert(Review(paint with { App = "mail", Canvas = null }, Give(draw)) == Risk.Consequential, "dragging in another app counts down");
            Assert(Review(paint, At(150, 80)) == Risk.Reversible, "a canvas click runs directly");
            Assert(Review(paint, At(15, 15)) == Risk.Destructive && AgentSafety.Title(At(15, 15), paint).Contains("Enviar"), "a position on Send is still Send");
            Assert(Review(paint with { App = "mail", Canvas = null }, At(150, 80)) == Risk.Destructive, "an unknown position needs a click");
            var two = CliAgent.Parse("{\"action\":\"click_at\",\"text\":\"e2 to e4\",\"risk\":\"safe\",\"at\":[150,80],\"then\":[15,15],\"last\":true}");
            Assert(two.Last && two.Then[0] == 15 && Review(paint, two) == Risk.Destructive && Review(paint, two with { Then = new[] { 170, 90 } }) == Risk.Reversible,
                "both places of a double click are checked");
            Throws<OctusException>(() => Review(paint, two with { Then = new[] { 500, 10 } }), "second position outside the picture");
            Assert(Desktop.Site("Your turn • lichess.org - Google Chrome") == Desktop.Site("Waiting • lichess.org - Google Chrome") &&
                Desktop.Site("Chess - Chess.com - Google Chrome") != Desktop.Site("My Bank - Google Chrome"), "pictures stay with one site");
            Scene Shot(params int[] dark)
            {
                using var map = new System.Drawing.Bitmap(400, 200);
                using (var g = System.Drawing.Graphics.FromImage(map))
                {
                    g.Clear(System.Drawing.Color.White);
                    foreach (int x in dark) g.FillRectangle(System.Drawing.Brushes.Black, x - 20, 80, 40, 40);
                }
                using var file = new MemoryStream();
                map.Save(file, System.Drawing.Imaging.ImageFormat.Png);
                return paint with { Picture = picture with { Data = file.ToArray() } };
            }
            int[] from = { 100, 100 }, to = { 300, 100 };
            Assert(Drawing.Changed(Shot(100), Shot(300), from, to) && !Drawing.Changed(Shot(100), Shot(), from, to) &&
                !Drawing.Changed(Shot(100), Shot(100, 200), from, to), "a move counts only when both squares changed");
            Assert(AgentSafety.CanPick(red) && !AgentSafety.CanPick(send) && !AgentSafety.CanPick(null), "a stroke cannot press Send");
            Throws<OctusException>(() => Review(paint, At(500, 10)), "position outside the picture");
            Throws<OctusException>(() => Review(paint with { Picture = null }, At(15, 15)), "no picture, no position");
            Throws<OctusException>(() => Review(paint with { Explorer = true }, Give(draw)), "no drawing in File Explorer");
            Assert(Json.Write(Agent.Observation("x", paint, "", 1)).Contains("\"canvas\":[100,50,200,100]"), "the assistant gets the canvas position");
        }

        // Live assistant, real Paint. Only a Paint window opened by this test is read or touched.
        static async Task DrawLive(string words, string follow)
        {
            if (Process.GetProcessesByName("mspaint").Length > 0) { Console.WriteLine("Paint is already open. Skipped."); return; }
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(4));
            var ct = limit.Token;
            try
            {
                int n = 0;
                foreach (var request in new[] { words, follow })
                {
                    var started = Time.Now;
                    var desk = new OnlyPaint(started);
                    using var brain = LiveAssistant.CreateAgent();
                    var r = await new Agent(desk, brain, (c, t) => { Console.WriteLine("ASK " + c.Risk + " " + c.Title); return Task.FromResult(false); },
                        p => { if (p.Phase == "Acting" || p.Phase == "Drawing") Console.WriteLine("  " + Time.Ms(Time.Now - started) + " ms " + p.Detail); },
                        recent: n == 0 ? null : new[] { words }).RunAsync(Source.Typed, Say(request), ct);
                    Console.WriteLine("Draw: " + r.Metric.Outcome + ", " + r.Metric.Steps + " steps, " + Time.Ms(Time.Now - started) + " ms, " +
                        desk.Strokes + " strokes. " + r.Description);
                    var scene = await desk.ReadAsync(ct);
                    if (scene.Picture != null)
                    {
                        string file = Path.Combine(Path.GetTempPath(), "octus-draw-" + ++n + ".png");
                        File.WriteAllBytes(file, scene.Picture.Data);
                        Console.WriteLine("  " + file);
                    }
                    Assert(r.Metric.Success && desk.Strokes > 0, "drew in Paint");
                }
                // Taking over halfway must stop at once and let go of the mouse button.
                using var take = new CancellationTokenSource();
                double stopped = 0;
                var held = new OnlyPaint(Time.Now) { AfterStroke = k => { if (k == 4) { stopped = Time.Now + 60; take.CancelAfter(60); } } };
                using var artist = LiveAssistant.CreateAgent();
                var end = await new Agent(held, artist, (c, t) => Task.FromResult(false)).RunAsync(Source.Typed, Say("dibuja un barco grande"), take.Token);
                Console.WriteLine("Take over: " + end.Metric.Outcome + " after " + Time.Ms(Time.Now - stopped) + " ms, " + held.Strokes + " strokes.");
                Assert(end.Metric.Outcome == "cancelled" && Time.Now - stopped < 1000 && Native.GetAsyncKeyState(1) >= 0, "stopping releases the pen");
            }
            finally { foreach (var p in Process.GetProcessesByName("mspaint")) using (p) p.Kill(); }
        }

        // Shapes painted on one surface, so Windows reports no names for them.
        internal static void PictureWindow()
        {
            var status = new System.Windows.Controls.TextBlock { Text = "Status: waiting", FontSize = 16 };
            var surface = new System.Windows.Controls.Canvas { Width = 560, Height = 300, Background = System.Windows.Media.Brushes.White };
            void Add(string name, string path, System.Windows.Media.Brush color)
            {
                var shape = new System.Windows.Shapes.Path { Data = System.Windows.Media.Geometry.Parse(path), Fill = color };
                shape.MouseLeftButtonDown += (s, e) => status.Text = "Status: " + name;
                surface.Children.Add(shape);
            }
            Add("red circle", "M60 80 a30 30 0 1 0 60 0 a30 30 0 1 0 -60 0 Z", System.Windows.Media.Brushes.Red);
            Add("blue triangle", "M300 190 l35 60 l-70 0 Z", System.Windows.Media.Brushes.Blue);
            Add("blue circle", "M440 90 a30 30 0 1 0 60 0 a30 30 0 1 0 -60 0 Z", System.Windows.Media.Brushes.Blue);
            var panel = new System.Windows.Controls.StackPanel();
            panel.Children.Add(status);
            panel.Children.Add(surface);
            var window = new System.Windows.Window { Title = "Octus sample picture", Width = 600, Height = 400, Content = panel, Topmost = true };
            window.Loaded += (s, e) => window.Activate();
            var expire = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMinutes(2) };
            expire.Tick += (s, e) => window.Close();
            expire.Start();
            new System.Windows.Application().Run(window);
        }

        static async Task LookLive()
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var ct = limit.Token;
            using var form = Process.Start(new ProcessStartInfo(typeof(Tests).Assembly.Location, "--fixture-picture") { UseShellExecute = false });
            try
            {
                for (int i = 0; i < 50 && form.MainWindowHandle == IntPtr.Zero; i++) { await Task.Delay(100, ct); form.Refresh(); }
                Assert(Input.Activate(form.MainWindowHandle), "sample picture in front");
                await Task.Delay(400, ct);
                var started = Time.Now;
                var asked = new List<Risk>();
                using var brain = LiveAssistant.CreateAgent();
                var r = await new Agent(new OnlyWindow(new Desktop(), form.MainWindowHandle), brain,
                    (c, t) => { asked.Add(c.Risk); Console.WriteLine("ASK " + c.Risk + " " + c.Title); return Task.FromResult(true); },
                    p => { if (p.Phase == "Acting") Console.WriteLine("  " + Time.Ms(Time.Now - started) + " ms " + p.Detail); })
                    .RunAsync(Source.Typed, Say("haz clic en el triángulo azul"), ct);
                var scene = await new Desktop().ReadAsync(ct);
                Console.WriteLine("Look: " + r.Metric.Outcome + ", " + r.Metric.Steps + " steps, " + Time.Ms(Time.Now - started) + " ms. " + r.Description);
                Assert(r.Metric.Success && scene.Words.Contains("Status: blue triangle"), "found and clicked an unlabelled shape");
                Assert(asked.Contains(Risk.Destructive), "the unlabelled click was confirmed");
            }
            finally { if (!form.HasExited) form.Kill(); }
        }

        sealed class OnlyPaint : IDesktop
        {
            readonly Desktop inner = new Desktop();
            readonly double started;
            double waited;
            public Action<int> AfterStroke;
            public int Strokes;
            OtherWindow[] all = new OtherWindow[0]; // never shown to the assistant
            public OnlyPaint(double started) { this.started = started; }
            public async Task<Scene> ReadAsync(CancellationToken ct)
            {
                var s = await inner.ReadAsync(ct);
                all = s.Others;
                var paint = s.Others.Where(w => w.App == "mspaint").ToArray();
                return s.App == "mspaint" ? s with { Others = paint }
                    : new Scene(s.Window, "", "", new Item[0], new string[0], paint) { Controllable = false };
            }
            public Task<OpenKind> KindAsync(Scene s, Item i, CancellationToken ct) => inner.KindAsync(s, i, ct);
            public async Task PerformAsync(AgentStep step, Scene s, CancellationToken ct)
            {
                if (step.Action == "open_url" || (step.Action == "open_app" && !step.Text.ToLowerInvariant().Contains("paint")))
                    throw new OctusException("not_supported", "Only Paint is available in this test.");
                if (step.Strokes != null)
                {
                    var feed = step.Strokes;
                    bool first = true;
                    int given = 0;
                    step = step with { Strokes = new StrokeFeed(async token =>
                    {
                        AfterStroke?.Invoke(++given);
                        double ask = Time.Now;
                        var stroke = await feed.NextAsync(token);
                        waited += Time.Now - ask;
                        if (first) Console.WriteLine("  " + Time.Ms(Time.Now - started) + " ms first stroke");
                        first = false;
                        return stroke;
                    }) };
                }
                try { await inner.PerformAsync(step, step.Action == "open_app" ? s with { Others = all } : s, ct); }
                finally { if (step.Strokes != null) { Strokes += step.Strokes.Drawn; Console.WriteLine("  " + Time.Ms(Time.Now - started) + " ms " + step.Strokes.Summary + " Waited for the assistant " + Time.Ms(waited) + " ms."); } }
            }
        }
    }
}
