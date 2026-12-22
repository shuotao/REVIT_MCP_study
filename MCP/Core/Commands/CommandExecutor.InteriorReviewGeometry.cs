using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;

#nullable disable

namespace RevitMCP.Core
{
    /// <summary>
    /// 室裝審查圖說：面積分割幾何（純幾何，不開 Transaction）。
    ///
    /// 方法（domain/interior-review-area-calculation.md）：
    ///   1. 邊界 CurveLoop（Room 牆心 / Ceiling Sketch / Filled Region）轉成公尺座標的邊。
    ///   2. 弧段：優先以「兩條半徑」取代弧（得到扇形塊，3.14*r*r*θ/360）；
    ///      若半徑取代後面積對不上（圓心落在區域外等），退回「弦＋弓形」。
    ///   3. 以水平掃描線做梯形分割（even-odd，可處理內洞），相鄰且兩側邊共線的切片合併，
    ///      得到矩形 / 三角形 / 梯形。
    ///   4. 依主要邊方向嘗試多個旋轉角（含 +90°），取塊數最少、非矩形最少者。
    ///   5. 面積以「已四捨五入至 2 位的尺寸」計算，使計算式可被計算機驗算；同時回報精確面積。
    /// </summary>
    internal static class InteriorAreaDecomposer
    {
        internal const double FT_TO_M = 0.3048;
        private const double TOL = 1e-6;          // m
        private const double MERGE_TOL = 2e-4;    // m（掃描 y 合併；牆心座標常帶 0.01~0.1mm 浮點誤差）
        private const double MATCH_TOL = 1e-3;    // m（切片合併、垂直邊判定：1mm 內視為同一條邊）

        internal class BEdge
        {
            public double X0, Y0, X1, Y1;
            public bool IsArc;
            public double Cx, Cy, R, Theta; // Theta: 弧心角（rad，正值）
            public bool Ccw;                // 從 P0 到 P1 是否逆時針繞圓心
        }

        internal class AreaPiece
        {
            public string Shape;            // rectangle / triangle / trapezoid / sector / segment
            public int Sign = 1;            // -1 = 扣除
            public List<double[]> Vertices = new List<double[]>(); // m（模型座標）
            public Dictionary<string, double> Dimensions = new Dictionary<string, double>(); // m / deg（已取 2 位）
            public double ExactArea;        // m²（正值）
            public double RoundedArea;      // m²（以 2 位尺寸計算後取 2 位，正值）
            public string Expression;       // 例 12.00*8.50
            public double Cx, Cy;           // 標註位置（m）
            public double AngleRad;         // 分割座標系旋轉角（標註文字用）
            // 標註用邊（模型座標 m）：[x0,y0,x1,y1,lengthM]
            public List<double[]> LabelEdges = new List<double[]>();
            // 併入本塊算式的扣除形狀（不編號；詳圖以虛線表示）。Expression／RoundedArea／ExactArea 已扣除
            public List<AreaPiece> Deductions = new List<AreaPiece>();

            public string AreaText => Fmt(Sign * RoundedArea);
            public string Formula => (Sign < 0 ? "-" + WrapNeg(Expression) : Expression) + "=" + AreaText;

            internal string WrapNeg(string expr) => Shape == "segment" ? "(" + expr + ")" : expr;
        }

        internal class DecompositionResult
        {
            public List<AreaPiece> Pieces = new List<AreaPiece>();
            public double ExactArea;        // m²
            public double RoundedTotal;     // m²
            public double SweepAngleDeg;
            public List<string> Warnings = new List<string>();
            public List<List<BEdge>> Loops = new List<List<BEdge>>(); // 原始邊界（m）
            // 分割線（非邊界）[x0,y0,x1,y1]（m），供繪圖
            public List<double[]> SplitLines = new List<double[]>();
        }

        internal static string Fmt(double v) => v.ToString("F2", CultureInfo.InvariantCulture);
        // 先取 6 位消除浮點誤差（4.575 不會時而 4.57 時而 4.58）
        internal static double R2(double v) => Math.Round(Math.Round(v, 6), 2, MidpointRounding.AwayFromZero);

        internal static string FmtDeg(double deg)
        {
            double r = Math.Round(deg);
            return Math.Abs(deg - r) < 0.005 ? r.ToString("F0", CultureInfo.InvariantCulture) : Fmt(deg);
        }

        // ------------------------------------------------------------------
        // Revit Curve → BEdge（m）
        // ------------------------------------------------------------------
        internal static List<List<BEdge>> FromCurveLoops(IEnumerable<IEnumerable<Curve>> loops, List<string> warnings)
        {
            var result = new List<List<BEdge>>();
            foreach (var loop in loops)
            {
                var edges = new List<BEdge>();
                foreach (Curve c in loop)
                {
                    if (c == null) continue;
                    if (c is Arc arc)
                    {
                        if (!arc.IsBound)
                        {
                            // 完整圓：拆成兩個半圓
                            XYZ cc = arc.Center;
                            double r = arc.Radius;
                            bool ccw = arc.Normal.Z > 0;
                            XYZ xd = arc.XDirection;
                            double a0 = Math.Atan2(xd.Y, xd.X);
                            var p0 = new XYZ(cc.X + r * Math.Cos(a0), cc.Y + r * Math.Sin(a0), 0);
                            var p1 = new XYZ(cc.X - r * Math.Cos(a0), cc.Y - r * Math.Sin(a0), 0);
                            edges.Add(MakeArc(p0, p1, cc, r, Math.PI, ccw));
                            edges.Add(MakeArc(p1, p0, cc, r, Math.PI, ccw));
                            continue;
                        }
                        XYZ s = arc.GetEndPoint(0), e = arc.GetEndPoint(1);
                        double theta = arc.Length / arc.Radius;
                        edges.Add(MakeArc(s, e, arc.Center, arc.Radius, theta, arc.Normal.Z > 0));
                    }
                    else if (c is Line)
                    {
                        XYZ s = c.GetEndPoint(0), e = c.GetEndPoint(1);
                        edges.Add(new BEdge { X0 = s.X * FT_TO_M, Y0 = s.Y * FT_TO_M, X1 = e.X * FT_TO_M, Y1 = e.Y * FT_TO_M });
                    }
                    else
                    {
                        warnings?.Add($"非直線/圓弧邊界（{c.GetType().Name}）已以折線近似，面積可能有微小誤差。");
                        IList<XYZ> pts = c.Tessellate();
                        for (int i = 0; i + 1 < pts.Count; i++)
                            edges.Add(new BEdge { X0 = pts[i].X * FT_TO_M, Y0 = pts[i].Y * FT_TO_M, X1 = pts[i + 1].X * FT_TO_M, Y1 = pts[i + 1].Y * FT_TO_M });
                    }
                }
                edges = MergeCollinear(edges);
                if (edges.Count >= 2 || edges.Any(x => x.IsArc)) result.Add(edges);
            }
            return result;
        }

        private static BEdge MakeArc(XYZ s, XYZ e, XYZ c, double rFt, double theta, bool ccw)
        {
            return new BEdge
            {
                X0 = s.X * FT_TO_M, Y0 = s.Y * FT_TO_M, X1 = e.X * FT_TO_M, Y1 = e.Y * FT_TO_M,
                IsArc = true, Cx = c.X * FT_TO_M, Cy = c.Y * FT_TO_M, R = rFt * FT_TO_M, Theta = theta, Ccw = ccw
            };
        }

        internal static List<BEdge> MergeCollinearEdges(List<BEdge> edges) => MergeCollinear(edges);

        private static List<BEdge> MergeCollinear(List<BEdge> edges)
        {
            if (edges.Count < 3) return edges;
            var list = new List<BEdge>(edges);
            bool changed = true;
            while (changed && list.Count > 3)
            {
                changed = false;
                for (int i = 0; i < list.Count; i++)
                {
                    var a = list[i];
                    var b = list[(i + 1) % list.Count];
                    if (a.IsArc || b.IsArc) continue;
                    if (Math.Abs(a.X1 - b.X0) > 1e-4 || Math.Abs(a.Y1 - b.Y0) > 1e-4) continue;
                    double ax = a.X1 - a.X0, ay = a.Y1 - a.Y0, bx = b.X1 - b.X0, by = b.Y1 - b.Y0;
                    double la = Math.Sqrt(ax * ax + ay * ay), lb = Math.Sqrt(bx * bx + by * by);
                    if (la < TOL || lb < TOL) { /* 退化邊直接併入 */ }
                    else
                    {
                        double cross = (ax * by - ay * bx) / (la * lb);
                        double dot = (ax * bx + ay * by) / (la * lb);
                        if (Math.Abs(cross) > 1e-6 || dot < 0) continue;
                    }
                    var m = new BEdge { X0 = a.X0, Y0 = a.Y0, X1 = b.X1, Y1 = b.Y1 };
                    int j = (i + 1) % list.Count;
                    list[i] = m;
                    list.RemoveAt(j);
                    changed = true;
                    break;
                }
            }
            return list;
        }

        // ------------------------------------------------------------------
        // 面積（Green 定理，含弧段）
        // ------------------------------------------------------------------
        private static double ArcSegmentSigned(BEdge e)
        {
            double seg = 0.5 * e.R * e.R * (e.Theta - Math.Sin(e.Theta));
            return e.Ccw ? seg : -seg;
        }

        internal static double SignedArea(List<List<BEdge>> loops)
        {
            double a = 0;
            foreach (var loop in loops)
                foreach (var e in loop)
                {
                    a += 0.5 * (e.X0 * e.Y1 - e.X1 * e.Y0);
                    if (e.IsArc) a += ArcSegmentSigned(e);
                }
            return a;
        }

        // ------------------------------------------------------------------
        // 主程式
        // ------------------------------------------------------------------
        internal static DecompositionResult Decompose(List<List<BEdge>> loops, double? forcedAngleDeg)
        {
            var res = new DecompositionResult { Loops = loops };
            if (loops == null || loops.Count == 0)
            {
                res.Warnings.Add("沒有可用的邊界。");
                return res;
            }

            double signed = SignedArea(loops);
            double orient = signed >= 0 ? 1 : -1;
            res.ExactArea = Math.Abs(signed);

            // --- 弧段表示法：先全部用弦，逐一嘗試改用半徑（扇形） ---
            var arcs = new List<BEdge>();
            foreach (var loop in loops) foreach (var e in loop) if (e.IsArc) arcs.Add(e);
            var useRadii = new Dictionary<BEdge, int>(); // arc → sign（+1/-1），未列入 = 弦
            double tolA = 1e-4 + 1e-6 * res.ExactArea;

            if (arcs.Count > 0)
            {
                double chordAll = EvenOddArea(BuildSegments(loops, useRadii), 0);
                double segSum = arcs.Sum(a => orient * ArcSegmentSigned(a));
                if (Math.Abs(chordAll + segSum - res.ExactArea) > tolA * 10)
                    res.Warnings.Add($"弧段弦近似面積檢核差 {Fmt(chordAll + segSum - res.ExactArea)} ㎡，邊界可能自交或方向異常。");

                foreach (var arc in arcs)
                {
                    var trial = new Dictionary<BEdge, int>(useRadii) { [arc] = 1 };
                    double a1 = EvenOddArea(BuildSegments(loops, trial), 0);
                    double others = 0;
                    foreach (var o in arcs)
                    {
                        if (o == arc) continue;
                        if (useRadii.TryGetValue(o, out int sg)) others += sg * SectorArea(o);
                        else others += orient * ArcSegmentSigned(o);
                    }
                    double need = res.ExactArea - a1 - others;
                    double sector = SectorArea(arc);
                    if (Math.Abs(need - sector) < tolA) useRadii[arc] = 1;
                    else if (Math.Abs(need + sector) < tolA) useRadii[arc] = -1;
                }
            }

            // --- 候選掃描角 ---
            var candidates = new List<double>();
            if (forcedAngleDeg.HasValue)
            {
                candidates.Add(forcedAngleDeg.Value * Math.PI / 180.0);
            }
            else
            {
                var dirWeights = new List<KeyValuePair<double, double>>();
                foreach (var loop in loops)
                    foreach (var e in loop)
                    {
                        if (e.IsArc) continue;
                        double dx = e.X1 - e.X0, dy = e.Y1 - e.Y0;
                        double len = Math.Sqrt(dx * dx + dy * dy);
                        if (len < 1e-3) continue;
                        double ang = Math.Atan2(dy, dx);
                        ang = ((ang % (Math.PI / 2)) + Math.PI / 2) % (Math.PI / 2);
                        if (Math.Abs(ang - Math.PI / 2) < 1e-6) ang = 0;
                        int idx = dirWeights.FindIndex(k => AngleClose(k.Key, ang));
                        if (idx >= 0) dirWeights[idx] = new KeyValuePair<double, double>(dirWeights[idx].Key, dirWeights[idx].Value + len);
                        else dirWeights.Add(new KeyValuePair<double, double>(ang, len));
                    }
                candidates.Add(0);
                foreach (var kv in dirWeights.OrderByDescending(k => k.Value).Take(6))
                    if (!candidates.Any(c => AngleClose(c, kv.Key))) candidates.Add(kv.Key);
                foreach (var c in candidates.ToList()) candidates.Add(c + Math.PI / 2);
            }

            List<FPiece> best = null;
            double bestAngle = 0;
            double bestScore = double.MaxValue;
            var segsModel = BuildSegments(loops, useRadii);
            foreach (double ang in candidates)
            {
                var pieces = Sweep(Rotate(segsModel, -ang)).Where(p => !IsDegenerate(p)).Select(p => new FPiece { P = p, Ang = ang }).ToList();
                // 細長塊（短邊 < 0.30 m 或長寬比過大）：與相鄰塊合成區域，改以垂直方向重新分割，較佳則取代
                if (!forcedAngleDeg.HasValue) pieces = RefineSlender(pieces);
                double score = Score(pieces);
                if (score < bestScore - 1e-9)
                {
                    bestScore = score; best = pieces; bestAngle = ang;
                }
            }
            res.SweepAngleDeg = Math.Round(bestAngle * 180 / Math.PI, 4);

            // --- 多邊形塊 ---
            foreach (var fp in best ?? new List<FPiece>())
            {
                var p = fp.P;
                double cosA = Math.Cos(fp.Ang), sinA = Math.Sin(fp.Ang);
                Func<double, double, double[]> toModel = (x, y) => new[] { x * cosA - y * sinA, x * sinA + y * cosA };
                var piece = new AreaPiece { Shape = Classify(p), AngleRad = fp.Ang };
                double h = p.Yt - p.Yb;
                double wb = p.Xrb - p.Xlb, wt = p.Xrt - p.Xlt;
                double h2 = R2(h);
                var corners = new List<double[]>
                {
                    toModel(p.Xlb, p.Yb), toModel(p.Xrb, p.Yb), toModel(p.Xrt, p.Yt), toModel(p.Xlt, p.Yt)
                };
                switch (piece.Shape)
                {
                    case "rectangle":
                    {
                        double w2 = R2(wb);
                        piece.Dimensions["width"] = w2; piece.Dimensions["height"] = h2;
                        piece.Expression = $"{Fmt(w2)}*{Fmt(h2)}";
                        piece.RoundedArea = R2(w2 * h2);
                        piece.ExactArea = wb * h;
                        piece.Vertices = corners;
                        piece.LabelEdges.Add(Edge(corners[0], corners[1], wb));
                        piece.LabelEdges.Add(Edge(corners[3], corners[0], h));
                        break;
                    }
                    case "triangle":
                    {
                        bool baseBottom = wb >= wt;
                        double b = baseBottom ? wb : wt;
                        double b2 = R2(b);
                        piece.Dimensions["base"] = b2; piece.Dimensions["height"] = h2;
                        piece.Expression = $"{Fmt(b2)}*{Fmt(h2)}/2";
                        piece.RoundedArea = R2(b2 * h2 / 2);
                        piece.ExactArea = b * h / 2;
                        piece.Vertices = baseBottom
                            ? new List<double[]> { corners[0], corners[1], toModel((p.Xlt + p.Xrt) / 2, p.Yt) }
                            : new List<double[]> { toModel((p.Xlb + p.Xrb) / 2, p.Yb), corners[2], corners[3] };
                        piece.LabelEdges.Add(baseBottom ? Edge(corners[0], corners[1], b) : Edge(corners[2], corners[3], b));
                        // 高：沿垂直方向的虛擬邊（文字位置用）
                        double hx = baseBottom ? (p.Xlt + p.Xrt) / 2 : (p.Xlb + p.Xrb) / 2;
                        piece.LabelEdges.Add(Edge(toModel(hx, p.Yt), toModel(hx, p.Yb), h));
                        break;
                    }
                    default: // trapezoid
                    {
                        double t2 = R2(wt), b2 = R2(wb);
                        piece.Dimensions["top"] = t2; piece.Dimensions["bottom"] = b2; piece.Dimensions["height"] = h2;
                        piece.Expression = $"({Fmt(t2)}+{Fmt(b2)})*{Fmt(h2)}/2";
                        piece.RoundedArea = R2((t2 + b2) * h2 / 2);
                        piece.ExactArea = (wt + wb) * h / 2;
                        piece.Vertices = corners;
                        piece.LabelEdges.Add(Edge(corners[0], corners[1], wb));
                        piece.LabelEdges.Add(Edge(corners[2], corners[3], wt));
                        double hx = (Math.Max(p.Xlb, p.Xlt) + Math.Min(p.Xrb, p.Xrt)) / 2;
                        piece.LabelEdges.Add(Edge(toModel(hx, p.Yt), toModel(hx, p.Yb), h));
                        break;
                    }
                }
                double cx = 0, cy = 0;
                foreach (var v in piece.Vertices) { cx += v[0]; cy += v[1]; }
                piece.Cx = cx / piece.Vertices.Count; piece.Cy = cy / piece.Vertices.Count;
                res.Pieces.Add(piece);
            }

            // --- 弧段塊 ---
            foreach (var arc in arcs)
            {
                double r2 = R2(arc.R);
                double deg = arc.Theta * 180 / Math.PI;
                string degText = FmtDeg(deg);
                double degUsed = double.Parse(degText, CultureInfo.InvariantCulture);
                const double formulaPi = 3.14;
                string sectorExpression = $"{Fmt(formulaPi)}*{Fmt(r2)}*{Fmt(r2)}*{degText}/360";
                double sectorValue = formulaPi * r2 * r2 * degUsed / 360;
                var arcPts = ArcPoints(arc, 16);
                if (useRadii.TryGetValue(arc, out int sg))
                {
                    var piece = new AreaPiece { Shape = "sector", Sign = sg, AngleRad = 0 };
                    piece.Dimensions["radius"] = r2; piece.Dimensions["angleDeg"] = degUsed;
                    piece.Expression = sectorExpression;
                    piece.RoundedArea = R2(sectorValue);
                    piece.ExactArea = SectorArea(arc);
                    piece.Vertices.Add(new[] { arc.Cx, arc.Cy });
                    piece.Vertices.AddRange(arcPts);
                    var mid = arcPts[arcPts.Count / 2];
                    piece.Cx = arc.Cx + (mid[0] - arc.Cx) * 0.6; piece.Cy = arc.Cy + (mid[1] - arc.Cy) * 0.6;
                    piece.LabelEdges.Add(Edge(new[] { arc.Cx, arc.Cy }, new[] { arc.X0, arc.Y0 }, arc.R));
                    res.Pieces.Add(piece);
                }
                else
                {
                    double segSigned = orient * ArcSegmentSigned(arc);
                    double c = Math.Sqrt(Sq(arc.X1 - arc.X0) + Sq(arc.Y1 - arc.Y0));
                    double hh = Math.Abs(arc.R * Math.Cos(arc.Theta / 2));
                    double c2 = R2(c), hh2 = R2(hh);
                    bool major = arc.Theta > Math.PI + 1e-9;
                    var piece = new AreaPiece { Shape = "segment", Sign = segSigned >= 0 ? 1 : -1, AngleRad = 0 };
                    piece.Dimensions["radius"] = r2; piece.Dimensions["angleDeg"] = degUsed;
                    piece.Dimensions["chord"] = c2; piece.Dimensions["chordDistance"] = hh2;
                    piece.Expression = $"{sectorExpression}{(major ? "+" : "-")}{Fmt(c2)}*{Fmt(hh2)}/2";
                    piece.RoundedArea = R2(sectorValue + (major ? 1 : -1) * c2 * hh2 / 2);
                    piece.ExactArea = Math.Abs(segSigned);
                    piece.Vertices.AddRange(arcPts);
                    var mid = arcPts[arcPts.Count / 2];
                    piece.Cx = (mid[0] + (arc.X0 + arc.X1) / 2) / 2; piece.Cy = (mid[1] + (arc.Y0 + arc.Y1) / 2) / 2;
                    piece.LabelEdges.Add(Edge(new[] { arc.X0, arc.Y0 }, new[] { arc.X1, arc.Y1 }, c));
                    res.Pieces.Add(piece);
                }
            }

            res.RoundedTotal = R2(res.Pieces.Sum(p => p.Sign * p.RoundedArea));
            double exactSum = res.Pieces.Sum(p => p.Sign * p.ExactArea);
            if (Math.Abs(exactSum - res.ExactArea) > 0.01)
                res.Warnings.Add($"分割塊精確面積合計 {Fmt(exactSum)} ㎡ 與邊界面積 {Fmt(res.ExactArea)} ㎡ 不符（差 {Fmt(exactSum - res.ExactArea)}），請檢查邊界是否自交或重疊。");
            else if (Math.Abs(res.RoundedTotal - res.ExactArea) >= 0.01)
                res.Warnings.Add($"以 2 位小數尺寸計算之合計 {Fmt(res.RoundedTotal)} ㎡ 與精確面積 {res.ExactArea.ToString("F4", CultureInfo.InvariantCulture)} ㎡ 差 ≧0.01㎡（繪製原則檢核項）。常見原因：牆心尺寸非整 cm、或含大半徑淺弧；請確認或手動調整分割。");

            res.SplitLines = ComputeSplitLines(loops, res.Pieces, useRadii);
            return res;
        }

        // ------------------------------------------------------------------
        // 分割評分與細長塊改善（長寬比盡量接近、避免細長塊）
        // ------------------------------------------------------------------
        private class FPiece { public RawPiece P; public double Ang; }

        private const double SLENDER_MIN = 0.30;   // m：短邊小於此值視為細長塊
        private const double SLENDER_ASPECT = 8;   // 長寬比大於此值且短邊 < 1 m 視為細長塊

        private static void Dims(RawPiece p, out double shortSide, out double longSide)
        {
            double h = p.Yt - p.Yb;
            double w = Math.Max(p.Xrb - p.Xlb, p.Xrt - p.Xlt);
            shortSide = Math.Min(h, w); longSide = Math.Max(h, w);
        }

        private static bool IsSlender(RawPiece p)
        {
            Dims(p, out double sh, out double lg);
            return sh < SLENDER_MIN || (sh < 1.0 && lg / Math.Max(sh, 1e-6) > SLENDER_ASPECT);
        }

        // 每塊 10 分；長寬比 > 3 依平方根加分；短邊 < 0.30 m 加 15 分；非矩形 +1；2 位小數進位誤差每 0.1㎡ +1
        private static double PieceCost(RawPiece p)
        {
            Dims(p, out double sh, out double lg);
            double aspect = lg / Math.Max(sh, 1e-6);
            double c = 10 + 2 * Math.Sqrt(Math.Max(0, aspect - 3));
            if (sh < SLENDER_MIN) c += 15;
            if (Classify(p) != "rectangle") c += 1;
            return c;
        }

        private static double Score(List<FPiece> pieces)
        {
            double roundErr = Math.Abs(pieces.Sum(f => RoughRounded(f.P) - RoughExact(f.P)));
            return pieces.Sum(f => PieceCost(f.P)) + roundErr * 10;
        }

        // 相鄰：同一掃描座標系，一塊頂邊與另一塊底邊同高且水平重疊
        private static bool Adjacent(RawPiece a, RawPiece b)
        {
            if (Math.Abs(a.Yt - b.Yb) < MERGE_TOL)
                return Math.Min(a.Xrt, b.Xrb) - Math.Max(a.Xlt, b.Xlb) > MATCH_TOL;
            if (Math.Abs(b.Yt - a.Yb) < MERGE_TOL)
                return Math.Min(b.Xrt, a.Xrb) - Math.Max(b.Xlt, a.Xlb) > MATCH_TOL;
            return false;
        }

        private static List<FPiece> RefineSlender(List<FPiece> pieces)
        {
            for (int iter = 0; iter < 3; iter++)
            {
                bool changed = false;
                // 依角度分組（相鄰判定只在同一座標系內）
                foreach (var grp in pieces.GroupBy(f => Math.Round(f.Ang, 6)).ToList())
                {
                    var list = grp.ToList();
                    if (!list.Any(f => IsSlender(f.P))) continue;
                    var used = new HashSet<FPiece>();
                    foreach (var seed in list.Where(f => IsSlender(f.P)))
                    {
                        if (used.Contains(seed)) continue;
                        // 兩種群組：只含細長塊／細長塊＋相鄰塊
                        foreach (bool withNeighbors in new[] { true, false })
                        {
                            var comp = new List<FPiece> { seed };
                            var queue = new Queue<FPiece>(); queue.Enqueue(seed);
                            var inComp = new HashSet<FPiece> { seed };
                            while (queue.Count > 0)
                            {
                                var cur = queue.Dequeue();
                                if (!IsSlender(cur.P)) continue; // 相鄰塊不再往外擴
                                foreach (var o in list)
                                {
                                    if (inComp.Contains(o) || used.Contains(o) || !pieces.Contains(o)) continue;
                                    if (!withNeighbors && !IsSlender(o.P)) continue;
                                    if (!Adjacent(cur.P, o.P)) continue;
                                    inComp.Add(o); comp.Add(o); queue.Enqueue(o);
                                }
                            }
                            if (comp.Count < 2 && !withNeighbors) continue;
                            var unionSegs = UnionBoundary(comp.Select(f => f.P).ToList());
                            double ang2 = grp.First().Ang + Math.PI / 2;
                            var re = Sweep(Rotate(unionSegs, -Math.PI / 2)).Where(p => !IsDegenerate(p))
                                .Select(p => new FPiece { P = p, Ang = ang2 }).ToList();
                            double exactOld = comp.Sum(f => RoughExact(f.P)), exactNew = re.Sum(f => RoughExact(f.P));
                            if (re.Count == 0 || Math.Abs(exactOld - exactNew) > 1e-4 + 1e-6 * exactOld) continue; // 聯集失敗
                            if (Score(re) < Score(comp) - 1e-6)
                            {
                                foreach (var f in comp) { pieces.Remove(f); used.Add(f); }
                                pieces.AddRange(re);
                                foreach (var f in re) used.Add(f);
                                changed = true;
                                break;
                            }
                        }
                    }
                }
                if (!changed) break;
            }
            return pieces;
        }

        // 同座標系各塊聯集外框：水平邊（頂／底）重疊部分抵銷（奇數覆蓋保留），側邊保留
        private static List<Seg> UnionBoundary(List<RawPiece> ps)
        {
            var segs = new List<Seg>();
            var hz = new List<double[]>(); // [y, x0, x1]
            foreach (var p in ps)
            {
                segs.Add(new Seg { X0 = p.Xlb, Y0 = p.Yb, X1 = p.Xlt, Y1 = p.Yt });
                segs.Add(new Seg { X0 = p.Xrb, Y0 = p.Yb, X1 = p.Xrt, Y1 = p.Yt });
                if (p.Xrb - p.Xlb > TOL) hz.Add(new[] { p.Yb, p.Xlb, p.Xrb });
                if (p.Xrt - p.Xlt > TOL) hz.Add(new[] { p.Yt, p.Xlt, p.Xrt });
            }
            hz.Sort((a, b) => a[0].CompareTo(b[0]));
            int i = 0;
            while (i < hz.Count)
            {
                int j = i;
                while (j + 1 < hz.Count && hz[j + 1][0] - hz[i][0] < MERGE_TOL) j++;
                var grp = hz.GetRange(i, j - i + 1);
                double y = grp.Average(g => g[0]);
                var xs = new List<double>();
                foreach (var g in grp) { xs.Add(g[1]); xs.Add(g[2]); }
                xs.Sort();
                var ux = new List<double>();
                foreach (var x in xs) if (ux.Count == 0 || x - ux[ux.Count - 1] > MATCH_TOL) ux.Add(x);
                double? runStart = null;
                for (int k = 0; k + 1 < ux.Count; k++)
                {
                    double xm = (ux[k] + ux[k + 1]) / 2;
                    int cnt = grp.Count(g => g[1] < xm && xm < g[2]);
                    bool keep = cnt % 2 == 1;
                    if (keep && runStart == null) runStart = ux[k];
                    if (!keep && runStart != null) { segs.Add(new Seg { X0 = runStart.Value, Y0 = y, X1 = ux[k], Y1 = y }); runStart = null; }
                }
                if (runStart != null) segs.Add(new Seg { X0 = runStart.Value, Y0 = y, X1 = ux[ux.Count - 1], Y1 = y });
                i = j + 1;
            }
            return segs.Where(g => Math.Abs(g.X1 - g.X0) > TOL || Math.Abs(g.Y1 - g.Y0) > TOL).ToList();
        }

        // ------------------------------------------------------------------
        // 圖面方向：分割完成後整組繞原點旋轉（尺寸、面積、算式不變）
        // ------------------------------------------------------------------
        internal static BEdge RotateEdge(BEdge e, double ang)
        {
            if (ang == 0) return e;
            var p = RotatePoint(e.X0, e.Y0, ang); var q = RotatePoint(e.X1, e.Y1, ang); var c = RotatePoint(e.Cx, e.Cy, ang);
            return new BEdge
            {
                X0 = p[0], Y0 = p[1], X1 = q[0], Y1 = q[1], IsArc = e.IsArc,
                Cx = c[0], Cy = c[1], R = e.R, Theta = e.Theta, Ccw = e.Ccw
            };
        }

        internal static void RotateResult(DecompositionResult res, double ang)
        {
            if (ang == 0) return;
            Func<double[], double[]> seg = s =>
            {
                var a = RotatePoint(s[0], s[1], ang); var b = RotatePoint(s[2], s[3], ang);
                return new[] { a[0], a[1], b[0], b[1] }.Concat(s.Skip(4)).ToArray(); // LabelEdges 第 5 項為長度
            };
            res.Loops = res.Loops.Select(l => l.Select(e => RotateEdge(e, ang)).ToList()).ToList();
            res.SplitLines = res.SplitLines.Select(seg).ToList();
            foreach (var p in res.Pieces.Concat(res.Pieces.SelectMany(q => q.Deductions)))
            {
                var c = RotatePoint(p.Cx, p.Cy, ang);
                p.Cx = c[0]; p.Cy = c[1];
                p.AngleRad += ang;
                p.Vertices = p.Vertices.Select(v => RotatePoint(v[0], v[1], ang)).ToList();
                p.LabelEdges = p.LabelEdges.Select(seg).ToList();
            }
        }

        private const double ROW_TOL = 0.5; // m（上緣高差在此範圍內視為同一列）

        /// <summary>
        /// 編號順序：圖面上由左上到右下。先依上緣由上而下分列（與該列最高者高差 ≦ ROW_TOL 為同一列），同列依左緣由左至右。
        /// viewRot＝出圖視圖右方向在模型 XY 的角度（rad）；只在排序時換算圖面座標，不更動分割塊。
        /// </summary>
        internal static List<AreaPiece> OrderTopLeft(IEnumerable<AreaPiece> pieces, double viewRot)
        {
            var items = pieces.Select(p =>
            {
                var pts = p.Vertices.Select(v => RotatePoint(v[0], v[1], -viewRot)).ToList();
                var c = RotatePoint(p.Cx, p.Cy, -viewRot);
                return new { Piece = p, Top = pts.Count > 0 ? pts.Max(v => v[1]) : c[1], Left = pts.Count > 0 ? pts.Min(v => v[0]) : c[0], X = c[0], Y = c[1] };
            }).OrderByDescending(i => i.Top).ToList();
            var res = new List<AreaPiece>();
            for (int start = 0; start < items.Count;)
            {
                int end = start + 1;
                while (end < items.Count && items[start].Top - items[end].Top <= ROW_TOL + TOL) end++;
                // 左緣取至 mm，避免浮點誤差影響左緣相同者的次序（再比上緣、中心）
                res.AddRange(items.GetRange(start, end - start).OrderBy(i => Math.Round(i.Left, 3))
                    .ThenByDescending(i => Math.Round(i.Top, 3)).ThenBy(i => Math.Round(i.X, 3)).ThenByDescending(i => i.Y).Select(i => i.Piece));
                start = end;
            }
            return res;
        }

        private static double[] RotatePoint(double x, double y, double ang)
        {
            double c = Math.Cos(ang), s = Math.Sin(ang);
            return new[] { x * c - y * s, x * s + y * c };
        }

        private static double Sq(double v) => v * v;
        private static double SectorArea(BEdge a) => 0.5 * a.R * a.R * a.Theta;
        private static bool AngleClose(double a, double b) => Math.Abs(a - b) < 1e-4 || Math.Abs(Math.Abs(a - b) - Math.PI / 2) < 1e-4;
        private static double[] Edge(double[] a, double[] b, double len) => new[] { a[0], a[1], b[0], b[1], len };

        internal static List<double[]> ArcPoints(BEdge arc, int n)
        {
            var pts = new List<double[]>();
            double a0 = Math.Atan2(arc.Y0 - arc.Cy, arc.X0 - arc.Cx);
            double dir = arc.Ccw ? 1 : -1;
            for (int i = 0; i <= n; i++)
            {
                double a = a0 + dir * arc.Theta * i / n;
                pts.Add(new[] { arc.Cx + arc.R * Math.Cos(a), arc.Cy + arc.R * Math.Sin(a) });
            }
            return pts;
        }

        // ------------------------------------------------------------------
        // 掃描線梯形分割
        // ------------------------------------------------------------------
        private class Seg { public double X0, Y0, X1, Y1; }

        private class RawPiece
        {
            public double Yb, Yt, Xlb, Xrb, Xlt, Xrt;
        }

        private static List<Seg> BuildSegments(List<List<BEdge>> loops, Dictionary<BEdge, int> useRadii)
        {
            var segs = new List<Seg>();
            foreach (var loop in loops)
                foreach (var e in loop)
                {
                    if (e.IsArc && useRadii.ContainsKey(e))
                    {
                        segs.Add(new Seg { X0 = e.X0, Y0 = e.Y0, X1 = e.Cx, Y1 = e.Cy });
                        segs.Add(new Seg { X0 = e.Cx, Y0 = e.Cy, X1 = e.X1, Y1 = e.Y1 });
                    }
                    else
                    {
                        segs.Add(new Seg { X0 = e.X0, Y0 = e.Y0, X1 = e.X1, Y1 = e.Y1 });
                    }
                }
            return segs.Where(s => Math.Abs(s.X1 - s.X0) > TOL || Math.Abs(s.Y1 - s.Y0) > TOL).ToList();
        }

        private static List<Seg> Rotate(List<Seg> segs, double ang)
        {
            double c = Math.Cos(ang), s = Math.Sin(ang);
            return segs.Select(g => new Seg
            {
                X0 = g.X0 * c - g.Y0 * s, Y0 = g.X0 * s + g.Y0 * c,
                X1 = g.X1 * c - g.Y1 * s, Y1 = g.X1 * s + g.Y1 * c
            }).ToList();
        }

        private static double EvenOddArea(List<Seg> segs, double ang)
        {
            return Sweep(Rotate(segs, -ang)).Sum(p => ((p.Xrb - p.Xlb) + (p.Xrt - p.Xlt)) * (p.Yt - p.Yb) / 2);
        }

        private static List<RawPiece> Sweep(List<Seg> segs)
        {
            var ys = new List<double>();
            foreach (var s in segs) { ys.Add(s.Y0); ys.Add(s.Y1); }
            ys.Sort();
            var uy = new List<double>();
            foreach (var y in ys) if (uy.Count == 0 || y - uy[uy.Count - 1] > MERGE_TOL) uy.Add(y);

            var pieces = new List<RawPiece>();
            var open = new List<RawPiece>();
            for (int k = 0; k + 1 < uy.Count; k++)
            {
                double ya = uy[k], yb = uy[k + 1];
                double ym = (ya + yb) / 2;
                var cross = new List<double[]>(); // [xAtMid, xAtA, xAtB]
                foreach (var s in segs)
                {
                    double lo = Math.Min(s.Y0, s.Y1), hi = Math.Max(s.Y0, s.Y1);
                    if (!(lo < ym && ym < hi)) continue;
                    Func<double, double> xAt = y => s.X0 + (s.X1 - s.X0) * (y - s.Y0) / (s.Y1 - s.Y0);
                    cross.Add(new[] { xAt(ym), xAt(ya), xAt(yb) });
                }
                cross.Sort((a, b) => a[0].CompareTo(b[0]));
                var next = new List<RawPiece>();
                for (int i = 0; i + 1 < cross.Count; i += 2)
                {
                    var l = cross[i]; var r = cross[i + 1];
                    if (r[0] - l[0] < TOL) continue;
                    var np = new RawPiece { Yb = ya, Yt = yb, Xlb = l[1], Xrb = r[1], Xlt = l[2], Xrt = r[2] };
                    // 合併：上一切片中頂邊相符且兩側斜率相同
                    RawPiece match = open.FirstOrDefault(o =>
                        Math.Abs(o.Yt - ya) < MERGE_TOL &&
                        Math.Abs(o.Xlt - np.Xlb) < MATCH_TOL && Math.Abs(o.Xrt - np.Xrb) < MATCH_TOL &&
                        SameSlope(o.Xlb, o.Xlt, o.Yt - o.Yb, np.Xlb, np.Xlt, np.Yt - np.Yb) &&
                        SameSlope(o.Xrb, o.Xrt, o.Yt - o.Yb, np.Xrb, np.Xrt, np.Yt - np.Yb));
                    if (match != null)
                    {
                        match.Yt = yb; match.Xlt = np.Xlt; match.Xrt = np.Xrt;
                        next.Add(match);
                    }
                    else
                    {
                        pieces.Add(np);
                        next.Add(np);
                    }
                }
                open = next;
            }
            return pieces;
        }

        // 高或寬 < 0.5mm 的切片（微斜邊界造成）面積可忽略，不列為計算塊
        private static bool IsDegenerate(RawPiece p)
        {
            double h = p.Yt - p.Yb;
            double w = Math.Max(p.Xrb - p.Xlb, p.Xrt - p.Xlt);
            return h < 5e-4 || w < 5e-4 || RoughExact(p) < 1e-4;
        }
        private static double RoughExact(RawPiece p) => ((p.Xrb - p.Xlb) + (p.Xrt - p.Xlt)) * (p.Yt - p.Yb) / 2;
        private static double RoughRounded(RawPiece p) => R2((R2(p.Xrb - p.Xlb) + R2(p.Xrt - p.Xlt)) * R2(p.Yt - p.Yb) / 2);

        private static bool SameSlope(double xb1, double xt1, double h1, double xb2, double xt2, double h2)
        {
            if (h1 < TOL || h2 < TOL) return false;
            // 1mm 內的偏差視為同斜率（避免微斜牆心把同一矩形切成細條）
            double s1 = (xt1 - xb1) / h1, s2 = (xt2 - xb2) / h2;
            return Math.Abs(s1 - s2) < 1e-6 || (Math.Abs(xt1 - xb1) < MATCH_TOL && Math.Abs(xt2 - xb2) < MATCH_TOL);
        }

        private static string Classify(RawPiece p)
        {
            double wb = p.Xrb - p.Xlb, wt = p.Xrt - p.Xlt;
            bool leftV = Math.Abs(p.Xlt - p.Xlb) < MATCH_TOL;
            bool rightV = Math.Abs(p.Xrt - p.Xrb) < MATCH_TOL;
            if (leftV && rightV) return "rectangle";
            if (wb < MATCH_TOL || wt < MATCH_TOL) return "triangle";
            return "trapezoid";
        }

        // ------------------------------------------------------------------
        // 分割線：塊邊扣除邊界與已畫線（共線區間相減），避免重疊 Detail Line
        // ------------------------------------------------------------------
        private static List<double[]> ComputeSplitLines(List<List<BEdge>> loops, List<AreaPiece> pieces, Dictionary<BEdge, int> useRadii)
        {
            var drawn = new List<double[]>();
            foreach (var loop in loops)
                foreach (var e in loop)
                    if (!e.IsArc) drawn.Add(new[] { e.X0, e.Y0, e.X1, e.Y1 });

            var result = new List<double[]>();
            var candidates = new List<double[]>();
            foreach (var p in pieces)
            {
                if (p.Shape == "sector")
                {
                    candidates.Add(new[] { p.Vertices[0][0], p.Vertices[0][1], p.Vertices[1][0], p.Vertices[1][1] });
                    var last = p.Vertices[p.Vertices.Count - 1];
                    candidates.Add(new[] { p.Vertices[0][0], p.Vertices[0][1], last[0], last[1] });
                    continue;
                }
                if (p.Shape == "segment")
                {
                    var f = p.Vertices[0]; var l = p.Vertices[p.Vertices.Count - 1];
                    candidates.Add(new[] { f[0], f[1], l[0], l[1] });
                    continue;
                }
                for (int i = 0; i < p.Vertices.Count; i++)
                {
                    var a = p.Vertices[i]; var b = p.Vertices[(i + 1) % p.Vertices.Count];
                    candidates.Add(new[] { a[0], a[1], b[0], b[1] });
                }
            }

            foreach (var c in candidates)
            {
                foreach (var part in Subtract(c, drawn))
                {
                    result.Add(part);
                    drawn.Add(part);
                }
            }
            return result;
        }

        /// <summary>
        /// 移除一加一減的相同分塊：形狀、算式、頂點（1 mm 內，不計順序）相同而正負相反者成對移除，合計不變。
        /// 用於弧牆兩側皆為申請範圍時，一側扣扇形、另一側加回同一扇形的情形。回傳保留的分塊（原順序）。
        /// </summary>
        internal static List<AreaPiece> CancelOpposites(List<AreaPiece> pieces, out int pairs)
        {
            pairs = 0;
            var removed = new HashSet<AreaPiece>();
            foreach (var m in pieces.Where(p => p.Sign < 0))
            {
                var hit = pieces.FirstOrDefault(p => p.Sign > 0 && !removed.Contains(p) && SameRegion(p, m));
                if (hit == null) continue;
                removed.Add(hit);
                removed.Add(m);
                pairs++;
            }
            return pairs == 0 ? pieces : pieces.Where(p => !removed.Contains(p)).ToList();
        }

        private static bool SameRegion(AreaPiece a, AreaPiece b)
        {
            const double tol = 1e-3;
            if (a.Shape != b.Shape || a.Expression != b.Expression || a.Vertices.Count != b.Vertices.Count) return false;
            if (Math.Abs(a.RoundedArea - b.RoundedArea) > 1e-9) return false;
            bool Covers(AreaPiece p, AreaPiece q) =>
                p.Vertices.All(v => q.Vertices.Any(w => Math.Abs(v[0] - w[0]) <= tol && Math.Abs(v[1] - w[1]) <= tol));
            return Covers(a, b) && Covers(b, a);
        }

        // ------------------------------------------------------------------
        // 扣除形狀併入所屬加項（圈號一律為加項）
        // ------------------------------------------------------------------
        /// <summary>
        /// 將扣除分塊（例：樓梯中空）併入完整包含它的加項分塊：算式改為「加項-扣除=淨面積」，扣除形狀移入 Deductions、不另編號。
        /// 扣除跨越多個同圓心、同半徑的相鄰扇形時，先將這些扇形合併為一塊。
        /// 沒有單一加項可包含者原樣保留，由呼叫端警告。被合併、併入的分塊不在回傳清單內。
        /// </summary>
        internal static List<AreaPiece> AbsorbDeductions(List<AreaPiece> pieces, out int absorbed)
        {
            absorbed = 0;
            var list = new List<AreaPiece>(pieces);
            foreach (var m in pieces.Where(p => p.Sign < 0).ToList())
            {
                var host = list.Where(p => p.Sign > 0 && CanHost(p, m)).OrderBy(p => p.ExactArea).FirstOrDefault()
                           ?? FuseSectorsFor(list, m);
                if (host == null) continue;
                host.Deductions.Add(m);
                host.Expression += "-" + m.WrapNeg(m.Expression);
                host.ExactArea -= m.ExactArea;
                host.RoundedArea = R2(RawArea(host) - host.Deductions.Sum(RawArea));
                PlaceCenterOutsideDeductions(host);
                list.Remove(m);
                absorbed++;
            }
            return list;
        }

        /// <summary>以 2 位尺寸代入算式、尚未取位的面積（不含 Deductions）。</summary>
        private static double RawArea(AreaPiece p)
        {
            var d = p.Dimensions;
            switch (p.Shape)
            {
                case "rectangle": return d["width"] * d["height"];
                case "triangle": return d["base"] * d["height"] / 2;
                case "trapezoid": return (d["top"] + d["bottom"]) * d["height"] / 2;
            }
            double sector = 3.14 * d["radius"] * d["radius"] * d["angleDeg"] / 360;
            return p.Shape == "sector" ? sector
                : sector + (d["angleDeg"] > 180 ? 1 : -1) * d["chord"] * d["chordDistance"] / 2;
        }

        private static bool CanHost(AreaPiece p, AreaPiece m) =>
            p.ExactArea - m.ExactArea > 0.005 && Contains(p, m)
            && !p.Deductions.Any(d => InteriorPoints(m).Any(q => StrictlyInside(q, d)) || InteriorPoints(d).Any(q => StrictlyInside(q, m)));

        /// <summary>m 的頂點與邊中點都在 p 內或邊上（2 mm）。</summary>
        private static bool Contains(AreaPiece p, AreaPiece m)
        {
            for (int i = 0; i < m.Vertices.Count; i++)
            {
                var a = m.Vertices[i]; var b = m.Vertices[(i + 1) % m.Vertices.Count];
                foreach (double t in new[] { 0.0, 0.25, 0.5, 0.75 })
                {
                    var q = new[] { a[0] + (b[0] - a[0]) * t, a[1] + (b[1] - a[1]) * t };
                    if (!PointInPolygons(q[0], q[1], new List<List<double[]>> { p.Vertices }) && DistanceToEdges(q, p.Vertices) > 0.002) return false;
                }
            }
            return true;
        }

        private static bool StrictlyInside(double[] q, AreaPiece p) =>
            PointInPolygons(q[0], q[1], new List<List<double[]>> { p.Vertices }) && DistanceToEdges(q, p.Vertices) > 0.002;

        /// <summary>扇形／弓形內部取樣點。</summary>
        private static IEnumerable<double[]> InteriorPoints(AreaPiece m)
        {
            var c = m.Shape == "sector" ? m.Vertices[0] : new[] { m.Cx, m.Cy };
            return m.Vertices.Select(v => new[] { c[0] + (v[0] - c[0]) * 0.7, c[1] + (v[1] - c[1]) * 0.7 });
        }

        private static double DistanceToEdges(double[] q, List<double[]> poly)
        {
            double best = double.MaxValue;
            for (int i = 0; i < poly.Count; i++)
            {
                var a = poly[i]; var b = poly[(i + 1) % poly.Count];
                double dx = b[0] - a[0], dy = b[1] - a[1], l2 = dx * dx + dy * dy;
                double t = l2 < 1e-18 ? 0 : Math.Max(0, Math.Min(1, ((q[0] - a[0]) * dx + (q[1] - a[1]) * dy) / l2));
                best = Math.Min(best, Math.Sqrt(Sq(q[0] - a[0] - t * dx) + Sq(q[1] - a[1] - t * dy)));
            }
            return best;
        }

        /// <summary>扇形起角與圓心角（逆時針，rad）。</summary>
        private static double[] SectorSpan(AreaPiece p)
        {
            var c = p.Vertices[0];
            double R = Math.Sqrt(Sq(p.Vertices[1][0] - c[0]) + Sq(p.Vertices[1][1] - c[1]));
            double theta = 0;
            for (int i = 1; i + 1 < p.Vertices.Count; i++)
            {
                var a = p.Vertices[i]; var b = p.Vertices[i + 1];
                double ax = a[0] - c[0], ay = a[1] - c[1], bx = b[0] - c[0], by = b[1] - c[1];
                theta += Math.Atan2(ax * by - ay * bx, ax * bx + ay * by);
            }
            var s = theta >= 0 ? p.Vertices[1] : p.Vertices[p.Vertices.Count - 1];
            return new[] { Math.Atan2(s[1] - c[1], s[0] - c[0]), Math.Abs(theta), R };
        }

        /// <summary>合併被 m 跨越的同圓心、同半徑相鄰扇形；成功時改寫第一塊並自 list 移除其餘。</summary>
        private static AreaPiece FuseSectorsFor(List<AreaPiece> list, AreaPiece m)
        {
            const double tol = 0.002; // m
            var cand = list.Where(p => p.Sign > 0 && p.Shape == "sector" && p.Deductions.Count == 0
                && InteriorPoints(m).Any(q => StrictlyInside(q, p))).ToList();
            foreach (var seed in cand)
            {
                var c = seed.Vertices[0];
                var span = SectorSpan(seed);
                double R = span[2], start = span[0], sweep = span[1];
                var group = new List<AreaPiece> { seed };
                var rest = cand.Where(p => p != seed && Math.Abs(p.Vertices[0][0] - c[0]) < tol && Math.Abs(p.Vertices[0][1] - c[1]) < tol
                    && Math.Abs(SectorSpan(p)[2] - R) < tol).ToList();
                bool Meets(double a, double b) => 2 * R * Math.Abs(Math.Sin((a - b) / 2)) < tol;
                for (bool grown = true; grown;)
                {
                    grown = false;
                    foreach (var p in rest)
                    {
                        var s = SectorSpan(p);
                        if (Meets(s[0], start + sweep)) sweep += s[1];
                        else if (Meets(s[0] + s[1], start)) { start = s[0]; sweep += s[1]; }
                        else continue;
                        group.Add(p); rest.Remove(p); grown = true;
                        break;
                    }
                }
                if (group.Count < 2 || sweep > 2 * Math.PI + 1e-6) continue;
                var arc = new BEdge
                {
                    Cx = c[0], Cy = c[1], R = R, Theta = sweep, Ccw = true, IsArc = true,
                    X0 = c[0] + R * Math.Cos(start), Y0 = c[1] + R * Math.Sin(start),
                    X1 = c[0] + R * Math.Cos(start + sweep), Y1 = c[1] + R * Math.Sin(start + sweep)
                };
                var pts = ArcPoints(arc, 16 * group.Count);
                var fused = new AreaPiece { Shape = "sector", ExactArea = SectorArea(arc) };
                fused.Vertices.Add(c); fused.Vertices.AddRange(pts);
                if (!CanHost(fused, m)) continue;

                string degText = FmtDeg(sweep * 180 / Math.PI);
                seed.ExactArea = fused.ExactArea;
                seed.Vertices = fused.Vertices;
                seed.Dimensions["angleDeg"] = double.Parse(degText, CultureInfo.InvariantCulture);
                string r = Fmt(seed.Dimensions["radius"]);
                seed.Expression = $"{Fmt(3.14)}*{r}*{r}*{degText}/360";
                seed.RoundedArea = R2(RawArea(seed));
                var mid = pts[pts.Count / 2];
                seed.Cx = c[0] + (mid[0] - c[0]) * 0.6; seed.Cy = c[1] + (mid[1] - c[1]) * 0.6;
                seed.LabelEdges = new List<double[]> { Edge(c, pts[0], R) };
                foreach (var p in group.Skip(1)) list.Remove(p);
                return seed;
            }
            return null;
        }

        /// <summary>圈號位置移到扣除形狀以外、離各邊最遠處（同距離時靠近原位置）。</summary>
        private static void PlaceCenterOutsideDeductions(AreaPiece p)
        {
            double x0 = p.Vertices.Min(v => v[0]), x1 = p.Vertices.Max(v => v[0]), y0 = p.Vertices.Min(v => v[1]), y1 = p.Vertices.Max(v => v[1]);
            var net = new List<List<double[]>> { p.Vertices };
            net.AddRange(p.Deductions.Select(d => d.Vertices));
            double ox = p.Cx, oy = p.Cy, best = double.MinValue;
            const int n = 40;
            for (int i = 0; i <= n; i++)
                for (int j = 0; j <= n; j++)
                {
                    var q = new[] { x0 + (x1 - x0) * i / n, y0 + (y1 - y0) * j / n };
                    if (!PointInPolygons(q[0], q[1], net)) continue;
                    double score = net.Min(e => DistanceToEdges(q, e)) - 0.1 * Math.Sqrt(Sq(q[0] - ox) + Sq(q[1] - oy));
                    if (score > best) { best = score; p.Cx = q[0]; p.Cy = q[1]; }
                }
        }

        /// <summary>分塊的直線邊（扇形／弓形的弧以折線近似，弧段不列）。</summary>
        internal static List<double[]> StraightEdges(AreaPiece p)
        {
            var edges = new List<double[]>();
            int c = p.Vertices.Count;
            for (int i = 0; i < c; i++)
            {
                if (p.Shape == "sector" && i != 0 && i != c - 1) continue;
                if (p.Shape == "segment" && i != c - 1) continue;
                var a = p.Vertices[i]; var b = p.Vertices[(i + 1) % c];
                edges.Add(new[] { a[0], a[1], b[0], b[1] });
            }
            return edges;
        }

        /// <summary>分塊直線邊中屬於實際範圍者（與扣除形狀重疊的部分不列）。</summary>
        internal static List<double[]> NetStraightEdges(AreaPiece p)
        {
            var edges = StraightEdges(p);
            if (p.Deductions.Count == 0) return edges;
            var cut = p.Deductions.SelectMany(StraightEdges).ToList();
            return edges.SelectMany(e => Subtract(e, cut)).ToList();
        }

        /// <summary>分割線只留下仍為保留分塊邊線的部分（移除成對分塊後，扇形半徑線不再需要）。</summary>
        internal static List<double[]> KeepSplitLines(List<double[]> splitLines, IEnumerable<AreaPiece> kept)
        {
            var edges = kept.SelectMany(NetStraightEdges).ToList();
            var res = new List<double[]>();
            foreach (var s in splitLines)
            {
                var unused = Subtract(s, edges);
                if (unused.Count == 0) res.Add(s);
                else res.AddRange(Subtract(s, unused));
            }
            return res;
        }

        private static List<double[]> Subtract(double[] s, List<double[]> drawn)
        {
            double dx = s[2] - s[0], dy = s[3] - s[1];
            double L = Math.Sqrt(dx * dx + dy * dy);
            var outList = new List<double[]>();
            if (L < 1e-4) return outList;
            double ux = dx / L, uy = dy / L;
            var covered = new List<double[]>();
            foreach (var d in drawn)
            {
                // 共線判斷：兩端點到 s 的距離
                double d0 = Math.Abs((d[0] - s[0]) * uy - (d[1] - s[1]) * ux);
                double d1 = Math.Abs((d[2] - s[0]) * uy - (d[3] - s[1]) * ux);
                if (d0 > 1e-4 || d1 > 1e-4) continue;
                double t0 = (d[0] - s[0]) * ux + (d[1] - s[1]) * uy;
                double t1 = (d[2] - s[0]) * ux + (d[3] - s[1]) * uy;
                double lo = Math.Max(0, Math.Min(t0, t1)), hi = Math.Min(L, Math.Max(t0, t1));
                if (hi - lo > 1e-6) covered.Add(new[] { lo, hi });
            }
            covered.Sort((a, b) => a[0].CompareTo(b[0]));
            double cur = 0;
            foreach (var iv in covered)
            {
                if (iv[0] - cur > 1e-3)
                    outList.Add(new[] { s[0] + ux * cur, s[1] + uy * cur, s[0] + ux * iv[0], s[1] + uy * iv[0] });
                cur = Math.Max(cur, iv[1]);
            }
            if (L - cur > 1e-3)
                outList.Add(new[] { s[0] + ux * cur, s[1] + uy * cur, s[2], s[3] });
            return outList;
        }

        // ------------------------------------------------------------------
        // 共用：圓圈編號 ①…㊿、ⓐ…ⓩ
        // ------------------------------------------------------------------
        internal static string CircledNumber(int n)
        {
            if (n >= 1 && n <= 20) return char.ConvertFromUtf32(0x2460 + n - 1);
            if (n >= 21 && n <= 35) return char.ConvertFromUtf32(0x3251 + n - 21);
            if (n >= 36 && n <= 50) return char.ConvertFromUtf32(0x32B1 + n - 36);
            return "(" + n.ToString(CultureInfo.InvariantCulture) + ")";
        }

        internal static string CircledLetter(int index0)
        {
            if (index0 >= 0 && index0 < 26) return char.ConvertFromUtf32(0x24D0 + index0);
            return "(" + index0.ToString(CultureInfo.InvariantCulture) + ")";
        }

        // ------------------------------------------------------------------
        // 共用：2D 點在多邊形內（even-odd，邊界以折線近似）
        // ------------------------------------------------------------------
        internal static List<List<double[]>> ToPolylines(List<List<BEdge>> loops)
        {
            var polys = new List<List<double[]>>();
            foreach (var loop in loops)
            {
                var pts = new List<double[]>();
                foreach (var e in loop)
                {
                    if (e.IsArc)
                    {
                        var ap = ArcPoints(e, 24);
                        for (int i = 0; i < ap.Count - 1; i++) pts.Add(ap[i]);
                    }
                    else pts.Add(new[] { e.X0, e.Y0 });
                }
                if (pts.Count >= 3) polys.Add(pts);
            }
            return polys;
        }

        internal static bool PointInPolygons(double x, double y, List<List<double[]>> polys)
        {
            bool inside = false;
            foreach (var poly in polys)
            {
                for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
                {
                    double xi = poly[i][0], yi = poly[i][1], xj = poly[j][0], yj = poly[j][1];
                    if (((yi > y) != (yj > y)) && (x < (xj - xi) * (y - yi) / (yj - yi) + xi))
                        inside = !inside;
                }
            }
            return inside;
        }

        /// <summary>線段與多邊形邊界的交點參數 t（0~1）。</summary>
        internal static List<double> SegmentBoundaryIntersections(double x0, double y0, double x1, double y1, List<List<double[]>> polys)
        {
            var ts = new List<double>();
            double rx = x1 - x0, ry = y1 - y0;
            foreach (var poly in polys)
            {
                for (int i = 0; i < poly.Count; i++)
                {
                    var a = poly[i]; var b = poly[(i + 1) % poly.Count];
                    double sx = b[0] - a[0], sy = b[1] - a[1];
                    double denom = rx * sy - ry * sx;
                    if (Math.Abs(denom) < 1e-12) continue;
                    double qx = a[0] - x0, qy = a[1] - y0;
                    double t = (qx * sy - qy * sx) / denom;
                    double u = (qx * ry - qy * rx) / denom;
                    if (t >= -1e-9 && t <= 1 + 1e-9 && u >= -1e-9 && u <= 1 + 1e-9) ts.Add(Math.Max(0, Math.Min(1, t)));
                }
            }
            ts.Sort();
            return ts;
        }
    }
}
