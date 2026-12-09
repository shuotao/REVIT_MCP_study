using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Newtonsoft.Json.Linq;
using RevitMCP.Core.Review;

namespace RevitMCP.Core
{
    /// <summary>
    /// 翻模鏈的最後兩步（柱 → 樑 → 樓板）。柱和樑已能從 DWG 建，樓板原本要自己給邊界座標。
    ///
    /// create_beams_between_columns（依柱位自動上樑）
    ///   同一軸線上相鄰的兩根柱子之間放一根樑（X 向、Y 向各自分組；容許 alignToleranceMm 的偏差）。
    ///   已有樑蓋住該跨距一半以上就跳過。樑類型由參數指定、不猜；樑頂對齊樓層。
    ///   柱、既有樑都讀主模型＋連結模型，新樑建在主模型（使用者 2026-12-04 選定）。
    ///
    /// create_floors_from_beams（樑圍出的封閉區自動建樓板）
    ///   每格一塊，邊界在樑內緣，柱子也當邊界（使用者 2026-12-04 選定）：
    ///   把樓層上的樑與柱投影成平面輪廓（依各自軸向取外包矩形，樑端延伸 gapMm 補接縫），
    ///   用 Revit 幾何核心把所有輪廓聯集，聯集底面的每個洞就是一格。
    ///   區塊內孤立的柱會變成樓板開口。已有樓板的格子跳過。
    ///
    /// 配對、覆蓋判斷、輪廓、清理、面積、內點是 internal static 純函式，由
    /// tests/RevitMCP.Tests.StructureChain 覆蓋；Boolean 切割與建立元素只能在 Revit 裡驗。
    /// </summary>
    public partial class CommandExecutor
    {
        private const double ChainFtMm = 304.8;
        private const double ChainColumnBelowLevelMm = 100.0;
        private const int ChainListLimit = 300;

        #region 純函式（tests/RevitMCP.Tests.StructureChain）

        /// <summary>
        /// 同一軸線上相鄰的柱配對。回傳 {i, j, axis}：axis 0＝樑沿 X（兩柱 Y 相同），1＝沿 Y；
        /// i 為座標較小者。先列 X 向（依 Y 由小到大），再列 Y 向（依 X）。
        /// 分組以每組第一根為錨點，不會把緩慢漂移的一串柱子串成同一軸。
        /// </summary>
        internal static List<int[]> PairColumnsOnAxes(List<double[]> centers, double tolMm, double minSpanMm, double maxSpanMm)
        {
            if (tolMm <= 0) throw new ArgumentException("alignToleranceMm 必須大於 0。");
            if (minSpanMm >= maxSpanMm) throw new ArgumentException("minSpanMm 必須小於 maxSpanMm。");

            var result = new List<int[]>();
            for (int axis = 0; axis <= 1; axis++)
            {
                int across = axis == 0 ? 1 : 0; // 分組用的座標（X 向樑看 Y）
                int along = axis;               // 排序用的座標
                var order = Enumerable.Range(0, centers.Count).OrderBy(i => centers[i][across]).ToList();

                var groups = new List<List<int>>();
                foreach (int i in order)
                {
                    var g = groups.LastOrDefault();
                    if (g != null && centers[i][across] - centers[g[0]][across] <= tolMm) g.Add(i);
                    else groups.Add(new List<int> { i });
                }

                foreach (var g in groups)
                {
                    var sorted = g.OrderBy(i => centers[i][along]).ToList();
                    for (int k = 0; k + 1 < sorted.Count; k++)
                    {
                        int a = sorted[k], b = sorted[k + 1];
                        if (Math.Abs(centers[a][across] - centers[b][across]) > tolMm) continue;
                        double span = centers[b][along] - centers[a][along];
                        if (span < minSpanMm || span > maxSpanMm) continue;
                        result.Add(new[] { a, b, axis });
                    }
                }
            }
            return result;
        }

        /// <summary>既有樑（x1,y1,x2,y2）中，有沒有一根跟 a–b 同線（兩端距線 ≤ tolMm）且蓋住跨距一半以上。</summary>
        internal static bool SpanCoveredByBeams(double[] a, double[] b, List<double[]> beams, double tolMm)
        {
            double dx = b[0] - a[0], dy = b[1] - a[1];
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-9) return false;
            double ux = dx / len, uy = dy / len;

            foreach (var s in beams)
            {
                double d1 = Math.Abs((s[0] - a[0]) * uy - (s[1] - a[1]) * ux);
                double d2 = Math.Abs((s[2] - a[0]) * uy - (s[3] - a[1]) * ux);
                if (d1 > tolMm || d2 > tolMm) continue;

                double t1 = (s[0] - a[0]) * ux + (s[1] - a[1]) * uy;
                double t2 = (s[2] - a[0]) * ux + (s[3] - a[1]) * uy;
                double lo = Math.Max(0, Math.Min(t1, t2));
                double hi = Math.Min(len, Math.Max(t1, t2));
                if (hi - lo >= 0.5 * len) return true;
            }
            return false;
        }

        /// <summary>
        /// 一組平面點在「自身軸向」（angleRad）下的外包矩形，沿軸向兩端各延伸 extendMm。
        /// 回傳 4 角，CCW，從局部最小角開始。樑用樑軸方向、柱用柱的旋轉角。
        /// </summary>
        internal static List<double[]> OrientedFootprintMm(List<double[]> pts, double angleRad, double extendMm)
        {
            if (pts == null || pts.Count == 0) throw new ArgumentException("沒有可投影的頂點。");
            double c = Math.Cos(angleRad), s = Math.Sin(angleRad);
            double minU = double.MaxValue, minV = double.MaxValue, maxU = double.MinValue, maxV = double.MinValue;
            foreach (var p in pts)
            {
                double u = p[0] * c + p[1] * s;
                double v = -p[0] * s + p[1] * c;
                minU = Math.Min(minU, u); maxU = Math.Max(maxU, u);
                minV = Math.Min(minV, v); maxV = Math.Max(maxV, v);
            }
            minU -= extendMm; maxU += extendMm;
            var local = new[] { new[] { minU, minV }, new[] { maxU, minV }, new[] { maxU, maxV }, new[] { minU, maxV } };
            return local.Select(q => new[] { q[0] * c - q[1] * s, q[0] * s + q[1] * c }).ToList();
        }

        /// <summary>
        /// 由樑柱聯集的底面切出每一格。faces：每個底面的全部迴圈，順序不拘。
        /// Revit 可能回傳「一個面、多個外圈」，所以不靠順序或最大面積認外圈：一圈被同一個面裡
        /// 奇數個圈包住＝洞＝一格；偶數個＝外圈，外圈落在某格內（孤立的柱、內圈的樑環）＝那一格的開口
        /// （取包住它的最小那格）。回傳每格的迴圈，外圈在前、開口在後；格子順序依面、迴圈的順序。
        /// （2026-12-06 TEST.rvt：被樑切成兩半的樓板，頂面是一個面兩個外圈。）
        /// </summary>
        internal static List<List<List<double[]>>> BaysFromUnionFaces(List<List<List<double[]>>> faces)
        {
            var bays = new List<List<List<double[]>>>();
            var outers = new List<List<double[]>>();
            foreach (var f in faces)
            {
                for (int i = 0; i < f.Count; i++)
                {
                    if (LoopDepth(f, i) % 2 == 1) bays.Add(new List<List<double[]>> { f[i] });
                    else outers.Add(f[i]);
                }
            }

            foreach (var o in outers)
            {
                var ip = InteriorPointMm(o);
                var host = bays.Where(bay => PointInPolygonMm(ip, bay[0]) && LoopAreaMm2(bay[0]) > LoopAreaMm2(o))
                    .OrderBy(bay => LoopAreaMm2(bay[0])).FirstOrDefault();
                host?.Add(o);
            }
            return bays;
        }

        /// <summary>同一個面裡，有幾個（比它大的）圈包住第 i 圈。</summary>
        private static int LoopDepth(List<List<double[]>> loops, int i)
        {
            var ip = InteriorPointMm(loops[i]);
            double area = LoopAreaMm2(loops[i]);
            return loops.Where((l, j) => j != i && LoopAreaMm2(l) > area && PointInPolygonMm(ip, l)).Count();
        }

        /// <summary>點在面上（奇偶規則：被奇數個圈包住）。面可以有多個外圈和洞。</summary>
        internal static bool PointOnFaceMm(double[] pt, List<List<double[]>> loops) =>
            loops.Count(l => PointInPolygonMm(pt, l)) % 2 == 1;

        /// <summary>去掉太近（含首尾相接）與共線的頂點；剩不到 3 點回傳空清單。</summary>
        internal static List<double[]> CleanLoopMm(List<double[]> loop, double minEdgeMm)
        {
            var pts = loop.Select(p => new[] { p[0], p[1] }).ToList();
            bool changed = true;
            while (changed && pts.Count >= 3)
            {
                changed = false;
                for (int i = 0; i < pts.Count && pts.Count >= 3; i++)
                {
                    var prev = pts[(i - 1 + pts.Count) % pts.Count];
                    var cur = pts[i];
                    var next = pts[(i + 1) % pts.Count];
                    if (Dist(prev, cur) < minEdgeMm || DistToLine(cur, prev, next) < 0.5)
                    {
                        pts.RemoveAt(i);
                        changed = true;
                        i--;
                    }
                }
            }
            return pts.Count >= 3 && LoopAreaMm2(pts) > 1.0 ? pts : new List<double[]>();
        }

        /// <summary>多邊形面積（mm²，不分方向）。</summary>
        internal static double LoopAreaMm2(List<double[]> loop)
        {
            double sum = 0;
            for (int i = 0; i < loop.Count; i++)
            {
                var p = loop[i];
                var q = loop[(i + 1) % loop.Count];
                sum += p[0] * q[1] - q[0] * p[1];
            }
            return Math.Abs(sum) / 2.0;
        }

        /// <summary>點在多邊形內（射線法）。</summary>
        internal static bool PointInPolygonMm(double[] pt, List<double[]> loop)
        {
            bool inside = false;
            for (int i = 0, j = loop.Count - 1; i < loop.Count; j = i++)
            {
                var a = loop[i];
                var b = loop[j];
                if ((a[1] > pt[1]) != (b[1] > pt[1]) &&
                    pt[0] < (b[0] - a[0]) * (pt[1] - a[1]) / (b[1] - a[1]) + a[0])
                    inside = !inside;
            }
            return inside;
        }

        /// <summary>
        /// 一定落在多邊形內的點：形心在內就用形心；否則沿通過形心的水平線找交點，取第一段內部的中點
        /// （U 形、L 形的形心可能落在缺口）。
        /// </summary>
        internal static double[] InteriorPointMm(List<double[]> loop)
        {
            double cx = loop.Average(p => p[0]);
            double cy = loop.Average(p => p[1]);
            var c = new[] { cx, cy };
            if (PointInPolygonMm(c, loop)) return c;

            var xs = new List<double>();
            for (int i = 0, j = loop.Count - 1; i < loop.Count; j = i++)
            {
                var a = loop[i];
                var b = loop[j];
                if ((a[1] > cy) != (b[1] > cy))
                    xs.Add((b[0] - a[0]) * (cy - a[1]) / (b[1] - a[1]) + a[0]);
            }
            xs.Sort();
            if (xs.Count >= 2) return new[] { (xs[0] + xs[1]) / 2.0, cy };
            return c;
        }

        private static double Dist(double[] a, double[] b) =>
            Math.Sqrt((a[0] - b[0]) * (a[0] - b[0]) + (a[1] - b[1]) * (a[1] - b[1]));

        private static double DistToLine(double[] p, double[] a, double[] b)
        {
            double len = Dist(a, b);
            if (len < 1e-9) return Dist(p, a);
            return Math.Abs((b[0] - a[0]) * (a[1] - p[1]) - (a[0] - p[0]) * (b[1] - a[1])) / len;
        }

        #endregion

        #region 收集（主模型＋連結）

        private sealed class ChainColumn
        {
            public Element Element = null!;
            public SourceDoc Source = null!;
            public double[] CenterMm = null!;
            public double AngleRad;
            public List<double[]> VerticesMm = new List<double[]>();
        }

        private sealed class ChainBeam
        {
            public Element Element = null!;
            public SourceDoc Source = null!;
            public double[] StartMm = null!;
            public double[] EndMm = null!;
            public List<double[]> VerticesMm = new List<double[]>();
        }

        private static string ChainSourceLabel(SourceDoc s) => s.IsHost ? "主模型" : s.Label;

        /// <summary>撐在這個樓層下方（或穿過它）的垂直柱。斜柱另外計數回報。</summary>
        private static List<ChainColumn> CollectChainColumns(Document doc, double levelElevFt, bool includeLinks, bool withGeometry, out int slanted)
        {
            slanted = 0;
            var list = new List<ChainColumn>();
            double probeFt = levelElevFt - ChainColumnBelowLevelMm / ChainFtMm;
            foreach (var src in ReviewUtil.GetSourceDocs(doc, includeLinks))
            {
                foreach (var e in new FilteredElementCollector(src.Doc)
                             .OfCategory(BuiltInCategory.OST_StructuralColumns)
                             .WhereElementIsNotElementType())
                {
                    if (!(e is FamilyInstance fi)) continue;
                    if (!(fi.Location is LocationPoint lp)) { slanted++; continue; }

                    var bb = fi.get_BoundingBox(null);
                    if (bb == null) continue;
                    double zMin = src.ToHost.OfPoint(bb.Min).Z, zMax = src.ToHost.OfPoint(bb.Max).Z;
                    if (Math.Min(zMin, zMax) > probeFt || Math.Max(zMin, zMax) < probeFt) continue;

                    var c = src.ToHost.OfPoint(lp.Point);
                    var dir = src.ToHost.OfVector(new XYZ(Math.Cos(lp.Rotation), Math.Sin(lp.Rotation), 0));
                    var col = new ChainColumn
                    {
                        Element = fi,
                        Source = src,
                        CenterMm = new[] { c.X * ChainFtMm, c.Y * ChainFtMm },
                        AngleRad = Math.Atan2(dir.Y, dir.X),
                    };
                    if (withGeometry) col.VerticesMm = PlanVerticesMm(fi, src.ToHost);
                    list.Add(col);
                }
            }
            return list;
        }

        /// <summary>樑頂（bbox 上緣）在樓層 ±tolMm 內的直線樑。</summary>
        private static List<ChainBeam> CollectChainBeams(Document doc, double levelElevFt, double tolMm, bool includeLinks, bool withGeometry)
        {
            var list = new List<ChainBeam>();
            foreach (var src in ReviewUtil.GetSourceDocs(doc, includeLinks))
            {
                foreach (var e in new FilteredElementCollector(src.Doc)
                             .OfCategory(BuiltInCategory.OST_StructuralFraming)
                             .WhereElementIsNotElementType())
                {
                    if (!(e.Location is LocationCurve lc) || !(lc.Curve is Line line)) continue;
                    var bb = e.get_BoundingBox(null);
                    if (bb == null) continue;
                    double top = Math.Max(src.ToHost.OfPoint(bb.Min).Z, src.ToHost.OfPoint(bb.Max).Z);
                    if (Math.Abs(top - levelElevFt) * ChainFtMm > tolMm) continue;

                    var p0 = src.ToHost.OfPoint(line.GetEndPoint(0));
                    var p1 = src.ToHost.OfPoint(line.GetEndPoint(1));
                    var beam = new ChainBeam
                    {
                        Element = e,
                        Source = src,
                        StartMm = new[] { p0.X * ChainFtMm, p0.Y * ChainFtMm },
                        EndMm = new[] { p1.X * ChainFtMm, p1.Y * ChainFtMm },
                    };
                    if (withGeometry) beam.VerticesMm = PlanVerticesMm(e, src.ToHost);
                    list.Add(beam);
                }
            }
            return list;
        }

        /// <summary>元素實體所有邊的端點（轉到主模型座標、投影到平面，mm）。</summary>
        private static List<double[]> PlanVerticesMm(Element e, Transform toHost)
        {
            var pts = new List<double[]>();
            var opt = new Options { DetailLevel = ViewDetailLevel.Fine, ComputeReferences = false };
            var geom = e.get_Geometry(opt);
            if (geom == null) return pts;
            CollectSolidPoints(geom, toHost, pts);
            return pts;
        }

        private static void CollectSolidPoints(GeometryElement geom, Transform toHost, List<double[]> pts)
        {
            foreach (var obj in geom)
            {
                if (obj is Solid solid && solid.Volume > 1e-9)
                {
                    foreach (Edge edge in solid.Edges)
                        foreach (var p in edge.Tessellate())
                        {
                            var h = toHost.OfPoint(p);
                            pts.Add(new[] { h.X * ChainFtMm, h.Y * ChainFtMm });
                        }
                }
                else if (obj is GeometryInstance gi)
                {
                    CollectSolidPoints(gi.GetInstanceGeometry(), toHost, pts);
                }
            }
        }

        private static Level ChainLevel(Document doc, string? levelName)
        {
            if (string.IsNullOrWhiteSpace(levelName)) throw new ArgumentException("levelName 必填。");
            var level = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>()
                .FirstOrDefault(l => l.Name == levelName);
            if (level == null) throw new Exception($"找不到樓層「{levelName}」。請用 get_all_levels 確認名稱（不會退回其他樓層）。");
            return level;
        }

        #endregion

        #region create_beams_between_columns

        private object CreateBeamsBetweenColumns(JObject parameters)
        {
            var doc = _uiApp.ActiveUIDocument.Document;
            var level = ChainLevel(doc, parameters?["levelName"]?.Value<string>());
            string? beamTypeName = parameters?["beamType"]?.Value<string>();
            if (string.IsNullOrWhiteSpace(beamTypeName)) throw new ArgumentException("beamType 必填（「族群名: 類型名」）。工具不會自己猜樑類型。");

            bool includeLinks = OptionalBool(parameters?["includeLinks"], true);
            bool dryRun = OptionalBool(parameters?["dryRun"], true);
            bool skipExisting = OptionalBool(parameters?["skipExisting"], true);
            double tolMm = parameters?["alignToleranceMm"]?.Value<double>() ?? 50.0;
            double minSpanMm = parameters?["minSpanMm"]?.Value<double>() ?? 500.0;
            double maxSpanMm = parameters?["maxSpanMm"]?.Value<double>() ?? 12000.0;

            var symbols = new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_StructuralFraming).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>()
                .Where(s => s.Name == beamTypeName || (s.FamilyName + ": " + s.Name) == beamTypeName).ToList();
            if (symbols.Count == 0) throw new Exception($"找不到結構構架類型「{beamTypeName}」。請用 get_types_by_category 確認。");
            if (symbols.Count > 1)
                throw new Exception($"「{beamTypeName}」同時符合多個類型：" +
                    string.Join("、", symbols.Select(s => s.FamilyName + ": " + s.Name).OrderBy(n => n)) + "。請用「族群名: 類型名」。");
            var symbol = symbols[0];

            var columns = CollectChainColumns(doc, level.Elevation, includeLinks, false, out int slanted);

            // 主模型與連結重疊的同位柱只留一根，免得同一跨建兩次。
            var unique = new List<ChainColumn>();
            foreach (var c in columns)
                if (!unique.Any(u => Dist(u.CenterMm, c.CenterMm) <= tolMm)) unique.Add(c);
            int duplicates = columns.Count - unique.Count;

            var existing = skipExisting
                ? CollectChainBeams(doc, level.Elevation, 600.0, includeLinks, false)
                    .Select(b => new[] { b.StartMm[0], b.StartMm[1], b.EndMm[0], b.EndMm[1] }).ToList()
                : new List<double[]>();

            var pairs = PairColumnsOnAxes(unique.Select(c => c.CenterMm).ToList(), tolMm, minSpanMm, maxSpanMm);

            var rows = new List<Dictionary<string, object?>>();
            var plans = new List<(Dictionary<string, object?> row, ChainColumn a, ChainColumn b)>();
            foreach (var pr in pairs)
            {
                var a = unique[pr[0]];
                var b = unique[pr[1]];
                bool covered = SpanCoveredByBeams(a.CenterMm, b.CenterMm, existing, tolMm);
                var row = new Dictionary<string, object?>
                {
                    ["Axis"] = pr[2] == 0 ? "X" : "Y",
                    ["From"] = new { Id = a.Element.Id.GetIdValue(), Source = ChainSourceLabel(a.Source), Xmm = Math.Round(a.CenterMm[0], 1), Ymm = Math.Round(a.CenterMm[1], 1) },
                    ["To"] = new { Id = b.Element.Id.GetIdValue(), Source = ChainSourceLabel(b.Source), Xmm = Math.Round(b.CenterMm[0], 1), Ymm = Math.Round(b.CenterMm[1], 1) },
                    ["SpanMm"] = Math.Round(Dist(a.CenterMm, b.CenterMm), 1),
                    ["Status"] = covered ? "existing" : "create",
                };
                rows.Add(row);
                if (!covered) plans.Add((row, a, b));
            }

            var failures = new List<object>();
            var createdIds = new Dictionary<Dictionary<string, object?>, ElementId>();
            int created = 0;
            if (!dryRun && plans.Count > 0)
            {
                using (var t = new Transaction(doc, "依柱位自動上樑"))
                {
                    t.Start();
                    if (!symbol.IsActive) { symbol.Activate(); doc.Regenerate(); }
                    foreach (var (row, a, b) in plans)
                    {
                        try
                        {
                            var st = new XYZ(a.CenterMm[0] / ChainFtMm, a.CenterMm[1] / ChainFtMm, level.Elevation);
                            var en = new XYZ(b.CenterMm[0] / ChainFtMm, b.CenterMm[1] / ChainFtMm, level.Elevation);
                            var inst = doc.Create.NewFamilyInstance(Line.CreateBound(st, en), symbol, level, StructuralType.Beam);
                            inst.get_Parameter(BuiltInParameter.Y_JUSTIFICATION)?.Set(1); // Center
                            inst.get_Parameter(BuiltInParameter.Z_JUSTIFICATION)?.Set(0); // Top
                            var zOff = inst.get_Parameter(BuiltInParameter.Z_OFFSET_VALUE);
                            if (zOff != null && !zOff.IsReadOnly) zOff.Set(0.0);
                            row["BeamId"] = inst.Id.GetIdValue();
                            row["Status"] = "created";
                            createdIds[row] = inst.Id;
                            created++;
                        }
                        catch (Exception ex)
                        {
                            row["Status"] = "failed";
                            failures.Add(new { From = row["From"], To = row["To"], Error = ex.Message });
                        }
                    }
                    t.Commit();
                }

                // 讀回：新樑的位置線端點要落在兩柱中心（Revit 接合會改實體、不改位置線）。
                foreach (var (row, a, b) in plans)
                {
                    if (!createdIds.TryGetValue(row, out var beamId)) continue;
                    var e = doc.GetElement(beamId);
                    if (e?.Location is LocationCurve lc)
                    {
                        var p0 = lc.Curve.GetEndPoint(0);
                        var p1 = lc.Curve.GetEndPoint(1);
                        double err = Math.Max(
                            Dist(new[] { p0.X * ChainFtMm, p0.Y * ChainFtMm }, a.CenterMm),
                            Dist(new[] { p1.X * ChainFtMm, p1.Y * ChainFtMm }, b.CenterMm));
                        if (err > 1.0) { row["Status"] = "mismatch"; row["EndErrorMm"] = Math.Round(err, 1); }
                    }
                }
            }

            return new
            {
                Success = failures.Count == 0,
                DryRun = dryRun,
                Level = level.Name,
                BeamType = symbol.FamilyName + ": " + symbol.Name,
                Summary = new
                {
                    Columns = unique.Count,
                    DuplicateColumnsMerged = duplicates,
                    SlantedColumnsSkipped = slanted,
                    Pairs = pairs.Count,
                    Existing = rows.Count(r => (string?)r["Status"] == "existing"),
                    ToCreate = plans.Count,
                    Created = created,
                    Failed = failures.Count,
                },
                Beams = rows.Take(ChainListLimit).ToList(),
                BeamsTruncated = rows.Count > ChainListLimit,
                Failures = failures,
                Next = dryRun
                    ? "確認 Beams 清單後，以 dryRun=false 重跑建立。"
                    : "樑建好後可跑 align_structural_framing 切齊柱面，再跑 create_floors_from_beams 建樓板。",
            };
        }

        #endregion

        #region create_floors_from_beams

        private object CreateFloorsFromBeams(JObject parameters)
        {
            var doc = _uiApp.ActiveUIDocument.Document;
            var level = ChainLevel(doc, parameters?["levelName"]?.Value<string>());
            string? floorTypeName = parameters?["floorType"]?.Value<string>();
            if (string.IsNullOrWhiteSpace(floorTypeName)) throw new ArgumentException("floorType 必填（「族群名: 類型名」）。");

            bool includeLinks = OptionalBool(parameters?["includeLinks"], true);
            bool includeColumns = OptionalBool(parameters?["includeColumns"], true);
            bool dryRun = OptionalBool(parameters?["dryRun"], true);
            bool skipExisting = OptionalBool(parameters?["skipExisting"], true);
            double gapMm = parameters?["gapMm"]?.Value<double>() ?? 20.0;
            double minAreaM2 = parameters?["minAreaM2"]?.Value<double>() ?? 1.0;
            double beamTopTolMm = parameters?["beamTopToleranceMm"]?.Value<double>() ?? 300.0;

            var floorTypes = new FilteredElementCollector(doc).OfClass(typeof(FloorType)).Cast<FloorType>()
                .Where(ft => ft.Name == floorTypeName || (ft.FamilyName + ": " + ft.Name) == floorTypeName).ToList();
            if (floorTypes.Count == 0) throw new Exception($"找不到樓板類型「{floorTypeName}」。請用 get_types_by_category 確認。");
            if (floorTypes.Count > 1)
                throw new Exception($"「{floorTypeName}」同時符合多個樓板類型：" +
                    string.Join("、", floorTypes.Select(ft => ft.FamilyName + ": " + ft.Name).OrderBy(n => n)) + "。請用「族群名: 類型名」。");
            var floorType = floorTypes[0];

            // 1. 障礙輪廓：樑（沿樑軸外包、兩端延伸 gapMm）＋柱（沿柱旋轉角外包）。
            var warnings = new List<string>();
            var footprints = new List<(string kind, Element e, SourceDoc src, List<double[]> poly)>();
            var beams = CollectChainBeams(doc, level.Elevation, beamTopTolMm, includeLinks, true);
            foreach (var b in beams)
            {
                if (b.VerticesMm.Count == 0) { warnings.Add($"樑 {b.Element.Id.GetIdValue()}（{ChainSourceLabel(b.Source)}）取不到實體，略過。"); continue; }
                double ang = Math.Atan2(b.EndMm[1] - b.StartMm[1], b.EndMm[0] - b.StartMm[0]);
                footprints.Add(("beam", b.Element, b.Source, OrientedFootprintMm(b.VerticesMm, ang, gapMm)));
            }
            int slanted = 0;
            if (includeColumns)
            {
                foreach (var c in CollectChainColumns(doc, level.Elevation, includeLinks, true, out slanted))
                {
                    if (c.VerticesMm.Count == 0) continue;
                    footprints.Add(("column", c.Element, c.Source, OrientedFootprintMm(c.VerticesMm, c.AngleRad, 0)));
                }
            }
            if (beams.Count == 0)
                throw new Exception($"樓層「{level.Name}」找不到樑頂在 ±{beamTopTolMm} mm 內的樑（含連結={includeLinks}）。先建樑或放寬 beamTopToleranceMm。");

            // 2. 所有輪廓同高擠出後聯集；聯集底面的「洞」就是每一格。
            //    （2026-12-06 實測：原本「外框 − 聯集」的 Difference 不報錯，卻切不出任何格子，改走這條。）
            Solid? union = null;
            int unionFailures = 0;
            foreach (var f in footprints)
            {
                Solid s;
                try { s = ExtrudeMm(f.poly, 0.0, 1.0); }
                catch (Exception ex) { warnings.Add($"{f.kind} {f.e.Id.GetIdValue()} 輪廓無效：{ex.Message}"); continue; }
                if (union == null) { union = s; continue; }
                try
                {
                    union = BooleanOperationsUtils.ExecuteBooleanOperation(union, s, BooleanOperationsType.Union);
                }
                catch (Exception ex)
                {
                    unionFailures++;
                    warnings.Add($"{f.kind} {f.e.Id.GetIdValue()}（{ChainSourceLabel(f.src)}）合併失敗，該構件不當邊界：{ex.Message}");
                }
            }
            if (union == null) throw new Exception("沒有可用的樑柱輪廓。");

            var faceLoops = new List<List<List<double[]>>>();
            foreach (Face face in union.Faces)
            {
                if (!(face is PlanarFace pf) || pf.FaceNormal.Z > -0.99 || Math.Abs(pf.Origin.Z) > 1e-6) continue;
                var loops = pf.GetEdgesAsCurveLoops()
                    .Select(cl => CleanLoopMm(cl.SelectMany(c => { var t = c.Tessellate(); return t.Take(t.Count - 1); })
                        .Select(p => new[] { p.X * ChainFtMm, p.Y * ChainFtMm }).ToList(), 5.0))
                    .Where(l => l.Count >= 3)
                    .OrderByDescending(LoopAreaMm2)
                    .ToList();
                if (loops.Count > 0) faceLoops.Add(loops);
            }
            var diagnostics = new
            {
                Footprints = footprints.Count,
                UnionVolumeM3 = Math.Round(union.Volume * Math.Pow(ChainFtMm / 1000.0, 3), 3),
                FootprintAreaSumM2 = Math.Round(footprints.Sum(f => LoopAreaMm2(f.poly)) / 1e6, 3),
                BottomFaces = faceLoops.Count,
                LoopsPerFace = faceLoops.Select(l => l.Count).ToList(),
            };

            // 3. 每一格：面積、已有樓板、太小。
            var existingFloors = skipExisting ? CollectFloorTopFacesMm(doc, level.Elevation, beamTopTolMm, includeLinks) : new List<List<List<double[]>>>();
            var bays = new List<(Dictionary<string, object?> row, List<List<double[]>> loops)>();
            foreach (var loops in BaysFromUnionFaces(faceLoops))
            {
                double areaM2 = (LoopAreaMm2(loops[0]) - loops.Skip(1).Sum(LoopAreaMm2)) / 1e6;
                var ip = InteriorPointMm(loops[0]);
                string status = areaM2 < minAreaM2 ? "tooSmall"
                    : existingFloors.Any(f => PointOnFaceMm(ip, f)) ? "existingFloor"
                    : "create";
                var row = new Dictionary<string, object?>
                {
                    ["Index"] = bays.Count + 1,
                    ["AreaM2"] = Math.Round(areaM2, 3),
                    ["Vertices"] = loops[0].Count,
                    ["Openings"] = loops.Count - 1,
                    ["InteriorPointMm"] = new { X = Math.Round(ip[0], 1), Y = Math.Round(ip[1], 1) },
                    ["Status"] = status,
                };
                bays.Add((row, loops));
            }

            // 4. 寫入。
            var failures = new List<object>();
            var floorIds = new Dictionary<Dictionary<string, object?>, ElementId>();
            int created = 0;
            if (!dryRun && bays.Any(b => (string?)b.row["Status"] == "create"))
            {
                using (var t = new Transaction(doc, "樑圍樓板"))
                {
                    t.Start();
                    foreach (var (row, loops) in bays.Where(b => (string?)b.row["Status"] == "create"))
                    {
                        using (var st = new SubTransaction(doc))
                        {
                            st.Start();
                            try
                            {
                                var curveLoops = loops.Select(ToCurveLoop).ToList();
                                var floor = Floor.Create(doc, curveLoops, floorType.Id, level.Id);
                                floor.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM)?.Set(0.0);
                                st.Commit();
                                row["FloorId"] = floor.Id.GetIdValue();
                                floorIds[row] = floor.Id;
                                row["Status"] = "created";
                                created++;
                            }
                            catch (Exception ex)
                            {
                                st.RollBack();
                                row["Status"] = "failed";
                                failures.Add(new { Index = row["Index"], Error = ex.Message });
                            }
                        }
                    }
                    t.Commit();
                }

                // 讀回：Revit 算的面積要跟切出來的一致。
                foreach (var (row, _) in bays)
                {
                    if (!floorIds.TryGetValue(row, out var floorId)) continue;
                    var floor = doc.GetElement(floorId);
                    double? revitArea = floor?.get_Parameter(BuiltInParameter.HOST_AREA_COMPUTED)?.AsDouble() * 0.09290304;
                    row["RevitAreaM2"] = revitArea.HasValue ? Math.Round(revitArea.Value, 3) : (double?)null;
                    if (revitArea.HasValue && Math.Abs(revitArea.Value - (double)row["AreaM2"]!) > 0.05) row["Status"] = "areaMismatch";
                }
            }

            return new
            {
                Success = failures.Count == 0,
                DryRun = dryRun,
                Level = level.Name,
                FloorType = floorType.FamilyName + ": " + floorType.Name,
                Summary = new
                {
                    Beams = beams.Count,
                    Columns = footprints.Count(f => f.kind == "column"),
                    SlantedColumnsIgnored = slanted,
                    BooleanFailures = unionFailures,
                    Bays = bays.Count,
                    ToCreate = bays.Count(b => (string?)b.row["Status"] == "create" || (string?)b.row["Status"] == "created" || (string?)b.row["Status"] == "failed" || (string?)b.row["Status"] == "areaMismatch"),
                    ExistingFloor = bays.Count(b => (string?)b.row["Status"] == "existingFloor"),
                    TooSmall = bays.Count(b => (string?)b.row["Status"] == "tooSmall"),
                    Created = created,
                    Failed = failures.Count,
                },
                Bays = bays.Select(b => b.row).Take(ChainListLimit).ToList(),
                BaysTruncated = bays.Count > ChainListLimit,
                Failures = failures,
                Warnings = warnings.Take(50).ToList(),
                Diagnostics = diagnostics,
                Next = dryRun
                    ? "確認 Bays（面積、開口數）後，以 dryRun=false 重跑建立。格子少於預期時，多半是樑沒接上：調大 gapMm 或先跑 align_structural_framing。"
                    : "樓板與樑、柱的重疊交給 Revit 接合；需要時用 join 工具調整切割順序。",
            };
        }

        private static Solid ExtrudeMm(List<double[]> poly, double zBottomFt, double heightFt)
        {
            var loop = new CurveLoop();
            for (int i = 0; i < poly.Count; i++)
            {
                var p = poly[i];
                var q = poly[(i + 1) % poly.Count];
                loop.Append(Line.CreateBound(
                    new XYZ(p[0] / ChainFtMm, p[1] / ChainFtMm, zBottomFt),
                    new XYZ(q[0] / ChainFtMm, q[1] / ChainFtMm, zBottomFt)));
            }
            return GeometryCreationUtilities.CreateExtrusionGeometry(new List<CurveLoop> { loop }, XYZ.BasisZ, heightFt);
        }

        private static CurveLoop ToCurveLoop(List<double[]> poly)
        {
            var loop = new CurveLoop();
            for (int i = 0; i < poly.Count; i++)
            {
                var p = poly[i];
                var q = poly[(i + 1) % poly.Count];
                loop.Append(Line.CreateBound(new XYZ(p[0] / ChainFtMm, p[1] / ChainFtMm, 0), new XYZ(q[0] / ChainFtMm, q[1] / ChainFtMm, 0)));
            }
            return loop;
        }

        /// <summary>這個樓層既有樓板（板頂在 ±tolMm 內）的每個頂面，含全部迴圈（外圈、洞，可能多個外圈），主模型座標 mm。</summary>
        private static List<List<List<double[]>>> CollectFloorTopFacesMm(Document doc, double levelElevFt, double tolMm, bool includeLinks)
        {
            var result = new List<List<List<double[]>>>();
            var opt = new Options { ComputeReferences = false };
            foreach (var src in ReviewUtil.GetSourceDocs(doc, includeLinks))
            {
                foreach (var e in new FilteredElementCollector(src.Doc).OfCategory(BuiltInCategory.OST_Floors).WhereElementIsNotElementType())
                {
                    var bb = e.get_BoundingBox(null);
                    if (bb == null) continue;
                    double top = Math.Max(src.ToHost.OfPoint(bb.Min).Z, src.ToHost.OfPoint(bb.Max).Z);
                    if (Math.Abs(top - levelElevFt) * ChainFtMm > tolMm) continue;
                    var geom = e.get_Geometry(opt);
                    if (geom == null) continue;
                    foreach (var solid in geom.OfType<Solid>().Where(s => s.Volume > 1e-9))
                        foreach (Face f in solid.Faces)
                        {
                            if (!(f is PlanarFace pf) || pf.FaceNormal.Z < 0.99) continue;
                            var loops = pf.GetEdgesAsCurveLoops()
                                .Select(cl => cl.SelectMany(c => c.Tessellate()).Select(p => src.ToHost.OfPoint(p))
                                    .Select(p => new[] { p.X * ChainFtMm, p.Y * ChainFtMm }).ToList())
                                .Where(l => l.Count >= 3)
                                .ToList();
                            if (loops.Count > 0) result.Add(loops);
                        }
                }
            }
            return result;
        }

        #endregion
    }
}
