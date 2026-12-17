using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;

namespace Octus
{
    internal sealed partial class UiaPlatform
    {
        sealed record Pending(double At, double Returned, Func<bool> Satisfied, Task<double> First);
        readonly Dictionary<string, string> folders = new();
        object browser;

        // An Explorer window can contain multiple tabs. Refuse COM routes unless its
        // handle maps to exactly one shell view. No transcript is ever used as a path.
        object SingleView()
        {
            var type = Type.GetTypeFromProgID("Shell.Application");
            if (type == null) return null;
            dynamic shell = Activator.CreateInstance(type);
            dynamic windows = shell.Windows();
            object match = null;
            for (int i = 0; i < windows.Count; i++)
            {
                dynamic view = windows.Item(i);
                if (view == null || (long)view.HWND != hwnd.ToInt64()) continue;
                if (match != null) return null;
                match = view;
            }
            return match;
        }

        [DllImport("shell32.dll")]
        static extern int SHGetKnownFolderPath(ref Guid folderId, uint flags, IntPtr token, out IntPtr path);

        static string Downloads()
        {
            var id = new Guid("374DE290-123F-4565-9164-39C4925E467B");
            if (SHGetKnownFolderPath(ref id, 0x4000, IntPtr.Zero, out IntPtr path) != 0) return "";
            try { return Marshal.PtrToStringUni(path); }
            finally { Marshal.FreeCoTaskMem(path); }
        }

        void AddRoutes(List<Node> nodes, Box bounds, CancellationToken ct)
        {
            if (Kind != TargetKind.Explorer) return;
            folders.Clear();
            browser = null;
            locationAtRead = null;
            foreach (Op op in new[] { Op.FocusSearch, Op.FocusAddress, Op.NewFolder })
            {
                if (nodes.Any(n => n.Operations.Contains(op))) continue;
                nodes.Add(new Node("shortcut." + op, "ExplorerShortcut",
                    op == Op.FocusSearch ? "Search" : op == Op.FocusAddress ? "Address" : "New folder", "", bounds, new[] { op }));
            }
            try
            {
                browser = SingleView();
                if (browser == null) return;
                locationAtRead = Location(browser);
                var allowed = new[]
                {
                    ("Downloads", Downloads()),
                    ("Documents", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)),
                    ("Pictures", Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)),
                    ("Desktop", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)),
                    ("Music", Environment.GetFolderPath(Environment.SpecialFolder.MyMusic)),
                    ("Videos", Environment.GetFolderPath(Environment.SpecialFolder.MyVideos))
                };
                foreach (var pair in allowed)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!SafeDirectory(pair.Item2)) continue;
                    var id = "known." + pair.Item1;
                    folders.Add(id, pair.Item2);
                    nodes.Add(new Node(id, "KnownFolder", pair.Item1, "", bounds, new[] { Op.Navigate }) { IsScript = true });
                }
            }
            catch (Exception e) when (e is COMException || e is Microsoft.CSharp.RuntimeBinder.RuntimeBinderException ||
                e is UnauthorizedAccessException || e is IOException)
            { /* UIA remains available when Shell automation is not. */ }
        }

        internal static bool SafeDirectory(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || path.Length < 3 || path[1] != ':' || path[2] != '\\' ||
                !char.IsLetter(path[0])) return false;
            return new DriveInfo(path.Substring(0, 3)).DriveType == DriveType.Fixed && Directory.Exists(path);
        }

        static string Location(object view)
        {
            string url = ((dynamic)view).LocationURL;
            return Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.IsFile ? uri.LocalPath.TrimEnd('\\') : "";
        }

        static OctusException Stale() => new OctusException("stale", "The target changed. No action was sent.");
        static OctusException Already() => new OctusException("already", "Already there. No action needed.");

        Pending Dispatch(Candidate c, Action<double> dispatched, CancellationToken ct)
        {
#if OCTUS_TESTS
            if (fixtureCheck != null && c.Operation != Op.Select && !Speculation.IsScroll(c.Operation)) throw Stale();
#endif
            // Bind the choice to the object originally supplied to the scorer.
            if (cached == null || !cached.Nodes.Any(n => ReferenceEquals(n, c.Target)) ||
                !c.Target.Operations.Contains(c.Operation)) throw Stale();
            if (browser != null && !string.Equals(locationAtRead, Location(browser), StringComparison.OrdinalIgnoreCase))
                throw Stale();
            Action send;
            Func<bool> check;
            if (c.Operation == Op.Navigate && Kind == TargetKind.Explorer && c.Target.IsScript)
            {
                if (!folders.TryGetValue(c.Target.Id, out string folder) || !SafeDirectory(folder) || SingleView() == null)
                    throw Stale();
                object view = browser;
                if ((long)((dynamic)view).HWND != hwnd.ToInt64()) throw Stale();
                check = () => string.Equals(Location(view), folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
                if (check()) throw Already();
                send = () => ((dynamic)view).Navigate2(folder, 0);
            }
            else if (Kind == TargetKind.Explorer && c.Target.Id == "shortcut." + c.Operation)
            {
                bool newFolder = c.Operation == Op.NewFolder;
                if (newFolder) CheckFolder();
                send = () => Native.Shortcut(hwnd, c.Operation);
                check = () =>
                {
                    var focused = AutomationElement.FocusedElement;
                    return focused != null && focused.Current.ProcessId == pid &&
                        focused.Current.ControlType == ControlType.Edit && !focused.Current.IsPassword;
                };
            }
            else
            {
                if (!targets.TryGetValue(c.Target.Id, out var e)) throw Stale();
                var info = e.Current;
                if (info.IsOffscreen || !info.IsEnabled || info.IsPassword ||
                    !Native.Bounds(hwnd).ContainsCenter(Bounds(info.BoundingRectangle)) ||
                    string.Join(".", e.GetRuntimeId()) != c.Target.Id) throw Stale();
                switch (c.Operation)
                {
                    case Op.Select:
                        if (Text.Clean(info.Name) != c.Target.Label) throw Stale();
                        var selection = (SelectionItemPattern)e.GetCurrentPattern(SelectionItemPattern.Pattern);
                        if (selection.Current.IsSelected) throw Already();
                        send = selection.Select;
                        check = () => selection.Current.IsSelected && Text.Clean(e.Current.Name) == c.Target.Label;
                        break;
                    case Op.FocusSearch:
                    case Op.FocusAddress:
                        if (!info.IsKeyboardFocusable || info.ControlType != ControlType.Edit) throw Stale();
                        if (info.HasKeyboardFocus) throw Already();
                        send = e.SetFocus;
                        check = () => e.Current.HasKeyboardFocus;
                        break;
                    case Op.Search:
                        if (info.ControlType != ControlType.Edit || string.IsNullOrWhiteSpace(c.Input) ||
                            !IsSearch(info.AutomationId, info.Name)) throw Stale();
                        var value = (ValuePattern)e.GetCurrentPattern(ValuePattern.Pattern);
                        if (value.Current.IsReadOnly) throw Stale();
                        if (value.Current.Value == c.Input) throw Already();
                        send = () => value.SetValue(c.Input);
                        check = () => value.Current.Value == c.Input;
                        break;
                    case Op.ScrollDown:
                    case Op.ScrollUp:
                    case Op.ScrollTop:
                    case Op.ScrollBottom:
                        var scroll = (ScrollPattern)e.GetCurrentPattern(ScrollPattern.Pattern);
                        double before = scroll.Current.VerticalScrollPercent;
                        bool down = c.Operation == Op.ScrollDown || c.Operation == Op.ScrollBottom;
                        if (before < 0 || (down && before >= 100) || (!down && before == 0)) throw Already();
                        send = () =>
                        {
                            if (c.Operation == Op.ScrollTop || c.Operation == Op.ScrollBottom)
                                scroll.SetScrollPercent(ScrollPattern.NoScroll, down ? 100 : 0);
                            else scroll.Scroll(ScrollAmount.NoAmount, down ? ScrollAmount.LargeIncrement : ScrollAmount.LargeDecrement);
                        };
                        check = () =>
                        {
                            var current = scroll.Current.VerticalScrollPercent;
                            if (current < 0) return false;
                            if (c.Operation == Op.ScrollBottom) return current >= 99.9;
                            if (c.Operation == Op.ScrollTop) return current <= 0.1;
                            return down ? current > before : current < before;
                        };
                        break;
                    case Op.Back:
                    case Op.Forward:
                    case Op.Up:
                    case Op.Refresh:
                    case Op.NewFolder:
                    case Op.DeleteSelected:
                        if (Kind != TargetKind.Explorer || info.ControlType != ControlType.Button ||
                            NavigationButton(info.Name) != c.Operation) throw Stale();
                        var invoke = (InvokePattern)e.GetCurrentPattern(InvokePattern.Pattern);
                        var startTitle = root.Current.Name;
                        if (c.Operation == Op.NewFolder || c.Operation == Op.DeleteSelected)
                            CheckFolder();
                        if (c.Operation == Op.DeleteSelected) CheckSingleSelection();
                        send = invoke.Invoke;
                        check = () => c.Operation switch
                        {
                            Op.DeleteSelected => !PreviousSelectionStillPresent(),
                            Op.NewFolder => AutomationElement.FocusedElement?.Current.ControlType == ControlType.Edit,
                            Op.Refresh => true,
                            _ => startTitle != root.Current.Name
                        };
                        break;
                    default: throw Stale();
                }
            }
            Guard();
            ct.ThrowIfCancellationRequested();
            Task<double> first;
            lock (pulseLock) first = pulse.Task;
            var at = Time.Now;
            dispatched(at);
            send();
            cached = null;
            return new Pending(at, Time.Now, check, first);
        }

        static bool IsSearch(string id, string name)
        {
            var hint = Text.Fold(id + " " + name);
            return hint.Contains("search") || hint.Contains("buscar") || hint.Contains("busqueda");
        }

        void CheckFolder()
        {
            if (browser == null || SingleView() == null || !SafeDirectory(Location(browser)) ||
                !string.Equals(locationAtRead, Location(browser), StringComparison.OrdinalIgnoreCase) ||
                Native.ModifierDown()) throw Stale();
        }

        string locationAtRead, selectedPath;
        void CheckSingleSelection()
        {
            var selected = cached.Nodes.Where(n => n.Selected && n.Operations.Contains(Op.Select)).ToArray();
            if (selected.Length != 1 || !targets.TryGetValue(selected[0].Id, out var row)) throw Stale();
            var selection = (SelectionItemPattern)row.GetCurrentPattern(SelectionItemPattern.Pattern);
            if (!selection.Current.IsSelected || row.Current.IsOffscreen || Text.Clean(row.Current.Name) != selected[0].Label)
                throw Stale();
            dynamic items = ((dynamic)browser).Document.SelectedItems();
            if (items.Count != 1 || !(bool)items.Item(0).IsFileSystem ||
                (string)items.Item(0).Name != selected[0].Label) throw Stale();
            selectedPath = (string)items.Item(0).Path;
            if (!string.Equals(Path.GetDirectoryName(selectedPath), locationAtRead, StringComparison.OrdinalIgnoreCase) ||
                (!File.Exists(selectedPath) && !Directory.Exists(selectedPath))) throw Stale();
        }

        bool PreviousSelectionStillPresent() => File.Exists(selectedPath) || Directory.Exists(selectedPath);

        public Task<Func<CancellationToken, Task<bool>>> SaveStateAsync(Candidate c, CancellationToken ct) =>
            OnWorker<Func<CancellationToken, Task<bool>>>(() =>
            {
                if (!targets.TryGetValue(c.Target.Id, out var e)) return null;
                if (c.Operation == Op.Select)
                {
                    var pick = (SelectionItemPattern)e.GetCurrentPattern(SelectionItemPattern.Pattern);
                    var parent = pick.Current.SelectionContainer;
                    if (parent == null || pick.Current.IsSelected ||
                        !parent.TryGetCurrentPattern(SelectionPattern.Pattern, out var control)) return null;
                    var list = (SelectionPattern)control;
                    var existing = list.Current.GetSelection();
                    if (existing.Length > 1 || (existing.Length == 0 && list.Current.IsSelectionRequired)) return null;
                    AutomationElement old = existing.FirstOrDefault();
                    if (old != null && (!old.Current.IsEnabled || old.Current.IsOffscreen || old.Current.IsPassword)) return null;
                    string label = old?.Current.Name;
                    return token => OnWorker(() =>
                    {
                        if (!pick.Current.IsSelected || list.Current.GetSelection().Length != 1 ||
                            Text.Clean(e.Current.Name) != c.Target.Label ||
                            (browser != null && locationAtRead != Location(browser))) return false;
                        token.ThrowIfCancellationRequested();
                        Guard();
                        if (old != null)
                        {
                            if (old.Current.Name != label || old.Current.IsOffscreen || !old.Current.IsEnabled) return false;
                            var prior = (SelectionItemPattern)old.GetCurrentPattern(SelectionItemPattern.Pattern);
                            prior.Select();
                            cached = null;
                            return prior.Current.IsSelected;
                        }
                        pick.RemoveFromSelection();
                        cached = null;
                        return list.Current.GetSelection().Length == 0;
                    }, token);
                }
                if (!Speculation.IsScroll(c.Operation)) return null;
                var scroll = (ScrollPattern)e.GetCurrentPattern(ScrollPattern.Pattern);
                double original = scroll.Current.VerticalScrollPercent;
                if (original < 0) return null;
                return token => OnWorker(() =>
                {
                    if (e.Current.IsOffscreen || !e.Current.IsEnabled || string.Join(".", e.GetRuntimeId()) != c.Target.Id) return false;
                    Guard();
                    token.ThrowIfCancellationRequested();
                    scroll.SetScrollPercent(ScrollPattern.NoScroll, original);
                    cached = null;
                    return Math.Abs(scroll.Current.VerticalScrollPercent - original) < 0.5;
                }, token);
            }, ct);

        public async Task<Receipt> PerformAsync(Candidate c, Action<double> dispatched, CancellationToken ct)
        {
            var job = await OnWorker(() => Dispatch(c, dispatched, ct), ct).ConfigureAwait(false);
            double deadline = job.Returned + 1200;
            var next = job.First;
            while (Time.Now < deadline)
            {
                int wait = Math.Max(1, (int)(deadline - Time.Now));
                var timeout = Task.Delay(wait, ct);
                if (await Task.WhenAny(next, timeout).ConfigureAwait(false) == timeout) break;
                double observed = await next.ConfigureAwait(false);
                lock (pulseLock) next = pulse.Task;
                if (observed >= job.At && await OnWorker(job.Satisfied, ct).ConfigureAwait(false))
                    return new Receipt(job.At, job.Returned, observed, true);
            }
            ct.ThrowIfCancellationRequested();
            return new Receipt(job.At, job.Returned, null, false);
        }
    }
}
