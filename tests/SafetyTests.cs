using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Octus
{
    internal static partial class Tests
    {
        static async Task RiskChecks(CancellationToken ct)
        {
            var tree = PracticeTree();
            var demo = new Demo
            {
                Tree = tree with
                {
                    Nodes = new[]
                    {
                        tree.Nodes[0] with { Selected = true },
                        new Node("new", "Button", "New folder", "", new Box(3, 3, 20, 20), new[]{ Op.NewFolder }),
                        new Node("del", "Button", "Delete", "", new Box(50, 4, 20, 20), new[]{ Op.DeleteSelected })
                    }
                }
            };
            var judge = new Scorer { Choose = s => s.StartsWith("delete") ? Op.DeleteSelected : Op.NewFolder };
            var options = new Preferences(AllowChanges: true);
            var deletion = Say("delete the selected item");
            int confirmations = 0;
            bool approved = false;
            Consent shown = null;
            Task<bool> Confirm(Consent c, CancellationToken token)
            {
                confirmations++; shown = c;
                return Task.FromResult(approved);
            }

            judge.Verdicts.Enqueue(false);
            var result = await new Command(demo, judge, options, consent: Confirm).RunAsync(Source.Fixture, deletion, ct);
            Assert(demo.Calls.Count == 0 && confirmations == 0 && result.Metric.Outcome == "not_explicit", "Jev explicit authorization check");
            result = await new Command(demo, judge, options, consent: Confirm).RunAsync(Source.Fixture, deletion, ct);
            Assert(demo.Calls.Count == 0 && confirmations == 1 && shown.Risk == Risk.Destructive &&
                shown.Target == "Pictures" && shown.Seconds == 0, "destructive requires consent");
            result = await new Command(demo, judge, options, consent: Confirm).RunAsync(Source.Fixture, Say("create a new folder"), ct);
            Assert(demo.Calls.Count == 0 && confirmations == 2 && shown.Risk == Risk.Consequential && shown.Seconds > 0, "countdown cancelled");
            approved = true;
            result = await new Command(demo, judge, options, consent: Confirm).RunAsync(Source.Fixture, deletion, ct);
            Assert(demo.Calls.Single() == Op.DeleteSelected && confirmations == 3 && result.Metric.Success, "explicit approval in simulation only");
            await new Command(demo, judge, options, consent: Confirm).RunAsync(Source.Fixture, Say("delete all these files"), ct);
            Assert(demo.Calls.Count == 1 && confirmations == 3, "bulk request never converted into single action");
            await new Command(demo, judge, options, consent: Confirm).RunAsync(Source.Fixture, Say("show an item"), ct);
            Assert(demo.Calls.Count == 1 && confirmations == 3, "a bad model choice cannot invent an edit");

            using var cancel = new CancellationTokenSource();
            var race = new Command(demo, judge, options, consent: (proposal, token) =>
            {
                cancel.Cancel();
                return Task.FromResult(true);
            });
            result = await race.RunAsync(Source.Fixture, deletion, cancel.Token);
            Assert(!result.Metric.Success && demo.Calls.Count == 1, "interrupt takes precedence over approval");
        }
    }
}
