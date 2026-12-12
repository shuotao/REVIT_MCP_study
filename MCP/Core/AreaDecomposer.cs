using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace RevitMCP.Core
{
    /// <summary>
    /// 面積切塊與列式的純運算：多邊形（可含內環、可旋轉）→ 最少塊數的矩形／三角形 → 計算式。
    ///
    /// 方法定義於 domain/permit-floor-area-formula.md 第 10 節。本檔刻意不引用任何 Revit 型別，
    /// tests/RevitMCP.Tests.AreaDecomposer 直接編譯這個檔案，不需要安裝 Revit 就能跑。
    ///
    /// 座標單位 mm，點為 [x, y]。面積單位 m²。
    /// </summary>
    internal static class AreaDecomposer
    {
        internal sealed class Piece
        {
            /// <summary>rectangle、triangle、trapezoid（只有 cutStyle=trapezoid 會產生）或 segment（弓形）。</summary>
            public string Shape;
            /// <summary>矩形 [寬, 高]、三角形 [底, 高]、梯形 [上底, 下底, 高]、弓形 [半徑, 弦長, 矢高]，mm，未四捨五入。</summary>
            public double[] DimensionsMm;
            /// <summary>弓形依序為弧上的點，頭尾相連就是弦。</summary>
            public List<double[]> Vertices;
            /// <summary>弓形的圓心角（度）；其他形狀為 0。</summary>
            public double AngleDeg;
            /// <summary>內凹的弧：弦切出去的範圍多算了，這塊要減回來。</summary>
            public bool Subtract;

            public bool IsSegment => Shape == "segment";
            public bool IsTrapezoid => Shape == "trapezoid";
            /// <summary>最窄的寬度（mm）。弓形是矢高，不是半徑；梯形的寬取上下底平均。</summary>
            public double NarrowMm => IsSegment ? DimensionsMm[2]
                : IsTrapezoid ? Math.Min((DimensionsMm[0] + DimensionsMm[1]) / 2, DimensionsMm[2]) : DimensionsMm.Min();
        }

        /// <summary>邊界的一段。Center 為 null 是直線；Sweep 是弧的轉角（弧度），逆時針為正。</summary>
        internal sealed class Edge
        {
            public double[] Start, End, Center;
            public double Sweep;

            public bool IsArc => Center != null;
            public double Radius => Length(Center, Start);

            public double[] At(double t)
            {
                double[] r = Rotate(Start[0] - Center[0], Start[1] - Center[1], Sweep * t);
                return new[] { Center[0] + r[0], Center[1] + r[1] };
            }

            /// <summary>弧與弦之間的有號面積（mm²），沿弧逆時針走為正。</summary>
            public double SegmentArea => IsArc ? Radius * Radius / 2.0 * (Sweep - Math.Sin(Sweep)) : 0;

            public IEnumerable<Edge> Split(int parts) => Enumerable.Range(0, parts).Select(i => new Edge
            {
                Start = i == 0 ? Start : At((double)i / parts),
                End = i == parts - 1 ? End : At((i + 1.0) / parts),
                Center = Center, Sweep = Sweep / parts
            });
        }

        /// <summary>一個 Area 的全部邊界環，直線與圓弧都保留原樣。</summary>
        internal sealed class Boundary
        {
            public List<List<Edge>> Loops = new List<List<Edge>>();

            public static Boundary FromPolygons(List<List<double[]>> loops) => new Boundary
            {
                Loops = loops.Select(l => l.Select((p, i) => new Edge { Start = p, End = l[(i + 1) % l.Count] }).ToList()).ToList()
            };

            public bool HasArcs => Loops.Any(l => l.Any(e => e.IsArc));

            /// <summary>每段只取起點：弧以弦代替。</summary>
            public List<List<double[]>> Chords => Loops.Select(l => l.Select(e => e.Start).ToList()).ToList();

            /// <summary>弧以短折線近似，只用於避讓與判斷點在哪一塊，不用於計算面積。</summary>
            public List<List<double[]>> Outline => Loops.Select(l => l.SelectMany(e => e.IsArc
                ? Enumerable.Range(0, ArcSteps).Select(i => e.At((double)i / ArcSteps)) : new[] { e.Start }).ToList()).ToList();

            public double LengthMm => Loops.SelectMany(l => l).Sum(e => e.IsArc ? e.Radius * Math.Abs(e.Sweep) : Length(e.Start, e.End));

            /// <summary>外環減內環的淨面積（m²），弧以精確值計算。面積最大的環視為外環。</summary>
            public double NetAreaM2
            {
                get
                {
                    List<double> areas = Loops.Select(l => Math.Abs(SignedLoopArea(l))).OrderByDescending(a => a).ToList();
                    return areas.Count == 0 ? 0 : (areas[0] - areas.Skip(1).Sum()) / Mm2PerM2;
                }
            }

            /// <summary>
            /// 整理讀進來的邊：矢高不到 0.05 mm 的弧當成直線；同一個圓上相接的弧併成一段
            /// （邊界線常在隔壁區域的交點被切斷，不該因此多列一項弓形）。
            /// </summary>
            public Boundary Normalized() => new Boundary { Loops = Loops.Select(MergeArcs).ToList() };

            private static List<Edge> MergeArcs(List<Edge> loop)
            {
                List<Edge> edges = loop.Select(e => e.IsArc && Math.Abs(e.Sweep) < Math.PI && e.Radius * (1 - Math.Cos(e.Sweep / 2)) < 0.05
                    ? new Edge { Start = e.Start, End = e.End } : e).ToList();
                int start = Enumerable.Range(0, edges.Count).FirstOrDefault(i => !SameCircle(edges[(i + edges.Count - 1) % edges.Count], edges[i]));
                var merged = new List<Edge>();
                foreach (Edge edge in edges.Skip(start).Concat(edges.Take(start)))
                {
                    Edge last = merged.LastOrDefault();
                    if (last != null && SameCircle(last, edge))
                        merged[merged.Count - 1] = new Edge { Start = last.Start, End = edge.End, Center = last.Center, Sweep = last.Sweep + edge.Sweep };
                    else merged.Add(edge);
                }
                return merged;
            }

            private static bool SameCircle(Edge a, Edge b) => a.IsArc && b.IsArc && a.Sweep > 0 == b.Sweep > 0
                && Length(a.Center, b.Center) <= 0.1 && Math.Abs(a.Radius - b.Radius) <= 0.1;
        }

        private const int ArcSteps = 16;

        private static double SignedLoopArea(List<Edge> loop) =>
            SignedArea(loop.Select(e => e.Start).ToList()) + loop.Sum(e => e.SegmentArea);

        internal sealed class Decomposition
        {
            public List<Piece> Pieces = new List<Piece>();
            public string Method;
            public double RotationDeg;
            /// <summary>整理座標時任一頂點在單一軸向的最大位移。</summary>
            public double MaxSnapMm;
            public string Error;
        }

        internal sealed class CoverageCheck
        {
            public double PolygonAreaM2;
            public double PiecesAreaM2;
            /// <summary>各塊落在多邊形外（含內環內）的面積合計。</summary>
            public double OutsideM2;
            public double OverlapM2;
            /// <summary>多邊形中沒有被任何塊蓋到的面積。</summary>
            public double GapM2;
            public bool Ok;
        }

        internal sealed class FormulaResult
        {
            public string Text;
            public decimal TotalM2;
            /// <summary>純粹由「邊長與各項面積四捨五入」可能造成的最大差異。超過它就不是捨入。</summary>
            public decimal RoundingAllowanceM2;
            public List<decimal> TermsM2 = new List<decimal>();
        }

        internal sealed class ParsedFormula
        {
            /// <summary>empty / unparsable / ok。</summary>
            public string Status;
            public decimal StatedTotalM2;
            public decimal RecomputedTotalM2;
            public decimal RoundingAllowanceM2;
            public int TermCount;
            /// <summary>算式中出現的每一個邊長（m），依出現順序。</summary>
            public List<decimal> LengthsM = new List<decimal>();
            /// <summary>每一項的形狀與兩個邊長（由小到大），寫成 3×2 或 2×3 都相同。</summary>
            public List<string> TermKeys = new List<string>();
        }

        private const double Eps = 1e-6;
        private const double Mm2PerM2 = 1e6;
        /// <summary>覆蓋檢查的容許量（m²）。只吸收浮點誤差，不吸收幾何錯誤。</summary>
        private const double CoverageToleranceM2 = 1e-4;

        #region 切塊

        /// <summary>
        /// 切成矩形與三角形。cutStyle：
        /// horizontal＝每個頂點高度切一刀的水平條（整張圖同方向，尺寸可連成一串）；vertical＝同理的垂直條；
        /// trapezoid＝同 horizontal，但上下邊平行的條帶整塊保留成梯形，不再拆成矩形與三角形；
        /// fewest＝多種切法都算一遍，先比塊數，再比最窄邊（越寬越好）。
        /// 一律要通過覆蓋檢查；沒有切法通過時回傳 Error，不回傳看似合理但沒驗證過的結果。
        /// </summary>
        internal static Decomposition Decompose(List<List<double[]>> loops, double snapMm, string cutStyle = "horizontal") =>
            DecomposePolygon(loops, snapMm, cutStyle, DominantAngle(loops));

        /// <summary>
        /// 邊界含圓弧時先把弓形切出去，剩下以弦圍成的多邊形照一般規則切。外凸的弓形相加、內凹的相減。
        /// 弦若碰到其他邊界（例如狹長的弧形陽台），就把弧對分再試，最多分成 8 段。
        /// </summary>
        internal static Decomposition Decompose(Boundary boundary, double snapMm, string cutStyle = "horizontal")
        {
            if (!boundary.HasArcs) return Decompose(boundary.Chords, snapMm, cutStyle);
            Func<bool, double> direction = straightOnly => DominantAngle(boundary.Loops.SelectMany(l => l)
                .Where(e => !straightOnly || !e.IsArc).Select(e => new List<double[]> { e.Start, e.End }).ToList());
            double walls = direction(true), withChords = direction(false);
            Decomposition result = null;
            foreach (int parts in new[] { 1, 2, 4, 8 })
            {
                result = DecomposeArcs(boundary, parts, walls, snapMm, cutStyle);
                // 弦的方向通常不代表房子的方向；只有塊數真的變少才採用（例如只剩放射狀短邊的弧形陽台）
                if (withChords != walls)
                {
                    Decomposition other = DecomposeArcs(boundary, parts, withChords, snapMm, cutStyle);
                    if (other.Error == null && (result.Error != null || other.Pieces.Count < result.Pieces.Count)) result = other;
                }
                if (result.Error == null) return result;
            }
            return result;
        }

        /// <summary>
        /// 可能是邊界線沒對齊的最窄寬度（mm）。弓形與貼著弦的三角形本來就會很細，不算；沒有其他塊時回傳 null。
        /// </summary>
        internal static double? NarrowestMm(List<Piece> pieces)
        {
            List<double[][]> chords = pieces.Where(p => p.IsSegment).Select(p => new[] { p.Vertices[0], p.Vertices[p.Vertices.Count - 1] }).ToList();
            Func<Piece, bool> onChord = p => chords.Any(c => p.Vertices.Count(v =>
                Math.Abs(Cross(c[0], c[1], v)) / Math.Max(Length(c[0], c[1]), Eps) <= 2) >= 2);
            return pieces.Where(p => !p.IsSegment && !(p.Shape == "triangle" && onChord(p)))
                .SelectMany(p => p.IsTrapezoid ? TrapezoidWidths(p, chords) : new[] { p.NarrowMm }).Select(w => (double?)w).Min();
        }

        /// <summary>
        /// 梯形不再切出細長的三角形，邊界稍微歪掉時要另外量：上底、下底、高，以及兩腰各自偏移多少。
        /// 正好垂直的腰（偏移 0）與貼著弦的腰不算。
        /// </summary>
        private static IEnumerable<double> TrapezoidWidths(Piece p, List<double[][]> chords)
        {
            foreach (double d in p.DimensionsMm) yield return d;
            List<double[]> v = p.Vertices;
            double[] from = v[0], to = v[3];
            if (Length(v[1], v[2]) > Length(from, to)) { from = v[1]; to = v[2]; }
            double length = Length(from, to);
            foreach (double[][] leg in new[] { new[] { v[0], v[1] }, new[] { v[3], v[2] } })
            {
                double offset = Math.Abs((leg[1][0] - leg[0][0]) * (to[0] - from[0]) + (leg[1][1] - leg[0][1]) * (to[1] - from[1])) / length;
                if (offset > 0.1 && !chords.Any(c => leg.All(q => Math.Abs(Cross(c[0], c[1], q)) / Math.Max(Length(c[0], c[1]), Eps) <= 2)))
                    yield return offset;
            }
        }

        private static Decomposition DecomposeArcs(Boundary boundary, int parts, double angle, double snapMm, string cutStyle)
        {
            List<List<Edge>> loops = boundary.Loops.Select(l => l.SelectMany(e => e.IsArc
                ? e.Split(Math.Max(parts, SegmentCount(e))) : new[] { e }).ToList()).ToList();
            int outer = Enumerable.Range(0, loops.Count).OrderByDescending(i => Math.Abs(SignedLoopArea(loops[i]))).First();
            var polygons = new List<List<double[]>>();
            var segments = new List<Piece>();
            bool outerVanished = false;
            for (int i = 0; i < loops.Count; i++)
            {
                double whole = SignedLoopArea(loops[i]);
                List<double[]> chords = loops[i].Select(e => e.Start).ToList();
                double polygon = SignedArea(chords);
                // 整圓、半月形換成弦之後沒有面積，只剩弓形
                if (Math.Abs(polygon) <= 50) outerVanished |= i == outer;
                else if (polygon > 0 != whole > 0) return new Decomposition { Error = "弧線換成弦之後邊界反轉，無法切出弓形。" };
                else polygons.Add(chords);
                segments.AddRange(loops[i].Where(e => e.IsArc).Select(e => SegmentPiece(e, (e.Sweep > 0 == whole > 0) != (i == outer))));
            }
            if (outerVanished && polygons.Count > 0) return new Decomposition { Error = "弧線換成弦之後外圍消失，無法切出弓形。" };

            Decomposition result = polygons.Count == 0
                ? new Decomposition { RotationDeg = angle * 180.0 / Math.PI }
                : DecomposePolygon(polygons, snapMm, cutStyle, angle);
            if (result.Error != null) return result;
            result.Method = string.Join("+", new[] { result.Method, "segments" }.Where(m => m != null));
            // 相減的項放最後，計算式讀起來是「先加後減」
            result.Pieces = result.Pieces.Concat(segments)
                .Select(p => new { Piece = p, Local = p.Vertices.Select(v => Rotate(v[0] - loops[0][0].Start[0], v[1] - loops[0][0].Start[1], -angle)).ToList() })
                // 弓形另用字母編號，排在最後（先加後減），其餘的塊才會連號
                .OrderBy(p => p.Piece.Subtract ? 2 : p.Piece.IsSegment ? 1 : 0)
                .ThenByDescending(p => Math.Round(p.Local.Max(v => v[1]), 3))
                .ThenBy(p => Math.Round(p.Local.Min(v => v[0]), 3))
                .Select(p => p.Piece).ToList();

            double sum = result.Pieces.Sum(ExactAreaMm2) / Mm2PerM2;
            if (Math.Abs(sum - boundary.NetAreaM2) > CoverageToleranceM2 + boundary.LengthMm * result.MaxSnapMm / Mm2PerM2)
                result.Error = "弓形與其餘各塊加減後不等於原本的面積，邊界可能自我相交。";
            return result;
        }

        /// <summary>
        /// 一段弧要切成幾個弓形。接近但不是半圓時，弦長差 0.5 mm 就會讓 asin 差很多，
        /// 所以圓心角限制在 150° 以內；正好半圓另有 π×半徑²÷2 的寫法，不用再切。
        /// </summary>
        private static int SegmentCount(Edge arc)
        {
            for (int n = 1; ; n++)
            {
                double sweep = Math.Abs(arc.Sweep) / n;
                if (sweep <= Math.PI * 150 / 180 || IsHalfCircle(arc.Radius, sweep)) return n;
            }
        }

        private static bool IsHalfCircle(double radius, double sweep) => Math.Abs(radius * Math.Cos(sweep / 2)) < 0.1;

        private static Piece SegmentPiece(Edge arc, bool subtract)
        {
            double half = Math.Abs(arc.Sweep) / 2.0;
            return new Piece
            {
                Shape = "segment", Subtract = subtract, AngleDeg = half * 360.0 / Math.PI,
                DimensionsMm = new[] { arc.Radius, Length(arc.Start, arc.End), IsHalfCircle(arc.Radius, 2 * half) ? arc.Radius : arc.Radius * (1 - Math.Cos(half)) },
                Vertices = Enumerable.Range(0, ArcSteps + 1).Select(i => arc.At((double)i / ArcSteps)).ToList()
            };
        }

        /// <summary>弓形以外的塊，依尺寸算出的面積。</summary>
        private static double FlatAreaMm2(Piece p)
        {
            double[] d = p.DimensionsMm;
            return p.IsTrapezoid ? (d[0] + d[1]) * d[2] / 2.0 : d[0] * d[1] / (p.Shape == "triangle" ? 2.0 : 1.0);
        }

        /// <summary>未取位的面積，相減的塊為負。</summary>
        private static double ExactAreaMm2(Piece p)
        {
            double[] d = p.DimensionsMm;
            if (!p.IsSegment) return FlatAreaMm2(p);
            return (p.Subtract ? -1 : 1) * (Math.PI * d[0] * d[0] * p.AngleDeg / 360.0 - d[1] * (d[0] - d[2]) / 2.0);
        }

        private static Decomposition DecomposePolygon(List<List<double[]>> loops, double snapMm, string cutStyle, double angle)
        {
            var result = new Decomposition();
            if (loops == null || loops.Count == 0 || loops.Any(l => l == null || l.Count < 3))
            {
                result.Error = "邊界不足三個頂點，無法構成封閉區域。";
                return result;
            }

            double[] origin = { loops[0][0][0], loops[0][0][1] };
            List<List<double[]>> local = loops
                .Select(l => l.Select(p => Rotate(p[0] - origin[0], p[1] - origin[1], -angle)).ToList())
                .ToList();

            double maxShift = 0;
            SnapAxis(local, 0, snapMm, ref maxShift);
            SnapAxis(local, 1, snapMm, ref maxShift);
            local = local.Select(RemoveRedundant).Where(l => l.Count >= 3).ToList();
            if (local.Count == 0 || NetArea(local) <= 0)
            {
                result.Error = "整理座標後面積為 0，幾何異常。";
                return result;
            }

            var candidates = new List<KeyValuePair<string, List<Piece>>>();
            if (local.Count == 1 && local[0].Count == 3)
            {
                candidates.Add(Named("triangle", new List<Piece> { WholeTriangle(local[0]) }));
            }
            else if (cutStyle == "horizontal")
            {
                candidates.Add(Named("horizontal", SweepY(local)));
            }
            else if (cutStyle == "vertical")
            {
                candidates.Add(Named("vertical", Sweep(local)));
            }
            else if (cutStyle == "trapezoid")
            {
                candidates.Add(Named("trapezoid", SweepY(local, true)));
            }
            else if (cutStyle != "fewest")
            {
                throw new ArgumentException($"cutStyle 只接受 horizontal / vertical / trapezoid / fewest，收到 '{cutStyle}'。");
            }
            else if (IsRectilinear(local))
            {
                for (int policy = 0; policy < 3; policy++)
                    candidates.Add(Named("rectilinear", PartitionRectilinear(local, policy)));
            }
            else
            {
                List<Piece> corners;
                List<List<double[]>> remainder = CutDiagonalCorners(local, out corners);
                if (remainder != null)
                {
                    for (int policy = 0; policy < 3; policy++)
                    {
                        List<Piece> rest = PartitionRectilinear(remainder, policy);
                        if (rest != null)
                            candidates.Add(Named("corner-triangles", corners.Concat(rest).ToList()));
                    }
                }
                candidates.Add(Named("sweep-x", Sweep(local)));
                candidates.Add(Named("sweep-y", SweepY(local)));
            }

            KeyValuePair<string, List<Piece>>? best = null;
            foreach (var candidate in candidates)
            {
                if (candidate.Value == null || candidate.Value.Count == 0) continue;
                if (!CheckCoverage(local, candidate.Value).Ok) continue;
                if (best == null || IsBetter(candidate.Value, best.Value.Value)) best = candidate;
            }
            if (best == null)
            {
                result.Error = "所有切法都沒有通過覆蓋檢查（重疊、漏縫或超出邊界），邊界可能自我相交。";
                return result;
            }

            result.Method = best.Value.Key;
            result.RotationDeg = angle * 180.0 / Math.PI;
            result.MaxSnapMm = maxShift;
            result.Pieces = best.Value.Value
                .OrderByDescending(p => Math.Round(p.Vertices.Max(v => v[1]), 3))
                .ThenBy(p => Math.Round(p.Vertices.Min(v => v[0]), 3))
                .ToList();
            foreach (Piece piece in result.Pieces)
            {
                piece.Vertices = piece.Vertices.Select(v =>
                {
                    double[] r = Rotate(v[0], v[1], angle);
                    return new[] { r[0] + origin[0], r[1] + origin[1] };
                }).ToList();
            }
            return result;
        }

        private static KeyValuePair<string, List<Piece>> Named(string name, List<Piece> pieces) =>
            new KeyValuePair<string, List<Piece>>(name, pieces);

        private static bool IsBetter(List<Piece> a, List<Piece> b)
        {
            if (a.Count != b.Count) return a.Count < b.Count;
            return a.Min(p => p.DimensionsMm.Min()) > b.Min(p => p.DimensionsMm.Min()) + Eps;
        }

        private static double[] Rotate(double x, double y, double angle)
        {
            if (angle == 0) return new[] { x, y };
            double c = Math.Cos(angle), s = Math.Sin(angle);
            return new[] { x * c - y * s, x * s + y * c };
        }

        private static List<Piece> SweepY(List<List<double[]>> loops, bool keepTrapezoids = false) =>
            Sweep(loops.Select(SwapXY).ToList(), keepTrapezoids).Select(SwapXY).ToList();

        private static List<double[]> SwapXY(List<double[]> loop) => loop.Select(p => new[] { p[1], p[0] }).ToList();

        private static Piece SwapXY(Piece p) => new Piece
        {
            Shape = p.Shape,
            // 梯形的上下底與高不隨座標軸對調
            DimensionsMm = p.IsTrapezoid ? p.DimensionsMm : new[] { p.DimensionsMm[1], p.DimensionsMm[0] },
            Vertices = SwapXY(p.Vertices)
        };

        /// <summary>以邊長加權找主方向（對 90° 取模；邊長最多的 0.1° 區間內取加權中位數，不取平均），回傳 (-45°, 45°] 的弧度；接近 0 一律回 0，避免無謂旋轉。</summary>
        internal static double DominantAngle(List<List<double[]>> loops)
        {
            const double binDeg = 0.1;
            var edges = new List<double[]>(); // [angleDeg, length]
            var bins = new Dictionary<int, double>();
            foreach (var loop in loops)
            {
                for (int i = 0; i < loop.Count; i++)
                {
                    double[] a = loop[i], b = loop[(i + 1) % loop.Count];
                    double dx = b[0] - a[0], dy = b[1] - a[1];
                    double length = Math.Sqrt(dx * dx + dy * dy);
                    if (length <= Eps) continue;
                    double deg = Math.Atan2(dy, dx) * 180.0 / Math.PI;
                    deg -= 90.0 * Math.Round(deg / 90.0);
                    if (deg <= -45.0 + 1e-9) deg += 90.0;
                    edges.Add(new[] { deg, length });
                    int bin = (int)Math.Round(deg / binDeg);
                    double sum;
                    bins.TryGetValue(bin, out sum);
                    bins[bin] = sum + length;
                }
            }
            if (bins.Count == 0) return 0;
            // 平手時取最接近 0 的方向，結果不隨邊界起點改變
            int bestBin = bins.OrderByDescending(kv => Math.Round(kv.Value, 3))
                .ThenBy(kv => Math.Abs(kv.Key)).ThenBy(kv => kv.Key).First().Key;
            // 區間內取「依邊長加權的中位數」，不取平均：一條離群的長邊（例如整面牆偏 0.1°）
            // 會把平均拉偏，切塊就跟著轉一個小角度，乾淨的矩形被切成幾 mm 的細塊（2026-12-12 真案）。
            // 排序鍵含邊長，同一組邊不論從哪裡起算結果相同。
            List<double[]> window = edges.Where(e => Math.Abs(e[0] - bestBin * binDeg) <= binDeg)
                .OrderBy(e => e[0]).ThenBy(e => e[1]).ToList();
            double half = window.Sum(e => e[1]) / 2, run = 0, result = 0;
            foreach (double[] e in window)
            {
                run += e[1];
                if (run >= half) { result = e[0]; break; }
            }
            return Math.Abs(result) < 0.01 ? 0 : result * Math.PI / 180.0;
        }

        /// <summary>同一軸向上相距 snapMm 以內的座標併成同一值。群組跨距以 snapMm 為限，不會連鎖擴大。</summary>
        private static void SnapAxis(List<List<double[]>> loops, int axis, double snapMm, ref double maxShift)
        {
            List<double[]> points = loops.SelectMany(l => l).OrderBy(p => p[axis]).ToList();
            double tolerance = Math.Max(snapMm, Eps);
            int start = 0;
            while (start < points.Count)
            {
                double low = points[start][axis];
                int end = start;
                while (end + 1 < points.Count && points[end + 1][axis] - low <= tolerance) end++;
                double value = (low + points[end][axis]) / 2.0;
                for (int i = start; i <= end; i++)
                {
                    maxShift = Math.Max(maxShift, Math.Abs(points[i][axis] - value));
                    points[i][axis] = value;
                }
                start = end + 1;
            }
        }

        private static List<double[]> RemoveRedundant(List<double[]> loop)
        {
            var pts = new List<double[]>(loop);
            bool removed = true;
            while (removed && pts.Count >= 3)
            {
                removed = false;
                for (int i = 0; i < pts.Count; i++)
                {
                    double[] a = pts[(i - 1 + pts.Count) % pts.Count], b = pts[i], c = pts[(i + 1) % pts.Count];
                    double scale = Math.Max(Math.Max(Length(a, b), Length(b, c)), 1.0);
                    if (Length(a, b) <= Eps || Math.Abs(Cross(a, b, c)) <= Eps * scale)
                    {
                        pts.RemoveAt(i);
                        removed = true;
                        break;
                    }
                }
            }
            return pts;
        }

        private static double Cross(double[] a, double[] b, double[] c) =>
            (b[0] - a[0]) * (c[1] - a[1]) - (b[1] - a[1]) * (c[0] - a[0]);

        private static double Length(double[] a, double[] b)
        {
            double dx = a[0] - b[0], dy = a[1] - b[1];
            return Math.Sqrt(dx * dx + dy * dy);
        }

        private static bool IsRectilinear(List<List<double[]>> loops)
        {
            foreach (var loop in loops)
                for (int i = 0; i < loop.Count; i++)
                    if (IsDiagonal(loop[i], loop[(i + 1) % loop.Count])) return false;
            return true;
        }

        private static bool IsDiagonal(double[] a, double[] b) =>
            Math.Abs(a[0] - b[0]) > Eps && Math.Abs(a[1] - b[1]) > Eps;

        private static Piece WholeTriangle(List<double[]> t)
        {
            for (int i = 0; i < 3; i++)
            {
                double[] a = t[(i + 2) % 3], b = t[i], c = t[(i + 1) % 3];
                double la = Length(a, b), lc = Length(b, c);
                double cos = ((a[0] - b[0]) * (c[0] - b[0]) + (a[1] - b[1]) * (c[1] - b[1])) / (la * lc);
                if (Math.Abs(cos) < 1e-4)
                    return new Piece { Shape = "triangle", DimensionsMm = new[] { la, lc }, Vertices = t };
            }
            double longest = Math.Max(Length(t[0], t[1]), Math.Max(Length(t[1], t[2]), Length(t[2], t[0])));
            return new Piece
            {
                Shape = "triangle",
                DimensionsMm = new[] { longest, Math.Abs(Cross(t[0], t[1], t[2])) / longest },
                Vertices = t
            };
        }

        private static Piece Rectangle(double x0, double y0, double x1, double y1) => new Piece
        {
            Shape = "rectangle",
            DimensionsMm = new[] { x1 - x0, y1 - y0 },
            Vertices = new List<double[]> { new[] { x0, y0 }, new[] { x1, y0 }, new[] { x1, y1 }, new[] { x0, y1 } }
        };

        private static Piece Triangle(double width, double height, params double[][] vertices) =>
            new Piece { Shape = "triangle", DimensionsMm = new[] { width, height }, Vertices = vertices.ToList() };

        /// <summary>
        /// 每條斜邊往多邊形內側切下一個直角三角形，剩下的部分就全是水平與垂直邊。
        /// 任一三角形超出邊界或彼此重疊就放棄（回傳 null），改由掃描切法處理。
        /// </summary>
        private static List<List<double[]>> CutDiagonalCorners(List<List<double[]>> loops, out List<Piece> triangles)
        {
            const double tolerance = CoverageToleranceM2 * Mm2PerM2;
            triangles = new List<Piece>();
            var remainder = new List<List<double[]>>();
            foreach (List<double[]> loop in loops)
            {
                var output = new List<double[]>();
                for (int i = 0; i < loop.Count; i++)
                {
                    double[] p = loop[i], q = loop[(i + 1) % loop.Count];
                    output.Add(p);
                    if (!IsDiagonal(p, q)) continue;
                    double[] corner = null;
                    foreach (double[] c in new[] { new[] { p[0], q[1] }, new[] { q[0], p[1] } })
                    {
                        var triangle = new List<double[]> { p, q, c };
                        double area = Math.Abs(SignedArea(triangle));
                        // 相對條件擋住比容許量還小的三角形：它在外側時交集為 0，絕對差一樣會過關
                        double inside = IntersectionArea(loops, triangle);
                        if (area - inside <= tolerance && inside >= area * 0.5) corner = c;
                    }
                    if (corner == null) return null;
                    output.Add(corner);
                    triangles.Add(Triangle(Math.Abs(q[0] - p[0]), Math.Abs(q[1] - p[1]), p, q, corner));
                }
                remainder.Add(output);
            }
            for (int i = 0; i < triangles.Count; i++)
                for (int j = i + 1; j < triangles.Count; j++)
                    if (ConvexIntersectionArea(triangles[i].Vertices, triangles[j].Vertices) > tolerance) return null;
            return remainder;
        }

        /// <summary>
        /// 直角多邊形（可含洞）的最少矩形分割：先取最大一組互不相交的「凹角對凹角」切線，
        /// 其餘凹角各延伸一條切線。policy 只影響其餘凹角的方向：0 水平、1 垂直、2 取較短者。
        /// </summary>
        private static List<Piece> PartitionRectilinear(List<List<double[]>> loops, int policy)
        {
            List<double> xs = Distinct(loops.SelectMany(l => l).Select(p => p[0]));
            List<double> ys = Distinct(loops.SelectMany(l => l).Select(p => p[1]));
            int nx = xs.Count - 1, ny = ys.Count - 1;
            if (nx < 1 || ny < 1) return null;

            var inside = new bool[nx, ny];
            for (int i = 0; i < nx; i++)
                for (int j = 0; j < ny; j++)
                    inside[i, j] = Contains(loops, (xs[i] + xs[i + 1]) / 2, (ys[j] + ys[j + 1]) / 2);
            Func<int, int, bool> cell = (i, j) => i >= 0 && j >= 0 && i < nx && j < ny && inside[i, j];
            Func<int, int, int> around = (i, j) =>
                (cell(i - 1, j - 1) ? 1 : 0) + (cell(i, j - 1) ? 1 : 0) + (cell(i - 1, j) ? 1 : 0) + (cell(i, j) ? 1 : 0);

            // cutH[i, j]：格線 y_j 上、x_i 到 x_{i+1} 的切線；cutV[i, j]：格線 x_i 上、y_j 到 y_{j+1} 的切線
            var cutH = new bool[nx, ny + 1];
            var cutV = new bool[nx + 1, ny];

            var reflex = new List<int[]>(); // [i, j, dirX, dirY]，dir 指向兩側都在多邊形內的方向
            for (int j = 0; j <= ny; j++)
                for (int i = 0; i <= nx; i++)
                {
                    if (around(i, j) != 3) continue;
                    bool missingRight = !cell(i, j) || !cell(i, j - 1);
                    bool missingTop = !cell(i, j) || !cell(i - 1, j);
                    reflex.Add(new[] { i, j, missingRight ? -1 : 1, missingTop ? -1 : 1 });
                }
            var reflexKeys = new HashSet<long>(reflex.Select(r => Key(r[0], r[1])));

            var horizontal = new List<int[]>(); // [row, from, to]
            var vertical = new List<int[]>();   // [column, from, to]
            foreach (int[] r in reflex)
            {
                int end = r[0] + r[2];
                while (around(end, r[1]) == 4) end += r[2];
                if (r[2] > 0 && reflexKeys.Contains(Key(end, r[1]))) horizontal.Add(new[] { r[1], r[0], end });
                end = r[1] + r[3];
                while (around(r[0], end) == 4) end += r[3];
                if (r[3] > 0 && reflexKeys.Contains(Key(r[0], end))) vertical.Add(new[] { r[0], r[1], end });
            }
            bool[] keepH, keepV;
            MaxIndependentChords(horizontal, vertical, out keepH, out keepV);

            var resolved = new HashSet<long>();
            for (int k = 0; k < horizontal.Count; k++)
            {
                if (!keepH[k]) continue;
                int[] h = horizontal[k];
                for (int i = h[1]; i < h[2]; i++) cutH[i, h[0]] = true;
                resolved.Add(Key(h[1], h[0]));
                resolved.Add(Key(h[2], h[0]));
            }
            for (int k = 0; k < vertical.Count; k++)
            {
                if (!keepV[k]) continue;
                int[] v = vertical[k];
                for (int j = v[1]; j < v[2]; j++) cutV[v[0], j] = true;
                resolved.Add(Key(v[0], v[1]));
                resolved.Add(Key(v[0], v[2]));
            }

            foreach (int[] r in reflex)
            {
                if (resolved.Contains(Key(r[0], r[1]))) continue;
                int endX = r[0] + r[2];
                while (around(endX, r[1]) == 4 && !cutV[endX, r[1]] && !cutV[endX, r[1] - 1]) endX += r[2];
                int endY = r[1] + r[3];
                while (around(r[0], endY) == 4 && !cutH[r[0], endY] && !cutH[r[0] - 1, endY]) endY += r[3];

                bool useHorizontal = policy == 0
                    || (policy == 2 && Math.Abs(xs[endX] - xs[r[0]]) <= Math.Abs(ys[endY] - ys[r[1]]));
                if (useHorizontal)
                {
                    for (int i = Math.Min(r[0], endX); i < Math.Max(r[0], endX); i++) cutH[i, r[1]] = true;
                    resolved.Add(Key(endX, r[1]));
                }
                else
                {
                    for (int j = Math.Min(r[1], endY); j < Math.Max(r[1], endY); j++) cutV[r[0], j] = true;
                    resolved.Add(Key(r[0], endY));
                }
                resolved.Add(Key(r[0], r[1]));
            }

            var pieces = new List<Piece>();
            var seen = new bool[nx, ny];
            for (int i0 = 0; i0 < nx; i0++)
                for (int j0 = 0; j0 < ny; j0++)
                {
                    if (!inside[i0, j0] || seen[i0, j0]) continue;
                    int minI = i0, maxI = i0, minJ = j0, maxJ = j0, count = 0;
                    var stack = new Stack<int[]>();
                    Action<int, int, bool> visit = (i, j, blocked) =>
                    {
                        if (blocked || !cell(i, j) || seen[i, j]) return;
                        seen[i, j] = true;
                        stack.Push(new[] { i, j });
                    };
                    visit(i0, j0, false);
                    while (stack.Count > 0)
                    {
                        int[] c = stack.Pop();
                        int i = c[0], j = c[1];
                        count++;
                        minI = Math.Min(minI, i); maxI = Math.Max(maxI, i);
                        minJ = Math.Min(minJ, j); maxJ = Math.Max(maxJ, j);
                        visit(i + 1, j, cutV[i + 1, j]);
                        visit(i - 1, j, cutV[i, j]);
                        visit(i, j + 1, cutH[i, j + 1]);
                        visit(i, j - 1, cutH[i, j]);
                    }
                    // 連通塊必須填滿自己的外接矩形，否則切線有漏，這組切法作廢
                    if (count != (maxI - minI + 1) * (maxJ - minJ + 1)) return null;
                    pieces.Add(Rectangle(xs[minI], ys[minJ], xs[maxI + 1], ys[maxJ + 1]));
                }
            return pieces;
        }

        private static long Key(int i, int j) => ((long)i << 32) | (uint)j;

        private static List<double> Distinct(IEnumerable<double> values)
        {
            var result = new List<double>();
            foreach (double v in values.OrderBy(v => v))
                if (result.Count == 0 || v - result[result.Count - 1] > Eps) result.Add(v);
            return result;
        }

        /// <summary>水平與垂直切線的最大獨立集：二分圖最大配對後取 König 最小點覆蓋的補集。</summary>
        private static void MaxIndependentChords(List<int[]> h, List<int[]> v, out bool[] keepH, out bool[] keepV)
        {
            List<List<int>> adjacent = h.Select(a => Enumerable.Range(0, v.Count)
                .Where(k => v[k][0] >= a[1] && v[k][0] <= a[2] && a[0] >= v[k][1] && a[0] <= v[k][2]).ToList()).ToList();
            int[] matchH = Enumerable.Repeat(-1, h.Count).ToArray();
            int[] matchV = Enumerable.Repeat(-1, v.Count).ToArray();
            for (int i = 0; i < h.Count; i++) TryMatch(i, adjacent, matchH, matchV, new bool[v.Count]);

            var reachH = new bool[h.Count];
            var reachV = new bool[v.Count];
            var queue = new Queue<int>(Enumerable.Range(0, h.Count).Where(i => matchH[i] < 0));
            foreach (int i in queue) reachH[i] = true;
            while (queue.Count > 0)
            {
                int i = queue.Dequeue();
                foreach (int k in adjacent[i])
                {
                    if (reachV[k]) continue;
                    reachV[k] = true;
                    if (matchV[k] < 0 || reachH[matchV[k]]) continue;
                    reachH[matchV[k]] = true;
                    queue.Enqueue(matchV[k]);
                }
            }
            keepH = reachH;
            keepV = reachV.Select(r => !r).ToArray();
        }

        private static bool TryMatch(int i, List<List<int>> adjacent, int[] matchH, int[] matchV, bool[] visited)
        {
            foreach (int k in adjacent[i])
            {
                if (visited[k]) continue;
                visited[k] = true;
                if (matchV[k] >= 0 && !TryMatch(matchV[k], adjacent, matchH, matchV, visited)) continue;
                matchV[k] = i;
                matchH[i] = k;
                return true;
            }
            return false;
        }

        private sealed class Trapezoid
        {
            public double X0, X1, B0, B1, T0, T1;
        }

        /// <summary>沿 X 掃描：每個頂點的 x 切一刀，相鄰條帶上下緣延續同一直線者合併，再化成矩形與三角形（或保留梯形）。</summary>
        private static List<Piece> Sweep(List<List<double[]>> loops, bool keepTrapezoids = false)
        {
            List<double> xs = Distinct(loops.SelectMany(l => l).Select(p => p[0]));
            var open = new List<Trapezoid>();
            var done = new List<Trapezoid>();
            for (int s = 0; s + 1 < xs.Count; s++)
            {
                double x0 = xs[s], x1 = xs[s + 1];
                var spans = new List<double[]>();
                foreach (var loop in loops)
                    for (int i = 0; i < loop.Count; i++)
                    {
                        double[] a = loop[i], b = loop[(i + 1) % loop.Count];
                        if (Math.Min(a[0], b[0]) > x0 + Eps || Math.Max(a[0], b[0]) < x1 - Eps) continue;
                        double slope = (b[1] - a[1]) / (b[0] - a[0]);
                        spans.Add(new[] { a[1] + slope * (x0 - a[0]), a[1] + slope * (x1 - a[0]) });
                    }
                spans = spans.OrderBy(e => e[0] + e[1]).ToList();
                var next = new List<Trapezoid>();
                for (int i = 0; i + 1 < spans.Count; i += 2)
                {
                    var t = new Trapezoid { X0 = x0, X1 = x1, B0 = spans[i][0], B1 = spans[i][1], T0 = spans[i + 1][0], T1 = spans[i + 1][1] };
                    Trapezoid previous = open.FirstOrDefault(p =>
                        Continues(p.B0, p.B1, t.B0, t.B1, p.X1 - p.X0, x1 - x0) && Continues(p.T0, p.T1, t.T0, t.T1, p.X1 - p.X0, x1 - x0));
                    if (previous != null)
                    {
                        open.Remove(previous);
                        t.X0 = previous.X0;
                        t.B0 = previous.B0;
                        t.T0 = previous.T0;
                    }
                    next.Add(t);
                }
                done.AddRange(open);
                open = next;
            }
            done.AddRange(open);
            return done.SelectMany(t => TrapezoidPieces(t, keepTrapezoids)).ToList();
        }

        private static bool Continues(double a0, double a1, double b0, double b1, double widthA, double widthB) =>
            Math.Abs(a1 - b0) <= 1e-5 && Math.Abs((a1 - a0) / widthA - (b1 - b0) / widthB) <= 1e-9;

        private static IEnumerable<Piece> TrapezoidPieces(Trapezoid t, bool keepWhole)
        {
            const double flat = 1e-5;
            double width = t.X1 - t.X0, left = t.T0 - t.B0, right = t.T1 - t.B1;
            bool flatBottom = Math.Abs(t.B1 - t.B0) <= flat, flatTop = Math.Abs(t.T1 - t.T0) <= flat;
            double[] b0 = { t.X0, t.B0 }, b1 = { t.X1, t.B1 }, t0 = { t.X0, t.T0 }, t1 = { t.X1, t.T1 };

            if (flatBottom && flatTop)
            {
                yield return Rectangle(t.X0, t.B0, t.X1, t.T0);
                yield break;
            }
            if (left <= flat) { yield return Triangle(width, right, b0, b1, t1); yield break; }
            if (right <= flat) { yield return Triangle(width, left, b0, b1, t0); yield break; }
            if (keepWhole)
            {
                // 平行邊是條帶兩端；水平條對調座標後，X1 那端在上面
                yield return new Piece { Shape = "trapezoid", DimensionsMm = new[] { right, left, width }, Vertices = new List<double[]> { b0, b1, t1, t0 } };
                yield break;
            }
            if (flatBottom)
            {
                double top = Math.Min(t.T0, t.T1);
                yield return Rectangle(t.X0, t.B0, t.X1, top);
                yield return Triangle(width, Math.Abs(t.T1 - t.T0), new[] { t.X0, top }, new[] { t.X1, top }, t.T0 > t.T1 ? t0 : t1);
                yield break;
            }
            if (flatTop)
            {
                double bottom = Math.Max(t.B0, t.B1);
                yield return Rectangle(t.X0, bottom, t.X1, t.T0);
                yield return Triangle(width, Math.Abs(t.B1 - t.B0), new[] { t.X0, bottom }, new[] { t.X1, bottom }, t.B0 < t.B1 ? b0 : b1);
                yield break;
            }
            // 上下緣都斜：沿對角線切成兩個三角形，底取平行邊、高取條帶寬，兩者都是圖上量得到的長度
            yield return Triangle(width, left, b0, b1, t0);
            yield return Triangle(width, right, b1, t1, t0);
        }

        /// <summary>
        /// 這個邊界上量得到的所有水平與垂直長度（mm，已排序）：任兩個頂點的座標差，
        /// 加上斜邊與各頂點高度／位置的交點。沿頂點切出來的塊，邊長一定在這個集合裡。
        /// </summary>
        internal static List<double> MeasurableLengths(List<List<double[]>> loops)
        {
            double[] origin = { loops[0][0][0], loops[0][0][1] };
            double angle = DominantAngle(loops);
            List<List<double[]>> local = loops
                .Select(l => l.Select(p => Rotate(p[0] - origin[0], p[1] - origin[1], -angle)).ToList())
                .ToList();
            var coordinates = new[]
            {
                Distinct(local.SelectMany(l => l).Select(p => p[0])),
                Distinct(local.SelectMany(l => l).Select(p => p[1]))
            };
            var all = new[] { new List<double>(coordinates[0]), new List<double>(coordinates[1]) };
            foreach (List<double[]> loop in local)
                for (int i = 0; i < loop.Count; i++)
                {
                    double[] a = loop[i], b = loop[(i + 1) % loop.Count];
                    if (!IsDiagonal(a, b)) continue;
                    for (int axis = 0; axis < 2; axis++)
                        foreach (double c in coordinates[axis])
                        {
                            double t = (c - a[axis]) / (b[axis] - a[axis]);
                            if (t > 0 && t < 1) all[1 - axis].Add(a[1 - axis] + t * (b[1 - axis] - a[1 - axis]));
                        }
                }
            var lengths = new List<double>();
            foreach (List<double> axis in all.Select(Distinct))
                for (int i = 0; i < axis.Count; i++)
                    for (int j = i + 1; j < axis.Count; j++)
                        lengths.Add(axis[j] - axis[i]);
            return Distinct(lengths);
        }

        /// <summary>算式中哪些長度在圖上量不到。容許量只含取位的半個單位，2 cm 的舊尺寸一定會被抓到。</summary>
        internal static List<decimal> UnmeasurableLengths(IEnumerable<decimal> lengthsM, List<double> measurableMm, int lengthDecimals)
        {
            double tolerance = (double)HalfUnit(lengthDecimals) * 1000.0 + 0.01;
            return lengthsM.Distinct().Where(length =>
            {
                double mm = (double)length * 1000.0;
                return !measurableMm.Any(m => Math.Abs(m - mm) <= tolerance);
            }).ToList();
        }

        #endregion

        #region 覆蓋檢查

        /// <summary>
        /// 獨立於切塊過程的驗證：塊不得超出邊界（含內環）、不得互相重疊、不得留下空隙。
        /// 三項分開量，避免「少一塊、又重疊一塊」在只比總面積時互相抵銷。
        /// 同時要求每塊的「長×寬」等於其頂點圍出的面積。
        /// </summary>
        internal static CoverageCheck CheckCoverage(List<List<double[]>> loops, List<Piece> pieces)
        {
            double polygon = NetArea(loops), sum = 0, outside = 0, overlap = 0;
            bool dimensionsMatch = true;
            for (int i = 0; i < pieces.Count; i++)
            {
                double area = Math.Abs(SignedArea(pieces[i].Vertices));
                double byDimensions = FlatAreaMm2(pieces[i]);
                if (Math.Abs(area - byDimensions) > CoverageToleranceM2 * Mm2PerM2) dimensionsMatch = false;
                sum += area;
                outside += Math.Max(0, area - IntersectionArea(loops, pieces[i].Vertices));
                for (int j = i + 1; j < pieces.Count; j++)
                    overlap += ConvexIntersectionArea(pieces[i].Vertices, pieces[j].Vertices);
            }
            var check = new CoverageCheck
            {
                PolygonAreaM2 = polygon / Mm2PerM2,
                PiecesAreaM2 = sum / Mm2PerM2,
                OutsideM2 = outside / Mm2PerM2,
                OverlapM2 = overlap / Mm2PerM2,
                GapM2 = (polygon - (sum - outside - overlap)) / Mm2PerM2
            };
            check.Ok = dimensionsMatch && check.OutsideM2 <= CoverageToleranceM2 && check.OverlapM2 <= CoverageToleranceM2
                       && Math.Abs(check.GapM2) <= CoverageToleranceM2;
            return check;
        }

        /// <summary>外環減內環的淨面積（m²）。面積最大的環視為外環。</summary>
        internal static double NetAreaM2(List<List<double[]>> loops) => NetArea(loops) / Mm2PerM2;

        private static double NetArea(List<List<double[]>> loops)
        {
            List<double> areas = loops.Select(l => Math.Abs(SignedArea(l))).OrderByDescending(a => a).ToList();
            return areas.Count == 0 ? 0 : areas[0] - areas.Skip(1).Sum();
        }

        private static double SignedArea(List<double[]> loop)
        {
            if (loop.Count < 3) return 0;
            double sum = 0;
            // 以第一點為基準，避免大座標相減損失精度
            for (int i = 1; i + 1 < loop.Count; i++) sum += Cross(loop[0], loop[i], loop[i + 1]);
            return sum / 2.0;
        }

        private static bool Contains(List<List<double[]>> loops, double x, double y)
        {
            bool inside = false;
            foreach (var loop in loops)
                for (int i = 0, j = loop.Count - 1; i < loop.Count; j = i++)
                    if ((loop[i][1] > y) != (loop[j][1] > y)
                        && x < (loop[j][0] - loop[i][0]) * (y - loop[i][1]) / (loop[j][1] - loop[i][1]) + loop[i][0])
                        inside = !inside;
            return inside;
        }

        private static double IntersectionArea(List<List<double[]>> loops, List<double[]> convex)
        {
            int outer = 0;
            for (int i = 1; i < loops.Count; i++)
                if (Math.Abs(SignedArea(loops[i])) > Math.Abs(SignedArea(loops[outer]))) outer = i;
            double area = 0;
            for (int i = 0; i < loops.Count; i++)
                area += (i == outer ? 1 : -1) * ConvexIntersectionArea(loops[i], convex);
            return area;
        }

        /// <summary>任意簡單多邊形與凸多邊形的交集面積（Sutherland–Hodgman；退化連接邊的有號面積互相抵銷）。</summary>
        private static double ConvexIntersectionArea(List<double[]> subject, List<double[]> convex)
        {
            List<double[]> clip = SignedArea(convex) >= 0 ? convex : Enumerable.Reverse(convex).ToList();
            List<double[]> output = subject;
            for (int i = 0; i < clip.Count && output.Count > 0; i++)
            {
                double[] a = clip[i], b = clip[(i + 1) % clip.Count];
                List<double[]> input = output;
                output = new List<double[]>();
                for (int k = 0; k < input.Count; k++)
                {
                    double[] p = input[k], q = input[(k + 1) % input.Count];
                    double dp = Cross(a, b, p), dq = Cross(a, b, q);
                    if (dp >= 0) output.Add(p);
                    if ((dp >= 0) == (dq >= 0)) continue;
                    double t = dp / (dp - dq);
                    output.Add(new[] { p[0] + (q[0] - p[0]) * t, p[1] + (q[1] - p[1]) * t });
                }
            }
            return Math.Abs(SignedArea(output));
        }

        #endregion

        #region 列式

        /// <summary>
        /// mm → m 並四捨五入。先收到 1 µm 再取位：對稱的兩戶同樣是 1694.5 mm，
        /// 一邊算出 1694.49999999、另一邊 1694.50000001 時，不該印出不同的長度。
        /// </summary>
        internal static decimal RoundLengthM(double mm, int decimals) =>
            Math.Round(Math.Round((decimal)mm / 1000m, 6, MidpointRounding.AwayFromZero), decimals, MidpointRounding.AwayFromZero);

        /// <summary>計算式的一項。矩形、三角形用 A、B；梯形用上底 A、下底 B、高 Height；弓形用半徑 Radius、弦長 A、矢高 B（矢高等於半徑就是半圓）。</summary>
        private sealed class Term
        {
            public bool Triangle, Trapezoid, Segment, Subtract;
            public decimal A, B, Radius, Height;

            public bool HalfCircle => Segment && B == Radius;

            public decimal Area(int decimals) => Math.Round(
                Segment ? (decimal)Math.Round(SegmentM2((double)Radius, (double)A, (double)B, HalfCircle), 9) : Trapezoid ? (A + B) * Height / 2m : Triangle ? A * B / 2m : A * B,
                decimals, MidpointRounding.AwayFromZero);

            /// <summary>邊長與面積取位可能造成的最大誤差。弓形的三個長度互相牽制，直接試算每種進捨組合取最大。</summary>
            public decimal Allowance(int lengthDecimals, int areaDecimals)
            {
                decimal half = HalfUnit(lengthDecimals), fromLengths = (A + B) * half + half * half;
                if (Trapezoid) return HalfUnit(areaDecimals) + ((A + B) * half + 2 * half * Height + 2 * half * half) / 2m;
                if (!Segment) return HalfUnit(areaDecimals) + (Triangle ? fromLengths / 2m : fromLengths);
                double h = (double)half, r = (double)Radius, c = (double)A, rise = (double)B, worst = 0;
                bool halfCircle = HalfCircle;
                foreach (double dr in new[] { -h, h })
                    foreach (double dc in new[] { -h, h })
                        foreach (double ds in new[] { -h, h })
                            worst = Math.Max(worst, Math.Abs(SegmentM2(r + dr, c + dc, rise + ds, halfCircle) - SegmentM2(r, c, rise, halfCircle)));
                return HalfUnit(areaDecimals) + (decimal)Math.Round(worst, 9);
            }

            private static double SegmentM2(double r, double chord, double rise, bool halfCircle) => halfCircle
                ? Math.PI * r * r / 2
                : Math.Asin(Math.Min(1, chord / (2 * r))) * r * r - chord * (r - rise) / 2;
        }

        /// <summary>
        /// 邊長取位 → 每塊相乘後個別取位 → 以取位後的值加總。全程用 decimal，x.xx5 不會被二進位誤差帶錯方向。
        /// 弓形寫成「扇形－三角形」：((asin(弦÷(半徑×2))×半徑²)-(弦×(半徑-矢高)÷2))，asin 以弧度計，整項只取位一次；
        /// 半圓寫成 (π×半徑²÷2)。不寫圓心角：半徑大時角度與弦長各自取位，誤差會大到對不上帳。
        /// </summary>
        internal static FormulaResult BuildFormula(IEnumerable<Piece> pieces, int lengthDecimals, int areaDecimals)
        {
            var result = new FormulaResult();
            string lengthFormat = "0." + new string('#', lengthDecimals);
            Func<decimal, string> text = v => v.ToString(lengthFormat, CultureInfo.InvariantCulture);
            foreach (Piece piece in pieces)
            {
                decimal[] d = piece.DimensionsMm.Select(v => RoundLengthM(v, lengthDecimals)).ToArray();
                Term term;
                string written;
                if (piece.IsSegment)
                {
                    term = new Term { Segment = true, Subtract = piece.Subtract, Radius = d[0], A = d[1], B = piece.DimensionsMm[2] == piece.DimensionsMm[0] ? d[0] : d[2] };
                    string r = text(d[0]), c = text(d[1]);
                    written = term.HalfCircle ? $"(π×{r}²÷2)" : $"((asin({c}÷({r}×2))×{r}²)-({c}×({r}-{text(d[2])})÷2))";
                }
                else if (piece.IsTrapezoid)
                {
                    term = new Term { Trapezoid = true, A = d[0], B = d[1], Height = d[2] };
                    written = $"(({text(d[0])}+{text(d[1])})×{text(d[2])}÷2)";
                }
                else
                {
                    term = new Term { Triangle = piece.Shape == "triangle", A = d[0], B = d[1] };
                    written = "(" + text(d[0]) + "×" + text(d[1]) + ")";
                    if (term.Triangle) written = "(" + written + "÷2)";
                }
                decimal area = (term.Subtract ? -1 : 1) * term.Area(areaDecimals);
                result.Text += (term.Subtract ? "-" : result.TermsM2.Count > 0 ? "+" : "") + written;
                result.TermsM2.Add(area);
                result.TotalM2 += area;
                result.RoundingAllowanceM2 += term.Allowance(lengthDecimals, areaDecimals);
            }
            result.Text += "=" + result.TotalM2.ToString("F" + areaDecimals, CultureInfo.InvariantCulture);
            return result;
        }

        private static decimal HalfUnit(int decimals)
        {
            decimal unit = 0.5m;
            for (int i = 0; i < decimals; i++) unit /= 10m;
            return unit;
        }

        private const string Number = @"(\d+(?:\.\d+)?)";
        private static readonly Regex TermPattern = new Regex(
            "^(?:" + string.Join("|",
                @"\(\(" + Number + "×" + Number + @"\)÷2\)",
                @"\(" + Number + "×" + Number + @"÷2\)",
                Number + "×" + Number + "÷2",
                @"\(" + Number + "×" + Number + @"\)",
                Number + "×" + Number) + ")$",
            RegexOptions.CultureInvariant);

        private static readonly Regex SegmentPattern = new Regex(
            @"^(?:\(\(asin\((?<c>N)÷\((?<r>N)×2\)\)×(?<r2>N)²\)-\((?<c2>N)×\((?<r3>N)-(?<s>N)\)÷2\)\)|\(π×(?<r>N)²÷2\))$"
                .Replace("N", @"\d+(?:\.\d+)?"), RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        private static readonly Regex TrapezoidPattern = new Regex(
            @"^\(\(" + Number + @"\+" + Number + @"\)×" + Number + @"÷2\)$", RegexOptions.CultureInvariant);

        /// <summary>在括號外的加減號切開；每一項保留自己的正負號。</summary>
        private static IEnumerable<string> SplitTerms(string expression)
        {
            int depth = 0, from = 0;
            for (int i = 0; i < expression.Length; i++)
            {
                char c = expression[i];
                if (c == '(') depth++;
                else if (c == ')') depth--;
                else if (depth == 0 && i > from && (c == '+' || c == '-'))
                {
                    yield return expression.Substring(from, i - from);
                    from = i;
                }
            }
            yield return expression.Substring(from);
        }

        /// <summary>
        /// 讀既有計算式「(a×b)+((c×d)÷2)+…=合計」（含弓形項與減項），以同一套規則重算。
        /// 任何一項不認得就整條回 unparsable，不會略過該項再給一個偏小的合計。
        /// </summary>
        internal static ParsedFormula ParseFormula(string text, int lengthDecimals, int areaDecimals)
        {
            var result = new ParsedFormula { Status = "unparsable" };
            if (string.IsNullOrWhiteSpace(text)) { result.Status = "empty"; return result; }
            string normalized = Regex.Replace(text, @"\s+", "")
                .Replace('（', '(').Replace('）', ')').Replace('＋', '+').Replace('＝', '=').Replace('／', '÷').Replace('/', '÷')
                .Replace('－', '-').Replace('−', '-').Replace('x', '×').Replace('X', '×').Replace('*', '×').Replace('＊', '×');
            string[] sides = normalized.Split('=');
            if (sides.Length != 2) return result;
            Match total = Regex.Match(sides[1], "^" + Number + "(?:㎡|m²|m2|M2|平方公尺)?$");
            if (!total.Success) return result;

            bool first = true;
            foreach (string signed in SplitTerms(sides[0]))
            {
                bool subtract = signed.StartsWith("-"), plus = signed.StartsWith("+");
                if (first && plus) return result;
                first = false;
                string body = subtract || plus ? signed.Substring(1) : signed;
                Match segment = SegmentPattern.Match(body), trapezoid = TrapezoidPattern.Match(body),
                    m = segment.Success ? segment : trapezoid.Success ? trapezoid : TermPattern.Match(body);
                if (!m.Success) return result;
                Func<decimal, string> key = v => v.ToString("0.######", CultureInfo.InvariantCulture);
                Func<string, decimal> named = g => decimal.Parse(m.Groups[g].Value, CultureInfo.InvariantCulture);
                Term term;
                List<decimal> values;
                if (segment.Success)
                {
                    decimal radius = named("r");
                    bool halfCircle = !m.Groups["c"].Success;
                    // 同一個長度在式子裡出現多次，寫得不一樣就不是這個形狀的弓形
                    if (!halfCircle && (named("c") != named("c2") || radius != named("r2") || radius != named("r3"))) return result;
                    term = new Term { Segment = true, Radius = radius, A = halfCircle ? 2 * radius : named("c"), B = halfCircle ? radius : named("s") };
                    values = halfCircle ? new List<decimal> { radius } : new List<decimal> { radius, term.A, term.B };
                }
                else
                {
                    values = m.Groups.Cast<System.Text.RegularExpressions.Group>().Skip(1).Where(g => g.Success)
                        .Select(g => decimal.Parse(g.Value, CultureInfo.InvariantCulture)).ToList();
                    term = trapezoid.Success
                        ? new Term { Trapezoid = true, A = values[0], B = values[1], Height = values[2] }
                        : new Term { Triangle = body.Contains("÷2"), A = values[0], B = values[1] };
                }
                result.LengthsM.AddRange(values);
                result.TermKeys.Add((subtract ? "-" : "") + (term.Segment ? "S" + string.Join("×", values.Select(key))
                    : term.Trapezoid ? "Z" + string.Join("+", values.Take(2).OrderBy(v => v).Select(key)) + "×" + key(term.Height)
                    : (term.Triangle ? "T" : "R") + string.Join("×", values.OrderBy(v => v).Select(key))));
                result.RecomputedTotalM2 += (subtract ? -1 : 1) * term.Area(areaDecimals);
                result.RoundingAllowanceM2 += term.Allowance(lengthDecimals, areaDecimals);
                result.TermCount++;
            }
            result.StatedTotalM2 = decimal.Parse(total.Groups[1].Value, CultureInfo.InvariantCulture);
            result.Status = "ok";
            return result;
        }

        /// <summary>兩條計算式的每一項依序相同、合計也相同。編號是「第幾項」，順序不同就不能沿用。</summary>
        internal static bool SameTerms(string a, string b, int lengthDecimals, int areaDecimals)
        {
            ParsedFormula x = ParseFormula(a, lengthDecimals, areaDecimals), y = ParseFormula(b, lengthDecimals, areaDecimals);
            return x.Status == "ok" && y.Status == "ok" && x.StatedTotalM2 == y.StatedTotalM2 && x.TermKeys.SequenceEqual(y.TermKeys);
        }

        #endregion
    }
}
