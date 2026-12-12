using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace RevitMCP.Core
{
    /// <summary>
    /// 面積線檢查（domain/permit-floor-area-formula.md 10.0 節步驟 A、10.10 節）的純運算：
    /// 懸空端點、小缺口、線頭超出交點、重疊、幾乎平行而貼得很近、過短的線、
    /// 微小的角度偏移（牆歪一點）、近乎直線的折角、近乎直角的角。
    /// 無 Revit 依賴，可離線測試。座標單位 mm，點為 [x, y]。
    /// 只回報，不修線：畫錯還是設計如此，由使用者判斷。
    /// 目前沒有接到 Revit（怎麼從視圖收集面積邊界線要實機驗證）。
    /// </summary>
    internal static class AreaLineCheck
    {
        /// <summary>一條線或一段弧。Center 為 null 是直線；Sweep 是弧的轉角（弧度），逆時針為正。</summary>
        internal sealed class Segment
        {
            public string Id;
            public double[] Start, End, Center;
            public double Sweep;

            public bool IsArc => Center != null;
            public double Radius => Dist(Center, Start);
            public double Length => IsArc ? Radius * Math.Abs(Sweep) : Dist(Start, End);
        }

        /// <summary>
        /// 容許量與門檻（mm、度）。預設值是作者的假設，沒有用真案圖校準；
        /// 切塊本身會把 1 mm 內的座標對齊（snapToleranceMm，上限 5），所以 TouchMm 預設與它一致。
        /// </summary>
        internal sealed class Options
        {
            /// <summary>端點碰到另一條線（距離在此以內）視為接上。</summary>
            public double TouchMm = 1.0;
            /// <summary>端點沒接上、但最近的線在這個距離以內：視為「小缺口」；超過就是懸空。</summary>
            public double GapMaxMm = 100.0;
            /// <summary>線超出另一條線的交點，多出來的線頭不超過這個長度才算「線頭」。</summary>
            public double StubMaxMm = 100.0;
            /// <summary>短於這個長度的線。與切塊的窄塊警告 narrowPieceMm 同值。</summary>
            public double ShortMm = 50.0;
            /// <summary>兩條幾乎平行的線，夾的距離在這個範圍內：貼得太近。</summary>
            public double NearParallelMm = 50.0;
            /// <summary>兩條線夾角在這個度數以內視為「幾乎平行」。</summary>
            public double ParallelDeg = 0.5;
            /// <summary>與主方向差多少度以內算「歪一點」（超過視為設計上的斜線）。</summary>
            public double SkewMaxDeg = 1.0;
            /// <summary>接在一起的兩條線，轉折不超過這個度數算「近乎直線的折角」。</summary>
            public double KinkMaxDeg = 2.0;
            /// <summary>小於這個度數的偏差視為沒有偏差（浮點誤差）。</summary>
            public double AngleEpsDeg = 0.02;
            /// <summary>
            /// 視圖內 Grid 的方向角（度，任意象限，沒有方向性）。與 Grid 同方向的線視為本來就是這個角度，不算歪。
            /// 沒有 Grid 或讀不到時為 null，只靠下面的「多數線」與「重複出現」判斷。
            /// </summary>
            public IList<double> GridAnglesDeg;
            /// <summary>同一個角度（差不到 AngleEpsDeg）出現幾條線以上，就視為真的有這個角度、不算歪。</summary>
            public int RepeatMin = 3;
        }

        internal sealed class Issue
        {
            /// <summary>dangling、gap、stub、overlap、near-parallel、short、skew、kink、corner。</summary>
            public string Code;
            /// <summary>stop：建議先修好再往下做（面積可能不是設計者要的形狀）；note：提醒，看過可繼續。</summary>
            public string Severity;
            public List<string> Ids = new List<string>();
            /// <summary>問題位置。</summary>
            public double[] At;
            /// <summary>缺口、懸空、線頭要接到的最近一點。</summary>
            public double[] To;
            /// <summary>主要數值：缺口／線頭／距離／長度（mm），歪斜／折角（度）。沒有其他線可量時為 null。</summary>
            public double? Measure;
            /// <summary>歪斜造成的橫向偏移（mm）。</summary>
            public double? DriftMm;
            public string Message;
        }

        internal sealed class Report
        {
            public int SegmentCount;
            /// <summary>歪斜檢查用的基準方向（度，折到 (-45, 45]，直線的方向角）；沒有直線時為 null。</summary>
            public double? SkewReferenceDeg;
            public List<Issue> Issues = new List<Issue>();
            public int StopCount => Issues.Count(i => i.Severity == "stop");
            public int NoteCount => Issues.Count(i => i.Severity == "note");
            public bool HasStop => StopCount > 0;
            public int Count(string code) => Issues.Count(i => i.Code == code);
        }

        private const double Eps = 1e-9;

        internal static Report Check(IList<Segment> segments, Options options = null)
        {
            Options o = options ?? new Options();
            var report = new Report { SegmentCount = segments.Count };
            var skewed = new HashSet<int>();

            CheckShort(segments, o, report);
            CheckEnds(segments, o, report);
            CheckPairs(segments, o, report);
            CheckSkew(segments, o, report, skewed);
            CheckNodes(segments, o, report, skewed);

            report.Issues = report.Issues
                .OrderBy(i => i.Severity == "stop" ? 0 : 1).ThenBy(i => i.Code, StringComparer.Ordinal)
                .ThenBy(i => string.Join(",", i.Ids), StringComparer.Ordinal).ToList();
            return report;
        }

        #region 短線

        private static void CheckShort(IList<Segment> segments, Options o, Report report)
        {
            foreach (Segment s in segments)
                if (s.Length <= o.ShortMm)
                    report.Issues.Add(new Issue
                    {
                        Code = "short", Severity = "note", Ids = { s.Id }, At = Mid(s), Measure = s.Length,
                        Message = $"{s.Id} 只有 {F(s.Length)} mm 長，可能是多餘的線頭或畫錯的短線。"
                    });
        }

        #endregion

        #region 端點：懸空、小缺口、線頭

        private static void CheckEnds(IList<Segment> segments, Options o, Report report)
        {
            var seenGaps = new HashSet<string>();
            for (int i = 0; i < segments.Count; i++)
            {
                Segment s = segments[i];
                bool closed = Dist(s.Start, s.End) <= o.TouchMm; // 自己頭尾相接（整圓）
                for (int end = 0; end < 2; end++)
                {
                    double[] p = end == 0 ? s.Start : s.End;
                    if (closed || Touches(segments, i, p, o.TouchMm)) continue;
                    if (Stub(segments, i, end, o, out Issue stub)) { report.Issues.Add(stub); continue; }

                    double best = double.PositiveInfinity;
                    int bestIndex = -1;
                    double[] bestPoint = null;
                    for (int j = 0; j < segments.Count; j++)
                    {
                        if (j == i) continue;
                        double d = Nearest(segments[j], p, out double[] q);
                        if (d < best) { best = d; bestIndex = j; bestPoint = q; }
                    }
                    if (bestIndex < 0)
                    {
                        report.Issues.Add(new Issue
                        {
                            Code = "dangling", Severity = "stop", Ids = { s.Id }, At = p,
                            Message = $"{s.Id} 的{EndName(end)}沒有接到任何線，圖上也沒有其他線。"
                        });
                    }
                    else if (best <= o.GapMaxMm)
                    {
                        // 兩個面對面的端點會各報一次，合成一則
                        string key = PairKey(p, bestPoint);
                        if (!seenGaps.Add(key)) continue;
                        report.Issues.Add(new Issue
                        {
                            Code = "gap", Severity = "stop", Ids = { s.Id, segments[bestIndex].Id }, At = p, To = bestPoint, Measure = best,
                            Message = $"{s.Id} 的{EndName(end)}與 {segments[bestIndex].Id} 差 {F(best)} mm 沒有接上：Revit 可能仍算出面積，但圍出的形狀不一定是設計者要的。"
                        });
                    }
                    else
                    {
                        report.Issues.Add(new Issue
                        {
                            Code = "dangling", Severity = "stop", Ids = { s.Id, segments[bestIndex].Id }, At = p, To = bestPoint, Measure = best,
                            Message = $"{s.Id} 的{EndName(end)}沒有接到任何線，最近的 {segments[bestIndex].Id} 在 {F(best)} mm 外。"
                        });
                    }
                }
            }
        }

        /// <summary>這個端點是否碰到別條線（端點對端點，或落在別條線中間，如 T 形接合）。</summary>
        internal static bool Touches(IList<Segment> segments, int self, double[] p, double touchMm)
        {
            for (int j = 0; j < segments.Count; j++)
                if (j != self && Nearest(segments[j], p, out _) <= touchMm) return true;
            return false;
        }

        /// <summary>
        /// 線穿過另一條線後多出一小段：端點沒接上，但沿著這條線往回走，不遠處就切過別條線。
        /// 只處理直線與直線。多出來的長度要大於 TouchMm（否則算接上）且不超過 StubMaxMm。
        /// </summary>
        private static bool Stub(IList<Segment> segments, int index, int end, Options o, out Issue issue)
        {
            issue = null;
            Segment s = segments[index];
            if (s.IsArc) return false;
            double[] p = end == 0 ? s.Start : s.End, far = end == 0 ? s.End : s.Start;
            double best = double.PositiveInfinity;
            int target = -1;
            for (int j = 0; j < segments.Count; j++)
            {
                Segment t = segments[j];
                if (j == index || t.IsArc) continue;
                if (!Intersect(far, p, t.Start, t.End, o.TouchMm, out double[] x)) continue;
                double stub = Dist(p, x);
                if (stub > o.TouchMm && stub <= o.StubMaxMm && stub < best) { best = stub; target = j; }
            }
            if (target < 0) return false;
            issue = new Issue
            {
                Code = "stub", Severity = "note", Ids = { s.Id, segments[target].Id }, At = p, Measure = best,
                Message = $"{s.Id} 的{EndName(end)}超出與 {segments[target].Id} 的交點 {F(best)} mm，留下一小段線頭。"
            };
            return true;
        }

        /// <summary>線段 a→b（可超出 b）與線段 c→d 的交點；交點要落在 c→d 上（兩端各容許 tol），且落在 a→b 之內。</summary>
        internal static bool Intersect(double[] a, double[] b, double[] c, double[] d, double tol, out double[] x)
        {
            x = null;
            double rx = b[0] - a[0], ry = b[1] - a[1], sx = d[0] - c[0], sy = d[1] - c[1];
            double denom = rx * sy - ry * sx;
            if (Math.Abs(denom) < Eps * Math.Max(1, Math.Sqrt(rx * rx + ry * ry) * Math.Sqrt(sx * sx + sy * sy))) return false;
            double t = ((c[0] - a[0]) * sy - (c[1] - a[1]) * sx) / denom;
            double u = ((c[0] - a[0]) * ry - (c[1] - a[1]) * rx) / denom;
            double lengthAB = Math.Sqrt(rx * rx + ry * ry), lengthCD = Math.Sqrt(sx * sx + sy * sy);
            if (t < 0 || t > 1) return false;
            if (u * lengthCD < -tol || u * lengthCD > lengthCD + tol) return false;
            x = new[] { a[0] + t * rx, a[1] + t * ry };
            return true;
        }

        #endregion

        #region 兩條線之間：重疊、貼太近

        private static void CheckPairs(IList<Segment> segments, Options o, Report report)
        {
            for (int i = 0; i < segments.Count; i++)
                for (int j = i + 1; j < segments.Count; j++)
                {
                    Segment s = segments[i], t = segments[j];
                    if (s.IsArc || t.IsArc || s.Length <= o.TouchMm || t.Length <= o.TouchMm) continue;
                    double[] u = Unit(s), v = Unit(t);
                    double angle = Math.Acos(Math.Min(1, Math.Abs(u[0] * v[0] + u[1] * v[1]))) * 180 / Math.PI;
                    if (angle > o.ParallelDeg) continue;

                    // 把 t 的兩端投影到 s 的軸上
                    double t0 = Along(s, u, t.Start), t1 = Along(s, u, t.End);
                    double from = Math.Max(0, Math.Min(t0, t1)), to = Math.Min(s.Length, Math.Max(t0, t1));
                    double overlap = to - from;
                    if (overlap <= o.TouchMm) continue; // 首尾相接或沒有交集
                    // t 在重疊範圍兩端離 s 的距離（t 與 s 夾角很小，沿 t 線性內插）
                    double Gap(double along)
                    {
                        double span = t1 - t0;
                        double r = Math.Abs(span) < Eps ? 0 : (along - t0) / span;
                        double signed0 = Across(s, u, t.Start), signed1 = Across(s, u, t.End);
                        return Math.Abs(signed0 + r * (signed1 - signed0));
                    }
                    double g0 = Gap(from), g1 = Gap(to), near = Math.Min(g0, g1), far = Math.Max(g0, g1);
                    double[] at = new[] { s.Start[0] + u[0] * (from + to) / 2, s.Start[1] + u[1] * (from + to) / 2 };

                    if (far <= o.TouchMm)
                        report.Issues.Add(new Issue
                        {
                            Code = "overlap", Severity = "note", Ids = { s.Id, t.Id }, At = at, Measure = overlap,
                            Message = $"{s.Id} 與 {t.Id} 重疊 {F(overlap)} mm（兩線幾乎在同一條直線上）。"
                        });
                    else if (far <= o.NearParallelMm)
                        report.Issues.Add(new Issue
                        {
                            Code = "near-parallel", Severity = "note", Ids = { s.Id, t.Id }, At = at, Measure = far,
                            Message = $"{s.Id} 與 {t.Id} 幾乎平行，並排 {F(overlap)} mm，相距 {F(near)}～{F(far)} mm：之間會夾出很窄的一條。"
                        });
                }
        }

        #endregion

        #region 角度：歪斜、折角、直角

        /// <summary>
        /// 與基準方向差一點點的線：差 AngleEpsDeg 以上、SkewMaxDeg 以內，且橫向偏移超過 TouchMm。
        /// 基準不是平均，是「近乎同向的線」依長度加權的中位數：一條離群的長線不會把其他正常的線拉成「歪」。
        /// 下列三種都視為本來就是這個角度，不報：與中位數同向、與 Grid 同向、同一個角度重複出現 RepeatMin 條以上。
        /// 一棟建築有兩個以上方向時，只看得出離主方向很近的線；其他方向靠 kink、corner 與切塊後的窄塊警告。
        /// </summary>
        private static void CheckSkew(IList<Segment> segments, Options o, Report report, HashSet<int> skewed)
        {
            var lines = segments.Where(s => !s.IsArc && s.Length > Eps).ToList();
            if (lines.Count == 0) return;
            // d0 只用來決定「哪一組是主軸」與折角時的起點，不當成基準
            double d0 = AreaDecomposer.DominantAngle(lines.Select(s => new List<double[]> { s.Start, s.End }).ToList()) * 180 / Math.PI;
            var near = lines.Select(s => new { Seg = s, Delta = Fold(Angle(s) - d0) })
                .Where(x => Math.Abs(x.Delta) <= o.SkewMaxDeg).OrderBy(x => x.Delta).ThenBy(x => x.Seg.Id, StringComparer.Ordinal).ToList();
            if (near.Count == 0) return;

            double half = near.Sum(x => x.Seg.Length) / 2, run = 0, median = near[0].Delta;
            foreach (var x in near)
            {
                run += x.Seg.Length;
                if (run >= half) { median = x.Delta; break; }
            }
            report.SkewReferenceDeg = Fold(d0 + median);

            var references = new List<double> { median };
            if (o.GridAnglesDeg != null)
                references.AddRange(o.GridAnglesDeg.Select(g => Fold(g - d0)));

            foreach (var x in near)
            {
                double off = references.Min(r => Math.Abs(x.Delta - r));
                if (off < o.AngleEpsDeg || off > o.SkewMaxDeg) continue;
                if (near.Count(y => Math.Abs(y.Delta - x.Delta) < o.AngleEpsDeg) >= o.RepeatMin) continue;
                double drift = x.Seg.Length * Math.Sin(off * Math.PI / 180);
                if (drift <= o.TouchMm) continue;
                skewed.Add(segments.IndexOf(x.Seg));
                report.Issues.Add(new Issue
                {
                    Code = "skew", Severity = "note", Ids = { x.Seg.Id }, At = Mid(x.Seg), Measure = off, DriftMm = drift,
                    Message = $"{x.Seg.Id} 與同方向的多數線（或 Grid）差 {F(off, 3)}°，兩端橫向差 {F(drift)} mm：看起來該是正交的線，但歪了一點。"
                });
            }
        }

        /// <summary>
        /// 兩條直線端點對端點接在一起（沒有第三條線經過）時看它們的夾角：
        /// 近乎一直線（轉折 AngleEpsDeg～KinkMaxDeg）是折角；近乎直角（離 90° AngleEpsDeg～SkewMaxDeg）是不正的角。
        /// 其中一條已被回報為歪斜時不再重複回報。
        /// </summary>
        private static void CheckNodes(IList<Segment> segments, Options o, Report report, HashSet<int> skewed)
        {
            for (int i = 0; i < segments.Count; i++)
                for (int j = i + 1; j < segments.Count; j++)
                {
                    Segment s = segments[i], t = segments[j];
                    if (s.IsArc || t.IsArc || skewed.Contains(i) || skewed.Contains(j)) continue;
                    for (int a = 0; a < 2; a++)
                        for (int b = 0; b < 2; b++)
                        {
                            double[] p = a == 0 ? s.Start : s.End, q = b == 0 ? t.Start : t.End;
                            if (Dist(p, q) > o.TouchMm) continue;
                            if (OthersAt(segments, i, j, p, o.TouchMm)) continue;
                            double[] away1 = Direction(s, a), away2 = Direction(t, b); // 離開接點的方向
                            if (away1 == null || away2 == null) continue;
                            double between = Math.Acos(Math.Max(-1, Math.Min(1, away1[0] * away2[0] + away1[1] * away2[1]))) * 180 / Math.PI;
                            double bend = 180 - between, offSquare = Math.Abs(between - 90), shorter = Math.Min(s.Length, t.Length);
                            Func<double, bool> visible = deg => shorter * Math.Sin(deg * Math.PI / 180) > o.TouchMm; // 小於容許量的偏移，切塊會自己對齊
                            if (bend >= o.AngleEpsDeg && bend <= o.KinkMaxDeg && visible(bend))
                                report.Issues.Add(new Issue
                                {
                                    Code = "kink", Severity = "note", Ids = { s.Id, t.Id }, At = p, Measure = bend,
                                    Message = $"{s.Id} 與 {t.Id} 接點處轉折 {F(bend, 3)}°：近乎一直線，但有一個小折角。"
                                });
                            else if (offSquare >= o.AngleEpsDeg && offSquare <= o.SkewMaxDeg && visible(offSquare))
                                report.Issues.Add(new Issue
                                {
                                    Code = "corner", Severity = "note", Ids = { s.Id, t.Id }, At = p, Measure = offSquare,
                                    Message = $"{s.Id} 與 {t.Id} 的夾角是 {F(between, 3)}°，差直角 {F(offSquare, 3)}°。"
                                });
                        }
                }
        }

        private static bool OthersAt(IList<Segment> segments, int i, int j, double[] p, double touchMm)
        {
            for (int k = 0; k < segments.Count; k++)
                if (k != i && k != j && Nearest(segments[k], p, out _) <= touchMm) return true;
            return false;
        }

        #endregion

        #region 幾何

        internal static double Dist(double[] a, double[] b) => Math.Sqrt((a[0] - b[0]) * (a[0] - b[0]) + (a[1] - b[1]) * (a[1] - b[1]));

        private static double[] Mid(Segment s) => s.IsArc
            ? PointOnArc(s, 0.5)
            : new[] { (s.Start[0] + s.End[0]) / 2, (s.Start[1] + s.End[1]) / 2 };

        private static double[] PointOnArc(Segment s, double t)
        {
            double a = Math.Atan2(s.Start[1] - s.Center[1], s.Start[0] - s.Center[0]) + s.Sweep * t, r = s.Radius;
            return new[] { s.Center[0] + r * Math.Cos(a), s.Center[1] + r * Math.Sin(a) };
        }

        private static double[] Unit(Segment s)
        {
            double length = Dist(s.Start, s.End);
            return new[] { (s.End[0] - s.Start[0]) / length, (s.End[1] - s.Start[1]) / length };
        }

        /// <summary>沿 s 軸的位置（從起點算）。</summary>
        private static double Along(Segment s, double[] u, double[] p) => (p[0] - s.Start[0]) * u[0] + (p[1] - s.Start[1]) * u[1];

        /// <summary>離開 s 軸的有號垂直距離。</summary>
        private static double Across(Segment s, double[] u, double[] p) => -(p[0] - s.Start[0]) * u[1] + (p[1] - s.Start[1]) * u[0];

        /// <summary>直線的方向角（度），折到 (-90, 90]：線沒有方向。</summary>
        private static double Angle(Segment s)
        {
            double deg = Math.Atan2(s.End[1] - s.Start[1], s.End[0] - s.Start[0]) * 180 / Math.PI;
            while (deg > 90) deg -= 180;
            while (deg <= -90) deg += 180;
            return deg;
        }

        /// <summary>把角度差折到 (-45, 45]：與最近的軸（0°或 90°）之差。</summary>
        private static double Fold(double deg)
        {
            deg -= 90 * Math.Round(deg / 90);
            return deg <= -45 ? deg + 90 : deg;
        }

        /// <summary>離開某端點的單位方向；零長度回 null。</summary>
        private static double[] Direction(Segment s, int end)
        {
            double[] from = end == 0 ? s.Start : s.End, to = end == 0 ? s.End : s.Start;
            double length = Dist(from, to);
            return length < Eps ? null : new[] { (to[0] - from[0]) / length, (to[1] - from[1]) / length };
        }

        /// <summary>點到線或弧的距離，並回傳線上最近的一點。</summary>
        internal static double Nearest(Segment s, double[] p, out double[] nearest)
        {
            if (!s.IsArc)
            {
                double dx = s.End[0] - s.Start[0], dy = s.End[1] - s.Start[1], l2 = dx * dx + dy * dy;
                double t = l2 < Eps ? 0 : Math.Max(0, Math.Min(1, ((p[0] - s.Start[0]) * dx + (p[1] - s.Start[1]) * dy) / l2));
                nearest = new[] { s.Start[0] + t * dx, s.Start[1] + t * dy };
                return Dist(p, nearest);
            }
            double r = s.Radius, vx = p[0] - s.Center[0], vy = p[1] - s.Center[1], vl = Math.Sqrt(vx * vx + vy * vy);
            if (vl > Eps)
            {
                double start = Math.Atan2(s.Start[1] - s.Center[1], s.Start[0] - s.Center[0]);
                double along = Math.Atan2(vy, vx) - start;
                double sign = s.Sweep >= 0 ? 1 : -1;
                along = ((along * sign) % (2 * Math.PI) + 2 * Math.PI) % (2 * Math.PI);
                if (along <= Math.Abs(s.Sweep))
                {
                    nearest = new[] { s.Center[0] + vx / vl * r, s.Center[1] + vy / vl * r };
                    return Math.Abs(vl - r);
                }
            }
            double[] end = PointOnArc(s, 1);
            double toStart = Dist(p, s.Start), toEnd = Dist(p, end);
            nearest = toStart <= toEnd ? s.Start : end;
            return Math.Min(toStart, toEnd);
        }

        private static string PairKey(double[] a, double[] b)
        {
            string x = $"{Math.Round(a[0], 1):F1},{Math.Round(a[1], 1):F1}", y = $"{Math.Round(b[0], 1):F1},{Math.Round(b[1], 1):F1}";
            return string.CompareOrdinal(x, y) <= 0 ? x + "|" + y : y + "|" + x;
        }

        private static string EndName(int end) => end == 0 ? "起點" : "終點";

        private static string F(double v, int decimals = 1) => v.ToString("F" + decimals, CultureInfo.InvariantCulture);

        #endregion
    }
}
