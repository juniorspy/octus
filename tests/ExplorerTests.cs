using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Octus
{
    internal static partial class Tests
    {
        // The benchmark must never send real filenames, navigation history or search text.
        sealed class SampleOnly : IPlatform, IReversible
        {
            readonly UiaPlatform inner;
            readonly string[] samples;
            readonly string expected;
            public bool Early;
            public SampleOnly(UiaPlatform inner, string[] samples, string expected)
            { this.inner = inner; this.samples = samples; this.expected = expected; }
            public event Action<long> Changed { add => inner.Changed += value; remove => inner.Changed -= value; }
            public TargetKind Kind => TargetKind.Explorer;
            public async Task<Tree> GetTreeAsync(CancellationToken ct)
            {
                var tree = await inner.GetTreeAsync(ct);
                return tree with { Location = "Test folder", Nodes = tree.Nodes.Where(n => n.IsScript ||
                    n.Role == "ExplorerShortcut" || (samples.Contains(n.Label) && n.Operations.Contains(Op.Select))).ToArray() };
            }
            public Task<Receipt> PerformAsync(Candidate action, Action<double> dispatched, CancellationToken ct)
            {
                Assert(action.Operation == Op.Select && action.Target.Label == expected, "only act on the expected sample row");
                return inner.PerformAsync(action, dispatched, ct);
            }
            public Task<Func<CancellationToken, Task<bool>>> SaveStateAsync(Candidate c, CancellationToken ct) => inner.SaveStateAsync(c, ct);
            public Task<byte[]> CaptureWindowAsync(CancellationToken ct) => throw new Exception("Unrequested screen capture");
            public void Dispose() { }
        }

        static object FindView(string expected)
        {
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application"));
            dynamic windows = shell.Windows();
            for (int i = 0; i < windows.Count; i++)
            {
                try
                {
                    dynamic view = windows.Item(i);
                    if (view == null) continue;
                    string url = view.LocationURL;
                    if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.IsFile &&
                        string.Equals(uri.LocalPath.TrimEnd('\\'), expected, StringComparison.OrdinalIgnoreCase))
                        return view;
                }
                catch (COMException) { }
            }
            return null;
        }

        [DllImport("user32.dll")] static extern bool EnumWindows(EnumHandler handler, IntPtr user);
        delegate bool EnumHandler(IntPtr hwnd, IntPtr user);

        static async Task Explorer()
        {
            var folder = Path.GetFullPath(Path.Combine("artifacts", "Explorer-check-" + Guid.NewGuid().ToString("N").Substring(0, 8)));
            var names = new[] { "Archive", "Books", "Calendar", "Design", "Expenses", "Family", "Garden" };
            var samples = names.Concat(Enumerable.Range(1, 56).Select(i => "Sample " + i)).ToArray();
            foreach (var name in samples) Directory.CreateDirectory(Path.Combine(folder, name));
            var before = new HashSet<IntPtr>();
            EnumWindows((hwnd, unused) => before.Add(hwnd), IntPtr.Zero);
            using var explorer = Process.Start(new ProcessStartInfo(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
                "/n,\"" + folder + "\"") { UseShellExecute = false });
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(65));
            var ct = timeout.Token;
            IntPtr handle = IntPtr.Zero;
            try
            {
                object view = null;
                for (int i = 0; i < 30 && view == null; i++)
                {
                    await Task.Delay(250, ct);
                    view = FindView(folder);
                }
                Assert(view != null, "Explorer opened the temporary folder");
                handle = new IntPtr((long)((dynamic)view).HWND);
                Assert(!before.Contains(handle), "dedicated test window");
                await Task.Delay(480, ct);
                Assert(Native.IsExplorer(handle), "genuine Explorer");
                bool IsTemporaryView()
                {
                    dynamic match = view;
                    return (long)match.HWND == handle.ToInt64() &&
                        Uri.TryCreate((string)match.LocationURL, UriKind.Absolute, out var path) && path.IsFile &&
                        string.Equals(path.LocalPath.TrimEnd('\\'), folder, StringComparison.OrdinalIgnoreCase);
                }
                if (Native.GetForegroundWindow() != handle)
                    Throws<OctusException>(() => new UiaPlatform(handle, TargetKind.Explorer).Dispose(), "reject a background Explorer window in the normal path");
                using var platform = new UiaPlatform(handle, TargetKind.Explorer, fixtureCheck: IsTemporaryView);
                var start = Time.Now;
                var tree = await platform.GetTreeAsync(ct);
                var visible = tree.Nodes.Where(n => samples.Contains(n.Label) && n.Operations.Contains(Op.Select)).ToArray();
                Console.WriteLine("Explorer read in " + Time.Ms(Time.Now - start) + " ms. Visible sample items: " + visible.Length +
                    ". Other operations: " + string.Join(", ", tree.Nodes.SelectMany(n => n.Operations).Distinct()));
                Assert(visible.Length >= 3, "visible test items");
                var first = new Candidate("test", Op.Select, visible.First(n => n.Label == "Archive"));
                var receipt = await platform.PerformAsync(first, _ => { }, ct);
                Assert(receipt.Confirmed, "real Explorer selection and event");
                Console.WriteLine("Explorer selection confirmed in " + Time.Ms(receipt.Observed.Value - receipt.Started) + " ms.");
                var measured = new List<double>();
                var jev = new Jev(Settings.Key("openrouter"));
                foreach (string target in names.Skip(1).Take(5).Concat(names.Skip(1).Take(5)))
                {
                    var clip = Speech("Select " + target + ".");
                    using var limited = new SampleOnly(platform, samples, target);
                    var command = new Command(limited, jev, new Preferences(LocalOcr: false),
                        p => { if (p.Phase == "Preview") limited.Early = true; });
                    double? earliest = null, finalized = null;
                    var result = await command.RunAsync(Source.Soniox, async (preview, token) =>
                    {
                        var heard = await Stream(clip, token, partial =>
                        {
                            if (Candidates.ExactSelection(partial, target)) earliest ??= Time.Now;
                            preview(partial);
                        });
                        finalized = heard.FinalAt;
                        return heard;
                    }, ct);
                    var m = result.Metric;
                    if (!m.Success)
                    {
                        Console.WriteLine("Unconfirmed sample " + target + " (" + m.Outcome + ").");
                        continue;
                    }
                    double elapsed = m.FirstActionMs.Value;
                    measured.Add(elapsed);
                    Console.WriteLine("Explorer " + target + " dispatch " + elapsed + " ms. Speech " + m.SpeechMs +
                        " ms. Final decision " + m.DecisionMs + " ms. Preview " + limited.Early + ". Partial lead " +
                        (earliest.HasValue ? Time.Ms((finalized - earliest).Value) + " ms." : "none."));
                }
                Assert(measured.Count >= 8, "at least eight live samples in Explorer");
                Console.WriteLine("Explorer speech median " + Report.Percentile(measured, .5) + " ms. P95 " +
                    Report.Percentile(measured, .95) + " ms. Count " + measured.Count);
                var down = Candidates.Build("Scroll down", await platform.GetTreeAsync(ct))
                    .FirstOrDefault(c => c.Operation == Op.ScrollDown);
                Assert(down != null, "Explorer has a scrollable list");
                Assert((await platform.PerformAsync(down, _ => { }, ct)).Confirmed, "Explorer scroll and event");
            }
            finally
            {
                dynamic same = FindView(folder);
                if (same != null && handle != IntPtr.Zero && !before.Contains(handle) && (long)same.HWND == handle.ToInt64())
                {
                    same.Quit();
                    await Task.Delay(250);
                }
                // Only remove empty directories created for this run. Never recurse.
                try
                {
                    foreach (var name in samples) Directory.Delete(Path.Combine(folder, name), false);
                    Directory.Delete(folder, false);
                }
                catch (IOException) { }
            }
        }
    }
}
