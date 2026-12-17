using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Octus
{
    // Deliberately no field for an utterance, window title, path, screenshot or UI label.
    internal sealed class Measurement
    {
        public int Schema { get; set; } = 1;
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Utc { get; set; } = DateTime.UtcNow.ToString("O");
        public string Source { get; set; }
        public string App { get; set; }
        public string Model { get; set; }
        public string EndBasis { get; set; }
        public string Outcome { get; set; }
        public string Operation { get; set; }
        public bool Success { get; set; }
        public bool Task { get; set; }
        public int Steps { get; set; }
        public int EscalatedSteps { get; set; }
        public int ScreenshotSteps { get; set; }
        public int Undone { get; set; }
        public bool FalseTrigger { get; set; }
        public bool CacheMatch { get; set; }
        public bool ReplayFailed { get; set; }
        public int Candidates { get; set; }
        public double? SpeechMs { get; set; }
        public double? DecisionMs { get; set; }
        public double? FirstActionMs { get; set; }
        public double? ReturnedMs { get; set; }
        public double? ConfirmationMs { get; set; }
        public double? Confidence { get; set; }
        public List<double> FastStepsMs { get; set; } = new();
    }

    internal sealed class Report
    {
        public int Attempts { get; }
        public int Timed { get; }
        public int Confirmed { get; }
        public double? Median { get; }
        public double? P95 { get; }
        public double? StepMedian { get; }
        public double? SpeechMedian { get; }
        public double? DecisionMedian { get; }
        public double? SuccessRate { get; }
        public double? EscalationRate { get; }
        public double? ScreenshotRate { get; }
        public double? UndoRate { get; }
        public double? FalseTriggerRate { get; }
        public double? CacheRate { get; }
        public double? ReplayFailureRate { get; }
        public int TargetHits { get; }

        public static double? Percentile(IEnumerable<double> source, double q)
        {
            var s = source.OrderBy(i => i).ToArray();
            if (s.Length == 0) return null;
            if (q == 0.5) return Math.Round((s[(s.Length - 1) / 2] + s[s.Length / 2]) / 2, 1);
            return s[Math.Max(0, (int)Math.Ceiling(q * s.Length) - 1)];
        }

        static double? Ratio(int n, int total) => total > 0 ? (double)n / total : null;
        public static bool IsLiveCommand(Measurement m) =>
            m.App == "Explorer" && m.Source == "Soniox" && m.Model == "jev" &&
            m.EndBasis != "reference" && !m.Task && !m.CacheMatch;

        public Report(IEnumerable<Measurement> items)
        {
            var rows = items.ToArray();
            Attempts = rows.Length;
            Confirmed = rows.Count(r => r.Success);
            var times = rows.Where(r => r.FirstActionMs.HasValue && !r.FalseTrigger)
                .Select(r => r.FirstActionMs.Value).ToArray();
            Timed = times.Length;
            TargetHits = times.Count(t => t <= 500);
            Median = Percentile(times, .5);
            P95 = Percentile(times, .95);
            SpeechMedian = Percentile(rows.Where(r => r.SpeechMs.HasValue).Select(r => r.SpeechMs.Value), .5);
            DecisionMedian = Percentile(rows.Where(r => r.DecisionMs.HasValue).Select(r => r.DecisionMs.Value), .5);
            StepMedian = Percentile(rows.SelectMany(r => r.FastStepsMs ?? new List<double>()), .5);
            SuccessRate = Ratio(Confirmed, Attempts);
            int steps = rows.Sum(r => r.Steps);
            EscalationRate = Ratio(rows.Sum(r => r.EscalatedSteps), steps);
            ScreenshotRate = Ratio(rows.Sum(r => r.ScreenshotSteps), steps);
            UndoRate = Ratio(rows.Sum(r => r.Undone), steps);
            FalseTriggerRate = Ratio(rows.Count(r => r.FalseTrigger), Attempts);
            int hits = rows.Count(r => r.CacheMatch);
            CacheRate = Ratio(hits, Attempts);
            ReplayFailureRate = Ratio(rows.Count(r => r.ReplayFailed && r.CacheMatch), hits);
        }
    }

    internal sealed class Journal
    {
        readonly string file;
        readonly object sync = new();
        public Journal(string directory) { file = Path.Combine(directory, "metrics.jsonl"); }

        public void Append(Measurement measurement)
        {
            lock (sync)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                File.AppendAllText(file, Json.Write(measurement) + Environment.NewLine, new UTF8Encoding(false));
            }
        }

        public Measurement[] Read()
        {
            lock (sync)
            {
                if (!File.Exists(file)) return Array.Empty<Measurement>();
                var rows = new Dictionary<string, Measurement>();
                foreach (var line in File.ReadLines(file, Encoding.UTF8))
                {
                    try
                    {
                        var row = Json.Read<Measurement>(line);
                        if (row != null && row.Schema == 1 && !string.IsNullOrEmpty(row.Id))
                            rows[row.Id] = row; // Local feedback replaces a previous result.
                    }
                    catch (Exception e) when (e is ArgumentException || e is InvalidOperationException ||
                        e is FormatException || e is OverflowException) { /* tolerate an incomplete final line */ }
                }
                return rows.Values.OrderByDescending(r => r.Utc, StringComparer.Ordinal).ToArray();
            }
        }
    }
}
