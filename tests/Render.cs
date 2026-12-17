using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Octus
{
    internal static partial class Tests
    {
        static void Snapshot(FrameworkElement view, string name, int width = 984, int height = 700)
        {
            view.Measure(new Size(width, height));
            view.Arrange(new Rect(0, 0, width, height));
            view.UpdateLayout();
            var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen()) dc.DrawRectangle(View.Brush("Paper"), null, new Rect(0, 0, width, height));
            target.Render(visual);
            target.Render(view);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(target));
            using var output = File.Create(Path.Combine("artifacts", name + ".png"));
            encoder.Save(output);
            Assert(output.Length > 2048, "rendered " + name);
        }

        static void RenderUI()
        {
            View.Init();
            Application.Current.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            string testFolder = Path.Combine("artifacts", "render", Guid.NewGuid().ToString("N"));
            var panel = new Dashboard(testFolder, true);
            var window = panel.Window;
            var view = (FrameworkElement)window.Content;
            Snapshot(view, "control");
            Snapshot(view, "compact", 859, 600);
            panel.History(new Outcome(new Measurement { App = "Practice", Source = "Typed", Success = true,
                Outcome = "confirmed", Steps = 1, DecisionMs = 190 }, "Select Downloads", "Select Downloads"));
            panel.History(new Outcome(new Measurement { App = "Explorer", Source = "Soniox", Model = "jev", Success = true,
                Outcome = "confirmed", Steps = 1, DecisionMs = 181, FirstActionMs = 504, SpeechMs = 310, ConfirmationMs = 8 },
                "Desplázate hacia abajo", "Scroll down"));
            panel.History(new Outcome(new Measurement { App = "Desktop", Source = "Soniox", Model = "jev", Success = true,
                Outcome = "completed", Steps = 1, Operation = "open_app", FirstActionMs = 498 }, "Abre Paint", "Open Paint"));
            var last = (DockPanel)window.At<StackPanel>("History").Children[0];
            Assert(last.Children.OfType<TextBlock>().Any(t => t.Text == "Desktop  ·  Jev" && (string)t.ToolTip == "Soniox"),
                "command history identifies Jev and preserves the speech source");
            Snapshot(view, "activity");
            panel.Tab(1);
            Snapshot(view, "metrics");
            panel.Tab(2);
            Snapshot(view, "connections");
            var connections = (FrameworkElement)window.At<ContentControl>("Connections").Content;
            Snapshot(view, "setup", 984, 1080);
            foreach (string provider in Dashboard.KeyNames)
            {
                var entry = connections.At<StackPanel>(provider + "Entry");
                if (provider == "Anthropic")
                {
                    Assert(entry.Visibility == Visibility.Collapsed, "the Claude plan is the default");
                    panel.Setting("ClaudeKey").IsChecked = true;
                    panel.Setting("ClaudeKey").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                }
                var box = connections.At<PasswordBox>(provider + "Key");
                string file = Path.Combine(testFolder, provider.ToLowerInvariant() + ".key");
                Assert(entry.Visibility == Visibility.Visible, "a missing " + provider + " key shows its field");
                box.Password = "short";
                panel.SaveKey(provider).GetAwaiter().GetResult();
                Assert(!File.Exists(file) && entry.Visibility == Visibility.Visible, "an incomplete key is not saved");
                box.Password = "  fixture-" + provider + "-key ";
                panel.SaveKey(provider).GetAwaiter().GetResult();
                Assert(Settings.Saved(provider, testFolder) == "fixture-" + provider + "-key" && box.Password == "" &&
                    !File.ReadAllText(file).Contains("fixture"), "the key is saved encrypted and cleared from the field");
                Assert(entry.Visibility == Visibility.Collapsed &&
                    connections.At<Button>(provider + "Change").Visibility == Visibility.Visible, "a saved key can be changed");
            }
            Snapshot(view, "connections-key", 984, 1080);
            panel.Setting("ClaudeKey").IsChecked = false;
            panel.Setting("ClaudeKey").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Assert(connections.At<Button>("AnthropicChange").Visibility == Visibility.Collapsed, "back to the Claude plan");
            string windowsKey = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
            Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", "fixture-from-windows");
            try
            {
                foreach (bool on in new[] { false, true })
                {
                    ClaudeAgent.UseKey = on;
                    Assert(ClaudeAgent.StartInfo("claude.exe", "").EnvironmentVariables["ANTHROPIC_API_KEY"] != "fixture-from-windows",
                        "a key set in Windows never reaches Claude Code");
                }
            }
            finally { ClaudeAgent.UseKey = false; Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", windowsKey); }
            var codex = connections.At<RadioButton>("Codex");
            var claude = connections.At<RadioButton>("Claude");
            var login = connections.At<Button>("CodexLogin");
            Assert(panel.Assistant == AssistantProvider.Claude && claude.IsChecked == true && login.Visibility == Visibility.Collapsed,
                "the existing Claude default is preserved");
            codex.IsChecked = true;
            Assert(panel.Assistant == AssistantProvider.Codex && claude.IsChecked == false &&
                connections.At<RadioButton>("Soniox").IsChecked == true, "switch only the assistant");
            Assert(connections.At<TextBlock>("PlanStatus").Text.Contains("codex login") && login.Visibility == Visibility.Visible
                && window.At<TextBlock>("Footer").Text.Contains("Codex"), "Codex sign-in and privacy text follow the selection");
            Snapshot(view, "connections-codex", 984, 1080);
            Snapshot(view, "connections-codex-compact", 859, 600);
            var restored = new Dashboard(testFolder, true);
            Assert(restored.Assistant == AssistantProvider.Codex && restored.Setting("SkipPrompts").IsChecked != true
                && restored.Setting("Edits").IsChecked != true, "Codex persists with confirmations on and file changes off");
            restored.Window.Close();
            claude.IsChecked = true;
            Assert(panel.Assistant == AssistantProvider.Claude && login.Visibility == Visibility.Collapsed
                && Json.Object(File.ReadAllText(Path.Combine(testFolder, "settings.json"))).Str("Assistant") == "claude",
                "switching back to Claude is saved");
            var ask = new Consent(Risk.Destructive, "Send", "Mail", 0);
            var skip = panel.Setting("SkipPrompts");
            void Press(bool on) { skip.IsChecked = on; skip.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); }
            Assert(skip.IsChecked == false && !panel.Approve(ask, default).Result, "confirmations are on by default");
            Press(true);
            Assert(panel.Approve(ask, default).Result && !panel.Approve(ask, new System.Threading.CancellationToken(true)).Result,
                "without prompts a step runs, but not after a stop");
            Press(false);
            Assert(!panel.Approve(ask, default).Result, "turning it off applies at once");
            Snapshot(view, "connections-full", 984, 1080);
            var practice = panel.Practice();
            Snapshot((FrameworkElement)practice.Content, "practice", 565, 635);
            practice.Close();
            var overlay = View.Load<Window>("Overlay.xaml");
            Snapshot((FrameworkElement)overlay.Content, "overlay", 690, 142);
            overlay.Close();
            window.Close();
        }
    }
}
