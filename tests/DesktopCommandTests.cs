using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Octus
{
    internal static partial class Tests
    {
        sealed class IntakeReply : HttpMessageHandler
        {
            public int Calls;
            public string Body;
            public HttpStatusCode Status = HttpStatusCode.OK;
            public string Choice = "command", Type = "choice", Available = "none";
            public double? Score = .96;
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                Calls++;
                Body = await request.Content.ReadAsStringAsync();
                // An untrusted answer can choose one id, but cannot change the proposed action.
                var intent = new { type = Type, choice = Choice, confidence = Score, action = "open_app", target = "cmd" };
                return new HttpResponseMessage(Status)
                    { Content = new StringContent(Json.Write(new { answers = new { intent, available = new { type = Type, choice = Available, confidence = Score } } })) };
            }
        }

        static async Task SingleCommandRules()
        {
            var paint = DesktopCommand.Propose("Open Paint.");
            Assert(paint == new DesktopCommand("open_app", "paint") && DesktopCommand.Propose("Ábreme Paint, por favor.") == paint,
                "one app action in English and Spanish");
            Assert(DesktopCommand.Propose("Could you open up the Paint app for me?") == paint &&
                DesktopCommand.Propose("Abre la aplicación de Paint.") == paint, "common spoken app name variants");
            Assert(DesktopCommand.Propose("¿Puedes abrir el Bloc de notas, por favor?")?.Target == "bloc de notas" &&
                DesktopCommand.Propose("Desplázate hacia abajo.") == new DesktopCommand("scroll", "down") &&
                DesktopCommand.Propose("Scroll to the top.") == new DesktopCommand("scroll", "top"), "polite and accented forms");
            foreach (var words in new[] { "Open Paint and draw a cat", "Abre Paint y dibuja un gato", "Open Paint, then move it.",
                "Abre Paint para dibujar", "Open Paint with my file", "No abras Paint", "Don't open Paint", "Please don't click Home",
                "How do I open Paint?", "Enséñame a abrir Paint", "Click Send", "Haz clic en Eliminar", "Click Save", "Open Terminal",
                "open Task Manager", "abrir el Símbolo del sistema", @"open C:\Paint", "open https://example.com", "Open Paint & Excel",
                "open Paint\nclick Inbox", "Mom, open Paint", "Cancel", "Stop", "type open paint" })
                Assert(DesktopCommand.Propose(words) == null, "no shortcut for " + words);
            var apps = new[] { ("Paint", "pa"), ("Paint 3D", "3d"), ("Bloc de notas", "np"), ("Calculadora", "ca"), ("Editor", "cmd.exe") };
            Assert(Apps.Exact("Microsoft Paint", apps)?.id == "pa" && Apps.Exact("Notepad", apps)?.id == "np" &&
                Apps.Exact("calculator", apps)?.id == "ca" && Apps.Exact("editor", apps) == null, "exact localized, allowed app only");
            Assert(Apps.Exact("paint", new[] { ("Paint 3D", "id") }) == null &&
                Apps.Exact("paint", new[] { ("Paint", "id"), ("MS Paint", "different") }) == null, "no partial or ambiguous launches");
            var screen = Screen("mail", Control("c1", "Button", "Inbox"));
            var click = DesktopCommand.Propose("Haz clic en el botón Inbox.");
            Assert(click?.Bind(screen)?.Target == "c1" && click.Bind(screen with { Truncated = true }) == null &&
                click.Bind(screen with { Controllable = false }) == null && click.Bind(screen with { Explorer = true }) == null &&
                click.Bind(Screen("mail", Control("c2", "Edit", "Inbox"))) == null, "click only an exact, allowed control");
            Assert(click.Bind(Screen("mail", screen.Items[0], Control("c2", "Button", "Inbox"))) == null, "duplicate label refused");
            var focus = DesktopCommand.Propose("Switch to other");
            Assert(focus?.Bind(screen)?.Target == "w1" &&
                focus.Bind(screen with { Others = new[] { screen.Others[0], screen.Others[0] with { Key = "w2" } } }) == null,
                "one matching window required");
            var reply = new IntakeReply();
            using var http = new HttpClient(reply);
            var jev = new Jev("fixture-key", http);
            var ct = CancellationToken.None;
            const string phrase = "Open Paint.", done = @"{""action"":""done"",""say"":""handled""}";
            var script = new Script(done);
            var desktop = new FakeDesktop { Scene = screen };
            var agent = new Agent(desktop, script, null) { CommandDecider = jev };
            var result = await agent.RunAsync(Source.Fixture, Say(phrase), ct);
            Assert(result.Metric.Success && result.Metric.Model == "local" && !result.Metric.Task && result.Metric.Steps == 1 &&
                result.Metric.EscalatedSteps == 0 && result.Metric.FirstActionMs.HasValue && result.Metric.Confidence == null &&
                script.Seen.Count == 0 && desktop.Reads == 0, "F8 local launch with no assistant turns or screen capture");
            Assert(reply.Calls == 0 && reply.Body == null &&
                desktop.Done[0].InstalledAppId == "windows.paint" && desktop.Done[0].Text == "Paint" && !agent.Add("late"),
                "only the local app id can launch, and the action is final");

            var decision = await Intake.ClassifyAsync(jev, phrase, "Read my notes", Array.Empty<string>(), paint, ct, desktop.IsApp);
            var said = new Transcript(phrase, Source.Soniox, Time.Now, Time.Now, "reference") { Command = decision.command };
            var queued = said with { SpeechEnd = null, EndBasis = "queued" };
            result = await new Agent(desktop, script, null, handsFree: true) { CommandDecider = jev }
                .RunAsync(Source.Soniox, (_, token) => Task.FromResult(queued), ct);
            Assert(decision.intent == Intent.Command && reply.Calls == 0 && result.Metric.Success && result.Metric.FirstActionMs == null &&
                desktop.Done.Count == 2 && script.Seen.Count == 0, "queued hands-free launch stays local");
            foreach (var words in new[] { "Open Paint and draw a cat", "Enséñame a abrir Paint", "Click Send" })
            {
                result = await new Agent(desktop, script, null) { CommandDecider = jev }.RunAsync(Source.Fixture, Say(words), ct);
                Assert(result.Metric.Model == script.Id && script.Seen[script.Seen.Count - 1].Contains(words) &&
                    reply.Calls == 0 && desktop.Done.Count == 2, "complete request reaches assistant for " + words);
            }
            result = await new Agent(desktop, script, null, handsFree: true) { CommandDecider = jev }
                .RunAsync(Source.Soniox, (_, token) => Task.FromResult(said with { Words = "Open Calculator" }), ct);
            Assert(result.Metric.Model == script.Id && desktop.Done.Count == 2, "a decision cannot apply to changed words");
            reply.Choice = "background";
            decision = await Intake.ClassifyAsync(jev, phrase, null, Array.Empty<string>(), paint, ct);
            Assert(decision.intent == Intent.Background && decision.command == null, "background still wins over a proposed command");
            reply.Choice = "command";
            decision = await Intake.ClassifyAsync(jev, phrase, null, Array.Empty<string>(), null, ct);
            Assert(decision.intent == Intent.Request && decision.command == null, "unoffered command ignored");
            foreach (var score in new double?[] { null, .2, .749, 1.1 })
            {
                reply.Score = score;
                result = await new Agent(desktop, script, null) { CommandDecider = jev }.RunAsync(Source.Fixture, Say("Click Inbox"), ct);
                Assert(result.Metric.Model == script.Id && desktop.Done.Count == 2, "uncertain or invalid Jev decision");
            }
            reply.Score = 1;
            reply.Status = HttpStatusCode.ServiceUnavailable;
            result = await new Agent(desktop, script, null) { CommandDecider = jev }.RunAsync(Source.Fixture, Say("Click Inbox"), ct);
            Assert(result.Metric.Model == script.Id && desktop.Done.Count == 2, "Jev unavailable preserves existing assistant route");
            reply.Status = HttpStatusCode.OK;
            result = await new Agent(desktop, script, null) { CommandDecider = jev }.RunAsync(Source.Fixture, Say("Open Missing App"), ct);
            Assert(result.Metric.Model == script.Id && desktop.Done.Count == 2, "unresolved app falls back before acting");
            agent = new Agent(desktop, script, null) { CommandDecider = jev };
            desktop.Resolving = () => agent.Add("actually just explain it");
            result = await agent.RunAsync(Source.Fixture, Say(phrase), ct);
            Assert(result.Metric.Model == script.Id && script.Seen[script.Seen.Count - 1].Contains("actually just explain it") &&
                desktop.Done.Count == 2, "a correction during app lookup cancels the shortcut");
            using var cancel = new CancellationTokenSource();
            int turns = script.Seen.Count;
            desktop.Resolving = cancel.Cancel;
            result = await new Agent(desktop, script, null) { CommandDecider = jev }.RunAsync(Source.Fixture, Say(phrase), cancel.Token);
            Assert(result.Metric.Outcome == "cancelled" && desktop.Done.Count == 2 && script.Seen.Count == turns, "stop before dispatch");
            desktop.Resolving = null;
            desktop.Fail = "stale";
            result = await new Agent(desktop, script, null) { CommandDecider = jev }.RunAsync(Source.Fixture, Say(phrase), ct);
            Assert(result.Metric.Outcome == "stale" && result.Metric.Model == "local" && script.Seen.Count == turns,
                "never repeat a failed dispatch through the assistant");

            desktop.Fail = null;
            await LocalLaunchRules(desktop, script, jev, reply, ct);
            await AvailableRules(desktop, script, jev, reply, ct);

            var explorer = new Demo { Tree = PracticeTree() with { App = TargetKind.Explorer } };
            var scorer = new Scorer();
            var fileCommand = new Command(explorer, scorer, new Preferences()) { InstalledApp = name => name == "paint" };
            result = await fileCommand.RunAsync(Source.Soniox, (_, token) => Task.FromResult(said), ct);
            Assert(result.Metric.Outcome == "desktop" && fileCommand.Heard.Command == said.Command &&
                scorer.Picks == 0 && explorer.Calls.Count == 0, "Explorer hands off a recognized launch without a redundant choice");
            var folderCommand = new Command(explorer, scorer, new Preferences()) { InstalledApp = name => true };
            await folderCommand.RunAsync(Source.Fixture, Say("Open Downloads"), ct);
            Assert(scorer.Picks == 1, "a visible folder keeps priority over an app with the same name");
        }

        // Free phrasing: Jev answers whether a command is available, and the assistant runs only when none is.
        static async Task AvailableRules(FakeDesktop desktop, Script script, Jev jev, IntakeReply reply, CancellationToken ct)
        {
            bool IsApp(string name) => Apps.IsApp(name, new[] { ("Paint", "windows.paint"), ("Terminal", "wt") });
            string Key(string words, string action, string target)
            {
                var list = DesktopCommand.Options(words, IsApp);
                return "o" + Array.FindIndex(list, o => o.Action == action && o.Target == target);
            }
            foreach (var words in new[] { "quiero abrir Paint y dibujar un gato", "How do I open Paint?", "I want to delete this", "write hello",
                "dibuja un gato", "busca vuelos a Madrid", "close this window", "guarda esto", "don't open Paint" })
                Assert(DesktopCommand.Options(words, IsApp).Length == 0, "only the assistant can do " + words);
            Assert(!DesktopCommand.Options("I need the terminal", IsApp).Any(o => o.Action == "open_app") &&
                DesktopCommand.Options("I need google maps", IsApp).Count(o => o.Action == "open_url") == 1 &&
                DesktopCommand.Options("quiero el bloc de notas", IsApp)[0].Target == "bloc de notas", "named apps and sites");
            Assert(DesktopCommand.Options("Abre una pestaña nueva", IsApp).Any(o => o.Target == "ctrl+t") &&
                DesktopCommand.Options("Open Paint", IsApp).Length == 1, "an unknown app name is compared with other commands");
            Assert(DesktopCommand.Options("I need Paint", _ => throw new InvalidOperationException()).All(o => o.Action != "open_app"),
                "a missing app list leaves the other commands");
            Assert(DesktopCommand.Options("undo that", IsApp).Where(o => o.Action == "key").All(o =>
                AgentSafety.Review(o.Bind(desktop.Scene), desktop.Scene, OpenKind.Unknown, false) == Risk.Reversible) &&
                DesktopCommand.Options("undo that", IsApp).Where(o => o.Action == "key").All(o =>
                    o.Bind(desktop.Scene with { Explorer = true }) == null), "offered shortcuts are harmless and stay out of File Explorer");

            int turns = script.Seen.Count, done = desktop.Done.Count, calls = reply.Calls;
            async Task<Outcome> Run(string words) =>
                await new Agent(desktop, script, null) { CommandDecider = jev }.RunAsync(Source.Fixture, Say(words), ct);
            var choice = reply.Choice;
            reply.Choice = "request";
            reply.Score = .96;
            foreach (var (words, action, target) in new[] { ("Quiero usar Paint", "open_app", "paint"), ("go down a bit", "scroll", "down"),
                ("undo that", "key", "ctrl+z"), ("llévame a YouTube", "open_url", "https://www.youtube.com/") })
            {
                reply.Available = Key(words, action, target);
                var r = await Run(words);
                Assert(r.Metric.Success && r.Metric.Model == "jev" && desktop.Done.Count == ++done && desktop.Done[done - 1].Action == action &&
                    reply.Calls == ++calls && script.Seen.Count == turns, "one Jev question and no assistant for " + words);
            }
            var site = await Run("Open YouTube");
            Assert(site.Metric.Model == "local" && desktop.Done.Count == ++done && desktop.Done[done - 1].Text == "https://www.youtube.com/" &&
                reply.Calls == calls, "an exact site phrase needs no model");

            foreach (var answer in new[] { "none", "o999", "cmd", "" })
            {
                reply.Available = answer;
                var r = await Run("undo that");
                Assert(r.Metric.Model == script.Id && desktop.Done.Count == done && script.Seen.Count == ++turns, "no available command goes to the assistant");
            }
            reply.Available = Key("undo that", "key", "ctrl+z");
            reply.Score = .55;
            Assert((await Run("undo that")).Metric.Model == script.Id && desktop.Done.Count == done, "an unsure choice goes to the assistant");
            reply.Score = .96;
            reply.Choice = "background";
            var heard = await Intake.ClassifyAsync(jev, "undo that", null, Array.Empty<string>(), null, ct, IsApp, DesktopCommand.Options("undo that", IsApp));
            Assert(heard.intent == Intent.Background && heard.command == null, "background speech wins over an available command");
            reply.Choice = "amend";
            heard = await Intake.ClassifyAsync(jev, "undo that", "Draw a cat", Array.Empty<string>(), null, ct, IsApp, DesktopCommand.Options("undo that", IsApp));
            Assert(heard.intent == Intent.Amend && heard.command == null, "a correction wins over an available command");
            reply.Choice = choice;
            reply.Available = "none";
        }

        // App launches that must never reach Jev or the assistant, including ones that can't be carried out.
        static async Task LocalLaunchRules(FakeDesktop desktop, Script script, Jev jev, IntakeReply reply, CancellationToken ct)
        {
            foreach (var (words, target) in new[] { ("open browser Chrome", "chrome"), ("Open Chrome browser", "chrome"),
                ("abre el navegador Chrome", "chrome"), ("also open Chrome", "chrome"), ("open Chrome also", "chrome"),
                ("abre también Chrome", "chrome"), ("open cal", "cal"), ("pen Word", "word"), ("open also", ""), ("open", "") })
                Assert(DesktopCommand.Propose(words) == new DesktopCommand("open_app", target), "local launch phrase " + words);
            foreach (var words in new[] { "pen drive", "open browser history and Chrome", "also", "pen" })
                Assert(DesktopCommand.Propose(words) == null, "not a launch: " + words);

            int calls = reply.Calls, turns = script.Seen.Count, done = desktop.Done.Count;
            async Task<Outcome> Run(string words) =>
                await new Agent(desktop, script, null) { CommandDecider = jev }.RunAsync(Source.Fixture, Say(words), ct);

            foreach (var (words, url) in new[] { ("pen Word", "https://word.cloud.microsoft/"),
                ("Abre Excel", "https://excel.cloud.microsoft/"), ("Open PowerPoint", "https://powerpoint.cloud.microsoft/") })
            {
                var web = await Run(words);
                var step = desktop.Done[desktop.Done.Count - 1];
                Assert(web.Metric.Success && web.Metric.Model == "local" && desktop.Done.Count == ++done && step.Action == "open_url" &&
                    step.Text == url && web.Description.EndsWith("for the web"), "absent Office app opens its fixed page for " + words);
            }
            var installed = desktop.Installed;
            desktop.Installed = new[] { ("Word", "office.word"), ("Google Chrome", "chrome.id") };
            var result = await Run("Open Microsoft Word");
            Assert(result.Metric.Success && desktop.Done.Count == ++done && desktop.Done[done - 1].InstalledAppId == "office.word",
                "an installed Office app is preferred over the web");
            result = await Run("open browser Chrome");
            Assert(result.Metric.Success && desktop.Done.Count == ++done && desktop.Done[done - 1].InstalledAppId == "chrome.id",
                "browser Chrome opens Google Chrome");
            desktop.Installed = new[] { ("Word", "one"), ("Microsoft Word", "two") };
            result = await Run("Open Word");
            Assert(result.Metric.Outcome == "app_missing" && desktop.Done.Count == done, "two copies of Word are ambiguous, not absent");
            result = await Run("Open Firefox");
            Assert(result.Metric.Outcome == "app_missing" && desktop.Done.Count == done, "a known app that is absent stops locally");
            result = await Run("open also");
            Assert(result.Metric.Outcome == "app_name" && desktop.Done.Count == done, "a missing app name is asked for locally");
            desktop.Installed = installed;
            Assert(reply.Calls == calls && script.Seen.Count == turns, "no Jev or assistant calls for any local launch");
        }

        // Match against the real Windows Apps folder without sending requests or opening anything.
        static async Task InstalledApps()
        {
            var desktop = new Desktop(false);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            foreach (var words in new[] { "open browser chrome", "Open Paint", "open cal", "pen Word", "open Excel",
                "open browser", "open Microsoft Edge", "abre bloc de notas", "open file explorer", "open settings" })
            {
                double start = Time.Now;
                var decision = await Intake.ClassifyAsync(null, words, null, Array.Empty<string>(),
                    DesktopCommand.Propose(words), timeout.Token, desktop.IsApp);
                Assert(decision.command?.Local == true, "offline routing for " + words);
                var (scene, step) = await desktop.ResolveAsync(decision.command, timeout.Token);
                Assert(scene.Picture == null && scene.Items.Length == 0, "launch requires no screen content");
                Console.WriteLine(words + " -> " + (step == null ? "no unique entry" : step.WebApp == null ? step.Text : step.WebApp + " for the web") + " in " + Time.Ms(Time.Now - start) + " ms");
            }
        }

        // Opens one blank Paint window. Never close a pre-existing window or a changed document.
        static async Task SinglePaintLive()
        {
            if (Process.GetProcessesByName("mspaint").Length != 0) { Console.WriteLine("Paint already open. Skipping launch."); return; }
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var script = new Script(@"{""action"":""fail""}");
            var desktop = new Desktop(false);
            var decision = await Intake.ClassifyAsync(null, "Open Paint.", null, Array.Empty<string>(),
                DesktopCommand.Propose("Open Paint."), limit.Token, desktop.IsApp);
            Assert(decision.intent == Intent.Command && decision.command.Local, "hands-free Open Paint recognized offline");
            var words = new Transcript("Open Paint.", Source.Fixture, null, Time.Now, "fixture") { Command = decision.command };
            if (Process.GetProcessesByName("mspaint").Length != 0) return;
            var start = DateTime.UtcNow;
            var result = await new Agent(desktop, script, null, handsFree: true)
                .RunAsync(Source.Fixture, (_, token) => Task.FromResult(words), limit.Token);
            Console.WriteLine("Paint launch " + result.Metric.Outcome + ", " + result.Metric.Model +
                ", assistant turns " + script.Seen.Count + ", " + result.Metric.ReturnedMs + " ms.");
            await Task.Delay(500, limit.Token);
            var processes = Process.GetProcessesByName("mspaint");
            Assert(processes.Length == 1, "exactly one new Paint process");
            using var paint = processes[0];
            Assert(paint.StartTime.ToUniversalTime() >= start && paint.MainWindowHandle != IntPtr.Zero &&
                paint.MainWindowHandle == Native.GetForegroundWindow(), "new Paint window in front");
            string title = Text.Fold(paint.MainWindowTitle);
            if (!paint.MainWindowTitle.Contains("*") && (title == "untitled paint" || title == "sin titulo paint"))
            {
                paint.CloseMainWindow();
                Console.WriteLine("Closed blank test window: " + paint.WaitForExit(3000));
            }
            Assert(result.Metric.Success && result.Metric.Model == "local" && result.Metric.Steps == 1 && script.Seen.Count == 0,
                "hands-free launches Paint with no Jev or assistant");
        }

        // Real Jev decisions and Windows app discovery, with the actual clicks and launches intercepted.
        static async Task SingleCommandLive()
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var jev = new Jev(Settings.Key("openrouter"));
            var paint = Apps.Exact("paint");
            Console.WriteLine("Windows has one allowed Paint entry: " + paint.HasValue);
            var desktop = new FakeDesktop { Scene = Screen("mail", Control("c1", "Button", "Inbox")) };
            if (paint.HasValue) desktop.Installed = new[] { paint.Value };
            var script = new Script(@"{""action"":""done""}");
            foreach (var phrase in new[] { "Open Paint.", "Abre Paint.", "Scroll down.", "Haz clic en Inbox.", "Switch to Other." })
            {
                Console.WriteLine("Checking " + phrase);
                var result = await new Agent(desktop, script, null) { CommandDecider = jev }
                    .RunAsync(Source.Fixture, Say(phrase), limit.Token);
                Console.WriteLine("  " + result.Metric.Model + " " + result.Metric.Operation + " " + result.Metric.DecisionMs + " ms");
            }
            Assert(paint.HasValue && desktop.Done.Count == 5 && script.Seen.Count == 0 && desktop.Reads == 0,
                "single commands use local launches or Jev, with no assistant");

            // Free phrasing. An empty action means that the assistant has to take it.
            int right = 0;
            var samples = new (string words, string action, string target)[]
            {
                ("Quiero usar Paint", "open_app", "paint"), ("I need the calculator", "open_app", "calculator"),
                ("Ponme la calculadora", "open_app", "calculadora"), ("Can you get Paint up for me", "open_app", "paint"),
                ("Baja un poco", "scroll", "down"), ("Go all the way up", "scroll", "top"), ("Undo that", "key", "ctrl+z"),
                ("Deshaz eso", "key", "ctrl+z"), ("Copia esto", "key", "ctrl+c"), ("Go back a page", "key", "alt+left"),
                ("Abre una pestaña nueva", "key", "ctrl+t"), ("Llévame a YouTube", "open_url", "https://www.youtube.com/"),
                ("Make the Paint background blue", "", ""), ("Play some relaxing music on YouTube", "", ""),
                ("What is seven times eight", "", ""), ("Pon el título más grande", "", ""),
                // Written after the wording of the question was settled.
                ("Necesito Chrome", "open_app", "chrome"), ("Let's use Excel", "open_app", "excel"), ("Sácame el bloc de notas", "open_app", "bloc de notas"),
                ("Sube un poquito", "scroll", "up"), ("Go to the end of the page", "scroll", "bottom"), ("Select all of it", "key", "ctrl+a"),
                ("Next tab please", "key", "ctrl+tab"), ("Vuelve a la página anterior", "key", "alt+left"), ("Quiero ver Netflix", Apps.IsApp("netflix") ? "open_app" : "open_url", Apps.IsApp("netflix") ? "netflix" : "https://www.netflix.com/"),
                ("Undo everything I did today", "", ""), ("Copia el segundo párrafo", "", ""), ("Summarize this page", "", ""),
                ("Is Chrome using a lot of memory", "", ""), ("Make the calculator bigger", "", ""), ("Pon una canción de Shakira en YouTube", "", ""),
                ("Turn up the volume", "", ""), ("Change the color of the line in Paint", "", ""), ("Scroll down until you see the price", "", ""),
                ("Léeme el último correo de Gmail", "", ""), ("Open the last file I used in Word", "", ""), ("Baja el brillo", "", ""),
                ("Select the red car", "", ""), ("Go back to the version from yesterday", "", ""), ("Help me pass my exam", "", "")
            };
            foreach (var s in samples)
            {
                var options = DesktopCommand.Options(s.words, name => Apps.IsApp(name));
                var got = await Intake.ClassifyAsync(jev, s.words, null, Array.Empty<string>(), DesktopCommand.Propose(s.words),
                    limit.Token, name => Apps.IsApp(name), options);
                if ((got.command?.Action ?? "") == s.action && (got.command?.Target ?? "") == s.target) right++;
                else Console.WriteLine("Mismatch for \"" + s.words + "\": " + got.intent + " " + got.command?.Action + " " + got.command?.Target);
            }
            Console.WriteLine("Available command: " + right + "/" + samples.Length);
            Assert(right >= samples.Length - 2, "free phrasing sorted by Jev");
        }
    }
}
