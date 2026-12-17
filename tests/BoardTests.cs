using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace Octus
{
    internal static partial class Tests
    {
        // A chessboard painted as one surface, like the ones on web sites: Windows reports no squares or pieces.
        sealed class Board : FrameworkElement
        {
            const double Size = 80;
            string[] rows = { "rnbqkbnr", "pppppppp", "........", "........", "........", "........", "PPPPPPPP", "RNBQKBNR" };
            readonly System.Collections.Generic.Queue<string> replies = new(new[] { "e7e5", "b8c6", "g8f6" });
            readonly Action<string> moved;
            Point? picked;
            public Board(Action<string> moved, bool middle)
            {
                if (middle) { rows = new[] { "r....rk.", ".pp.qppp", "p.np.n..", "..b.p.B.", "..B.P.b.", "P.NP.N..", ".PP.QPPP", "R....RK." }; rows[5] = "..NP.N.."; rows[6] = "PPP.QPPP"; replies.Clear(); }
                this.moved = moved; Width = Height = Size * 8; }

            char this[int x, int y]
            {
                get => rows[y][x];
                set => rows[y] = rows[y].Substring(0, x) + value + rows[y].Substring(x + 1);
            }

            void Move(int x, int y, int toX, int toY) { this[toX, toY] = this[x, y]; this[x, y] = '.'; InvalidateVisual(); }

            protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
            {
                var p = e.GetPosition(this);
                int x = (int)(p.X / Size), y = (int)(p.Y / Size);
                if (x < 0 || y < 0 || x > 7 || y > 7) return;
                if (char.IsUpper(this[x, y])) picked = new Point(x, y);
                else if (picked is Point from)
                {
                    char moving = this[(int)from.X, (int)from.Y];
                    Move((int)from.X, (int)from.Y, x, y);
                    if (moving == 'K' && x - from.X == 2) Move(7, y, 5, y);
                    moved("" + (char)('a' + from.X) + (8 - from.Y) + (char)('a' + x) + (8 - y));
                    picked = null;
                    if (replies.Count > 0)
                    {
                        string r = replies.Dequeue();
                        var later = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
                        later.Tick += (s, a) => { later.Stop(); Move(r[0] - 'a', '8' - r[1], r[2] - 'a', '8' - r[3]); };
                        later.Start();
                    }
                }
                InvalidateVisual();
            }

            protected override void OnRender(DrawingContext d)
            {
                const string pieces = "KQRBNPkqrbnp";
                for (int y = 0; y < 8; y++)
                    for (int x = 0; x < 8; x++)
                    {
                        bool light = (x + y) % 2 == 0, on = picked == new Point(x, y);
                        d.DrawRectangle(new SolidColorBrush(on ? Color.FromRgb(246, 246, 105) : light ? Color.FromRgb(238, 238, 210) : Color.FromRgb(118, 150, 86)),
                            null, new Rect(x * Size, y * Size, Size, Size));
                        int i = pieces.IndexOf(this[x, y]);
                        if (i < 0) continue;
                        var glyph = new FormattedText(((char)(0x265A + i % 6)).ToString(), CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                            new Typeface("Segoe UI Symbol"), 58, i < 6 ? Brushes.White : Brushes.Black, 1);
                        var shape = glyph.BuildGeometry(new Point(x * Size + (Size - glyph.Width) / 2, y * Size + (Size - glyph.Height) / 2));
                        d.DrawGeometry(i < 6 ? Brushes.White : Brushes.Black, new Pen(Brushes.Black, 1.2), shape);
                    }
            }
        }

        internal static void BoardWindow(bool middle)
        {
            var status = new System.Windows.Controls.TextBlock { Text = "Last move: none", FontSize = 14 };
            var panel = new System.Windows.Controls.StackPanel();
            panel.Children.Add(status);
            panel.Children.Add(new Board(m => status.Text = "Last move: " + m, middle));
            var window = new Window { Title = "Sample chess", SizeToContent = SizeToContent.WidthAndHeight, Content = panel, Topmost = true };
            window.Loaded += (s, e) => window.Activate();
            var expire = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMinutes(4) };
            expire.Tick += (s, e) => window.Close();
            expire.Start();
            new Application().Run(window);
        }

        static void ChessTests()
        {
            string Said(string words) { var s = Spoken.Parse(words); return s == null ? "-" : s.Castle > 0 ? "O" + s.Castle : "" + s.Piece + s.From + ">" + s.To; }
            foreach (var (words, want) in new[]
            {
                ("e2 to e4", "?e2>e4"), ("E2, E4.", "?e2>e4"), ("e2e4", "?e2>e4"), ("e two to e four", "?e2>e4"), ("de e2 a e4", "?e2>e4"), ("e dos a e cuatro", "?e2>e4"),
                ("Knight to f3.", "N>f3"), ("Nf3", "N>f3"), ("night f3 please", "N>f3"), ("caballo a f3", "N>f3"), ("mueve el alfil a c4, por favor", "B>c4"),
                ("bishop takes f7", "B>f7"), ("knight b to d2", "Nb>d2"), ("torre a d1", "R>d1"), ("rook a to d1", "Ra>d1"), ("e takes d5", "Pe>d5"), ("exd5", "Pe>d5"),
                ("e4", "P>e4"), ("peón a e4", "P>e4"), ("reina por d5", "Q>d5"), ("castle", "O3"), ("castle kingside", "O1"), ("enroque largo", "O2"), ("Enroque corto.", "O1"),
                ("open chess", "-"), ("is knight to f3 good?", "-"), ("what about e4", "-"), ("I moved to apartment b4 yesterday", "-"), ("e4 e4", "-"), ("stop", "-")
            }) Assert(Said(words) == want, "chess phrase " + words + " gave " + Said(words));

            char[] Fen(string f) => string.Concat(f.Split('/').Reverse().Select(r => string.Concat(r.Select(c => char.IsDigit(c) ? new string('.', c - '0') : c.ToString())))).ToCharArray();
            string Find(string fen, string words, bool white = true) =>
                string.Join(" ", Chess.Moves(Fen(fen), white, Spoken.Parse(words)).Select(m => Chess.Name(m.from) + Chess.Name(m.to)));
            const string start = "rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR";
            Assert(Find(start, "knight to f3") == "g1f3" && Find(start, "e4") == "e2e4" && Find(start, "e5", false) == "e7e5" && Find(start, "knight f6", false) == "g8f6" &&
                Find(start, "bishop c4") == "" && Find(start, "e2 e5") == "", "opening moves");
            Assert(Find("4k3/8/8/8/8/8/3P4/RN2KN1R", "knight to d2") == "" && Find("4k3/8/8/8/8/5N2/8/RN2K2R", "knight to d2") == "b1d2 f3d2" &&
                Find("4k3/8/8/8/8/5N2/8/RN2K2R", "knight b to d2") == "b1d2", "two knights");
            Assert(Find("4r1k1/8/8/8/8/4N3/8/4K3", "knight to d5") == "" && Find("4k3/8/8/3pP3/8/8/8/4K3", "e takes d6") == "e5d6", "pins and en passant");
            Assert(Find("r3k2r/8/8/8/8/8/8/R3K2R", "castle") == "e1g1 e1c1" && Find("r3k2r/8/8/8/8/8/8/R3K2R", "castle queenside", false) == "e8c8" &&
                Find("4kr2/8/8/8/8/8/8/R3K2R", "castle") == "e1c1", "castling");
        }

        sealed class Positions : IAgentBrain
        {
            public string Id => inner.Id;
            readonly IAgentBrain inner;
            public Positions(IAgentBrain inner) { this.inner = inner; }
            public async Task<AgentStep> NextAsync(object observation, Picture picture, CancellationToken ct)
            {
                var step = await inner.NextAsync(observation, picture, ct);
                string Square(int[] at)
                {
                    if (at == null || picture == null) return "-";
                    // The board is 640 units wide at the left edge of the window, below one line of text.
                    var p = picture.ToScreen(at[0], at[1]);
                    var board = System.Windows.Automation.AutomationElement.FromPoint(p);
                    return at[0] + "," + at[1] + " (" + (board == null ? "nothing" : board.Current.ControlType.ProgrammaticName + " " + board.Current.Name) + ")";
                }
                Console.WriteLine("      " + step.Action + " at " + Square(step.At) + " then " + Square(step.Then) + " picture " +
                    (picture == null ? "none" : picture.Width + "x" + picture.Height) + " last " + step.Last);
                return step;
            }
            public void Dispose() => inner.Dispose();
        }

        // Three spoken-style moves, each a new request like in a real game.
        static async Task BoardLive(bool local = false, bool middle = false)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(4));
            var ct = limit.Token;
            using var form = Process.Start(new ProcessStartInfo(typeof(Tests).Assembly.Location, "--fixture-board" + (middle ? " --middle" : "")) { UseShellExecute = false });
            try
            {
                for (int i = 0; i < 50 && form.MainWindowHandle == IntPtr.Zero; i++) { await Task.Delay(100, ct); form.Refresh(); }
                Assert(Input.Activate(form.MainWindowHandle), "sample board in front");
                await Task.Delay(400, ct);
                string Status()
                {
                    var root = System.Windows.Automation.AutomationElement.FromHandle(form.MainWindowHandle);
                    return root.FindFirst(System.Windows.Automation.TreeScope.Descendants, new System.Windows.Automation.PropertyCondition(
                        System.Windows.Automation.AutomationElement.ControlTypeProperty, System.Windows.Automation.ControlType.Text)).Current.Name;
                }
                if (local)
                {
                    var player = new ChessPlayer();
                    async Task Move(string words, string move)
                    {
                        double at = Time.Now;
                        var played = player.Play(form.MainWindowHandle, Spoken.Parse(words), ct);
                        double done = Time.Now;
                        bool? check = played?.Clicked == true ? await player.CheckAsync(played, ct) : null;
                        Console.WriteLine("Local: " + words + " -> " + (played?.Say ?? "left to the assistant") + ", clicked after " + Time.Ms(done - at) + " ms, check " + check + ". " + Status());
                        Assert(move == null ? played?.Clicked != true : check == true && Status() == "Last move: " + move, "local move " + words);
                        await Task.Delay(1500, ct);
                    }
                    if (middle)
                    {
                        Assert(player.Play(form.MainWindowHandle, Spoken.Parse("bishop takes f7"), ct) == null && player.Puzzled, "unknown pieces are left to the assistant");
                        double at = Time.Now;
                        bool learned = await player.LearnAsync(form.MainWindowHandle, LiveAssistant, ct);
                        Console.WriteLine("Local: " + LiveAssistant.Name + " named the pieces: " + learned + " after " + Time.Ms(Time.Now - at) + " ms");
                        Assert(learned, "the pieces are learned in the middle of a game");
                        await Move("bishop takes f7", "c4f7");
                        await Move("a2 a3", "a2a3");
                        return;
                    }
                    await Move("e2 to e4", "e2e4");
                    await Move("Knight to f3.", "g1f3");
                    await Move("mueve el alfil a c4", "f1c4");
                    await Move("knight to e4", null);  // own pawn there
                    await Move("queen to h5", null);   // blocked
                    await Move("enroque corto", "e1g1");
                    await Move("rook to e1", "f1e1");
                    var stuck = new ChessPlayer.Played(form.MainWindowHandle, Chess.Number("a2"), Chess.Number("a3"), "", true);
                    Assert(await player.CheckAsync(stuck, ct) == false, "a piece that did not move is noticed");
                    return;
                }
                var past = new System.Collections.Generic.List<string>();
                bool right = true;
                foreach (var (words, move) in new[] { ("e2 to e4", "e2e4"), ("knight to f3", "g1f3"), ("mueve el alfil a c4", "f1c4") })
                {
                    var started = Time.Now;
                    double made = 0;
                    using var session = LiveAssistant.CreateAgent();
                    session.Start();
                    var brain = new Positions(session);
                    var watch = Task.Run(async () =>
                    {
                        while (made == 0 && !ct.IsCancellationRequested && Time.Now - started < 40000)
                        {
                            var root = System.Windows.Automation.AutomationElement.FromHandle(form.MainWindowHandle);
                            if (root.FindFirst(System.Windows.Automation.TreeScope.Descendants, new System.Windows.Automation.PropertyCondition(
                                System.Windows.Automation.AutomationElement.NameProperty, "Last move: " + move)) != null) made = Time.Now;
                            else await Task.Delay(40);
                        }
                    });
                    var r = await new Agent(new OnlyWindow(new Desktop(), form.MainWindowHandle), brain, (c, t) => Task.FromResult(true),
                        p => { if (p.Phase == "Acting") Console.WriteLine("    " + Time.Ms(Time.Now - started) + " ms " + p.Detail); }, recent: past.ToArray())
                        .RunAsync(Source.Typed, Say(words), ct);
                    double end = Time.Now;
                    await Task.WhenAny(watch, Task.Delay(1000));
                    Console.WriteLine("Board: " + words + " -> " + (made > 0 ? "moved at " + Time.Ms(made - started) + " ms" : "NOT MOVED") + ", ready again at " +
                        Time.Ms(end - started) + " ms, " + r.Metric.Steps + " steps, " + r.Metric.Outcome + ". " + r.Description);
                    right &= made > 0;
                    made = -1;
                    past.Add(words);
                    await Task.Delay(1800, ct); // the other side moves
                }
                Assert(right, "all three moves were made");
            }
            finally { if (!form.HasExited) form.Kill(); }
        }
    }
}
