using System;
using System.Collections.Generic;
using System.Linq;

#nullable disable

namespace RevitMCP.Core
{
    /// <summary>
    /// 面積計算圖排版（不依賴 Revit API，可離線測試）：圈號錯開、判斷哪些分塊尺寸放得進大圖、局部面積詳圖每格的圖形與尺寸。
    /// </summary>
    internal static class IrAreaDetailLayout
    {
        /// <summary>有方向的矩形（文字外框／線段）。</summary>
        internal class Box
        {
            public double Cx, Cy, Hw, Hh, Ang;
            public double[][] Corners()
            {
                double c = Math.Cos(Ang), s = Math.Sin(Ang);
                return new[] { new[] { -Hw, -Hh }, new[] { Hw, -Hh }, new[] { Hw, Hh }, new[] { -Hw, Hh } }
                    .Select(p => new[] { Cx + p[0] * c - p[1] * s, Cy + p[0] * s + p[1] * c }).ToArray();
            }
            public static Box Segment(double x0, double y0, double x1, double y1) => new Box
            {
                Cx = (x0 + x1) / 2, Cy = (y0 + y1) / 2, Ang = Math.Atan2(y1 - y0, x1 - x0),
                Hw = Math.Sqrt((x1 - x0) * (x1 - x0) + (y1 - y0) * (y1 - y0)) / 2, Hh = 0
            };
        }

        internal class Label
        {
            public string Text;
            public Box Box;
        }

        internal class MainPlan
        {
            public Dictionary<int, double[]> Circles = new Dictionary<int, double[]>();
            public List<Label> Labels = new List<Label>();
            public List<int> DetailNumbers = new List<int>();
        }

        /// <summary>直線兩點；弧為折線近似點（首、中、末點可還原圓弧）。</summary>
        internal class CellCurve
        {
            public bool Dashed;
            public bool IsArc;
            public List<double[]> Points = new List<double[]>();
        }

        internal class Cell
        {
            public List<double[]> Lines = new List<double[]>(); // [x0,y0,x1,y1] mm，原點＝內容區左下
            public List<CellCurve> Curves = new List<CellCurve>(); // 扣除形狀（虛線）與扇形／弓形的弧
            public List<Label> Labels = new List<Label>();
            public bool Fits;
        }

        internal static bool Overlap(Box a, Box b, double tol = 1e-6)
        {
            var ca = a.Corners(); var cb = b.Corners();
            foreach (double ang in new[] { a.Ang, a.Ang + Math.PI / 2, b.Ang, b.Ang + Math.PI / 2 })
            {
                double ux = Math.Cos(ang), uy = Math.Sin(ang);
                var pa = ca.Select(p => p[0] * ux + p[1] * uy).ToList();
                var pb = cb.Select(p => p[0] * ux + p[1] * uy).ToList();
                if (pa.Max() <= pb.Min() + tol || pb.Max() <= pa.Min() + tol) return false;
            }
            return true;
        }

        internal static double ReadableAngle(double ang)
        {
            const double tol = 1e-3;
            while (ang > Math.PI / 2 + tol) ang -= Math.PI;
            while (ang <= -Math.PI / 2 + tol) ang += Math.PI;
            if (Math.Abs(ang) < tol) return 0;
            return Math.Abs(ang - Math.PI / 2) <= tol ? Math.PI / 2 : ang;
        }

        internal static string LengthText(double m) => InteriorAreaDecomposer.Fmt(InteriorAreaDecomposer.R2(m)) + " m";

        /// <summary>標註邊：高優先取與底垂直的實際邊；沒有時回傳虛擬高並以 virtualHeight 標示。</summary>
        private static List<double[]> MeasureEdges(InteriorAreaDecomposer.AreaPiece p, out bool virtualHeight)
        {
            virtualHeight = false;
            var edges = p.LabelEdges.Select(e => e.ToArray()).ToList();
            if (p.Shape != "triangle" && p.Shape != "trapezoid") return edges;
            var h = edges[edges.Count - 1];
            double hx = h[2] - h[0], hy = h[3] - h[1], hl = Math.Sqrt(hx * hx + hy * hy);
            for (int i = 0; i < p.Vertices.Count; i++)
            {
                var a = p.Vertices[i]; var b = p.Vertices[(i + 1) % p.Vertices.Count];
                double dx = b[0] - a[0], dy = b[1] - a[1], l = Math.Sqrt(dx * dx + dy * dy);
                // 側邊水平偏移 <1mm 視為與高重合
                if (hl > 1e-6 && Math.Abs(l - hl) < 1e-3 && Math.Abs(dx * hy - dy * hx) / hl < 1e-3)
                {
                    edges[edges.Count - 1] = new[] { a[0], a[1], b[0], b[1], h[4] };
                    return edges;
                }
            }
            virtualHeight = true;
            return edges;
        }

        private static bool SameEdge(double[] a, double[] b)
        {
            const double t = 1e-3;
            bool Near(double x0, double y0, double x1, double y1) => Math.Abs(x0 - x1) < t && Math.Abs(y0 - y1) < t;
            return (Near(a[0], a[1], b[0], b[1]) && Near(a[2], a[3], b[2], b[3]))
                || (Near(a[0], a[1], b[2], b[3]) && Near(a[2], a[3], b[0], b[1]));
        }

        /// <summary>
        /// 大圖配置（圖面座標 m）。paper = 紙上 1 mm 對應的 m；textH、charW 為紙上 mm；r 為圈號半徑（m）。
        /// 每塊的尺寸須全部放得進自己的分塊且不碰圈號與其他尺寸，否則整塊改列詳圖（同一尺寸只標一次）；扇形、弓形與含扣除形狀的分塊一律列詳圖。
        /// </summary>
        internal static MainPlan PlanMain(List<KeyValuePair<int, InteriorAreaDecomposer.AreaPiece>> numbered,
            double r, double paper, double textH, double charW)
        {
            var plan = new MainPlan();
            var placed = new List<double[]>();
            foreach (var kv in numbered.OrderBy(k => k.Value.ExactArea).ThenBy(k => k.Key))
            {
                var p = kv.Value;
                var poly = new List<List<double[]>> { p.Vertices };
                poly.AddRange(p.Deductions.Select(d => d.Vertices)); // 奇偶判斷：扣除形狀內視為塊外
                double[] best = null;
                foreach (bool inside in new[] { true, false })
                {
                    for (int ring = 0; ring <= 40 && best == null; ring++)
                        for (int k = 0; k < (ring == 0 ? 1 : 24); k++)
                        {
                            double a = k * Math.PI / 12, d = ring * 0.25 * r;
                            double x = p.Cx + d * Math.Cos(a), y = p.Cy + d * Math.Sin(a);
                            if (ring > 0 && inside && !InteriorAreaDecomposer.PointInPolygons(x, y, poly)) continue;
                            if (placed.Any(q => Math.Sqrt((q[0] - x) * (q[0] - x) + (q[1] - y) * (q[1] - y)) < 2.1 * r)) continue;
                            best = new[] { x, y };
                            break;
                        }
                    if (best != null) break;
                }
                best = best ?? new[] { p.Cx, p.Cy };
                placed.Add(best);
                plan.Circles[kv.Key] = best;
            }

            var circleBoxes = plan.Circles.Values.Select(c => new Box { Cx = c[0], Cy = c[1], Hw = r, Hh = r }).ToList();
            var labelled = new List<double[]>();
            foreach (var kv in numbered)
            {
                var p = kv.Value;
                if (p.Shape == "sector" || p.Shape == "segment" || p.Deductions.Count > 0) { plan.DetailNumbers.Add(kv.Key); continue; }
                var poly = new List<List<double[]>> { p.Vertices };
                var mine = new List<Label>(); var mineEdges = new List<double[]>();
                bool ok = true;
                foreach (var edge in MeasureEdges(p, out _))
                {
                    // 矩形的長、寬可改標在對邊
                    var options = new List<double[]> { edge };
                    if (p.Shape == "rectangle")
                    {
                        double sx = p.Vertices.Average(v => v[0]) * 2, sy = p.Vertices.Average(v => v[1]) * 2;
                        options.Add(new[] { sx - edge[0], sy - edge[1], sx - edge[2], sy - edge[3], edge[4] });
                    }
                    if (options.Any(o => labelled.Concat(mineEdges).Any(x => SameEdge(x, o)))) continue;
                    string text = LengthText(edge[4]);
                    Label found = null;
                    double[] used = null;
                    foreach (var e in options)
                    {
                        double dx = e[2] - e[0], dy = e[3] - e[1], len = Math.Sqrt(dx * dx + dy * dy);
                        if (found != null || len < 1e-6) continue;
                        double nx = -dy / len, ny = dx / len;
                        if ((p.Cx - e[0]) * nx + (p.Cy - e[1]) * ny < 0) { nx = -nx; ny = -ny; }
                        double off = (textH * 0.7 + 0.6) * paper;
                        foreach (double t in new[] { 0.5, 0.4, 0.6, 0.3, 0.7, 0.2, 0.8 })
                        {
                            var box = new Box
                            {
                                Cx = e[0] + dx * t + nx * off, Cy = e[1] + dy * t + ny * off,
                                Hw = text.Length * charW * paper / 2, Hh = textH * 0.6 * paper, Ang = ReadableAngle(Math.Atan2(dy, dx))
                            };
                            if (!box.Corners().All(c => InteriorAreaDecomposer.PointInPolygons(c[0], c[1], poly))) continue;
                            if (circleBoxes.Any(b => Overlap(b, box)) || plan.Labels.Concat(mine).Any(l => Overlap(l.Box, box))) continue;
                            found = new Label { Text = text, Box = box };
                            used = e;
                            break;
                        }
                    }
                    if (found == null) { ok = false; break; }
                    mine.Add(found); mineEdges.Add(used);
                }
                if (ok) { plan.Labels.AddRange(mine); labelled.AddRange(mineEdges); }
                else plan.DetailNumbers.Add(kv.Key);
            }
            return plan;
        }

        /// <summary>扣除形狀的尺寸文字；圓心角與所屬扇形相同時不重複標。</summary>
        private static string DeductionText(InteriorAreaDecomposer.AreaPiece host, InteriorAreaDecomposer.AreaPiece d)
        {
            string t = "扣 R" + LengthText(d.Dimensions["radius"]);
            bool same = host.Shape == "sector" && d.Shape == "sector" && Math.Abs(host.Dimensions["angleDeg"] - d.Dimensions["angleDeg"]) < 0.005;
            if (!same) t += " " + InteriorAreaDecomposer.FmtDeg(d.Dimensions["angleDeg"]) + "°";
            if (d.Shape == "segment") t += " 弦 " + LengthText(d.Dimensions["chord"]) + " 弦心距 " + LengthText(d.Dimensions["chordDistance"]);
            return t;
        }

        /// <summary>文字寬（以英數字寬為單位，中文字約 1.6）。</summary>
        private static double TextUnits(string t) => t.Sum(c => c > 0x2E80 ? 1.6 : 1.0);

        /// <summary>算式換行：每行寬不超過 maxUnits（以英數字寬為單位），只在運算符號 + - * = 前斷開，符號置於續行開頭。</summary>
        internal static List<string> WrapFormula(string line, double maxUnits)
        {
            var res = new List<string>();
            string rest = line;
            while (TextUnits(rest) > maxUnits)
            {
                int cut = -1;
                double w = 0;
                // 優先斷在 +、-、=；整行都沒有時才斷在 *
                foreach (string ops in new[] { "+-=", "*" })
                {
                    w = 0;
                    for (int i = 0; i < rest.Length; i++)
                    {
                        if (i > 0 && w <= maxUnits && ops.IndexOf(rest[i]) >= 0 && rest[i - 1] != '(') cut = i;
                        w += TextUnits(rest[i].ToString());
                        if (w > maxUnits) break;
                    }
                    if (cut > 0) break;
                }
                if (cut <= 0) break;
                res.Add(rest.Substring(0, cut));
                rest = rest.Substring(cut);
            }
            res.Add(rest);
            return res;
        }

        /// <summary>
        /// 詳圖各格位置 [列, 欄, 跨欄數]：依圈號由左至右、由上至下；含扣除形狀者跨 2 欄，該列剩餘欄數不足時換列。
        /// </summary>
        internal static List<int[]> PlaceCells(IEnumerable<bool> wide, int cols, out int rows)
        {
            var res = new List<int[]>();
            int r = 0, c = 0;
            foreach (bool w in wide)
            {
                int span = w ? Math.Min(2, cols) : 1;
                if (c + span > cols) { r++; c = 0; }
                res.Add(new[] { r, c, span });
                c += span;
            }
            rows = res.Count == 0 ? 0 : r + 1;
            return res;
        }

        /// <summary>詳圖一格的圖形與尺寸（mm，原點＝內容區左下）。各格分別縮放；過窄方向放大到可辨識，屬示意。</summary>
        internal static Cell BuildCell(InteriorAreaDecomposer.AreaPiece p, double cw, double ch, double textH, double charW)
        {
            const double pad = 0.8, gap = 0.6, minSize = 2.5;
            var edges = MeasureEdges(p, out bool virtualHeight);
            double x0 = p.Vertices.Min(v => v[0]), y0 = p.Vertices.Min(v => v[1]);
            double w = Math.Max(p.Vertices.Max(v => v[0]) - x0, 1e-6), h = Math.Max(p.Vertices.Max(v => v[1]) - y0, 1e-6);
            double aw = cw - 2 * pad, ah = ch - 2 * pad;
            bool arc = p.Shape == "sector" || p.Shape == "segment";
            bool aligned = arc || edges.All(e => Math.Abs(Math.Sin(2 * Math.Atan2(e[3] - e[1], e[2] - e[0]))) < 2e-2);
            // 直線邊與扣除形狀重疊處改畫虛線
            var solid = p.Deductions.Count > 0 ? InteriorAreaDecomposer.NetStraightEdges(p) : null;
            var dedTexts = p.Deductions.Select(d => DeductionText(p, d)).ToList();
            Cell last = null;
            for (double f = 1; f > 0.08; f -= 0.04)
            for (int side = 0; side < (dedTexts.Count > 0 ? 4 : 1); side++)
            {
                double s = f * Math.Min(aw / w, ah / h), sx = s, sy = s;
                if (aligned) { sx = Math.Max(s, minSize / w); sy = Math.Max(s, minSize / h); }
                double[] T(double x, double y) => new[] { (x - x0) * sx, (y - y0) * sy };
                var pts = p.Vertices.Select(v => T(v[0], v[1])).ToList();
                double gx = pts.Average(q => q[0]), gy = pts.Average(q => q[1]);
                var cell = new Cell();
                for (int i = 0; i < pts.Count; i++)
                {
                    bool onArc = arc && i != pts.Count - 1 && !(i == 0 && p.Shape == "sector");
                    if (onArc || solid != null) continue; // 弧畫成一條圓弧；含扣除者的直線邊另畫
                    var a = pts[i]; var b = pts[(i + 1) % pts.Count];
                    cell.Lines.Add(new[] { a[0], a[1], b[0], b[1] });
                }
                if (arc) cell.Curves.Add(new CellCurve { IsArc = true, Points = pts.Skip(p.Shape == "sector" ? 1 : 0).Select(q => q.ToArray()).ToList() });
                foreach (var e in solid ?? new List<double[]>())
                {
                    var a = T(e[0], e[1]); var b = T(e[2], e[3]);
                    cell.Lines.Add(new[] { a[0], a[1], b[0], b[1] });
                }
                foreach (var d in p.Deductions)
                {
                    foreach (var e in InteriorAreaDecomposer.StraightEdges(d))
                        cell.Curves.Add(new CellCurve { Dashed = true, Points = { T(e[0], e[1]), T(e[2], e[3]) } });
                    if (d.Shape == "sector" || d.Shape == "segment")
                        cell.Curves.Add(new CellCurve { Dashed = true, IsArc = true, Points = d.Vertices.Skip(d.Shape == "sector" ? 1 : 0).Select(v => T(v[0], v[1])).ToList() });
                }
                void Along(double ax, double ay, double bx, double by, string text, double refX, double refY)
                {
                    double dx = bx - ax, dy = by - ay, l = Math.Max(Math.Sqrt(dx * dx + dy * dy), 1e-9);
                    double nx = -dy / l, ny = dx / l, mx = (ax + bx) / 2, my = (ay + by) / 2;
                    if ((mx - refX) * nx + (my - refY) * ny < 0) { nx = -nx; ny = -ny; }
                    double off = textH * 0.6 + gap;
                    cell.Labels.Add(new Label
                    {
                        Text = text,
                        Box = new Box { Cx = mx + nx * off, Cy = my + ny * off, Hw = text.Length * charW / 2, Hh = textH * 0.6, Ang = ReadableAngle(Math.Atan2(dy, dx)) }
                    });
                }
                if (!arc)
                {
                    for (int i = 0; i < edges.Count; i++)
                    {
                        var a = T(edges[i][0], edges[i][1]); var b = T(edges[i][2], edges[i][3]);
                        if (i == edges.Count - 1 && virtualHeight)
                        {
                            // 斜邊圖形的高：在圖形外側畫與高等長的線，避免誤讀為斜邊長
                            double dx = b[0] - a[0], dy = b[1] - a[1], l = Math.Max(Math.Sqrt(dx * dx + dy * dy), 1e-9);
                            double nx = -dy / l, ny = dx / l;
                            double shift = pts.Max(q => (q[0] - a[0]) * nx + (q[1] - a[1]) * ny) + 1.2;
                            a = new[] { a[0] + nx * shift, a[1] + ny * shift }; b = new[] { b[0] + nx * shift, b[1] + ny * shift };
                            cell.Lines.Add(new[] { a[0], a[1], b[0], b[1] });
                        }
                        Along(a[0], a[1], b[0], b[1], LengthText(edges[i][4]), gx, gy);
                    }
                }
                else
                {
                    string rText = "R" + LengthText(p.Dimensions["radius"]);
                    string degText = InteriorAreaDecomposer.FmtDeg(p.Dimensions["angleDeg"]) + "°";
                    var e = edges[0];
                    var a = T(e[0], e[1]); var b = T(e[2], e[3]);
                    Along(a[0], a[1], b[0], b[1], p.Shape == "sector" ? rText : LengthText(e[4]), gx, gy);
                    var texts = p.Shape == "sector" ? new[] { degText }
                        : new[] { rText + " " + degText, "弦心距 " + LengthText(p.Dimensions["chordDistance"]) };
                    int first = p.Shape == "sector" ? 1 : 0;
                    var mid = pts[first + (pts.Count - first) / 2];
                    double ox = p.Shape == "sector" ? pts[0][0] : (a[0] + b[0]) / 2, oy = p.Shape == "sector" ? pts[0][1] : (a[1] + b[1]) / 2;
                    double ux = mid[0] - ox, uy = mid[1] - oy, ul = Math.Max(Math.Sqrt(ux * ux + uy * uy), 1e-9);
                    ux /= ul; uy /= ul;
                    double hw = texts.Max(t => t.Length) * charW / 2, hh = textH * 0.6 * texts.Length;
                    double d = hw * Math.Abs(ux) + hh * Math.Abs(uy) + gap;
                    for (int i = 0; i < texts.Length; i++)
                        cell.Labels.Add(new Label
                        {
                            Text = texts[i],
                            Box = new Box { Cx = mid[0] + ux * d, Cy = mid[1] + uy * d + hh - textH * 0.6 * (2 * i + 1), Hw = texts[i].Length * charW / 2, Hh = textH * 0.6 }
                        });
                }

                List<double[]> Extent() => cell.Lines.SelectMany(q => new[] { new[] { q[0], q[1] }, new[] { q[2], q[3] } })
                    .Concat(cell.Curves.SelectMany(q => q.Points))
                    .Concat(cell.Labels.SelectMany(q => q.Box.Corners())).ToList();
                var all = Extent();
                if (dedTexts.Count > 0)
                {
                    // 扣除尺寸放在圖形外側：依序試右、左、下、上
                    double ex0 = all.Min(q => q[0]), ex1 = all.Max(q => q[0]), ey0 = all.Min(q => q[1]), ey1 = all.Max(q => q[1]);
                    double bw = dedTexts.Max(t => TextUnits(t)) * charW / 2, bh = textH * 0.6 * dedTexts.Count;
                    double lx = side == 0 ? ex1 + gap + bw : side == 1 ? ex0 - gap - bw : (ex0 + ex1) / 2;
                    double ly = side == 2 ? ey0 - gap - bh : side == 3 ? ey1 + gap + bh : (ey0 + ey1) / 2;
                    for (int i = 0; i < dedTexts.Count; i++)
                        cell.Labels.Add(new Label { Text = dedTexts[i], Box = new Box { Cx = lx, Cy = ly + bh - textH * 0.6 * (2 * i + 1), Hw = TextUnits(dedTexts[i]) * charW / 2, Hh = textH * 0.6 } });
                    all = Extent();
                }
                double bx0 = all.Min(q => q[0]), bx1 = all.Max(q => q[0]), by0 = all.Min(q => q[1]), by1 = all.Max(q => q[1]);
                double tx = cw / 2 - (bx0 + bx1) / 2, ty = ch / 2 - (by0 + by1) / 2;
                foreach (var q in cell.Lines) { q[0] += tx; q[2] += tx; q[1] += ty; q[3] += ty; }
                foreach (var q in cell.Curves.SelectMany(d => d.Points)) { q[0] += tx; q[1] += ty; }
                foreach (var q in cell.Labels) { q.Box.Cx += tx; q.Box.Cy += ty; }
                bool clear = true;
                for (int i = 0; i < cell.Labels.Count && clear; i++)
                {
                    for (int j = i + 1; j < cell.Labels.Count; j++) if (Overlap(cell.Labels[i].Box, cell.Labels[j].Box)) clear = false;
                    foreach (var q in cell.Lines) if (Overlap(cell.Labels[i].Box, Box.Segment(q[0], q[1], q[2], q[3]))) clear = false;
                    foreach (var d in cell.Curves)
                        for (int k = 0; k + 1 < d.Points.Count; k++)
                            if (Overlap(cell.Labels[i].Box, Box.Segment(d.Points[k][0], d.Points[k][1], d.Points[k + 1][0], d.Points[k + 1][1]))) clear = false;
                }
                cell.Fits = clear && bx1 - bx0 <= aw + 1e-6 && by1 - by0 <= ah + 1e-6;
                last = cell;
                if (cell.Fits) return cell;
            }
            return last;
        }
    }
}
