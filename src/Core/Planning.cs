using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Octus
{
    internal sealed partial class Command
    {
        sealed class Replan : Exception { public Replan(string reason) : base(reason) { } }
        bool waitForPlan;
        readonly System.Collections.Generic.HashSet<string> attempted = new();

        async Task Plan(string reason, CancellationToken ct)
        {
            if (planner == null) throw new OctusException("planner_off", "Enable multi-step planning in Connections.");
            m.Model = jev.Name + "+" + planner.Id;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                var tree = await platform.GetTreeAsync(ct).ConfigureAwait(false);
                show(new ProgressInfo("Planning", attempt == 0 && !m.ReplayFailed ? "Preparing the steps" : "Updating the plan"));
                using var channel = new BlockingCollection<Subgoal>(5);
                using var producer = CancellationTokenSource.CreateLinkedTokenSource(ct);
                async Task Produce()
                {
                    try
                    {
                        await planner.ProduceAsync(request, tree, reason, goal => channel.Add(goal, producer.Token),
                            producer.Token).ConfigureAwait(false);
                    }
                    finally { channel.CompleteAdding(); }
                }
                var writing = Task.Run(Produce, producer.Token);
                int received = 0;
                try
                {
                    while (!channel.IsCompleted)
                    {
                        if (!channel.TryTake(out var goal))
                        {
                            waitForPlan = true;
                            goal = await Task.Run(() => channel.TryTake(out var g, Timeout.Infinite, ct) ? g : null, ct)
                                .ConfigureAwait(false);
                        }
                        if (goal == null) break;
                        if (++received > 5) throw new OctusException("plan_limit", "The plan is too long.");
                        await ExecuteGoal(goal, reason, ct).ConfigureAwait(false);
                    }
                    await writing.ConfigureAwait(false);
                    if (received == 0) throw new OctusException("empty_plan", "The assistant returned no steps.");
                    description = "Task complete";
                    return;
                }
                catch (Replan problem)
                {
                    reason = problem.Message;
                }
                finally
                {
                    producer.Cancel();
                    try { await writing.ConfigureAwait(false); }
                    catch (Exception) when (producer.IsCancellationRequested) { /* error already handled or plan discarded */ }
                }
            }
            throw new OctusException("plan_stalled", "Stopped after two replans. Please take over.");
        }

        async Task ExecuteGoal(Subgoal goal, string reason, CancellationToken ct)
        {
            show(new ProgressInfo("Subgoal", goal.Goal));
            if (goal.TextToType != null && !Safety.SearchAllowed(request, goal.TextToType))
                throw new OctusException("unsafe_search", "The proposed text did not match your search request.");
            if (Safety.Blocked(goal.Goal, prefs.AllowChanges)) throw new Replan("Unsupported subgoal. Only use enabled controls.");
            for (int step = 0; step < goal.MaxSteps; step++)
            {
                var tree = await platform.GetTreeAsync(ct).ConfigureAwait(false);
                var options = Candidates.Build(goal.Goal, tree, goal.TextToType, prefs.AllowChanges);
                if (options.Length == 0) throw new Replan("No available control matched the previous subgoal.");
                var start = Time.Now;
                var d = await jev.ChooseAsync(goal.Goal, tree, options, ct).ConfigureAwait(false);
                var c = d.Action;
                if (c == null && d.Reason == "none") c = await VisualChoice(tree, goal.Goal, ct).ConfigureAwait(false);
                if (c == null) throw new Replan("No single control matched. Split the remaining work into smaller subgoals.");
                bool risky = Safety.Classify(c.Operation) != Risk.Reversible || goal.Consequential;
                if (risky && reason != "Review the proposed consequential step against the original request.")
                    throw new Replan("Review the proposed consequential step against the original request.");
                string fingerprint = Trajectories.Key(c.Title + " " + c.Input, tree);
                if (!attempted.Add(fingerprint)) throw new Replan("A step would repeat without new evidence. Choose a different route.");
                if (waitForPlan) { m.EscalatedSteps++; waitForPlan = false; }
                try { await Act(c, tree, goal, start, ct).ConfigureAwait(false); }
                catch (OctusException error) when (!risky && (error.Code == "already" || error.Code == "stale" || error.Code == "unconfirmed"))
                { throw new Replan("The last action could not be verified. Read the current state."); }
                var after = await platform.GetTreeAsync(ct).ConfigureAwait(false);
                completed.Add(SavedStep.After(c, after, goal));
                if (await jev.CheckAsync("Is the stated success condition visibly satisfied in the current controls?",
                    new { user_request = request, done_when = goal.DoneWhen, observed = Trajectories.State(after) }, ct)
                    .ConfigureAwait(false)) return;
                if (risky) throw new OctusException("change_unverified", "A change may have occurred. Please check before continuing.");
                if (Trajectories.State(tree) == Trajectories.State(after))
                    throw new Replan("No progress was visible after the last action.");
            }
            throw new Replan("The success condition was not met within the subgoal step limit.");
        }

        async Task<bool> Replay(SavedStep[] trajectory, Tree tree, CancellationToken ct)
        {
            show(new ProgressInfo("Replaying", "Checking the saved steps"));
            foreach (var saved in trajectory)
            {
                var start = Time.Now;
                var c = saved.Bind(request, tree, prefs.AllowChanges);
                if (c == null) return false;
                var goal = new Subgoal(c.Title, saved.Goal, c.Input, 1, saved.Consequential);
                bool risky = Safety.Classify(c.Operation) != Risk.Reversible || goal.Consequential;
                try { await Act(c, tree, goal, start, ct).ConfigureAwait(false); }
                catch (OctusException ex) when (!risky && (ex.Code == "stale" || ex.Code == "already" || ex.Code == "unconfirmed"))
                { return false; }
                tree = await platform.GetTreeAsync(ct).ConfigureAwait(false);
                string actual = Trajectories.State(tree);
                bool match = await jev.CheckAsync("Does the current UI match the expected post-action state?",
                    new { action = c.Title, expected = saved.Expected, observed = actual }, ct).ConfigureAwait(false);
                if (!match || actual != saved.Expected)
                {
                    if (risky) throw new OctusException("change_unverified", "Please check the change before continuing.");
                    return false;
                }
            }
            description = "Saved task complete";
            return true;
        }
    }
}
