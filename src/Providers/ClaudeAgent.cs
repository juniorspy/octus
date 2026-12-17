using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Octus
{
    internal sealed class ClaudeAgent : CliAgent
    {
        public ClaudeAgent(string instructions) : base(AssistantProvider.Claude, instructions) { }

        // Off: the signed-in Claude plan. On: only the key saved in Connections. A key set
        // in Windows is never used, so nobody is billed for it by surprise.
        internal static volatile bool UseKey;

        internal static string Find()
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var app = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var locations = new[]
            {
                Path.Combine(home, ".local", "bin", "claude.exe"),
                Path.Combine(app, "npm", "node_modules", "@anthropic-ai", "claude-code", "bin", "claude.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Claude", "claude.exe")
            };
            return locations.FirstOrDefault(File.Exists);
        }

        internal static ProcessStartInfo StartInfo(string exe, string args)
        {
            var info = CliProcess.StartInfo(exe, args);
            info.EnvironmentVariables.Remove("CLAUDECODE");
            info.EnvironmentVariables["DISABLE_AUTOUPDATER"] = "1";
            string key = UseKey ? Settings.Saved("Anthropic") : "";
            if (key.Length > 0) info.EnvironmentVariables["ANTHROPIC_API_KEY"] = key;
            return info;
        }

        public static async Task<bool> SignedInAsync(CancellationToken ct)
        {
            string exe = Find();
            if (exe == null) return false;
            var text = new StringBuilder();
            await CliProcess.RunAsync(StartInfo(exe, "--safe-mode auth status"), s => text.Append(s), ct).ConfigureAwait(false);
            var result = Json.Object(text.ToString());
            return result.Get("loggedIn") is true && result.Str("authMethod") == (UseKey ? "api_key" : "claude.ai") &&
                result.Str("apiProvider") == "firstParty";
        }

        protected override ProcessStartInfo Command()
        {
            string exe = Find();
            if (exe == null) throw new OctusException("claude_login", "Install Claude Code to use open requests.");
            return StartInfo(exe, "-p --safe-mode --restricted --permission-mode plan --tools \"\" --strict-mcp-config " +
                "--disable-slash-commands --no-chrome --no-session-persistence --input-format stream-json " +
                "--output-format stream-json --include-partial-messages --verbose --effort low --system-prompt " + CliProcess.Quote(instructions));
        }

        protected override Task<bool> ConnectAsync(CancellationToken ct) => SignedInAsync(ct);

        protected override Task SendTurnAsync(string words, Picture picture, CancellationToken token)
        {
            // Base64 needs no escaping, and a picture can be larger than the JSON writer allows.
            string image = picture == null ? "" : "{\"type\":\"image\",\"source\":{\"type\":\"base64\",\"media_type\":\"" +
                picture.Type + "\",\"data\":\"" + Convert.ToBase64String(picture.Data) + "\"}},";
            return WriteAsync("{\"type\":\"user\",\"message\":{\"role\":\"user\",\"content\":[" + image +
                Json.Write(new { type = "text", text = words }) + "]}}", token);
        }

        protected override void Receive(IDictionary<string, object> frame)
        {
            if (frame.Str("type") == "stream_event")
            {
                var delta = frame.Child("event").Child("delta");
                if (delta.Str("type") == "text_delta") Delta(delta.Str("text"));
            }
            if (frame.Str("type") != "result") return;
            if (frame.Get("is_error") is true || frame.Str("subtype") != "success") throw Failed();
            Complete(frame.Str("result"));
        }
    }
}
