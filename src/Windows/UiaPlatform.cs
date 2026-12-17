using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;

namespace Octus
{
    // UIA subscriptions and calls belong to one MTA, never the WPF dispatcher.
    internal sealed partial class UiaPlatform : IPlatform, IReversible
    {
        readonly IntPtr hwnd;
        readonly int pid;
        readonly bool ownTestWindow;
#if OCTUS_TESTS
        readonly Func<bool> fixtureCheck;
#endif
        readonly BlockingCollection<Action> jobs = new();
        readonly Dictionary<string, AutomationElement> targets = new();
        AutomationElement root;
        Tree cached;
        long revision;
        readonly object pulseLock = new();
        TaskCompletionSource<double> pulse = Signal();
        int disposed;

        public TargetKind Kind { get; }
        public event Action<long> Changed;

        static TaskCompletionSource<double> Signal() =>
            new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);

        public UiaPlatform(IntPtr window, TargetKind kind, bool backgroundTest = false
#if OCTUS_TESTS
            , Func<bool> fixtureCheck = null
#endif
            )
        {
            hwnd = window;
            Kind = kind;
            Native.GetWindowThreadProcessId(hwnd, out pid);
            if (kind == TargetKind.Practice)
            {
                using var current = System.Diagnostics.Process.GetCurrentProcess();
                if (pid != current.Id) throw Native.LostFocus();
                ownTestWindow = backgroundTest;
            }
            else if (!Native.IsExplorer(window)) throw Native.LostFocus();
#if OCTUS_TESTS
            this.fixtureCheck = fixtureCheck;
#endif
            Guard();
            var thread = new Thread(Work) { IsBackground = true, Name = "Octus UI Automation" };
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
        }

        void Guard()
        {
            Native.GetWindowThreadProcessId(hwnd, out int now);
            bool allowed = ownTestWindow || Native.GetForegroundWindow() == hwnd;
#if OCTUS_TESTS
            if (fixtureCheck != null) allowed = fixtureCheck();
#endif
            if (disposed != 0 || now != pid || !Native.IsWindowVisible(hwnd) || Native.IsIconic(hwnd) ||
                !allowed)
                throw Native.LostFocus();
        }

        void Work()
        {
            try { foreach (var job in jobs.GetConsumingEnumerable()) job(); }
            finally
            {
                if (root != null)
                {
                    try { Automation.RemoveStructureChangedEventHandler(root, OnStructure); } catch (Exception) { }
                    try { Automation.RemoveAutomationPropertyChangedEventHandler(root, OnProperty); } catch (Exception) { }
                    try { Automation.RemoveAutomationEventHandler(SelectionItemPattern.ElementSelectedEvent, root, OnAction); } catch (Exception) { }
                    try { Automation.RemoveAutomationEventHandler(InvokePattern.InvokedEvent, root, OnAction); } catch (Exception) { }
                }
                targets.Clear();
                jobs.Dispose();
            }
        }

        Task<T> OnWorker<T>(Func<T> action, CancellationToken ct)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var registration = ct.Register(() => tcs.TrySetCanceled());
            try
            {
                jobs.Add(() =>
                {
                    try
                    {
                        ct.ThrowIfCancellationRequested();
                        Guard();
                        tcs.TrySetResult(action());
                    }
                    catch (OperationCanceledException) { tcs.TrySetCanceled(); }
                    catch (Exception e) when (e is ElementNotAvailableException || e is COMException ||
                                               e is ElementNotEnabledException || e is InvalidOperationException)
                    { tcs.TrySetException(new OctusException("ui_changed", "That control changed or is unavailable. Try again.")); }
                    catch (Exception e) { tcs.TrySetException(e); }
                    finally { registration.Dispose(); }
                });
            }
            catch (InvalidOperationException) { registration.Dispose(); throw Native.LostFocus(); }
            return tcs.Task;
        }

        void OnStructure(object sender, StructureChangedEventArgs args) => Invalidate();
        void OnProperty(object sender, AutomationPropertyChangedEventArgs args) => Invalidate();
        void OnAction(object sender, AutomationEventArgs args) => Invalidate();

        void Invalidate()
        {
            long value = Interlocked.Increment(ref revision);
            lock (pulseLock)
            {
                var old = pulse;
                pulse = Signal();
                old.TrySetResult(Time.Now);
            }
            Changed?.Invoke(value);
        }

        void Subscribe()
        {
            if (root != null) return;
            root = AutomationElement.FromHandle(hwnd);
            if (root == null) throw Native.LostFocus();
            Automation.AddStructureChangedEventHandler(root, TreeScope.Subtree, OnStructure);
            Automation.AddAutomationPropertyChangedEventHandler(root, TreeScope.Subtree, OnProperty,
                AutomationElement.HasKeyboardFocusProperty, AutomationElement.NameProperty,
                AutomationElement.IsEnabledProperty, AutomationElement.IsOffscreenProperty,
                SelectionItemPattern.IsSelectedProperty, ScrollPattern.VerticalScrollPercentProperty,
                ValuePattern.ValueProperty, RangeValuePattern.ValueProperty);
            Automation.AddAutomationEventHandler(SelectionItemPattern.ElementSelectedEvent, root, TreeScope.Subtree, OnAction);
            Automation.AddAutomationEventHandler(InvokePattern.InvokedEvent, root, TreeScope.Subtree, OnAction);
        }

        public Task<Tree> GetTreeAsync(CancellationToken ct) => OnWorker(() =>
        {
            var begin = Time.Now;
            Subscribe();
            var subscribed = Time.Now;
            var current = Interlocked.Read(ref revision);
            if (cached != null && cached.Revision == current) return cached;
            var bounds = Native.Bounds(hwnd);
            var nodes = new List<Node>();
            targets.Clear();
            foreach (var item in ReadControls(root, bounds, ct))
            {
                var node = item.node;
                nodes.Add(node);
                targets[node.Id] = item.element;
            }
            var read = Time.Now;
            AddRoutes(nodes, bounds, ct);
            var routes = Time.Now;
            Guard();
            string label = Text.Clean(root.Current.Name);
            System.Diagnostics.Debug.WriteLine($"UIA ms: subscribe {subscribed - begin:F0}, read {read - subscribed:F0}, routes {routes - read:F0}, verify {Time.Now - routes:F0}");
#if OCTUS_TESTS
            if (fixtureCheck != null) Console.WriteLine($"UIA ms: subscribe {subscribed - begin:F0}, read {read - subscribed:F0}, routes {routes - read:F0}, verify {Time.Now - routes:F0}");
#endif
            if (label.Contains("\\")) label = label.Split('\\').Last();
            return cached = new Tree(Kind, bounds, nodes.ToArray(), current) { Location = label };
        }, ct);

        static Box Bounds(System.Windows.Rect rect) => rect.IsEmpty
            ? default : new Box((int)rect.Left, (int)rect.Top, (int)rect.Width, (int)rect.Height);

        static readonly AutomationProperty[] Properties =
        {
            AutomationElement.ControlTypeProperty, AutomationElement.NameProperty, AutomationElement.AutomationIdProperty,
            AutomationElement.BoundingRectangleProperty, AutomationElement.IsEnabledProperty,
            AutomationElement.IsOffscreenProperty, AutomationElement.IsPasswordProperty,
            AutomationElement.IsKeyboardFocusableProperty, AutomationElement.HasKeyboardFocusProperty,
            AutomationElement.IsSelectionItemPatternAvailableProperty, AutomationElement.IsInvokePatternAvailableProperty,
            AutomationElement.IsScrollPatternAvailableProperty, AutomationElement.IsValuePatternAvailableProperty,
            ScrollPattern.VerticallyScrollableProperty,
            ScrollPattern.VerticalScrollPercentProperty, SelectionItemPattern.IsSelectedProperty
        };

        static readonly ControlType[] Types =
        {
            ControlType.List, ControlType.ListItem, ControlType.DataGrid, ControlType.DataItem,
            ControlType.Edit, ControlType.Button, ControlType.Pane, ControlType.Tree,
            ControlType.TreeItem, ControlType.Custom, ControlType.Document
        };

        static bool Cached(AutomationElement e, AutomationProperty p) => e.GetCachedPropertyValue(p, true) is true;
        static bool Current(AutomationElement e, AutomationProperty p) => e.GetCurrentPropertyValue(p, true) is true;

        IEnumerable<(Node node, AutomationElement element)> ReadControls(AutomationElement window, Box bounds, CancellationToken ct)
        {
            var request = new CacheRequest { TreeScope = TreeScope.Element };
            foreach (var property in Properties) request.Add(property);
            var types = new OrCondition(Types.Select(t => (Condition)new PropertyCondition(AutomationElement.ControlTypeProperty, t)).ToArray());
            var filter = new AndCondition(types, new PropertyCondition(AutomationElement.IsOffscreenProperty, false),
                new PropertyCondition(AutomationElement.IsEnabledProperty, true),
                new PropertyCondition(AutomationElement.IsPasswordProperty, false));
            AutomationElementCollection elements;
            using (request.Activate()) elements = window.FindAll(TreeScope.Descendants, filter);
            int count = 0;
            foreach (AutomationElement e in elements)
            {
                ct.ThrowIfCancellationRequested();
                var c = e.Cached;
                Box rect = Bounds(c.BoundingRectangle);
                if (!bounds.ContainsCenter(rect) || !c.IsEnabled || c.IsOffscreen || c.IsPassword) continue;
                var ops = new List<Op>();
                string name = Text.Clean(c.Name), value = "";
                ControlType type = c.ControlType;
                if ((type == ControlType.ListItem || type == ControlType.DataItem) && name.Length > 0 &&
                    Cached(e, AutomationElement.IsSelectionItemPatternAvailableProperty))
                    ops.Add(Op.Select);

                if (Cached(e, AutomationElement.IsScrollPatternAvailableProperty) &&
                    Cached(e, ScrollPattern.VerticallyScrollableProperty) && type != ControlType.Tree)
                {
                    if (name.Length == 0) name = "Files";
                    ops.AddRange(new[] { Op.ScrollDown, Op.ScrollUp, Op.ScrollTop, Op.ScrollBottom });
                    if (e.GetCachedPropertyValue(ScrollPattern.VerticalScrollPercentProperty, true) is double percent)
                        value = Math.Round(percent).ToString(System.Globalization.CultureInfo.InvariantCulture) + "%";
                }
                if (type == ControlType.Edit && c.IsKeyboardFocusable)
                {
                    string hint = Text.Fold(c.AutomationId + " " + name);
                    if (IsSearch(c.AutomationId, name))
                    {
                        ops.Add(Op.FocusSearch);
                        if (Cached(e, AutomationElement.IsValuePatternAvailableProperty)) ops.Add(Op.Search);
                        name = "Search";
                    }
                    else if (hint.Contains("address") || hint.Contains("direccion"))
                    { ops.Add(Op.FocusAddress); name = "Address"; }
                    value = c.HasKeyboardFocus ? "focused" : "";
                    if (ops.Contains(Op.Search) && Current(e, AutomationElement.IsValuePatternAvailableProperty))
                    {
                        var query = Text.Clean(e.GetCurrentPropertyValue(ValuePattern.ValueProperty, true) as string, 150);
                        if (!string.IsNullOrEmpty(query)) value = query;
                    }
                }
                if (Kind == TargetKind.Explorer && type == ControlType.Button &&
                    Cached(e, AutomationElement.IsInvokePatternAvailableProperty))
                {
                    var operation = NavigationButton(name);
                    if (operation.HasValue) ops.Add(operation.Value);
                }
                if (ops.Count == 0) continue;
                string id = string.Join(".", e.GetRuntimeId());
                yield return (new Node(id, type.ProgrammaticName.Substring("ControlType.".Length), name,
                    value, rect, ops.ToArray()) { Selected = Cached(e, SelectionItemPattern.IsSelectedProperty) }, e);
                if (++count >= 500) break;
            }
        }

        static Op? NavigationButton(string label)
        {
            string name = Text.Fold(label.Split('(')[0]);
            return name switch
            {
                "back" or "atras" => Op.Back, "forward" or "adelante" => Op.Forward,
                "up" or "subir" or "arriba" or "subir un nivel" => Op.Up,
                "refresh" or "actualizar" => Op.Refresh,
                "delete" or "eliminar" => Op.DeleteSelected,
                "new folder" or "nueva carpeta" or "carpeta nueva" => Op.NewFolder, _ => null
            };
        }

        public Task<byte[]> CaptureWindowAsync(CancellationToken ct) =>
            OnWorker(() => Native.Capture(hwnd, ct), ct);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0) jobs.CompleteAdding();
        }
    }
}
