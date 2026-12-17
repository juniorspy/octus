using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;
using Windows.Foundation;

namespace Octus
{
    internal static class WindowOcr
    {
        // Use the OS metadata directly. No SDK-specific Windows.winmd is required.
        static async Task<T> WaitAsync<T>(IAsyncOperation<T> operation, CancellationToken ct)
        {
            var ready = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = ct.Register(() => ready.TrySetCanceled());
            operation.Completed = (finished, status) =>
            {
                try
                {
                    if (status == AsyncStatus.Canceled) ready.TrySetCanceled();
                    else ready.TrySetResult(finished.GetResults());
                }
                catch (Exception ex) { ready.TrySetException(ex); }
            };
            return await ready.Task.ConfigureAwait(false);
        }
        public static bool VisualReference(string text) => Regex.IsMatch(Text.Fold(text),
            @"\b(color|colour|thumbnail|chart|icon|red|blue|green|yellow|miniatura|grafico|icono|rojo|azul|verde|amarillo)\b");

        public static async Task<Node[]> DetectAsync(byte[] png, Box window, CancellationToken ct)
        {
            using var random = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(random))
            {
                writer.WriteBytes(png);
                await WaitAsync<uint>(writer.StoreAsync(), ct).ConfigureAwait(false);
                writer.DetachStream();
            }
            random.Seek(0);
            var decoder = await WaitAsync(BitmapDecoder.CreateAsync(random), ct).ConfigureAwait(false);
            var engine = OcrEngine.TryCreateFromUserProfileLanguages();
            if (engine == null || decoder.PixelWidth > OcrEngine.MaxImageDimension || decoder.PixelHeight > OcrEngine.MaxImageDimension)
                throw new OctusException("ocr_unavailable", "Windows OCR needs a supported language and window size.");
            using var bitmap = await WaitAsync(decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore), ct).ConfigureAwait(false);
            var result = await WaitAsync(engine.RecognizeAsync(bitmap), ct).ConfigureAwait(false);
            var elements = new List<Node>();
            foreach (var line in result.Lines)
            {
                if (line.Words.Count == 0 || string.IsNullOrWhiteSpace(line.Text)) continue;
                var rects = line.Words.Select(w => w.BoundingRect).ToArray();
                double x = rects.Min(b => b.Left), y = rects.Min(b => b.Top);
                var box = new Box(window.X + (int)x, window.Y + (int)y,
                    (int)Math.Ceiling(rects.Max(b => b.Right) - x), (int)Math.Ceiling(rects.Max(b => b.Bottom) - y));
                if (window.ContainsCenter(box))
                    elements.Add(new Node("ocr." + elements.Count, "Text row", Text.Clean(line.Text), "", box, new[] { Op.Select }));
            }
            return elements.ToArray();
        }
    }

    internal sealed partial class Command
    {
        async Task<Node[]> Pixels(Tree tree, CancellationToken ct)
        {
            if (!prefs.LocalOcr || platform.Kind != TargetKind.Explorer) return Array.Empty<Node>();
            ct.ThrowIfCancellationRequested();
            show(new ProgressInfo("Reading", "Checking visible text on this PC"));
            m.ScreenshotSteps++;
            try
            {
                byte[] png = await platform.CaptureWindowAsync(ct).ConfigureAwait(false);
                return await WindowOcr.DetectAsync(png, tree.Window, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is COMException || ex is IOException || ex is ArgumentException ||
                (ex is OctusException d && (d.Code.StartsWith("capture_") || d.Code == "ocr_unavailable")))
            { return Array.Empty<Node>(); }
        }

        async Task<Candidate> VisualChoice(Tree tree, string text, CancellationToken ct)
        {
            var rows = await Pixels(tree, ct).ConfigureAwait(false);
            if (rows.Length == 0) return null;
            // OCR is an additional label source. A pixel alone cannot authorize a click.
            // Only a unique, visible, selectable UIA row at that position is eligible.
            var overlaps = rows.Select(row => new
            {
                row, matches = tree.Nodes.Where(n => Candidates.Eligible(tree, n) &&
                    n.Operations.Contains(Op.Select) && n.Bounds.ContainsCenter(row.Bounds)).ToArray()
            }).Where(r => r.matches.Length == 1).ToArray();
            var synthetic = tree with { Nodes = overlaps.Select(r => r.row).ToArray() };
            var options = Candidates.Build(text, synthetic);
            if (options.Length == 0) return null;
            var d = await jev.ChooseAsync(text, synthetic, options, ct).ConfigureAwait(false);
            if (d.Action == null) return null;
            Node match = overlaps.Single(r => r.row.Id == d.Action.Target.Id).matches[0];
            return new Candidate(d.Action.Key, Op.Select, match);
        }

        async Task ObserveTimeout(CancellationToken ct)
        {
            if (!prefs.LocalOcr || platform.Kind != TargetKind.Explorer) return;
            var tree = await platform.GetTreeAsync(ct).ConfigureAwait(false);
            var seen = await Pixels(tree, ct).ConfigureAwait(false);
            if (seen.Length > 0) show(new ProgressInfo("Unconfirmed", "Window read locally. No action will be repeated."));
        }
    }
}
