using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Octus
{
    internal static partial class Tests
    {
        sealed class Demo : IPlatform, IReversible
        {
            public TargetKind Kind => Tree.App;
            public Tree Tree = PracticeTree();
            public List<Op> Calls = new();
            public bool Confirm = true;
            public int Restores, Captures;
            public event Action<long> Changed;
            public Task<Tree> GetTreeAsync(CancellationToken ct) => Task.FromResult(Tree);
            public Task<Receipt> PerformAsync(Candidate c, Action<double> dispatched, CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                var now = Time.Now;
                dispatched(now);
                Calls.Add(c.Operation);
                Tree = Tree with
                {
                    Revision = Tree.Revision + 1,
                    Nodes = Tree.Nodes.Select(n => n with
                    {
                        Selected = c.Operation == Op.Select ? n.Id == c.Target.Id : n.Selected,
                        Value = n.Id == c.Target.Id && Speculation.IsScroll(c.Operation) ? "90%" : n.Value
                    }).ToArray()
                };
                Changed?.Invoke(Tree.Revision);
                return Task.FromResult(new Receipt(now, now + 5, Confirm ? now + 10 : null, Confirm));
            }
            public Task<Func<CancellationToken, Task<bool>>> SaveStateAsync(Candidate c, CancellationToken ct)
            {
                Tree before = Tree;
                return Task.FromResult<Func<CancellationToken, Task<bool>>>(_ =>
                { Restores++; Tree = before; return Task.FromResult(true); });
            }
            public Task<byte[]> CaptureWindowAsync(CancellationToken ct)
            { Captures++; return Task.FromResult(Array.Empty<byte>()); }
            public void Dispose() { }
        }

        sealed class Scorer : IDecider
        {
            public string Name => "fixture";
            public int Picks, Checks;
            public Func<string, Op?> Choose = w => w == "task" ? null :
                w.Contains("scroll down") ? Op.ScrollDown : w.Contains("scroll up") ? Op.ScrollUp : Op.Select;
            public Queue<bool> Verdicts = new();
            public Task<Decision> ChooseAsync(string text, Tree t, IReadOnlyList<Candidate> candidates, CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                Picks++;
                Op? op = Choose(text);
                return Task.FromResult(op.HasValue ?
                    new Decision(candidates.FirstOrDefault(c => c.Operation == op), "chosen", 0.99) :
                    new Decision(null, "task", 0.99, true));
            }

            public Task<bool> CheckAsync(string question, object data, CancellationToken ct)
            {
                Checks++;
                return Task.FromResult(Verdicts.Count == 0 || Verdicts.Dequeue());
            }
        }

        sealed class Plans : IPlanner
        {
            public string Id => "fixture";
            public int Count;
            public string Reason;
            public Tree Start;
            public async Task ProduceAsync(string request, Tree tree, string reason, Action<Subgoal> emit, CancellationToken ct)
            {
                Count++;
                Reason = reason;
                Start = tree;
                if (reason == "") emit(new Subgoal("select pictures", "pictures selected", null, 1, false));
                await Task.Delay(10, ct);
                emit(new Subgoal("scroll down", "scrolled", null, 1, false));
            }
        }

        static Listen Say(string text) => (_, ct) =>
            Task.FromResult(new Transcript(text, Source.Fixture, Time.Now - 123, Time.Now, "reference"));

        static void PipelineTestsImpl()
        {
            Assert(Safety.Classify((Op)999) == Risk.Consequential, "unknown risk");
            Assert(Safety.Classify(Op.DeleteSelected) == Risk.Destructive, "destructive risk");
            Assert(Safety.Blocked("delete everything", true) && Safety.Blocked("delete selected item", false) &&
                !Safety.Blocked("delete selected item", true), "deletion requires exact intent and opt-in");
            Assert(Safety.SearchAllowed("Busca las facturas de diciembre", "facturas de diciembre") &&
                !Safety.SearchAllowed("find music", "music\n") && !Safety.SearchAllowed("find music", "notes") &&
                !Safety.SearchAllowed("open music", "music"), "text boundary");
            Assert(!Speculation.Allowed("scroll down and send") && Speculation.Allowed("Desplázate hacia abajo"), "speculation allowlist");
            var exact = Candidates.ForRequest("Selecciona Descargas", PracticeTree(), false);
            Assert(exact.Length == 1 && exact[0].Target.Label == "Downloads", "exact selection discloses only one matching row");
            var initial = PracticeTree();
            var candidates = Candidates.Build("select Downloads", initial);
            Assert(candidates.All(c => !c.Target.Sensitive), "password exclusion");
            var sample = initial.Nodes[0];
            var controls = new[] { sample with { Enabled = false }, sample with { Visible = false },
                sample with { Bounds = new Box(999, 880, 420, 40) }, sample with { Label = "" } };
            Assert(Candidates.Build("select", initial with { Nodes = controls }).Length == 0, "offscreen and disabled");
            var large = Enumerable.Range(0, 70).Select(i => sample with { Id = "item" + i, Label = "Test " + i })
                .Append(sample with { Id = "script", Label = "Music", IsScript = true, Operations = new[] { Op.Navigate } }).ToArray();
            var ranked = Candidates.Build("Select Test 69", initial with { Nodes = large });
            Assert(ranked.Length == Candidates.Limit && ranked[0].Target.IsScript &&
                ranked[1].Target.Id == "item69", "ranking and cap");
            Assert(Candidates.IsDuplicate(candidates.First(c => c.Target.Label == "Pictures"),
                initial with { Nodes = initial.Nodes.Append(sample).ToArray() }), "duplicate labels");
            var low = Jev.Parse(Json.Object(@"{""action"":{""type"":""choice"",""choice"":""a0"",""confidence"":0.2}}"), candidates);
            Assert(low.Action == null && low.Reason == "uncertain", "low confidence");
            Assert(Report.Percentile(new double[] { 500, 800, 100, 200 }, .5) == 350 &&
                Report.Percentile(new double[] { 10, 20, 30, 900 }, .95) == 900, "median and nearest-rank p95");
            Assert(new Report(Array.Empty<Measurement>()).Median == null, "no fabricated timings");
            Assert(!Report.IsLiveCommand(new Measurement { Source = "Soniox", App = "Explorer", Model = "jev",
                EndBasis = "reference" }), "exclude synthetic tests");
        }

        static partial void PipelineTests(string[] args)
        {
            PipelineTestsImpl();
            Integrate().GetAwaiter().GetResult();
            AgentTests(args);
        }

        static async Task Integrate()
        {
            using var limit = new CancellationTokenSource(10000);
            var ct = limit.Token;
            var desktop = new Demo();
            var brain = new Scorer();
            var plans = new Plans();
            var options = new Preferences();
            var path = Path.Combine("artifacts", "test-data", Guid.NewGuid().ToString("N"));
            var store = new Trajectories(path);
            var result = await new Command(desktop, brain, options, planner: plans, cache: store)
                .RunAsync(Source.Fixture, Say("select downloads"), ct);
            Assert(result.Metric.Success && result.Metric.Steps == 1 && plans.Count == 0 && brain.Picks == 1, "one Jev call on single command");
            Assert(desktop.Calls.Single() == Op.Select && desktop.Tree.Nodes.Any(n => n.Label == "Downloads" && n.Selected),
                "Downloads is a target, not a scroll command");
            Assert(result.Metric.FirstActionMs >= 123 && result.Metric.FastStepsMs.Count == 1, "end to dispatch");
            var journal = new Journal(path);
            journal.Append(result.Metric);
            result.Metric.FalseTrigger = true;
            journal.Append(result.Metric);
            File.AppendAllText(Path.Combine(path, "metrics.jsonl"), "{broken");
            Assert(journal.Read().Length == 1 && journal.Read()[0].FalseTrigger, "journal replacement and truncated record");
            string logged = File.ReadAllText(Path.Combine(path, "metrics.jsonl")).ToLowerInvariant();
            Assert(!logged.Contains("downloads") && !logged.Contains("picture"), "no transcript persisted");
            var stop = await new Command(desktop, brain, options).RunAsync(Source.Fixture, Say("¡Detente!"), ct);
            Assert(stop.Metric.Outcome == "stopped" && desktop.Calls.Count == 1, "spoken interrupt");
            await new Command(desktop, brain, options).RunAsync(Source.Fixture, Say("buy everything"), ct);
            Assert(brain.Picks == 1 && desktop.Calls.Count == 1, "blocked without network");
            desktop.Confirm = false;
            result = await new Command(desktop, brain, options).RunAsync(Source.Fixture, Say("scroll down"), ct);
            Assert(!result.Metric.Success && result.Metric.Outcome == "unconfirmed" && desktop.Calls.Count == 2, "no duplicate after timeout");

            desktop = new Demo();
            async Task<Transcript> Revised(Action<string> partial, CancellationToken token)
            {
                partial("scroll down");
                await Task.Delay(130, token);
                return new Transcript("scroll up", Source.Soniox, Time.Now - 20, Time.Now, "reference");
            }
            result = await new Command(desktop, brain, options).RunAsync(Source.Soniox, Revised, ct);
            Assert(desktop.Calls.SequenceEqual(new[] { Op.ScrollDown, Op.ScrollUp }) && desktop.Restores == 1 &&
                result.Metric.Success && result.Metric.Undone == 1, "partial correction");
            desktop = new Demo();
            result = await new Command(desktop, brain, options).RunAsync(Source.Soniox, async (preview, token) =>
            {
                preview("scroll down");
                await Task.Delay(130, token);
                return new Transcript("scroll down", Source.Soniox, Time.Now, Time.Now, "reference");
            }, ct);
            Assert(result.Metric.FirstActionMs < 0 && desktop.Calls.Count == 1 && desktop.Restores == 0, "confirmed early step not repeated");

            desktop = new Demo();
            brain = new Scorer();
            plans = new Plans();
            result = await new Command(desktop, brain, options, planner: plans, cache: store).RunAsync(Source.Fixture, Say("task"), ct);
            Assert(result.Metric.Success && plans.Count == 1 && desktop.Calls.Count == 2 && brain.Checks == 2, "two verified subgoals");
            var key = Trajectories.Key("task", PracticeTree());
            Assert(store.Load(key)?.Length == 2, "encrypted trajectory roundtrip");
            Assert(store.Load(Trajectories.Key("task", desktop.Tree)) == null, "mismatched state rejected");
            Assert(store.Load(Trajectories.Key("task", PracticeTree() with { Location = "Other" })) == null, "different folder rejected");
            var replay = new Demo();
            result = await new Command(replay, brain, options, planner: plans, cache: store).RunAsync(Source.Fixture, Say("task"), ct);
            Assert(result.Metric.Success && result.Metric.CacheMatch && !result.Metric.ReplayFailed &&
                plans.Count == 1 && brain.Checks == 4, "verified replay without planning");
            brain.Verdicts.Enqueue(false);
            replay = new Demo();
            result = await new Command(replay, brain, options, planner: plans, cache: store).RunAsync(Source.Fixture, Say("task"), ct);
            Assert(result.Metric.ReplayFailed && plans.Count == 2 && !string.IsNullOrEmpty(plans.Reason) &&
                plans.Start.Nodes.Any(n => n.Selected) && replay.Calls.Count == 2, "replan from current state on drift");
            await RiskChecks(ct);
        }
    }
}
