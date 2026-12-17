using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Octus
{
    internal static partial class Tests
    {
        static partial void Extended(string[] args);
        static partial void Additional(string[] args)
        {
            string goal = Json.Write(new { subgoal = "Select Downloads", done_when = "Downloads is selected",
                text_to_type = (string)null, max_steps = 3, consequential = false });
            var plans = new List<Subgoal>();
            var reader = new AssistantProvider.PlanReader(plans.Add);
            reader.Append(goal.Substring(0, 6));
            Assert(plans.Count == 0, "partial JSON must wait");
            reader.Append(goal.Substring(6) + "\n");
            Assert(plans.Count == 1, "subgoal available before the reply completes");
            reader.Finish();
            Assert(plans.Count == 1, "no duplicate from final message");
            Throws<OctusException>(() => AssistantProvider.PlanReader.ParseGoal(goal.Replace("\"max_steps\":3", "\"max_steps\":83")), "step limit");
            Throws<OctusException>(() => AssistantProvider.PlanReader.ParseGoal(@"{""unsupported"":true}"), "unsupported plan");
            Throws<OctusException>(() => AssistantProvider.PlanReader.ParseGoal("{broken"), "invalid plan JSON");
            Throws<OctusException>(() => new AssistantProvider.PlanReader(plans.Add).Finish(), "empty plan");
            Task.Run(CodexTests).GetAwaiter().GetResult();
            if (args.Contains("--codex") && !args.Contains("--planner"))
            {
                using var check = new CancellationTokenSource(15000);
                bool signedIn = LiveAssistant.SignedInAsync(check.Token).GetAwaiter().GetResult();
                Console.WriteLine("Installed Codex CLI checked. ChatGPT sign-in " + (signedIn ? "present." : "needed."));
            }
            if (args.Contains("--planner")) Planner().GetAwaiter().GetResult();
            if (args.Contains("--local-speech")) LocalSpeech().GetAwaiter().GetResult();
            Extended(args);
        }

        static async Task LocalSpeech()
        {
            using var limit = new CancellationTokenSource(60000);
            using var worker = new Whisper();
            var pcm = new Pcm();
            var bytes = Speech("Please select the downloads folder.");
            await worker.WarmAsync(limit.Token);
            var start = Time.Now;
            pcm.Begin(start);
            pcm.Push(bytes);
            pcm.End();
            var spoken = await worker.ListenAsync(pcm, limit.Token);
            Console.WriteLine("Offline synthetic speech in " + Time.Ms(Time.Now - start) + " ms: " + spoken.Words);
            Assert(Text.Fold(spoken.Words).Contains("download"), "offline speech");
        }

        static async Task Planner()
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(55));
            Assert(await LiveAssistant.SignedInAsync(limit.Token), LiveAssistant.Name + " subscription sign-in");
            Console.WriteLine(LiveAssistant.Name + " plan sign-in verified.");
            var plans = new List<Subgoal>();
            var start = Time.Now;
            await LiveAssistant.ProduceAsync("Select Downloads, then scroll to the bottom of the list.",
                PracticeTree(), "", goal =>
                {
                    plans.Add(goal);
                    Console.WriteLine("Subgoal arrived at " + Time.Ms(Time.Now - start) + " ms: " + goal.Goal);
                }, limit.Token);
            Assert(plans.Count >= 1 && plans.All(g => !g.Consequential && g.TextToType == null), LiveAssistant.Name + " plan contract");
        }
    }
}
