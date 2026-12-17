using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Octus
{
    internal static partial class Tests
    {
        sealed class FakeGlass : IGlass
        {
            public List<Spot[]> Shown = new();
            public List<Stroke> Ink = new();
            public int Cleared;
            public Action<Spot[]> OnShow;
            public bool HasSketch => Ink.Count > 0;
            public void Show(Spot[] spots, Box[] others) { Shown.Add(spots); OnShow?.Invoke(spots); }
            public Task InkAsync(Stroke s, Picture frame, CancellationToken ct) { Ink.Add(s); return Task.CompletedTask; }
            public void Clear(bool sketch) => Cleared++;
        }

        // A window the "person" can change while the agent waits.
        sealed class Lesson : IDesktop
        {
            public volatile Scene Now;
            public List<string> Done = new();
            public Task<Scene> ReadAsync(CancellationToken ct) => Task.FromResult(Now);
            public Task<OpenKind> KindAsync(Scene s, Item i, CancellationToken ct) => Task.FromResult(OpenKind.Unknown);
            public Task PerformAsync(AgentStep step, Scene s, CancellationToken ct) { Done.Add(step.Action); return Task.CompletedTask; }
        }

        static async Task GuideRules()
        {
            foreach (var q in new[] { "¿Cómo guardo esto?", "dónde está el botón de imprimir", "enséñame a mandar un correo", "how do I save this",
                "show me where the settings are", "¿me puedes enseñar a subir una foto?", "ayúdame a encontrar mis fotos" }) Assert(Guide.Question(q), "lesson: " + q);
            foreach (var q in new[] { "abre descargas", "muéstrame las fotos", "scroll down", "comprime esto", "selecciona cómo" }) Assert(!Guide.Question(q), "not a lesson: " + q);

            var save = Control("c1", "Button", "Guardar");
            var screen = Screen("notepad", save, Control("c2", "Button", "Enviar"));
            Assert(Guide.Tight(Control("c1", "CheckBox", "Urgent") with { Bounds = new Box(0, 0, 467, 18) }).Width < 120 &&
                Guide.Tight(Control("c1", "Edit", "Title") with { Bounds = new Box(0, 0, 467, 18) }).Width == 467, "a tick box mark hugs its words");
            AgentStep P(string s) => CliAgent.Parse(s);
            string point = "{\"action\":\"point\",\"marks\":[{\"target\":\"c1\",\"shape\":\"circle\",\"text\":\"Pulsa aquí\"}],\"wait\":true,\"risk\":\"safe\",\"say\":\"Pulsa el botón Guardar\"}";
            Assert(AgentSafety.Review(P(point), screen, OpenKind.Unknown, false) == Risk.Reversible, "pointing runs directly");
            Assert(AgentSafety.Review(P(point.Replace("c1", "c2")), screen, OpenKind.Unknown, false) == Risk.Reversible, "pointing at Send presses nothing");
            Throws<OctusException>(() => AgentSafety.Review(P(point.Replace("c1", "c9")), screen, OpenKind.Unknown, false), "unknown mark target");
            Throws<OctusException>(() => AgentSafety.Review(P("{\"action\":\"point\",\"marks\":[{\"at\":[5,5]}]}"), screen, OpenKind.Unknown, false), "a position needs a picture");
            Assert(Guide.Parse(new object[] { 1 }) == null && P("{\"action\":\"point\",\"marks\":\"x\"}").Marks == null, "bad marks");
            var word = Drawing.Parse("{\"write\":\"Hola\",\"at\":[10,20],\"color\":\"#f00\",\"size\":40}");
            Assert(word.Write == "Hola" && word.At[1] == 20 && Drawing.Parse("{\"write\":\"Hola\"}") == null, "written words need a position");
            Assert(CliAgent.Drawn("{\"action\":\"sketch\",\"text\":\"hola\",\"risk\":\"safe\"}\n", false, out _, out _), "sketches stream too");

            Assert(Guide.TrayName("Network MyWifi\nInternet access") == "Network" && Guide.TrayName("Mostrar iconos ocultos") == "Mostrar iconos ocultos", "tray details stay private");
            var center = new System.Windows.Point(200, 100);
            var round = new Hand("a").Circle(center, 80, 40);
            Assert(round.All(p => Math.Pow((p.X - 200) / 80, 2) + Math.Pow((p.Y - 100) / 40, 2) > 0.97) && (round[0] - round.Last()).Length > 8 &&
                round.SequenceEqual(new Hand("a").Circle(center, 80, 40)) && !round.SequenceEqual(new Hand("b").Circle(center, 80, 40)),
                "a hand-drawn circle goes around its target, stays open and is repeatable");
            var eye = Enumerable.Range(0, 13).Select(i => new System.Windows.Point(Math.Cos(i * 0.5236) * 6, Math.Sin(i * 0.5236) * 6)).ToArray();
            Assert(new Hand("a").Wobble(eye, 2.2).All(p => Math.Abs(((System.Windows.Vector)p).Length - 6) < 1.6), "small details keep their shape");
            var start = Control("t1", "Button", "Start") with { Bounds = new Box(400, 1000, 50, 50) };
            var shell = screen with { Controllable = false, Items = new Item[0], Shell = new[] { start } };
            Assert(Guide.Place(P(point.Replace("c1", "t1")).Marks, shell)[0].Bounds.X == 400 && Json.Write(Agent.Observation("x", shell, "", 1)).Contains("\"taskbar\":[{\"id\":\"t1\""),
                "the Start button can be pointed at from anywhere");
            Throws<OctusException>(() => AgentSafety.Review(P("{\"action\":\"click\",\"target\":\"t1\",\"risk\":\"safe\"}"), screen with { Shell = new[] { start } }, OpenKind.Unknown, false), "the taskbar is not pressed");

            var open = shell with { Menu = new Box(460, 82, 1000, 938) };
            Assert(AgentSafety.Review(P(point.Replace("c1", "gone")), open, OpenKind.Unknown, false) == Risk.Reversible &&
                Json.Write(Agent.Observation("x", open, "", 1)).Contains("\"marks_hidden\":true"), "the Start menu step is explained in words");

            using var limit = new CancellationTokenSource(20000);
            var ct = limit.Token;
            const string done = "{\"action\":\"done\",\"say\":\"Muy bien\"}";
            Lesson desk = null;
            FakeGlass glass = null;
            Agent Teacher(Script script) => new Agent(desk, script, (c, t) => Task.FromResult(true)) { Glass = glass, PollMs = 20, PersonMs = 1500 };

            desk = new Lesson { Now = screen };
            glass = new FakeGlass { OnShow = _ => Task.Run(async () => { await Task.Delay(80); desk.Now = screen with { Title = "Guardado" }; }) };
            var script = new Script(point, done);
            var r = await Teacher(script).RunAsync(Source.Fixture, Say("cómo guardo"), ct);
            Assert(r.Metric.Success && r.Description == "Muy bien" && glass.Shown.Count == 1 && glass.Shown[0][0].Text == "Pulsa aquí" && glass.Cleared > 0 &&
                desk.Done.Count == 0 && script.Seen[1].Contains("The person did something"), "the person does the step, then the lesson goes on");

            desk = new Lesson { Now = screen };
            glass = new FakeGlass { OnShow = s => { if (s[0].Bounds.X == 10) Task.Run(async () => { await Task.Delay(80);
                desk.Now = screen with { Items = new[] { save with { Bounds = new Box(300, 300, 50, 20) }, screen.Items[1] } }; }); } };
            r = await Teacher(new Script(point)).RunAsync(Source.Fixture, Say("cómo guardo"), ct);
            Assert(glass.Shown.Last()[0].Bounds.X == 300 && r.Metric.Outcome == "waited", "marks follow the control, and waiting ends");

            desk = new Lesson { Now = screen };
            glass = new FakeGlass();
            script = new Script(point, "{\"action\":\"click\",\"target\":\"c1\",\"risk\":\"safe\"}", done);
            var teacher = Teacher(script);
            glass.OnShow = _ => Task.Run(async () => { await Task.Delay(60); Assert(teacher.Teaching && teacher.Shared, "person has the mouse"); teacher.Tap(); });
            r = await teacher.RunAsync(Source.Fixture, Say("cómo guardo"), ct);
            Assert(desk.Done.Count == 0 && script.Seen[1].Contains("clicked the marked spot") && script.Seen[2].Contains("The person is doing this"),
                "Octus does not grab the mouse during a lesson");

            desk = new Lesson { Now = screen };
            glass = new FakeGlass();
            script = new Script(point, "{\"action\":\"click\",\"target\":\"c1\",\"risk\":\"safe\"}", done);
            teacher = Teacher(script);
            glass.OnShow = _ => Task.Run(async () => { await Task.Delay(60); teacher.Add("hazlo tú"); });
            r = await teacher.RunAsync(Source.Fixture, Say("cómo guardo"), ct);
            Assert(desk.Done.SequenceEqual(new[] { "click" }) && !teacher.Teaching, "it helps when the person asks");

            desk = new Lesson { Now = screen };
            glass = new FakeGlass();
            script = new Script(point.Replace("\"wait\":true", "\"wait\":false"));
            r = await Teacher(script).RunAsync(Source.Fixture, Say("dónde está guardar"), ct);
            Assert(r.Metric.Success && r.Description == "Pulsa el botón Guardar" && script.Seen.Count == 1 && glass.Cleared == 0, "a where question ends with the mark in place");
            r = await new Agent(desk, new Script(point, done), null).RunAsync(Source.Fixture, Say("dónde"), ct);
            Assert(r.Metric.Success, "no marks layer is reported, not a crash");
        }

        static void SaveGlass(Glass glass, IntPtr behind, string name)
        {
            var surface = glass.Surface;
            var screen = System.Windows.Forms.Screen.FromHandle(behind).Bounds;
            var shot = new RenderTargetBitmap(screen.Width, screen.Height, 96 * screen.Width / surface.ActualWidth, 96 * screen.Height / surface.ActualHeight, PixelFormats.Pbgra32);
            shot.Render(surface);
            var b = Native.Bounds(behind);
            var window = Native.Look(behind, null); // sample window only
            using var back = new Bitmap(screen.Width, screen.Height);
            using (var g = Graphics.FromImage(back))
            using (var w = new Bitmap(new MemoryStream(window.Data)))
            using (var marks = new MemoryStream())
            {
                g.Clear(System.Drawing.Color.SlateGray);
                g.DrawImage(w, new Rectangle(b.X - screen.X, b.Y - screen.Y, b.Width, b.Height));
                var png = new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(shot));
                png.Save(marks);
                using var top = new Bitmap(marks);
                g.DrawImage(top, new Rectangle(0, 0, screen.Width, screen.Height));
            }
            string file = Path.Combine(Path.GetTempPath(), name);
            back.Save(file);
            Console.WriteLine("  " + file);
        }

        // Live assistant and the real marks over a sample form. The "person" presses controls through accessibility, not the mouse.
        static void GuideLive(bool brief = false)
        {
            Exception failed = null;
            var ui = new Thread(() =>
            {
                try
                {
                    View.Init();
                    var glass = new Glass(false, true);
                    var frame = new System.Windows.Threading.DispatcherFrame();
                    var screen = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                    var work = Task.Run(async () => { await StartButtonLive(glass, screen); glass.Clear(true); if (!brief) await GuideLive(glass, screen); });
                    work.ContinueWith(_ => frame.Continue = false);
                    System.Windows.Threading.Dispatcher.PushFrame(frame);
                    glass.Dispose();
                    work.GetAwaiter().GetResult();
                }
                catch (Exception e) { failed = e; }
            });
            ui.SetApartmentState(ApartmentState.STA);
            ui.Start();
            ui.Join();
            if (failed != null) throw failed;
        }

        // Keeps the taskbar and drops everything about the person's window.
        sealed class OnlyTaskbar : IDesktop
        {
            readonly Desktop inner = new Desktop(false);
            public bool Opened;
            public async Task<Scene> ReadAsync(CancellationToken ct)
            {
                var s = await inner.ReadAsync(ct);
                string app = s.App.ToLowerInvariant();
                bool menu = app.Contains("startmenu") || app.Contains("searchhost");
                if (menu) { Opened = true; Console.WriteLine("    Start menu: " + s.App + ", control " + s.Controllable + ", items " + s.Items.Length); }
                return new Scene(s.Window, menu ? s.App : "", menu ? s.Title : "", new Item[0], new string[0], new OtherWindow[0]) { Controllable = false,
                    Shell = s.Shell.Where(i => i.Id.Length > 0 && (i.Label == "Start" || i.Label == "Inicio" || i.Label == "Search" || i.Label == "Buscar")).ToArray() };
            }
            public Task<OpenKind> KindAsync(Scene s, Item i, CancellationToken ct) => Task.FromResult(OpenKind.Unknown);
            public Task PerformAsync(AgentStep step, Scene s, CancellationToken ct) => step.Action == "wait" ? Task.Delay(500, ct) :
                throw new OctusException("not_supported", "Only pointing is available in this test.");
        }

        // Counts mark-coloured pixels really shown on the monitor. The picture itself is not kept.
        static int Visible(Box b)
        {
            using var shot = new Bitmap(b.Width + 60, b.Height + 60);
            using (var g = Graphics.FromImage(shot)) g.CopyFromScreen(b.X - 30, b.Y - 30, 0, 0, shot.Size);
            int count = 0;
            for (int x = 0; x < shot.Width; x++) for (int y = 0; y < shot.Height; y++)
                { var c = shot.GetPixel(x, y); if (Math.Abs(c.R - 255) < 12 && Math.Abs(c.G - 74) < 12 && Math.Abs(c.B - 28) < 12) count++; }
            return count;
        }

        static async Task StartButtonLive(Glass glass, System.Windows.Threading.Dispatcher ui)
        {
            for (int i = 0; i < 5; i++)
            {
                double at = Time.Now;
                var scene = await new Desktop(false).ReadAsync(CancellationToken.None);
                Console.WriteLine("  read " + Time.Ms(Time.Now - at) + " ms, window items " + scene.Items.Length + ", taskbar " + scene.Shell.Length);
                Assert(scene.Shell.Length > 3, "the taskbar is always listed");
            }
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var started = Time.Now;
            var desk = new OnlyTaskbar();
            using var brain = LiveAssistant.CreateAgent();
            var r = await new Agent(desk, brain, (c, t) => Task.FromResult(false)) { Glass = glass }
                .RunAsync(Source.Typed, Say("enséñame dónde está el botón de inicio"), limit.Token);
            Console.WriteLine("Start button: " + r.Metric.Outcome + ", " + Time.Ms(Time.Now - started) + " ms. " + r.Description);
            await Task.Delay(5500); // after the pulse, which changes the colour
            Assert(r.Metric.Success && r.Metric.Operation == "point" && glass.Spots.Length == 1, "pointed at the Start button");
            int seen = Visible(glass.Spots[0].Bounds);
            Console.WriteLine("  mark pixels on the monitor: " + seen);
            Assert(seen > 100, "the mark shows above the taskbar");
            glass.Clear(false);
            // Open the Start menu the way a person would, and see what Octus can do there.
            var button = AutomationElement.FromHandle(Desktop.Taskbar()).FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "StartButton"));
            var press = (TogglePattern)button.GetCurrentPattern(TogglePattern.Pattern);
            Assert(press.Current.ToggleState == ToggleState.Off, "the Start menu starts closed");
            press.Toggle();
            try
            {
                await Task.Delay(1500);
                var menu = await new Desktop(false).ReadAsync(limit.Token);
                for (int i = 0; i < 3 && !menu.Menu.HasValue; i++)
                {
                    if (press.Current.ToggleState == ToggleState.Off) press.Toggle();
                    await Task.Delay(1500);
                    menu = await new Desktop(false).ReadAsync(limit.Token);
                }
                Console.WriteLine("  in front: " + menu.App + ", controllable " + menu.Controllable + ", items " + menu.Items.Length + ", taskbar " + menu.Shell.Length);
                var b = Native.Bounds(menu.Window);
                Console.WriteLine("  window " + b.X + "," + b.Y + " " + b.Width + "x" + b.Height);
                Assert(menu.Menu.HasValue, "the open Start menu is recognised");
                await ui.InvokeAsync(() =>
                {
                    using var overlay = new Overlay();
                    overlay.Start(menu.Window);
                    overlay.Update(new ProgressInfo("Guide", "Escribe con el teclado la palabra Calculadora y después pulsa la tecla Enter", Highlight: menu.Menu));
                    overlay.Avoid(new Spot[0]);
                    var place = overlay.Place;
                    Console.WriteLine("  message " + place.X + "," + place.Y + " " + place.Width + "x" + place.Height);
                    Assert(Drawing.Overlap(place, b).Width == 0 || Drawing.Overlap(place, b).Height == 0, "the message is beside the menu");
                });
            }
            finally
            {
                // Leave the person's Start menu closed.
                for (int i = 0; i < 4 && (await new Desktop(false).ReadAsync(CancellationToken.None)).Menu.HasValue; i++) { Input.Chord(Native.GetForegroundWindow(), Keys.Chord("esc"), CancellationToken.None); await Task.Delay(900); }
                Console.WriteLine("  Start menu closed: " + !(await new Desktop(false).ReadAsync(CancellationToken.None)).Menu.HasValue);
            }
        }

        static async Task GuideLive(Glass glass, System.Windows.Threading.Dispatcher ui)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            var ct = limit.Token;
            using var form = Process.Start(new ProcessStartInfo(typeof(Tests).Assembly.Location, "--fixture-window") { UseShellExecute = false });
            try
            {
                for (int i = 0; i < 50 && form.MainWindowHandle == IntPtr.Zero; i++) { await Task.Delay(100, ct); form.Refresh(); }
                Assert(Input.Activate(form.MainWindowHandle), "sample form in front");
                await Task.Delay(400, ct);
                int shot = 0;
                string Toggle() => AutomationElement.FromHandle(form.MainWindowHandle).FindFirst(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.NameProperty, "Urgent")).GetCurrentPattern(TogglePattern.Pattern) is TogglePattern p && Do(p) ? "ticked" : "";
                bool Do(TogglePattern p) { if (p.Current.ToggleState != ToggleState.On) p.Toggle(); return true; }
                foreach (var request in new[] { "¿Dónde escribo el título?", "Enséñame a marcar esto como urgente", "escribe en la pantalla Hola abuela con un corazón rojo al lado" })
                {
                    var started = Time.Now;
                    double first = 0;
                    using var brain = LiveAssistant.CreateAgent();
                    var agent = new Agent(new OnlyWindow(new Desktop(), form.MainWindowHandle), brain, (c, t) => Task.FromResult(false), p =>
                    {
                        if (p.Phase != "Guide" && p.Phase != "Drawing" && p.Phase != "Acting") return;
                        if (first == 0) first = Time.Now - started;
                        Console.WriteLine("  " + Time.Ms(Time.Now - started) + " ms " + p.Phase + ": " + p.Detail);
                        if (p.Phase != "Guide") return;
                        try { ui.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle); Thread.Sleep(1100); ui.Invoke(() => { glass.Surface.UpdateLayout(); SaveGlass(glass, form.MainWindowHandle, "octus-guide-" + ++shot + ".png"); }); } catch (Exception e) { Console.WriteLine(e); throw; }
                        if (request.Contains("urgente")) Task.Delay(1500).ContinueWith(_ => Toggle());
                    }) { Glass = glass, PersonMs = 20000 };
                    var r = await agent.RunAsync(Source.Typed, Say(request), ct);
                    Console.WriteLine("Guide: " + r.Metric.Outcome + ", " + r.Metric.Steps + " steps, " + Time.Ms(Time.Now - started) + " ms. " + r.Description);
                    Assert(r.Metric.Success && r.Metric.Operation == (request.StartsWith("escribe") ? "sketch" : "point"), "showed it: " + request);
                }
                Assert(glass.HasSketch, "writing is on the screen");
                await Task.Delay(1600, ct);
                var b = Native.Bounds(form.MainWindowHandle);
                Assert(AutomationElement.FromPoint(new System.Windows.Point(b.X + b.Width / 2, b.Y + b.Height / 2)).Current.ProcessId == form.Id, "clicks pass through the marks");
                string lesson = "enséñame a guardar el archivo. The PC is teaching this and just told the person: Pulsa el botón Guardar";
                foreach (var words in new[] { "ya lo hice", "no lo encuentro", "¿y ahora qué?", "hazlo tú por favor", "se me abrió otra cosa" })
                    Assert(await Intake.AskAsync(new Jev(Settings.Key("openrouter")), words, lesson, new string[0], ct) is Intent.Amend or Intent.Request, "heard in a lesson: " + words);
                foreach (var words in new[] { "Carlos, ¿quieres café?", "no mamá, llego a las ocho" })
                    Assert(await Intake.AskAsync(new Jev(Settings.Key("openrouter")), words, lesson, new string[0], ct) == Intent.Background, "ignored in a lesson: " + words);
                await ui.InvokeAsync(() => { glass.Clear(false); glass.Surface.UpdateLayout(); SaveGlass(glass, form.MainWindowHandle, "octus-guide-" + ++shot + ".png"); });
                var scene = await new Desktop().ReadAsync(ct);
                Assert(scene.Items.First(i => i.Label == "Title").Value.Length == 0 && scene.Words.Contains("Status: draft"), "the form itself was not touched");
            }
            finally { if (!form.HasExited) form.Kill(); }
        }
    }
}
