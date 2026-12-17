using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Octus
{
    internal static class Candidates
    {
        // Keep the list small enough for a single Jev choice. A final "none" is added on the wire.
        public const int Limit = 24;
        static readonly Dictionary<string, string> Aliases = new(StringComparer.Ordinal)
        {
            ["descargas"] = "downloads", ["imagenes"] = "pictures", ["fotos"] = "pictures",
            ["documentos"] = "documents", ["musica"] = "music", ["escritorio"] = "desktop",
            ["trabajo"] = "work", ["facturas"] = "invoices", ["informes"] = "reports",
            ["proyectos"] = "projects", ["buscar"] = "search", ["busqueda"] = "search",
            ["baja"] = "down", ["abajo"] = "down", ["arriba"] = "up", ["inicio"] = "top",
            ["final"] = "bottom", ["selecciona"] = "select", ["marca"] = "select"
        };

        static string Translate(string value) => string.Join(" ", Text.Fold(value).Split(' ')
            .Select(token => Aliases.TryGetValue(token, out string alias) ? alias : token));

        public static bool ExactSelection(string words, string label)
        {
            var m = Regex.Match(Text.Fold(words), @"^(?:please |por favor )?(?:select|highlight|selecciona|marca) (.+)$");
            return m.Success && Translate(m.Groups[1].Value) == Translate(label);
        }

        public static string Description(Candidate c)
        {
            string other = c.Operation switch
            {
                Op.ScrollDown => "Desplázate hacia abajo", Op.ScrollUp => "Desplázate hacia arriba",
                Op.ScrollTop => "Ir al inicio", Op.ScrollBottom => "Ir al final",
                Op.FocusSearch => "Enfocar búsqueda", Op.FocusAddress => "Barra de direcciones",
                Op.Up => "Carpeta superior", Op.Back => "Atrás", Op.Forward => "Adelante",
                Op.Refresh => "Actualizar",
                Op.Search => "Buscar en esta carpeta", Op.NewFolder => "Crear una carpeta nueva",
                Op.DeleteSelected => "Eliminar el elemento seleccionado",
                _ => (c.Operation == Op.Navigate ? "Abrir " : "Selecciona ") + Bilingual(c.Target.Label)
            };
            return c.Title + " / " + other + " [" + c.Target.Role + "]";
        }

        static string Bilingual(string label)
        {
            string simple = Text.Fold(label);
            if (Aliases.TryGetValue(simple, out var english)) return english;
            return Aliases.FirstOrDefault(kv => kv.Value == simple).Key ?? label;
        }

        public static bool Eligible(Tree tree, Node node) =>
            node.Enabled && node.Visible && !node.Sensitive && node.Operations.Length > 0 &&
            !string.IsNullOrWhiteSpace(node.Label) && tree.Window.ContainsCenter(node.Bounds);

        static int Rank(string request, HashSet<string> words, Candidate c)
        {
            string name = Translate(c.Target.Label);
            int score = name.Length > 0 && (" " + request + " ").Contains(" " + name + " ") ? 100 : 0;
            score += 12 * name.Split(' ').Count(w => w.Length > 1 && words.Contains(w));
            score += 4 * Translate(c.Title).Split(' ').Count(w => w.Length > 1 && words.Contains(w));
            if (c.Operation != Op.Select) score += 25;
            return score;
        }

        public static Candidate[] Build(string command, Tree tree, string search = null, bool edits = false)
        {
            string request = Translate(command);
            var words = new HashSet<string>(request.Split(' '));
            return tree.Nodes.Where(n => Eligible(tree, n))
                .SelectMany(n => n.Operations.Distinct().Select(op => new Candidate("", op, n)))
                .Where(c => (c.Operation != Op.Search || search != null) &&
                    (edits || (c.Operation != Op.NewFolder && c.Operation != Op.DeleteSelected)))
                .OrderByDescending(c => c.Target.IsScript)
                .ThenByDescending(c => Rank(request, words, c))
                .ThenByDescending(c => (long)c.Target.Bounds.Width * c.Target.Bounds.Height)
                .ThenBy(c => c.Target.Bounds.Y).ThenBy(c => c.Target.Bounds.X)
                .Take(Limit)
                .Select((c, i) => c with { Key = "a" + i, Input = c.Operation == Op.Search ? search : null }).ToArray();
        }

        // Exact single commands do not need unrelated filenames or navigation options
        // on the wire. Jev still decides between the matching operation(s) and none.
        public static Candidate[] ForRequest(string command, Tree tree, bool edits)
        {
            var all = Build(command, tree, edits: edits);
            if (!Speculation.Allowed(command)) return all;
            var exact = all.Where(c => c.Operation == Op.Select && ExactSelection(command, c.Target.Label)).ToArray();
            if (exact.Length == 1 && !IsDuplicate(exact[0], tree)) return exact;
            if (Regex.IsMatch(Text.Fold(command), @"\b(select|highlight|selecciona|marca)\b")) return all;
            var scroll = all.Where(c => Speculation.IsScroll(c.Operation)).ToArray();
            return scroll.Length == 0 ? all : scroll;
        }

        // Restrict the first release to non-destructive, closed-set Explorer operations.
        // Do not turn a request for an unsupported operation into an unrelated selection.
        public static bool Blocked(string words) => Regex.IsMatch(Text.Fold(words),
            @"\b(delete|erase|remove|empty trash|format|destroy|pay|buy|send|submit|post|publish|install|execute|run|rename|move|paste|overwrite|elimina|eliminar|borra|borrar|quita|vacia|formatea|envia|enviar|compra|paga|publica|instala|ejecuta|renombra|mueve|pega|sobrescribe|do not|don t|never|no)\b");

        public static bool IsDuplicate(Candidate chosen, Tree tree) =>
            chosen.Operation == Op.Select && tree.Nodes.Count(n => Eligible(tree, n) &&
                n.Operations.Contains(Op.Select) && Text.Fold(n.Label) == Text.Fold(chosen.Target.Label)) > 1;
    }
}
