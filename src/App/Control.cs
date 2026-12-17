using System;
using System.Linq;
using System.Media;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Octus
{
    internal sealed partial class Dashboard
    {
        void Voice()
        {
            if (active != null) { Cancel(); return; }
            if (HandsFree)
            {
                // F8 is a quick mute when nothing is running.
                if (ear != null) StopEar(); else StartEar();
                Idle();
                return;
            }
            IntPtr hwnd = Native.GetForegroundWindow();
            bool demo = practice != null && hwnd == new WindowInteropHelper(practice).Handle;
            if (!demo && !Option("OpenRequests") && !Native.IsExplorer(hwnd))
            {
                Hint("Focus File Explorer or practice before you press F8.");
                if (hwnd != IntPtr.Zero && (hwnd == new WindowInteropHelper(Window).Handle))
                {
                    overlay.Start(hwnd);
                    overlay.Finish("Microphone off", "Focus File Explorer or open practice first.");
                }
                SystemSounds.Beep.Play();
                return;
            }
            Begin(hwnd, demo, null);
        }

        void Typed()
        {
            if (closed || active != null || practice == null) return;
            var text = practice.At<TextBox>("Phrase").Text.Trim();
            if (text.Length == 0) { practice.Label("Result", "Enter a command first."); return; }
            var hwnd = new WindowInteropHelper(practice).Handle;
            if (hwnd == IntPtr.Zero || Native.GetForegroundWindow() != hwnd)
            { practice.Label("Result", "Activate this window and click Try it."); return; }
            Begin(hwnd, true, text);
        }

        void Progress(int id, ProgressInfo p, bool demo)
        {
            if (closed || active == null || id != sequence || active.IsCancellationRequested) return;
            if (p.Phase == "Level")
            {
                if (Time.Now < nextWave) return;
                nextWave = Time.Now + 66;
                if (Window.IsVisible && Window.WindowState != WindowState.Minimized)
                    Window.At<Image>("Wave").Source = View.Wave(p.Level, Time.Now / 320);
                return;
            }
            // People know what they said, so their words are not repeated on the screen.
            if (!demo && p.Phase == "Transcript") p = new ProgressInfo("Listening", "");
            if (!demo && p.Phase == "Thinking") p = new ProgressInfo("Thinking", "");
            overlay?.Update(p);
            Window.Label("MainTitle", p.Phase == "Transcript" || p.Phase == "Listening" ? "Listening…" : p.Phase);
            if (!string.IsNullOrWhiteSpace(p.Detail)) Hint(p.Detail);
            if (demo && practice != null) practice.Label("Result", p.Detail);
        }

        // Let the assistant take over only when the fast path left nothing changed.
        static bool HandOver(Outcome o) => !o.Metric.Success && o.Metric.Steps == o.Metric.Undone &&
            o.Transcript.Length > 0 && new[] { "desktop", "none", "uncertain", "blocked", "planner_off" }.Contains(o.Metric.Outcome);

        // With prompts off, steps run at once. Steps that are never allowed are refused before they get here.
        internal Task<bool> Approve(Consent request, CancellationToken token) =>
            skipPrompts ? Task.FromResult(!token.IsCancellationRequested)
            : overlay != null ? overlay.Confirm(request, token) : Task.FromResult(false);

        async void Begin(IntPtr hwnd, bool demo, string typed, Transcript said = null)
        {
            if (active != null) return;
            var id = ++sequence;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(closing.Token);
            bool open = !demo && Option("OpenRequests");
            string key = Settings.Key("openrouter");
            bool direct = open && (!Native.IsExplorer(hwnd) || key.Length == 0 ||
                (said != null && Guide.Question(said.Words)));
            limit.CancelAfter(TimeSpan.FromMinutes(open ? 5 : 3));
            active = limit;
            glass?.Clear(false);
            bool pictures = Option("Pictures");
            var provider = Assistant;
            currentWords = said?.Words ?? typed;
            var past = recent.Select(r => r.text).ToArray();
            var source = said != null ? said.Source : typed != null ? Source.Typed : UseWhisper ? Source.Whisper : Source.Soniox;
            var kind = demo ? TargetKind.Practice : TargetKind.Explorer;
            var preferences = Current with { AllowChanges = !demo && Option("Edits"), Plan = !open && Option("Planning") };
            var ct = limit.Token;
            var manual = new Measurement { App = direct ? "Desktop" : kind.ToString(),
                Source = source.ToString(), Model = direct ? provider.Id : "jev" };
            var monitor = foreground;
            Outcome outcome;
            try
            {
                var brain = direct && key.Length == 0 ? null : new Jev(key);
                var retained = direct ? null : monitor?.Acquire(hwnd);
                var soniox = source == Source.Soniox && said == null ? new Soniox(Settings.Key("soniox")) : null;
                void Post(ProgressInfo p)
                {
                    if (closed) return;
                    Window.Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
                    {
                        // People need time to follow a lesson.
                        if (p.Phase == "Guide" && active == limit) limit.CancelAfter(TimeSpan.FromMinutes(20));
                        Progress(id, p, demo);
                        if (p.Phase == "Guide" && active == limit) overlay?.Avoid(glass?.Spots ?? new Spot[0]);
                    }));
                }
                var pcm = new Pcm();
                if (said == null && source != Source.Typed)
                {
                    pcm.Level += level => Post(new ProgressInfo("Level", Level: level));
                    mic = new Microphone(pcm, ct);
                    Window.Label("StateText", "Listening");
                    Window.Label("MainTitle", "Listening…");
                    Hint("Release F8 when you’re done.");
                }
                if (demo) practice?.At<Button>("RunText").SetCurrentValue(UIElement.IsEnabledProperty, false);
                overlay?.Start(hwnd);
                if (said != null) { overlay?.Update(new ProgressInfo("On it", "")); Hint("Working on it."); }
                if (typed != null) overlay?.Update(new ProgressInfo("Practice", typed));
                outcome = await Task.Run(async () =>
                {
                    Task<Transcript> ListenToUser(Action<string> preview, CancellationToken token) =>
                        said != null ? Task.FromResult(said) : source switch
                    {
                        Source.Typed => Task.FromResult(new Transcript(typed, source, null, Time.Now, "typed")),
                        Source.Whisper => local.ListenAsync(pcm, token),
                        _ => soniox.ListenAsync(pcm, preview, token)
                    };
                    async Task<Outcome> OpenRequest(Listen listen)
                    {
                        manual.Model = provider.Id;
                        manual.App = "Desktop";
                        using var session = provider.CreateAgent();
                        // Local launches and Jev actions never start the assistant CLI.
                        var work = agent = new Agent(new Desktop(pictures), session, Approve, Post, preferences.AllowChanges, said != null, past)
                            { Glass = glass, CommandDecider = brain };
                        return await work.RunAsync(source, listen, ct).ConfigureAwait(false);
                    }
                    if (direct) return await OpenRequest(ListenToUser).ConfigureAwait(false);
                    using var temporary = retained == null ? new UiaPlatform(hwnd, kind) : null;
                    var platform = retained ?? temporary;
                    var command = new Command(platform, brain, preferences, Post, provider, cache, Approve)
                        { InstalledApp = open ? name => Apps.IsApp(name) : null };
                    var fast = await command.RunAsync(source, ListenToUser, ct).ConfigureAwait(false);
                    if (!open || ct.IsCancellationRequested || !HandOver(fast)) return fast;
                    // The agent may bring another window forward, which must not count as losing focus.
                    if (retained != null) await Window.Dispatcher.InvokeAsync(() => monitor.Release());
                    return await OpenRequest((_, token) => Task.FromResult(command.Heard)).ConfigureAwait(false);
                }, ct);
            }
            catch (Exception ex)
            {
                manual.Outcome = (ex as OctusException)?.Code ?? (ct.IsCancellationRequested ? "cancelled" : "failed");
                outcome = new Outcome(manual, typed ?? "", (ex as OctusException)?.Message ??
                    (ct.IsCancellationRequested ? "Stopped." : "Couldn’t start this command. Check Connections."));
            }
            finally
            {
                mic?.Dispose();
                mic = null;
                active = null;
                agent = null;
                monitor?.Release();
            }
            if (closed) return;
            if (outcome.Metric.Outcome == "stopped") { if (said == null) Pause(); }
            Idle();
            if (said != null)
            {
                if (outcome.Metric.Outcome == "ignored") { overlay?.Hide(); Advance(); return; }
                if (provider == Assistant) Remember(outcome);
                Advance();
            }
            if (demo && practice != null)
            {
                practice.At<Button>("RunText").IsEnabled = true;
                practice.Label("Result", outcome.Description);
            }
            History(outcome);
            if (outcome.Metric.Outcome == "cancelled") { overlay?.Hide(); return; }
            bool success = outcome.Metric.Success;
            string timing = outcome.Metric.FirstActionMs.HasValue ? "  ·  " + Ms(outcome.Metric.FirstActionMs) : "";
            if (outcome.Metric.Operation == "point" && success)
            {
                // The marks of a finished “where is it” answer stay long enough to read and find.
                double time = 12000 + 70 * outcome.Description.Length;
                glass?.Expire(time);
                overlay?.Finish("Guide", outcome.Description, (int)time);
                overlay?.Avoid(glass?.Spots ?? new Spot[0]);
                Hint(outcome.Description);
                return;
            }
            bool quick = outcome.Metric.App == "Desktop" && outcome.Metric.Model is "jev" or "local";
            string done = quick ? (outcome.Metric.Model == "local" ? "Done  ·  Local" : "Done  ·  Jev") : "Done";
            overlay?.Finish(success ? done + timing : "Stopped", outcome.Description,
                outcome.Metric.App == "Desktop" && !quick ? 5000 : success ? 1250 : 3200);
            Hint(outcome.Description + timing);
            if (typed == null && said == null) (success ? SystemSounds.Asterisk : SystemSounds.Beep).Play();
        }
    }
}
