using System;
using System.Collections.Generic;
using System.Linq;

#nullable disable

namespace RevitMCP.Core
{
    /// <summary>
    /// 室裝審查 A2 面積計算：視圖牆心線 → 平面圖（planar graph）→ 封閉面（純幾何，不依賴 Revit API，可離線測試）。
    ///   1. 牆心線（直線／圓弧）＋房間分隔線＋Agent 補線，單位 m。
    ///   2. 自由端延伸：端點未接到其他線者，沿切線方向延伸至容許距離內最近的線（牆未接合造成的缺口）；
    ///      端點落在柱範圍內者，容許距離放大為可穿過該柱（柱斷開處自動接合），平行的對側牆以接合線連接。
    ///   3. 全部交點切分、端點合併（1 mm）、重複段去除。
    ///   4. 懸空段（度數 1）反覆剪除，不參與封閉面（仍可畫在底圖）。
    ///   5. Half-edge 走訪求面：逆時針（面積 > 0）＝封閉面，順時針＝連通塊外框（落在其他面內即為孔）。
    ///   6. 面 ID：依形心 Y 由大到小、X 由小到大排序（同輸入同結果）。
    /// </summary>
    internal static class IrCenterlineGraph
    {
        internal const double SNAP = 0.001; // m
        internal const double CORNER_TOL = 0.6; // m：未接合轉角兩自由端延伸取交點（FILLET）的容許距離

        internal class InEdge
        {
            public double X0, Y0, X1, Y1;
            public bool IsArc;
            public double Cx, Cy, R;
            public bool Ccw;                // P0→P1 是否逆時針
            public long SourceId;           // 牆 / 分隔線 ElementId；Agent 補線 = 0
            public string Kind = "wall";    // wall / separation / added
            public double HalfWidth;        // m（牆厚/2；分隔線、補線 0）
        }

        internal class Seg
        {
            public bool IsArc;
            public double X0, Y0, X1, Y1;
            public double Cx, Cy, R, A0, Sweep; // 弧：起始角、帶號掃角
            public List<long> Sources = new List<long>();
            public List<string> Kinds = new List<string>();
            public double HalfWidth;
            public int V0 = -1, V1 = -1;
            public bool Dangling;

            public double[] At(double t)
            {
                if (!IsArc) return new[] { X0 + (X1 - X0) * t, Y0 + (Y1 - Y0) * t };
                double a = A0 + Sweep * t;
                return new[] { Cx + R * Math.Cos(a), Cy + R * Math.Sin(a) };
            }

            public double Length => IsArc ? Math.Abs(Sweep) * R : Math.Sqrt((X1 - X0) * (X1 - X0) + (Y1 - Y0) * (Y1 - Y0));

            /// <summary>點投影到線段參數（弧：角度比例），並回傳距離。</summary>
            public double Project(double x, double y, out double dist)
            {
                if (!IsArc)
                {
                    double dx = X1 - X0, dy = Y1 - Y0, l2 = dx * dx + dy * dy;
                    double t = l2 < 1e-12 ? 0 : ((x - X0) * dx + (y - Y0) * dy) / l2;
                    double px = X0 + dx * t, py = Y0 + dy * t;
                    dist = Math.Sqrt((x - px) * (x - px) + (y - py) * (y - py));
                    return t;
                }
                double ang = Math.Atan2(y - Cy, x - Cx);
                double tt = AngleParam(ang);
                double r = Math.Sqrt((x - Cx) * (x - Cx) + (y - Cy) * (y - Cy));
                if (tt >= -1e-9 && tt <= 1 + 1e-9) dist = Math.Abs(r - R);
                else
                {
                    var p = At(tt < 0 ? 0 : 1);
                    dist = Math.Sqrt((x - p[0]) * (x - p[0]) + (y - p[1]) * (y - p[1]));
                }
                return tt;
            }

            /// <summary>角度 → 弧參數 t（取最接近 [0,1] 者）。</summary>
            public double AngleParam(double ang)
            {
                double d = ang - A0;
                double best = double.MaxValue, bestT = 0;
                for (int k = -2; k <= 2; k++)
                {
                    double t = (d + k * 2 * Math.PI) / Sweep;
                    double over = t < 0 ? -t : t > 1 ? t - 1 : 0;
                    if (over < best) { best = over; bestT = t; }
                }
                return bestT;
            }

            /// <summary>t 處單位切線（沿 P0→P1 方向）。</summary>
            public double[] Tangent(double t)
            {
                if (!IsArc)
                {
                    double l = Length;
                    return new[] { (X1 - X0) / l, (Y1 - Y0) / l };
                }
                double a = A0 + Sweep * t, s = Math.Sign(Sweep);
                return new[] { -Math.Sin(a) * s, Math.Cos(a) * s };
            }

            public Seg Sub(double t0, double t1)
            {
                var a = At(t0); var b = At(t1);
                var s = new Seg
                {
                    IsArc = IsArc, X0 = a[0], Y0 = a[1], X1 = b[0], Y1 = b[1], Cx = Cx, Cy = Cy, R = R,
                    A0 = A0 + Sweep * t0, Sweep = Sweep * (t1 - t0), HalfWidth = HalfWidth,
                    Sources = new List<long>(Sources), Kinds = new List<string>(Kinds)
                };
                return s;
            }
        }

        internal class HalfEdge
        {
            public int Seg; public bool Forward; public int From, To; public double Angle; public int Next = -1; public int Cycle = -1;
        }

        internal class Cycle
        {
            public List<int> HalfEdges = new List<int>();
            public double SignedArea;
            public List<double[]> Poly;      // 折線化（點在多邊形判斷用）
            public int Container = -1;       // 負向 cycle 所在的正向 cycle（孔）
            public int FaceId;               // 正向 cycle 的面 ID（1 起）
            public double Cx, Cy;
        }

        internal class Graph
        {
            public List<Seg> Segs = new List<Seg>();
            public List<double[]> Vertices = new List<double[]>();
            public List<HalfEdge> Hes = new List<HalfEdge>();
            public List<Cycle> Cycles = new List<Cycle>();
            public List<object> Extensions = new List<object>();   // 延伸紀錄
            public List<double[]> FreeEnds = new List<double[]>();  // 延伸後仍未接上的端點 [x,y,sourceId]
            public List<string> Warnings = new List<string>();

            public IEnumerable<Cycle> Faces => Cycles.Where(c => c.SignedArea > 0).OrderBy(c => c.FaceId);
            public Cycle Face(int faceId) => Cycles.FirstOrDefault(c => c.SignedArea > 0 && c.FaceId == faceId);

            /// <summary>面的實際面積（扣孔）。</summary>
            public double FaceArea(Cycle f) => f.SignedArea + Cycles.Where(c => c.Container == Cycles.IndexOf(f)).Sum(c => c.SignedArea);

            /// <summary>含點的最小面（點落在孔內則不算該面）；找不到回傳 null。</summary>
            public Cycle FaceAt(double x, double y)
            {
                Cycle best = null;
                foreach (var f in Cycles.Where(c => c.SignedArea > 0))
                {
                    if (!PointInPoly(f.Poly, x, y)) continue;
                    int idx = Cycles.IndexOf(f);
                    if (Cycles.Any(h => h.Container == idx && PointInPoly(h.Poly, x, y))) continue;
                    if (best == null || f.SignedArea < best.SignedArea) best = f;
                }
                return best;
            }

            /// <summary>half-edge 左側所屬的面（cycle index；孔的 half-edge 屬其容器面；外部 = -1）。</summary>
            public int Region(int he)
            {
                var c = Cycles[Hes[he].Cycle];
                if (c.SignedArea > 0) return Hes[he].Cycle;
                return c.Container;
            }

            /// <summary>一組面（FaceId）聯集後的邊界 loops（外框逆時針、孔順時針）。</summary>
            public List<List<HalfEdge>> UnionBoundary(IEnumerable<int> faceIds)
            {
                var set = new HashSet<int>(faceIds.Select(id => Cycles.FindIndex(c => c.SignedArea > 0 && c.FaceId == id)).Where(i => i >= 0));
                var boundary = new HashSet<int>();
                for (int i = 0; i < Hes.Count; i++)
                    if (set.Contains(Region(i)) && !set.Contains(Region(i ^ 1))) boundary.Add(i);
                var loops = new List<List<HalfEdge>>();
                var used = new HashSet<int>();
                foreach (int start in boundary.OrderBy(i => i))
                {
                    if (used.Contains(start)) continue;
                    var loop = new List<HalfEdge>();
                    int h = start, guard = 0;
                    while (!used.Contains(h) && guard++ < Hes.Count + 5)
                    {
                        used.Add(h); loop.Add(Hes[h]);
                        int n = Hes[h].Next;
                        int g2 = 0;
                        while (!boundary.Contains(n) && g2++ < Hes.Count + 5) n = Hes[n ^ 1].Next;
                        h = n;
                    }
                    if (loop.Count > 0) loops.Add(loop);
                }
                return loops;
            }
        }

        // ------------------------------------------------------------------
        internal static Graph Build(List<InEdge> input, double extendTol, List<double[]> columnBoxes = null)
        {
            var g = new Graph();
            var segs = new List<Seg>();
            foreach (var e in input)
            {
                var s = new Seg { IsArc = e.IsArc, X0 = e.X0, Y0 = e.Y0, X1 = e.X1, Y1 = e.Y1, HalfWidth = e.HalfWidth };
                s.Sources.Add(e.SourceId); s.Kinds.Add(e.Kind);
                if (e.IsArc)
                {
                    s.Cx = e.Cx; s.Cy = e.Cy; s.R = e.R;
                    s.A0 = Math.Atan2(e.Y0 - e.Cy, e.X0 - e.Cx);
                    double a1 = Math.Atan2(e.Y1 - e.Cy, e.X1 - e.Cx);
                    double sw = a1 - s.A0;
                    if (e.Ccw) { while (sw <= 1e-9) sw += 2 * Math.PI; }
                    else { while (sw >= -1e-9) sw -= 2 * Math.PI; }
                    s.Sweep = sw;
                }
                if (s.Length < SNAP) continue;
                segs.Add(s);
            }

            ExtendFreeEnds(g, segs, extendTol, columnBoxes ?? new List<double[]>());
            var pieces = SplitAll(segs);

            // 頂點合併
            int VertexOf(double x, double y)
            {
                for (int i = 0; i < g.Vertices.Count; i++)
                    if (Math.Abs(g.Vertices[i][0] - x) < SNAP && Math.Abs(g.Vertices[i][1] - y) < SNAP) return i;
                g.Vertices.Add(new[] { x, y });
                return g.Vertices.Count - 1;
            }
            foreach (var s in pieces)
            {
                s.V0 = VertexOf(s.X0, s.Y0); s.V1 = VertexOf(s.X1, s.Y1);
                if (s.V0 == s.V1 && !s.IsArc) continue;
                if (s.V0 == s.V1 && s.IsArc && Math.Abs(s.Sweep) < 1e-6) continue;
                var p0 = g.Vertices[s.V0]; var p1 = g.Vertices[s.V1];
                s.X0 = p0[0]; s.Y0 = p0[1]; s.X1 = p1[0]; s.Y1 = p1[1];
                // 重複段
                var dup = g.Segs.FirstOrDefault(o => o.IsArc == s.IsArc &&
                    ((o.V0 == s.V0 && o.V1 == s.V1) || (o.V0 == s.V1 && o.V1 == s.V0)) &&
                    (!s.IsArc || (Math.Abs(o.Cx - s.Cx) < SNAP && Math.Abs(o.Cy - s.Cy) < SNAP && Math.Abs(o.R - s.R) < SNAP &&
                                  Math.Abs(Math.Abs(o.Sweep) - Math.Abs(s.Sweep)) < 1e-4)));
                if (dup != null)
                {
                    for (int k = 0; k < s.Sources.Count; k++)
                        if (!dup.Sources.Contains(s.Sources[k])) { dup.Sources.Add(s.Sources[k]); dup.Kinds.Add(s.Kinds[k]); }
                    dup.HalfWidth = Math.Max(dup.HalfWidth, s.HalfWidth);
                    continue;
                }
                g.Segs.Add(s);
            }

            // 懸空段剪除
            var deg = new int[g.Vertices.Count];
            foreach (var s in g.Segs) { deg[s.V0]++; deg[s.V1]++; }
            bool changed = true;
            while (changed)
            {
                changed = false;
                foreach (var s in g.Segs.Where(x => !x.Dangling))
                    if (deg[s.V0] <= 1 || deg[s.V1] <= 1)
                    {
                        s.Dangling = true; deg[s.V0]--; deg[s.V1]--; changed = true;
                    }
            }

            // Half-edges（2i = 正向、2i+1 = 反向，對偶 = i^1）
            var active = g.Segs.Where(s => !s.Dangling).ToList();
            var segIndex = active.Select(s => g.Segs.IndexOf(s)).ToList();
            for (int k = 0; k < active.Count; k++)
            {
                var s = active[k];
                var t0 = s.Tangent(0); var t1 = s.Tangent(1);
                g.Hes.Add(new HalfEdge { Seg = segIndex[k], Forward = true, From = s.V0, To = s.V1, Angle = Math.Atan2(t0[1], t0[0]) });
                g.Hes.Add(new HalfEdge { Seg = segIndex[k], Forward = false, From = s.V1, To = s.V0, Angle = Math.Atan2(-t1[1], -t1[0]) });
            }
            var outgoing = new Dictionary<int, List<int>>();
            for (int i = 0; i < g.Hes.Count; i++)
            {
                if (!outgoing.TryGetValue(g.Hes[i].From, out var l)) outgoing[g.Hes[i].From] = l = new List<int>();
                l.Add(i);
            }
            foreach (var kv in outgoing)
                kv.Value.Sort((a, b) =>
                {
                    int c = g.Hes[a].Angle.CompareTo(g.Hes[b].Angle);
                    if (c != 0 && Math.Abs(g.Hes[a].Angle - g.Hes[b].Angle) > 1e-7) return c;
                    // 同切線（弧與直線相切）：以曲率區分（左彎者角度視為較大）
                    return Curvature(g, a).CompareTo(Curvature(g, b));
                });
            for (int i = 0; i < g.Hes.Count; i++)
            {
                var list = outgoing[g.Hes[i].To];
                int idx = list.IndexOf(i ^ 1);
                g.Hes[i].Next = list[(idx - 1 + list.Count) % list.Count];
            }

            // Cycles
            for (int i = 0; i < g.Hes.Count; i++)
            {
                if (g.Hes[i].Cycle >= 0) continue;
                var c = new Cycle();
                int h = i, guard = 0;
                while (g.Hes[h].Cycle < 0 && guard++ < g.Hes.Count + 5)
                {
                    g.Hes[h].Cycle = g.Cycles.Count; c.HalfEdges.Add(h); h = g.Hes[h].Next;
                }
                c.SignedArea = CycleSignedArea(g, c);
                c.Poly = CyclePoly(g, c);
                g.Cycles.Add(c);
            }

            // 孔：負向 cycle 落在其他連通塊的最小正向 cycle 內
            for (int i = 0; i < g.Cycles.Count; i++)
            {
                var c = g.Cycles[i];
                if (c.SignedArea > 0) continue;
                var comp = Component(g, c);
                int best = -1;
                foreach (var j in Enumerable.Range(0, g.Cycles.Count))
                {
                    var f = g.Cycles[j];
                    if (f.SignedArea <= 0) continue;
                    if (comp.Contains(g.Hes[f.HalfEdges[0]].From)) continue;
                    var p = g.Vertices[g.Hes[c.HalfEdges[0]].From];
                    if (!PointInPoly(f.Poly, p[0], p[1])) continue;
                    if (best < 0 || f.SignedArea < g.Cycles[best].SignedArea) best = j;
                }
                c.Container = best;
            }

            // 面 ID
            foreach (var c in g.Cycles) Centroid(c);
            int id = 1;
            foreach (var c in g.Cycles.Where(c => c.SignedArea > 0).OrderByDescending(c => Math.Round(c.Cy, 2)).ThenBy(c => Math.Round(c.Cx, 2)))
                c.FaceId = id++;

            // 自由端（延伸後仍度數 1）
            var degAll = new int[g.Vertices.Count];
            foreach (var s in g.Segs) { degAll[s.V0]++; degAll[s.V1]++; }
            foreach (var s in g.Segs)
            {
                if (degAll[s.V0] == 1) g.FreeEnds.Add(new[] { s.X0, s.Y0, s.Sources[0] });
                if (degAll[s.V1] == 1) g.FreeEnds.Add(new[] { s.X1, s.Y1, s.Sources[0] });
            }
            return g;
        }

        private static double Curvature(Graph g, int he)
        {
            var h = g.Hes[he]; var s = g.Segs[h.Seg];
            if (!s.IsArc) return 0;
            bool leftTurn = (s.Sweep > 0) == h.Forward;
            return (leftTurn ? 1 : -1) / s.R;
        }

        private static HashSet<int> Component(Graph g, Cycle c)
        {
            var adj = new Dictionary<int, List<int>>();
            foreach (var h in g.Hes)
            {
                if (!adj.TryGetValue(h.From, out var l)) adj[h.From] = l = new List<int>();
                l.Add(h.To);
            }
            var seen = new HashSet<int>();
            var stack = new Stack<int>();
            stack.Push(g.Hes[c.HalfEdges[0]].From);
            while (stack.Count > 0)
            {
                int v = stack.Pop();
                if (!seen.Add(v)) continue;
                foreach (var w in adj[v]) if (!seen.Contains(w)) stack.Push(w);
            }
            return seen;
        }

        private static double CycleSignedArea(Graph g, Cycle c)
        {
            double a = 0;
            foreach (int he in c.HalfEdges)
            {
                var h = g.Hes[he]; var s = g.Segs[h.Seg];
                var p = g.Vertices[h.From]; var q = g.Vertices[h.To];
                a += 0.5 * (p[0] * q[1] - q[0] * p[1]);
                if (s.IsArc)
                {
                    double th = Math.Abs(s.Sweep);
                    double seg = 0.5 * s.R * s.R * (th - Math.Sin(th));
                    bool ccw = (s.Sweep > 0) == h.Forward;
                    a += ccw ? seg : -seg;
                }
            }
            return a;
        }

        private static List<double[]> CyclePoly(Graph g, Cycle c)
        {
            var pts = new List<double[]>();
            foreach (int he in c.HalfEdges) pts.AddRange(HalfEdgePoints(g, g.Hes[he], false));
            return pts;
        }

        /// <summary>half-edge 折線點（含起點，不含終點；includeEnd=true 含終點）。</summary>
        internal static List<double[]> HalfEdgePoints(Graph g, HalfEdge h, bool includeEnd)
        {
            var s = g.Segs[h.Seg];
            var pts = new List<double[]>();
            int n = s.IsArc ? Math.Max(2, (int)Math.Ceiling(Math.Abs(s.Sweep) / (Math.PI / 36))) : 1;
            for (int k = 0; k < n + (includeEnd ? 1 : 0); k++)
            {
                double t = (double)k / n;
                pts.Add(s.At(h.Forward ? t : 1 - t));
            }
            return pts;
        }

        private static void Centroid(Cycle c)
        {
            double a = 0, cx = 0, cy = 0;
            var p = c.Poly;
            for (int i = 0; i < p.Count; i++)
            {
                var u = p[i]; var v = p[(i + 1) % p.Count];
                double cr = u[0] * v[1] - v[0] * u[1];
                a += cr; cx += (u[0] + v[0]) * cr; cy += (u[1] + v[1]) * cr;
            }
            if (Math.Abs(a) < 1e-12) { c.Cx = p.Average(q => q[0]); c.Cy = p.Average(q => q[1]); return; }
            c.Cx = cx / (3 * a); c.Cy = cy / (3 * a);
        }

        internal static bool PointInPoly(List<double[]> poly, double x, double y)
        {
            bool inside = false;
            for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
            {
                double xi = poly[i][0], yi = poly[i][1], xj = poly[j][0], yj = poly[j][1];
                if ((yi > y) != (yj > y) && x < (xj - xi) * (y - yi) / (yj - yi) + xi) inside = !inside;
            }
            return inside;
        }

        // ------------------------------------------------------------------
        // 自由端延伸
        // ------------------------------------------------------------------
        private static bool Touches(List<Seg> segs, Seg self, double x, double y)
        {
            foreach (var o in segs)
            {
                if (o == self) continue;
                double t = o.Project(x, y, out double d);
                if (d < SNAP && t >= -1e-6 && t <= 1 + 1e-6) return true;
            }
            return false;
        }

        private static void ExtendFreeEnds(Graph g, List<Seg> segs, double extendTol, List<double[]> cols)
        {
            if (extendTol <= 0) return;
            var bridges = new List<Seg>();
            foreach (var s in segs.ToList())
            {
                if (s.IsArc) continue;
                for (int end = 0; end < 2; end++)
                {
                    double ex = end == 0 ? s.X0 : s.X1, ey = end == 0 ? s.Y0 : s.Y1;
                    if (Touches(segs.Concat(bridges).ToList(), s, ex, ey)) continue;
                    double l = s.Length;
                    double dx = (end == 0 ? s.X0 - s.X1 : s.X1 - s.X0) / l, dy = (end == 0 ? s.Y0 - s.Y1 : s.Y1 - s.Y0) / l;

                    // 端點在柱範圍內（含半牆厚）→ 可穿過該柱；接點須落在柱範圍內
                    double lim = extendTol;
                    double[] box = null;
                    double pad = s.HalfWidth + 0.05;
                    foreach (var c in cols)
                    {
                        if (ex < c[0] - pad || ex > c[2] + pad || ey < c[1] - pad || ey > c[3] + pad) continue;
                        double diag = Math.Sqrt((c[2] - c[0]) * (c[2] - c[0]) + (c[3] - c[1]) * (c[3] - c[1]));
                        if (diag + pad > lim) { lim = diag + pad; box = c; }
                    }
                    bool InBox(double x, double y) => box == null ||
                        (x >= box[0] - pad - 0.3 && x <= box[2] + pad + 0.3 && y >= box[1] - pad - 0.3 && y <= box[3] + pad + 0.3);

                    double bestD = double.MaxValue; double[] bestP = null; Seg bestO = null; int bestOEnd = -1; bool bestBridge = false;
                    // 未接合轉角（兩牆端點皆自由、不平行）：兩線各自延伸取交點（FILLET），容許距離放寬至 CORNER_TOL
                    double cornerLim = Math.Max(lim, CORNER_TOL);
                    foreach (var o in segs)
                    {
                        if (o == s) continue;
                        foreach (var hit in RayHits(ex, ey, dx, dy, o, lim, cornerLim))
                        {
                            if (hit[4] > 0) // 放寬範圍：o 的端點須為自由端
                            {
                                double ox0 = hit[3] == 0 ? o.X0 : o.X1, oy0 = hit[3] == 0 ? o.Y0 : o.Y1;
                                if (Touches(segs.Concat(bridges).ToList(), o, ox0, oy0)) continue;
                            }
                            if (hit[0] < bestD && InBox(hit[1], hit[2])) { bestD = hit[0]; bestP = new[] { hit[1], hit[2] }; bestO = o; bestOEnd = (int)hit[3]; bestBridge = false; }
                        }
                        // 平行對側牆（柱兩側、或牆厚不同而牆心錯開 ≤ 0.1 m）：以接合線連到對側端點
                        if (!o.IsArc)
                        {
                            double ox = o.X1 - o.X0, oy = o.Y1 - o.Y0, ol = Math.Sqrt(ox * ox + oy * oy);
                            if (Math.Abs(dx * oy - dy * ox) / ol > 1e-4) continue;
                            for (int oe = 0; oe < 2; oe++)
                            {
                                double px = oe == 0 ? o.X0 : o.X1, py = oe == 0 ? o.Y0 : o.Y1;
                                double along = (px - ex) * dx + (py - ey) * dy, lat = Math.Abs((px - ex) * dy - (py - ey) * dx);
                                if (along < -SNAP || along > lim || lat > 0.1) continue;
                                if (Touches(segs.Concat(bridges).ToList(), o, px, py)) continue;
                                double d = Math.Sqrt(along * along + lat * lat);
                                if (d < bestD && InBox(px, py)) { bestD = d; bestP = new[] { px, py }; bestO = o; bestOEnd = -1; bestBridge = true; }
                            }
                        }
                    }
                    if (bestP == null) continue;
                    if (bestBridge)
                    {
                        // FILLET 式接合：不以端點直連（會產生斜線）。兩線沿各自方向延伸至間隙中央同一斷面，
                        // 錯開時以垂直短線接合（兩處皆為延伸線交點的直角）；共線時直接延伸相接。
                        double px0 = bestP[0], py0 = bestP[1];
                        double along = (px0 - ex) * dx + (py0 - ey) * dy, lat = (px0 - ex) * dy - (py0 - ey) * dx;
                        double m = Math.Max(0, along / 2);
                        if (box != null) // 被柱切斷：延伸至柱中心斷面
                        {
                            double cm = ((box[0] + box[2]) / 2 - ex) * dx + ((box[1] + box[3]) / 2 - ey) * dy;
                            if (cm >= 0 && cm <= Math.Max(0, along)) m = cm;
                        }
                        double ax = ex + dx * m, ay = ey + dy * m;               // s 延伸終點
                        double bx = px0 - dx * (along - m), by = py0 - dy * (along - m); // o 延伸終點
                        int oEnd = Math.Abs(bestO.X0 - px0) + Math.Abs(bestO.Y0 - py0) < Math.Abs(bestO.X1 - px0) + Math.Abs(bestO.Y1 - py0) ? 0 : 1;
                        if (end == 0) { s.X0 = ax; s.Y0 = ay; } else { s.X1 = ax; s.Y1 = ay; }
                        if (oEnd == 0) { bestO.X0 = bx; bestO.Y0 = by; } else { bestO.X1 = bx; bestO.Y1 = by; }
                        if (Math.Abs(lat) >= SNAP)
                        {
                            var b = new Seg { X0 = ax, Y0 = ay, X1 = bx, Y1 = by, HalfWidth = s.HalfWidth };
                            b.Sources.Add(0); b.Kinds.Add("bridge");
                            bridges.Add(b);
                        }
                        bestP = new[] { ax, ay };
                    }
                    else
                    {
                        if (end == 0) { s.X0 = bestP[0]; s.Y0 = bestP[1]; } else { s.X1 = bestP[0]; s.Y1 = bestP[1]; }
                        if (bestOEnd == 0) { bestO.X0 = bestP[0]; bestO.Y0 = bestP[1]; }
                        else if (bestOEnd == 1) { bestO.X1 = bestP[0]; bestO.Y1 = bestP[1]; }
                    }
                    g.Extensions.Add(new { SourceId = s.Sources[0], OtherSourceId = bestO.Sources[0], LengthM = Math.Round(bestD, 4), Point = new[] { Math.Round(bestP[0], 4), Math.Round(bestP[1], 4) }, Column = box != null, Bridge = bestBridge });
                }
            }
            segs.AddRange(bridges);
        }

        /// <summary>射線（自 (ex,ey) 沿 (dx,dy)，長 ≤ lim）與線段 o 的交點；o 為直線時允許 o 的自由端同時延伸 ≤ lim。</summary>
        /// <returns>[距離, x, y, o 延伸端(-1=落在 o 上), 是否用到放寬的轉角容許(1/0)]</returns>
        private static IEnumerable<double[]> RayHits(double ex, double ey, double dx, double dy, Seg o, double lim, double cornerLim = 0)
        {
            if (!o.IsArc)
            {
                double ox = o.X1 - o.X0, oy = o.Y1 - o.Y0, ol = Math.Sqrt(ox * ox + oy * oy);
                double den = dx * oy - dy * ox;
                if (Math.Abs(den) / ol < 1e-6) yield break; // 平行
                double wx = o.X0 - ex, wy = o.Y0 - ey;
                double t = (wx * oy - wy * ox) / den;    // 沿射線距離
                double u = (wx * dy - wy * dx) / den;    // o 參數
                double lim2 = Math.Max(lim, cornerLim);
                if (t < -SNAP || t > lim2) yield break;
                double hx = ex + dx * t, hy = ey + dy * t;
                if (u >= -1e-9 && u <= 1 + 1e-9)
                {
                    if (t <= lim) yield return new[] { Math.Max(t, 0), hx, hy, -1, 0 };
                    yield break;
                }
                double over = (u < 0 ? -u : u - 1) * ol;
                if (over <= lim && t <= lim) yield return new[] { Math.Max(t, 0) + over, hx, hy, u < 0 ? 0 : 1, 0 };
                else if (over <= lim2) yield return new[] { Math.Max(t, 0) + over, hx, hy, u < 0 ? 0 : 1, 1 };
                yield break;
            }
            // 圓：|e + t d - c| = R
            double fx = ex - o.Cx, fy = ey - o.Cy;
            double b = fx * dx + fy * dy, cc = fx * fx + fy * fy - o.R * o.R;
            double disc = b * b - cc;
            if (disc < 0) yield break;
            double sq = Math.Sqrt(disc);
            foreach (double t in new[] { -b - sq, -b + sq })
            {
                if (t < -SNAP || t > lim) continue;
                double hx = ex + dx * t, hy = ey + dy * t;
                double u = o.AngleParam(Math.Atan2(hy - o.Cy, hx - o.Cx));
                if (u >= -1e-9 && u <= 1 + 1e-9) yield return new[] { Math.Max(t, 0), hx, hy, -1, 0 };
            }
        }

        // ------------------------------------------------------------------
        // 交點切分
        // ------------------------------------------------------------------
        private static List<Seg> SplitAll(List<Seg> segs)
        {
            var cuts = segs.Select(_ => new List<double> { 0, 1 }).ToList();
            for (int i = 0; i < segs.Count; i++)
                for (int j = i + 1; j < segs.Count; j++)
                {
                    var a = segs[i]; var b = segs[j];
                    if (!BoxOverlap(a, b)) continue;
                    foreach (var p in Intersections(a, b))
                    {
                        double ta = a.Project(p[0], p[1], out double da), tb = b.Project(p[0], p[1], out double db);
                        if (da < SNAP * 2 && ta > -1e-6 && ta < 1 + 1e-6) cuts[i].Add(Clamp01(ta));
                        if (db < SNAP * 2 && tb > -1e-6 && tb < 1 + 1e-6) cuts[j].Add(Clamp01(tb));
                    }
                    // 端點落在對方線上（T 接、共線重疊）
                    foreach (var p in new[] { a.At(0), a.At(1) })
                    {
                        double tb = b.Project(p[0], p[1], out double db);
                        if (db < SNAP && tb > -1e-6 && tb < 1 + 1e-6) cuts[j].Add(Clamp01(tb));
                    }
                    foreach (var p in new[] { b.At(0), b.At(1) })
                    {
                        double ta = a.Project(p[0], p[1], out double da);
                        if (da < SNAP && ta > -1e-6 && ta < 1 + 1e-6) cuts[i].Add(Clamp01(ta));
                    }
                }
            var result = new List<Seg>();
            for (int i = 0; i < segs.Count; i++)
            {
                var ts = cuts[i].OrderBy(t => t).ToList();
                double len = segs[i].Length;
                double prev = ts[0];
                for (int k = 1; k < ts.Count; k++)
                {
                    if ((ts[k] - prev) * len < SNAP) continue;
                    result.Add(segs[i].Sub(prev, ts[k]));
                    prev = ts[k];
                }
            }
            return result;
        }

        private static double Clamp01(double t) => t < 0 ? 0 : t > 1 ? 1 : t;

        private static double[] Box(Seg s)
        {
            if (!s.IsArc) return new[] { Math.Min(s.X0, s.X1), Math.Min(s.Y0, s.Y1), Math.Max(s.X0, s.X1), Math.Max(s.Y0, s.Y1) };
            return new[] { s.Cx - s.R, s.Cy - s.R, s.Cx + s.R, s.Cy + s.R };
        }

        private static bool BoxOverlap(Seg a, Seg b)
        {
            var p = Box(a); var q = Box(b);
            return p[0] <= q[2] + SNAP && q[0] <= p[2] + SNAP && p[1] <= q[3] + SNAP && q[1] <= p[3] + SNAP;
        }

        private static IEnumerable<double[]> Intersections(Seg a, Seg b)
        {
            if (!a.IsArc && !b.IsArc)
            {
                double rx = a.X1 - a.X0, ry = a.Y1 - a.Y0, sx = b.X1 - b.X0, sy = b.Y1 - b.Y0;
                double den = rx * sy - ry * sx;
                if (Math.Abs(den) < 1e-12) yield break;
                double t = ((b.X0 - a.X0) * sy - (b.Y0 - a.Y0) * sx) / den;
                yield return new[] { a.X0 + rx * t, a.Y0 + ry * t };
                yield break;
            }
            if (a.IsArc && b.IsArc)
            {
                double dx = b.Cx - a.Cx, dy = b.Cy - a.Cy, d = Math.Sqrt(dx * dx + dy * dy);
                if (d < 1e-9 || d > a.R + b.R + SNAP || d < Math.Abs(a.R - b.R) - SNAP) yield break;
                double l = (a.R * a.R - b.R * b.R + d * d) / (2 * d);
                double h = Math.Sqrt(Math.Max(0, a.R * a.R - l * l));
                double mx = a.Cx + dx * l / d, my = a.Cy + dy * l / d;
                yield return new[] { mx + h * dy / d, my - h * dx / d };
                if (h > 1e-9) yield return new[] { mx - h * dy / d, my + h * dx / d };
                yield break;
            }
            var arc = a.IsArc ? a : b; var line = a.IsArc ? b : a;
            double lx = line.X1 - line.X0, ly = line.Y1 - line.Y0, ll = Math.Sqrt(lx * lx + ly * ly);
            double ux = lx / ll, uy = ly / ll;
            double fx = line.X0 - arc.Cx, fy = line.Y0 - arc.Cy;
            double bb = fx * ux + fy * uy, cc = fx * fx + fy * fy - arc.R * arc.R;
            double disc = bb * bb - cc;
            if (disc < -SNAP * arc.R) yield break;
            double sq = Math.Sqrt(Math.Max(0, disc));
            yield return new[] { line.X0 + ux * (-bb - sq), line.Y0 + uy * (-bb - sq) };
            if (sq > 1e-9) yield return new[] { line.X0 + ux * (-bb + sq), line.Y0 + uy * (-bb + sq) };
        }
    }
}
