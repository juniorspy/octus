using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Octus
{
    internal interface IReversible
    {
        Task<Func<CancellationToken, Task<bool>>> SaveStateAsync(Candidate chosen, CancellationToken ct);
    }

    internal sealed record Tentative(Candidate Pick, Receipt Receipt, Func<CancellationToken, Task<bool>> Restore);

    internal sealed class Speculation
    {
        readonly IPlatform platform;
        readonly IDecider jev;
        readonly Task<Tree> initial;
        readonly CancellationToken token;
        readonly Action<ProgressInfo> progress;
        readonly object gate = new();
        Task<Tentative> pending;
        CancellationTokenSource choosing;
        bool finalized;
        string current;

        public Speculation(IPlatform platform, IDecider jev, Task<Tree> initial, Action<ProgressInfo> progress, CancellationToken ct)
        {
            this.platform = platform; this.jev = jev; this.initial = initial; this.progress = progress; token = ct;
        }

        public static bool Allowed(string text) => !Candidates.Blocked(text) && Regex.IsMatch(Text.Fold(text),
            @"^(?:please |por favor )?(?:scroll (?:up|down|to (?:the )?(?:top|bottom))|(?:desplazate|desplaza|desliza|haz scroll) (?:hacia )?(?:arriba|abajo|al inicio|al final)|(?:select|highlight|selecciona|marca) [\p{L}\d ]{3,80})$");

        public void Update(string partial)
        {
            if (!(platform is IReversible reversible)) return;
            lock (gate)
            {
                string normalized = Text.Fold(partial);
                if (finalized || current == normalized) return;
                current = normalized;
                if (pending != null && (pending.Status != TaskStatus.RanToCompletion || pending.Result != null)) return;
                if (!Allowed(partial)) return;
                pending = TryAsync(current, reversible);
            }
        }

        async Task<Tentative> TryAsync(string text, IReversible reversible)
        {
            try
            {
                await Task.Delay(15, token).ConfigureAwait(false);
                lock (gate) if (finalized || current != text) return null;
                var tree = await initial.ConfigureAwait(false);
                var options = Candidates.ForRequest(text, tree, false).Where(c => IsScroll(c.Operation) ||
                    (c.Operation == Op.Select && !c.Target.Selected && Candidates.ExactSelection(text, c.Target.Label)
                    && !Candidates.IsDuplicate(c, tree))).ToArray();
                bool selecting = Regex.IsMatch(text, @"\b(select|highlight|selecciona|marca)\b");
                options = options.Where(c => selecting == (c.Operation == Op.Select)).ToArray();
                if (options.Length == 0) return null;
                using var scoring = CancellationTokenSource.CreateLinkedTokenSource(token);
                lock (gate)
                {
                    if (finalized || current != text) return null;
                    choosing = scoring;
                }
                Decision d;
                try { d = await jev.ChooseAsync(text, tree, options, scoring.Token).ConfigureAwait(false); }
                finally { lock (gate) choosing = null; }
                if (d.Action == null || d.Confidence < 0.95 || !options.Contains(d.Action)) return null;
                lock (gate) if (finalized || current != text) return null;
                var undo = await reversible.SaveStateAsync(d.Action, token).ConfigureAwait(false);
                if (undo == null) return null;
                lock (gate) if (finalized || current != text) return null;
                progress(new ProgressInfo("Preview", d.Action.Title, Highlight: d.Action.Target.Bounds));
                var receipt = await platform.PerformAsync(d.Action, t => { }, token).ConfigureAwait(false);
                return new Tentative(d.Action, receipt, undo);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
            catch (OctusException e) when (e.Code.StartsWith("jev_") || e.Code == "already") { return null; }
        }

        internal static bool IsScroll(Op op) => op == Op.ScrollUp || op == Op.ScrollDown ||
            op == Op.ScrollTop || op == Op.ScrollBottom;

        public Task<Tentative> Pending(string finalWords)
        {
            lock (gate)
            {
                // A matching reversible choice already in flight may finish before the
                // independent final check. The final check always wins any disagreement.
                if (pending != null && current == Text.Fold(finalWords) && choosing != null) return pending;
            }
            return Finish();
        }

        public Task<Tentative> Finish()
        {
            lock (gate)
            {
                finalized = true;
                choosing?.Cancel();
                return pending ?? Task.FromResult<Tentative>(null);
            }
        }
    }
}
