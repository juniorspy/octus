using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace System.Runtime.CompilerServices { internal static class IsExternalInit {} }

namespace Octus
{
    internal static class Time
    {
        public static double Now => Stopwatch.GetTimestamp() * (1000.0 / Stopwatch.Frequency);
        public static double Ms(double duration) => Math.Round(Math.Max(0, duration), 1);
    }

    internal sealed class OctusException : Exception
    {
        public string Code { get; }
        public OctusException(string code, string message) : base(message) { Code = code; }
    }

    internal static class Json
    {
        static JavaScriptSerializer Serializer() => new JavaScriptSerializer { MaxJsonLength = 1024 * 1024, RecursionLimit = 24 };
        public static string Write(object value) => Serializer().Serialize(value);
        public static T Read<T>(string text) => Serializer().Deserialize<T>(text);
        public static Dictionary<string, object> Object(string text) => Read<Dictionary<string, object>>(text);
        public static object Get(this IDictionary<string, object> source, string name) =>
            source != null && source.TryGetValue(name, out var result) ? result : null;
        public static IDictionary<string, object> Child(this IDictionary<string, object> source, string name) =>
            source.Get(name) as IDictionary<string, object>;
        public static string Str(this IDictionary<string, object> source, string name) =>
            source.Get(name) as string ?? "";
        public static double? Number(this IDictionary<string, object> source, string name)
        {
            var val = source.Get(name);
            if (!(val is decimal || val is int || val is long || val is double)) return null;
            var d = Convert.ToDouble(val, CultureInfo.InvariantCulture);
            return double.IsInfinity(d) || double.IsNaN(d) ? null : d;
        }
    }

    internal static class Text
    {
        public static string Clean(string s, int limit = 120)
        {
            if (string.IsNullOrWhiteSpace(s)) return "";
            var b = new StringBuilder();
            foreach (char c in s)
            {
                if (b.Length == limit) break;
                if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format) continue;
                b.Append(char.IsControl(c) ? ' ' : c);
            }
            if (b.Length > 0 && char.IsHighSurrogate(b[b.Length - 1])) b.Length--;
            return b.ToString().Trim();
        }

        public static string Fold(string s)
        {
            var plain = new StringBuilder();
            foreach (char c in Clean(s, 1000).Normalize(NormalizationForm.FormD).ToLowerInvariant())
            {
                if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
                plain.Append(char.IsLetterOrDigit(c) ? c : ' ');
            }
            return Regex.Replace(plain.ToString(), @"\s+", " ").Trim();
        }

        public static bool Stop(string text) => Regex.IsMatch(Fold(text),
            @"^(?:please |por favor )?(?:stop|cancel|cancelar|cancela|detente|alto|para|parar|basta)(?: please| por favor)?$");
    }

    internal enum Source { Soniox, Whisper, Typed, Fixture }
    internal enum TargetKind { Explorer, Practice }
    internal enum Op
    {
        Select, FocusSearch, FocusAddress, ScrollDown, ScrollUp, ScrollTop, ScrollBottom,
        Back, Forward, Up, Refresh, Navigate, Search, NewFolder, DeleteSelected
    }

    internal readonly struct Box
    {
        public int X { get; }
        public int Y { get; }
        public int Width { get; }
        public int Height { get; }
        public Box(int x, int y, int width, int height) { X = x; Y = y; Width = width; Height = height; }
        public bool ContainsCenter(Box item) =>
            item.Width > 0 && item.Height > 0 && item.X + item.Width / 2 >= X && item.Y + item.Height / 2 >= Y &&
            item.X + item.Width / 2 < X + Width && item.Y + item.Height / 2 < Y + Height;
    }

    internal sealed record Node(string Id, string Role, string Label, string Value, Box Bounds, Op[] Operations)
    {
        public bool Enabled { get; init; } = true;
        public bool Visible { get; init; } = true;
        public bool Sensitive { get; init; }
        public bool IsScript { get; init; }
        public bool Selected { get; init; }
    }

    internal sealed record Tree(TargetKind App, Box Window, Node[] Nodes, long Revision)
    {
        public string Location { get; init; } = "";
    }
    internal sealed record Candidate(string Key, Op Operation, Node Target)
    {
        public string Input { get; init; }
        public string Title => Operation switch
        {
            Op.Select => "Select " + Target.Label, Op.Navigate => "Open " + Target.Label,
            Op.FocusAddress => "Focus the address bar", Op.FocusSearch => "Focus search",
            Op.ScrollDown => "Scroll down", Op.ScrollUp => "Scroll up",
            Op.ScrollTop => "Go to the top", Op.ScrollBottom => "Go to the bottom",
            Op.Up => "Go to the parent folder", Op.Back => "Go back", Op.Forward => "Go forward",
            Op.Refresh => "Refresh the folder", Op.Search => "Search this folder",
            Op.NewFolder => "Create a new folder", Op.DeleteSelected => "Delete the selected item",
            _ => throw new InvalidOperationException()
        };
    }

    // All timestamps are on the same monotonic clock, including the captured PCM timeline.
    internal sealed record Transcript(string Words, Source Source, double? SpeechEnd, double FinalAt, string EndBasis)
    {
        public DesktopCommand Command { get; init; }
    }
    internal sealed record Decision(Candidate Action, string Reason, double Confidence, bool Task = false);
    internal sealed record Receipt(double Started, double Returned, double? Observed, bool Confirmed);
    internal sealed record ProgressInfo(string Phase, string Detail = "", double Level = 0, Box? Highlight = null);

    internal interface IPlatform : IDisposable
    {
        TargetKind Kind { get; }
        Task<Tree> GetTreeAsync(CancellationToken ct);
        event Action<long> Changed;
        Task<Receipt> PerformAsync(Candidate action, Action<double> dispatched, CancellationToken ct);
        Task<byte[]> CaptureWindowAsync(CancellationToken ct);
    }

    internal interface IDecider
    {
        string Name { get; }
        Task<Decision> ChooseAsync(string words, Tree tree, IReadOnlyList<Candidate> candidates, CancellationToken ct);
        Task<bool> CheckAsync(string question, object state, CancellationToken ct);
    }
}
