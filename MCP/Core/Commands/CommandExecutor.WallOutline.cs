using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;

// Revit 2025+ ElementId: int → long
#if REVIT2025_OR_GREATER
using IdType = System.Int64;
#else
using IdType = System.Int32;
#endif

namespace RevitMCP.Core
{
    /// <summary>
    /// create_wall_outline_area（繞牆面積）：在建地平面圖（Area Plan）沿整層外牆畫出區域邊界線外框，
    /// 並可放置 Area 與標籤。這是 create_floor_area_formula 的前置步驟：使用者拿到外框後，
    /// 自己用區域邊界線切成矩形與三角形，再跑計算式。方法見 domain/permit-floor-area-formula.md。
    ///
    /// 「哪些牆是外牆」不用射線猜，用 Revit 自己的封閉判定來決定（全部在一個回滾的交易裡做）：
    ///   1. 刪掉房間分隔線、把柱改成非房間邊界——它們會把外框切出凹口或切開空間。
    ///   2. 在使用者點的位置放一個暫時 Room，取它的外環。
    ///   3. 對外環上每一道牆，在牆的另一側放探測 Room：探測 Room 有面積 = 另一側是封閉空間 = 內牆，
    ///      把它改成非房間邊界；沒有面積 = 另一側是室外 = 外牆。
    ///   4. 重複到外環上沒有新的內牆為止，這時暫時 Room 的外環就是整層外框。
    ///   5. 回滾，模型完全不變；之後（dryRun=false 時）才在另一個交易裡畫線、放 Area。
    ///
    /// 只能在 Area Plan 作業：樓板平面圖的 Room 一定被內牆切開，做不出整層外框（使用者決定直接報錯）。
    ///
    /// 參數解析、環方向、探測點位置、逐邊外推（牆心 → 外牆面）是 internal static 純函式，
    /// 由 tests/RevitMCP.Tests.WallOutline 覆蓋；暫時 Room 與寫入只能在 Revit 內手動驗證。
    /// </summary>
    public partial class CommandExecutor
    {
        /// <summary>探測點落在牆外側面再往外多少 mm（避開飾面層與相鄰構件）。</summary>
        private const double OutlineProbeClearanceMm = 150.0;

        /// <summary>探測回合上限：每回合只會「剝掉」一層內牆，一般建物幾回合就收斂。</summary>
        private const int OutlineMaxProbeRounds = 30;

        /// <summary>牆段短於此長度只在中點探測一次，否則在 1/4、1/2、3/4 探測三次。</summary>
        private const double OutlineThreeStationMinLengthMm = 900.0;

        #region 純函式（tests/RevitMCP.Tests.WallOutline）

        /// <summary>boundaryLocation：center（預設）／core／exterior。finish 是房間那一側，不是外框，刻意不收。</summary>
        internal static string ResolveOutlineLocation(JToken? token)
        {
            if (token == null || token.Type == JTokenType.Null) return "center";
            string value = token.ToString().Trim().ToLowerInvariant();
            switch (value)
            {
                case "center":
                case "core":
                case "exterior":
                    return value;
                default:
                    throw new ArgumentException($"boundaryLocation 只接受 center（牆心）／core（結構層中心）／exterior（外牆面），收到 \"{token}\"。");
            }
        }

        /// <summary>多邊形頂點順序是否為逆時針（shoelace 有號面積 &gt; 0）。</summary>
        internal static bool IsCounterClockwise(List<double[]> points)
        {
            double twiceArea = 0;
            for (int i = 0; i < points.Count; i++)
            {
                var a = points[i];
                var b = points[(i + 1) % points.Count];
                twiceArea += a[0] * b[1] - b[0] * a[1];
            }
            return twiceArea > 0;
        }

        /// <summary>
        /// 邊 a→b 的「環外側」探測點。逆時針環的外側在行進方向右邊，順時針在左邊。
        /// stations 個點平均分布在邊上（不含端點），各自沿外法線推 offsetMm。
        /// </summary>
        internal static List<double[]> ProbePointsBeyondEdge(double[] a, double[] b, bool loopIsCounterClockwise, double offsetMm, int stations)
        {
            double dx = b[0] - a[0];
            double dy = b[1] - a[1];
            double len = Math.Sqrt(dx * dx + dy * dy);
            var result = new List<double[]>();
            if (len < 1e-9 || stations < 1) return result;

            double nx = loopIsCounterClockwise ? dy / len : -dy / len;
            double ny = loopIsCounterClockwise ? -dx / len : dx / len;

            for (int k = 1; k <= stations; k++)
            {
                double t = k / (double)(stations + 1);
                result.Add(new[] { a[0] + dx * t + nx * offsetMm, a[1] + dy * t + ny * offsetMm });
            }
            return result;
        }

        /// <summary>
        /// 逐邊往環外推：第 i 條邊（v[i]→v[i+1]）推 edgeOffsetsMm[i]。相鄰兩邊的推移線求交點當新頂點；
        /// 兩邊平行（同一直線上的兩道牆厚度不同）時插入垂直的段差，兩個點都保留。
        /// 結果可能含共線點，交給 SimplifyPolygon 收掉。
        /// </summary>
        internal static List<double[]> OffsetPolygonOutward(List<double[]> vertices, List<double> edgeOffsetsMm)
        {
            if (vertices == null || vertices.Count < 3)
                throw new ArgumentException("外推需要至少 3 個頂點。");
            if (edgeOffsetsMm == null || edgeOffsetsMm.Count != vertices.Count)
                throw new ArgumentException($"每條邊都要一個外推距離：{vertices.Count} 條邊，收到 {edgeOffsetsMm?.Count ?? 0} 個。");

            int n = vertices.Count;
            bool ccw = IsCounterClockwise(vertices);

            // 每條邊推移後的起點與單位方向
            var starts = new double[n][];
            var ends = new double[n][];
            var dirs = new double[n][];
            for (int i = 0; i < n; i++)
            {
                var a = vertices[i];
                var b = vertices[(i + 1) % n];
                double dx = b[0] - a[0], dy = b[1] - a[1];
                double len = Math.Sqrt(dx * dx + dy * dy);
                if (len < 1e-9)
                    throw new ArgumentException($"第 {i} 條邊長度為 0，請先移除重複頂點。");
                double ux = dx / len, uy = dy / len;
                double nx = ccw ? uy : -uy;
                double ny = ccw ? -ux : ux;
                double d = edgeOffsetsMm[i];
                starts[i] = new[] { a[0] + nx * d, a[1] + ny * d };
                ends[i] = new[] { b[0] + nx * d, b[1] + ny * d };
                dirs[i] = new[] { ux, uy };
            }

            var result = new List<double[]>();
            for (int i = 0; i < n; i++)
            {
                int prev = (i - 1 + n) % n;
                double[] p1 = ends[prev], d1 = dirs[prev];
                double[] p2 = starts[i], d2 = dirs[i];
                double cross = d1[0] * d2[1] - d1[1] * d2[0];

                if (Math.Abs(cross) < 1e-9)
                {
                    result.Add(p1);
                    if (Math.Abs(p1[0] - p2[0]) > 1e-6 || Math.Abs(p1[1] - p2[1]) > 1e-6)
                        result.Add(p2);
                    continue;
                }

                double qx = p2[0] - p1[0], qy = p2[1] - p1[1];
                double t = (qx * d2[1] - qy * d2[0]) / cross;
                result.Add(new[] { p1[0] + d1[0] * t, p1[1] + d1[1] * t });
            }
            return result;
        }

        /// <summary>
        /// 複合結構的核心中心距外牆面多遠（mm）。layerWidths 依 Revit 慣例由外到內排列，
        /// firstCore..lastCore 是核心層的索引（含兩端）。
        /// </summary>
        internal static double CoreCenterFromExteriorFaceMm(IList<double> layerWidthsMm, int firstCore, int lastCore)
        {
            if (layerWidthsMm == null || layerWidthsMm.Count == 0)
                throw new ArgumentException("沒有任何層。");
            if (firstCore < 0 || lastCore >= layerWidthsMm.Count || firstCore > lastCore)
                throw new ArgumentException($"核心層索引 {firstCore}..{lastCore} 超出 0..{layerWidthsMm.Count - 1}。");

            double beforeCore = 0;
            for (int i = 0; i < firstCore; i++) beforeCore += layerWidthsMm[i];
            double core = 0;
            for (int i = firstCore; i <= lastCore; i++) core += layerWidthsMm[i];
            return beforeCore + core / 2.0;
        }

        /// <summary>
        /// 一條外框邊要沿「環外法線」移多少 mm，才會落在要求的取線位置上。
        /// 所有距離都從牆自己的中心面量起，正值＝往環外：
        ///   boundaryFromCenterOutMm：Revit 回傳的房間邊界實際落在哪
        ///     （防禦性：實測 TEST.rvt 2026-12-04 的 Center 邊界就在牆心，此值為 0；不假設每個模型都如此）；
        ///   coreCenterFromCenterOutMm：核心中心在哪（全核心的牆為 0）。
        /// center → 0、core → 核心中心、exterior → 半牆厚；回傳「目標 − 現況」。
        /// </summary>
        internal static double OutlineEdgeShiftMm(string location, double boundaryFromCenterOutMm, double widthMm, double coreCenterFromCenterOutMm)
        {
            double target;
            switch (location)
            {
                case "center": target = 0; break;
                case "core": target = coreCenterFromCenterOutMm; break;
                case "exterior": target = widthMm / 2.0; break;
                default: throw new ArgumentException($"未知的取線位置 \"{location}\"。");
            }
            return target - boundaryFromCenterOutMm;
        }

        #endregion

        #region 指令

        private static bool OptionalBool(JToken? token, bool fallback) =>
            token != null && token.Type == JTokenType.Boolean ? token.Value<bool>() : fallback;

        private sealed class OutlineSegment
        {
            public Curve Curve = null!;
            public ElementId WallId = ElementId.InvalidElementId;
            public double WidthMm;
            /// <summary>邊界線離牆中心面多遠，往環外為正（mm）。只有 Measured 為 true 時有意義。</summary>
            public double BoundaryFromCenterOutMm;
            /// <summary>核心中心離牆中心面多遠，往環外為正（mm）。</summary>
            public double CoreCenterFromCenterOutMm;
            /// <summary>是否量到了牆的內外側面（直線牆、平面側面）。量不到就不校正。</summary>
            public bool Measured;
        }

        private sealed class OutlineTrace
        {
            public List<OutlineSegment> Segments = new List<OutlineSegment>();
            public double RoomAreaM2;
            public int InnerLoopCount;
            public int ProbeRounds;
            public bool HitRoundLimit;
            public HashSet<ElementId> InteriorWalls = new HashSet<ElementId>();
            public HashSet<ElementId> ExteriorWalls = new HashSet<ElementId>();
            public int RemovedSeparationLines;
            public int ColumnsMadeNonBounding;
            public int LinkedSegments;
        }

        private object CreateWallOutlineArea(JObject parameters)
        {
            UIDocument uiDoc = _uiApp.ActiveUIDocument ?? throw new InvalidOperationException("沒有開啟中的 Revit 文件。");
            Document doc = uiDoc.Document;

            View view;
            JToken? viewIdToken = parameters?["viewId"];
            if (viewIdToken != null && viewIdToken.Type == JTokenType.Integer)
                view = doc.GetElement(viewIdToken.Value<IdType>().ToElementId()) as View
                       ?? throw new ArgumentException($"找不到視圖 {viewIdToken}。");
            else
                view = uiDoc.ActiveView ?? throw new InvalidOperationException("沒有作用中的視圖。");

            if (!(view is ViewPlan areaPlan) || view.ViewType != ViewType.AreaPlan)
            {
                if (view.ViewType == ViewType.FloorPlan || view.ViewType == ViewType.CeilingPlan || view.ViewType == ViewType.EngineeringPlan)
                    throw new InvalidOperationException(
                        $"繞牆面積只能在建地平面圖（Area Plan）作業，目前是「{view.Name}」（{view.ViewType}）。" +
                        "樓板平面圖的 Room 一定會被內牆切開，做不出整層外框。請切到同一樓層的建地平面圖（沒有的話先在 Revit 建立面積平面），再呼叫一次。");
                throw new InvalidOperationException($"繞牆面積只能在建地平面圖（Area Plan）作業，目前視圖類型是 {view.ViewType}。");
            }

            Level level = areaPlan.GenLevel ?? throw new InvalidOperationException($"建地平面圖「{view.Name}」沒有所屬樓層。");

            JToken? xToken = parameters?["x"];
            JToken? yToken = parameters?["y"];
            if (parameters == null || xToken == null || yToken == null)
                throw new ArgumentException("需要 x、y（mm）：建物內任一點，通常先用 pick_points 請使用者點一下。");
            double seedXmm = xToken.Value<double>();
            double seedYmm = yToken.Value<double>();

            string location = ResolveOutlineLocation(parameters["boundaryLocation"]);
            bool dryRun = OptionalBool(parameters["dryRun"], true);
            bool placeArea = OptionalBool(parameters["placeArea"], true);
            bool tagArea = OptionalBool(parameters["tagArea"], true);

            var warnings = new List<string>();

            OutlineTrace trace = TraceWallOutline(doc, level, seedXmm, seedYmm);

            if (trace.HitRoundLimit)
                warnings.Add($"探測達到 {OutlineMaxProbeRounds} 回合上限仍有新的內牆，外框可能還包含內牆，請檢查。");
            if (trace.InnerLoopCount > 0)
                warnings.Add($"外框內有 {trace.InnerLoopCount} 個內環（中庭、天井或未封閉的牆圍空間），本工具只畫外環，內環請自行處理。");
            if (trace.LinkedSegments > 0)
                warnings.Add($"外框有 {trace.LinkedSegments} 段來自連結模型的牆，沒有探測內外，視為外牆。");

            // --- 組外框幾何（mm） ---
            // 不直接信任 Revit 房間邊界的位置：每條邊都依牆的實際內外側面量出與牆中心面的距離，
            // 再移到要求的取線位置、求相鄰邊交點。core / exterior 本來就需要這一步；center 時通常移 0。
            bool allLines = trace.Segments.All(s => s.Curve is Line);
            List<double[]>? vertices = null;
            var edgeShifts = new List<double>();
            if (allLines)
            {
                var raw = trace.Segments.Select(s => new[] { s.Curve.GetEndPoint(0).X * FeetToMm, s.Curve.GetEndPoint(0).Y * FeetToMm }).ToList();
                edgeShifts = trace.Segments
                    .Select(s => s.Measured ? OutlineEdgeShiftMm(location, s.BoundaryFromCenterOutMm, s.WidthMm, s.CoreCenterFromCenterOutMm) : 0.0)
                    .ToList();
                int unmeasuredWalls = trace.Segments.Count(s => s.WallId != ElementId.InvalidElementId && !s.Measured);
                if (unmeasuredWalls > 0)
                    warnings.Add($"有 {unmeasuredWalls} 段牆量不到內外側面（非平面牆面），沿用 Revit 房間邊界位置、沒有依取線位置校正，請核對。");
                if (edgeShifts.Any(d => Math.Abs(d) > 1e-6))
                    raw = OffsetPolygonOutward(raw, edgeShifts);
                vertices = SimplifyPolygon(raw, 1.0, 1.0);
            }
            else if (location == "exterior")
            {
                throw new InvalidOperationException("外框含弧形牆，exterior（外牆面）模式只支援直線牆。請改用 boundaryLocation=center 或 core。");
            }
            else
            {
                warnings.Add("外框含弧形牆：邊界線照 Revit 房間邊界原曲線畫，沒有依牆的定位線校正，也不合併共線段。請核對位置。");
            }

            double areaM2 = vertices != null ? Math.Abs(PolygonAreaM2(vertices)) : trace.RoomAreaM2;
            double perimeterM = vertices != null
                ? vertices.Select((p, i) => Distance(p, vertices[(i + 1) % vertices.Count])).Sum() / 1000.0
                : trace.Segments.Sum(s => s.Curve.Length) * FeetToMm / 1000.0;

            int existingBoundaryLines = new FilteredElementCollector(doc, view.Id)
                .OfCategory(BuiltInCategory.OST_AreaSchemeLines)
                .WhereElementIsNotElementType()
                .GetElementCount();
            if (existingBoundaryLines > 0)
                warnings.Add($"此建地平面圖已有 {existingBoundaryLines} 條區域邊界線；若外框與既有線重疊，Revit 會出現重複線警告。");

            var createdLineIds = new List<long>();
            long? areaId = null, tagId = null;
            double? placedAreaM2 = null;

            if (!dryRun)
            {
                using (Transaction trans = TransactionHelper.Begin(doc, "繞牆面積"))
                {
                    trans.Start();
                    try
                    {
                        SketchPlane sketch = areaPlan.SketchPlane
                            ?? SketchPlane.Create(doc, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, new XYZ(0, 0, level.Elevation)));
                        double z = sketch.GetPlane().Origin.Z;

                        foreach (Curve c in BuildOutlineCurves(trace, vertices, z))
                            createdLineIds.Add(doc.Create.NewAreaBoundaryLine(sketch, c, areaPlan).Id.GetIdValue());

                        if (placeArea)
                        {
                            doc.Regenerate();
                            UV seedUv = new UV(seedXmm / FeetToMm, seedYmm / FeetToMm);
                            Area area = doc.Create.NewArea(areaPlan, seedUv);
                            areaId = area.Id.GetIdValue();
                            if (tagArea)
                                tagId = doc.Create.NewAreaTag(areaPlan, area, seedUv)?.Id.GetIdValue();
                            doc.Regenerate();
                            placedAreaM2 = Math.Round(area.Area * 0.09290304, 4);
                        }

                        TransactionHelper.CommitOrThrow(trans);
                    }
                    catch (Exception ex)
                    {
                        if (trans.GetStatus() == TransactionStatus.Started)
                            trans.RollBack();
                        throw new Exception($"繞牆面積寫入失敗，已回滾：{ex.Message}", ex);
                    }
                }

                if (placedAreaM2.HasValue && placedAreaM2.Value <= 0)
                    warnings.Add("Area 已放置但面積為 0（未封閉）。可能是既有區域邊界線干擾，請檢查此視圖。");
                else if (placedAreaM2.HasValue && Math.Abs(placedAreaM2.Value - areaM2) > 0.05)
                    warnings.Add($"放置的 Area 面積 {placedAreaM2.Value:0.####} m² 與外框計算面積 {areaM2:0.####} m² 不同，可能有既有區域邊界線把它切開。");
            }

            return new
            {
                DryRun = dryRun,
                View = new { Id = view.Id.GetIdValue(), Name = view.Name, Level = level.Name },
                Seed = new { X = seedXmm, Y = seedYmm },
                BoundaryLocation = location,
                OutlineAreaM2 = Math.Round(areaM2, 4),
                OutlinePerimeterM = Math.Round(perimeterM, 3),
                VertexCount = vertices?.Count,
                EdgeShiftsMm = edgeShifts.Select(d => Math.Round(d, 1)).ToList(),
                Vertices = vertices?.Select(p => new { X = Math.Round(p[0], 2), Y = Math.Round(p[1], 2) }).ToList(),
                ExteriorWallIds = trace.ExteriorWalls.Select(id => id.GetIdValue()).OrderBy(v => v).ToList(),
                InteriorWallCount = trace.InteriorWalls.Count,
                ProbeRounds = trace.ProbeRounds,
                IgnoredInnerLoops = trace.InnerLoopCount,
                TemporarilyIgnored = new
                {
                    RoomSeparationLines = trace.RemovedSeparationLines,
                    RoomBoundingColumns = trace.ColumnsMadeNonBounding,
                    Note = "只在回滾的探測交易內暫時忽略，模型沒有被改動。",
                },
                ExistingAreaBoundaryLines = existingBoundaryLines,
                Created = dryRun ? null : new
                {
                    AreaBoundaryLineIds = createdLineIds,
                    AreaId = areaId,
                    AreaTagId = tagId,
                    AreaM2 = placedAreaM2,
                },
                Warnings = warnings,
                Next = dryRun
                    ? "確認 OutlineAreaM2、VertexCount 與 ExteriorWallIds 後，以 dryRun=false 寫入。"
                    : "用「建築 → 區域邊界 → 線」把外框切成矩形與三角形、每塊放 Area，再跑 create_floor_area_formula。",
            };
        }

        /// <summary>
        /// 在一個一定回滾的交易裡找出整層外框。見類別註解的 1–5 步。
        /// </summary>
        private static OutlineTrace TraceWallOutline(Document doc, Level level, double seedXmm, double seedYmm)
        {
            var trace = new OutlineTrace();

            using (Transaction t = TransactionHelper.Begin(doc, "繞牆面積：探測外牆（回滾）"))
            {
                t.Start();
                try
                {
                    // 1. 房間分隔線與柱：暫時不參與房間邊界
                    var separationLines = new FilteredElementCollector(doc)
                        .OfCategory(BuiltInCategory.OST_RoomSeparationLines)
                        .WhereElementIsNotElementType()
                        .ToElementIds();
                    if (separationLines.Count > 0)
                    {
                        doc.Delete(separationLines);
                        trace.RemovedSeparationLines = separationLines.Count;
                    }

                    var columnFilter = new ElementMulticategoryFilter(new List<BuiltInCategory> { BuiltInCategory.OST_Columns, BuiltInCategory.OST_StructuralColumns });
                    foreach (Element column in new FilteredElementCollector(doc).WherePasses(columnFilter).WhereElementIsNotElementType())
                        if (TrySetRoomBounding(column, false)) trace.ColumnsMadeNonBounding++;

                    doc.Regenerate();

                    // 2. 種子 Room
                    Room seed = doc.Create.NewRoom(level, new UV(seedXmm / FeetToMm, seedYmm / FeetToMm));
                    doc.Regenerate();
                    if (seed == null || seed.Area <= 1e-6)
                        throw new InvalidOperationException(
                            $"點 ({seedXmm:0.##}, {seedYmm:0.##}) 不在「{level.Name}」由牆圍成的封閉空間內。請在建物室內點一下（pick_points），並確認外牆是封閉的。");

                    var boundaryOptions = new SpatialElementBoundaryOptions { SpatialElementBoundaryLocation = SpatialElementBoundaryLocation.Center };

                    // 3–4. 逐回合剝掉外環上的內牆
                    while (true)
                    {
                        trace.ProbeRounds++;
                        var loop = OuterLoop(seed, boundaryOptions, out _);

                        var loopPoints = loop.Select(s => new[] { s.GetCurve().GetEndPoint(0).X * FeetToMm, s.GetCurve().GetEndPoint(0).Y * FeetToMm }).ToList();
                        bool ccw = IsCounterClockwise(loopPoints);

                        var probes = new List<(ElementId wallId, List<Room> rooms)>();
                        foreach (BoundarySegment segment in loop)
                        {
                            Wall? wall = doc.GetElement(segment.ElementId) as Wall;
                            if (wall == null) continue;
                            if (trace.InteriorWalls.Contains(wall.Id) || trace.ExteriorWalls.Contains(wall.Id)) continue;
                            if (probes.Any(p => p.wallId == wall.Id)) continue;

                            Curve c = segment.GetCurve();
                            double[] a = { c.GetEndPoint(0).X * FeetToMm, c.GetEndPoint(0).Y * FeetToMm };
                            double[] b = { c.GetEndPoint(1).X * FeetToMm, c.GetEndPoint(1).Y * FeetToMm };
                            double lengthMm = c.Length * FeetToMm;
                            int stations = lengthMm >= OutlineThreeStationMinLengthMm ? 3 : 1;
                            // 不假設邊界一定在牆心：推一整個牆厚再加餘裕，邊界落在任一側面都保證出得了牆
                            double offset = wall.Width * FeetToMm + OutlineProbeClearanceMm;

                            var rooms = ProbePointsBeyondEdge(a, b, ccw, offset, stations)
                                .Select(p => doc.Create.NewRoom(level, new UV(p[0] / FeetToMm, p[1] / FeetToMm)))
                                .Where(r => r != null)
                                .ToList();
                            probes.Add((wall.Id, rooms));
                        }

                        if (probes.Count == 0) break;

                        doc.Regenerate();

                        var newlyInterior = new List<ElementId>();
                        foreach (var (wallId, rooms) in probes)
                        {
                            if (rooms.Any(r => r.Area > 1e-6)) newlyInterior.Add(wallId);
                            else trace.ExteriorWalls.Add(wallId);
                        }

                        doc.Delete(probes.SelectMany(p => p.rooms).Select(r => r.Id).ToList());

                        if (newlyInterior.Count == 0) break;

                        foreach (ElementId id in newlyInterior)
                        {
                            trace.InteriorWalls.Add(id);
                            TrySetRoomBounding(doc.GetElement(id), false);
                        }
                        doc.Regenerate();

                        if (trace.ProbeRounds >= OutlineMaxProbeRounds)
                        {
                            trace.HitRoundLimit = true;
                            break;
                        }
                    }

                    // 5. 讀最終外環。只取「邊的走向」，位置由 MeasureAgainstWall 依牆的兩側面量出
                    //    與牆中心面的距離，回滾後再逐邊移到要求的取線位置（不靠 CoreCenter 等邊界選項）。
                    var finalLoop = OuterLoop(seed, boundaryOptions, out int loopCount);
                    trace.InnerLoopCount = Math.Max(0, loopCount - 1);
                    trace.RoomAreaM2 = seed.Area * 0.09290304;

                    var finalPoints = finalLoop.Select(s => new[] { s.GetCurve().GetEndPoint(0).X * FeetToMm, s.GetCurve().GetEndPoint(0).Y * FeetToMm }).ToList();
                    bool finalCcw = IsCounterClockwise(finalPoints);

                    foreach (BoundarySegment segment in finalLoop)
                    {
                        var item = new OutlineSegment { Curve = segment.GetCurve() };
                        if (segment.LinkElementId != null && segment.LinkElementId != ElementId.InvalidElementId)
                            trace.LinkedSegments++;
                        if (doc.GetElement(segment.ElementId) is Wall w)
                        {
                            item.WallId = w.Id;
                            item.WidthMm = w.Width * FeetToMm;
                            MeasureAgainstWall(item, w, finalCcw);
                        }
                        trace.Segments.Add(item);
                    }
                }
                finally
                {
                    if (t.GetStatus() == TransactionStatus.Started)
                        t.RollBack();
                }
            }

            if (trace.Segments.Count < 3)
                throw new InvalidOperationException("找到的外框不足 3 段，無法形成封閉外框。");
            return trace;
        }

        /// <summary>
        /// 量這條邊界邊相對於牆中心面的位置，以及核心中心的位置（都以「往環外」為正，mm）。
        /// 牆中心面取內外兩個側面的中間，不靠定位線參數推算，所以任何定位線設定都適用。
        /// 只處理直線邊與平面側面；量不到時 Measured 保持 false，呼叫端不校正並發出警告。
        /// </summary>
        private static void MeasureAgainstWall(OutlineSegment item, Wall wall, bool loopIsCounterClockwise)
        {
            if (!(item.Curve is Line line)) return;

            PlanarFace? exteriorFace = SidePlanarFace(wall, ShellLayerType.Exterior);
            PlanarFace? interiorFace = SidePlanarFace(wall, ShellLayerType.Interior);
            if (exteriorFace == null || interiorFace == null) return;

            XYZ a = line.GetEndPoint(0), b = line.GetEndPoint(1);
            XYZ mid = (a + b) / 2.0;
            double dx = b.X - a.X, dy = b.Y - a.Y;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-9) return;
            XYZ outward = loopIsCounterClockwise ? new XYZ(dy / len, -dx / len, 0) : new XYZ(-dy / len, dx / len, 0);

            XYZ onExterior = ProjectOntoPlane(mid, exteriorFace);
            XYZ onInterior = ProjectOntoPlane(mid, interiorFace);
            XYZ center = (onExterior + onInterior) / 2.0;
            XYZ delta = mid - center;
            item.BoundaryFromCenterOutMm = (delta.X * outward.X + delta.Y * outward.Y) * FeetToMm;

            // 核心中心：複合結構由外到內排列，算出距外牆面多遠，再換成「距中心、往牆外側為正」，
            // 最後依牆外側面法線與環外法線同向或反向轉成「往環外為正」。
            double coreFromCenterTowardWallExterior = 0;
            CompoundStructure? cs = wall.WallType?.GetCompoundStructure();
            if (cs != null && cs.LayerCount > 0 && cs.GetFirstCoreLayerIndex() >= 0)
            {
                var widths = cs.GetLayers().Select(l => l.Width * FeetToMm).ToList();
                double coreFromExteriorFace = CoreCenterFromExteriorFaceMm(widths, cs.GetFirstCoreLayerIndex(), cs.GetLastCoreLayerIndex());
                coreFromCenterTowardWallExterior = widths.Sum() / 2.0 - coreFromExteriorFace;
            }
            XYZ n = exteriorFace.FaceNormal;
            double wallExteriorFacesOut = Math.Sign(n.X * outward.X + n.Y * outward.Y);
            item.CoreCenterFromCenterOutMm = coreFromCenterTowardWallExterior * (wallExteriorFacesOut == 0 ? 1 : wallExteriorFacesOut);

            item.Measured = true;
        }

        private static PlanarFace? SidePlanarFace(Wall wall, ShellLayerType side)
        {
            try
            {
                foreach (Reference r in HostObjectUtils.GetSideFaces(wall, side))
                    if (wall.GetGeometryObjectFromReference(r) is PlanarFace face)
                        return face;
            }
            catch (Autodesk.Revit.Exceptions.ArgumentException)
            {
                // 疊層牆、帷幕牆等沒有單一側面：視為量不到
            }
            return null;
        }

        private static XYZ ProjectOntoPlane(XYZ point, PlanarFace face)
        {
            XYZ n = face.FaceNormal;
            double d = (point - face.Origin).DotProduct(n);
            return point - n * d;
        }

        /// <summary>取空間元素面積最大的邊界環當外環（loops[0] 不保證是外環，見 SelectOuterLoopIndex）。</summary>
        private static IList<BoundarySegment> OuterLoop(SpatialElement spatial, SpatialElementBoundaryOptions options, out int loopCount)
        {
            var loops = spatial.GetBoundarySegments(options);
            loopCount = loops?.Count ?? 0;
            if (loops == null || loops.Count == 0)
                throw new InvalidOperationException("暫時 Room 取不到邊界。");

            var pointSets = loops
                .Select(l => l.Select(s => new[] { s.GetCurve().GetEndPoint(0).X * FeetToMm, s.GetCurve().GetEndPoint(0).Y * FeetToMm }).ToList())
                .ToList();
            return loops[SelectOuterLoopIndex(pointSets)];
        }

        /// <summary>外框幾何 → 落在草圖平面高程 z 的曲線。全直線時用化簡後的頂點，否則照原曲線平移。</summary>
        private static List<Curve> BuildOutlineCurves(OutlineTrace trace, List<double[]>? vertices, double z)
        {
            var curves = new List<Curve>();
            if (vertices != null)
            {
                for (int i = 0; i < vertices.Count; i++)
                {
                    var a = vertices[i];
                    var b = vertices[(i + 1) % vertices.Count];
                    curves.Add(Line.CreateBound(new XYZ(a[0] / FeetToMm, a[1] / FeetToMm, z), new XYZ(b[0] / FeetToMm, b[1] / FeetToMm, z)));
                }
                return curves;
            }

            foreach (var s in trace.Segments)
            {
                double dz = z - s.Curve.GetEndPoint(0).Z;
                curves.Add(Math.Abs(dz) < 1e-9 ? s.Curve : s.Curve.CreateTransformed(Transform.CreateTranslation(new XYZ(0, 0, dz))));
            }
            return curves;
        }

        /// <summary>設定「房間邊界」參數（牆與柱都用 WALL_ATTR_ROOM_BOUNDING）。沒有或唯讀就回 false。</summary>
        private static bool TrySetRoomBounding(Element? element, bool value)
        {
            Parameter? p = element?.get_Parameter(BuiltInParameter.WALL_ATTR_ROOM_BOUNDING);
            if (p == null || p.IsReadOnly) return false;
            if (p.AsInteger() == (value ? 1 : 0)) return false;
            return p.Set(value ? 1 : 0);
        }

        #endregion
    }
}
