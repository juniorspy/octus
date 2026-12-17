using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Octus
{
    // Splits one continuous token stream at Soniox endpoints.
    internal sealed class SonioxUtterances
    {
        readonly StringBuilder words = new();
        double? endMs;
        public string Preview { get; private set; } = "";

        public List<(string words, double? endMs)> Accept(string frame)
        {
            var done = new List<(string, double?)>();
            var msg = Json.Object(frame);
            if (msg == null) throw new OctusException("stt_format", "Soniox returned an empty response.");
            if (msg.Get("error_code") != null || msg.Get("error_type") != null)
            {
                int code = (int)(msg.Number("error_code") ?? 0);
                throw new OctusException("stt_http_" + code, "Soniox returned " + code + ". " + (code switch
                {
                    401 or 403 => "Check SONIOX_API_KEY and transcription permissions.",
                    402 => "Check your Soniox balance.", 429 => "Check your Soniox limits.", _ => "Check Soniox access and try again."
                }));
            }
            var partial = new StringBuilder();
            if (msg.Get("tokens") is IEnumerable tokens)
                foreach (var item in tokens)
                {
                    if (!(item is IDictionary<string, object> token)) continue;
                    string t = token.Str("text");
                    bool marker = t == "<end>" || t == "<fin>";
                    if (!(token.Get("is_final") is true)) { if (!marker) partial.Append(t); continue; }
                    if (marker)
                    {
                        string text = words.ToString().Trim();
                        if (Text.Fold(text).Length > 0) done.Add((text, endMs));
                        words.Clear();
                        endMs = null;
                        continue;
                    }
                    words.Append(t);
                    var end = token.Number("end_ms");
                    if (end.HasValue && Text.Fold(t).Length > 0) endMs = Math.Max(endMs ?? 0, end.Value);
                }
            Preview = (words.ToString() + partial).Trim();
            return done;
        }
    }

    // One Soniox session for as long as listening is on. Audio waits in memory while the
    // connection is replaced, and audio without a finished utterance is sent again.
    internal sealed class LiveStream : IAudioSink
    {
        const int FrameMs = 20, MaxFrames = 1500;
        // Sessions are capped at 300 minutes. Renew earlier, between utterances.
        const double RenewMs = 280 * 60000.0;
        static readonly HashSet<string> Permanent = new() { "stt_http_400", "stt_http_401", "stt_http_402", "stt_http_403" };
        readonly string key;
        readonly ConcurrentQueue<(byte[] data, double at)> incoming = new();
        readonly SemaphoreSlim available = new(0);
        readonly CancellationTokenSource life = new();
        readonly object sync = new();
        readonly List<(byte[] data, double at)> recent = new();
        long firstFrame; // session index of recent[0]
        bool speaking;
        ClientWebSocket current;
        Task running;

        public event Action<string> Partial;
        public event Action<Transcript> Utterance;
        public event Action<double> Level;
        public event Action<bool> Connected;
        public event Action<Exception> Failed;
        public bool Closed => life.IsCancellationRequested;

        public LiveStream(string key)
        {
            if (string.IsNullOrWhiteSpace(key)) throw new OctusException("soniox_key", "Set SONIOX_API_KEY to use Soniox.");
            this.key = key;
        }

        public void Begin(double at) { running ??= Task.Run(RunAsync); }

        public void Push(byte[] data)
        {
            if (Closed || data.Length == 0) return;
            if (incoming.Count >= MaxFrames) incoming.TryDequeue(out _); // a long outage keeps the latest 30 s
            incoming.Enqueue((data, Time.Now));
            available.Release();
            Level?.Invoke(Math.Min(1, Pcm.Rms(data) * 9));
        }

        public void End(Exception ex = null)
        {
            if (Closed) return;
            life.Cancel();
            if (ex != null) Failed?.Invoke(ex);
        }

        // Used by the live test to simulate a lost connection.
        internal void Drop() { lock (sync) current?.Abort(); }

        async Task RunAsync()
        {
            int failures = 0;
            while (!Closed)
            {
                bool worked = false;
                try { await SessionAsync(() => { worked = true; Connected?.Invoke(true); }).ConfigureAwait(false); failures = 0; continue; }
                catch (Exception) when (Closed) { return; }
                catch (OctusException e) when (Permanent.Contains(e.Code)) { End(e); return; }
                catch (Exception) { failures = worked ? 1 : failures + 1; }
                Connected?.Invoke(false);
                if (failures >= 8)
                {
                    End(new OctusException("stt_network", "Couldn’t reach Soniox. Check the connection, then press F8."));
                    return;
                }
                try { await Task.Delay(Math.Min(8000, 250 << Math.Min(failures, 5)), life.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }

        async Task SessionAsync(Action ready)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(life.Token);
            using var socket = new ClientWebSocket();
            socket.Options.SetRequestHeader("Authorization", "Bearer " + key);
            using var abort = stop.Token.Register(socket.Abort);
            using (var connecting = CancellationTokenSource.CreateLinkedTokenSource(stop.Token))
            {
                connecting.CancelAfter(10000);
                await socket.ConnectAsync(new Uri(Soniox.Endpoint), connecting.Token).ConfigureAwait(false);
                await Soniox.SendText(socket, Json.Write(Soniox.Config(true)), connecting.Token).ConfigureAwait(false);
            }
            (byte[] data, double at)[] again;
            lock (sync)
            {
                current = socket;
                // Without speech in progress, the last second is enough to keep a first word whole.
                if (!speaking && recent.Count > 50) recent.RemoveRange(0, recent.Count - 50);
                firstFrame = 0;
                speaking = false;
                again = recent.ToArray();
            }
            var reader = Read(socket, ready, stop.Token);
            var writer = Write(socket, again, stop.Token);
            try { await (await Task.WhenAny(reader, writer).ConfigureAwait(false)).ConfigureAwait(false); }
            finally
            {
                lock (sync) current = null;
                stop.Cancel();
                try { await Task.WhenAll(reader, writer).ConfigureAwait(false); } catch (Exception) { /* primary error above */ }
            }
        }

        async Task Write(ClientWebSocket socket, (byte[] data, double at)[] again, CancellationToken ct)
        {
            double sent = 0;
            foreach (var frame in again)
            {
                await socket.SendAsync(new ArraySegment<byte>(frame.data), WebSocketMessageType.Binary, true, ct).ConfigureAwait(false);
                sent += FrameMs;
            }
            while (true)
            {
                lock (sync) if (sent > RenewMs && !speaking) return;
                await available.WaitAsync(ct).ConfigureAwait(false);
                if (!incoming.TryDequeue(out var frame)) continue;
                lock (sync)
                {
                    // Recorded before sending, so a frame lost with the connection is sent again.
                    recent.Add(frame);
                    if (recent.Count > MaxFrames) { recent.RemoveAt(0); firstFrame++; }
                }
                await socket.SendAsync(new ArraySegment<byte>(frame.data), WebSocketMessageType.Binary, true, ct).ConfigureAwait(false);
                sent += FrameMs;
            }
        }

        async Task Read(ClientWebSocket socket, Action ready, CancellationToken ct)
        {
            var tokens = new SonioxUtterances();
            var buffer = new byte[8192];
            string previous = "";
            bool first = true;
            while (true)
            {
                using var frame = new MemoryStream();
                WebSocketReceiveResult part;
                do
                {
                    part = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                    if (part.MessageType != WebSocketMessageType.Text || frame.Length + part.Count > 256 * 1024)
                        throw new OctusException("stt_format", "Soniox closed the stream.");
                    frame.Write(buffer, 0, part.Count);
                } while (!part.EndOfMessage);
                var finished = tokens.Accept(Encoding.UTF8.GetString(frame.ToArray()));
                if (first) { first = false; ready(); }
                foreach (var item in finished)
                {
                    double now = Time.Now;
                    double? end = null;
                    lock (sync)
                    {
                        if (item.endMs.HasValue)
                        {
                            int index = (int)((long)(item.endMs.Value / FrameMs) - firstFrame);
                            if (index >= 0 && index < recent.Count) end = recent[index].at;
                            int old = Math.Max(0, Math.Min(index, recent.Count));
                            recent.RemoveRange(0, old);
                            firstFrame += old;
                        }
                    }
                    Utterance?.Invoke(new Transcript(item.words, Source.Soniox, end, now, end.HasValue ? "word_end" : "unknown"));
                }
                lock (sync) speaking = tokens.Preview.Length > 0;
                if (tokens.Preview != previous) { previous = tokens.Preview; Partial?.Invoke(previous); }
            }
        }
    }
}
