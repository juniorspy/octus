using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Octus
{
    internal static partial class Tests
    {
        // Generate Spanish test inputs in memory. No synthesized replies in the app.
        static async Task Spanish(IPlatform desktop, CancellationToken ct)
        {
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Settings.Key("soniox"));
            var jev = new Jev(Settings.Key("openrouter"));
            foreach (var sample in new[] { ("Selecciona Descargas.", "Select Downloads"),
                ("Selecciona Imágenes.", "Select Pictures"), ("Desplázate hacia abajo.", "Scroll down") })
            {
                using var body = new StringContent(Json.Write(new
                {
                    model = "tts-rt-v2", language = "es", voice = "Adrian",
                    audio_format = "pcm_s16le", sample_rate = 16000, text = sample.Item1
                }), Encoding.UTF8, "application/json");
                using var response = await client.PostAsync("https://tts-rt.soniox.com/tts", body, ct);
                Assert(response.IsSuccessStatusCode, "Spanish TTS test fixture HTTP " + (int)response.StatusCode);
                byte[] clip = await response.Content.ReadAsByteArrayAsync();
                var command = new Command(desktop, jev, new Preferences());
                var result = await command.RunAsync(Source.Soniox, (partial, token) => Stream(clip, token, partial), ct);
                Console.WriteLine("Spanish audio: " + result.Transcript + " -> " + result.Description + " " +
                    result.Metric.FirstActionMs + " ms");
                Assert(result.Metric.Success && result.Description == sample.Item2, "Spanish through live speech and UIA");
            }
        }
    }
}
