using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Octus
{
    internal sealed class Whisper : IDisposable
    {
        readonly SemaphoreSlim serial = new(1);
        Process worker;
        static OctusException Missing() => new OctusException("local_speech",
            "Local speech needs Python, faster-whisper and the cached small model. Choose Soniox or check the setup guide.");

        async Task Ensure(CancellationToken ct)
        {
            if (worker != null && !worker.HasExited) return;
            var path = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';')
                .Where(s => !string.IsNullOrWhiteSpace(s) && Path.IsPathRooted(s) && !s.Contains("WindowsApps"))
                .Select(s => Path.Combine(s, "python.exe")).FirstOrDefault(File.Exists);
            if (path == null) throw Missing();
            using var reader = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("whisper.py"));
            var info = new ProcessStartInfo(path, "-E -P -u -c " + CliProcess.Quote(reader.ReadToEnd()))
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            Settings.CleanChild(info);
            worker = Process.Start(info);
            _ = worker.StandardError.BaseStream.CopyToAsync(Stream.Null);
            using var registration = ct.Register(Stop);
            var answer = await worker.StandardOutput.ReadLineAsync().ConfigureAwait(false);
            if (string.IsNullOrEmpty(answer) || !(Json.Object(answer).Get("ready") is true)) throw Missing();
        }

        public async Task WarmAsync(CancellationToken ct)
        {
            using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct);
            bound.CancelAfter(45000);
            await serial.WaitAsync(bound.Token).ConfigureAwait(false);
            try { await Ensure(bound.Token).ConfigureAwait(false); }
            finally { serial.Release(); }
        }

        public async Task<Transcript> ListenAsync(Pcm pcm, CancellationToken ct)
        {
            using var samples = new MemoryStream();
            while (true)
            {
                var block = await pcm.NextAsync(ct).ConfigureAwait(false);
                if (block == null) break;
                samples.Write(block, 0, block.Length);
            }
            using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct);
            bound.CancelAfter(45000);
            await serial.WaitAsync(bound.Token).ConfigureAwait(false);
            try
            {
                await Ensure(bound.Token).ConfigureAwait(false);
                using var registration = bound.Token.Register(Stop);
                string line = Convert.ToBase64String(samples.GetBuffer(), 0, (int)samples.Length);
                await worker.StandardInput.WriteLineAsync(line).ConfigureAwait(false);
                await worker.StandardInput.FlushAsync().ConfigureAwait(false);
                var response = await worker.StandardOutput.ReadLineAsync().ConfigureAwait(false);
                bound.Token.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(response)) throw Missing();
                var result = Json.Object(response);
                if (result.Get("error") != null) throw Missing();
                return pcm.Result(result.Str("text"), Source.Whisper, result.Number("end_ms"), Time.Now);
            }
            finally { serial.Release(); }
        }

        void Stop()
        {
            try { if (worker != null && !worker.HasExited) worker.Kill(); }
            catch (Exception) { }
        }

        public void Dispose() { Stop(); worker?.Dispose(); }
    }
}
