using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace Octus
{
    // Codex app-server speaks JSON-RPC over private stdio pipes. No listening socket,
    // screen files, prompt arguments, or session shared between two requests.
    internal sealed class CodexAgent : CliAgent
    {
        internal const string Arguments = "app-server -c model_provider=openai -c web_search=disabled " +
            "-c project_doc_max_bytes=0 -c history.persistence=none -c analytics.enabled=false -c notify=[] " +
            "--disable shell_tool --disable shell_snapshot --disable view_image --disable apps --disable plugins " +
            "--disable hooks --disable memories --disable multi_agent --disable image_generation --disable browser_use " +
            "--disable computer_use --disable code_mode --disable code_mode_host --disable skill_mcp_dependency_install " +
            "--disable goals --disable remote_control -c features.omit_app_server_notification_media=true";

        readonly ProcessStartInfo startInfo;
        int serial;
        string threadId, turnId, streamingItem, answer;

        internal CodexAgent(string instructions, ProcessStartInfo startInfo = null)
            : base(AssistantProvider.Codex, instructions) { this.startInfo = startInfo; }

        // Launch the native executable directly, including for npm installations. This
        // also means that cancelling the process stops Codex itself, without a shell.
        internal static string Find()
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string npm = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm");
            var dirs = new[] { Path.Combine(home, ".local", "bin"), Path.Combine(home, ".codex", "bin"), npm }
                .Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(';').Select(p => p.Trim().Trim('"')))
                .Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (string dir in dirs)
            {
                if (dir.Length < 3 || dir[1] != ':' || (dir[2] != '\\' && dir[2] != '/') ||
                    dir.IndexOfAny(Path.GetInvalidPathChars()) >= 0) continue;
                string native = Path.Combine(dir, "codex.exe");
                if (File.Exists(native)) return native;
                string packages = Path.Combine(dir, "node_modules", "@openai");
                string cli = Path.Combine(packages, "codex");
                foreach (var root in new[] { Path.Combine(cli, "node_modules", "@openai", "codex-win32-x64"),
                    Path.Combine(packages, "codex-win32-x64"), cli })
                foreach (var subdir in new[] { "bin", "codex" })
                {
                    string path = Path.Combine(root, "vendor", "x86_64-pc-windows-msvc", subdir, "codex.exe");
                    if (File.Exists(path)) return path;
                }
            }
            return null;
        }

        static ProcessStartInfo Launch(string args)
        {
            string exe = Find();
            if (exe == null) throw new OctusException("codex_missing", "Install the Codex CLI, then check connections again.");
            return CliProcess.StartInfo(exe, args);
        }

        protected override ProcessStartInfo Command() => startInfo ?? Launch(Arguments);

        public static async Task<bool> SignedInAsync(CancellationToken ct)
        {
            using var check = new CodexAgent("");
            return await check.CheckAsync(ct).ConfigureAwait(false);
        }

        public static Task LoginAsync(CancellationToken ct) => CliProcess.RunAsync(Launch("login"), _ => { }, ct);

        protected override async Task<bool> ConnectAsync(CancellationToken ct)
        {
            await CallAsync("initialize", new
            {
                clientInfo = new { name = "octus", title = "Octus", version = typeof(CodexAgent).Assembly.GetName().Version.ToString() },
                capabilities = new { experimentalApi = true } // environments = [] below
            }, ct).ConfigureAwait(false);
            await WriteAsync(Json.Write(new { method = "initialized" }), ct).ConfigureAwait(false);
            var status = await CallAsync("account/read", new { refreshToken = false }, ct).ConfigureAwait(false);
            return status.Child("account").Str("type") == "chatgpt";
        }

        static OctusException Restricted() => new("codex_config",
            "Codex couldn’t start a restricted session. Check your Codex CLI version and settings.");

        async Task OpenThreadAsync(CancellationToken ct)
        {
            // An empty MCP table merges with local configuration. Explicitly disable each
            // registration on this thread, then check its actual tool inventory before input.
            var config = (await CallAsync("config/read", new { includeLayers = false }, ct).ConfigureAwait(false)).Child("config");
            if (config == null || config.Str("model_provider") != "openai" ||
                config.Str("openai_base_url").Length != 0 || config.Child("model_providers").Get("openai") != null ||
                config.Child("features").Get("shell_tool") is not false) throw Restricted();
            var overrides = new Dictionary<string, object>();
            var servers = config.Child("mcp_servers");
            if (servers != null)
                foreach (var server in servers.Keys) overrides["mcp_servers." + server + ".enabled"] = false;
            var reply = await CallAsync("thread/start", new
            {
                modelProvider = "openai", approvalPolicy = "never", sandbox = "read-only",
                ephemeral = true, environments = Array.Empty<object>(), config = overrides,
                baseInstructions = "You are the decision component of Octus. Use only the supplied input. " +
                    "Never use tools, execute actions, or add progress messages. Octus handles execution.\n" + instructions
            }, ct).ConfigureAwait(false);
            var thread = reply.Child("thread");
            threadId = thread.Str("id");
            if (threadId.Length == 0 || thread.Get("ephemeral") is not true || reply.Str("modelProvider") != "openai" ||
                reply.Str("approvalPolicy") != "never" || reply.Child("sandbox").Str("type") != "readOnly" ||
                reply.Child("sandbox").Get("networkAccess") is true) throw Restricted();
            var tools = await CallAsync("mcpServerStatus/list", new { threadId, detail = "toolsAndAuthOnly" }, ct).ConfigureAwait(false);
            if (tools.Get("data") is not IEnumerable entries || tools.Str("nextCursor").Length != 0) throw Restricted();
            foreach (var entry in entries)
                if ((entry as IDictionary<string, object>).Str("runtimeStatus") != "disabled") throw Restricted();
        }

        protected override async Task SendTurnAsync(string words, Picture picture, CancellationToken ct)
        {
            if (threadId == null) await OpenThreadAsync(ct).ConfigureAwait(false);
            var input = new List<object> { new { type = "text", text = words } };
            if (picture != null)
                input.Add(new { type = "image", url = "data:" + picture.Type + ";base64," + Convert.ToBase64String(picture.Data) });
            streamingItem = answer = null;
            var response = await CallAsync("turn/start", new { threadId, input, effort = "low" }, ct).ConfigureAwait(false);
            turnId = response.Child("turn").Str("id");
            if (turnId.Length == 0) throw Failed();
        }

        async Task<IDictionary<string, object>> CallAsync(string method, object args, CancellationToken ct)
        {
            int id = ++serial;
            var frame = new { id, method, @params = args };
            var json = new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024, RecursionLimit = 24 };
            await WriteAsync(json.Serialize(frame), ct).ConfigureAwait(false);
            while (true)
            {
                var packet = await ReadFrameAsync().ConfigureAwait(false);
                if (packet.Get("id") == null) { Receive(packet); continue; }
                // Server requests (including approvals) always stop the session.
                if (packet.Get("method") != null || !Equals(packet.Get("id"), id)) throw Restricted();
                if (packet.Get("error") != null || packet.Child("result") == null) throw Failed();
                return packet.Child("result");
            }
        }

        protected override void Receive(IDictionary<string, object> frame)
        {
            if (frame.Get("id") != null) throw Restricted();
            var data = frame.Child("params");
            string method = frame.Str("method");
            if (method == "account/updated" && data.Str("authMode") != "chatgpt") throw AssistantProvider.Codex.SignIn();
            if (turnId == null || data.Str("threadId") != threadId) return;
            if (method == "turn/completed")
            {
                var turn = data.Child("turn");
                if (turn.Str("id") != turnId) return;
                if (turn.Str("status") != "completed" || turn.Get("error") != null || string.IsNullOrWhiteSpace(answer))
                    throw Failed();
                turnId = null;
                Complete(answer);
                return;
            }
            if (data.Str("turnId") != turnId) return;
            if (method == "item/agentMessage/delta")
            {
                if (streamingItem != null && data.Str("itemId") == streamingItem) Delta(data.Str("delta"));
                return;
            }
            if (method != "item/started" && method != "item/completed") return;
            var item = data.Child("item");
            switch (item.Str("type"))
            {
                case "userMessage": case "reasoning": case "contextCompaction": return;
                case "agentMessage": break;
                default: throw Restricted();
            }
            // Only stream explicitly final answers. Older models can omit the phase.
            // In that case use the completed text, never a progress update.
            string phase = item.Str("phase");
            if (phase != "" && phase != "final_answer") return;
            if (method == "item/started")
            {
                if (phase == "final_answer") streamingItem = item.Str("id");
                return;
            }
            if (answer != null || (streamingItem != null && streamingItem != item.Str("id"))) throw Failed();
            answer = item.Str("text");
        }
    }
}
