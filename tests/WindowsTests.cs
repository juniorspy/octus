using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Octus
{
    internal static partial class Tests
    {
        static partial void Additional(string[] args);
        static partial void OtherTests(string[] args)
        {
            if (args.Contains("--ui") || args.Contains("--bench") || args.Contains("--task") || args.Contains("--spanish"))
                Windows(args.Contains("--bench"), args.Contains("--task"), args.Contains("--spanish"));
            if (args.Contains("--ui")) RenderUI();
            if (args.Contains("--explorer")) Explorer().GetAwaiter().GetResult();
            Additional(args);
        }

        static void Windows(bool benchmark, bool task, bool spanish)
        {
            var list = new ListBox { Height = 186, VerticalAlignment = VerticalAlignment.Top };
            VirtualizingStackPanel.SetIsVirtualizing(list, false);
            foreach (var n in new[] { "Downloads", "Pictures", "Documents", "Music", "Videos", "Work", "Invoices", "Projects" })
                list.Items.Add(n);
            for (int i = 0; i < 25; i++) list.Items.Add("Folder " + i);
            var window = new Window
            {
                Title = "Octus isolated test", Content = list, Width = 410, Height = 245, Top = 30, Left = 15,
                ShowActivated = false, ShowInTaskbar = false, AllowsTransparency = true,
                WindowStyle = WindowStyle.None, Opacity = 0.01, IsHitTestVisible = false
            };
            Exception failure = null;
            var frame = new DispatcherFrame();
            window.ContentRendered += async (s, e) =>
            {
                try
                {
                    var hwnd = new WindowInteropHelper(window).Handle;
                    await Task.Run(async () =>
                    {
                        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(benchmark || task || spanish ? 180 : 30));
                        var ct = limit.Token;
                        using var platform = new UiaPlatform(hwnd, TargetKind.Practice, true);
                        int events = 0;
                        platform.Changed += r => Interlocked.Increment(ref events);
                        var tree = await platform.GetTreeAsync(ct);
                        var actions = Candidates.Build("Select Work", tree);
                        Console.WriteLine("UIA controls " + tree.Nodes.Length + ", choices " + string.Join(", ", actions.Select(c => c.Title)));
                        Assert(actions.Any(c => c.Title == "Select Work"), "real list via UIA");
                        var select = actions.First(c => c.Title == "Select Work");
                        var result = await platform.PerformAsync(select, t => { }, ct);
                        Assert(result.Confirmed && events > 0, "UIA selection confirmation");
                        tree = await platform.GetTreeAsync(ct);
                        Assert(tree.Nodes.Any(n => n.Selected && n.Label == "Work"), "updated tree");
                        var scroll = Candidates.Build("scroll down", tree).First(c => c.Operation == Op.ScrollDown);
                        Assert((await platform.PerformAsync(scroll, t => { }, ct)).Confirmed, "UIA scroll down");
                        tree = await platform.GetTreeAsync(ct);
                        var top = Candidates.Build("to top", tree).First(c => c.Operation == Op.ScrollTop);
                        Assert((await platform.PerformAsync(top, t => { }, ct)).Confirmed, "UIA scroll top");
                        Console.WriteLine("Verified selection and scrolling with accessibility events.");
                        if (task) await LiveTask(platform, ct);
                        if (benchmark) await Benchmark(platform, ct);
                        if (spanish) await Spanish(platform, ct);
                    });
                }
                catch (Exception ex) { failure = ex; }
                finally { frame.Continue = false; }
            };
            window.Show();
            Dispatcher.PushFrame(frame);
            window.Close();
            if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }

        static async Task LiveTask(IPlatform platform, CancellationToken ct)
        {
            var cache = new Trajectories(System.IO.Path.Combine("artifacts", "test-data", Guid.NewGuid().ToString("N")));
            var jev = new Jev(Settings.Key("openrouter"));
            var planner = LiveAssistant;
            const string request = "Select Downloads, then scroll to the bottom of the list.";
            for (int i = 0; i < 2; i++)
            {
                var command = new Command(platform, jev, new Preferences(), p => Console.WriteLine(p.Phase + " " + p.Detail),
                    planner, cache);
                var outcome = await command.RunAsync(Source.Typed, Say(request), ct);
                var m = outcome.Metric;
                Console.WriteLine("Result " + outcome.Description + " (" + m.Outcome + ", steps " + m.Steps + ")");
                Assert(m.Success && m.Task && m.Steps == 2 && m.CacheMatch == (i == 1) && !m.ReplayFailed,
                    i == 0 ? "verified live two-step plan" : "live replay with two checks");
                var tree = await platform.GetTreeAsync(ct);
                var scroll = Candidates.Build("Scroll to the top", tree).First(c => c.Operation == Op.ScrollTop);
                Assert((await platform.PerformAsync(scroll, _ => { }, ct)).Confirmed, "reset scroll");
                tree = await platform.GetTreeAsync(ct);
                var select = Candidates.Build("Select Work", tree).First(c => c.Title == "Select Work");
                Assert((await platform.PerformAsync(select, _ => { }, ct)).Confirmed, "reset selection");
            }
        }

        static async Task Benchmark(IPlatform platform, CancellationToken ct)
        {
            var samples = new List<double>();
            var jev = new Jev(Settings.Key("openrouter"));
            string[] names = { "Downloads", "Pictures", "Documents", "Music", "Videos", "Work" };
            foreach (var name in names.Concat(names))
            {
                var tree = await platform.GetTreeAsync(ct);
                var clip = Speech("Select " + name + ".");
                var spoken = await Stream(clip, ct);
                var words = spoken.Words;
                var start = Time.Now;
                var decision = await jev.ChooseAsync(words, tree, Candidates.Build(words, tree), ct);
                var jevMs = Time.Ms(Time.Now - start);
                if (decision.Action?.Title != "Select " + name)
                {
                    Console.WriteLine("Mismatch: " + words + " => " + (decision.Action?.Title ?? decision.Reason));
                    continue;
                }
                var receipt = await platform.PerformAsync(decision.Action, _ => { }, ct);
                double total = Time.Ms(receipt.Started - spoken.SpeechEnd.Value);
                Console.WriteLine("{0,-20} STT {1,5} ms  Jev {2,5} ms  dispatch {3,5} ms  event {4}",
                    words, Time.Ms(spoken.FinalAt - spoken.SpeechEnd.Value), jevMs, total,
                    receipt.Confirmed ? Time.Ms(receipt.Observed.Value - receipt.Started) + " ms" : "missing");
                if (receipt.Confirmed) samples.Add(total);
            }
            var sorted = samples.OrderBy(x => x).ToArray();
            Assert(sorted.Length >= 10, "at least 10 reference clips matched and confirmed");
            double median = (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;
            Console.WriteLine("Synthetic live pipeline: " + sorted.Length + "/12 confirmed. Median " + median +
                " ms, p95 " + sorted[(int)Math.Ceiling(.95 * sorted.Length) - 1] + " ms.");
        }
    }
}
