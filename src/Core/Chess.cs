using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Octus
{
    // A window picture in memory. It is only used on this PC.
    internal sealed class Pixels
    {
        public readonly byte[] Data; // blue, green, red
        public readonly int Width, Height, Stride;
        public readonly Box Area;    // on the screen, one pixel for one pixel
        public Pixels(byte[] data, int width, int height, int stride, Box area)
        { Data = data; Width = width; Height = height; Stride = stride; Area = area; }

        public (int r, int g, int b) At(double x, double y)
        {
            int i = Math.Max(0, Math.Min(Height - 1, (int)y)) * Stride + Math.Max(0, Math.Min(Width - 1, (int)x)) * 3;
            return (Data[i + 2], Data[i + 1], Data[i]);
        }
        public static int Light((int r, int g, int b) c) => (c.r * 77 + c.g * 151 + c.b * 28) >> 8;
    }

    // Where the board is in the picture.
    internal sealed record Squares(double X, double Y, double Size)
    {
        // Finds eight by eight squares of alternating colour from their evenly spaced edges.
        public static Squares Find(Pixels p)
        {
            var light = new byte[p.Width * p.Height];
            for (int y = 0; y < p.Height; y++)
                for (int x = 0, i = y * p.Stride; x < p.Width; x++, i += 3)
                    light[y * p.Width + x] = (byte)((p.Data[i + 2] * 77 + p.Data[i + 1] * 151 + p.Data[i] * 28) >> 8);
            var columns = new int[p.Width];
            var rows = new int[p.Height];
            for (int y = 1; y < p.Height - 1; y++)
                for (int x = 1, i = y * p.Width + 1; x < p.Width - 1; x++, i++)
                {
                    if (Math.Abs(light[i + 1] - light[i - 1]) > 12) columns[x]++;
                    if (Math.Abs(light[i + p.Width] - light[i - p.Width]) > 12) rows[y]++;
                }
            Squares best = null;
            double top = 0;
            var down = Combs(rows);
            foreach (var (x, sx, px) in Combs(columns))
                foreach (var (y, sy, py) in down)
                {
                    if (Math.Abs(sx - sy) > 1.2) continue;
                    var g = new Squares(x - sx, y - sy, (sx + sy) / 2);
                    int score = g.Score(p);
                    // The edge of a piece can pass for a line, so between equal boards the stronger lines win.
                    if (score >= 54 && score + px + py > top) { top = score + px + py; best = g; }
                }
            return best;
        }

        // Seven inner lines with equal gaps.
        static List<(double first, double gap, double power)> Combs(int[] edges)
        {
            var lines = Enumerable.Range(2, Math.Max(0, edges.Length - 4))
                .Where(i => edges[i] >= 170 && edges[i] >= edges[i - 1] && edges[i] > edges[i + 1] && edges[i] >= edges[i - 2] && edges[i] >= edges[i + 2])
                .OrderByDescending(i => edges[i]).Take(90).OrderBy(i => i).ToArray();
            var found = new List<(double, double, double)>();
            for (int a = 0; a < lines.Length; a++)
                for (int b = a + 1; b < lines.Length; b++)
                {
                    double gap = lines[b] - lines[a];
                    if (gap < 28) continue;
                    if (gap > 220) break;
                    int last = lines[b], k = 2;
                    var set = new List<int> { lines[a], lines[b] };
                    for (; k < 7; k++)
                    {
                        double want = last + gap;
                        int near = -1;
                        foreach (int l in lines) if (Math.Abs(l - want) <= 2.5 && (near < 0 || Math.Abs(l - want) < Math.Abs(near - want))) near = l;
                        if (near < 0) break;
                        last = near;
                        set.Add(near);
                        gap = (last - lines[a]) / (double)k;
                    }
                    if (k < 7) continue;
                    // The line that fits all seven best, so one rounded position does not shift the board.
                    double middle = set.Average(), slope = set.Select((l, i) => (i - 3) * (l - middle)).Sum() / 28;
                    found.Add((middle - 3 * slope, slope, set.Sum(l => Math.Min(edges[l], slope * 8)) / (slope * 8)));
                }
            return found;
        }

        // Squares whose corners have the colour a chessboard needs there. The bottom right one is light.
        public int Score(Pixels p)
        {
            if (X < -3 || Y < -3 || X + 8 * Size > p.Width + 3 || Y + 8 * Size > p.Height + 3) return 0;
            var tone = new int[64];
            for (int i = 0; i < 64; i++) tone[i] = Pixels.Light(Back(p, i % 8, i / 8));
            int Middle(int parity) => tone.Where((_, i) => (i % 8 + i / 8) % 2 == parity).OrderBy(t => t).ElementAt(16);
            int bright = Middle(0), dark = Middle(1);
            if (bright - dark < 14) return 0;
            return tone.Where((t, i) => Math.Abs(t - ((i % 8 + i / 8) % 2 == 0 ? bright : dark)) < Math.Abs(t - ((i % 8 + i / 8) % 2 == 0 ? dark : bright))).Count();
        }

        // The colour behind a piece: the middle one of many points along the edges. Coordinates and handles cover only a few of them.
        public (int r, int g, int b) Back(Pixels p, int column, int row)
        {
            double x = X + column * Size, y = Y + row * Size, near = Size * 0.045, far = Size * 0.955;
            var c = new (int r, int g, int b)[28];
            for (int i = 0; i < 7; i++)
            {
                double along = Size * (0.14 + 0.12 * i);
                c[4 * i] = p.At(x + along, y + near);
                c[4 * i + 1] = p.At(x + along, y + far);
                c[4 * i + 2] = p.At(x + near, y + along);
                c[4 * i + 3] = p.At(x + far, y + along);
            }
            return c.OrderBy(Pixels.Light).ElementAt(14);
        }

        public Box Square(Pixels p, int column, int row) =>
            new Box(p.Area.X + (int)(X + (column + 0.5) * Size), p.Area.Y + (int)(Y + (row + 0.5) * Size), 1, 1);
    }

    // The outline and brightness of what stands on one square.
    internal sealed class Figure
    {
        const int N = 14;
        public readonly double[] Cover = new double[N * N], Ink = new double[N * N];
        public double Full, Tone;
        public bool Taken => Full > 0.12;

        public static Figure[] All(Pixels p, Squares g) => Enumerable.Range(0, 64).Select(i => Read(p, g, i % 8, i / 8)).ToArray();

        static Figure Read(Pixels p, Squares g, int column, int row)
        {
            var look = new Figure();
            var back = g.Back(p, column, row);
            double cell = g.Size * 0.8 / N, ink = 0;
            for (int cy = 0; cy < N; cy++)
                for (int cx = 0; cx < N; cx++)
                {
                    double cover = 0, tone = 0;
                    for (int k = 0; k < 9; k++)
                    {
                        var c = p.At(g.X + (column + 0.1) * g.Size + (cx + (k % 3 + 0.5) / 3) * cell, g.Y + (row + 0.1) * g.Size + (cy + (k / 3 + 0.5) / 3) * cell);
                        if (Math.Abs(c.r - back.r) + Math.Abs(c.g - back.g) + Math.Abs(c.b - back.b) < 36) continue;
                        cover += 1 / 9.0;
                        tone += Pixels.Light(c) / 255.0 / 9;
                    }
                    look.Cover[cy * N + cx] = cover;
                    look.Ink[cy * N + cx] = tone;
                    look.Full += cover / (N * N);
                    ink += tone / (N * N);
                }
            look.Tone = look.Full > 0 ? ink / look.Full : 0;
            return look;
        }

        public double Far(Figure other)
        {
            double sum = 0;
            for (int i = 0; i < N * N; i++) sum += Math.Abs(Cover[i] - other.Cover[i]) + Math.Abs(Ink[i] - other.Ink[i]);
            return sum / (N * N);
        }

        public static Figure Mean(IEnumerable<Figure> all)
        {
            var list = all.ToArray();
            var mean = new Figure { Full = list.Average(l => l.Full), Tone = list.Average(l => l.Tone) };
            for (int i = 0; i < N * N; i++) { mean.Cover[i] = list.Average(l => l.Cover[i]); mean.Ink[i] = list.Average(l => l.Ink[i]); }
            return mean;
        }
    }

    internal sealed record Spoken(char Piece, string From, string To, int Castle) // Castle: 1 short, 2 long, 3 unclear
    {
        static readonly Dictionary<string, string> Words = new()
        {
            ["one"] = "1", ["two"] = "2", ["three"] = "3", ["four"] = "4", ["five"] = "5", ["six"] = "6", ["seven"] = "7", ["eight"] = "8",
            ["uno"] = "1", ["dos"] = "2", ["tres"] = "3", ["cuatro"] = "4", ["cinco"] = "5", ["seis"] = "6", ["siete"] = "7", ["ocho"] = "8",
            ["knight"] = "N", ["night"] = "N", ["horse"] = "N", ["caballo"] = "N", ["bishop"] = "B", ["alfil"] = "B", ["rook"] = "R", ["torre"] = "R",
            ["queen"] = "Q", ["dama"] = "Q", ["reina"] = "Q", ["king"] = "K", ["rey"] = "K", ["pawn"] = "P", ["peon"] = "P",
            ["takes"] = ">", ["take"] = ">", ["captures"] = ">", ["capture"] = ">", ["come"] = ">", ["captura"] = ">", ["toma"] = ">", ["por"] = ">",
            ["to"] = ">", ["x"] = ">", ["into"] = ">", ["al"] = ">", ["hasta"] = ">"
        };
        static readonly HashSet<string> Filler = new()
        {
            "please", "favor", "move", "mueve", "mover", "muevo", "my", "mi", "the", "el", "la", "play", "juega", "now", "ahora", "ok", "okay", "from", "de",
            "desde", "and", "then", "on", "en", "square", "casilla", "pon", "put", "lleva"
        };

        // Only a phrase that is nothing but a move counts. Everything else goes the normal way.
        public static Spoken Parse(string words)
        {
            string s = Text.Fold(words);
            if (s.Length == 0 || s.Length > 70) return null;
            var castle = Regex.Match(s, @"^(?:please |ok |okay |now |ahora )?(?:castle|castles|castling|enroque|enroca|enrocar|haz enroque|haz el enroque)(?: (?:to the |on the |el |del |al |lado )*(kingside|king side|king|short|corto|rey|de rey|queenside|queen side|queen|long|largo|dama|reina))?(?: side)?(?: please| por favor)?$");
            if (castle.Success)
            {
                string side = castle.Groups[1].Value;
                return new Spoken('K', null, null, side.Length == 0 ? 3 : Regex.IsMatch(side, "queen|long|largo|dama|reina") ? 2 : 1);
            }
            s = Regex.Replace(s, @"\bpor favor\b", "please");
            s = Regex.Replace(s, @"\b([nbrqk])(x?)([a-h][1-8])\b", m => " " + m.Groups[1].Value.ToUpperInvariant() + " " + m.Groups[3].Value); // Nf3
            s = Regex.Replace(s, @"\b([a-h])x([a-h][1-8])\b", "$1 > $2");
            s = Regex.Replace(s, @"\b([a-h][1-8])x?([a-h][1-8])\b", "$1 $2");
            var parts = s.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(w => Words.TryGetValue(w, out var v) ? v : w).ToList();
            for (int i = 0; i + 1 < parts.Count; i++) // "e 4"
                if (Regex.IsMatch(parts[i], "^[a-h]$") && Regex.IsMatch(parts[i + 1], "^[1-8]$")) { parts[i] += parts[i + 1]; parts.RemoveAt(i + 1); }
            // In Spanish "a" means to. It is the a-file only before "to" or "takes".
            parts = parts.Where((w, i) => !Filler.Contains(w) && !(w == "a" && (i + 1 >= parts.Count || parts[i + 1] != ">"))).Where(w => w != ">").ToList();
            var match = Regex.Match(string.Join(" ", parts), "^(?:([NBRQKP]) )?(?:([a-h][1-8]?) )?([a-h][1-8])$");
            if (!match.Success) return null;
            string from = match.Groups[2].Success ? match.Groups[2].Value : null;
            char piece = match.Groups[1].Success ? match.Groups[1].Value[0] : from?.Length == 2 ? '?' : 'P';
            return from == match.Groups[3].Value ? null : new Spoken(piece, from, match.Groups[3].Value, 0);
        }
    }

    // Reads positions after seeing the pieces once. Squares are numbered file + 8 * rank from a1. White pieces are capitals.
    internal sealed class Chess
    {
        readonly Dictionary<string, Figure> known = new();
        bool? whiteBelow;
        public bool Knows => known.Count > 0;

        int Place(int square) => whiteBelow == true ? square % 8 + 8 * (7 - square / 8) : 7 - square % 8 + 8 * (square / 8);
        public (int column, int row) Where(int square) { int i = Place(square); return (i % 8, i / 8); }
        public static int Number(string name) => name[0] - 'a' + 8 * (name[1] - '1');
        public static string Name(int square) => "" + (char)('a' + square % 8) + (char)('1' + square / 8);

        // The whole position, or null when it can't be read with certainty.
        public char[] Read(Figure[] looks)
        {
            var pieces = Knows ? Match(looks) : null;
            if (pieces == null)
            {
                pieces = Opening(looks);
                if (pieces == null || !Learn(looks, pieces)) return null;
            }
            Side(looks);
            return whiteBelow.HasValue ? Enumerable.Range(0, 64).Select(s => pieces[Place(s)]).ToArray() : null;
        }

        // Which pieces are white can be told from their brightness, without knowing the pieces.
        public bool?[] Colours(Figure[] looks)
        {
            var taken = looks.Where(l => l.Taken).ToArray();
            if (taken.Length < 2) return null;
            double low = taken.Min(l => l.Tone), high = taken.Max(l => l.Tone);
            if (high - low < 0.2) return null;
            return looks.Select(l => l.Taken ? l.Tone > (low + high) / 2 : (bool?)null).ToArray();
        }

        public bool Side(Figure[] looks)
        {
            var colours = Colours(looks);
            if (colours != null && colours.Count(c => c.HasValue) >= 20)
            {
                double Row(bool white) => colours.Select((c, i) => (c, i)).Where(x => x.c == white).Select(x => (double)(x.i / 8)).DefaultIfEmpty(3.5).Average();
                double gap = Row(true) - Row(false);
                if (Math.Abs(gap) > 1) whiteBelow = gap > 0;
            }
            return whiteBelow.HasValue;
        }
        public bool WhiteBelow => whiteBelow == true;

        // In the first moves nearly every piece is still at home.
        char[] Opening(Figure[] looks)
        {
            if (looks.Where((l, i) => l.Taken && (i < 16 || i >= 48)).Count() < 30 || looks.Count(l => l.Taken) > 32 || !Side(looks)) return null;
            var pieces = Enumerable.Repeat('.', 64).ToArray();
            const string home = "RNBQKBNRPPPPPPPP................................pppppppprnbqkbnr";
            for (int s = 0; s < 64; s++) if (looks[Place(s)].Taken) pieces[Place(s)] = home[s] == '.' ? '?' : home[s];
            return pieces;
        }

        // '?' marks a piece that is not identified yet.
        public bool Learn(Figure[] looks, char[] pieces, bool? white = null)
        {
            var old = known.ToArray();
            if (!Fits(looks, pieces))
            {
                // What was known before is still useful.
                known.Clear();
                foreach (var k in old) known[k.Key] = k.Value;
                return false;
            }
            if (white.HasValue) whiteBelow = white;
            return true;
        }

        bool Fits(Figure[] looks, char[] pieces)
        {
            var colours = Colours(looks);
            if (colours == null) return false;
            for (int i = 0; i < 64; i++)
            {
                if (looks[i].Taken != (pieces[i] != '.')) return false;
                if (pieces[i] != '.' && pieces[i] != '?' && colours[i] != char.IsUpper(pieces[i])) return false;
            }
            known.Clear();
            var all = Enumerable.Range(0, 64).Where(i => pieces[i] != '.' && pieces[i] != '?').ToArray();
            foreach (var group in all.GroupBy(i => pieces[i] + ((i % 8 + i / 8) % 2).ToString())) known[group.Key] = Figure.Mean(group.Select(i => looks[i]));
            // A wrong name would not look like the others that carry it.
            var again = Match(looks);
            if (again == null || all.Any(i => again[i] != pieces[i])) return false;
            for (int i = 0; i < 64; i++) pieces[i] = again[i];
            return true;
        }

        char[] Match(Figure[] looks)
        {
            var pieces = new char[64];
            for (int i = 0; i < 64; i++)
            {
                pieces[i] = '.';
                if (!looks[i].Taken) continue;
                string shade = ((i % 8 + i / 8) % 2).ToString();
                var order = known.Keys.GroupBy(k => k[0]).Select(g => (piece: g.Key, far: looks[i].Far(known.TryGetValue(g.Key + shade, out var same) ? same : known[g.First()])))
                    .OrderBy(x => x.far).ToArray();
                if (order[0].far > 0.2 || (order.Length > 1 && order[0].far > order[1].far * 0.85)) return null;
                pieces[i] = order[0].piece;
            }
            return pieces.Count(c => c == 'K') == 1 && pieces.Count(c => c == 'k') == 1 && pieces.Count(c => c == 'P') <= 8 && pieces.Count(c => c == 'p') <= 8 ? pieces : null;
        }

        // Legal moves that fit what was said, for the side at the bottom.
        public static (int from, int to)[] Moves(char[] board, bool white, Spoken said)
        {
            bool Mine(char c) => c != '.' && char.IsUpper(c) == white;
            if (said.Castle > 0)
            {
                int king = white ? 4 : 60;
                if (board[king] != (white ? 'K' : 'k') || Attacked(board, king, !white)) return new (int, int)[0];
                char rook = white ? 'R' : 'r';
                var ways = new List<(int, int)>();
                if ((said.Castle & 1) != 0 && board[king + 1] == '.' && board[king + 2] == '.' && board[king + 3] == rook &&
                    !Attacked(board, king + 1, !white) && !Attacked(board, king + 2, !white)) ways.Add((king, king + 2));
                if ((said.Castle & 2) != 0 && board[king - 1] == '.' && board[king - 2] == '.' && board[king - 3] == '.' && board[king - 4] == rook &&
                    !Attacked(board, king - 1, !white) && !Attacked(board, king - 2, !white)) ways.Add((king, king - 2));
                return ways.ToArray();
            }
            int to = Number(said.To);
            if (said.Piece == 'K' && board[white ? 4 : 60] == (white ? 'K' : 'k') && (to == (white ? 6 : 62) || to == (white ? 2 : 58)))
                return Moves(board, white, new Spoken('K', null, null, to % 8 == 6 ? 1 : 2));
            if (Mine(board[to])) return new (int, int)[0];
            return Enumerable.Range(0, 64).Where(from => Mine(board[from]) && (said.Piece == '?' || char.ToUpperInvariant(board[from]) == said.Piece) &&
                (said.From == null || Name(from).StartsWith(said.From)) && Reaches(board, from, to, false) && Safe(board, from, to, white)).Select(from => (from, to)).ToArray();
        }

        static bool Safe(char[] board, int from, int to, bool white)
        {
            var after = (char[])board.Clone();
            if (char.ToUpperInvariant(board[from]) == 'P' && from % 8 != to % 8 && board[to] == '.') after[to % 8 + 8 * (from / 8)] = '.';
            after[to] = after[from];
            after[from] = '.';
            return !Attacked(after, Array.IndexOf(after, white ? 'K' : 'k'), !white);
        }

        static bool Attacked(char[] board, int square, bool byWhite) => square >= 0 &&
            Enumerable.Range(0, 64).Any(i => board[i] != '.' && char.IsUpper(board[i]) == byWhite && Reaches(board, i, square, true));

        static bool Reaches(char[] board, int from, int to, bool attack)
        {
            int dx = to % 8 - from % 8, dy = to / 8 - from / 8, ax = Math.Abs(dx), ay = Math.Abs(dy);
            if (from == to) return false;
            bool Free()
            {
                int step = Math.Sign(dx) + 8 * Math.Sign(dy);
                for (int i = from + step; i != to; i += step) if (board[i] != '.') return false;
                return true;
            }
            switch (char.ToUpperInvariant(board[from]))
            {
                case 'N': return ax * ay == 2;
                case 'K': return ax <= 1 && ay <= 1;
                case 'B': return ax == ay && Free();
                case 'R': return (dx == 0 || dy == 0) && Free();
                case 'Q': return (dx == 0 || dy == 0 || ax == ay) && Free();
                case 'P':
                    bool white = char.IsUpper(board[from]);
                    int up = white ? 1 : -1;
                    if (ax == 1 && dy == up)
                        return attack || board[to] != '.' || (from / 8 == (white ? 4 : 3) && board[from + dx] == (white ? 'p' : 'P')); // en passant
                    return !attack && dx == 0 && board[to] == '.' && (dy == up || (dy == 2 * up && from / 8 == (white ? 1 : 6) && board[from + 8 * up] == '.'));
                default: return false;
            }
        }
    }
}
