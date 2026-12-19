using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace RevitMCP.Core
{
    /// <summary>
    /// 切塊上圖的純運算：取出內部切線、安排編號位置、產生編號算式（無 Revit 依賴，可離線測試）。
    /// 方法定義於 domain/permit-floor-area-formula.md 第 10.7 節。座標單位 mm，點為 [x, y]。
    /// </summary>
    internal static class AreaPieceLayout
    {
        internal sealed class Segment
        {
            public double[] Start, End;
        }

        internal sealed class Box
        {
            public double X0, Y0, X1, Y1;

            internal static Box Around(double x, double y, double width, double height) =>
                new Box { X0 = x - width / 2, Y0 = y - height / 2, X1 = x + width / 2, Y1 = y + height / 2 };

            internal Box Grown(double by) => new Box { X0 = X0 - by, Y0 = Y0 - by, X1 = X1 + by, Y1 = Y1 + by };

            internal bool Overlaps(Box o) => X0 < o.X1 && o.X0 < X1 && Y0 < o.Y1 && o.Y0 < Y1;
        }

        internal sealed class Label
        {
            public double[] Center;
            /// <summary>放不進塊內時，引線指到的點；null 代表文字就在塊內。</summary>
            public double[] LeaderTo;
            /// <summary>引線轉折點：目標到這裡是 45° 斜線，這裡到文字是水平線。沒有引線時為 null。</summary>
            public double[] Elbow;
            public Box Box;
            /// <summary>附近沒有不會誤讀的位置，需要人工調整。</summary>
            public bool Crowded;
        }

        #region 切線

        private sealed class Track
        {
            public double[] Origin, Direction;
            public List<double[]> Spans = new List<double[]>();

            public double Along(double[] p) => (p[0] - Origin[0]) * Direction[0] + (p[1] - Origin[1]) * Direction[1];
            public double Off(double[] p) => Math.Abs((p[0] - Origin[0]) * Direction[1] - (p[1] - Origin[1]) * Direction[0]);
            public double[] At(double t) => new[] { Origin[0] + Direction[0] * t, Origin[1] + Direction[1] * t };

            public bool Carries(double[] a, double[] b, double tolerance) => Off(a) <= tolerance && Off(b) <= tolerance;
        }

        /// <summary>
        /// 各塊外框扣掉 Area 邊界後剩下的線：相鄰兩塊共用的邊只回傳一次，同一直線上相接的併成一條。
        /// </summary>
        internal static List<Segment> CutLines(List<List<double[]>> loops, IEnumerable<AreaDecomposer.Piece> pieces, double toleranceMm) =>
            CutLines(AreaDecomposer.Boundary.FromPolygons(loops), pieces, toleranceMm);

        /// <summary>弓形只畫弦：弧本身就是邊界線。</summary>
        internal static List<Segment> CutLines(AreaDecomposer.Boundary outline, IEnumerable<AreaDecomposer.Piece> pieces, double toleranceMm)
        {
            var tracks = new List<Track>();
            // 長邊先決定直線方向，短邊才不會把浮點誤差放大到整條線
            foreach (double[][] edge in pieces.SelectMany(p => p.IsSegment
                ? new[] { new[] { p.Vertices[0], p.Vertices[p.Vertices.Count - 1] } } : Edges(p.Vertices)).OrderByDescending(e => Distance(e[0], e[1])))
            {
                double length = Distance(edge[0], edge[1]);
                if (length <= toleranceMm) continue;
                var direction = new[] { (edge[1][0] - edge[0][0]) / length, (edge[1][1] - edge[0][1]) / length };
                // 兩段邊界幾乎共線時會有不只一條符合，取最貼合的，否則扣不掉邊界
                Track track = tracks.Where(t => t.Carries(edge[0], edge[1], toleranceMm)
                    && Math.Abs(t.Direction[0] * direction[1] - t.Direction[1] * direction[0]) < 0.02)
                    .OrderBy(t => Math.Max(t.Off(edge[0]), t.Off(edge[1]))).FirstOrDefault();
                if (track == null) tracks.Add(track = new Track { Origin = edge[0], Direction = direction });
                double a = track.Along(edge[0]), b = track.Along(edge[1]);
                track.Spans.Add(new[] { Math.Min(a, b), Math.Max(a, b) });
            }

            List<double[][]> boundary = outline.Loops.SelectMany(l => l).Where(e => !e.IsArc).Select(e => new[] { e.Start, e.End }).ToList();
            var lines = new List<Segment>();
            foreach (Track track in tracks)
            {
                var blocked = boundary.Where(e => track.Carries(e[0], e[1], toleranceMm))
                    .Select(e => new[] { Math.Min(track.Along(e[0]), track.Along(e[1])), Math.Max(track.Along(e[0]), track.Along(e[1])) }).ToList();
                foreach (double[] span in Subtract(Merge(track.Spans, toleranceMm), Merge(blocked, 0)))
                    if (span[1] - span[0] > 2 * toleranceMm)
                        lines.Add(new Segment { Start = track.At(span[0]), End = track.At(span[1]) });
            }
            return lines;
        }

        private static IEnumerable<double[][]> Edges(List<double[]> loop) =>
            loop.Select((p, i) => new[] { p, loop[(i + 1) % loop.Count] });

        private static double Distance(double[] a, double[] b) =>
            Math.Sqrt((a[0] - b[0]) * (a[0] - b[0]) + (a[1] - b[1]) * (a[1] - b[1]));

        private static List<double[]> Merge(IEnumerable<double[]> spans, double gap)
        {
            var merged = new List<double[]>();
            foreach (double[] span in spans.OrderBy(s => s[0]))
                if (merged.Count > 0 && span[0] <= merged[merged.Count - 1][1] + gap)
                    merged[merged.Count - 1][1] = Math.Max(merged[merged.Count - 1][1], span[1]);
                else merged.Add(new[] { span[0], span[1] });
            return merged;
        }

        private static IEnumerable<double[]> Subtract(List<double[]> spans, List<double[]> blocked)
        {
            foreach (double[] span in spans)
            {
                double from = span[0];
                foreach (double[] b in blocked)
                {
                    if (b[1] <= from || b[0] >= span[1]) continue;
                    if (b[0] > from) yield return new[] { from, b[0] };
                    from = Math.Max(from, b[1]);
                }
                if (from < span[1]) yield return new[] { from, span[1] };
            }
        }

        internal static bool SameLine(Segment a, Segment b, double toleranceMm) =>
            (Distance(a.Start, b.Start) <= toleranceMm && Distance(a.End, b.End) <= toleranceMm)
            || (Distance(a.Start, b.End) <= toleranceMm && Distance(a.End, b.Start) <= toleranceMm);

        /// <summary>圖上的線是否一條不多、一條不少。</summary>
        internal static bool SameLines(List<Segment> expected, List<Segment> actual, double toleranceMm)
        {
            if (expected.Count != actual.Count) return false;
            var rest = new List<Segment>(actual);
            foreach (Segment line in expected)
            {
                int i = rest.FindIndex(r => SameLine(line, r, toleranceMm));
                if (i < 0) return false;
                rest.RemoveAt(i);
            }
            return true;
        }

        #endregion

        #region 編號

        /// <summary>「(1)+(2)+…=合計」；合計直接取自尺寸列式，兩條永遠相同。</summary>
        internal static string NumberFormula(IList<AreaDecomposer.Piece> pieces, Dictionary<AreaDecomposer.Piece, string> letters, string formula) =>
            string.Concat(Names(pieces, 1, letters).Select((name, i) => (pieces[i].Subtract ? "-" : i == 0 ? "" : "+") + name))
            + formula.Substring(formula.LastIndexOf('='));

        /// <summary>各塊在圖上的編號：弓形用全樓層的字母，其餘從 first 起連號。加或減只寫在算式裡。</summary>
        internal static List<string> Names(IEnumerable<AreaDecomposer.Piece> pieces, int first, Dictionary<AreaDecomposer.Piece, string> letters) =>
            pieces.Select(p => "(" + (p.IsSegment ? letters[p] : (first++).ToString(CultureInfo.InvariantCulture)) + ")").ToList();

        private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ";
        private const double LetterRowMm = 500, SameSegmentMm = 1.5;

        /// <summary>
        /// 全樓層的弓形由上到下、由左到右編 A、B…（跳過 I、O；Z 之後是 AA、AB）。
        /// 相鄰 Area 一加一減的是同一塊弓形，共用一個字母；兩邊切法或取位後的尺寸不同就各自編號。
        /// </summary>
        internal static Dictionary<AreaDecomposer.Piece, string> SegmentLetters(IEnumerable<AreaDecomposer.Piece> pieces, int lengthDecimals)
        {
            var groups = new List<List<AreaDecomposer.Piece>>();
            foreach (AreaDecomposer.Piece piece in pieces.Where(p => p.IsSegment))
            {
                List<AreaDecomposer.Piece> group = groups.FirstOrDefault(g => SameSegment(g[0], piece, lengthDecimals));
                if (group == null) groups.Add(group = new List<AreaDecomposer.Piece>());
                group.Add(piece);
            }

            var letters = new Dictionary<AreaDecomposer.Piece, string>();
            Func<List<AreaDecomposer.Piece>, double> top = g => g[0].Vertices.Max(v => v[1]), left = g => g[0].Vertices.Min(v => v[0]);
            List<List<AreaDecomposer.Piece>> rest = groups.OrderByDescending(top).ToList();
            int index = 0;
            while (rest.Count > 0)
            {
                // 高度差不多的算同一列，左右對稱的平面才不會因為差幾 mm 而跳號
                double rowTop = top(rest[0]);
                List<List<AreaDecomposer.Piece>> row = rest.TakeWhile(g => rowTop - top(g) <= LetterRowMm).OrderBy(left).ThenByDescending(top).ToList();
                rest.RemoveRange(0, row.Count);
                foreach (List<AreaDecomposer.Piece> group in row)
                {
                    string letter = Letter(index++);
                    foreach (AreaDecomposer.Piece piece in group) letters[piece] = letter;
                }
            }
            return letters;
        }

        /// <summary>0 → A、23 → Z、24 → AA。</summary>
        internal static string Letter(int index)
        {
            string text = "";
            for (int n = index + 1; n > 0; n = (n - 1) / Alphabet.Length) text = Alphabet[(n - 1) % Alphabet.Length] + text;
            return text;
        }

        private static bool SameSegment(AreaDecomposer.Piece a, AreaDecomposer.Piece b, int lengthDecimals)
        {
            Func<double, decimal> written = mm => Math.Round((decimal)(mm / 1000.0), lengthDecimals, MidpointRounding.AwayFromZero);
            return SameLine(Chord(a), Chord(b), SameSegmentMm)
                   && Distance(PointIn(a.Vertices, 0.5, 1), PointIn(b.Vertices, 0.5, 1)) <= SameSegmentMm
                   && a.DimensionsMm.Select(written).SequenceEqual(b.DimensionsMm.Select(written));
        }

        internal static Segment Chord(AreaDecomposer.Piece segment) =>
            new Segment { Start = segment.Vertices[0], End = segment.Vertices[segment.Vertices.Count - 1] };

        /// <summary>空白，或本來就是編號算式。其他內容可能是人寫的，不能默默蓋掉。</summary>
        internal static bool IsNumberFormula(string text) =>
            string.IsNullOrWhiteSpace(text) || Regex.IsMatch(text, @"^\s*-?\s*\((\d+|[A-Z]{1,2})\)(\s*[+-]\s*\((\d+|[A-Z]{1,2})\))*\s*=\s*\d+(\.\d+)?\s*$");

        /// <summary>視圖中的一塊地方：切塊，或切不了塊的 Area 整圈邊界。</summary>
        internal sealed class Zone
        {
            public List<double[]> Loop;
            /// <summary>夠大，別塊的引線編號放進來也不會被當成這塊的編號。</summary>
            public bool Roomy;
            /// <summary>屬於哪一個 Area；null 代表不分辨。</summary>
            public string Owner;
        }

        internal sealed class LabelRequest
        {
            public AreaDecomposer.Piece Piece;
            public double Width, Height;
            /// <summary>引線水平段從文字框邊緣起算的最短長度。</summary>
            public double Shoulder;
            /// <summary>屬於哪一個 Area，以及編號文字：各 Area 都從 (1) 編起，同號的要分得開。</summary>
            public string Owner, Text;
            public Label Result;
        }

        /// <summary>
        /// 安排全部編號。塊內放得下就放塊內；放不下的最後一起拉引線：只能落在所有 Area 之外，或夠大且離其他編號夠遠的塊，
        /// 不會落進別的小塊。都找不到時留在自己的塊上並標記 Crowded，由呼叫端提醒使用者。
        /// </summary>
        /// <param name="texts">面積標籤、尺寸文字等不是編號的文字。</param>
        /// <param name="numbers">圖上沿用的編號；排好的編號會加進來。</param>
        /// <param name="lines">全部邊界線與切線。</param>
        internal static void PlaceAll(List<LabelRequest> requests, List<Box> texts, List<Box> numbers, List<Segment> lines, List<Zone> zones)
        {
            // 大塊先放（位置選擇多）；引線等所有塊內編號定位後才找空位，才知道要避開誰
            List<LabelRequest> ordered = requests.OrderByDescending(r => r.Piece.DimensionsMm.Min()).ToList();
            foreach (LabelRequest r in ordered)
                if ((r.Result = PlaceInside(r, texts.Concat(numbers).ToList(), lines)) != null) numbers.Add(r.Result.Box);

            List<LabelRequest> outside = ordered.Where(r => r.Result == null).ToList();
            // 先放的不知道後放的在哪，再各重找兩輪，減少引線交叉與繞路
            for (int round = 0; round < 3; round++)
                foreach (LabelRequest r in outside)
                {
                    if (r.Result != null) numbers.Remove(r.Result.Box);
                    List<Segment> leaders = outside.Where(o => o != r && o.Result?.LeaderTo != null).SelectMany(o => LeaderLines(o.Result)).ToList();
                    List<Box> twins = requests.Where(o => o != r && o.Result != null && o.Text != null && o.Text == r.Text && o.Owner != r.Owner).Select(o => o.Result.Box).ToList();
                    r.Result = PlaceOutside(r, texts, numbers, twins, lines, leaders, zones) ?? Crowded(r, texts.Concat(numbers).ToList());
                    numbers.Add(r.Result.Box);
                }
        }

        private static Label PlaceInside(LabelRequest r, List<Box> occupied, List<Segment> lines)
        {
            return InsideCandidates(r).Where(l => !occupied.Any(o => o.Overlaps(l.Box)))
                .Select((l, i) => new { Label = l, Cost = 0.01 * i + lines.Count(s => Crosses(s, l.Box)) })
                .OrderBy(c => c.Cost).FirstOrDefault()?.Label;
        }

        /// <summary>塊內放得下整個文字框的位置，偏好順序。</summary>
        private static IEnumerable<Label> InsideCandidates(LabelRequest r)
        {
            foreach (double v in new[] { 0.5, 0.25, 0.75, 0.35, 0.65, 0.15, 0.85 })
                foreach (double u in new[] { 0.5, 0.35, 0.65, 0.2, 0.8, 0.1, 0.9, 0.05, 0.95 })
                {
                    double[] p = PointIn(r.Piece.Vertices, u, v);
                    Box box = Box.Around(p[0], p[1], r.Width, r.Height);
                    if (Corners(box).All(c => Inside(r.Piece.Vertices, c))) yield return new Label { Center = p, Box = box };
                }
        }

        /// <summary>沒有不會誤讀的位置：寧可壓到文字也留在自己的塊上。</summary>
        private static Label Crowded(LabelRequest r, List<Box> occupied)
        {
            double[] centre = PointIn(r.Piece.Vertices, 0.5, 0.5);
            Label label = InsideCandidates(r).OrderBy(l => occupied.Count(o => o.Overlaps(l.Box))).FirstOrDefault()
                          ?? new Label { Center = centre, Box = Box.Around(centre[0], centre[1], r.Width, r.Height) };
            label.Crowded = true;
            return label;
        }

        private static readonly double[] LeaderSteps = { 1, 2, 3.5, 5, 7, 9, 12, 15, 18, 22, 26, 30 };

        private static Label PlaceOutside(LabelRequest r, List<Box> texts, List<Box> numbers, List<Box> twins, List<Segment> lines, List<Segment> leaders, List<Zone> zones)
        {
            double h = r.Height;
            // 引線貼著文字邊緣畫過去，看起來就像壓到字
            List<Box> wideTexts = texts.Select(t => t.Grown(0.3 * h)).ToList(), wideNumbers = numbers.Select(n => n.Grown(0.3 * h)).ToList();
            // 斜線固定 45°，所以水平位移由垂直位移決定，只剩水平段長度可以調
            var offsets = (from side in new[] { 1.0, -1.0 }
                           from dy in LeaderSteps.SelectMany(s => new[] { s, -s })
                           from extra in new[] { 0.0, 2, 5, 9, 14, 20 }
                           let run = Math.Abs(dy) * h
                           let level = r.Shoulder + extra * h
                           let length = run * Math.Sqrt(2) + level
                           orderby length
                           select new { X = side * (run + level + r.Width / 2), Y = dy * h, ElbowX = side * run, Length = length }).ToList();
            Label best = null;
            double bestCost = double.MaxValue;
            // 三角形只指重心：偏一點就靠近尖角，分不清指的是斜邊哪一側
            bool triangle = r.Piece.Vertices.Count == 3;
            foreach (double v in triangle ? new[] { 0.5 } : new[] { 0.5, 0.2, 0.8 })
                foreach (double u in triangle ? new[] { 0.5 } : new[] { 0.5, 0.3, 0.7, 0.1, 0.9 })
                {
                    double[] target = PointIn(r.Piece.Vertices, u, v);
                    double offCentre = (u == 0.5 ? 0 : 0.5) + (v == 0.5 ? 0 : 0.5);
                    foreach (var offset in offsets)
                    {
                        // 成本以文字高度為單位：引線越短越好；落在別人的大塊內、穿過文字、穿過線都不理想
                        double cost = offCentre + offset.Length / h;
                        if (cost >= bestCost) break;
                        var p = new[] { target[0] + offset.X, target[1] + offset.Y };
                        Box box = Box.Around(p[0], p[1], r.Width, h);
                        if (texts.Any(t => t.Overlaps(box)) || numbers.Any(n => n.Overlaps(box)) || lines.Any(l => Crosses(l, box))) continue;
                        Zone zone = zones.FirstOrDefault(z => Contains(z.Loop, p));
                        if (zone != null && !zone.Roomy) continue;
                        Box spaced = Box.Around(p[0], p[1], r.Width + 2 * h * (zone == null ? 0.6 : 2), h + 2 * h * (zone == null ? 0.3 : 1.5));
                        if (numbers.Any(n => n.Overlaps(spaced))) continue;

                        var label = new Label { Center = p, LeaderTo = target, Elbow = new[] { target[0] + offset.ElbowX, p[1] }, Box = box };
                        Segment[] leader = LeaderLines(label);
                        // 引線不只不能交叉，也不能貼近：壓過別條的端點就分不清各指哪一塊
                        if (leaders.Any(l => Crosses(l, box) || leader.Any(s => Gap(l, s) < 0.5 * h)) || wideNumbers.Any(n => leader.Any(s => Crosses(s, n)))) continue;
                        // 放進別的 Area，或附近有別的 Area 的同一個號碼，最容易讀錯
                        cost += (zone == null ? 0 : zone.Owner == r.Owner ? 6 : 14) + (twins.Any(t => t.Overlaps(box.Grown(4 * h))) ? 8 : 0)
                            + 12 * wideTexts.Count(t => leader.Any(s => Crosses(s, t))) + 0.5 * lines.Count(l => leader.Any(s => Meets(l, s)));
                        if (cost >= bestCost) continue;
                        bestCost = cost;
                        best = label;
                    }
                }
            return best;
        }

        /// <summary>斜線與水平線兩段；水平段接到文字靠近目標那一側的中點。</summary>
        private static Segment[] LeaderLines(Label label) => new[]
        {
            new Segment { Start = label.LeaderTo, End = label.Elbow },
            new Segment { Start = label.Elbow, End = new[] { label.LeaderTo[0] < label.Center[0] ? label.Box.X0 : label.Box.X1, label.Center[1] } }
        };

        /// <summary>兩線段的最短距離；相交為 0。</summary>
        internal static double Gap(Segment a, Segment b) => Meets(a, b) ? 0
            : new[] { ToSegment(a.Start, b), ToSegment(a.End, b), ToSegment(b.Start, a), ToSegment(b.End, a) }.Min();

        private static double ToSegment(double[] p, Segment s)
        {
            double dx = s.End[0] - s.Start[0], dy = s.End[1] - s.Start[1], square = dx * dx + dy * dy;
            double t = square == 0 ? 0 : Math.Max(0, Math.Min(1, ((p[0] - s.Start[0]) * dx + (p[1] - s.Start[1]) * dy) / square));
            return Distance(p, new[] { s.Start[0] + t * dx, s.Start[1] + t * dy });
        }

        private static bool Meets(Segment a, Segment b)
        {
            Func<double[], double[], double[], double> turn = (p, q, r) => (q[0] - p[0]) * (r[1] - p[1]) - (q[1] - p[1]) * (r[0] - p[0]);
            return turn(a.Start, a.End, b.Start) * turn(a.Start, a.End, b.End) < 0 && turn(b.Start, b.End, a.Start) * turn(b.Start, b.End, a.End) < 0;
        }

        /// <summary>點是否在圈內（可為凹多邊形）。</summary>
        private static bool Contains(List<double[]> loop, double[] p) =>
            Edges(loop).Count(e => (e[0][1] > p[1]) != (e[1][1] > p[1])
                && p[0] < (e[1][0] - e[0][0]) * (p[1] - e[0][1]) / (e[1][1] - e[0][1]) + e[0][0]) % 2 == 1;

        /// <summary>四邊形用雙線性內插；三角形把第四點視為與第三點重合，u=v=0.5 時改用重心。</summary>
        private static double[] PointIn(List<double[]> v, double u, double w)
        {
            if (v.Count > 4)
            {
                // 弓形：u 沿著弦，w 從弦往弧
                double at0 = u * (v.Count - 1);
                int k0 = Math.Min((int)at0, v.Count - 2);
                double[] first = v[0], last = v[v.Count - 1];
                Func<int, double> on = k => (1 - w) * (first[k] + (last[k] - first[k]) * u) + w * (v[k0][k] + (v[k0 + 1][k] - v[k0][k]) * (at0 - k0));
                return new[] { on(0), on(1) };
            }
            if (v.Count == 3 && u == 0.5 && w == 0.5) return new[] { v.Average(p => p[0]), v.Average(p => p[1]) };
            double[] d = v.Count > 3 ? v[3] : v[2];
            Func<int, double> at = k => (1 - u) * (1 - w) * v[0][k] + u * (1 - w) * v[1][k] + u * w * v[2][k] + (1 - u) * w * d[k];
            return new[] { at(0), at(1) };
        }

        private static IEnumerable<double[]> Corners(Box b) =>
            new[] { new[] { b.X0, b.Y0 }, new[] { b.X1, b.Y0 }, new[] { b.X1, b.Y1 }, new[] { b.X0, b.Y1 } };

        private static bool Inside(List<double[]> convex, double[] p)
        {
            bool positive = false, negative = false;
            foreach (double[][] e in Edges(convex))
            {
                double cross = (e[1][0] - e[0][0]) * (p[1] - e[0][1]) - (e[1][1] - e[0][1]) * (p[0] - e[0][0]);
                if (cross > 0) positive = true;
                if (cross < 0) negative = true;
            }
            return !(positive && negative);
        }

        /// <summary>線段是否穿過方框內部（Liang–Barsky 裁切）。</summary>
        private static bool Crosses(Segment s, Box b)
        {
            double t0 = 0, t1 = 1;
            double dx = s.End[0] - s.Start[0], dy = s.End[1] - s.Start[1];
            double[] p = { -dx, dx, -dy, dy };
            double[] q = { s.Start[0] - b.X0, b.X1 - s.Start[0], s.Start[1] - b.Y0, b.Y1 - s.Start[1] };
            for (int i = 0; i < 4; i++)
            {
                if (p[i] == 0) { if (q[i] <= 0) return false; continue; }
                double t = q[i] / p[i];
                if (p[i] < 0) t0 = Math.Max(t0, t); else t1 = Math.Min(t1, t);
            }
            return t0 < t1;
        }

        #endregion

        /// <summary>切塊幾何的文字指紋（取到 mm）。邊界變了就會不同，用來判斷圖上的切線與編號是否仍有效。</summary>
        /// <param name="names">各塊畫在圖上的編號，null 代表由相鄰的 Area 標。只有弓形的計入：字母會因別的 Area 改變。</param>
        internal static string Fingerprint(IList<AreaDecomposer.Piece> pieces, int firstNumber, IList<string> names) =>
            AreaFormulaPlan.Id(new[] { firstNumber.ToString(CultureInfo.InvariantCulture) }
                .Concat(pieces.Select((p, i) => new { p.IsSegment, Name = names[i] ?? "" }).Where(n => n.IsSegment).Select(n => n.Name)).Concat(pieces.Select(p => (p.Subtract ? "-" : "") + p.Shape + string.Join(";",
                p.Vertices.Select(v => string.Join(",", v.Select(c => Math.Round(Math.Round(c, 3), MidpointRounding.AwayFromZero).ToString("F0", CultureInfo.InvariantCulture))))))));
    }
}
