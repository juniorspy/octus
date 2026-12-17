using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace Octus
{
    internal static partial class Tests
    {
        // Exercise the production pipes, JSON-RPC client, and parsers without a CLI or account.
        static CodexAgent OfflineCodex(string scenario, string instructions = CliAgent.Instructions) =>
            new(instructions, CliProcess.StartInfo(typeof(Tests).Assembly.Location,
                "--fixture-codex " + scenario, Path.GetFullPath("artifacts")));

        static async Task CodexTests()
        {
            using var limit = new CancellationTokenSource(30000);
            var ct = limit.Token;
            using var a = AssistantProvider.Claude.CreateAgent();
            using var b = AssistantProvider.Codex.CreateAgent();
            Assert(a is ClaudeAgent && a.Id == "claude" && b is CodexAgent && b.Id == "codex", "provider selection");
            var info = CliProcess.StartInfo("codex.exe", CodexAgent.Arguments, Path.GetFullPath("artifacts"));
            var keys = new[] { "ANTHROPIC_API_KEY", "OPENAI_API_KEY", "CODEX_API_KEY", "OPENAI_BASE_URL",
                "CODEX_ACCESS_TOKEN", "SONIOX_API_KEY", "OPENROUTER_API_KEY" };
            foreach (var key in keys) info.EnvironmentVariables[key] = "test";
            Settings.CleanChild(info);
            Assert(keys.All(key => !info.EnvironmentVariables.ContainsKey(key)) &&
                !info.UseShellExecute && info.CreateNoWindow && info.Arguments.Contains("--disable shell_tool") &&
                info.Arguments.Contains("--disable apps") && info.Arguments.Contains("--disable hooks"), "restricted Codex child");

            var desk = new FakeDesktop { Scene = Screen("mail", Control("c1", "Button", "Inbox")) };
            using (var session = OfflineCodex("steps"))
            {
                session.Start();
                var r = await new Agent(desk, session, null).RunAsync(Source.Typed, Say("Ábrelo"), ct);
                Assert(r.Metric.Success && r.Metric.Model == "codex" && r.Description == "¡Listo!" &&
                    desk.Done.Single().Target == "c1", "Codex reuses one thread and accepts only the final reply (" + r.Metric.Outcome + ": " + r.Description + ")");
            }
            desk = new FakeDesktop { Scene = Screen("mail", Control("c1", "Button", "Send")) };
            using (var session = OfflineCodex("steps"))
            {
                var r = await new Agent(desk, session, null).RunAsync(Source.Typed, Say("Ábrelo"), ct);
                Assert(r.Metric.Outcome == "cancelled" && desk.Done.Count == 0, "Codex cannot downgrade Send");
            }
            using (var session = OfflineCodex("drawing"))
            {
                var picture = new Picture(new byte[900000], "image/png", default, 700, 600);
                var step = await session.NextAsync(new { user_request = "draw" }, picture, ct);
                Assert(step.Action == "draw" && (await step.Strokes.NextAsync(ct)).Path == "M 2 2 L 4 4",
                    "large image travels inline and a streamed stroke is usable");
                Assert(await step.Strokes.NextAsync(ct) == null, "the full message does not repeat consumed strokes");
                Assert((await session.NextAsync(new { user_request = "check" }, null, ct)).Action == "done",
                    "the next turn can omit pictures and deltas");
            }
            using (var session = OfflineCodex("board", ChessPlayer.Reader))
                Assert(await session.AskAsync("Read this board.", new Picture(new byte[] { 1, 2 }, "image/jpeg", default, 1, 1), ct)
                    == "white", "board uses its own instructions and image");
            var provider = new AssistantProvider("codex", "Codex", "codex login", _ => Task.FromResult(true),
                instructions => OfflineCodex("plan", instructions));
            var goals = new List<Subgoal>();
            await provider.ProduceAsync("Select Downloads", PracticeTree(), "try again", goals.Add, ct);
            Assert(goals.Count == 2 && goals[0].Goal == "Select Downloads" && goals[1].Goal == "Scroll down",
                "Codex plan streams once through the shared validator");

            foreach (var (scenario, code) in new[] { ("signedout", "codex_login"), ("key", "codex_login"),
                ("permissions", "codex_config"), ("tools", "codex_config"), ("approval", "codex_config"),
                ("failed", "provider_failed"), ("stopped", "provider_failed"), ("malformed", "bad_step") })
            {
                using var session = OfflineCodex(scenario);
                try { await session.NextAsync(new { user_request = "test" }, null, ct); throw new Exception("Accepted " + scenario); }
                catch (OctusException e) { Assert(e.Code == code && !e.Message.Contains("private"), scenario + " failed safely"); }
            }
            using (var session = OfflineCodex("hang"))
            using (var stop = new CancellationTokenSource(450))
            {
                double start = Time.Now;
                try { await session.NextAsync(new { }, null, stop.Token); throw new Exception("Missing cancellation"); }
                catch (OperationCanceledException) { Assert(Time.Now - start < 4000, "cancellation interrupts a blocked read"); }
            }
        }

        static int CodexFixture(string scenario)
        {
            Console.InputEncoding = Console.OutputEncoding = new UTF8Encoding(false);
            var json = new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 };
            void Send(object o) => Console.WriteLine(json.Serialize(o));
            const string threadId = "test";
            int turns = 0;
            string instructions = null;
            try
            {
                string line;
                while ((line = Console.ReadLine()) != null)
                {
                    var request = json.Deserialize<Dictionary<string, object>>(line);
                    var p = request.Child("params");
                    object id = request.Get("id");
                    void Reply(object result) => Send(new { id, result });
                    switch (request.Str("method"))
                    {
                        case "initialize":
                            if (p.Child("capabilities").Get("experimentalApi") is not true) return 1;
                            Reply(new { userAgent = "test" }); break;
                        case "initialized": break;
                        case "account/read":
                            Reply(new { account = scenario == "signedout" ? null : new { type = scenario == "key" ? "apiKey" : "chatgpt" } });
                            break;
                        case "config/read":
                            if (scenario == "signedout" || scenario == "key") return 1;
                            Reply(new { config = new { model_provider = "openai", features = new { shell_tool = false },
                                mcp_servers = new { example = new { enabled = true } } } }); break;
                        case "thread/start":
                            if (instructions != null || p.Get("ephemeral") is not true || p.Str("sandbox") != "read-only" ||
                                p.Str("approvalPolicy") != "never" || p.Str("modelProvider") != "openai" ||
                                p.Child("config").Get("mcp_servers.example.enabled") is not false ||
                                ((IEnumerable)p.Get("environments")).Cast<object>().Any()) return 1;
                            instructions = p.Str("baseInstructions");
                            Reply(new { thread = new { id = threadId, ephemeral = true }, modelProvider = "openai",
                                approvalPolicy = "never", sandbox = new { type = scenario == "permissions" ? "workspaceWrite" : "readOnly", networkAccess = false } });
                            break;
                        case "mcpServerStatus/list":
                            Reply(new { data = new[] { new { runtimeStatus = scenario == "tools" ? "connected" : "disabled" } } }); break;
                        case "turn/start":
                            if (p.Str("threadId") != threadId || instructions == null) return 1;
                            string turnId = (++turns).ToString();
                            Reply(new { turn = new { id = turnId } });
                            var input = ((IEnumerable)p.Get("input")).Cast<IDictionary<string, object>>().ToArray();
                            string prompt = input[0].Str("text");
                            string text = "{\"action\":\"done\",\"say\":\"¡Listo!\"}";
                            switch (scenario)
                            {
                                case "steps":
                                    if (!prompt.Contains("Ábrelo") || input.Length != 1) return 1;
                                    if (turns == 1) text = "{\"action\":\"click\",\"target\":\"c1\",\"risk\":\"safe\"}";
                                    break;
                                case "drawing":
                                    if (turns == 1)
                                    {
                                        string url = input[1].Str("url");
                                        if (input[1].Str("type") != "image" || !url.StartsWith("data:image/png;base64,") ||
                                            url.Length < 1200000) return 1;
                                        text = "{\"action\":\"draw\",\"risk\":\"safe\"}\n{\"d\":\"M 2 2 L 4 4\"}\n";
                                    }
                                    else if (input.Length != 1) return 1;
                                    break;
                                case "board":
                                    if (!instructions.Contains(ChessPlayer.Reader) || input[1].Str("url") != "data:image/jpeg;base64,AQI=") return 1;
                                    text = "white"; break;
                                case "plan":
                                    if (!instructions.Contains("subgoal") || !prompt.Contains("try again") || prompt.Contains("secret")) return 1;
                                    text = string.Join("\n", new[] { "Select Downloads", "Scroll down" }.Select(subgoal =>
                                        Json.Write(new { subgoal, done_when = "checked", text_to_type = (string)null, max_steps = 2, consequential = false })));
                                    break;
                                case "hang": Thread.Sleep(15000); return 0;
                                case "stopped": return 0;
                                case "approval": Send(new { id = 7, method = "item/commandExecution/requestApproval" }); return 0;
                                case "malformed": text = "{\"action\":\"shell\"}"; break;
                            }
                            void Item(string method, string phase, string content) =>
                                Send(new { method, @params = new { threadId, turnId,
                                    item = new { id = "msg", type = "agentMessage", phase, text = content } } });
                            void Delta(string delta) => Send(new { method = "item/agentMessage/delta",
                                @params = new { threadId, turnId, itemId = "msg", delta } });
                            Item("item/completed", "commentary", "{\"action\":\"fail\"}");
                            if (turns == 1)
                            {
                                Item("item/started", "final_answer", "");
                                Delta(text.Substring(0, 2)); Delta(text.Substring(2));
                            }
                            Item("item/completed", turns == 1 ? "final_answer" : null, text);
                            bool failed = scenario == "failed";
                            Send(new { method = "turn/completed", @params = new { threadId, turn = new { id = turnId,
                                status = failed ? "failed" : "completed", error = failed ? "private" : null } } });
                            break;
                        default: return 1;
                    }
                }
                return 0;
            }
            catch (Exception) { return 1; }
        }
    }
}
