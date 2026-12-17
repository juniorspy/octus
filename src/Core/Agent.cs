using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Octus
{
    // Open requests in any app. The assistant proposes one step at a time from a text view of the
    // window. Application code decides whether the step is allowed and carries it out.
    internal sealed record Item(string Key, string Id, string Role, string Label, string Value, Box Bounds)
    {
        public bool Focused { get; init; }
        public bool Selected { get; init; }
        public bool Editable { get; init; }
    }

    internal sealed record OtherWindow(string Key, IntPtr Handle, string App, string Title);

    internal sealed record Scene(IntPtr Window, string App, string Title, Item[] Items, string[] Words, OtherWindow[] Others)
    {
        public bool Controllable { get; init; } = true;
        public bool Explorer { get; init; }
        public bool Truncated { get; init; }
        public Picture Picture { get; init; }
        public Picture Frame { get; init; } // an empty picture that gives writing a place when there is no real one
        public Box? Canvas { get; init; } // in screen pixels, when the app reports it
        public string PictureNote { get; init; } = "";
        public Item[] Shell { get; init; } = new Item[0]; // taskbar and desktop icons. They can be pointed at, not pressed.
        public Box? Menu { get; init; } // the open Start menu or search, which Windows keeps above our marks
        public Item Focus => Items.FirstOrDefault(i => i.Focused);
        public Item Find(string key) => Items.FirstOrDefault(i => i.Key == key);
        public string Signature() => Window + "\n" + Title + "\n" + string.Join("\n", Words) + "\n" + string.Join("\n",
            Items.Select(i => i.Role + "|" + i.Label + "|" + i.Value + "|" + i.Focused + "|" + i.Selected));
    }

    internal sealed record AgentStep(string Action, string Target, string Text, string Say, Risk Risk, bool Replace)
    {
        public string InstalledAppId { get; init; } // only populated from the local Windows app list
        public string WebApp { get; init; } // fixed Office web fallback, never supplied by the assistant
        public int[] Area { get; init; } // x, y, width, height in the latest picture
        public int[] At { get; init; }
        public int[] Then { get; init; } // a second click right after the first, such as the square a piece moves to
        public bool Last { get; init; }  // the request is complete if the clicked places change
        public StrokeFeed Strokes { get; init; }
        public Mark[] Marks { get; init; }
        public bool Wait { get; init; } // the person does this step
    }

    internal enum OpenKind { Folder, File, Program, Unknown }

    internal interface IDesktop
    {
        Task<Scene> ReadAsync(CancellationToken ct);
        Task<OpenKind> KindAsync(Scene scene, Item item, CancellationToken ct);
        Task PerformAsync(AgentStep step, Scene scene, CancellationToken ct);
    }

    internal interface IAgentBrain : IDisposable
    {
        string Id { get; }
        Task<AgentStep> NextAsync(object observation, Picture picture, CancellationToken ct);
    }

    internal sealed class Agent
    {
        internal const int MaxSteps = 30;
        // Failures that leave the desktop in a known state. The assistant can try another way.
        static readonly HashSet<string> Recoverable = new()
        {
            "ui_changed", "stale", "app_missing", "no_text_field", "bad_step", "not_supported", "window_missing", "blocked_step"
        };
        readonly IDesktop desktop;
        readonly IAgentBrain brain;
        readonly Func<Consent, CancellationToken, Task<bool>> consent;
        readonly Action<ProgressInfo> show;
        readonly bool edits, handsFree;
        readonly Measurement m = new() { App = "Desktop", Task = true };

        public Agent(IDesktop desktop, IAgentBrain brain, Func<Consent, CancellationToken, Task<bool>> consent,
            Action<ProgressInfo> show = null, bool edits = false, bool handsFree = false, string[] recent = null)
        {
            this.desktop = desktop; this.brain = brain; this.consent = consent;
            m.Model = brain.Id;
            this.show = show ?? (_ => { }); this.edits = edits; this.handsFree = handsFree;
            this.recent = recent ?? new string[0];
        }

        readonly string[] recent;
        public IGlass Glass { get; init; }
        public Jev CommandDecider { get; init; }
        internal double PersonMs { get; init; } = 180000;
        internal int PollMs { get; init; } = 500;
        volatile bool teaching, choosing, inking, tapped;
        public bool Teaching => teaching;
        public bool Choosing => choosing;               // before the first step, nothing can collide with the person's mouse
        public bool Shared => teaching || inking;       // the person is meant to use the mouse and keyboard
        public void Tap() => tapped = true;             // the person clicked a marked spot
        public string Lesson { get; private set; } = "";
        readonly List<string> added = new();
        bool finished;

        // Speech about the running task. False once the task has ended, so the caller can queue it instead.
        public bool Add(string words)
        {
            lock (added)
            {
                if (finished || added.Count >= 30) return false;
                added.Add(Text.Clean(words, 500));
                return true;
            }
        }

        string[] Added() { lock (added) return added.ToArray(); }
        bool Finish(int seen)
        {
            lock (added) { if (added.Count != seen) return false; return finished = true; }
        }

        public async Task<Outcome> RunAsync(Source source, Listen listen, CancellationToken ct)
        {
            m.Source = source.ToString();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            bool spokenStop = false;
            string request = "";
            try
            {
                void Partial(string text)
                {
                    show(new ProgressInfo("Transcript", text));
                    if (Text.Stop(text)) { spokenStop = true; stop.Cancel(); }
                }
                var transcript = await listen(Partial, stop.Token).ConfigureAwait(false);
                request = transcript.Words.Trim();
                m.EndBasis = transcript.EndBasis;
                if (transcript.SpeechEnd.HasValue) m.SpeechMs = Time.Ms(transcript.FinalAt - transcript.SpeechEnd.Value);
                if (spokenStop || Text.Stop(request)) throw new OctusException("stopped", "Voice control paused.");
                if (request.Length == 0) throw new OctusException("none", "I didn’t hear a request.");
                if (request.Length > 1000) throw new OctusException("too_long", "That request is too long. Try a shorter one.");
                string answer = await Work(request, transcript, ct).ConfigureAwait(false);
                m.Success = true;
                m.Outcome = "completed";
                return new Outcome(m, request, answer);
            }
            catch (Exception ex)
            {
                var error = ex as OctusException;
                if (spokenStop) error = new OctusException("stopped", "Voice control paused.");
                else if (ct.IsCancellationRequested) error = new OctusException("cancelled", "Stopped. You have control.");
                else if (ex is OperationCanceledException) error = new OctusException("timeout", "The operation timed out.");
                m.Outcome = error?.Code ?? "failed";
                return new Outcome(m, request, error?.Message ?? "Couldn’t finish the request. Check the window and try again.");
            }
            finally { lock (added) finished = true; }
        }

        // Hands-free has already classified this utterance, even when it waited in the queue.
        // F8 uses the same local app lookup before considering a Jev decision.
        async Task<string> SingleCommand(string request, Transcript transcript, CancellationToken ct)
        {
            if (desktop is not ICommandDesktop local || Added().Length != 0) return null;
            var options = DesktopCommand.Options(request, local.IsApp);
            if (options.Length == 0) return null;
            var command = transcript.Command;
            if (!handsFree)
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(4000);
                try
                {
                    show(new ProgressInfo("Deciding", request));
                    command = (await Intake.ClassifyAsync(CommandDecider, request, null, Array.Empty<string>(),
                        DesktopCommand.Propose(request), limit.Token, local.IsApp, options).ConfigureAwait(false)).command;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
                catch (OctusException) { return null; }
            }
            if (command == null || !options.Any(command.Same)) return null;
            ct.ThrowIfCancellationRequested();
            double start = Time.Now;
            if (command.Local)
            {
                if (command.Action is not ("open_app" or "open_url")) return null;
                m.Model = "local";
                m.Task = false;
                m.DecisionMs = command.DecisionMs;
                if (command.Target.Length == 0) throw new OctusException("app_name", "Which app should I open?");
            }
            var (scene, step) = await local.ResolveAsync(command, ct).ConfigureAwait(false);
            if (command.Local && step?.WebApp == null && string.IsNullOrEmpty(step?.InstalledAppId))
                throw new OctusException("app_missing", "No unique installed app matched “" + command.Target + "”. Say its full name.");
            if (step == null || AgentSafety.Review(step, scene, OpenKind.Unknown, edits) != Risk.Reversible) return null;
            ct.ThrowIfCancellationRequested();
            // An amendment arriving during lookup must reach the assistant with the original request.
            if (!Finish(0)) { m.Model = brain.Id; m.Task = true; m.DecisionMs = null; return null; }
            m.Model = command.Local ? "local" : "jev";
            m.Task = false;
            m.Confidence = command.Local ? null : command.Confidence;
            m.DecisionMs = command.DecisionMs;
            m.Candidates = 1;
            m.Operation = step.Action;
            string title = step.WebApp == null ? AgentSafety.Title(step, scene) : "Open " + step.WebApp + " for the web";
            show(new ProgressInfo("Acting", title, Highlight: AgentSafety.Spot(step, scene)));
            var at = Time.Now;
            if (transcript.SpeechEnd.HasValue) m.FirstActionMs = Math.Round(at - transcript.SpeechEnd.Value, 1);
            m.Steps = 1;
            // A failure after dispatch must never repeat the same action through another provider.
            await desktop.PerformAsync(step, scene, ct).ConfigureAwait(false);
            m.ReturnedMs = Time.Ms(Time.Now - at);
            m.FastStepsMs.Add(Time.Ms(Time.Now - start + command.DecisionMs));
            return title;
        }

        async Task<string> Work(string request, Transcript transcript, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            string single = await SingleCommand(request, transcript, ct).ConfigureAwait(false);
            if (single != null) return single;
            string result = "No action yet.";
            string before = null;
            int problems = 0;
            (AgentStep step, Scene scene, int words)? last = null;
            const string Changed = "The person just added an instruction, so your last step was not carried out.";
            var tried = new Dictionary<string, int>();
            for (int turn = 1; turn <= MaxSteps; turn++)
            {
                ct.ThrowIfCancellationRequested();
                var scene = await desktop.ReadAsync(ct).ConfigureAwait(false);
                // Skip another turn when the clicked places visibly changed.
                if (last is var (ended, old, words))
                {
                    last = null;
                    if (Drawing.Changed(old, scene, ended.At, ended.Then) && Finish(words)) return ended.Say.Length > 0 ? Text.Clean(ended.Say, 400) : "Done.";
                }
                string now = scene.Signature();
                if (before != null) result += before == now ? " Nothing visible changed." : " The screen changed.";
                var extra = Added();
                show(new ProgressInfo("Thinking", extra.LastOrDefault() ?? request));
                var start = Time.Now;
                AgentStep step;
                choosing = m.Steps == 0;
                try { step = await brain.NextAsync(Observation(request, scene, result, turn, handsFree, extra, recent, teaching, Glass?.HasSketch == true), scene.Picture, ct).ConfigureAwait(false); }
                catch (OctusException e) when (e.Code == "bad_step" && ++problems < 4)
                { result = "Your reply was not one valid step: " + e.Message; before = null; continue; }
                finally { choosing = false; }
                if (!m.DecisionMs.HasValue) m.DecisionMs = Time.Ms(Time.Now - start);
                string say = Text.Clean(step.Say, 400);
                // A correction can arrive while the assistant is choosing a step or finishing.
                if (Added().Length != extra.Length || (step.Action == "done" && !Finish(extra.Length)))
                { result = Changed; before = null; continue; }
                if (step.Action == "done") return say.Length > 0 ? say : "Done.";
                if (step.Action == "ignore")
                {
                    if (handsFree && m.Steps == 0) throw new OctusException("ignored", "That didn’t sound like a request.");
                    throw new OctusException("unsupported_task", "I didn’t understand that request.");
                }
                if (step.Action == "fail")
                    throw new OctusException("unsupported_task", say.Length > 0 ? say : "I couldn’t do that.");

                before = null;
                string fingerprint = step.Action + "|" + (step.Action == "point" ? say : "") + scene.Find(step.Target)?.Id + step.Text +
                    string.Join(",", (step.At ?? new int[0]).Concat(step.Then ?? new int[0])) + "|" + now;
                tried.TryGetValue(fingerprint, out int times);
                tried[fingerprint] = times + 1;
                if (times >= 2 && step.Action != "wait") throw new OctusException("stalled", "I got stuck repeating a step, so I stopped.");
                try
                {
                    if (teaching && !new[] { "point", "sketch", "erase", "look", "wait" }.Contains(step.Action))
                    {
                        // During a lesson the person holds the mouse. Octus takes over only after they say something.
                        if (extra.Length == lessonWords) throw new OctusException("blocked_step", "The person is doing this. Use point to show the next step.");
                        teaching = false;
                    }
                    var kind = step.Action == "open" && scene.Explorer && scene.Find(step.Target) is Item item
                        ? await desktop.KindAsync(scene, item, ct).ConfigureAwait(false) : OpenKind.Unknown;
                    var risk = AgentSafety.Review(step, scene, kind, edits);
                    string title = AgentSafety.Title(step, scene);
                    if (risk != Risk.Reversible)
                    {
                        var ask = new Consent(risk, title, "In " + AgentSafety.Name(scene), risk == Risk.Destructive ? 0 : 3)
                            { Window = scene.Window, Button = "Yes, do it" };
                        if (consent == null || !await consent(ask, ct).ConfigureAwait(false))
                            throw new OctusException("cancelled", "Cancelled. I didn’t do that step.");
                    }
                    ct.ThrowIfCancellationRequested();
                    if (Added().Length != extra.Length) { result = Changed; continue; }
                    if (step.Action == "point" || step.Action == "sketch" || step.Action == "erase")
                    {
                        if (Glass == null) throw new OctusException("not_supported", "Marks are not available here.");
                        m.Operation ??= step.Action;
                        if (!m.FirstActionMs.HasValue && transcript.SpeechEnd.HasValue) m.FirstActionMs = Math.Round(Time.Now - transcript.SpeechEnd.Value, 1);
                        m.Steps++;
                        m.EscalatedSteps++;
                        if (step.Action == "erase") { Glass.Clear(true); result = "Erased."; continue; }
                        if (step.Action == "sketch") { result = await Sketch(step, scene, ct).ConfigureAwait(false); continue; }
                        var spots = scene.Menu.HasValue ? new Spot[0] : Guide.Place(step.Marks, scene);
                        Glass.Show(spots, Guide.Others(spots, scene));
                        show(new ProgressInfo("Guide", say, Highlight: scene.Menu));
                        if (!step.Wait)
                        {
                            if (Finish(extra.Length)) return say.Length > 0 ? say : "Here.";
                            result = Changed;
                            continue;
                        }
                        if (!teaching) lessonWords = extra.Length;
                        teaching = true;
                        Lesson = say;
                        try { result = await Person(spots, scene, extra.Length, ct).ConfigureAwait(false); }
                        finally { Glass.Clear(false); }
                        problems = 0;
                        continue;
                    }
                    show(new ProgressInfo(step.Action == "draw" ? "Drawing" : "Acting", title, Highlight: AgentSafety.Spot(step, scene)));
                    if (m.Operation == null)
                    {
                        m.Operation = step.Action;
                        if (transcript.SpeechEnd.HasValue) m.FirstActionMs = Math.Round(Time.Now - transcript.SpeechEnd.Value, 1);
                    }
                    m.Steps++;
                    m.EscalatedSteps++;
                    await desktop.PerformAsync(step, scene, ct).ConfigureAwait(false);
                    // The text view does not change when a canvas does. The next picture shows the result.
                    bool visual = step.Action == "draw" || step.Action == "click_at" || step.Action == "look";
                    result = step.Strokes != null ? step.Strokes.Summary : "Sent: " + step.Action + ".";
                    before = visual ? null : now;
                    if (step.Action == "click_at" && step.Last) last = (step, scene, extra.Length);
                    problems = 0;
                }
                catch (OctusException e) when (Recoverable.Contains(e.Code))
                {
                    if (++problems >= 4) throw;
                    result = (step.Strokes?.Drawn > 0 ? step.Strokes.Summary + " Then it stopped: " : "Not done: ") + e.Message;
                }
            }
            throw new OctusException("task_limit", "That took too many steps, so I stopped.");
        }

        int lessonWords;

        async Task<string> Sketch(AgentStep step, Scene scene, CancellationToken ct)
        {
            show(new ProgressInfo("Drawing", AgentSafety.Title(step, scene)));
            inking = true;
            try
            {
                Stroke stroke;
                while (step.Strokes.Drawn < Drawing.MaxStrokes && (stroke = await step.Strokes.NextAsync(ct).ConfigureAwait(false)) != null)
                {
                    if (stroke.Write == null && Drawing.Lines(stroke.Path).Count == 0) { step.Strokes.Skipped++; step.Strokes.Note = "A path was invalid."; continue; }
                    await Glass.InkAsync(stroke, scene.Picture ?? scene.Frame, ct).ConfigureAwait(false);
                    step.Strokes.Drawn++;
                }
            }
            finally { inking = false; }
            return step.Strokes.Summary + " It stays on screen for a minute.";
        }

        // Waits until the person has done the marked step, spoken, or given up.
        async Task<string> Person(Spot[] spots, Scene scene, int seen, CancellationToken ct)
        {
            string layout = Guide.Layout(scene), typed = Guide.Typed(scene), last = layout + typed;
            double start = Time.Now, steady = start, changed = 0, tap = 0;
            tapped = false;
            while (Time.Now - start < PersonMs)
            {
                await Task.Delay(PollMs, ct).ConfigureAwait(false);
                if (Added().Length != seen) return "The person spoke. The newest added_by_user says what they need.";
                if (tapped) { tapped = false; tap = Time.Now; }
                Scene now;
                try { now = await desktop.ReadAsync(ct).ConfigureAwait(false); }
                catch (OctusException) { continue; } // a window is opening or closing
                string shape = Guide.Layout(now), text = Guide.Typed(now);
                if (shape + text != last) { last = shape + text; steady = Time.Now; }
                if (shape == layout && text == typed) changed = 0;
                else if (changed == 0) changed = Time.Now;
                // Typing has pauses. Other changes settle quickly, and a page that never settles is read after a few seconds.
                double settle = PollMs * (shape == layout ? 5 : 1.4);
                if (changed > 0 && (Time.Now - steady >= settle || (shape != layout && Time.Now - changed > PollMs * 10)))
                    return "The person did something and the screen changed. Check whether it was the right step, then show the next one or choose done.";
                if (tap > 0 && changed == 0 && Time.Now - tap > PollMs * 3) return "The person clicked the marked spot. Nothing visible changed.";
                var moved = Guide.Follow(spots, now);
                if (now.Window == scene.Window && !moved.SequenceEqual(spots)) Glass.Show(spots = moved, Guide.Others(moved, now));
            }
            throw new OctusException("waited", "I stopped waiting. Ask me again whenever you want to continue.");
        }

        internal static object Observation(string request, Scene s, string result, int turn, bool handsFree = false,
            string[] added = null, string[] recent = null, bool lesson = false, bool sketch = false) => new
        {
            user_request = request, added_by_user = added ?? new string[0], recent_requests = recent ?? new string[0], always_listening = handsFree, step = turn, lesson_running = lesson, writing_on_screen = sketch, last_result = result,
            window = new { app = s.App, title = s.Title, can_control = s.Controllable },
            controls = s.Items.Select(i =>
            {
                var d = new Dictionary<string, object> { ["id"] = i.Key, ["role"] = i.Role, ["label"] = i.Label };
                if (i.Value.Length > 0) d["value"] = i.Value;
                if (i.Focused) d["focused"] = true;
                if (i.Selected) d["selected"] = true;
                if (i.Editable) d["editable"] = true;
                return d;
            }).ToArray(),
            picture = s.Picture == null ? (object)(s.PictureNote.Length > 0 ? s.PictureNote : "none") : new
            {
                width = s.Picture.Width, height = s.Picture.Height,
                canvas = s.Canvas.HasValue ? s.Picture.FromScreen(s.Canvas.Value) : null
            },
            glass = s.Frame == null ? null : new { width = s.Frame.Width, height = s.Frame.Height },
            marks_hidden = s.Menu.HasValue,
            taskbar = s.Shell.Where(i => i.Key[0] == 't').Select(i => new { id = i.Key, label = i.Label }).ToArray(),
            desktop_icons = s.Shell.Where(i => i.Key[0] == 'd').Select(i => new { id = i.Key, label = i.Label }).ToArray(),
            text_on_screen = s.Words, more_not_shown = s.Truncated,
            other_windows = s.Others.Select(w => new { id = w.Key, app = w.App, title = w.Title }).ToArray()
        };
    }
}
