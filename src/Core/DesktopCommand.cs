using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Octus
{
    // Only Octus binds actions to real apps, windows and controls. It does so
    // after any time in the queue, even for requests recognized entirely locally.
    internal interface ICommandDesktop : IDesktop
    {
        bool IsApp(string name);
        Task<(Scene scene, AgentStep step)> ResolveAsync(DesktopCommand command, CancellationToken ct);
    }

    internal sealed record DesktopCommand(string Action, string Target)
    {
        public double Confidence { get; init; }
        public double DecisionMs { get; init; }
        public bool Local { get; init; }

        public string Description => Action switch
        {
            "open_app" => "Launch the installed Windows app named " + Target,
            "switch_window" => "Bring the open window named " + Target + " to the front",
            "click" => "Click the visible control named " + Target,
            "scroll" => "Scroll the current window " + Target,
            "key" => Shortcuts.First(k => k.chord == Target).meaning,
            "open_url" => "Open the " + Sites.First(s => s.url == Target).name + " website",
            _ => throw new InvalidOperationException()
        };

        // Harmless shortcuts only. Saving, closing, pasting and deleting are left to the assistant's checks.
        static readonly (string chord, string meaning)[] Shortcuts =
        {
            ("ctrl+z", "Undo the last change"), ("ctrl+y", "Redo the last undone change"), ("ctrl+c", "Copy the current selection"),
            ("ctrl+a", "Select everything in the current window"), ("ctrl+f", "Open the find box, without searching for anything yet"),
            ("ctrl+t", "Open a new empty browser tab"), ("ctrl+tab", "Go to the next tab"), ("ctrl+shift+tab", "Go to the previous tab"),
            ("alt+left", "Go back to the previous page"), ("alt+right", "Go forward to the next page"),
            ("esc", "Press Escape, to leave full screen or dismiss a menu")
        };

        // Fixed addresses. Nothing that was said is ever added to them.
        static readonly (string name, string url)[] Sites =
        {
            ("youtube", "https://www.youtube.com/"), ("gmail", "https://mail.google.com/"), ("google", "https://www.google.com/"),
            ("google maps", "https://www.google.com/maps"), ("google drive", "https://drive.google.com/"),
            ("google calendar", "https://calendar.google.com/"), ("whatsapp", "https://web.whatsapp.com/"),
            ("netflix", "https://www.netflix.com/"), ("spotify", "https://open.spotify.com/"), ("facebook", "https://www.facebook.com/"),
            ("instagram", "https://www.instagram.com/"), ("github", "https://github.com/"), ("chatgpt", "https://chatgpt.com/"),
            ("wikipedia", "https://www.wikipedia.org/"), ("reddit", "https://www.reddit.com/"), ("amazon", "https://www.amazon.com/")
        };

        static bool CanLaunch(string name) => !AgentSafety.LaunchBlocked(name, "") && !AgentSafety.AppBlocked(name) &&
            AgentSafety.Label(name) == Risk.Reversible;

        // Every command that might carry out the whole request. Jev picks one of them or none, so free
        // phrasing such as "quiero usar Paint" does not need the assistant. An exact phrase has one option.
        internal static DesktopCommand[] Options(string words, Func<string, bool> isApp)
        {
            bool Known(string name)
            {
                try { return isApp?.Invoke(name) == true; }
                catch (Exception) { return false; } // without the app list, the other commands still work
            }
            if (Propose(words) is DesktopCommand exact)
            {
                if (exact.Action != "open_app" || isApp == null || Known(exact.Target)) return new[] { exact };
                var site = Sites.FirstOrDefault(s => s.name == exact.Target);
                if (site.url != null) return new[] { new DesktopCommand("open_url", site.url) };
                // "Open a new tab" reads like an app name. Compare it with the other commands instead.
            }
            if (string.IsNullOrWhiteSpace(words) || words.Length > 150 || words.Any(char.IsControl) ||
                Guide.Question(words) || Candidates.Blocked(words)) return Array.Empty<DesktopCommand>();
            string folded = Text.Fold(words);
            // Several steps, conditions and anything that needs text or a drawing are never a single command.
            if (Regex.IsMatch(folded, @"\b(and|then|or|but|with|after|before|if|without|instead|not|y|e|o|luego|despues|pero|con|antes|si|sin|" +
                @"type|write|draw|paint (?:a|an|the|me)|search|look up|click|save|close|escrib\w*|dibuj\w*|pinta\w*|busca\w*|clic|guarda\w*|cierra\w*|cerrar)\b"))
                return Array.Empty<DesktopCommand>();

            var options = new List<DesktopCommand>();
            var tokens = folded.Split(' ');
            var named = new List<string>();
            for (int size = Math.Min(4, tokens.Length); size > 0; size--)
                for (int i = 0; i + size <= tokens.Length && named.Count < 4; i++)
                {
                    string name = string.Join(" ", tokens.Skip(i).Take(size));
                    // "google maps" also contains "google". Only the longest name counts.
                    if (name.Length < 3 || named.Any(n => (" " + n + " ").Contains(" " + name + " ") || Apps.SameApp(n, name))) continue;
                    var site = Sites.FirstOrDefault(s => s.name == name);
                    if (CanLaunch(name) && Known(name))
                    {
                        options.Add(new DesktopCommand("open_app", name));
                        options.Add(new DesktopCommand("switch_window", name));
                    }
                    else if (site.url != null) options.Add(new DesktopCommand("open_url", site.url));
                    else continue;
                    named.Add(name);
                }
            options.AddRange(new[] { "up", "down", "top", "bottom" }.Select(d => new DesktopCommand("scroll", d)));
            options.AddRange(Shortcuts.Select(k => new DesktopCommand("key", k.chord)));
            return options.ToArray();
        }

        internal bool Same(DesktopCommand other) => other != null && Action == other.Action && Target == other.Target;

        // Match the entire final utterance. In particular, an app name at the start
        // of a longer instruction must never launch the app on its own.
        internal static DesktopCommand Propose(string words)
        {
            if (string.IsNullOrWhiteSpace(words) || words.Length > 150 || words.Any(char.IsControl) ||
                words.IndexOfAny(new[] { '/', '\\', ':', '"', '<', '>', '|', '&', ';', '=', '*', '$' }) >= 0 ||
                Guide.Question(words) || Candidates.Blocked(words)) return null;
            string s = Text.Fold(words);
            s = Regex.Replace(s, @"^(?:(?:please|por favor|can you|could you|puedes|podrias|me) ){1,3}| (?:please|por favor|for me)$", "");
            // A clipped first syllable is only accepted for a small set of unambiguous names.
            if (Regex.IsMatch(s, @"^pen (?:word|excel|paint|chrome|calculator|calc|cal|notepad)$")) s = "o" + s;
            s = Regex.Replace(s, @"^(?:also|tambien) (?=open |launch |abre |abreme |abrir )", "");
            if (s is "open" or "open also" or "also open" or "abre" or "abre tambien" or "abrir tambien")
                return new DesktopCommand("open_app", "");
            if (Regex.IsMatch(s, @"^(?:open|launch|abre|abreme|abrir) "))
                s = Regex.Replace(s, @"^(open|launch|abre|abreme|abrir) (?:also|tambien) | (?:also|tambien)$", "$1 ").Trim();
            if (Regex.IsMatch(s, @"\b(and|then|or|but|with|after|before|if|without|also|instead|not|y|o|luego|despues|pero|con|antes|si|sin|tambien|para|que)\b"))
                return null;

            var scroll = Regex.Match(s, @"^(?:scroll|desplaza|desplazate|desliza|haz scroll) (?:hacia |to (?:the )?|al )?(up|down|top|bottom|arriba|abajo|inicio|final)$");
            if (scroll.Success)
                return new DesktopCommand("scroll", scroll.Groups[1].Value switch
                {
                    "arriba" => "up", "abajo" => "down", "inicio" => "top", "final" => "bottom", var direction => direction
                });

            var match = Regex.Match(s, @"^(?:(?<app>open(?: up)?|launch|start|abre|abreme|abrir|inicia|iniciar)|" +
                @"(?<window>switch to|focus|bring up|cambia a|cambiate a|vuelve a)|" +
                @"(?<control>click(?: on)?|haz clic(?: en)?|haz click(?: en)?|pulsa|presiona)) " +
                @"(?:(?:the|el|la) )?(?<name>.+)$");
            if (!match.Success) return null;
            string name = match.Groups["name"].Value;
            // "Vuelve a la página anterior" names a page, not a window.
            if (match.Groups["window"].Success && Regex.IsMatch(name, @"\b(page|tab|pagina|pestana)\b")) return null;
            if (match.Groups["control"].Success)
                name = Regex.Replace(name, @"^(?:button|boton|pestana|tab) | (?:button|tab)$", "");
            else if (match.Groups["app"].Success)
            {
                name = Regex.Replace(name, @"^(?:app|aplicacion|programa) (?:de )?| app$", "");
                // Accept "browser Chrome" and "Chrome browser" without stripping qualifiers
                // from arbitrary phrases such as "open browser history".
                var browser = Regex.Match(name, @"^(?:(?:web browser|browser|navegador) (?:de )?)?" +
                    @"((?:google )?chrome|(?:microsoft )?edge|(?:mozilla )?firefox|brave|opera|vivaldi)(?: web browser| browser| navegador)?$");
                if (browser.Success) name = browser.Groups[1].Value;
            }
            if (name.Length < 2 || name.Length > 80 || !CanLaunch(name)) return null;
            return new DesktopCommand(match.Groups["app"].Success ? "open_app" :
                match.Groups["window"].Success ? "switch_window" : "click", name);
        }

        // A model response never supplies a control id, a path, or a launch argument.
        public AgentStep Bind(Scene scene, (string name, string id)? app = null)
        {
            AgentStep Step(string target, string text) => new(Action, target, text, "", Risk.Reversible, false);
            switch (Action)
            {
                case "open_app":
                    return app is { } found ? Step("", found.name) with { InstalledAppId = found.id } : null;
                case "switch_window":
                    var windows = scene.Others.Where(w => Text.Fold(w.Title) == Target ||
                        Apps.SameApp(Target, w.App)).Take(2).ToArray();
                    return windows.Length == 1 ? Step(windows[0].Key, "") : null;
                case "open_url":
                    var site = Sites.FirstOrDefault(s => s.url == Target);
                    return site.url == null ? null : Step("", site.url) with { WebApp = site.name };
                // In File Explorer, shortcuts such as undo can change files.
                case "key":
                case "scroll":
                    return scene.Controllable && !scene.Explorer ? Step("", Target) : null;
                case "click":
                    if (!scene.Controllable || scene.Explorer || scene.Truncated) return null;
                    var hits = scene.Items.Where(i => Text.Fold(i.Label) == Target).Take(2).ToArray();
                    if (hits.Length != 1 || hits[0].Role is not ("Button" or "TabItem" or "MenuItem" or "RadioButton")) return null;
                    return Step(hits[0].Key, "");
                default: return null;
            }
        }
    }
}
