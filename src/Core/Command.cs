using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Octus
{
    internal sealed record Preferences(bool Speculate = true, bool AllowChanges = false, bool LocalOcr = true,
        bool Plan = true, bool Remember = true);
    internal sealed record Outcome(Measurement Metric, string Transcript, string Description);
    internal delegate Task<Transcript> Listen(Action<string> preview, CancellationToken ct);

    internal sealed partial class Command
    {
        readonly IPlatform platform;
        readonly IDecider jev;
        readonly IPlanner planner;
        readonly Trajectories cache;
        readonly Preferences prefs;
        readonly Action<ProgressInfo> show;
        readonly Func<Consent, CancellationToken, Task<bool>> consent;
        readonly Measurement m;
        string request, description;
        Transcript transcript;
        string cacheKey;
        readonly List<SavedStep> completed = new();
        // Only set for Explorer when desktop requests are enabled.
        public Func<string, bool> InstalledApp { get; init; }
        public Transcript Heard => transcript;

        public Command(IPlatform platform, IDecider jev, Preferences prefs, Action<ProgressInfo> show = null,
            IPlanner planner = null, Trajectories cache = null, Func<Consent, CancellationToken, Task<bool>> consent = null)
        {
            this.platform = platform; this.jev = jev; this.prefs = prefs; this.show = show ?? (_ => { });
            this.planner = prefs.Plan ? planner : null; this.cache = prefs.Remember ? cache : null;
            this.consent = consent;
            m = new Measurement { App = platform.Kind.ToString(), Model = jev.Name };
        }

        public async Task<Outcome> RunAsync(Source source, Listen listen, CancellationToken ct)
        {
            m.Source = source.ToString();
            var preload = platform.GetTreeAsync(ct);
            var spec = prefs.Speculate && source == Source.Soniox ? new Speculation(platform, jev, preload, show, ct) : null;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            bool spokenStop = false;
            try
            {
                void Partial(string text)
                {
                    show(new ProgressInfo("Transcript", text));
                    if (Text.Stop(text)) { spokenStop = true; stop.Cancel(); }
                    else spec?.Update(text);
                }
                transcript = await listen(Partial, stop.Token).ConfigureAwait(false);
                request = transcript.Words.Trim();
                m.EndBasis = transcript.EndBasis;
                if (transcript.SpeechEnd.HasValue) m.SpeechMs = Time.Ms(transcript.FinalAt - transcript.SpeechEnd.Value);
                var tentative = spec?.Pending(request) ?? Task.FromResult<Tentative>(null);
                if (Text.Stop(request) || spokenStop) throw new OctusException("stopped", "Voice control paused.");
                if (request.Length == 0 || request.Length > 500 || Safety.Blocked(request, prefs.AllowChanges))
                {
                    await Revert(await tentative.ConfigureAwait(false), ct).ConfigureAwait(false);
                    throw new OctusException("blocked", "This command is outside the enabled actions.");
                }
                show(new ProgressInfo("Deciding", request));
                var tree = await preload.ConfigureAwait(false);
                // Keep a matching file or folder in Explorer. Otherwise a named installed app
                // should not require a second Jev choice over an unrelated list of files.
                var exact = DesktopCommand.Propose(request);
                string named = exact?.Target ?? transcript.Command?.Target;
                var single = exact == null ? Array.Empty<DesktopCommand>() : DesktopCommand.Options(request, InstalledApp);
                var proposed = transcript.Command ?? (single.Length == 1 ? single[0] : null);
                if (InstalledApp != null && tree.App == TargetKind.Explorer && proposed != null &&
                    (proposed.Action == "switch_window" || (proposed.Action is "open_app" or "open_url" &&
                        !tree.Nodes.Any(n => n.Visible && Text.Fold(n.Label) == named) &&
                        (proposed.Action == "open_url" || InstalledApp(proposed.Target)))))
                {
                    await Revert(await tentative.ConfigureAwait(false), ct).ConfigureAwait(false);
                    m.Outcome = "desktop";
                    return new Outcome(m, request, "Desktop command");
                }
                // The platform revalidates the chosen target and location at dispatch.
                // Re-scanning Explorer after every token would put a second tree read on the critical path.
                cacheKey = cache != null ? Trajectories.Key(request, tree) : null;
                var replay = cache?.Load(cacheKey);
                if (replay != null && tentative.Status == TaskStatus.RanToCompletion && tentative.Result == null)
                {
                    m.Task = m.CacheMatch = true;
                    if (!await Replay(replay, tree, ct).ConfigureAwait(false))
                    {
                        m.ReplayFailed = true;
                        await Plan("Stored trajectory diverged. Replan from the current state.", ct).ConfigureAwait(false);
                    }
                }
                else await Single(tree, spec, ct).ConfigureAwait(false);
                m.Success = true;
                m.Outcome = "confirmed";
                if (m.Task && !m.CacheMatch && completed.Count > 0 && cache != null) cache.Save(cacheKey, completed);
                return new Outcome(m, request, description ?? "Task complete");
            }
            catch (Exception ex)
            {
                // Do not attempt rollback after the person takes control of the mouse or keyboard.
                if (spec != null && !ct.IsCancellationRequested && m.Steps == 0 && m.Undone == 0 && !spokenStop)
                {
                    try { await Revert(await spec.Finish().ConfigureAwait(false), ct).ConfigureAwait(false); }
                    catch (Exception) { /* report the original failure */ }
                }
                var error = ex as OctusException;
                if (spokenStop) error = new OctusException("stopped", "Voice control paused.");
                else if (ct.IsCancellationRequested) error = new OctusException("cancelled", "Stopped. You have control.");
                else if (ex is OperationCanceledException) error = new OctusException("timeout", "The operation timed out.");
                m.Outcome = error?.Code ?? "failed";
                return new Outcome(m, request ?? "", error?.Message ?? "Couldn’t finish the command. Check the active window and try again.");
            }
            finally { _ = spec?.Finish(); }
        }

        async Task Revert(Tentative preview, CancellationToken ct)
        {
            if (preview == null) return;
            if (!await preview.Restore(ct).ConfigureAwait(false))
                throw new OctusException("undo_failed", "Couldn’t restore the previous state. Stopped here.");
            m.Undone++;
            m.Steps++;
        }

        async Task Single(Tree tree, Speculation spec, CancellationToken ct)
        {
            var options = Candidates.ForRequest(request, tree, prefs.AllowChanges);
            m.Candidates = options.Length;
            var start = Time.Now;
            var decision = options.Length == 0 ? new Decision(null, "none", 0)
                : await jev.ChooseAsync(request, tree, options, ct).ConfigureAwait(false);
            m.DecisionMs = Time.Ms(Time.Now - start);
            m.Confidence = decision.Confidence;
            var preview = spec == null ? null : await spec.Finish().ConfigureAwait(false);
            var chosen = decision.Action;
            if (preview != null)
            {
                if (chosen != null && preview.Pick.Operation == chosen.Operation && preview.Pick.Target.Id == chosen.Target.Id)
                {
                    Dispatched(chosen, preview.Receipt.Started);
                    Record(preview.Receipt, start);
                    description = chosen.Title;
                    if (!preview.Receipt.Confirmed) throw Unconfirmed();
                    return;
                }
                await Revert(preview, ct).ConfigureAwait(false);
                tree = await platform.GetTreeAsync(ct).ConfigureAwait(false);
                if (chosen != null)
                    chosen = Candidates.Build(request, tree, edits: prefs.AllowChanges).FirstOrDefault(c =>
                        c.Operation == decision.Action.Operation && c.Target.Id == decision.Action.Target.Id &&
                        c.Target.Label == decision.Action.Target.Label);
            }
            if (decision.Task)
            {
                m.Task = true;
                await Plan("", ct).ConfigureAwait(false);
                return;
            }
            if (chosen == null && decision.Reason == "none")
                chosen = await VisualChoice(tree, request, ct).ConfigureAwait(false);
            if (chosen == null)
                throw new OctusException(decision.Reason == "uncertain" ? "uncertain" : "none",
                    "No clear match. Try a visible item or a simpler command.");
            await Act(chosen, tree, null, start, ct).ConfigureAwait(false);
        }

        void Dispatched(Candidate c, double at)
        {
            m.Steps++;
            if (m.Operation != null) return;
            m.Operation = c.Operation.ToString();
            if (transcript.SpeechEnd.HasValue) m.FirstActionMs = Math.Round(at - transcript.SpeechEnd.Value, 1);
        }

        void Record(Receipt receipt, double start)
        {
            if (!m.ReturnedMs.HasValue)
            {
                m.ReturnedMs = Time.Ms(receipt.Returned - receipt.Started);
                if (receipt.Observed.HasValue) m.ConfirmationMs = Time.Ms(receipt.Observed.Value - receipt.Started);
            }
            m.FastStepsMs.Add(Time.Ms(receipt.Returned - Math.Min(receipt.Started, start)));
        }

        static OctusException Unconfirmed() => new OctusException("unconfirmed", "Action sent. Windows didn’t confirm the change.");

        async Task Act(Candidate c, Tree tree, Subgoal goal, double start, CancellationToken ct)
        {
            if (m.Steps >= 24) throw new OctusException("task_limit", "Stopped at the overall step limit.");
            await Safety.ApproveAsync(c, tree, request, jev, consent, prefs.AllowChanges, goal?.Consequential == true, ct)
                .ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            description = c.Title;
            show(new ProgressInfo("Acting", c.Title, Highlight: c.Target.IsScript ||
                c.Target.Role == "ExplorerShortcut" ? null : c.Target.Bounds));
            var receipt = await platform.PerformAsync(c, t => Dispatched(c, t), ct).ConfigureAwait(false);
            Record(receipt, start);
            if (!receipt.Confirmed)
            {
                await ObserveTimeout(ct).ConfigureAwait(false);
                throw Unconfirmed();
            }
        }
    }
}
