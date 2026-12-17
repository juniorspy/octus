using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Octus
{
    internal enum Risk { Reversible, Consequential, Destructive }

    internal sealed record Consent(Risk Risk, string Title, string Target, int Seconds)
    {
        public IntPtr Window { get; init; }
        public string Button { get; init; } = "Confirm deletion";
    }

    internal static class Safety
    {
        public static Risk Classify(Op operation) => operation switch
        {
            Op.Select or Op.FocusAddress or Op.FocusSearch or Op.ScrollDown or Op.ScrollUp or
            Op.ScrollTop or Op.ScrollBottom or Op.Back or Op.Forward or Op.Up or Op.Refresh or
            Op.Navigate or Op.Search => Risk.Reversible,
            Op.DeleteSelected => Risk.Destructive,
            _ => Risk.Consequential
        };

        static bool DeleteIntent(string words) => Regex.IsMatch(Text.Fold(words),
            @"^(?:please |por favor )?(?:delete (?:the )?selected (?:file|item|folder)|(?:elimina|borra) (?:el |la )?(?:archivo|elemento|carpeta) seleccionad[oa])(?: please| por favor)?$");

        static bool NewFolderIntent(string words) => Regex.IsMatch(Text.Fold(words),
            @"^(?:please |por favor )?(?:(?:(?:make|create) (?:a )?)?new folder|(?:crea |crear )(?:una )?(?:carpeta nueva|nueva carpeta|carpeta))(?: please| por favor)?$");

        public static bool Blocked(string words, bool edits) =>
            (Candidates.Blocked(words) && !(edits && DeleteIntent(words))) || (!edits && NewFolderIntent(words));

        // A search field is the only writable control. Even a valid planner response cannot
        // introduce a value absent from the user request, or supply control characters.
        public static bool SearchAllowed(string words, string input)
        {
            if (string.IsNullOrWhiteSpace(input) || input.Length > 150 || input.Any(char.IsControl) ||
                input.IndexOfAny(new[] { ':', '\\', '/', '"', '<', '>', '|', '&', ';', '*' }) >= 0) return false;
            string literal = Text.Fold(input);
            return literal.Length > 0 && (" " + Text.Fold(words) + " ").Contains(" " + literal + " ") &&
                Regex.IsMatch(Text.Fold(words), @"\b(search|find|look for|busca|buscar|encuentra|encuentrame)\b");
        }

        public static async Task ApproveAsync(Candidate c, Tree tree, string words, IDecider jev,
            Func<Consent, CancellationToken, Task<bool>> confirm, bool edits, bool flagged, CancellationToken ct)
        {
            if (Candidates.IsDuplicate(c, tree))
                throw new OctusException("ambiguous", "Two rows have that name. Please select one yourself.");
            if (c.Operation == Op.Search && !SearchAllowed(words, c.Input))
                throw new OctusException("unsafe_search", "Only a plain search term from your command can be entered.");
            var risk = Classify(c.Operation);
            if (risk == Risk.Reversible && !flagged) return;
            if (risk == Risk.Reversible) risk = Risk.Consequential;
            if (confirm == null || !edits ||
                (c.Operation == Op.DeleteSelected && !DeleteIntent(words)) ||
                (c.Operation == Op.NewFolder && !NewFolderIntent(words)))
                throw new OctusException("blocked", "This change needs an explicit, supported command.");
            string label = tree.Location;
            if (risk == Risk.Destructive)
            {
                var selected = tree.Nodes.Where(n => n.Selected && n.Operations.Contains(Op.Select)).ToArray();
                if (selected.Length != 1) throw new OctusException("selection_required", "Select exactly one visible item first.");
                label = selected[0].Label;
            }
            var authorized = await jev.CheckAsync("Does the user explicitly and unambiguously request exactly this action?",
                new { command = words, operation = c.Title, target = label }, ct).ConfigureAwait(false);
            if (!authorized) throw new OctusException("not_explicit", "I couldn’t verify that you asked for this change.");
            if (!await confirm(new Consent(risk, c.Title, label, risk == Risk.Destructive ? 0 : 4), ct).ConfigureAwait(false))
                throw new OctusException("cancelled", "Cancelled. No change was made.");
            ct.ThrowIfCancellationRequested();
        }
    }
}
