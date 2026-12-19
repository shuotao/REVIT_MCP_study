using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace RevitMCP.Core
{
    /// <summary>
    /// 面積線自動修正的規劃（domain/permit-floor-area-formula.md 10.11 節）：把 AreaLineCheck 回報的「小缺口」與「線頭」
    /// 轉成端點的移動。純運算，無 Revit 依賴，座標單位 mm。
    ///
    /// 只動直線的端點，且一律沿著那條線自己的方向延伸或縮短到交點，不改線的角度：
    /// - 線頭（stub）：縮短到與目標線的交點。
    /// - 小缺口（gap）：延伸到與目標線的交點；兩條線只差一個角時，兩邊各移到共同的角點。
    /// 不自動修的情形（懸空端點、弧、目標端點已接著別的線、移動量超過上限、幾乎平行而沒對齊）一律列在 Skipped 並說明原因。
    /// 這裡只規劃；寫進模型、確認面積有沒有變，是 Revit 端的事。
    /// </summary>
    internal static class AreaLineFix
    {
        internal sealed class Fix
        {
            /// <summary>要移動端點的線。</summary>
            public string Id;
            /// <summary>0＝起點，1＝終點。</summary>
            public int End;
            public double[] From, To;
            public double MoveMm;
            /// <summary>"stub" 或 "gap"。</summary>
            public string Kind;
            public string TargetId;
            public string Message;
        }

        internal sealed class Skip
        {
            public string Code;
            public List<string> Ids = new List<string>();
            public double[] At;
            public string Reason;
        }

        internal sealed class Plan
        {
            public List<Fix> Fixes = new List<Fix>();
            public List<Skip> Skipped = new List<Skip>();
            /// <summary>修完後對同一批線再跑一次檢查的結果；沒有修正時為原本的結果。</summary>
            public AreaLineCheck.Report Before, After;
            /// <summary>同一批線、同一組修正得到同一個代碼；寫入時用來確認預覽與寫入看到的是同一件事。</summary>
            public string PlanId;
        }

        /// <summary>角度小於這個值就視為幾乎平行，延伸找不到可靠的交點。</summary>
        private const double ParallelDeg = 5.0;

        internal static Plan Build(IList<AreaLineCheck.Segment> segments, AreaLineCheck.Options options = null, double maxMoveMm = 50.0)
        {
            options = options ?? new AreaLineCheck.Options();
            var plan = new Plan { Before = AreaLineCheck.Check(segments, options) };
            var taken = new HashSet<string>();
            foreach (AreaLineCheck.Issue issue in plan.Before.Issues)
            {
                if (issue.Code == "dangling")
                {
                    plan.Skipped.Add(Skipped(issue, "附近沒有可以接的線，不知道要接到哪裡，請手動處理。"));
                    continue;
                }
                if (issue.Code != "gap" && issue.Code != "stub") continue;

                AreaLineCheck.Segment s = segments.FirstOrDefault(x => x.Id == issue.Ids[0]);
                AreaLineCheck.Segment t = segments.FirstOrDefault(x => x.Id == issue.Ids[1]);
                if (s == null || t == null) continue;
                if (s.IsArc || t.IsArc) { plan.Skipped.Add(Skipped(issue, "涉及圓弧，不自動修。")); continue; }
                int end = AreaLineCheck.Dist(issue.At, s.Start) <= AreaLineCheck.Dist(issue.At, s.End) ? 0 : 1;
                double[] p = end == 0 ? s.Start : s.End, far = end == 0 ? s.End : s.Start;

                var fixes = new List<Fix>();
                string reason;
                bool ok = issue.Code == "stub"
                    ? TryStub(s, end, p, far, t, options, fixes, out reason)
                    : TryGap(segments, s, end, p, far, t, issue.To, options, maxMoveMm, fixes, out reason);
                if (!ok) { plan.Skipped.Add(Skipped(issue, reason)); continue; }

                if (fixes.Any(f => taken.Contains(f.Id + "|" + f.End)))
                {
                    plan.Skipped.Add(Skipped(issue, "同一個端點已有另一項修正，不重複處理。"));
                    continue;
                }
                foreach (Fix f in fixes) { taken.Add(f.Id + "|" + f.End); plan.Fixes.Add(f); }
            }

            plan.After = plan.Fixes.Count == 0 ? plan.Before : AreaLineCheck.Check(Apply(segments, plan.Fixes), options);
            plan.PlanId = Identify(plan.Fixes);
            return plan;
        }

        /// <summary>套用修正，回傳新的線；原本的不動。</summary>
        internal static List<AreaLineCheck.Segment> Apply(IList<AreaLineCheck.Segment> segments, IEnumerable<Fix> fixes)
        {
            var moves = fixes.ToDictionary(f => f.Id + "|" + f.End);
            return segments.Select(s =>
            {
                var copy = new AreaLineCheck.Segment
                {
                    Id = s.Id, Start = (double[])s.Start.Clone(), End = (double[])s.End.Clone(),
                    Center = s.Center == null ? null : (double[])s.Center.Clone(), Sweep = s.Sweep
                };
                if (moves.TryGetValue(s.Id + "|0", out Fix a)) copy.Start = (double[])a.To.Clone();
                if (moves.TryGetValue(s.Id + "|1", out Fix b)) copy.End = (double[])b.To.Clone();
                return copy;
            }).ToList();
        }

        private static bool TryStub(AreaLineCheck.Segment s, int end, double[] p, double[] far, AreaLineCheck.Segment t,
            AreaLineCheck.Options o, List<Fix> fixes, out string reason)
        {
            reason = null;
            if (!AreaLineCheck.Intersect(far, p, t.Start, t.End, o.TouchMm, out double[] x))
            {
                reason = "找不到與目標線的交點。";
                return false;
            }
            double move = AreaLineCheck.Dist(p, x);
            fixes.Add(new Fix
            {
                Id = s.Id, End = end, From = p, To = x, MoveMm = move, Kind = "stub", TargetId = t.Id,
                Message = $"{s.Id} 的{EndName(end)}縮短 {F(move)} mm，到與 {t.Id} 的交點。"
            });
            return true;
        }

        private static bool TryGap(IList<AreaLineCheck.Segment> segments, AreaLineCheck.Segment s, int end, double[] p, double[] far,
            AreaLineCheck.Segment t, double[] q, AreaLineCheck.Options o, double maxMoveMm, List<Fix> fixes, out string reason)
        {
            reason = null;
            double length = AreaLineCheck.Dist(far, p);
            if (length < 1e-9) { reason = "這條線長度是零，不自動修。"; return false; }
            double[] u = { (p[0] - far[0]) / length, (p[1] - far[1]) / length };

            double tl = AreaLineCheck.Dist(t.Start, t.End);
            if (tl < 1e-9) { reason = "目標線長度是零，不自動修。"; return false; }
            double[] v = { (t.End[0] - t.Start[0]) / tl, (t.End[1] - t.Start[1]) / tl };
            double cross = u[0] * v[1] - u[1] * v[0];
            bool parallel = Math.Abs(cross) < Math.Sin(ParallelDeg * Math.PI / 180);

            int endpoint = AreaLineCheck.Dist(q, t.Start) <= o.TouchMm ? 0 : AreaLineCheck.Dist(q, t.End) <= o.TouchMm ? 1 : -1;

            if (parallel)
            {
                // 幾乎一直線的兩條線中間有個洞：只在橫向差不到接觸容許量時，把端點接到對面的端點
                double lateral = Math.Abs(u[0] * (q[1] - p[1]) - u[1] * (q[0] - p[0]));
                double gap = AreaLineCheck.Dist(p, q);
                if (endpoint < 0) { reason = "兩條線幾乎平行，延伸不會相交，請手動處理。"; return false; }
                if (lateral > o.TouchMm) { reason = $"兩條線幾乎平行而且沒有對齊（橫向差 {F(lateral)} mm），請手動處理。"; return false; }
                if (gap > maxMoveMm) { reason = $"需要移動 {F(gap)} mm，超過上限 {F(maxMoveMm)} mm。"; return false; }
                fixes.Add(Gap(s, end, p, q, gap, t, $"{s.Id} 的{EndName(end)}延伸 {F(gap)} mm，接到 {t.Id}。"));
                return true;
            }

            // 沿著自己的方向走到目標線（的延長線）：p + λu = t.Start + μv
            double wx = t.Start[0] - p[0], wy = t.Start[1] - p[1];
            double lambda = (wx * v[1] - wy * v[0]) / cross;
            double mu = (wx * u[1] - wy * u[0]) / cross;
            double[] x = { p[0] + lambda * u[0], p[1] + lambda * u[1] };
            if (Math.Abs(lambda) > maxMoveMm) { reason = $"需要移動 {F(Math.Abs(lambda))} mm，超過上限 {F(maxMoveMm)} mm。"; return false; }

            if (endpoint < 0)
            {
                // T 形：交點必須落在目標線上
                if (mu < -o.TouchMm || mu > tl + o.TouchMm) { reason = "延伸後的交點不在目標線上，請手動處理。"; return false; }
                if (lambda <= o.TouchMm) { reason = "延伸後的移動量太小，沒有明確的修法，請手動處理。"; return false; }
                fixes.Add(Gap(s, end, p, x, Math.Abs(lambda), t, $"{s.Id} 的{EndName(end)}延伸 {F(Math.Abs(lambda))} mm，接到 {t.Id}。"));
                return true;
            }

            // 兩條線的端點面對面，只差一個角：兩邊一起移到角點。對面的端點若已接著別的線，就不動它
            double[] e = endpoint == 0 ? t.Start : t.End;
            double nu = AreaLineCheck.Dist(e, x);
            if (Math.Abs(lambda) <= 1e-9 && nu <= 1e-9) { reason = "已經在角點上。"; return false; }
            if (nu > maxMoveMm) { reason = $"{t.Id} 需要移動 {F(nu)} mm，超過上限 {F(maxMoveMm)} mm。"; return false; }
            int ti = IndexOf(segments, t);
            if (nu > o.TouchMm && AreaLineCheck.Touches(segments, ti, e, o.TouchMm))
            {
                reason = $"{t.Id} 的這個端點已經接著別的線，移動會弄斷它，請手動處理。";
                return false;
            }
            if (Math.Abs(lambda) > 1e-9)
                fixes.Add(Gap(s, end, p, x, Math.Abs(lambda), t, $"{s.Id} 的{EndName(end)}移 {F(Math.Abs(lambda))} mm 到與 {t.Id} 的角點。"));
            if (nu > o.TouchMm)
                fixes.Add(Gap(t, endpoint, e, x, nu, s, $"{t.Id} 的{EndName(endpoint)}移 {F(nu)} mm 到與 {s.Id} 的角點。"));
            return fixes.Count > 0;
        }

        private static Fix Gap(AreaLineCheck.Segment s, int end, double[] from, double[] to, double move, AreaLineCheck.Segment target, string message) =>
            new Fix { Id = s.Id, End = end, From = from, To = to, MoveMm = move, Kind = "gap", TargetId = target.Id, Message = message };

        private static Skip Skipped(AreaLineCheck.Issue issue, string reason) =>
            new Skip { Code = issue.Code, Ids = new List<string>(issue.Ids), At = issue.At, Reason = reason };

        private static int IndexOf(IList<AreaLineCheck.Segment> segments, AreaLineCheck.Segment s)
        {
            for (int i = 0; i < segments.Count; i++) if (ReferenceEquals(segments[i], s)) return i;
            return -1;
        }

        private static string Identify(IEnumerable<Fix> fixes)
        {
            unchecked
            {
                ulong h = 1469598103934665603UL;
                foreach (string part in fixes.OrderBy(f => f.Id, StringComparer.Ordinal).ThenBy(f => f.End)
                             .Select(f => $"{f.Id}|{f.End}|{F(f.To[0], 2)}|{F(f.To[1], 2)};"))
                    foreach (char c in part) { h ^= c; h *= 1099511628211UL; }
                return h.ToString("x16", CultureInfo.InvariantCulture);
            }
        }

        private static string EndName(int end) => end == 0 ? "起點" : "終點";
        private static string F(double v, int decimals = 1) => v.ToString("F" + decimals, CultureInfo.InvariantCulture);
    }
}
