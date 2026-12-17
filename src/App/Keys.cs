using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Octus
{
    // The key fields in Connections. A key is checked with its provider, then encrypted for this Windows account.
    internal sealed partial class Dashboard
    {
        internal static readonly string[] KeyNames = { "OpenRouter", "Soniox", "Anthropic" };
        static readonly HttpClient keyClient = new() { Timeout = TimeSpan.FromSeconds(10) };
        string DataFolder => Path.GetDirectoryName(optionsFile);

        // Tests see only their own folder, never this PC's keys.
        bool HasKey(string provider) => (testing || provider == "Anthropic" ? Settings.Saved(provider, DataFolder) : Settings.Key(provider)).Length > 0;
        bool ClaudeKey => Assistant == AssistantProvider.Claude && Option("ClaudeKey");
        bool NeedsKeys => !HasKey("OpenRouter") || (!UseWhisper && !HasKey("Soniox"));

        void ConfigureKeys()
        {
            connections.At<CheckBox>("ClaudeKey").Click += async (s, e) => await CheckAccount();
            foreach (string name in KeyNames)
            {
                string provider = name;
                var box = connections.At<PasswordBox>(provider + "Key");
                connections.At<Button>(provider + "Save").Click += async (s, e) => await SaveKey(provider);
                box.KeyDown += async (s, e) => { if (e.Key == Key.Enter) { e.Handled = true; await SaveKey(provider); } };
                connections.At<Button>(provider + "Change").Click += (s, e) => { ShowKeyField(provider, true); box.Focus(); };
                connections.At<Button>(provider + "Get").Click += (s, e) =>
                {
                    string page = provider == "Soniox" ? "https://console.soniox.com" : provider == "Anthropic"
                        ? "https://platform.claude.com/settings/keys" : "https://openrouter.ai/keys";
                    try { Process.Start(new ProcessStartInfo(page) { UseShellExecute = true }); }
                    catch (Exception) { Footer("Couldn’t open the browser. Go to " + page); }
                };
            }
        }

        void ShowKeyField(string provider, bool show)
        {
            connections.At<FrameworkElement>(provider + "Entry").Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            connections.At<Button>(provider + "Change").Visibility = show || (provider == "Soniox" && UseWhisper) || (provider == "Anthropic" && !ClaudeKey)
                ? Visibility.Collapsed : Visibility.Visible;
        }

        internal async Task SaveKey(string provider)
        {
            var box = connections.At<PasswordBox>(provider + "Key");
            var save = connections.At<Button>(provider + "Save");
            string status = provider == "Soniox" ? "SpeechStatus" : provider == "Anthropic" ? "PlanStatus" : "JevStatus", key = box.Password.Trim();
            if (!save.IsEnabled) return;
            if (!Settings.Plausible(key)) { connections.Label(status, "Paste the whole " + provider + " key."); return; }
            save.IsEnabled = false;
            connections.Label(status, "Checking the key…");
            try
            {
                bool? valid = testing ? true : await KeyWorks(provider, key, closing.Token);
                if (closed) return;
                if (valid == false) { connections.Label(status, provider + " didn’t accept this key. It wasn’t saved."); return; }
                Settings.SaveKey(provider, key, DataFolder);
                box.Clear();
                if (provider == "Anthropic") await CheckAccount(); else CheckKeys();
                if (valid == null) connections.Label(status, "Key saved, but " + provider + " couldn’t be reached to check it.");
                if (provider == "Soniox") RestartEar();
            }
            catch (Exception) { if (!closed) connections.Label(status, "Couldn’t save the key on this PC."); }
            finally { save.IsEnabled = true; }
        }

        // True or false when the provider answers, null when it can't be reached.
        static async Task<bool?> KeyWorks(string provider, string key, CancellationToken ct)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, provider == "Soniox"
                ? "https://api.soniox.com/v1/models" : provider == "Anthropic" ? "https://api.anthropic.com/v1/models"
                : "https://openrouter.ai/api/v1/key");
            if (provider == "Anthropic")
            {
                request.Headers.Add("x-api-key", key);
                request.Headers.Add("anthropic-version", "2023-06-01");
            }
            else request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            try
            {
                using var reply = await keyClient.SendAsync(request, ct);
                if (reply.IsSuccessStatusCode) return true;
                return (int)reply.StatusCode == 401 || (int)reply.StatusCode == 403 ? false : (bool?)null;
            }
            catch (Exception e) when (e is HttpRequestException || e is OperationCanceledException) { return null; }
        }
    }
}
