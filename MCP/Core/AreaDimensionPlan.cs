using System;
using System.Collections.Generic;
using System.Linq;

namespace RevitMCP.Core
{
    /// <summary>
    /// 計算式每個數字在圖上該有的尺寸，以及圖上實際有的尺寸能不能涵蓋它們（無 Revit 依賴，可離線測試）。
    /// 方法定義於 domain/permit-floor-area-formula.md 第 10.9 節。座標單位 mm，點為 [x, y]。
    /// 目前只有規劃與稽核；尚未接到 Revit（建立尺寸、讀回尺寸的部分要實機驗證後再做）。
    /// </summary>
    internal static class AreaDimensionPlan
    {
        /// <summary>
        /// 一個要標的尺寸。A 側、B 側各是一條線（兩點）；兩點相同代表「一個點」。
        /// 邊長：A、B 側各是邊的一個端點。高：A 側是頂點（或一條平行邊），B 側是底邊所在的直線。
        /// 半徑：A 側是圓心，B 側是弧上一點（弧上任一點皆可，稽核只看是否在圓上）。
        /// </summary>
        internal sealed class Required
        {
            public string Kind;            // edge / height / radius
            public double ValueMm;         // 未取位的長度
            public decimal ValueM;         // 算式中印出的值（已取位）
            public double[] A1, A2, B1, B2;
            /// <summary>用到這個尺寸的塊（pieces 的索引）。相鄰兩塊共用同一段跨距時只有一個尺寸。</summary>
            public List<int> PieceIndexes = new List<int>();
            /// <summary>這個尺寸在該塊算式裡的角色，例如「底」「高」「弦長」。僅供報告。</summary>
            public string Role;
            /// <summary>矩形的邊標在對邊也一樣好讀：對邊的兩個端點。其他形狀為 null。</summary>
            public double[] AltA, AltB;

            public bool IsRadius => Kind == "radius";
        }

        /// <summary>圖上實際量到的一個尺寸。radial 尺寸的 PointA 是圓心（讀不到時為 null）、PointB 是弧上的點。</summary>
        internal sealed class Measured
        {
            public string Kind = "linear"; // linear / radial
            public double ValueMm;
            public double[] PointA, PointB;
            public string Id;
        }

        internal sealed class PlanResult
        {
            public List<Required> Items = new List<Required>();
            /// <summary>各塊要標的數字總數（不去重）。與算式的長度個數必須相等。</summary>
            public int NumberCount;
            public List<string> Errors = new List<string>();
        }

        internal sealed class AuditResult
        {
            public List<Required> Covered = new List<Required>();
            public List<Required> Missing = new List<Required>();
            /// <summary>圖上有、但沒有任何算式數字用到的尺寸（只提醒，不算錯）。</summary>
            public List<Measured> Unused = new List<Measured>();
            public int NumberCount;
            public int CoveredNumbers;
            public bool Ok => Missing.Count == 0;
        }

        private const double SameMm = 1.0;       // 端點視為同一點的容許量
        private const double ShapeMm = 0.01;     // 幾何推導的容許量：值來自同一份座標，不該差到這個程度
        private const double PerpendicularRad = 0.5 * Math.PI / 180;

        #region 規劃

        /// <summary>每一塊要標哪些尺寸。矩形 2 個、三角形 2 個、梯形 3 個、弓形 3 個（半圓 1 個）。</summary>
        internal static PlanResult Plan(IList<AreaDecomposer.Piece> pieces, int lengthDecimals)
        {
            var result = new PlanResult();
            for (int i = 0; i < pieces.Count; i++)
            {
                AreaDecomposer.Piece p = pieces[i];
                var items = new List<Required>();
                string error = null;
                if (p.IsSegment) error = PlanSegment(p, lengthDecimals, items);
                else if (p.IsTrapezoid) error = PlanTrapezoid(p, lengthDecimals, items);
                else if (p.Shape == "triangle") error = PlanTriangle(p, lengthDecimals, items);
                else if (p.Shape == "rectangle") error = PlanRectangle(p, lengthDecimals, items);
                else error = "不認得的形狀 " + p.Shape;

                if (error != null) { result.Errors.Add($"第 {i + 1} 塊（{p.Shape}）：{error}"); continue; }
                result.NumberCount += items.Count;
                foreach (Required item in items) Add(result.Items, item, i);
            }
            return result;
        }

        private static void Add(List<Required> all, Required item, int pieceIndex)
        {
            Required same = all.FirstOrDefault(o => o.Kind == item.Kind && o.ValueM == item.ValueM && SameSpan(o, item));
            if (same == null) { item.PieceIndexes.Add(pieceIndex); all.Add(item); return; }
            if (same.Kind == "edge") NarrowToShared(same, item);
            if (!same.PieceIndexes.Contains(pieceIndex)) same.PieceIndexes.Add(pieceIndex);
        }

        /// <summary>兩塊共用的邊：之後兩塊都用這一段，不再接受各自的對邊（貪婪合併，先到的塊決定，不保證全域最少）。</summary>
        private static void NarrowToShared(Required kept, Required other)
        {
            foreach (double[][] a in EdgeSpans(kept))
                foreach (double[][] b in EdgeSpans(other))
                    if (SameEdge(a, b))
                    {
                        kept.A1 = kept.A2 = a[0]; kept.B1 = kept.B2 = a[1];
                        kept.AltA = kept.AltB = null;
                        return;
                    }
        }

        /// <summary>邊的所有可接受位置：本身，加上矩形的對邊。</summary>
        private static IEnumerable<double[][]> EdgeSpans(Required r)
        {
            yield return new[] { r.A1, r.B1 };
            if (r.AltA != null) yield return new[] { r.AltA, r.AltB };
        }

        private static bool SameEdge(double[][] a, double[][] b) =>
            (Near(a[0], b[0]) && Near(a[1], b[1])) || (Near(a[0], b[1]) && Near(a[1], b[0]));

        private static bool SameSpan(Required a, Required b)
        {
            if (a.Kind == "edge") return EdgeSpans(a).Any(x => EdgeSpans(b).Any(y => SameEdge(x, y)));
            if (a.Kind == "radius") return Near(a.A1, b.A1) && Math.Abs(a.ValueMm - b.ValueMm) <= SameMm;
            // height：兩側的線各自重合（兩點順序無關），A 側若是點則點重合
            return SameLine(a.A1, a.A2, b.A1, b.A2) && SameLine(a.B1, a.B2, b.B1, b.B2);
        }

        private static Required Edge(double[] p, double[] q, int decimals, string role) => new Required
        {
            Kind = "edge", ValueMm = Dist(p, q), ValueM = AreaDecomposer.RoundLengthM(Dist(p, q), decimals),
            A1 = p, A2 = p, B1 = q, B2 = q, Role = role
        };

        private static Required Height(double[] a1, double[] a2, double[] b1, double[] b2, double value, int decimals, string role) => new Required
        {
            Kind = "height", ValueMm = value, ValueM = AreaDecomposer.RoundLengthM(value, decimals), A1 = a1, A2 = a2, B1 = b1, B2 = b2, Role = role
        };

        private static string PlanRectangle(AreaDecomposer.Piece p, int decimals, List<Required> items)
        {
            if (p.Vertices.Count != 4) return "矩形應有 4 個頂點";
            double[] d = p.DimensionsMm;
            Required w = Edge(p.Vertices[0], p.Vertices[1], decimals, "寬"), h = Edge(p.Vertices[1], p.Vertices[2], decimals, "高");
            // 水平條會把座標對調，邊的順序可能與 DimensionsMm 相反；算式的 a×b 與順序無關，兩種都接受
            bool straight = Math.Abs(w.ValueMm - d[0]) <= ShapeMm && Math.Abs(h.ValueMm - d[1]) <= ShapeMm;
            bool swapped = Math.Abs(w.ValueMm - d[1]) <= ShapeMm && Math.Abs(h.ValueMm - d[0]) <= ShapeMm;
            if (!straight && !swapped) return "頂點與尺寸對不上";
            w.AltA = p.Vertices[3]; w.AltB = p.Vertices[2];
            h.AltA = p.Vertices[0]; h.AltB = p.Vertices[3];
            items.Add(w); items.Add(h);
            return null;
        }

        private static string PlanTriangle(AreaDecomposer.Piece p, int decimals, List<Required> items)
        {
            if (p.Vertices.Count != 3) return "三角形應有 3 個頂點";
            double[] d = p.DimensionsMm;
            for (int i = 0; i < 3; i++)
            {
                double[] a = p.Vertices[i], b = p.Vertices[(i + 1) % 3], apex = p.Vertices[(i + 2) % 3];
                double edge = Dist(a, b), height = LineDistance(apex, a, b);
                bool straight = Math.Abs(edge - d[0]) <= ShapeMm && Math.Abs(height - d[1]) <= ShapeMm;
                bool swapped = Math.Abs(edge - d[1]) <= ShapeMm && Math.Abs(height - d[0]) <= ShapeMm;
                if (!straight && !swapped) continue;
                items.Add(Edge(a, b, decimals, "底"));
                items.Add(Height(apex, apex, a, b, height, decimals, "高"));
                return null;
            }
            return "找不到一條邊與其對頂點的高同時等於算式的兩個長度";
        }

        private static string PlanTrapezoid(AreaDecomposer.Piece p, int decimals, List<Required> items)
        {
            if (p.Vertices.Count != 4) return "梯形應有 4 個頂點";
            List<double[]> v = p.Vertices;
            double[] d = p.DimensionsMm; // 上底、下底、高。平行邊是 v1–v2 與 v3–v0
            Required top = Edge(v[1], v[2], decimals, "上底"), bottom = Edge(v[3], v[0], decimals, "下底");
            double height = LineDistance(v[1], v[3], v[0]);
            if (Math.Abs(top.ValueMm - d[0]) > ShapeMm || Math.Abs(bottom.ValueMm - d[1]) > ShapeMm || Math.Abs(height - d[2]) > ShapeMm)
                return "頂點與尺寸對不上（平行邊應為 v1–v2 與 v3–v0）";
            items.Add(top); items.Add(bottom);
            items.Add(Height(v[3], v[0], v[1], v[2], height, decimals, "高"));
            return null;
        }

        private static string PlanSegment(AreaDecomposer.Piece p, int decimals, List<Required> items)
        {
            List<double[]> v = p.Vertices;
            if (v.Count < 3) return "弓形至少要 3 個弧上的點";
            double[] first = v[0], last = v[v.Count - 1], mid = v[v.Count / 2];
            double[] center = Circumcenter(first, mid, last);
            if (center == null) return "弧上的點共線，算不出圓心";
            double radius = Dist(center, first);
            double[] d = p.DimensionsMm; // 半徑、弦長、矢高
            bool half = d[2] == d[0]; // 與 BuildFormula 同一個判斷：半圓只寫半徑
            if (Math.Abs(radius - d[0]) > Math.Max(ShapeMm, d[0] * 1e-6)) return "弧上的點與半徑對不上";

            items.Add(new Required
            {
                Kind = "radius", ValueMm = d[0], ValueM = AreaDecomposer.RoundLengthM(d[0], decimals),
                A1 = center, A2 = center, B1 = first, B2 = first, Role = "半徑"
            });
            if (half) return null;

            items.Add(Edge(first, last, decimals, "弦長"));
            // 矢高：弦到弧最遠點的垂直距離。弧上的點是等分的，取離弦最遠的那個點當頂點
            double[] apex = v.OrderByDescending(q => LineDistance(q, first, last)).First();
            double rise = d[2];
            if (Math.Abs(LineDistance(apex, first, last) - rise) > Math.Max(0.5, rise * 0.02))
                return "弧上取樣點量到的矢高與算式的矢高差太多";
            items.Add(Height(apex, apex, first, last, rise, decimals, "矢高"));
            return null;
        }

        #endregion

        #region 稽核

        /// <summary>
        /// 算式的每個數字，圖上要有一個尺寸：顯示值相同（取位後），兩端的位置落在該塊的邊緣上。
        /// 只有同值的尺寸不算，位置不對的尺寸不算。
        /// </summary>
        internal static AuditResult Audit(PlanResult plan, IList<Measured> measured, int lengthDecimals)
        {
            var result = new AuditResult { NumberCount = plan.NumberCount };
            var used = new HashSet<Measured>();
            foreach (Required r in plan.Items)
            {
                Measured hit = measured.FirstOrDefault(m => Matches(r, m, lengthDecimals));
                if (hit == null) { result.Missing.Add(r); continue; }
                used.Add(hit);
                result.Covered.Add(r);
                result.CoveredNumbers += r.PieceIndexes.Count;
            }
            result.Unused = measured.Where(m => !used.Contains(m)).ToList();
            return result;
        }

        internal static bool Matches(Required r, Measured m, int lengthDecimals)
        {
            if (AreaDecomposer.RoundLengthM(m.ValueMm, lengthDecimals) != r.ValueM) return false;
            if (r.IsRadius)
            {
                if (m.Kind != "radial" || m.PointB == null) return false;
                // 圓心讀得到就要對；讀不到只看標註點是否落在這個圓上
                if (m.PointA != null && !Near(m.PointA, r.A1)) return false;
                return Math.Abs(Dist(m.PointB, r.A1) - r.ValueMm) <= SameMm;
            }
            if (m.Kind != "linear" || m.PointA == null || m.PointB == null) return false;
            return OneWay(r, m.PointA, m.PointB) || OneWay(r, m.PointB, m.PointA);
        }

        private static bool OneWay(Required r, double[] a, double[] b)
        {
            if (r.Kind == "edge") return EdgeSpans(r).Any(s => Near(a, s[0]) && Near(b, s[1]));
            // height：a 在 A 側（點或線）、b 在 B 側的線上，且 a→b 垂直於 B 側的線
            if (!OnSide(a, r.A1, r.A2) || LineDistance(b, r.B1, r.B2) > SameMm) return false;
            double[] ab = { b[0] - a[0], b[1] - a[1] }, line = { r.B2[0] - r.B1[0], r.B2[1] - r.B1[1] };
            double cos = (ab[0] * line[0] + ab[1] * line[1]) / Math.Max(Math.Sqrt(ab[0] * ab[0] + ab[1] * ab[1]) * Math.Sqrt(line[0] * line[0] + line[1] * line[1]), 1e-12);
            return Math.Abs(cos) <= Math.Sin(PerpendicularRad);
        }

        private static bool OnSide(double[] p, double[] q1, double[] q2) =>
            Near(q1, q2) ? Near(p, q1) : LineDistance(p, q1, q2) <= SameMm;

        #endregion

        #region 幾何

        private static double Dist(double[] a, double[] b) => Math.Sqrt((a[0] - b[0]) * (a[0] - b[0]) + (a[1] - b[1]) * (a[1] - b[1]));

        private static bool Near(double[] a, double[] b) => Dist(a, b) <= SameMm;

        private static bool SameLine(double[] a1, double[] a2, double[] b1, double[] b2) =>
            Near(a1, a2) && Near(b1, b2) ? Near(a1, b1)
            : !Near(a1, a2) && !Near(b1, b2) && LineDistance(b1, a1, a2) <= SameMm && LineDistance(b2, a1, a2) <= SameMm;

        /// <summary>點到「通過 a、b 的直線」的距離。</summary>
        private static double LineDistance(double[] p, double[] a, double[] b)
        {
            double length = Dist(a, b);
            if (length < 1e-9) return Dist(p, a);
            return Math.Abs((b[0] - a[0]) * (a[1] - p[1]) - (a[0] - p[0]) * (b[1] - a[1])) / length;
        }

        private static double[] Circumcenter(double[] a, double[] b, double[] c)
        {
            double d = 2 * (a[0] * (b[1] - c[1]) + b[0] * (c[1] - a[1]) + c[0] * (a[1] - b[1]));
            if (Math.Abs(d) < 1e-9) return null;
            double a2 = a[0] * a[0] + a[1] * a[1], b2 = b[0] * b[0] + b[1] * b[1], c2 = c[0] * c[0] + c[1] * c[1];
            return new[]
            {
                (a2 * (b[1] - c[1]) + b2 * (c[1] - a[1]) + c2 * (a[1] - b[1])) / d,
                (a2 * (c[0] - b[0]) + b2 * (a[0] - c[0]) + c2 * (b[0] - a[0])) / d
            };
        }

        #endregion
    }
}
