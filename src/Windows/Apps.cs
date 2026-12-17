using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Octus
{
    // Only entries already in the Windows Apps folder can start. No paths or arguments are accepted.
    internal static class Apps
    {
        [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int pid);
        static readonly object gate = new();
        static volatile Catalog known;
        static int warming;

        // Index once, so checking a final transcript never needs to score every installed app.
        sealed class Catalog
        {
            public readonly (string name, string id)[] Entries;
            public readonly double ReadAt;
            readonly Dictionary<string, (string name, string id)[]> index;
            internal Catalog((string name, string id)[] entries)
            {
                Entries = entries;
                index = entries.Where(a => !string.IsNullOrWhiteSpace(a.id) && !AgentSafety.LaunchBlocked(a.name, a.id)
                    && !AgentSafety.AppBlocked(a.name) && AgentSafety.Label(a.name) == Risk.Reversible)
                    .GroupBy(a => AppName(a.name)).ToDictionary(g => g.Key, g => g.Distinct().Take(2).ToArray());
                ReadAt = Time.Now;
            }

            public bool Contains(string key) => index.ContainsKey(key);
            public (string name, string id)? Exact(string key) =>
                index.TryGetValue(key, out var matches) && matches.Length == 1 ? matches[0] : null;
        }

        // Shell enumeration takes seconds on some PCs. Warm at startup, and serve the
        // last complete snapshot while refreshing in the background.
        internal static void Warm()
        {
            if (Interlocked.Exchange(ref warming, 1) != 0) return;
            _ = Task.Run(() =>
            {
                try { Load(); }
                catch (Exception) { /* A real launch retries and reports an unavailable app list. */ }
                finally { Interlocked.Exchange(ref warming, 0); }
            });
        }

        static Catalog List()
        {
            var snapshot = known;
            if (snapshot == null) return Load();
            if (Time.Now - snapshot.ReadAt >= 300000) Warm();
            return snapshot;
        }

        static Catalog Load()
        {
            lock (gate)
            {
                if (known != null && Time.Now - known.ReadAt < 300000) return known;
                var found = new List<(string, string)>();
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application"));
                dynamic items = shell.NameSpace("shell:AppsFolder").Items();
                int count = items.Count;
                for (int i = 0; i < count; i++)
                {
                    dynamic entry = items.Item(i);
                    if (entry == null) continue;
                    string name = entry.Name, id = entry.Path;
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(id) || id.Contains("\"") ||
                        id.StartsWith("http", StringComparison.OrdinalIgnoreCase) || AgentSafety.LaunchBlocked(name, id)) continue;
                    found.Add((name, id));
                }
                return known = new Catalog(found.ToArray());
            }
        }

        internal static int Score(string wanted, string name, string id)
        {
            string w = Text.Fold(wanted), n = Text.Fold(name), path = Text.Fold(id);
            if (w.Length == 0) return 0;
            if (n == w) return 100;
            if (n.StartsWith(w + " ")) return 80;
            if ((" " + n + " ").Contains(" " + w + " ")) return 70;
            if (n.Length > 3 && (" " + w + " ").Contains(" " + n + " ")) return 60;
            // The id keeps the English name on a Spanish PC, such as Microsoft.WindowsNotepad.
            return w.Length > 3 && path.Replace(" ", "").Contains(w.Replace(" ", "")) ? 50 : 0;
        }

        // The common display names and process names differ across Windows languages.
        static string AppName(string name) => Text.Fold((name ?? "").Replace("+", " plus ")) switch
        {
            "ms paint" or "mspaint" or "microsoft paint" => "paint",
            "bloc de notas" or "block de notas" or "windows notepad" => "notepad",
            "calculadora" or "calculatorapp" or "windows calculator" or "calc" or "cal" => "calculator",
            "google chrome" or "google crom" or "crom" => "chrome",
            "msedge" or "microsoft edge" => "edge",
            "mozilla firefox" => "firefox",
            "brave browser" => "brave",
            "winword" or "microsoft word" or "ms word" or "office word" or "microsoft office word" => "word",
            "microsoft excel" or "ms excel" or "microsoft office excel" => "excel",
            "microsoft powerpoint" or "powerpnt" or "power point" => "powerpoint",
            "explorador de archivos" or "file explorer" => "explorer",
            "configuracion" or "systemsettings" => "settings",
            "web browser" or "default browser" or "navegador" or "navegador web" or "navegador predeterminado" => "browser",
            var folded => folded
        };

        internal static bool SameApp(string name, string other) => AppName(name) == AppName(other);

        // Only translate a known Windows browser registration to an installed app name.
        // Never execute a command string or path taken from a registry value.
        static string DefaultBrowser()
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\https\UserChoice");
                string id = (key?.GetValue("ProgId") as string ?? "").ToLowerInvariant();
                if (id.StartsWith("chromehtml")) return "chrome";
                if (id.StartsWith("msedgehtm")) return "edge";
                if (id.StartsWith("firefoxurl")) return "firefox";
                if (id.StartsWith("bravehtml")) return "brave";
                if (id.StartsWith("operastable")) return "opera";
                if (id.StartsWith("vivaldihtm")) return "vivaldi";
            }
            catch (Exception e) when (e is System.Security.SecurityException || e is UnauthorizedAccessException || e is System.IO.IOException) { }
            return null;
        }

        // Keep common names local even when missing or ambiguous. Asking a model to
        // guess a different app would waste a turn and could open the wrong program.
        internal static bool IsApp(string wanted, (string name, string id)[] entries = null)
        {
            string key = AppName(wanted);
            if (key is "" or "browser" or "paint" or "calculator" or "word" or "excel" or "powerpoint" or "notepad"
                or "chrome" or "edge" or "firefox" or "brave" or "opera" or "vivaldi" or "explorer" or "settings") return true;
            return (entries == null ? List() : new Catalog(entries)).Contains(key);
        }

        internal static (string name, string id)? Exact(string wanted, (string name, string id)[] entries = null)
        {
            if (string.IsNullOrWhiteSpace(wanted) || AgentSafety.LaunchBlocked(wanted, "")) return null;
            string key = AppName(wanted);
            if (key == "browser") key = DefaultBrowser();
            return key == null ? null : (entries == null ? List() : new Catalog(entries)).Exact(key);
        }

        // Only these fixed landing pages can substitute for an absent Office app.
        // Nothing from speech, the screen or a document is appended to the URL.
        internal static AgentStep LaunchStep(DesktopCommand command, Scene scene, (string name, string id)[] entries = null)
        {
            string key = AppName(command.Target);
            if (key is not ("word" or "excel" or "powerpoint"))
                return command.Bind(scene, Exact(command.Target, entries));
            var catalog = entries == null ? List() : new Catalog(entries);
            if (catalog.Contains(key)) return command.Bind(scene, catalog.Exact(key));
            var (name, url) = key switch
            {
                "word" => ("Word", "https://word.cloud.microsoft/"),
                "excel" => ("Excel", "https://excel.cloud.microsoft/"),
                "powerpoint" => ("PowerPoint", "https://powerpoint.cloud.microsoft/"),
                _ => throw new InvalidOperationException()
            };
            return new AgentStep("open_url", "", url, "", Risk.Reversible, false) { WebApp = name };
        }

        public static void Open(string wanted, string installedId, CancellationToken ct)
        {
            var all = List();
            string id;
            if (installedId != null)
            {
                // Revalidate the exact entry at dispatch. Never fall back to a fuzzy match.
                var match = all.Exact(AppName(wanted));
                if (match?.id != installedId) throw new OctusException("stale", "The installed app changed. Try again.");
                id = match.Value.id;
            }
            else id = all.Entries.Select(a => (a.name, a.id, score: Score(wanted, a.name, a.id))).Where(a => a.score > 0)
                .OrderByDescending(a => a.score).ThenBy(a => a.name.Length).FirstOrDefault().id;
            if (id == null)
                throw new OctusException("app_missing", "No installed app has that name. Installed apps: " +
                    string.Join(", ", all.Entries.Select(a => Text.Clean(a.name, 40)).Distinct().OrderBy(n => n).Take(150)));
            ct.ThrowIfCancellationRequested();
            AllowSetForegroundWindow(-1);
            using var started = Process.Start(new ProcessStartInfo("explorer.exe", "\"shell:AppsFolder\\" + id + "\"") { UseShellExecute = false });
        }

        public static void Browse(string address)
        {
            AgentSafety.Url(address);
            AllowSetForegroundWindow(-1);
            using var started = Process.Start(new ProcessStartInfo(new Uri(address).AbsoluteUri) { UseShellExecute = true });
        }
    }
}
