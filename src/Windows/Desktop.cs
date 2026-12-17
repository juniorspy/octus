using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;

namespace Octus
{
    // Reads and operates whichever window is in front. Calls run on the MTA thread pool.
    internal sealed class Desktop : ICommandDesktop
    {
        const int ControlLimit = 180, WordLimit = 70;
        delegate bool WindowVisitor(IntPtr h, IntPtr data);
        [DllImport("user32.dll")] static extern bool EnumWindows(WindowVisitor visit, IntPtr data);
        [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint relation);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder text, int count);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder text, int count);
        [DllImport("user32.dll")] static extern long GetWindowLongPtrW(IntPtr h, int index);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int command);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attribute, out int value, int size);

        readonly ConcurrentDictionary<int, (string name, bool open)> processes = new();
        Dictionary<string, AutomationElement> elements = new();
        readonly int self;
        readonly bool pictures;
        bool secret;    // a password field is on screen
        bool look;      // The assistant asked for a picture
        Box? zoom;
        // After the assistant asked for a picture, the same site or app keeps sending one for a while. Asking again costs a whole step.
        sealed record Sight(IntPtr Window, string Site, double At);
        static volatile Sight sight;
        internal static void ForgetSight() => sight = null;
        const double SightMs = 300000;

        // Page titles change during a game, but the last parts, the site and the browser, stay.
        internal static string Site(string title)
        {
            var parts = System.Text.RegularExpressions.Regex.Split(title ?? "", @"\s+[-–—•|·]\s+");
            return string.Join("|", parts.Skip(Math.Max(0, parts.Length - 2)));
        }

        static void Remember(Scene scene) => sight = scene.Explorer ? null : new Sight(scene.Window, Site(scene.Title), Time.Now);
        static bool Remembered(Scene scene) => sight is Sight s && !scene.Explorer && s.Window == scene.Window &&
            Time.Now - s.At < SightMs && s.Site == Site(scene.Title);
        Item[] shell = new Item[0];
        double shellAt = -10000;
        string shellFront;

        public Desktop(bool pictures = true) { this.pictures = pictures; using var p = Process.GetCurrentProcess(); self = p.Id; }

        static string Title(IntPtr h) { var b = new StringBuilder(300); GetWindowText(h, b, b.Capacity); return Text.Clean(b.ToString(), 120); }
        static string Class(IntPtr h) { var b = new StringBuilder(128); GetClassName(h, b, b.Capacity); return b.ToString(); }

        (string name, bool open) App(int pid) => processes.GetOrAdd(pid, id =>
        {
            try
            {
                using var p = Process.GetProcessById(id);
                return (p.ProcessName, id != self && !Native.Elevated(p) && !AgentSafety.AppBlocked(p.ProcessName));
            }
            catch (Exception e) when (e is Win32Exception || e is ArgumentException || e is InvalidOperationException)
            { return ("", false); }
        });

        // An app that Octus may control, other than File Explorer.
        internal bool Open(IntPtr h) => h != IntPtr.Zero && Native.IsWindowVisible(h) && !Native.IsIconic(h) && Allowed(h, out _) && !Native.IsExplorer(h);

        bool Allowed(IntPtr h, out string app)
        {
            Native.GetWindowThreadProcessId(h, out int pid);
            var info = App(pid);
            app = info.name;
            string type = Class(h);
            if (!info.open || type == "ConsoleWindowClass" || type == "CASCADIA_HOSTING_WINDOW_CLASS") return false;
            // Explorer also owns the desktop, taskbar and Run dialog.
            return !string.Equals(app, "explorer", StringComparison.OrdinalIgnoreCase) || Native.IsExplorer(h);
        }

        static async Task<T> Limit<T>(Func<T> work, int ms, CancellationToken ct)
        {
            var job = Task.Run(work, ct);
            if (await Task.WhenAny(job, Task.Delay(ms, ct)).ConfigureAwait(false) == job) return await job.ConfigureAwait(false);
            Forget(job);
            ct.ThrowIfCancellationRequested();
            throw new OctusException("app_slow", "That app isn’t responding to Windows accessibility.");
        }

        static void Forget(Task job) => job.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);

        public bool IsApp(string name) => Apps.IsApp(name);

        // No screenshot, taskbar scan or field contents for an app launch or a scroll.
        public Task<(Scene scene, AgentStep step)> ResolveAsync(DesktopCommand command, CancellationToken ct) => Limit(() =>
        {
            ct.ThrowIfCancellationRequested();
            Scene scene;
            if (command.Action == "click") scene = Read(ct, labelsOnly: true);
            else
            {
                var hwnd = Native.GetForegroundWindow();
                string app = "";
                bool allowed = hwnd != IntPtr.Zero && Native.IsWindowVisible(hwnd) && !Native.IsIconic(hwnd) && Allowed(hwnd, out app);
                var others = command.Action == "switch_window" ? Others(hwnd, int.MaxValue) : Array.Empty<OtherWindow>();
                scene = new Scene(hwnd, app, "", Array.Empty<Item>(), Array.Empty<string>(), others)
                    { Controllable = allowed, Explorer = allowed && Native.IsExplorer(hwnd) };
            }
            var step = command.Action == "open_app" ? Apps.LaunchStep(command, scene) : command.Bind(scene);
            return (scene, step);
        }, 5000, ct);

        public async Task<Scene> ReadAsync(CancellationToken ct)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    // Before the window, not beside it: reading a large window at the same time starves this one.
                    string front = Class(Native.GetForegroundWindow());
                    if (Time.Now - shellAt > 4000 || front != shellFront)
                    {
                        try
                        {
                            shell = await Limit(() => Shell(ct), 1500, ct).ConfigureAwait(false);
                            shellAt = Time.Now;
                            shellFront = front;
                        }
                        // A slow taskbar must not stop a request about the window. The last list is still useful.
                        catch (Exception e) when (Transient(e) || e is ArgumentException || (e is OctusException d && d.Code == "app_slow")) { }
                    }
                    var scene = await Limit(() => Read(ct), 12000, ct).ConfigureAwait(false) with { Shell = shell };
                    scene = await Limit(() => See(scene), 6000, ct).ConfigureAwait(false);
                    look = false;
                    return scene;
                }
                catch (Exception e) when (Transient(e))
                {
                    if (attempt == 4) throw new OctusException("app_slow", "That window keeps changing. Try again.");
                }
                catch (OctusException e) when (e.Code == "focus_lost" && attempt < 4) { }
                await Task.Delay(250, ct).ConfigureAwait(false);
            }
        }

        // A picture goes to the assistant only in drawing apps, or after the assistant asks for one.
        Scene See(Scene scene)
        {
            if (scene.Window != IntPtr.Zero)
            {
                var b = Native.Bounds(scene.Window);
                // The desktop and minimized windows have no useful size of their own.
                var screen = System.Windows.Forms.Screen.FromHandle(scene.Window).WorkingArea;
                var area = Drawing.Overlap(b, new Box(screen.X, screen.Y, screen.Width, screen.Height));
                if (area.Width < 300 || area.Height < 200) area = new Box(screen.X, screen.Y, screen.Width, screen.Height);
                double scale = Math.Min(1, 1400.0 / Math.Max(area.Width, area.Height));
                scene = scene with { Frame = new Picture(null, "", area, (int)(area.Width * scale), (int)(area.Height * scale)) };
            }
            bool studio = Drawing.Studio(scene.App);
            if (!scene.Controllable || (!studio && !look && !Remembered(scene))) return scene;
            if (!pictures) return scene with { PictureNote = "Window pictures are off in Connections. The person has to turn them on." };
            if (secret) return scene with { PictureNote = "No picture is taken while a password field is visible." };
            try
            {
                var canvas = studio ? Canvas(scene) : null;
                return scene with { Canvas = canvas, Picture = Native.Look(scene.Window, look ? zoom : canvas) };
            }
            catch (OctusException e) when (e.Code.StartsWith("capture_"))
            { return scene with { PictureNote = "Windows could not take a picture of this window." }; }
        }

        // Paint reports its canvas. Its size and opacity sliders float over the left edge.
        static Box? Canvas(Scene scene)
        {
            if (!string.Equals(scene.App, "mspaint", StringComparison.OrdinalIgnoreCase)) return null;
            var root = AutomationElement.FromHandle(scene.Window);
            Box? Find(string id)
            {
                var r = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, id))?
                    .Current.BoundingRectangle;
                return r.HasValue && !r.Value.IsEmpty ? new Box((int)r.Value.Left, (int)r.Value.Top, (int)r.Value.Width, (int)r.Value.Height) : null;
            }
            var image = Find("image");
            if (image == null) return null;
            // A large or zoomed image extends past the visible part.
            var box = Drawing.Overlap(image.Value, Find("scrollViewer") ?? Native.Bounds(scene.Window));
            foreach (var s in scene.Items.Where(i => i.Role == "Slider" && i.Bounds.Height > i.Bounds.Width))
            {
                int edge = s.Bounds.X + s.Bounds.Width + 14;
                var over = Drawing.Overlap(box, s.Bounds);
                if (over.Width > 0 && over.Height > 0 && edge < box.X + box.Width / 2)
                    box = new Box(edge, box.Y, box.X + box.Width - edge, box.Height);
            }
            return box.Width < 20 || box.Height < 20 ? null : box;
        }

        static bool Transient(Exception e) => e is ElementNotAvailableException || e is COMException ||
            e is ElementNotEnabledException || e is InvalidOperationException || e is TimeoutException;

        Scene Read(CancellationToken ct, bool labelsOnly = false)
        {
            var hwnd = Native.GetForegroundWindow();
            string app = "", title = "";
            bool open = false;
            if (hwnd != IntPtr.Zero)
            {
                open = Native.IsWindowVisible(hwnd) && !Native.IsIconic(hwnd) && Allowed(hwnd, out app);
                title = open && !labelsOnly ? Title(hwnd) : "";
            }
            var map = new Dictionary<string, AutomationElement>();
            var items = new List<Item>();
            var words = new List<string>();
            bool cut = false;
            secret = false;
            if (open)
                foreach (var root in Roots(hwnd)) cut |= ReadControls(root, map, items, words, labelsOnly, ct);
            elements = map;
            return new Scene(hwnd, app, title, items.ToArray(), words.ToArray(), labelsOnly ? Array.Empty<OtherWindow>() : Others(hwnd))
                {
                    Controllable = open, Explorer = open && Native.IsExplorer(hwnd), Truncated = cut,
                    Menu = new[] { "SearchHost", "StartMenuExperienceHost", "ShellExperienceHost" }.Contains(app, StringComparer.OrdinalIgnoreCase)
                        ? Native.Bounds(hwnd) : (Box?)null
                };
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string type, string title);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string type, string title);

        internal static IntPtr Taskbar() => FindWindow("Shell_TrayWnd", null);

        static Item[] Shell(CancellationToken ct)
        {
            var items = new List<Item>();
            void Add(IntPtr window, char prefix, ControlType type, int limit)
            {
                if (window == IntPtr.Zero) return;
                var request = new CacheRequest { TreeScope = TreeScope.Element };
                foreach (var p in new[] { AutomationElement.NameProperty, AutomationElement.BoundingRectangleProperty,
                    AutomationElement.AutomationIdProperty, AutomationElement.RuntimeIdProperty }) request.Add(p);
                AutomationElementCollection found;
                using (request.Activate())
                    found = AutomationElement.FromHandle(window).FindAll(TreeScope.Descendants, new AndCondition(
                        new PropertyCondition(AutomationElement.ControlTypeProperty, type), new PropertyCondition(AutomationElement.IsOffscreenProperty, false)));
                int n = 0;
                foreach (AutomationElement e in found)
                {
                    ct.ThrowIfCancellationRequested();
                    var r = e.Cached.BoundingRectangle;
                    string label = e.Cached.AutomationId == "SystemTrayIcon" || e.Cached.AutomationId == "NotifyItemIcon"
                        ? Guide.TrayName(e.Cached.Name) : Text.Clean(e.Cached.Name, 80);
                    if (r.IsEmpty || label.Length == 0 || ++n > limit) continue;
                    items.Add(new Item(prefix + n.ToString(), string.Join(".", e.GetCachedPropertyValue(AutomationElement.RuntimeIdProperty) as int[] ?? new int[0]),
                        type.ProgrammaticName.Substring("ControlType.".Length), label, "", new Box((int)r.Left, (int)r.Top, (int)r.Width, (int)r.Height)));
                }
            }
            Add(Taskbar(), 't', ControlType.Button, 50);
            // Icons count only while the desktop itself is in front. Otherwise windows cover them.
            string front = Class(Native.GetForegroundWindow());
            if (front == "Progman" || front == "WorkerW") Add(DesktopIcons(), 'd', ControlType.ListItem, 80);
            return items.ToArray();
        }

        internal static IntPtr DesktopIcons()
        {
            var view = IntPtr.Zero;
            EnumWindows((h, _) =>
            {
                string type = Class(h);
                if (type != "Progman" && type != "WorkerW") return true;
                view = FindWindowEx(h, IntPtr.Zero, "SHELLDLL_DefView", null);
                for (var inner = IntPtr.Zero; view == IntPtr.Zero && (inner = FindWindowEx(h, inner, "WorkerW", null)) != IntPtr.Zero;)
                    view = FindWindowEx(inner, IntPtr.Zero, "SHELLDLL_DefView", null);
                return view == IntPtr.Zero;
            }, IntPtr.Zero);
            return view;
        }

        // Menus and drop-downs are separate top-level windows owned by the window in front.
        static List<IntPtr> Roots(IntPtr hwnd)
        {
            Native.GetWindowThreadProcessId(hwnd, out int pid);
            var popups = new List<IntPtr>();
            EnumWindows((h, _) =>
            {
                if (h == hwnd || !Native.IsWindowVisible(h)) return true;
                Native.GetWindowThreadProcessId(h, out int owner);
                if (owner == pid && (GetWindow(h, 4) == hwnd || Class(h) == "#32768")) popups.Add(h);
                return popups.Count < 3;
            }, IntPtr.Zero);
            popups.Add(hwnd);
            return popups;
        }

        OtherWindow[] Others(IntPtr front, int limit = 15)
        {
            var list = new List<OtherWindow>();
            EnumWindows((h, _) =>
            {
                if (h == front || !Native.IsWindowVisible(h) || GetWindow(h, 4) != IntPtr.Zero) return true;
                if ((GetWindowLongPtrW(h, -20) & 0x80L) != 0) return true; // tool window
                if (DwmGetWindowAttribute(h, 14, out int cloaked, 4) == 0 && cloaked != 0) return true;
                string title = Title(h);
                if (title.Length == 0 || !Allowed(h, out string app)) return true;
                list.Add(new OtherWindow("w" + (list.Count + 1), h, app, title));
                return list.Count < limit;
            }, IntPtr.Zero);
            return list.ToArray();
        }

        static readonly AutomationProperty[] Properties =
        {
            AutomationElement.ControlTypeProperty, AutomationElement.NameProperty, AutomationElement.BoundingRectangleProperty,
            AutomationElement.IsPasswordProperty, AutomationElement.HasKeyboardFocusProperty,
            AutomationElement.RuntimeIdProperty, AutomationElement.IsInvokePatternAvailableProperty,
            AutomationElement.IsValuePatternAvailableProperty, ValuePattern.ValueProperty, ValuePattern.IsReadOnlyProperty,
            SelectionItemPattern.IsSelectedProperty, TogglePattern.ToggleStateProperty
        };
        static readonly ControlType[] Controls =
        {
            ControlType.Button, ControlType.Edit, ControlType.Document, ControlType.ComboBox, ControlType.CheckBox, ControlType.RadioButton,
            ControlType.Hyperlink, ControlType.ListItem, ControlType.DataItem, ControlType.MenuItem, ControlType.TabItem,
            ControlType.TreeItem, ControlType.SplitButton, ControlType.Slider, ControlType.Spinner
        };

        static bool Is(AutomationElement e, AutomationProperty p) => e.GetCachedPropertyValue(p, true) is true;

        bool ReadControls(IntPtr handle, Dictionary<string, AutomationElement> map, List<Item> items, List<string> words,
            bool labelsOnly, CancellationToken ct)
        {
            var root = AutomationElement.FromHandle(handle);
            var bounds = Native.Bounds(handle);
            var request = new CacheRequest { TreeScope = TreeScope.Element };
            foreach (var p in Properties)
                if (!labelsOnly || p != ValuePattern.ValueProperty) request.Add(p);
            var wanted = labelsOnly ? Controls : Controls.Concat(new[] { ControlType.Text, ControlType.Custom, ControlType.Image, ControlType.Group });
            var types = wanted.Select(t => (Condition)new PropertyCondition(AutomationElement.ControlTypeProperty, t)).ToArray();
            var filter = new AndCondition(new OrCondition(types), new PropertyCondition(AutomationElement.IsOffscreenProperty, false),
                new PropertyCondition(AutomationElement.IsEnabledProperty, true));
            AutomationElementCollection found;
            using (request.Activate()) found = root.FindAll(TreeScope.Descendants, filter);
            bool cut = false;
            foreach (AutomationElement e in found)
            {
                ct.ThrowIfCancellationRequested();
                var c = e.Cached;
                var r = c.BoundingRectangle;
                if (r.IsEmpty || double.IsInfinity(r.Width)) continue;
                var box = new Box((int)r.Left, (int)r.Top, (int)r.Width, (int)r.Height);
                if (c.IsPassword) secret = true;
                if (c.IsPassword || !bounds.ContainsCenter(box)) continue;
                string label = Text.Clean(c.Name, 100);
                var type = c.ControlType;
                if (type == ControlType.Text)
                {
                    string line = Text.Clean(c.Name, 200);
                    if (line.Length == 0 || words.Contains(line) || items.Any(i => i.Label == label)) continue;
                    if (words.Count < WordLimit) words.Add(line); else cut = true;
                    continue;
                }
                bool writable = Is(e, AutomationElement.IsValuePatternAvailableProperty) && !Is(e, ValuePattern.IsReadOnlyProperty);
                if (!Controls.Contains(type) && !c.HasKeyboardFocus &&
                    !(label.Length > 0 && Is(e, AutomationElement.IsInvokePatternAvailableProperty))) continue;
                if (items.Count >= ControlLimit && !c.HasKeyboardFocus) { cut = true; continue; }
                bool text = type == ControlType.Edit || type == ControlType.Document || (type == ControlType.ComboBox && writable);
                string value = text && !labelsOnly ? Contents(e, c.HasKeyboardFocus || type == ControlType.Document) : "";
                if (e.GetCachedPropertyValue(TogglePattern.ToggleStateProperty, true) is ToggleState state) value = state.ToString().ToLowerInvariant();
                string key = "c" + (items.Count + 1);
                map[key] = e;
                // A browser page is a read-only Document. Text goes into the fields inside it.
                bool page = type == ControlType.Document && !writable && Is(e, AutomationElement.IsValuePatternAvailableProperty);
                items.Add(new Item(key, string.Join(".", e.GetCachedPropertyValue(AutomationElement.RuntimeIdProperty) as int[] ?? new int[0]),
                    type.ProgrammaticName.Substring("ControlType.".Length), label, value, box)
                {
                    Focused = c.HasKeyboardFocus, Editable = (text && !page) || (c.HasKeyboardFocus && writable),
                    Selected = Is(e, SelectionItemPattern.IsSelectedProperty)
                });
            }
            return cut;
        }

        static string Lines(string text, int limit) =>
            Text.Clean(text.Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd('\n').Replace("\n", " / "), limit);

        static string Contents(AutomationElement e, bool full)
        {
            try
            {
                if (full && e.TryGetCurrentPattern(TextPattern.Pattern, out var p))
                {
                    string text = ((TextPattern)p).DocumentRange.GetText(1500);
                    if (!string.IsNullOrWhiteSpace(text)) return Lines(text, 1500);
                }
                return Lines(e.GetCachedPropertyValue(ValuePattern.ValueProperty, true) as string ?? "", full ? 1500 : 200);
            }
            catch (Exception ex) when (Transient(ex)) { return ""; }
        }

        static OctusException Stale() => new OctusException("stale", "The control or window changed. Look at the new state.");

        // Bind the step to the same control in the same window that the assistant and the checks saw.
        AutomationElement Element(Scene scene, string key)
        {
            var item = scene.Find(key);
            if (item == null || !elements.TryGetValue(key, out var e)) throw Stale();
            var now = e.Current;
            if (string.Join(".", e.GetRuntimeId()) != item.Id || Text.Clean(now.Name, 100) != item.Label ||
                !now.IsEnabled || now.IsOffscreen || now.IsPassword) throw Stale();
            return e;
        }

        static Box Where(AutomationElement e)
        {
            var r = e.Current.BoundingRectangle;
            if (r.IsEmpty) throw Stale();
            return new Box((int)r.Left, (int)r.Top, (int)r.Width, (int)r.Height);
        }

        static void Front(Scene scene)
        {
            if (Native.GetForegroundWindow() != scene.Window) throw Stale();
        }

        // Anything else, including programs, scripts and shortcuts, is left to the person.
        static readonly HashSet<string> Documents = new(StringComparer.OrdinalIgnoreCase)
        {
            ".txt", ".md", ".csv", ".pdf", ".rtf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".odt", ".ods", ".odp", ".png",
            ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".heic", ".tif", ".tiff", ".mp3", ".wav", ".m4a", ".flac", ".ogg", ".mp4",
            ".mov", ".mkv", ".avi", ".webm", ".zip", ".epub", ".json", ".xml", ".log"
        };

        public Task<OpenKind> KindAsync(Scene scene, Item item, CancellationToken ct) => Limit(() =>
        {
            try
            {
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application"));
                dynamic windows = shell.Windows(), view = null;
                for (int i = 0; i < windows.Count; i++)
                {
                    dynamic w = windows.Item(i);
                    if (w == null || (long)w.HWND != scene.Window.ToInt64()) continue;
                    if (view != null) return OpenKind.Unknown; // several tabs share this window
                    view = w;
                }
                if (view == null) return OpenKind.Unknown;
                dynamic match = null, all = view.Document.Folder.Items();
                int count = Math.Min((int)all.Count, 3000);
                for (int i = 0; i < count; i++)
                {
                    dynamic entry = all.Item(i);
                    if (Text.Clean((string)entry.Name, 100) != item.Label) continue;
                    if (match != null) return OpenKind.Unknown;
                    match = entry;
                }
                if (match == null) return OpenKind.Unknown;
                string extension = Path.GetExtension((string)match.Path).ToLowerInvariant();
                if ((bool)match.IsFolder && extension != ".zip") return OpenKind.Folder;
                return Documents.Contains(extension) ? OpenKind.File : OpenKind.Program;
            }
            catch (Exception e) when (e is COMException || e is ArgumentException || e is Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
            { return OpenKind.Unknown; }
        }, 5000, ct);

        public async Task PerformAsync(AgentStep step, Scene scene, CancellationToken ct)
        {
            try
            {
                switch (step.Action)
                {
                    case "wait":
                        await Task.Delay(1200, ct).ConfigureAwait(false);
                        return;
                    case "look":
                        zoom = step.Area != null && scene.Picture != null ? scene.Picture.ToScreen(step.Area) : (Box?)null;
                        look = true;
                        if (pictures) Remember(scene);
                        return;
                    case "draw":
                        await Draw(step, scene, ct).ConfigureAwait(false);
                        break;
                    case "click_at":
                        await Limit(() => { Press(step, scene, ct); return true; }, 4000, ct).ConfigureAwait(false);
                        if (pictures) Remember(scene);
                        break;
                    case "open_app":
                        await Limit(() => { Apps.Open(step.Text, step.InstalledAppId, ct); return true; }, 15000, ct).ConfigureAwait(false);
                        if (step.InstalledAppId != null) await ConfirmApp(step.Text, scene.Window, ct).ConfigureAwait(false);
                        else await NewWindow(scene, ct).ConfigureAwait(false);
                        return;
                    case "open_url":
                        await Limit(() => { ct.ThrowIfCancellationRequested(); Apps.Browse(step.Text); return true; }, 10000, ct).ConfigureAwait(false);
                        // A browser already in front may open a tab without changing the foreground window.
                        if (step.WebApp == null) await NewWindow(scene, ct).ConfigureAwait(false);
                        return;
                    case "switch_window":
                        var other = scene.Others.First(w => w.Key == step.Target);
                        if (!Native.IsWindow(other.Handle) || !Allowed(other.Handle, out string current) ||
                            current != other.App || Title(other.Handle) != other.Title) throw Stale();
                        if (Native.IsIconic(other.Handle)) ShowWindow(other.Handle, 9);
                        if (!Input.Activate(other.Handle)) throw new OctusException("not_supported", "Windows kept that window in the background.");
                        break;
                    case "click":
                    case "open":
                        await Invoke(step, scene, ct).ConfigureAwait(false);
                        break;
                    case "type":
                        await Write(step, scene, ct).ConfigureAwait(false);
                        break;
                    case "key":
                        await Limit(() => { Front(scene); SameFocus(scene); return true; }, 3000, ct).ConfigureAwait(false);
                        Input.Chord(scene.Window, Keys.Chord(step.Text), ct);
                        break;
                    case "scroll":
                        await Limit(() => { Scroll(step, scene, ct); return true; }, 4000, ct).ConfigureAwait(false);
                        break;
                    default: throw new OctusException("bad_step", "Unknown action.");
                }
            }
            catch (Exception e) when (Transient(e)) { throw Stale(); }
            await Task.Delay(350, ct).ConfigureAwait(false);
        }

        static void Press(AgentStep step, Scene scene, CancellationToken ct)
        {
            PressAt(step, scene, ct);
            if (step.Then == null) return;
            Thread.Sleep(120); // the app has to notice the first click
            PressAt(step with { At = step.Then }, scene, ct);
        }

        static void PressAt(AgentStep step, Scene scene, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Front(scene);
            var p = scene.Picture.ToScreen(step.At[0], step.At[1]);
            var under = AutomationElement.FromPoint(p);
            if (under != null && under.Current.IsPassword) throw new OctusException("no_text_field", "The person must fill in password fields.");
            // The window can change after the picture. A button that needs approval must not slip under an approved position.
            if (AgentSafety.Point(step, scene) != Risk.Destructive && under != null &&
                AgentSafety.Label(Text.Clean(under.Current.Name, 100)) == Risk.Destructive) throw Stale();
            Input.Click(scene.Window, new Box((int)Math.Round(p.X), (int)Math.Round(p.Y), 1, 1), false, ct);
        }

        static readonly ControlType[] NotCanvas =
        {
            ControlType.Button, ControlType.SplitButton, ControlType.MenuItem, ControlType.Hyperlink, ControlType.Edit, ControlType.ListItem,
            ControlType.DataItem, ControlType.TreeItem, ControlType.TabItem, ControlType.CheckBox, ControlType.RadioButton,
            ControlType.ComboBox, ControlType.Slider, ControlType.Spinner, ControlType.ScrollBar, ControlType.Thumb, ControlType.TitleBar
        };

        async Task Draw(AgentStep step, Scene scene, CancellationToken ct)
        {
            var area = AgentSafety.DrawArea(step, scene);
            var feed = step.Strokes;
            string held = null;
            Stroke stroke;
            while (feed.Drawn + feed.Skipped < Drawing.MaxStrokes && (stroke = await feed.NextAsync(ct).ConfigureAwait(false)) != null)
            {
                if (stroke.Pick != null && stroke.Pick != held)
                {
                    if (!AgentSafety.CanPick(scene.Find(stroke.Pick)))
                    { feed.Skipped++; feed.Note = "A pick was not an available colour or tool."; continue; }
                    await Limit(() => { Pick(scene, stroke.Pick, ct); return true; }, 4000, ct).ConfigureAwait(false);
                    held = stroke.Pick;
                    await Task.Delay(60, ct).ConfigureAwait(false);
                }
                var lines = Drawing.Lines(stroke.Path)
                    .Select(line => line.Select(p => scene.Picture.ToScreen(p.X, p.Y)).ToArray())
                    .SelectMany(line => Drawing.Inside(line, area)).ToList();
                if (lines.Count == 0) { feed.Skipped++; feed.Note = "A path was invalid or outside the canvas."; continue; }
                await Task.Run(() =>
                {
                    Front(scene);
                    var under = AutomationElement.FromPoint(lines[0][0]);
                    if (under != null && NotCanvas.Contains(under.Current.ControlType))
                        throw new OctusException("blocked_step", "A control covers the canvas there. Use a smaller area.");
                    foreach (var line in lines) Input.Drag(scene.Window, line, ct);
                }, ct).ConfigureAwait(false);
                feed.Drawn++;
            }
            if (feed.Drawn == 0) throw new OctusException("bad_step", "No stroke could be drawn. " + feed.Note);
        }

        void Pick(Scene scene, string key, CancellationToken ct)
        {
            Front(scene);
            var e = Element(scene, key);
            ct.ThrowIfCancellationRequested();
            if (e.TryGetCurrentPattern(TogglePattern.Pattern, out var t))
            {
                // Pressing a tool that is already on could turn it off.
                if (((TogglePattern)t).Current.ToggleState != ToggleState.On) ((TogglePattern)t).Toggle();
            }
            else if (e.TryGetCurrentPattern(InvokePattern.Pattern, out var press)) ((InvokePattern)press).Invoke();
            else if (e.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var choice)) ((SelectionItemPattern)choice).Select();
            else Input.Click(scene.Window, Where(e), false, ct);
        }

        // A one-step launch has no follow-up model turn to inspect the result. Only bring
        // forward a window belonging to the requested app, never an unrelated new window.
        async Task ConfirmApp(string wanted, IntPtr before, CancellationToken ct)
        {
            bool Matches(string app, string title) => Apps.SameApp(wanted, app) || Apps.SameApp(wanted, title) ||
                Apps.SameApp(wanted, Site(title).Split('|').Last());
            double start = Time.Now, nextCheck = start + 1000;
            while (Time.Now < start + 7000)
            {
                ct.ThrowIfCancellationRequested();
                var front = Native.GetForegroundWindow();
                if (front != IntPtr.Zero && Allowed(front, out string app) && Matches(app, Title(front))) return;
                if (Time.Now >= nextCheck && front == before)
                {
                    nextCheck = Time.Now + 500;
                    var matches = Others(before, int.MaxValue).Where(w => Apps.SameApp(wanted, w.App)).Take(2).ToArray();
                    if (matches.Length == 1 && !Native.IsIconic(matches[0].Handle) && Native.GetForegroundWindow() == before)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (Input.Activate(matches[0].Handle)) return;
                    }
                }
                await Task.Delay(100, ct).ConfigureAwait(false);
            }
            throw new OctusException("unconfirmed", "Asked Windows to open " + Text.Clean(wanted, 80) + ". Check whether it opened.");
        }

        async Task NewWindow(Scene before, CancellationToken ct)
        {
            double start = Time.Now;
            while (Time.Now < start + 7000 && (Native.GetForegroundWindow() == before.Window || Native.GetForegroundWindow() == IntPtr.Zero))
            {
                await Task.Delay(100, ct).ConfigureAwait(false);
                if (Time.Now < start + 1200 || Native.GetForegroundWindow() != before.Window) continue;
                // Windows can open an app behind the current window.
                var fresh = Others(before.Window).Where(w => before.Others.All(o => o.Handle != w.Handle)).ToArray();
                if (fresh.Length == 1 && Input.Activate(fresh[0].Handle)) break;
            }
            await Task.Delay(900, ct).ConfigureAwait(false);
        }

        // The risk of a key depends on the focused control, so it must not have moved since the check.
        static void SameFocus(Scene scene)
        {
            var focus = AutomationElement.FocusedElement;
            if (focus == null) { if (scene.Focus != null) throw Stale(); return; }
            if (focus.Current.IsPassword) throw new OctusException("no_text_field", "A password field is focused. The person must fill it in.");
            if (scene.Focus != null && string.Join(".", focus.GetRuntimeId()) != scene.Focus.Id) throw Stale();
        }

        async Task Invoke(AgentStep step, Scene scene, CancellationToken ct)
        {
            var job = Task.Run(() =>
            {
                Front(scene);
                var e = Element(scene, step.Target);
                var type = e.Current.ControlType;
                bool row = type == ControlType.ListItem || type == ControlType.DataItem || type == ControlType.TreeItem;
                ct.ThrowIfCancellationRequested();
                if (step.Action == "open")
                {
                    if (scene.Explorer && e.TryGetCurrentPattern(InvokePattern.Pattern, out var open)) ((InvokePattern)open).Invoke();
                    else Input.Click(scene.Window, Where(e), true, ct);
                }
                else if (type == ControlType.Edit || type == ControlType.Document) e.SetFocus();
                else if (row && scene.Explorer && e.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var pick)) ((SelectionItemPattern)pick).Select();
                else if (!row && e.TryGetCurrentPattern(InvokePattern.Pattern, out var press)) ((InvokePattern)press).Invoke();
                else if (e.TryGetCurrentPattern(TogglePattern.Pattern, out var toggle)) ((TogglePattern)toggle).Toggle();
                else if (!row && e.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var menu))
                {
                    var control = (ExpandCollapsePattern)menu;
                    if (control.Current.ExpandCollapseState == ExpandCollapseState.Expanded) control.Collapse(); else control.Expand();
                }
                else if (!row && e.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var choice)) ((SelectionItemPattern)choice).Select();
                else Input.Click(scene.Window, Where(e), false, ct);
            }, ct);
            // Invoke can stay blocked while the app shows a dialog. The next read finds that dialog.
            if (await Task.WhenAny(job, Task.Delay(2500, ct)).ConfigureAwait(false) == job) await job.ConfigureAwait(false);
            else Forget(job);
            ct.ThrowIfCancellationRequested();
        }

        async Task Write(AgentStep step, Scene scene, CancellationToken ct)
        {
            bool aimed = !string.IsNullOrEmpty(step.Target);
            string id = aimed ? scene.Find(step.Target)?.Id : scene.Focus?.Id;
            await Limit(() =>
            {
                Front(scene);
                if (!aimed) return true;
                var e = Element(scene, step.Target);
                if (!e.Current.HasKeyboardFocus)
                {
                    if (e.Current.IsKeyboardFocusable) e.SetFocus(); else Input.Click(scene.Window, Where(e), false, ct);
                }
                return true;
            }, 4000, ct).ConfigureAwait(false);
            if (aimed) await Task.Delay(150, ct).ConfigureAwait(false);
            await Limit(() =>
            {
                Front(scene);
                var focus = AutomationElement.FocusedElement;
                if (focus == null || focus.Current.IsPassword) throw new OctusException("no_text_field", "No usable text field is focused.");
                // Focus may land on the editor inside the target, but not somewhere else in the window.
                if (!Inside(focus, id)) throw Stale();
                var type = focus.Current.ControlType;
                if (type != ControlType.Edit && type != ControlType.Document && type != ControlType.ComboBox && type != ControlType.DataItem &&
                    !(focus.TryGetCurrentPattern(ValuePattern.Pattern, out var v) && !((ValuePattern)v).Current.IsReadOnly))
                    throw new OctusException("no_text_field", "The focused control is not a text field. Choose one that is editable.");
                return true;
            }, 4000, ct).ConfigureAwait(false);
            if (step.Replace) Input.Chord(scene.Window, Keys.Chord("ctrl+a"), ct);
            await Input.Type(scene.Window, step.Text, ct).ConfigureAwait(false);
        }

        static bool Inside(AutomationElement e, string id)
        {
            for (int depth = 0; e != null && depth < 12; depth++)
            {
                if (string.Join(".", e.GetRuntimeId()) == id) return true;
                e = TreeWalker.RawViewWalker.GetParent(e);
            }
            return false;
        }

        void Scroll(AgentStep step, Scene scene, CancellationToken ct)
        {
            Front(scene);
            bool down = step.Text == "down" || step.Text == "bottom", far = step.Text == "top" || step.Text == "bottom";
            var e = string.IsNullOrEmpty(step.Target) ? null : Element(scene, step.Target);
            for (int depth = 0; e != null && depth < 12; depth++, e = TreeWalker.ControlViewWalker.GetParent(e))
            {
                if (!e.TryGetCurrentPattern(ScrollPattern.Pattern, out var p) || !((ScrollPattern)p).Current.VerticallyScrollable) continue;
                var scroll = (ScrollPattern)p;
                if (far) scroll.SetScrollPercent(ScrollPattern.NoScroll, down ? 100 : 0);
                else scroll.ScrollVertical(down ? ScrollAmount.LargeIncrement : ScrollAmount.LargeDecrement);
                return;
            }
            Input.Wheel(scene.Window, Native.Bounds(scene.Window), (down ? -1 : 1) * (far ? 60 : 5), ct);
        }
    }
}
