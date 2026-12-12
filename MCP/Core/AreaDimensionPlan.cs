using System;
using System.Collections.Generic;
using System.Linq;

namespace RevitMCP.Core
{
    /// <summary>
    /// 計算式每個數字在圖上該有的尺寸，以及圖上實際有的尺寸能不能涵蓋它們（無 Revit 依賴，可離線測試）。
    /// 方法定義於 domain/permit-floor-area-formula.md 第 10.9 節。座標單位 mm，點為 [x, y]。
    /// 規劃（Plan）、擺放（Layout）與稽核（Audit）。建立尺寸在 Commands/CommandExecutor.AreaDimensioning.cs（未實機驗證）；讀回圖上尺寸做稽核尚未接。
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

        #region 擺放

        /// <summary>一個尺寸要怎麼建：參照哪兩個點、尺寸線畫在哪裡。半徑沒有尺寸線，由 Revit 決定位置。</summary>
        internal sealed class Placement
        {
            public Required Item;
            /// <summary>要參照的兩個點。邊長：邊的兩端；高：頂點與底邊上的一個端點；半徑：圓心與弧上一點。</summary>
            public double[] PointA, PointB;
            /// <summary>尺寸線（mm）。尺寸量的是 PointA→PointB 在 Direction 上的投影，所以 Direction 垂直於底邊時就是高。半徑為 null。</summary>
            public double[] LineStart, LineEnd, Direction;
            /// <summary>尺寸文字的概略位置，供編號避讓用。</summary>
            public double[] TextAt;
            /// <summary>
            /// 高沒有現成的邊可以標時，要先畫的虛線輔助線（兩個端點，mm）；尺寸標在這條線上。其他尺寸為 null。
            /// </summary>
            public double[][] Helper;
            /// <summary>線在該塊的哪一側：指向該塊外側的單位向量（與線垂直）。沒有「外側」概念（矢高、半徑）時為 null。</summary>
            public double[] Outward;
            /// <summary>數字放在線的哪一側（線由左往右看的上側為 true）。由 AssignSides 決定；null＝尚未決定。</summary>
            public bool? Above;
        }

        /// <summary>
        /// 相鄰兩個 Area 共用的弧或邊會各自規劃出同一個尺寸（同種類、同值、同位置）。
        /// 只留第一次出現的；seen 在整張視圖的所有 Area 之間共用，所以每次重跑結果相同。
        /// </summary>
        internal static List<Placement> DropSeen(List<Placement> placements, List<SeenDimension> seen)
        {
            var kept = new List<Placement>();
            foreach (Placement p in placements)
            {
                bool sagitta = p.Item.Role == "矢高", radius = p.Item.IsRadius;
                // 矢高的頂點是弧上取樣點裡離弦最遠的一個，兩個 Area 取樣不同、位置會差一個間距；兩邊共用的是弦的兩個端點，改用它們比對。
                // 半徑只比圓心（弧上一點同樣取樣不同）。邊的端點是同一個頂點。
                double toleranceMm = radius ? 50.0 : 3.0;
                double[] keyA = sagitta ? p.Item.B1 : p.PointA, keyB = sagitta ? p.Item.B2 : p.PointB;
                bool Near(double[] u, double[] v) => Math.Abs(u[0] - v[0]) <= toleranceMm && Math.Abs(u[1] - v[1]) <= toleranceMm;
                string tag = p.Item.Kind + "|" + p.Item.Role + "|" + p.Item.ValueM.ToString(System.Globalization.CultureInfo.InvariantCulture);
                bool duplicate = seen.Any(o => o.Tag == tag && (radius
                    ? Near(o.A, keyA)
                    : (Near(o.A, keyA) && Near(o.B, keyB)) || (Near(o.A, keyB) && Near(o.B, keyA))));
                if (duplicate) continue;
                seen.Add(new SeenDimension { Tag = tag, A = keyA, B = keyB });
                kept.Add(p);
            }
            return kept;
        }

        /// <summary>已經規劃過的尺寸（種類、值、兩個參照點），供 DropSeen 比對。</summary>
        internal sealed class SeenDimension
        {
            public string Tag;
            public double[] A, B;
        }

        /// <summary>線方向統一成由左往右（垂直時由下往上），數字才會正著讀；「上側」就是這個方向的左側。</summary>
        internal static void Normalized(Placement p, out double[] start, out double[] end)
        {
            start = p.LineStart; end = p.LineEnd;
            if (end[0] < start[0] - 1e-6 || (Math.Abs(end[0] - start[0]) <= 1e-6 && end[1] < start[1])) { start = p.LineEnd; end = p.LineStart; }
        }

        /// <summary>
        /// 決定每個數字放在線的上側還是下側。同一條線在轉折處，兩邊切塊的長度不同、各有一個數字，擠在同一側就會疊住；
        /// 這裡依序擺放：先試該塊的外側，壓到已擺的數字就換另一側，兩側一樣擠就留在外側。
        /// 數字範圍是概略的（寬＝字數 × 0.65 倍字高，高＝字高）。
        /// </summary>
        internal static void AssignSides(IList<Placement> placements, double textHeightMm)
        {
            var placed = new List<double[]>(); // 每個：中心 x, y，方向 ux, uy，半長，半高
            foreach (Placement p in placements.Where(q => q.LineStart != null && q.Item != null && !q.Item.IsRadius))
            {
                Normalized(p, out double[] s, out double[] e);
                double[] u = Unit(e[0] - s[0], e[1] - s[1]);
                double[] left = { -u[1], u[0] };
                double mx = (s[0] + e[0]) / 2, my = (s[1] + e[1]) / 2;
                int chars = p.Item.ValueM.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture).Length;
                double halfLen = chars * 0.65 * textHeightMm / 2, halfH = textHeightMm / 2;
                double gap = textHeightMm * 0.2 + halfH;
                double[] BoxFor(bool above) => new[] { mx + (above ? 1 : -1) * left[0] * gap, my + (above ? 1 : -1) * left[1] * gap, u[0], u[1], halfLen, halfH };
                bool outwardAbove = p.Outward == null || left[0] * p.Outward[0] + left[1] * p.Outward[1] >= 0;
                int Hits(bool above) { double[] b = BoxFor(above); return placed.Count(o => BoxesOverlap(b, o)); }
                int preferred = Hits(outwardAbove), other = Hits(!outwardAbove);
                bool above2 = other < preferred ? !outwardAbove : outwardAbove;
                p.Above = above2;
                placed.Add(BoxFor(above2));
            }
        }

        /// <summary>兩個有方向的矩形是否重疊（分離軸）。</summary>
        private static bool BoxesOverlap(double[] a, double[] b)
        {
            double[][] axes = { new[] { a[2], a[3] }, new[] { -a[3], a[2] }, new[] { b[2], b[3] }, new[] { -b[3], b[2] } };
            double dx = b[0] - a[0], dy = b[1] - a[1];
            foreach (double[] ax in axes)
            {
                double ra = a[4] * Math.Abs(ax[0] * a[2] + ax[1] * a[3]) + a[5] * Math.Abs(ax[0] * -a[3] + ax[1] * a[2]);
                double rb = b[4] * Math.Abs(ax[0] * b[2] + ax[1] * b[3]) + b[5] * Math.Abs(ax[0] * -b[3] + ax[1] * b[2]);
                if (Math.Abs(dx * ax[0] + dy * ax[1]) > ra + rb) return false;
            }
            return true;
        }

        /// <summary>
        /// 決定每個尺寸的尺寸線位置。邊長的尺寸線平行於邊，往該塊的外側偏移；高的尺寸線垂直於底邊，畫在該塊底邊方向的外緣。
        /// 同一塊的多個尺寸用 stepMm 逐個加大偏移，避免疊在一起。offsetMm、stepMm 是模型座標（紙面距離乘上視圖比例）。
        /// </summary>
        internal static List<Placement> Layout(PlanResult plan, IList<AreaDecomposer.Piece> pieces, double offsetMm, double stepMm)
        {
            var placements = new List<Placement>();
            var used = new Dictionary<int, int>();
            foreach (Required item in plan.Items)
            {
                int owner = item.PieceIndexes[0];
                List<double[]> v = pieces[owner].Vertices;
                double[] centroid = { v.Average(p => p[0]), v.Average(p => p[1]) };
                int k;
                used.TryGetValue(owner, out k);
                used[owner] = k + 1;
                double off = offsetMm + k * stepMm;
                var place = new Placement { Item = item };

                if (item.IsRadius)
                {
                    place.PointA = item.A1; place.PointB = item.B1;
                    place.TextAt = new[] { (item.A1[0] + item.B1[0]) / 2, (item.A1[1] + item.B1[1]) / 2 };
                }
                else if (item.Kind == "edge")
                {
                    AlongSegment(place, item.A1, item.B1, centroid, off);
                }
                else if (item.Role == "矢高")
                {
                    // 頂點在弧上，沒有端點：Revit 端改量弦線到弧本身。尺寸線垂直於弦，放在該塊範圍外緣
                    double[] top = item.A1, foot = item.B1;
                    double[] along = Unit(item.B2[0] - item.B1[0], item.B2[1] - item.B1[1]);
                    double[] w = { -along[1], along[0] };
                    double rise = (top[0] - foot[0]) * w[0] + (top[1] - foot[1]) * w[1];
                    if (rise < 0) { w = new[] { -w[0], -w[1] }; rise = -rise; }
                    double[] t = v.Select(q => (q[0] - foot[0]) * along[0] + (q[1] - foot[1]) * along[1]).ToArray();
                    double apexT = (top[0] - foot[0]) * along[0] + (top[1] - foot[1]) * along[1];
                    double outT = Math.Abs(t.Max() - apexT) <= Math.Abs(apexT - t.Min()) ? t.Max() + off : t.Min() - off;
                    double[] start = { foot[0] + along[0] * outT, foot[1] + along[1] * outT };
                    place.PointA = foot; place.PointB = top; place.Direction = w;
                    place.LineStart = start;
                    place.LineEnd = new[] { start[0] + w[0] * rise, start[1] + w[1] * rise };
                }
                else
                {
                    // 高。Revit 量的是兩個參照點的實際距離，所以兩點連線必須就是高：
                    // 1. 頂點到底邊的連線本來就是一條邊（直角、直角梯形的腰）：直接標在那條邊上。
                    // 2. 否則畫一條虛線輔助線（頂點到底邊的垂足，或兩條平行邊之間的垂線），標在輔助線旁。
                    double[] along = Unit(item.B2[0] - item.B1[0], item.B2[1] - item.B1[1]);
                    double[] aligned = null, alignedFoot = null;
                    foreach (double[] a in new[] { item.A1, item.A2 })
                        foreach (double[] b in new[] { item.B1, item.B2 })
                        {
                            if (aligned != null || Math.Abs((a[0] - b[0]) * along[0] + (a[1] - b[1]) * along[1]) > AlignMm) continue;
                            if (!IsPieceEdge(v, a, b)) continue;
                            aligned = a; alignedFoot = b;
                        }
                    if (aligned != null) AlongSegment(place, alignedFoot, aligned, centroid, off);
                    else
                    {
                        double[][] helper = HeightHelper(item);
                        place.Helper = helper;
                        AlongSegment(place, helper[0], helper[1], centroid, off);
                    }
                }
                if (place.LineStart != null)
                    place.TextAt = new[] { (place.LineStart[0] + place.LineEnd[0]) / 2, (place.LineStart[1] + place.LineEnd[1]) / 2 };
                placements.Add(place);
            }
            return placements;
        }

        /// <summary>尺寸線平行於 a→b，離線 off（mm），放在該塊外側（以該塊重心判斷）。</summary>
        private static void AlongSegment(Placement place, double[] a, double[] b, double[] centroid, double off)
        {
            double[] u = Unit(b[0] - a[0], b[1] - a[1]);
            double[] n = { -u[1], u[0] };
            if (n[0] * ((a[0] + b[0]) / 2 - centroid[0]) + n[1] * ((a[1] + b[1]) / 2 - centroid[1]) < 0) n = new[] { -n[0], -n[1] };
            place.PointA = a; place.PointB = b; place.Direction = u; place.Outward = n;
            place.LineStart = new[] { a[0] + n[0] * off, a[1] + n[1] * off };
            place.LineEnd = new[] { b[0] + n[0] * off, b[1] + n[1] * off };
        }

        private static bool IsPieceEdge(List<double[]> v, double[] a, double[] b)
        {
            for (int i = 0; i < v.Count; i++)
            {
                double[] p = v[i], q = v[(i + 1) % v.Count];
                if ((Near(p, a) && Near(q, b)) || (Near(p, b) && Near(q, a))) return true;
            }
            return false;
        }

        /// <summary>
        /// 高的輔助線：從一個頂點（或平行邊的一端）垂直落到對面那條線上。垂足盡量落在對面那條邊的範圍內。
        /// 三角形只有頂點一種選法；梯形兩條平行邊都可以當起點。
        /// </summary>
        private static double[][] HeightHelper(Required item)
        {
            double[][] best = null;
            double bestOver = double.MaxValue;
            var options = new List<double[][]> { new[] { item.A1, item.B1, item.B2 }, new[] { item.A2, item.B1, item.B2 } };
            if (!Near(item.A1, item.A2))
            {
                options.Add(new[] { item.B1, item.A1, item.A2 });
                options.Add(new[] { item.B2, item.A1, item.A2 });
            }
            foreach (double[][] o in options)
            {
                double[] p = o[0], l1 = o[1], l2 = o[2];
                double[] along = Unit(l2[0] - l1[0], l2[1] - l1[1]);
                double len = Dist(l1, l2);
                double t = (p[0] - l1[0]) * along[0] + (p[1] - l1[1]) * along[1];
                double over = t < 0 ? -t : (t > len ? t - len : 0);
                if (over >= bestOver) continue;
                bestOver = over;
                best = new[] { p, new[] { l1[0] + along[0] * t, l1[1] + along[1] * t } };
            }
            return best;
        }

        /// <summary>高的兩個端點沿底邊方向的偏差在這個量（mm）內，視為連線垂直於底邊。</summary>
        private const double AlignMm = 1.0;

        private static double[] Unit(double x, double y)
        {
            double len = Math.Sqrt(x * x + y * y);
            return len < 1e-9 ? new[] { 1.0, 0.0 } : new[] { x / len, y / len };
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
