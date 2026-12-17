using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace Octus
{
    internal static class Program
    {
        [STAThread]
        public static int Main()
        {
            using var mutex = new Mutex(true, @"Local\OctusVoiceController", out bool first);
            if (!first) { MessageBox.Show("Octus is already running.", "Octus"); return 0; }
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            if (Native.Elevated(process))
            {
                MessageBox.Show("Octus runs with regular Windows permissions. Start it without administrator access.", "Octus");
                return 1;
            }
            try
            {
                Settings.Initialize();
                View.Init();
                var app = Application.Current;
                var main = new Dashboard();
                app.MainWindow = main.Window;
                app.ShutdownMode = ShutdownMode.OnMainWindowClose;
                return app.Run(main.Window);
            }
            catch (Exception e)
            {
                MessageBox.Show("Octus could not start. " + e.GetType().Name + " (" + e.HResult.ToString("X") + ")", "Octus");
                return 1;
            }
        }
    }

    internal sealed partial class Dashboard
    {
        public Window Window { get; } = View.Load<Window>("Main.xaml");
        readonly FrameworkElement metrics = View.Load<FrameworkElement>("Performance.xaml");
        readonly FrameworkElement connections = View.Load<FrameworkElement>("Connections.xaml");
        readonly Journal journal;
        readonly Trajectories cache;
        readonly Whisper local = new();
        readonly CancellationTokenSource closing = new();
        readonly string optionsFile;
        Window practice;
        Hotkey input;
        Foreground foreground;
        Overlay overlay;
        Glass glass;
        CancellationTokenSource active;
        Microphone mic;
        bool closed, testing;
        double nextWave;
        int sequence;
        static readonly string[] samples = { "Downloads", "Pictures", "Documents", "Music", "Videos", "Work", "Invoices", "Projects",
            "Archive", "Books", "Calendar", "Design", "Expenses", "Family", "Garden", "Holidays", "Ideas", "Journals", "Kitchen",
            "Letters", "Maps", "Notes", "Office", "Plans", "Recipes", "Reports", "School", "Travel", "Weekend", "Winter" };

        public Dashboard(string data = null, bool testing = false)
        {
            this.testing = testing;
            data ??= Settings.Data;
            journal = new Journal(data);
            cache = new Trajectories(data);
            optionsFile = Path.Combine(data, "settings.json");
            Window.Icon = View.Mark();
            Fit(Window);
            Window.At<Image>("Wave").Source = View.Wave();
            Window.At<ContentControl>("Performance").Content = metrics;
            Window.At<ContentControl>("Connections").Content = connections;
            Window.At<Button>("ControlTab").Click += (s, e) => Tab(0);
            Window.At<Button>("MetricsTab").Click += (s, e) => Tab(1);
            Window.At<Button>("ViewMetrics").Click += (s, e) => Tab(1);
            Window.At<Button>("SettingsTab").Click += (s, e) => Tab(2);
            Window.At<Button>("PracticeButton").Click += (s, e) => Practice();
            Window.At<Button>("ListenButton").Click += (s, e) => Toggle();
            foreach (string action in new[] { "ExampleSelect", "ExampleScroll", "ExampleSearch" })
            {
                Window.At<Button>(action).Click += (s, e) => Practice(((Button)s).Tag as string);
            }
            metrics.At<RadioButton>("LiveOnly").Checked += (s, e) => RefreshMetrics();
            metrics.At<RadioButton>("AllRuns").Checked += (s, e) => RefreshMetrics();
            metrics.At<Button>("OpenLogs").Click += (s, e) =>
            {
                try
                {
                    Directory.CreateDirectory(Settings.Data);
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Settings.Data) { UseShellExecute = true });
                }
                catch (Exception) { Footer("Couldn’t open the local metrics folder."); }
            };
            Configure();
            Tab(0);
            Window.SourceInitialized += (s, e) =>
            {
                if (closed || testing) return;
                if (NeedsKeys) { Tab(2); Footer("Welcome. Add your keys and choose an assistant to finish setup."); }
                if (Option("OpenRequests")) Apps.Warm();
                overlay = new Overlay();
                glass = new Glass();
                input = new Hotkey(Window);
                input.Down += Voice;
                input.Up += () => mic?.Release();
                input.Interrupt += escape =>
                {
                    if (escape) glass.Clear(true);
                    if (escape || agent?.Shared != true) Cancel();
                };
                input.Pointer += pressed =>
                {
                    if (overlay.Settling) return;
                    if (pressed)
                    {
                        var at = System.Windows.Forms.Cursor.Position;
                        bool hit = glass.Hit(at.X, at.Y);
                        if (hit && active == null) glass.Clear(false);
                        if (hit) agent?.Tap();
                    }
                    if (agent?.Shared == true || (!pressed && agent?.Choosing == true)) return;
                    if (overlay.WaitingForClick && (!pressed || overlay.PointerOverButtons)) return;
                    Cancel();
                };
                input.Pause += Pause;
                Microsoft.Win32.SystemEvents.SessionSwitch += Locked;
            };
            Window.Closing += (s, e) =>
            {
                if (closed) return;
                closed = true;
                Microsoft.Win32.SystemEvents.SessionSwitch -= Locked;
                StopEar();
                Cancel();
                closing.Cancel();
                input?.Dispose();
                foreground?.Dispose();
                overlay?.Dispose();
                glass?.Dispose();
                local.Dispose();
            };
        }

        static void Fit(Window w)
        {
            double ratio = Math.Min(1, Math.Min((SystemParameters.WorkArea.Width - 16) / w.MinWidth,
                (SystemParameters.WorkArea.Height - 16) / w.MinHeight));
            if (ratio > 0 && ratio < 1)
            {
                ((FrameworkElement)w.Content).LayoutTransform = new ScaleTransform(ratio, ratio);
                w.MinWidth *= ratio;
                w.MinHeight *= ratio;
            }
            w.Width = Math.Min(w.Width, Math.Max(w.MinWidth, SystemParameters.WorkArea.Width - 16));
            w.Height = Math.Min(w.Height, Math.Max(w.MinHeight, SystemParameters.WorkArea.Height - 16));
        }

        internal void Tab(int index)
        {
            string[] tabs = { "ControlTab", "MetricsTab", "SettingsTab" };
            string[] bodies = { "Control", "Performance", "Connections" };
            for (int i = 0; i < tabs.Length; i++)
            {
                var button = Window.At<Button>(tabs[i]);
                button.Background = i == index ? View.Brush("Frost") : Brushes.Transparent;
                button.Foreground = View.Brush(i == index ? "Accent" : "Ink");
                Window.At<FrameworkElement>(bodies[i]).Visibility = i == index ? Visibility.Visible : Visibility.Collapsed;
            }
            if (index == 1) RefreshMetrics();
            if (index == 2) CheckKeys();
        }

        internal Window Practice(string words = null)
        {
            if (practice == null)
            {
                var win = practice = View.Load<Window>("Practice.xaml");
                win.Icon = Window.Icon;
                if (Window.IsVisible) win.Owner = Window;
                Fit(win);
                var files = win.At<ListBox>("Files");
                files.ItemsSource = samples;
                var search = win.At<TextBox>("Search");
                search.TextChanged += (s, e) =>
                {
                    win.At<TextBlock>("SearchPrompt").Visibility = search.Text == "" ? Visibility.Visible : Visibility.Collapsed;
                    files.ItemsSource = samples.Where(x => x.IndexOf(search.Text, StringComparison.OrdinalIgnoreCase) >= 0).ToArray();
                };
                win.At<Button>("RunText").Click += (s, e) => Typed();
                win.Closed += (s, e) => { Cancel(); practice = null; };
                if (!testing) win.Show();
            }
            if (!testing)
            {
                if (practice.WindowState == WindowState.Minimized) practice.WindowState = WindowState.Normal;
                practice.Activate();
            }
            if (!string.IsNullOrWhiteSpace(words) && active == null)
            {
                practice.At<TextBox>("Search").Clear();
                practice.At<TextBox>("Phrase").Text = words;
                var files = practice.At<ListBox>("Files");
                files.SelectedIndex = -1;
                files.ScrollIntoView(samples[0]);
                if (!testing) practice.Dispatcher.BeginInvoke(new Action(Typed), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }
            return practice;
        }

        void Footer(string text) => Window.Label("Footer", text);
        void Hint(string text) => Window.Label("MainHint", text);
        void Cancel()
        {
            if (active != null) { waiting.Clear(); glass?.Clear(true); } // the person took over
            active?.Cancel();
            mic?.Release();
        }

        // Never leave the microphone open on a locked PC.
        void Locked(object sender, Microsoft.Win32.SessionSwitchEventArgs e)
        {
            if (e.Reason == Microsoft.Win32.SessionSwitchReason.SessionLock)
                Window.Dispatcher.BeginInvoke(new Action(() => { if (!closed && input?.Enabled == true) Pause(); }));
        }

        void Pause()
        {
            StopEar();
            waiting.Clear();
            Cancel();
            input?.Disable();
            foreground?.Dispose();
            foreground = null;
            overlay?.Hide();
            glass?.Clear(true);
            Idle();
        }

        void Idle()
        {
            bool ready = input?.Enabled ?? false;
            bool free = HandsFree, on = ear != null;
            Window.Label("MainTitle", !ready ? "Voice control is off" : !free ? "Hold F8 to speak" : on ? "Listening. Just speak." : "Listening is paused");
            Window.Label("ListenText", free ? (ready ? "Stop listening" : "Start listening") : ready ? "Pause F8" : "Enable F8");
            Window.Label("StateText", !ready || (free && !on) ? "Microphone off" : free ? "Microphone on" : "F8 enabled");
            Window.At<System.Windows.Shapes.Ellipse>("StateDot").Fill = ready ? View.Brush("Accent") : View.Color("#A8978D");
            Window.At<Image>("Wave").Source = View.Wave();
            if (free)
            {
                Hint(!ready ? "Start listening, then speak normally. A pause ends your request." :
                    on ? "A pause ends your request. Press F8 to mute." : "Press F8 to listen again.");
                return;
            }
            Hint(!ready ? "Enable F8, then hold it while you speak." : Option("OpenRequests")
                ? "Say what you want done, in any app. Release F8 when done."
                : "Focus File Explorer or open practice. Release F8 when done.");
        }

        void Toggle()
        {
            if (input == null) return;
            if (input.Enabled) { Pause(); return; }
            if ((Settings.Key("openrouter").Length == 0 && !Option("OpenRequests")) || (!UseWhisper && Settings.Key("soniox").Length == 0))
            { Tab(2); Footer("A provider key is missing. Check the connections above."); return; }
            if (!input.Enable()) { Hint("F8 is unavailable. Close the other shortcut and enable it again."); return; }
            if (Option("OpenRequests")) Apps.Warm();
            foreground = new Foreground(Recognize, Cancel);
            if (HandsFree) StartEar();
            Idle();
            if (UseWhisper) WarmLocal();
        }

        TargetKind? Recognize(IntPtr hwnd)
        {
            if (practice != null && hwnd == new WindowInteropHelper(practice).Handle) return TargetKind.Practice;
            return Native.IsExplorer(hwnd) ? TargetKind.Explorer : null;
        }
    }
}
