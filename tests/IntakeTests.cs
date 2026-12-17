using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Octus
{
    internal static partial class Tests
    {
        // Runs an action each time the assistant is asked, to place speech in the middle of a task.
        sealed class Interrupted : IAgentBrain
        {
            public string Id => inner.Id;
            readonly Script inner;
            readonly Action<int> during;
            int turn;
            public Interrupted(Script inner, Action<int> during) { this.inner = inner; this.during = during; }
            public Task<AgentStep> NextAsync(object observation, Picture picture, CancellationToken ct)
            {
                during(++turn);
                return inner.NextAsync(observation, picture, ct);
            }
            public void Dispose() { }
        }

        static async Task IntakeRules()
        {
            Assert(Intake.Decide("background", .9, false) == Intent.Background && Intake.Decide("background", .4, false) == Intent.Request,
                "doubtful talk is passed on");
            Assert(Intake.Decide("amend", .9, true) == Intent.Amend && Intake.Decide("amend", .3, true) == Intent.Amend &&
                Intake.Decide("amend", .9, false) == Intent.Request, "changes need a running task");
            Assert(Intake.Decide("stop", .9, true) == Intent.Stop && Intake.Decide("stop", .5, true) == Intent.Request, "stop needs certainty");
            Assert(!Json.Write(Intake.Payload("hi", null, new string[0])).Contains("\"amend\""), "no change without a task");

            var tokens = new SonioxUtterances();
            Assert(tokens.Accept(@"{""tokens"":[{""text"":""Open"",""is_final"":true,""end_ms"":300},{""text"":"" Pa"",""is_final"":false}]}").Count == 0 &&
                tokens.Preview == "Open Pa", "stream partial");
            var split = tokens.Accept(@"{""tokens"":[{""text"":"" Paint."",""is_final"":true,""end_ms"":700},{""text"":""<end>"",""is_final"":true},{""text"":""Then"",""is_final"":true,""end_ms"":1500},{""text"":"" close"",""is_final"":false}]}");
            Assert(split.Count == 1 && split[0].words == "Open Paint." && split[0].endMs == 700 && tokens.Preview == "Then close", "words after an endpoint are kept");
            Assert(tokens.Accept(@"{""tokens"":[{""text"":""<end>"",""is_final"":true},{""text"":""<end>"",""is_final"":true}]}").Count == 1, "empty endpoint ignored");
            Throws<OctusException>(() => tokens.Accept(@"{""error_code"":408}"), "stream error");

            using var limit = new CancellationTokenSource(10000);
            const string click = "{\"action\":\"click\",\"target\":\"c2\",\"risk\":\"safe\"}", done = "{\"action\":\"done\",\"say\":\"ok\"}";
            var screen = Screen("mail", Control("c1", "Button", "Send"), Control("c2", "Button", "Inbox"));
            var desk = new FakeDesktop { Scene = screen };
            var script = new Script(click, click, done, done);
            Agent agent = null;
            agent = new Agent(desk, new Interrupted(script, turn => { if (turn == 1) agent.Add("no, the other one"); if (turn == 3) agent.Add("and close it"); }), null);
            var r = await agent.RunAsync(Source.Fixture, Say("open the folder"), limit.Token);
            Assert(desk.Done.Count == 1 && script.Seen.Count == 4, "a step chosen before a correction is dropped, and done is reconsidered");
            Assert(script.Seen[1].Contains("no, the other one") && script.Seen[3].Contains("and close it") && r.Metric.Success, "corrections reach the assistant");
            Assert(!agent.Add("late"), "a finished task takes no more words");
            desk = new FakeDesktop { Scene = screen };
            script = new Script("{\"action\":\"click\",\"target\":\"c1\",\"risk\":\"safe\"}", done);
            agent = new Agent(desk, script, (c, t) => { agent.Add("wait, do not send it"); return Task.FromResult(true); });
            await agent.RunAsync(Source.Fixture, Say("send it"), limit.Token);
            Assert(desk.Done.Count == 0, "a correction during confirmation wins");
        }

        // One stream, two requests, and a connection lost in the middle of the second.
        static async Task StreamLive()
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var heard = new List<Transcript>();
            int connected = 0;
            var live = new LiveStream(Settings.Key("soniox"));
            live.Utterance += t => { lock (heard) heard.Add(t); Console.WriteLine("Stream: \"" + t.Words + "\" " +
                (t.SpeechEnd.HasValue ? Time.Ms(t.FinalAt - t.SpeechEnd.Value) + " ms after speech" : "no timing")); };
            live.Connected += ok => { if (ok) connected++; };
            Exception failure = null;
            live.Failed += e => failure = e;
            live.Begin(Time.Now);
            var audio = new List<byte>();
            audio.AddRange(new byte[1000 * Pcm.BytesPerMs]); audio.AddRange(Speech("Open the calculator."));
            audio.AddRange(new byte[2500 * Pcm.BytesPerMs]);
            int drop = audio.Count + 700 * Pcm.BytesPerMs;
            audio.AddRange(Speech("Write a shopping list in Notepad.")); audio.AddRange(new byte[6000 * Pcm.BytesPerMs]);
            var clip = audio.ToArray();
            double start = Time.Now;
            bool dropped = false;
            for (int i = 0; i + Pcm.FrameBytes <= clip.Length; i += Pcm.FrameBytes)
            {
                double due = start + i / (double)Pcm.BytesPerMs;
                if (due > Time.Now) await Task.Delay(Math.Max(1, (int)(due - Time.Now)), limit.Token);
                if (!dropped && i >= drop) { dropped = true; live.Drop(); }
                var frame = new byte[Pcm.FrameBytes];
                Buffer.BlockCopy(clip, i, frame, 0, frame.Length);
                live.Push(frame);
            }
            live.End();
            if (failure != null) throw failure;
            lock (heard)
                Assert(connected == 2 && heard.Count == 2 && heard[0].Words.ToLowerInvariant().Contains("calculator") &&
                    heard[1].Words.ToLowerInvariant().Contains("write a shopping list"), "no words lost when the connection drops");
        }

        static async Task IntakeLive()
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var jev = new Jev(Settings.Key("openrouter"));
            const string task = "Abre el Bloc de notas y escribe una lista de la compra con leche y pan";
            var samples = new (string words, string running, Intent want)[]
            {
                ("Abre Spotify y pon música tranquila", null, Intent.Request), ("What time is it in Tokyo?", null, Intent.Request),
                ("Can you close this window", null, Intent.Request), ("Busca vuelos a Madrid", null, Intent.Request),
                ("Mamá, ¿ya comiste? Ahora bajo", null, Intent.Background), ("Yeah I told him we'd meet on Friday, he was so annoyed", null, Intent.Background),
                ("Oye Carlos, pásame la sal", null, Intent.Background), ("And that's why you should subscribe to this channel", null, Intent.Background),
                ("Sí, sí, claro, no te preocupes, luego te llamo", null, Intent.Background),
                ("Añade también huevos", task, Intent.Amend), ("No, mejor café en vez de leche", task, Intent.Amend),
                ("Ponle de título Súper", task, Intent.Amend), ("Make it two litres of milk", task, Intent.Amend),
                ("Wait, use Word instead", task, Intent.Amend), ("Y luego pon el volumen más bajo", task, Intent.Request),
                ("Tell her I'll be there in five minutes", task, Intent.Background), ("Después abre YouTube", task, Intent.Request), ("Check if I have new email", task, Intent.Request),
                ("Ya no lo hagas, déjalo", task, Intent.Stop), ("Cariño, ¿has visto mis llaves?", task, Intent.Background)
            };
            int right = 0;
            var times = new List<double>();
            foreach (var s in samples)
            {
                double start = Time.Now;
                var got = await Intake.AskAsync(jev, s.words, s.running, new string[0], limit.Token);
                times.Add(Time.Now - start);
                if (got == s.want) right++;
                else Console.WriteLine("Intent mismatch: wanted " + s.want + ", got " + got + " for sample " + Array.IndexOf(samples, s));
            }
            Console.WriteLine("Intent: " + right + "/" + samples.Length + ", median " + Report.Percentile(times, .5) + " ms.");
            Assert(right >= samples.Length - 2, "intent sorting");
        }
    }
}
