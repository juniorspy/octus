using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Octus
{
    // Marks and writing on a click-through layer above the screen. Nothing here touches the app below it.
    internal sealed record Mark(string Target, int[] At, int[] Area, string Shape, string Text);
    internal sealed record Spot(Box Bounds, string Shape, string Text, string Id);

    internal interface IGlass
    {
        bool HasSketch { get; }
        void Show(Spot[] spots, Box[] others);
        Task InkAsync(Stroke stroke, Picture frame, CancellationToken ct);
        void Clear(bool sketch);
    }

    internal static class Guide
    {
        internal const int MaxMarks = 6;
        static readonly string[] Shapes = { "circle", "box", "arrow", "underline", "cross" };
        static readonly Regex Asks = new(@"^(?:oye |hey |por favor |please |me |puedes |podrias |can you |could you )*" +
            @"(?:como |donde |ensena\w* |explica\w* |senala\w* |apunta\w* |ayudame a |how |where |teach |point |help me |show me (?:how|where) |" +
            @"(?:muestrame|dime) (?:como|donde) )", RegexOptions.CultureInvariant);

        // Questions about how or where go to the assistant, not to the File Explorer commands.
        public static bool Question(string words) => Asks.IsMatch(Text.Fold(words) + " ");

        public static Mark[] Parse(object value)
        {
            if (value is string || !(value is IEnumerable list)) return null;
            var marks = new List<Mark>();
            foreach (var item in list)
            {
                if (!(item is IDictionary<string, object> o) || marks.Count == MaxMarks) return null;
                string shape = o.Str("shape"), target = o.Str("target");
                marks.Add(new Mark(target.Length == 0 ? null : target, Drawing.Numbers(o.Get("at"), 2), Drawing.Numbers(o.Get("area"), 4),
                    Shapes.Contains(shape) ? shape : "circle", Text.Clean(o.Str("text"), 120)));
            }
            return marks.ToArray();
        }

        public static Spot[] Place(Mark[] marks, Scene scene) => (marks ?? new Mark[0]).Select(mark =>
        {
            if (mark.Target != null)
            {
                var item = scene.Find(mark.Target) ?? scene.Shell.FirstOrDefault(i => i.Key == mark.Target) ?? throw new OctusException("stale", "That control id is not listed.");
                return new Spot(Tight(item), mark.Shape, mark.Text, item.Id);
            }
            if (scene.Picture == null)
                throw new OctusException("blocked_step", scene.PictureNote.Length > 0 ? scene.PictureNote : "Give a target id, or use look first.");
            if (mark.Area == null && mark.At == null) throw new OctusException("bad_step", "Each mark needs target, at or area.");
            var box = scene.Picture.ToScreen(mark.Area ?? new[] { mark.At[0], mark.At[1], 0, 0 });
            if (mark.Area == null) box = new Box(box.X - 22, box.Y - 22, 44, 44);
            box = Drawing.Overlap(box, scene.Picture.Area);
            if (box.Width < 4 || box.Height < 4) throw new OctusException("bad_step", "A mark is outside the latest picture.");
            return new Spot(box, mark.Shape, mark.Text, null);
        }).ToArray();

        // Windows often reports a tick box as wide as its whole row. The mark should hug the box and its words.
        internal static Box Tight(Item item)
        {
            var b = item.Bounds;
            if (item.Role != "CheckBox" && item.Role != "RadioButton") return b;
            return new Box(b.X, b.Y, Math.Min(b.Width, (int)(b.Height * (1.8 + 0.55 * item.Label.Length))), b.Height);
        }

        public static Box[] Others(Spot[] spots, Scene scene) =>
            scene.Items.Concat(scene.Shell).Where(i => i.Role != "Document" && spots.All(s => s.Id != i.Id)).Select(i => i.Bounds).ToArray();

        // The network name, battery level and similar details are not needed to point at an icon.
        internal static string TrayName(string name)
        {
            string line = Text.Clean((name ?? "").Split('\r', '\n')[0], 60), first = line.Split(' ')[0];
            return first == "Show" || first == "Mostrar" ? line : first;
        }

        // The same marks after the window moved or scrolled.
        public static Spot[] Follow(Spot[] spots, Scene scene) => spots.Select(s =>
        {
            var item = s.Id == null ? null : scene.Items.Concat(scene.Shell).FirstOrDefault(i => i.Id == s.Id);
            return item == null ? s : s with { Bounds = Tight(item) };
        }).ToArray();

        // Plain text is left out, because clocks and counters would look like something the person did.
        public static string Layout(Scene s) => s.Window + "\n" + s.Title + "\n" +
            string.Join("\n", s.Items.Select(i => i.Role + "|" + i.Label + "|" + i.Focused + "|" + i.Selected + "|" + (i.Editable ? "" : i.Value)));
        public static string Typed(Scene s) => string.Join("\n", s.Items.Where(i => i.Editable).Select(i => i.Value));
    }
}
