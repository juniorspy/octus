using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Octus
{
    internal sealed partial class Dashboard
    {
        static readonly string[] fields = { "Speculate", "Ocr", "Planning", "Remember", "OpenRequests", "HandsFree", "Continuous", "Pictures", "SkipPrompts", "ClaudeKey" };
        volatile bool skipPrompts; // read from the task thread, so turning it off works during a task
        internal CheckBox Setting(string name) => connections.At<CheckBox>(name);
        bool UseWhisper => connections.At<RadioButton>("LocalSpeech").IsChecked == true;
        internal AssistantProvider Assistant => connections.At<RadioButton>("Codex").IsChecked == true
            ? AssistantProvider.Codex : AssistantProvider.Claude;
        CancellationTokenSource accountCheck;
        bool Option(string name) => connections.At<CheckBox>(name).IsChecked == true;
        Preferences Current => new(Option("Speculate"), Option("Edits"), Option("Ocr"), Option("Planning"), Option("Remember"));

        void Configure()
        {
            try
            {
                if (File.Exists(optionsFile))
                {
                    var prefs = Json.Object(File.ReadAllText(optionsFile));
                    foreach (var key in fields)
                        if (prefs.Get(key) is bool value) connections.At<CheckBox>(key).IsChecked = value;
                    if (prefs.Get("LocalSpeech") is true) connections.At<RadioButton>("LocalSpeech").IsChecked = true;
                    if (prefs.Str("Assistant") == AssistantProvider.Codex.Id) connections.At<RadioButton>("Codex").IsChecked = true;
                }
            }
            catch (Exception) { Footer("Couldn’t read local settings. Using the defaults."); }
            ConfigureKeys();
            foreach (var key in fields) connections.At<CheckBox>(key).Click += (s, e) =>
                { SaveOptions(); CheckKeys(); if (active == null) Idle(); };
            foreach (var key in new[] { "HandsFree", "Continuous" }) connections.At<CheckBox>(key).Click += (s, e) => RestartEar();
            connections.At<RadioButton>("Soniox").Checked += (s, e) => { SaveOptions(); CheckKeys(); RestartEar(); };
            connections.At<RadioButton>("LocalSpeech").Checked += (s, e) =>
            {
                SaveOptions(); CheckKeys(); RestartEar();
                if (!testing) WarmLocal();
            };
            foreach (string name in new[] { "Claude", "Codex" })
                connections.At<RadioButton>(name).Checked += async (s, e) =>
                {
                    // Requests and their recent context belong to the assistant that heard them.
                    epoch++;
                    waiting.Clear();
                    recent.Clear();
                    Cancel();
                    learning?.Cancel();
                    Desktop.ForgetSight();
                    SaveOptions();
                    await CheckAccount();
                };
            connections.At<Button>("Recheck").Click += async (s, e) => await CheckAccount();
            connections.At<Button>("CodexLogin").Click += async (s, e) => await CheckAccount(true);
            _ = CheckAccount();
        }

        void SaveOptions()
        {
            if (testing && Path.GetDirectoryName(optionsFile) == Settings.Data) return;
            try
            {
                var data = fields.ToDictionary(k => k, k => (object)Option(k));
                data.Add("LocalSpeech", UseWhisper);
                data.Add("Assistant", Assistant.Id);
                Directory.CreateDirectory(Path.GetDirectoryName(optionsFile));
                File.WriteAllText(optionsFile, Json.Write(data));
            }
            catch (Exception) { Footer("Preferences apply to this session only. The settings file wasn’t writable."); }
        }

        async void WarmLocal()
        {
            try
            {
                connections.Label("SpeechStatus", "Loading the local Whisper model…");
                await Task.Run(() => local.WarmAsync(closing.Token));
                if (!closed && UseWhisper) connections.Label("SpeechStatus", "Local Whisper is ready. Audio stays on this PC.");
            }
            catch (Exception)
            {
                if (closed || !UseWhisper) return;
                Pause();
                connections.Label("SpeechStatus", "Couldn’t load the cached small model. Check Python or select Soniox.");
                Hint("Local speech could not start. Check Connections.");
            }
        }

        void CheckKeys()
        {
            skipPrompts = Option("SkipPrompts");
            var stt = HasKey("Soniox");
            var router = HasKey("OpenRouter");
            ShowKeyField("Soniox", !stt && !UseWhisper);
            ShowKeyField("OpenRouter", !router);
            connections.At<CheckBox>("ClaudeKey").Visibility = Assistant == AssistantProvider.Claude ? Visibility.Visible : Visibility.Collapsed;
            ShowKeyField("Anthropic", ClaudeKey && !HasKey("Anthropic"));
            if (!testing) ClaudeAgent.UseKey = ClaudeKey;
            connections.Label("SpeechStatus", UseWhisper
                ? "Audio stays on this PC. Uses a locally cached Whisper model after you finish speaking."
                : stt ? (HandsFree ? Option("Continuous") ? "Key found. Soniox receives all microphone audio while listening is on."
                    : "Key found. Soniox receives audio whenever someone speaks while listening is on."
                    : "Key found. Soniox receives microphone audio only while you hold F8.") : "Paste your Soniox key, or choose Local Whisper.");
            connections.Label("JevStatus", router ? "OpenRouter key found" : "Paste your OpenRouter key");
            string name = Assistant.Name;
            bool open = Option("OpenRequests"), pictures = open && Option("Pictures");
            connections.Label("AssistantDetails", open
                ? "For requests it handles, " + name + " receives your words, active window text and other window titles. " +
                    (pictures ? "It also receives pictures in drawing apps or when needed, then for up to 5 minutes after the last use. " : "") +
                    "Octus checks each step and asks before sending, buying or deleting unless you turn confirmations off."
                : Option("Planning") ? name + " receives multi-step requests and the relevant controls in File Explorer or practice."
                    : "Open requests and multi-step planning are off.");
            Footer((UseWhisper ? "Audio stays on this PC. " : "Audio goes to Soniox. ") +
                "Jev receives commands and labels. " + (open ? name + " receives window text, titles" +
                    (pictures ? " and some pictures." : ".") : Option("Planning") ? name + " plans multi-step tasks." : ""));
        }

        async Task CheckAccount(bool login = false)
        {
            accountCheck?.Cancel();
            using var limit = accountCheck = CancellationTokenSource.CreateLinkedTokenSource(closing.Token);
            var provider = Assistant;
            var button = connections.At<Button>("Recheck");
            var signIn = connections.At<Button>("CodexLogin");
            bool codex = provider == AssistantProvider.Codex;
            button.IsEnabled = false;
            signIn.Visibility = Visibility.Collapsed;
            CheckKeys();
            connections.Label("PlanStatus", login ? "Finish signing in with ChatGPT in your browser…" : "Checking " + provider.Name + " sign-in…");
            try
            {
                if (login && codex && !testing)
                {
                    limit.CancelAfter(TimeSpan.FromMinutes(3));
                    await Task.Run(() => CodexAgent.LoginAsync(limit.Token));
                }
                limit.CancelAfter(12000);
                if (ClaudeKey && !HasKey("Anthropic")) { connections.Label("PlanStatus", "Paste your Anthropic API key"); return; }
                bool ok = !testing && await Task.Run(() => provider.SignedInAsync(limit.Token));
                if (closed || accountCheck != limit) return;
                connections.Label("PlanStatus", ok
                    ? codex ? "Signed in to Codex with ChatGPT" : ClaudeKey ? "Using your Anthropic API key" : "Signed in with Claude plan"
                    : codex ? "Sign in below or run codex login in a terminal." : ClaudeKey ? "Claude Code couldn’t use this key" : "Sign in with claude auth login");
                if (codex && !ok) signIn.Visibility = Visibility.Visible;
            }
            catch (Exception e)
            {
                if (closed || accountCheck != limit) return;
                connections.Label("PlanStatus", e is OctusException d && d.Code == "codex_missing" ? d.Message
                    : "Check the " + provider.Name + " installation and run " + provider.Login + " in a terminal.");
            }
            finally
            {
                if (accountCheck == limit)
                {
                    accountCheck = null;
                    if (!closed) button.IsEnabled = true;
                }
            }
        }

        static string Ms(double? value) => value.HasValue ? value.Value.ToString("N0") + " ms" : "—";
        static string Rate(double? value) => value.HasValue ? (100 * value.Value).ToString("0.#") + "%" : "—";

        void RefreshMetrics()
        {
            try
            {
                bool live = metrics.At<RadioButton>("LiveOnly").IsChecked == true;
                var runs = journal.Read().Where(r => !live || Report.IsLiveCommand(r)).ToArray();
                var report = new Report(runs);
                metrics.Label("Scope", live ? "Single voice commands in File Explorer with Soniox and Jev." :
                    "Includes practice, local speech and tasks. Typed commands have no speech time.");
                metrics.Label("P50", Ms(report.Median));
                metrics.Label("P95", Ms(report.P95));
                metrics.Label("Hits", report.Timed == 0 ? "—" : report.TargetHits + " / " + report.Timed);
                metrics.Label("Success", Rate(report.SuccessRate));
                metrics.Label("Gate", report.Timed == 0 ? (live
                    ? "Hold F8 in File Explorer to measure the first action. The target is 500 ms."
                    : "No speech timings yet. Try a voice command in practice or File Explorer.") :
                    !live ? "Choose Live commands to check the prototype latency target." :
                    report.Median <= 500 ? "Median is within the 500 ms target." :
                    report.Median < 1000 ? "Median is under one second. The 500 ms goal remains open." :
                    "Median is at least one second. Check the stage timings below.");
                metrics.Label("Count", report.Attempts + " attempts   ·   " + report.Timed + " timed   ·   " + report.Confirmed + " confirmed");
                var stages = metrics.At<StackPanel>("Timings");
                var reliability = metrics.At<StackPanel>("Reliability");
                stages.Children.Clear();
                reliability.Children.Clear();
                Row(stages, "Finalize speech", Ms(report.SpeechMedian));
                Row(stages, "Choose first action", Ms(report.DecisionMedian));
                Row(stages, "Fast step, including decision", Ms(report.StepMedian));
                Row(stages, "Confirm in Windows", Ms(Report.Percentile(runs.Where(r => r.ConfirmationMs.HasValue)
                    .Select(r => r.ConfirmationMs.Value), .5)));
                Row(reliability, "Waited for the assistant", Rate(report.EscalationRate));
                Row(reliability, "Used local screen text", Rate(report.ScreenshotRate));
                Row(reliability, "Reversed a wrong action", Rate(report.UndoRate));
                Row(reliability, "Reported false triggers", Rate(report.FalseTriggerRate));
                Row(reliability, "Matched a saved task", Rate(report.CacheRate));
                Row(reliability, "Replay failed", Rate(report.ReplayFailureRate));
            }
            catch (Exception) { metrics.Label("Gate", "Couldn’t read the local metrics file."); }
        }

        static void Row(StackPanel panel, string label, string value)
        {
            var line = new DockPanel { Margin = new Thickness(0, 6, 0, 6) };
            var number = new TextBlock { Text = value, FontWeight = FontWeights.SemiBold, Margin = new Thickness(10, 0, 0, 0) };
            DockPanel.SetDock(number, Dock.Right);
            line.Children.Add(number);
            line.Children.Add(new TextBlock { Text = label, Foreground = View.Brush("Slate") });
            panel.Children.Add(line);
        }

        void Persist(Measurement row)
        {
            try { journal.Append(row); }
            catch (Exception) { Footer("Couldn’t write metrics. Commands are still available."); }
            if (Window.At<FrameworkElement>("Performance").IsVisible) RefreshMetrics();
        }

        internal void History(Outcome outcome)
        {
            var m = outcome.Metric;
            Persist(m);
            Window.At<StackPanel>("Empty").Visibility = Visibility.Collapsed;
            var list = Window.At<StackPanel>("History");
            var row = new DockPanel { Margin = new Thickness(0, 5, 0, 5) };
            void Add(FrameworkElement item, Dock side)
            {
                DockPanel.SetDock(item, side); row.Children.Add(item);
            }
            var icon = new TextBlock { Text = m.Success ? "\uE73E" : "\uE946",
                Style = (Style)Application.Current.Resources["Symbol"], Foreground = m.Success ? View.Color("#1F7A4D") : View.Color("#A46417") };
            Add(new Border { Child = icon, Background = m.Success ? View.Color("#E6F5EC") : View.Color("#FFF2DE"),
                Width = 33, Height = 33, CornerRadius = new CornerRadius(10), Margin = new Thickness(0, 0, 12, 0) }, Dock.Left);
            var more = new Button { Content = "•••", Padding = new Thickness(8, 5, 8, 5),
                Margin = new Thickness(13, 0, 0, 0), ToolTip = "Report an incorrect command" };
            var menu = new ContextMenu();
            foreach (var entry in new[] { "Not meant for Octus", "Wrong action", "Mark correct" })
            {
                var choice = new MenuItem { Header = entry };
                choice.Click += (s, e) =>
                {
                    m.FalseTrigger = entry == "Not meant for Octus";
                    m.Success = entry == "Mark correct" && m.Operation != null;
                    icon.Text = m.Success ? "\uE73E" : "\uE946";
                    icon.Foreground = m.Success ? View.Color("#1F7A4D") : View.Color("#A46417");
                    Persist(m);
                    Footer("Feedback saved in local metrics.");
                };
                menu.Items.Add(choice);
            }
            more.Click += (s, e) => { menu.PlacementTarget = more; menu.IsOpen = true; };
            Add(more, Dock.Right);
            Add(new TextBlock { Text = Ms(m.FirstActionMs), Width = 82, TextAlignment = TextAlignment.Right,
                FontWeight = FontWeights.SemiBold }, Dock.Right);
            string route = m.App == "Desktop" ? m.Model switch
            {
                "jev" => "Jev", "codex" => "Codex", "claude" => "Claude", "local" => "Local", _ => m.Source
            } : m.Source;
            Add(new TextBlock { Text = m.App + "  ·  " + route, ToolTip = m.Source, Width = 150, Foreground = View.Brush("Slate"),
                FontSize = 12, Margin = new Thickness(14, 0, 2, 0) }, Dock.Right);
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = string.IsNullOrWhiteSpace(outcome.Transcript) ?
                "Voice command" : outcome.Transcript, FontWeight = FontWeights.SemiBold });
            text.Children.Add(new TextBlock { Text = outcome.Description, Foreground = View.Brush("Slate"), FontSize = 12,
                ToolTip = outcome.Description });
            row.Children.Add(text);
            list.Children.Insert(0, row);
            if (list.Children.Count > 50) list.Children.RemoveAt(50);
        }
    }
}
