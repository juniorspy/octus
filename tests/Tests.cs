using System;
using System.IO;
using System.Linq;
using System.Speech.AudioFormat;
using System.Speech.Synthesis;
using System.Threading;
using System.Threading.Tasks;

namespace Octus
{
    internal static partial class Tests
    {
        static int checks;
        static AssistantProvider LiveAssistant;
        static void Assert(bool flag, string reason)
        {
            if (!flag) throw new Exception("Check failed: " + reason);
            checks++;
        }
        static void Throws<T>(Action action, string message) where T : Exception
        {
            try { action(); } catch (T) { checks++; return; }
            throw new Exception("Expected " + typeof(T).Name + ": " + message);
        }

        [STAThread]
        public static int Main(string[] args)
        {
            if (args.Contains("--fixture-codex")) return CodexFixture(args[1]);
            if (args.Contains("--fixture-window")) { FixtureWindow(); return 0; }
            if (args.Contains("--fixture-board")) { BoardWindow(args.Contains("--middle")); return 0; }
            if (args.Contains("--fixture-picture")) { PictureWindow(); return 0; }
            try
            {
                LiveAssistant = args.Contains("--codex") ? AssistantProvider.Codex : AssistantProvider.Claude;
                // .NET Framework sends this encoding's byte order mark to child processes, which breaks their first JSON line.
                if (Console.InputEncoding.GetPreamble().Length > 0) Console.InputEncoding = new System.Text.UTF8Encoding(false);
                Settings.Initialize();
                Directory.CreateDirectory("artifacts");
                Core();
                OtherTests(args);
                if (args.Contains("--live")) Live().GetAwaiter().GetResult();
                Console.WriteLine("Passed " + checks + " checks.");
                return 0;
            }
            catch (Exception ex)
            {
                Console.WriteLine("FAIL " + ex.GetType().Name + " " +
                    (ex is OctusException d ? d.Code + " " + d.Message : ex.Message));
                Console.WriteLine(ex.StackTrace);
                return 1;
            }
        }

        static partial void OtherTests(string[] args);
        static Tree PracticeTree()
        {
            return new Tree(TargetKind.Practice, new Box(0, 0, 700, 400), new[]
            {
                new Node("n1", "ListItem", "Pictures", "", new Box(10, 70, 530, 32), new[]{ Op.Select }),
                new Node("n2", "ListItem", "Downloads", "", new Box(10, 104, 530, 32), new[]{ Op.Select }),
                new Node("n3", "List", "Files", "20%", new Box(10, 70, 560, 300),
                    new[]{ Op.ScrollUp, Op.ScrollDown, Op.ScrollBottom, Op.ScrollTop }),
                new Node("n4", "ListItem", "secret", "", new Box(10, 170, 530, 32), new[]{ Op.Select }) { Sensitive = true }
            }, 0);
        }

        static void Core()
        {
            var tree = PracticeTree();
            var list = Candidates.Build("Selecciona Descargas", tree);
            Assert(list.First().Target.Label == "Downloads", "Spanish relevance");
            string json = Json.Write(Jev.Payload("Selecciona Descargas", tree, list));
            Assert(!json.Contains("secret") && json.Contains("\"none\""), "scrubbed candidates with none");
            Assert(Candidates.Blocked("Borra ese documento") && !Candidates.Blocked("Selecciona imágenes"), "safety");
            Assert(Text.Stop("¡Detente!") && !Text.Stop("select stop.txt"), "stop command");
            var tokens = new SonioxTokens();
            tokens.Accept(@"{""tokens"":[{""text"":""Open"",""is_final"":true,""end_ms"":115},{""text"":"" a"", ""is_final"":false}]}");
            Assert(tokens.Preview == "Open a" && tokens.Final == "Open", "partials separate");
            tokens.Accept(@"{""tokens"":[{""text"":"" Photos"", ""is_final"":true,""end_ms"":530},{""text"":""<end>"",""is_final"":true}]}");
            Assert(tokens.Endpoint && tokens.Final == "Open Photos" && tokens.EndMs == 530, "endpoint");
            Throws<OctusException>(() => tokens.Accept(@"{""error_code"":401}"), "provider error");
            Throws<OctusException>(() => Jev.Parse(Json.Object("{}"), list), "missing answer");
            Throws<OctusException>(() => Jev.Parse(Json.Object(@"{""action"":{""type"":""choice"",""choice"":""a999"",""confidence"":1}}"), list), "invalid key");
        }

        static byte[] Speech(string phrase)
        {
            using var output = new MemoryStream();
            using var synth = new SpeechSynthesizer();
            synth.SetOutputToAudioStream(output, new SpeechAudioFormatInfo(16000, AudioBitsPerSample.Sixteen, AudioChannel.Mono));
            synth.Speak(phrase);
            synth.SetOutputToNull();
            return output.ToArray();
        }

        internal static async Task Feed(Pcm pcm, byte[] clip, CancellationToken ct, int releaseMs = 160)
        {
            // Find the last audible PCM sample before pacing the clip at the microphone's data rate.
            int end = clip.Length;
            while (end >= 2 && Math.Abs((int)BitConverter.ToInt16(clip, end - 2)) < 160) end -= 2;
            Assert(end > 0, "non-silent input");
            double start = Time.Now;
            pcm.ReferenceEnd = start + end / (double)Pcm.BytesPerMs;
            pcm.Begin(start);
            try
            {
                for (int i = 0; i < end + releaseMs * Pcm.BytesPerMs && !pcm.Closed; i += Pcm.FrameBytes)
                {
                    var chunk = new byte[Pcm.FrameBytes];
                    if (i < clip.Length) Buffer.BlockCopy(clip, i, chunk, 0, Math.Min(chunk.Length, clip.Length - i));
                    var due = start + (i + chunk.Length) / (double)Pcm.BytesPerMs;
                    if (due > Time.Now) await Task.Delay(Math.Max(1, (int)(due - Time.Now)), ct).ConfigureAwait(false);
                    pcm.Push(chunk);
                }
            }
            finally { pcm.End(); }
        }

        static async Task<Transcript> Stream(byte[] clip, CancellationToken ct, Action<string> preview = null)
        {
            var pcm = new Pcm();
            var stt = new Soniox(Settings.Key("soniox"));
            var feeding = Feed(pcm, clip, ct);
            try { return await stt.ListenAsync(pcm, preview, ct).ConfigureAwait(false); }
            finally { pcm.End(); await feeding.ConfigureAwait(false); }
        }

        static async Task Live()
        {
            var jev = new Jev(Settings.Key("openrouter"));
            var tree = PracticeTree();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var result = await Stream(Speech("Select Downloads."), cts.Token);
            Console.WriteLine("Soniox end to final token " + Time.Ms(result.FinalAt - result.SpeechEnd.Value) + " ms.");
            foreach (var words in new[] { result.Words, "Selecciona Imágenes", "Desplázate hacia abajo" })
            {
                var now = Time.Now;
                var choice = await jev.ChooseAsync(words, tree, Candidates.Build(words, tree), cts.Token);
                Console.WriteLine("Synthetic \"" + words + "\" -> " + (choice.Action?.Title ?? choice.Reason) +
                    " (" + Time.Ms(Time.Now - now) + " ms Jev, confidence " + choice.Confidence + ").");
                Assert(choice.Action?.Title == (words == result.Words ? "Select Downloads" :
                    words.Contains("Imágenes") ? "Select Pictures" : "Scroll down"), "live matching");
            }
        }
    }
}
