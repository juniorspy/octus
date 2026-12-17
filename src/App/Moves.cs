using System;
using System.Threading;
using System.Threading.Tasks;

namespace Octus
{
    // Chess moves go straight to the mouse. The result is checked afterwards, while the next move can already be spoken.
    internal sealed partial class Dashboard
    {
        readonly ChessPlayer chess = new();
        CancellationTokenSource learning;
        int moves;

        // True when the move was played or answered, so nothing else has to handle these words.
        async Task<bool> Quick(Transcript said, int at)
        {
            if (active != null || waiting.Count > 0 || !Option("OpenRequests")) return false;
            var move = Spoken.Parse(said.Words);
            if (move == null) return false;
            var hwnd = Native.GetForegroundWindow();
            ChessPlayer.Played played = null;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(closing.Token);
            limit.CancelAfter(2500);
            try { played = await Task.Run(() => chess.Play(hwnd, move, limit.Token)); }
            catch (Exception) { /* the assistant takes the request */ }
            if (closed || at != epoch) return true;
            if (played == null)
            {
                if (chess.Puzzled && Option("Pictures")) _ = Learn(hwnd);
                return false;
            }
            var m = new Measurement { App = "Desktop", Model = "local", Source = said.Source.ToString(), EndBasis = said.EndBasis, Operation = "chess",
                Steps = played.Clicked ? 1 : 0, Success = played.Clicked, Outcome = played.Clicked ? "completed" : "uncertain" };
            if (said.SpeechEnd.HasValue)
            {
                m.SpeechMs = Time.Ms(said.FinalAt - said.SpeechEnd.Value);
                if (played.Clicked) m.FirstActionMs = Time.Ms(Time.Now - said.SpeechEnd.Value);
            }
            string timing = m.FirstActionMs.HasValue ? "  ·  " + Ms(m.FirstActionMs) : "";
            overlay?.Start(hwnd);
            overlay?.Finish(played.Clicked ? "Done" + timing : "Which one?", played.Say, played.Clicked ? 900 : 5000);
            Hint(played.Say + timing);
            var outcome = new Outcome(m, said.Words, played.Say);
            if (played.Clicked) _ = Check(played, outcome, said, at, ++moves);
            else { Remember(outcome); History(outcome); }
            return true;
        }

        async Task Check(ChessPlayer.Played played, Outcome outcome, Transcript said, int at, int number)
        {
            bool? moved = null;
            try { moved = await Task.Run(() => chess.CheckAsync(played, closing.Token)); } catch (Exception) { }
            if (closed) return;
            if (moved == false) { outcome.Metric.Success = false; outcome.Metric.Outcome = "not_moved"; }
            if (at == epoch) Remember(outcome);
            History(outcome);
            // Ask the assistant only when the piece did not move and nothing new was said.
            if (moved == false && at == epoch && number == moves && active == null && waiting.Count == 0 &&
                Native.GetForegroundWindow() == played.Window) Start(said with { SpeechEnd = null, EndBasis = "recheck" });
        }

        async Task Learn(IntPtr hwnd)
        {
            if (learning != null) return;
            var provider = Assistant;
            using var limit = learning = CancellationTokenSource.CreateLinkedTokenSource(closing.Token);
            try { await Task.Run(() => chess.LearnAsync(hwnd, provider, limit.Token)); } catch (Exception) { }
            finally { learning = null; }
        }
    }
}
