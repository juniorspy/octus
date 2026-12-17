using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Octus
{
    internal static partial class Tests
    {
        static partial void PipelineTests(string[] args);
        static partial void Extended(string[] args)
        {
            if (args.Contains("--vision")) Task.Run(Vision).GetAwaiter().GetResult();
            PipelineTests(args);
        }

        // Only this generated in-memory test image goes to the experimental Box question.
        static async Task Vision()
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = limit.Token;
            using var image = new Bitmap(480, 300);
            using var font = new Font("Segoe UI", 23);
            string[] names = { "Pictures", "Downloads", "Documents" };
            using (var g = Graphics.FromImage(image))
            {
                g.Clear(Color.White);
                for (int i = 0; i < names.Length; i++)
                {
                    g.DrawString(names[i], font, Brushes.Black, 64, 26 + i * 100);
                    g.DrawLine(Pens.LightGray, 20, (i + 1) * 100 - 1, 460, (i + 1) * 100 - 1);
                }
            }
            using var stream = new MemoryStream();
            image.Save(stream, ImageFormat.Png);
            byte[] png = stream.ToArray();
            var bounds = new Box(0, 0, image.Width, image.Height);
            var start = Time.Now;
            var nodes = await WindowOcr.DetectAsync(png, bounds, ct);
            Console.WriteLine("Windows OCR " + Time.Ms(Time.Now - start) + " ms. Labels: " + string.Join(", ", nodes.Select(n => n.Label)));
            Assert(names.All(n => nodes.Any(t => t.Label == n)), "Windows OCR synthetic labels");
            var jev = new Jev(Settings.Key("openrouter"));
            var tree = new Tree(TargetKind.Practice, bounds, nodes, 0);
            var options = Candidates.Build("Select Downloads", tree);
            var chosen = await jev.ChooseAsync("Select Downloads", tree, options, ct);
            Assert(chosen.Action?.Target.Label == names[1], "synthetic OCR candidates to Jev");
            start = Time.Now;
            var res = await jev.AskAsync(new
            {
                model = Jev.Model,
                state = new object[] { "Sample folder list", new { type = "image_url",
                    image_url = new { url = "data:image/png;base64," + Convert.ToBase64String(png) } } },
                questions = new { target = new { type = "box", instructions = "Locate the word Downloads." } }
            }, ct);
            var rect = res.Child("target").Child("box");
            double? top = rect.Number("top"), bottom = rect.Number("bottom");
            double? center = (top + bottom) / 2;
            Console.WriteLine("Experimental Jev Box " + Time.Ms(Time.Now - start) + " ms. Vertical center: " + center);
            Assert(top >= 0 && bottom <= 1 && top < bottom && center > 1.0 / 3 && center < 2.0 / 3,
                "synthetic Box test target");
        }
    }
}
