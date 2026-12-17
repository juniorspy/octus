using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace Octus
{
    // Continuous listening. Speech is sorted into a new request, a change to the running task,
    // a stop, or talk that was not meant for the PC. Requests run one at a time, in order.
    internal sealed partial class Dashboard
    {
        const int QueueLimit = 8;
        Microphone ear;
        IAudioSink sink;
        readonly Queue<Transcript> waiting = new();
        readonly List<(string text, double at)> recent = new();
        volatile Agent agent;
        Task intake = Task.CompletedTask;
        string currentWords;
        double stoppedAt = -10000;
        int epoch;
        bool advancing;
        bool HandsFree => Option("HandsFree");

        void OnUi(IAudioSink from, Action work) => Window.Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!closed && from == sink) work();
        }));

        void StartEar()
        {
            if (closed || ear != null) return;
            void Failed(IAudioSink from, Exception ex) => OnUi(from, () =>
            {
                StopEar();
                if (active == null) Idle();
                Hint((ex as OctusException)?.Message ?? "The microphone stopped. Press F8 to try again.");
            });
            if (Option("Continuous") && !UseWhisper)
            {
                LiveStream live;
                try { live = new LiveStream(Settings.Key("soniox")); }
                catch (OctusException e) { Hint(e.Message); return; }
                sink = live;
                live.Partial += words => OnUi(live, () => Hearing(words));
                live.Utterance += said => OnUi(live, () => Said(said));
                live.Level += level => { if (Time.Now >= nextWave) OnUi(live, () => Wave(level)); };
                live.Connected += ok => OnUi(live, () =>
                {
                    if (active != null) return;
                    if (ok) Idle(); else Hint("Reconnecting to Soniox. Keep talking, your audio is kept for 30 seconds.");
                });
                live.Failed += ex => Failed(live, ex);
            }
            else
            {
                var gate = new Gate(UseWhisper ? 1000 : 2500);
                sink = gate;
                gate.Speech += pcm => OnUi(gate, () => Transcribe(gate, pcm));
                gate.Failed += ex => Failed(gate, ex);
            }
            ear = new Microphone(sink, closing.Token);
        }

        void StopEar()
        {
            epoch++;
            var old = sink;
            sink = null;
            old?.End();
            ear?.Dispose();
            ear = null;
        }

        void RestartEar()
        {
            if (input?.Enabled != true) return;
            StopEar();
            if (HandsFree) StartEar();
            if (active == null) Idle();
        }

        void Wave(double level)
        {
            if (active != null || Time.Now < nextWave) return;
            nextWave = Time.Now + 66;
            if (Window.IsVisible && Window.WindowState != WindowState.Minimized)
                Window.At<Image>("Wave").Source = View.Wave(level, Time.Now / 320);
        }

        // Without the continuous stream, each phrase is transcribed on its own.
        async void Transcribe(IAudioSink from, Pcm pcm)
        {
            try
            {
                bool whisper = UseWhisper;
                var said = await Task.Run(() => whisper ? local.ListenAsync(pcm, closing.Token)
                    : new Soniox(Settings.Key("soniox"), true).ListenAsync(pcm, null, closing.Token));
                if (!closed && from == sink) Said(said);
            }
            catch (OctusException e) { if (e.Code != "silent" && !closed && from == sink && active == null) Hint(e.Message); }
            catch (Exception) { }
            finally { pcm.End(); }
        }

        void Hearing(string words)
        {
            // Only words that cannot start a longer Spanish sentence act before the phrase ends.
            string plain = Text.Fold(words);
            if (active != null && (plain == "stop" || plain == "detente")) { StopTask(); return; }
            if (active == null && words.Length > 0) Hint("Listening…");
        }

        void StopTask()
        {
            stoppedAt = Time.Now;
            epoch++; // also drops speech that is still being sorted
            waiting.Clear();
            Cancel();
            Hint("Stopped. The queue is empty.");
        }

        void Said(Transcript said)
        {
            if (Text.Stop(said.Words))
            {
                if (active != null || waiting.Count > 0) StopTask();
                else if (Time.Now - stoppedAt > 4000) { StopEar(); Idle(); } // not the end of the same “stop”
                return;
            }
            intake = Sort(intake, said, epoch);
        }

        async Task Sort(Task before, Transcript said, int at)
        {
            try { await before; } catch (Exception) { }
            if (closed || at != epoch) return;
            if (await Quick(said, at) || closed || at != epoch) return;
            string words = said.Words.Trim(), key = Settings.Key("openrouter");
            string running = active != null ? currentWords : null;
            var lesson = agent;
            if (running != null && lesson?.Teaching == true) running = Text.Clean(running, 120) + ". The PC is teaching this and just told the person: " + Text.Clean(lesson.Lesson, 140);
            recent.RemoveAll(r => Time.Now - r.at > 300000);
            var intent = Intent.Request;
            bool plain = running == null && waiting.Count == 0 && Speculation.Allowed(words) && Recognize(Native.GetForegroundWindow()).HasValue;
            if (words.Length > 1000) intent = Intent.Background;
            else if (!plain) // exact File Explorer commands skip the question to stay fast
            {
                var context = recent.Select(r => r.text).ToArray();
                try
                {
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(closing.Token);
                    limit.CancelAfter(4000);
                    bool commands = Option("OpenRequests") && lesson?.Teaching != true &&
                        Recognize(Native.GetForegroundWindow()) != TargetKind.Practice;
                    var decision = await Task.Run(() => Intake.ClassifyAsync(key.Length == 0 ? null : new Jev(key),
                        words, running, context, commands ? DesktopCommand.Propose(words) : null, limit.Token, name => Apps.IsApp(name),
                        commands ? DesktopCommand.Options(words, name => Apps.IsApp(name)) : null));
                    intent = decision.intent;
                    if (decision.command != null) said = said with { Command = decision.command };
                }
                catch (Exception) { /* treat it as a request. The assistant can still ignore it. */ }
            }
            if (closed || at != epoch) return;
            if (intent == Intent.Background) { if (active == null) Hint("Heard you talking, but not to me."); return; }
            if (intent == Intent.Stop && active != null) { StopTask(); return; }
            // In a lesson the assistant hears everything meant for the PC, because a queue would wait for the whole lesson.
            if ((intent == Intent.Amend || agent?.Teaching == true) && agent?.Add(words) == true) { Notice("Added to this task"); return; }
            if (waiting.Count >= QueueLimit) { Notice("The queue is full"); return; }
            if (active != null || waiting.Count > 0)
            {
                // Waiting time is not response time, so leave it out of the speed measurements.
                waiting.Enqueue(said with { SpeechEnd = null, EndBasis = "queued" });
                Notice("Queued (" + waiting.Count + ")");
                if (active == null) Advance();
            }
            else Start(said);
        }

        void Notice(string title)
        {
            // A lesson keeps its instruction on the screen.
            if (agent?.Teaching != true) overlay?.Update(new ProgressInfo(title, ""));
            Footer(title);
        }

        void Start(Transcript said)
        {
            IntPtr hwnd = Native.GetForegroundWindow();
            bool demo = practice != null && hwnd == new WindowInteropHelper(practice).Handle;
            if (hwnd == IntPtr.Zero || (!demo && !Option("OpenRequests") && !Native.IsExplorer(hwnd)))
            { Hint("Focus File Explorer, or turn on open requests in Connections."); Advance(); return; }
            Begin(hwnd, demo, null, said);
        }

        async void Advance()
        {
            if (advancing || waiting.Count == 0) return;
            advancing = true;
            try { await Task.Delay(waiting.Peek().Command?.Local == true ? 50 : 900, closing.Token); }
            catch (OperationCanceledException) { return; }
            finally { advancing = false; }
            if (!closed && active == null && waiting.Count > 0) Start(waiting.Dequeue());
        }

        void Remember(Outcome o)
        {
            recent.Add((Text.Clean(o.Transcript, 160) + " -> " + (o.Metric.Success ? "done" : "not done") + ": " + Text.Clean(o.Description, 160), Time.Now));
            if (recent.Count > 3) recent.RemoveAt(0);
        }
    }
}
