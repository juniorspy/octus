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
    // Each utterance owns its audio queue. The producer is either waveIn or a paced test clip.
    internal sealed class Pcm : IAudioSink
    {
        public const int SampleRate = 16000, BytesPerMs = 32, FrameBytes = 640;
        readonly ConcurrentQueue<byte[]> buffers = new();
        readonly SemaphoreSlim available = new(0);
        readonly object sync = new();
        long bytes;
        double start;
        double? lastLoud;
        bool ended;
        Exception fault;
        public double? ReferenceEnd { get; set; }
        public bool Closed { get { lock (sync) return ended; } }
        public event Action<double> Level;

        public void Begin(double at) { lock (sync) start = at; }
        internal static double Rms(byte[] data)
        {
            double sum = 0;
            for (int i = 0; i + 1 < data.Length; i += 2)
            {
                double s = (short)(data[i] | data[i + 1] << 8) / 32768.0;
                sum += s * s;
            }
            return Math.Sqrt(sum / Math.Max(1, data.Length / 2));
        }

        public void Push(byte[] data)
        {
            if (data.Length == 0) return;
            var rms = Rms(data);
            lock (sync)
            {
                if (ended) return;
                if (bytes + data.Length > 30 * SampleRate * 2)
                {
                    End(new OctusException("speech_limit", "Please use a shorter command."));
                    return;
                }
                bytes += data.Length;
                if (rms > 0.009) lastLoud = start + bytes / (double)BytesPerMs;
                buffers.Enqueue(data);
            }
            available.Release();
            Level?.Invoke(Math.Min(1, rms * 9));
        }

        public void End(Exception ex = null)
        {
            lock (sync)
            {
                if (ended) return;
                ended = true;
                fault = ex;
            }
            available.Release();
        }

        public async Task<byte[]> NextAsync(CancellationToken token)
        {
            await available.WaitAsync(token).ConfigureAwait(false);
            if (buffers.TryDequeue(out var data)) return data;
            lock (sync) { if (fault != null) throw fault; }
            return null;
        }

        public Transcript Result(string words, Source source, double? tokenEnd, double now)
        {
            lock (sync)
            {
                if (fault != null) throw fault;
                if (string.IsNullOrWhiteSpace(words)) throw new OctusException("silent", "No speech detected. Hold F8 while speaking.");
                if (words.Length > 500) throw new OctusException("speech_limit", "Please use a shorter command.");
                if (ReferenceEnd.HasValue)
                    return new Transcript(words.Trim(), source, ReferenceEnd.Value, now, "reference");
                if (tokenEnd > 0 && tokenEnd <= bytes / (double)BytesPerMs && start + tokenEnd <= now)
                    return new Transcript(words.Trim(), source, start + tokenEnd.Value, now, "word_end");
                return new Transcript(words.Trim(), source, lastLoud, now, lastLoud.HasValue ? "energy" : "unknown");
            }
        }
    }

    internal sealed class SonioxTokens
    {
        readonly StringBuilder confirmed = new();
        public string Preview { get; private set; } = "";
        public string Final => confirmed.ToString().Trim();
        public bool Endpoint { get; private set; }
        public bool Finished { get; private set; }
        public double? EndMs { get; private set; }

        public void Accept(string frame)
        {
            var msg = Json.Object(frame);
            if (msg == null) throw new OctusException("stt_format", "Soniox returned an empty response.");
            if (msg.Get("error_code") != null || msg.Get("error_type") != null)
            {
                int code = (int)(msg.Number("error_code") ?? 0);
                var hint = code switch
                {
                    401 or 403 => "Check SONIOX_API_KEY and transcription permissions.",
                    402 => "Check your Soniox balance.", 429 => "Check your Soniox limits.",
                    _ => "Check Soniox access and try again."
                };
                throw new OctusException("stt_http_" + code, "Soniox returned " + code + ". " + hint);
            }
            Finished = msg.Get("finished") is true;
            var partial = new StringBuilder();
            if (msg.Get("tokens") is IEnumerable tokens)
            {
                foreach (var item in tokens)
                {
                    if (Endpoint || !(item is IDictionary<string, object> token)) continue;
                    var t = token.Str("text");
                    if (token.Get("is_final") is true)
                    {
                        if (t == "<end>" || t == "<fin>") { Endpoint = true; break; }
                        confirmed.Append(t);
                        var end = token.Number("end_ms");
                        if (end.HasValue && !string.IsNullOrWhiteSpace(t) && !string.IsNullOrEmpty(Text.Fold(t)))
                            EndMs = Math.Max(EndMs ?? 0, end.Value);
                    }
                    else if (t != "<end>" && t != "<fin>") partial.Append(t);
                }
            }
            Preview = (confirmed.ToString() + partial).Trim();
        }
    }

    internal sealed class Soniox
    {
        internal const string Endpoint = "wss://stt-rt.soniox.com/transcribe-websocket";
        public const string Model = "stt-rt-v6";
        readonly string key;
        readonly bool handsFree;
        public Soniox(string key, bool handsFree = false)
        {
            if (string.IsNullOrWhiteSpace(key)) throw new OctusException("soniox_key", "Set SONIOX_API_KEY to use Soniox.");
            this.key = key;
            this.handsFree = handsFree;
        }

        // Hands-free speech has no key release, so allow a short pause for thought before ending.
        internal static object Config(bool handsFree) => new
        {
            model = Model, audio_format = "pcm_s16le", sample_rate = Pcm.SampleRate, num_channels = 1,
            language_hints = new[] { "en", "es" }, enable_endpoint_detection = true,
            endpoint_latency_adjustment_level = handsFree ? 0 : 2, max_endpoint_delay_ms = handsFree ? 1500 : 500
        };

        public Task<Transcript> ListenAsync(Pcm pcm, Action<string> preview, CancellationToken ct)
        {
            // Let the decision request overlap the final WebSocket acknowledgement.
            var ready = new TaskCompletionSource<Transcript>(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = PumpAsync(pcm, preview, ready, ct);
            return ready.Task;
        }

        async Task PumpAsync(Pcm pcm, Action<string> preview, TaskCompletionSource<Transcript> ready, CancellationToken ct)
        {
            try { await SessionAsync(pcm, preview, ready, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { ready.TrySetCanceled(); }
            catch (Exception e) { ready.TrySetException(e); }
            finally { pcm.End(); }
        }

        async Task SessionAsync(Pcm pcm, Action<string> preview, TaskCompletionSource<Transcript> ready, CancellationToken ct)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(38));
            var token = limit.Token;
            using var socket = new ClientWebSocket();
            socket.Options.SetRequestHeader("Authorization", "Bearer " + key);
            using var abort = token.Register(socket.Abort);
            string stage = "connect";
            try
            {
                await socket.ConnectAsync(new Uri(Endpoint), token).ConfigureAwait(false);
                stage = "start";
                await SendText(socket, Json.Write(Config(handsFree)), token).ConfigureAwait(false);
                stage = "stream";
                var reader = Read(socket, pcm, preview, ready, token);
                var writer = Write(socket, pcm, token);
                try
                {
                    var first = await Task.WhenAny(reader, writer).ConfigureAwait(false);
                    if (first.IsFaulted || first.IsCanceled) await first.ConfigureAwait(false);
                    if (first == writer) { stage = "finish"; limit.CancelAfter(TimeSpan.FromSeconds(6)); }
                    await reader.ConfigureAwait(false);
                    await writer.ConfigureAwait(false);
                }
                finally
                {
                    limit.Cancel();
                    try { await Task.WhenAll(reader, writer).ConfigureAwait(false); } catch { /* primary error above */ }
                }
            }
            catch (Exception ex) when (ex is WebSocketException || ex is OperationCanceledException || ex is ObjectDisposedException)
            {
                ct.ThrowIfCancellationRequested();
                var cause = ex.GetBaseException();
                throw new OctusException("stt_network", "Soniox disconnected during " + stage +
                    " (" + cause.GetType().Name + ", " + cause.HResult.ToString("X") + ").");
            }
        }

        internal static Task SendText(ClientWebSocket socket, string message, CancellationToken ct) =>
            socket.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(message)), WebSocketMessageType.Text, true, ct);

        static async Task Write(ClientWebSocket socket, Pcm pcm, CancellationToken ct)
        {
            while (true)
            {
                var next = await pcm.NextAsync(ct).ConfigureAwait(false);
                if (next == null) break;
                await socket.SendAsync(new ArraySegment<byte>(next), WebSocketMessageType.Binary, true, ct).ConfigureAwait(false);
            }
            // Soniox distinguishes an empty text frame (end) from an empty audio buffer.
            await SendText(socket, "", ct).ConfigureAwait(false);
        }

        static async Task Read(ClientWebSocket socket, Pcm pcm, Action<string> preview, TaskCompletionSource<Transcript> ready, CancellationToken ct)
        {
            var tokens = new SonioxTokens();
            var buffer = new byte[8192];
            Transcript result = null;
            string previous = "";
            while (!tokens.Finished)
            {
                using var frame = new MemoryStream();
                WebSocketReceiveResult part;
                do
                {
                    part = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                    if (part.MessageType != WebSocketMessageType.Text || frame.Length + part.Count > 256 * 1024)
                        throw new OctusException("stt_format", "Soniox closed before the command was complete.");
                    frame.Write(buffer, 0, part.Count);
                } while (!part.EndOfMessage);
                tokens.Accept(Encoding.UTF8.GetString(frame.ToArray()));
                if (!tokens.Endpoint && !tokens.Finished && previous != tokens.Preview)
                {
                    previous = tokens.Preview;
                    preview?.Invoke(previous);
                }
                if (result == null && (tokens.Endpoint || tokens.Finished))
                {
                    result = pcm.Result(tokens.Final, Source.Soniox, tokens.EndMs, Time.Now);
                    pcm.End();
                    ready.TrySetResult(result);
                }
            }
        }
    }
}
