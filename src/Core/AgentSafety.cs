using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Octus
{
    // Checks belong to the action, not to words in the request. The assistant can raise the risk of a
    // step but never lower it. Reversible runs, Consequential counts down, Destructive needs a click.
    internal static class AgentSafety
    {
        const RegexOptions Plain = RegexOptions.CultureInvariant;
        static readonly Regex NeedsClick = new(@"\b(delete|remove|erase|discard|uninstall|empty|format|reset|send|submit|" +
            @"publish|post|tweet|buy|pay|purchase|checkout|check out|order|subscribe|transfer|confirm|install|allow|grant|" +
            @"authorize|don t save|sign out|log out|eliminar|elimina|borrar|borra|quitar|vaciar|descartar|desinstalar|formatear|" +
            @"restablecer|enviar|envia|publicar|comprar|pagar|pago|pedido|suscribir\w*|transferir|confirmar|instalar|permitir|" +
            @"autorizar|no guardar|cerrar sesion)\b", Plain);
        static readonly Regex Countdown = new(@"^(ok|yes|no|si|done|listo)$|\b(save|close|accept|agree|continue|replace|overwrite|move|" +
            @"rename|paste|share|call|join|sign in|log in|sign up|register|download|upload|apply|book|reserve|follow|update|" +
            @"restart|shut down|add to cart|run|guardar|cerrar|aceptar|continuar|reemplazar|sobrescribir|mover|cambiar nombre|" +
            @"pegar|compartir|llamar|unirse|iniciar sesion|registr\w+|descargar|subir|aplicar|reservar|seguir|actualizar|" +
            @"reiniciar|apagar|anadir|agregar|ejecutar)\b", Plain);
        static readonly Regex Address = new(@"\b(address|search|find|url|direccion|direcciones|buscar|busca|busqueda)\b", Plain);
        static readonly Regex Message = new(@"\b(message|reply|chat|compose|comment|mensaje|responder|respuesta|comentario|redactar)\b", Plain);
        static readonly Regex Scheme = new(@"^\s*(javascript|vbscript|data|file|shell|search-ms|ms-[\w-]+)\s*:", RegexOptions.IgnoreCase | Plain);
        static readonly HashSet<string> Editors = new(StringComparer.OrdinalIgnoreCase) { "notepad", "winword", "wordpad", "onenote" };
        static readonly HashSet<string> Blocked = new(StringComparer.OrdinalIgnoreCase)
        {
            "cmd", "powershell", "powershell_ise", "pwsh", "windowsterminal", "openconsole", "conhost", "wsl", "bash", "mintty",
            "alacritty", "wezterm-gui", "putty", "regedit", "mmc", "taskmgr", "consent", "credentialuibroker", "logonui", "lockapp",
            "securityhealthui", "1password", "bitwarden", "keepass", "keepassxc", "lastpass", "dashlane", "octus"
        };
        static readonly Regex BlockedApp = new(@"\b(uninstall\w*|desinstalar|terminal|windowsterminal|powershell|pwsh|cmd|" +
            @"command prompt|simbolo del sistema|console|consola|registry|regedit|registro|wsl|bash|octus|run|ejecutar|" +
            @"taskmgr|task manager|administrador de tareas|" +
            @"1password|bitwarden|keepass\w*|lastpass|dashlane)\b", Plain);
        static readonly HashSet<string> FreeCtrl = new()
        {
            "a", "c", "f", "l", "t", "n", "z", "y", "b", "i", "u", "tab", "home", "end", "left", "right", "up", "down"
        };
        static readonly HashSet<string> Movement = new()
        {
            "tab", "esc", "home", "end", "pageup", "pagedown", "left", "right", "up", "down"
        };

        public static bool AppBlocked(string process) => Blocked.Contains(process ?? "");
        public static bool LaunchBlocked(string name, string id) =>
            BlockedApp.IsMatch(Text.Fold(name)) || BlockedApp.IsMatch(Text.Fold(id));
        public static string Name(Scene s) => s.Title.Length > 0 ? s.Title : s.App.Length > 0 ? s.App : "Windows";

        static OctusException Refuse(string why) => new OctusException("blocked_step", why);
        static Risk Max(Risk a, Risk b) => a > b ? a : b;

        public static Risk Label(string label)
        {
            string s = Text.Fold(label);
            if (s.Length == 0) return Risk.Consequential; // unknown control
            return NeedsClick.IsMatch(s) ? Risk.Destructive : Countdown.IsMatch(s) ? Risk.Consequential : Risk.Reversible;
        }

        public static Risk Review(AgentStep step, Scene scene, OpenKind kind, bool edits)
        {
            switch (step.Action)
            {
                case "wait": case "look": case "erase": return Risk.Reversible;
                // Marks only show something. The person decides whether to click.
                case "point":
                    if (step.Marks == null || (step.Marks.Length == 0 && step.Say.Length == 0))
                        throw new OctusException("bad_step", "point needs marks, a list of up to " + Guide.MaxMarks + ".");
                    if (scene.Menu.HasValue && step.Say.Length == 0) throw new OctusException("bad_step", "Marks are hidden here. Explain the step in say.");
                    if (!scene.Menu.HasValue) Guide.Place(step.Marks, scene);
                    return Risk.Reversible;
                case "sketch":
                    if (step.Strokes == null) throw new OctusException("bad_step", "sketch needs one stroke per line after the first line.");
                    if (scene.Picture == null && scene.Frame == null) throw Refuse("There is no window to write over.");
                    return Risk.Reversible;
                case "open_app":
                    if (LaunchBlocked(step.Text, "")) throw Refuse("Octus does not open terminals, uninstallers or password managers.");
                    return step.Risk;
                case "switch_window":
                    if (scene.Others.All(w => w.Key != step.Target)) throw new OctusException("window_missing", "That window is not listed.");
                    return step.Risk;
                case "open_url": return Max(step.Risk, Url(step.Text));
            }
            if (!scene.Controllable) throw Refuse("This window cannot be controlled. Open an app or switch to another window.");
            var target = scene.Find(step.Target);
            if (!string.IsNullOrEmpty(step.Target) && target == null) throw new OctusException("stale", "That control id is not listed.");
            var risk = step.Action switch
            {
                "click" => target == null ? throw new OctusException("bad_step", "click needs a target.") : Label(target.Label),
                "open" => target == null ? throw new OctusException("bad_step", "open needs a target.") : Open(scene, target, kind),
                "type" => Typing(step, scene, target ?? scene.Focus, edits),
                "key" => Key(step.Text, scene),
                "scroll" => Risk.Reversible,
                "click_at" => step.Then == null ? Point(step, scene) : Max(Point(step, scene), Point(step with { At = step.Then }, scene)),
                "draw" => Draw(step, scene),
                _ => throw new OctusException("bad_step", "Unknown action.")
            };
            risk = Max(risk, step.Risk);
            // The File changes switch keeps its meaning. Opening a file or folder is not a change.
            if (scene.Explorer && !edits && risk != Risk.Reversible && step.Action != "open")
                throw Refuse("File changes are off in Connections, so this step in File Explorer is not available. Tell the user.");
            return risk;
        }

        static void NeedPicture(Scene scene)
        {
            if (scene.Picture == null) throw Refuse(scene.PictureNote.Length > 0 ? scene.PictureNote : "There is no current picture. Use look first.");
        }

        // The listed control under a position. A page around it does not identify what is there.
        static Item Under(int[] at, Scene scene)
        {
            var p = scene.Picture.ToScreen(at[0], at[1]);
            return scene.Items.Where(i => i.Role != "Document" && Holds(i.Bounds, p))
                .OrderBy(i => (long)i.Bounds.Width * i.Bounds.Height).FirstOrDefault();
        }

        static bool Holds(Box? b, System.Windows.Point p) => b.HasValue && p.X >= b.Value.X && p.Y >= b.Value.Y &&
            p.X < b.Value.X + b.Value.Width && p.Y < b.Value.Y + b.Value.Height;

        // A position has no name to check, so the person decides unless it is a listed control or a drawing canvas.
        internal static Risk Point(AgentStep step, Scene scene)
        {
            NeedPicture(scene);
            if (step.At == null || step.At[0] < 0 || step.At[1] < 0 || step.At[0] >= scene.Picture.Width || step.At[1] >= scene.Picture.Height)
                throw new OctusException("bad_step", "click_at needs at: [x, y] inside the latest picture.");
            if (scene.Explorer) throw Refuse("Positions are not available in File Explorer. Use a listed control.");
            var item = Under(step.At, scene);
            if (item != null) return item.Label.Length > 0 ? Label(item.Label) : Risk.Destructive;
            return Drawing.Studio(scene.App) && Holds(scene.Canvas, scene.Picture.ToScreen(step.At[0], step.At[1]))
                ? Risk.Reversible : Risk.Destructive;
        }

        static Risk Draw(AgentStep step, Scene scene)
        {
            NeedPicture(scene);
            if (step.Strokes == null) throw new OctusException("bad_step", "draw needs one stroke per line after the first line.");
            if (scene.Explorer) throw Refuse("File Explorer has nothing to draw on.");
            var area = DrawArea(step, scene);
            if (area.Width < 20 || area.Height < 20) throw new OctusException("bad_step", "draw needs area: [x, y, width, height] of the canvas.");
            // A drag outside a drawing app can move or select things.
            return Drawing.Studio(scene.App) ? Risk.Reversible : Risk.Consequential;
        }

        internal static Box DrawArea(AgentStep step, Scene scene)
        {
            var area = step.Area == null ? scene.Canvas ?? default : scene.Picture.ToScreen(step.Area);
            area = Drawing.Overlap(area, scene.Picture.Area);
            return scene.Canvas.HasValue ? Drawing.Overlap(area, scene.Canvas.Value) : area;
        }

        // Colours and tools pressed between strokes pass the same label check as a click.
        internal static bool CanPick(Item item) => item != null && item.Label.Length > 0 && Label(item.Label) == Risk.Reversible &&
            new[] { "ListItem", "RadioButton", "Button" }.Contains(item.Role);

        public static Box? Spot(AgentStep step, Scene scene)
        {
            if (step.Action == "draw") return DrawArea(step, scene);
            if (step.Action != "click_at") return scene.Find(step.Target)?.Bounds;
            var p = scene.Picture.ToScreen(step.At[0], step.At[1]);
            return new Box((int)p.X - 16, (int)p.Y - 16, 32, 32);
        }

        static string PointTitle(AgentStep step, Scene scene, string words)
        {
            if (step.Then != null) return words.Length > 0 ? "Click two places: “" + words + "”" : "Click two places";
            var item = Under(step.At, scene);
            return item?.Label.Length > 0 ? "Click “" + Text.Clean(item.Label, 60) + "”"
                : "Click an unlabelled spot" + (words.Length > 0 ? ". The assistant sees “" + words + "”" : "");
        }

        static Risk Open(Scene scene, Item target, OpenKind kind)
        {
            if (!scene.Explorer) return Label(target.Label);
            return kind switch
            {
                OpenKind.Folder => Risk.Reversible,
                OpenKind.File => Risk.Consequential,
                OpenKind.Program => throw Refuse("Octus does not run programs or scripts from folders. Use open_app."),
                _ => Risk.Destructive
            };
        }

        static Risk Typing(AgentStep step, Scene scene, Item field, bool edits)
        {
            if (string.IsNullOrEmpty(step.Text) || step.Text.Length > 4000) throw new OctusException("bad_step", "type needs 1 to 4000 characters.");
            if (field == null) throw new OctusException("no_text_field", "No text field is focused. Give a target.");
            string label = Text.Fold(field.Label);
            if (Regex.IsMatch(label, @"\b(terminal|console|consola)\b")) throw Refuse("Octus does not type into terminals.");
            if (Address.IsMatch(label) && Scheme.IsMatch(step.Text)) throw Refuse("Only ordinary web addresses and searches can be typed here.");
            if (scene.Explorer)
            {
                if (Regex.IsMatch(label, @"\b(address|direccion|direcciones)\b")) throw Refuse("Paths cannot be typed in File Explorer. Open folders instead.");
                if (!Address.IsMatch(label)) return Risk.Consequential;
            }
            return step.Replace && field.Value.Length > 80 ? Risk.Consequential : Risk.Reversible;
        }

        static Risk Key(string chord, Scene scene)
        {
            var parts = Keys.Parse(chord);
            string key = parts.Last();
            bool ctrl = parts.Contains("ctrl"), alt = parts.Contains("alt"), shift = parts.Contains("shift");
            var focus = scene.Focus;
            bool editable = focus?.Editable == true;
            string label = Text.Fold(focus?.Label);
            if (key == "enter")
            {
                if (ctrl || alt) return Risk.Destructive; // the usual send shortcut
                if (focus == null) return Risk.Consequential;
                if (!editable) return Label(focus.Label);
                if (Address.IsMatch(label) || Editors.Contains(scene.App)) return Risk.Reversible;
                return Message.IsMatch(label) ? Risk.Destructive : Risk.Consequential;
            }
            if (key == "space" && !ctrl && !alt) return editable ? Risk.Reversible : Label(focus?.Label);
            if (key == "delete" || (scene.Explorer && ctrl && key == "d")) return editable && key == "delete" ? Risk.Reversible : Risk.Destructive;
            if (key == "backspace" && editable) return Risk.Reversible;
            if (alt) return key == "left" || key == "right" ? Risk.Reversible : Risk.Consequential;
            if (ctrl)
            {
                if (key == "v" && editable && !scene.Explorer) return Risk.Reversible;
                if (shift) return key == "tab" || key == "home" || key == "end" ? Risk.Reversible : Risk.Consequential;
                return FreeCtrl.Contains(key) ? Risk.Reversible : Risk.Consequential;
            }
            if (Movement.Contains(key)) return Risk.Reversible;
            return editable && key.Length == 1 ? Risk.Reversible : Risk.Consequential;
        }

        internal static Risk Url(string text)
        {
            if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
                uri.UserInfo.Length > 0 || text.Length > 600 || uri.IsLoopback || uri.HostNameType != UriHostNameType.Dns)
                throw new OctusException("bad_step", "open_url needs a complete https address.");
            // A long address can carry text from the screen to a site, so it is shown before it opens.
            return uri.Query.Length == 0 && uri.Fragment.Length == 0 && uri.AbsolutePath.Length <= 60
                ? Risk.Reversible : Risk.Consequential;
        }

        public static string Title(AgentStep step, Scene scene)
        {
            var item = scene.Find(step.Target);
            string label = item == null ? "" : item.Label.Length > 0 ? "“" + Text.Clean(item.Label, 60) + "”" : "an unlabelled " + item.Role.ToLowerInvariant();
            string words = Text.Clean(step.Text, 80);
            return step.Action switch
            {
                "click" => "Click " + label, "open" => "Open " + label,
                "type" => (step.Replace ? "Replace text with “" : "Type “") + words + "”",
                "key" => "Press " + words + (scene.Focus?.Label.Length > 0 ? " in “" + Text.Clean(scene.Focus.Label, 50) + "”" : ""),
                "scroll" => "Scroll " + words, "open_app" => "Open " + words, "open_url" => "Go to " + words,
                "switch_window" => "Switch to " + Text.Clean(scene.Others.FirstOrDefault(w => w.Key == step.Target)?.Title, 60),
                "look" => "Look at the window",
                "sketch" => words.Length > 0 ? "Draw on the screen: " + words : "Draw on the screen",
                "point" => "Show you where",
                "erase" => "Clear the screen marks",
                "draw" => words.Length > 0 ? "Draw " + words : "Draw",
                "click_at" => PointTitle(step, scene, words),
                _ => "Wait"
            };
        }
    }

    internal static class Keys
    {
        static readonly Dictionary<string, ushort> Codes = new()
        {
            ["ctrl"] = 17, ["alt"] = 18, ["shift"] = 16, ["enter"] = 13, ["tab"] = 9, ["esc"] = 27, ["space"] = 32,
            ["backspace"] = 8, ["delete"] = 46, ["home"] = 36, ["end"] = 35, ["pageup"] = 33, ["pagedown"] = 34,
            ["left"] = 37, ["up"] = 38, ["right"] = 39, ["down"] = 40
        };

        static Keys()
        {
            for (char c = 'a'; c <= 'z'; c++) Codes[c.ToString()] = char.ToUpperInvariant(c);
            for (char c = '0'; c <= '9'; c++) Codes[c.ToString()] = c;
            for (int i = 1; i <= 12; i++) if (i != 8) Codes["f" + i] = (ushort)(111 + i); // F8 is the microphone
        }

        public static string[] Parse(string chord)
        {
            var parts = (chord ?? "").ToLowerInvariant().Split('+').Select(p => p.Trim())
                .Select(p => p == "control" ? "ctrl" : p == "escape" ? "esc" : p == "return" ? "enter" : p).ToArray();
            bool Modifier(string p) => p == "ctrl" || p == "alt" || p == "shift";
            if (parts.Length > 3 || parts.Any(p => !Codes.ContainsKey(p)) || parts.Distinct().Count() != parts.Length ||
                Modifier(parts.Last()) || parts.Take(parts.Length - 1).Any(p => !Modifier(p)))
                throw new OctusException("bad_step", "Unsupported key. Use one key with optional ctrl, alt or shift.");
            string key = parts.Last();
            bool ctrl = parts.Contains("ctrl"), alt = parts.Contains("alt");
            // System-wide chords leave the window that was checked.
            if ((ctrl && alt) || (alt && (key == "tab" || key == "esc" || key == "space")) || (ctrl && key == "esc"))
                throw new OctusException("bad_step", "System shortcuts are not available. Use open_app or switch_window.");
            return parts;
        }

        public static ushort[] Chord(string chord) => Parse(chord).Select(p => Codes[p]).ToArray();
    }
}
