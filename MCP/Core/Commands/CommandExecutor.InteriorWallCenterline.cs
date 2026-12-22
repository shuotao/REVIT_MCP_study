using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Newtonsoft.Json.Linq;

#nullable disable

#if REVIT2025_OR_GREATER
using IdType = System.Int64;
#else
using IdType = System.Int32;
#endif

namespace RevitMCP.Core
{
    /// <summary>
    /// 室裝審查 A2 面積計算：視圖牆心線 → 封閉面（domain/interior-review-drawings.md §1b）。
    ///   get_view_wall_centerline_faces（唯讀）：取平面視圖剖切到的牆心線（＋房間分隔線、Agent 補線），
    ///   組成封閉面並以 Room 位置點對應，回傳面 ID、面積、相鄰面、建議的申請範圍組合。
    ///   create_area_calculation_drafting_view source=wallCenterline：依 Agent 指定的 areaGroups（面 ID 組）
    ///   聯集成封閉聚合線後分割計算；整個視圖的牆心線為單線底圖，非申請範圍面加斜線。
    /// </summary>
    public partial class CommandExecutor
    {
        private class IrWcRoom
        {
            public Room Room; public double X, Y; public bool Application; public int FaceId; public double CenterAreaM2;
        }

        private class IrViewGraph
        {
            public View View;
            public string LevelName;
            public IrCenterlineGraph.Graph G;
            public List<IrWcRoom> Rooms = new List<IrWcRoom>();
            public int WallCount, SeparationCount, AddedCount, ColumnCount;
            public List<object> ExcludedWalls = new List<object>();
            public List<object> ThinWalls = new List<object>();
            public List<object> NonRoomBoundingWalls = new List<object>();
            public List<object> LowWalls = new List<object>();
            public List<string> Warnings = new List<string>();
            public double ExtendTolM;
        }

        private object GetViewWallCenterlineFaces(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var vg = IrBuildViewGraph(doc, parameters);
            bool includeGeometry = parameters["includeGeometry"]?.Value<bool>() ?? false;
            var g = vg.G;

            var faces = new List<object>();
            foreach (var f in g.Faces)
            {
                var rooms = vg.Rooms.Where(r => r.FaceId == f.FaceId).ToList();
                double area = g.FaceArea(f);
                var neighbors = IrFaceNeighbors(g, f);
                var walls = f.HalfEdges.SelectMany(h => g.Segs[g.Hes[h].Seg].Sources).Where(s => s > 0).Distinct().ToList();
                faces.Add(new
                {
                    FaceId = f.FaceId,
                    AreaM2 = Math.Round(area, 4),
                    Centroid = new[] { Math.Round(f.Cx, 3), Math.Round(f.Cy, 3) },
                    Rooms = rooms.Select(r => new { RoomId = r.Room.Id.GetIdValue(), Room = GetRoomNumberName(r.Room), Application = r.Application }).ToList(),
                    Status = rooms.Count == 0 ? "NoRoom" : rooms.All(r => r.Application) ? "Application" : rooms.Any(r => r.Application) ? "Mixed" : "NonApplication",
                    Sliver = area < 0.5 || IrIsNarrow(f),
                    Neighbors = neighbors,
                    HoleCount = g.Cycles.Count(c => c.Container == g.Cycles.IndexOf(f)),
                    WallIds = walls,
                    Outline = includeGeometry ? IrFaceOutline(g, f) : null
                });
            }

            var appFaces = vg.Rooms.Where(r => r.Application && r.FaceId > 0).Select(r => r.FaceId).Distinct().ToList();
            var mixed = vg.Rooms.Where(r => r.FaceId > 0).GroupBy(r => r.FaceId).Where(x => x.Any(r => r.Application) && x.Any(r => !r.Application)).Select(x => x.Key).ToList();
            var groups = IrContiguousGroups(g, appFaces.Except(mixed).ToList());

            return new
            {
                ViewId = vg.View.Id.GetIdValue(),
                ViewName = vg.View.Name,
                Level = vg.LevelName,
                WallCount = vg.WallCount,
                RoomSeparationLineCount = vg.SeparationCount,
                ColumnCount = vg.ColumnCount,
                AddedLineCount = vg.AddedCount,
                ExtendToleranceM = vg.ExtendTolM,
                SegmentCount = g.Segs.Count,
                DanglingSegmentCount = g.Segs.Count(s => s.Dangling),
                FaceCount = faces.Count,
                Faces = faces,
                Rooms = vg.Rooms.Select(r => new
                {
                    RoomId = r.Room.Id.GetIdValue(),
                    Room = GetRoomNumberName(r.Room),
                    Application = r.Application,
                    Point = new[] { Math.Round(r.X, 3), Math.Round(r.Y, 3) },
                    FaceId = r.FaceId > 0 ? (int?)r.FaceId : null,
                    FaceAreaM2 = r.FaceId > 0 ? (double?)Math.Round(g.FaceArea(g.Face(r.FaceId)), 4) : null,
                    RoomCenterAreaM2 = Math.Round(r.CenterAreaM2, 4),
                    Note = r.FaceId <= 0 ? "Room 位置點不在任何封閉面內（牆心線未封閉，需補線或改 Room 位置）"
                         : vg.Rooms.Count(o => o.FaceId == r.FaceId) > 1 ? "與其他 Room 同一封閉面（之間無牆，需判斷是否補線分隔）"
                         : Math.Abs(g.FaceArea(g.Face(r.FaceId)) - r.CenterAreaM2) >= 0.01 ? "封閉面面積與 Room 牆心面積不同（Room 邊界含柱/分隔線/未接合牆，請確認）" : null
                }).ToList(),
                SuggestedAreaGroups = groups,
                MixedFaceIds = mixed,
                UnmatchedApplicationRooms = vg.Rooms.Where(r => r.Application && r.FaceId <= 0).Select(r => GetRoomNumberName(r.Room)).ToList(),
                Extensions = g.Extensions,
                FreeEnds = g.FreeEnds.Select(p => new { Point = new[] { Math.Round(p[0], 3), Math.Round(p[1], 3) }, SourceId = (long)p[2] }).ToList(),
                ExcludedWalls = vg.ExcludedWalls,
                ThinWalls = vg.ThinWalls,
                NonRoomBoundingWalls = vg.NonRoomBoundingWalls,
                LowWalls = vg.LowWalls,
                Warnings = vg.Warnings.Concat(g.Warnings).ToList(),
                Note = "座標 m（模型座標）。SuggestedAreaGroups＝相鄰申請範圍面的組合（Agent 可調整後傳 areaGroups 給 create_area_calculation_drafting_view source=wallCenterline）。同參數（excludeTypeNames/excludeWallIds/additionalLines/extendToleranceM）重跑面 ID 不變。"
            };
        }

        // ------------------------------------------------------------------
        private IrViewGraph IrBuildViewGraph(Document doc, JObject parameters)
        {
            var vg = new IrViewGraph();
            IdType viewIdVal = parameters["viewId"]?.Value<IdType>() ?? 0;
            View view = viewIdVal != 0 ? doc.GetElement(viewIdVal.ToElementId()) as View : _uiApp.ActiveUIDocument.ActiveView;
            if (!(view is ViewPlan vp)) throw new Exception("viewId 須為平面視圖（Floor Plan）");
            vg.View = view;
            vg.LevelName = vp.GenLevel?.Name;

            var excludeNames = new HashSet<string>(A2StrList(parameters["excludeTypeNames"]), StringComparer.Ordinal);
            string strip = parameters["typeNameStripRegex"]?.Value<string>() ?? A2_DEFAULT_STRIP;
            var excludeIds = new HashSet<IdType>(ReadIdList(parameters["excludeWallIds"]));
            bool includeSep = parameters["includeRoomSeparationLines"]?.Value<bool>() ?? false;
            bool cutOnly = parameters["cutPlaneOnly"]?.Value<bool>() ?? true;
            double thinM = parameters["thinWallMaxWidthM"]?.Value<double>() ?? 0.05;
            // 低於剖切面的矮牆（挑空女兒牆等）：底部在本樓層、高度 ≥ lowWallMinHeightM 且 Room Bounding 者也取牆心線
            bool includeLow = parameters["includeLowWalls"]?.Value<bool>() ?? true;
            double lowMinFt = (parameters["lowWallMinHeightM"]?.Value<double>() ?? 0.6) / 0.3048;

            ElementId viewPhase = view.get_Parameter(BuiltInParameter.VIEW_PHASE)?.AsElementId() ?? ElementId.InvalidElementId;
            double cutZ = double.NaN;
            try
            {
                var range = vp.GetViewRange();
                var lvl = doc.GetElement(range.GetLevelId(PlanViewPlane.CutPlane)) as Level ?? vp.GenLevel;
                if (lvl != null) cutZ = lvl.Elevation + range.GetOffset(PlanViewPlane.CutPlane);
            }
            catch { }

            var input = new List<IrCenterlineGraph.InEdge>();
            double maxHalf = 0;
            foreach (Wall w in new FilteredElementCollector(doc, view.Id).OfClass(typeof(Wall)).Cast<Wall>())
            {
                if (w.IsStackedWallMember) continue;
                IdType id = w.Id.GetIdValue();
                string typeName = w.WallType?.Name ?? "";
                // Type 名稱比對：原名或去掉 __WallCut/__WallCustom/__WallGray 後綴（typeNameStripRegex）
                if (excludeIds.Contains(id) || excludeNames.Contains(typeName) || excludeNames.Contains(A2NormalizeTypeName(typeName, strip)))
                {
                    vg.ExcludedWalls.Add(new { WallId = id, Type = typeName, Reason = excludeIds.Contains(id) ? "excludeWallIds" : "excludeTypeNames" });
                    continue;
                }
                if (viewPhase != ElementId.InvalidElementId)
                {
                    var st = w.GetPhaseStatus(viewPhase);
                    if (st == ElementOnPhaseStatus.Demolished || st == ElementOnPhaseStatus.Past || st == ElementOnPhaseStatus.Future || st == ElementOnPhaseStatus.None)
                        continue;
                }
                bool low = false;
                if (cutOnly && !double.IsNaN(cutZ))
                {
                    var bb = w.get_BoundingBox(null);
                    if (bb != null && bb.Min.Z > cutZ + 1e-6) continue;
                    if (bb != null && bb.Max.Z < cutZ - 1e-6)
                    {
                        var genLvl = vp.GenLevel;
                        if (!includeLow || genLvl == null || w.LevelId != genLvl.Id) continue;
                        if (bb.Max.Z - genLvl.Elevation < lowMinFt) continue;
                        low = true;
                    }
                }
                // 只取有 Room Bounding 的牆（含帷幕牆）
                if ((w.get_Parameter(BuiltInParameter.WALL_ATTR_ROOM_BOUNDING)?.AsInteger() ?? 1) == 0)
                {
                    if (!low) vg.NonRoomBoundingWalls.Add(new { WallId = id, Type = typeName, Curtain = w.WallType?.Kind == WallKind.Curtain });
                    continue;
                }
                if (low) vg.LowWalls.Add(new { WallId = id, Type = typeName });
                Curve loc = (w.Location as LocationCurve)?.Curve;
                if (loc == null) continue;
                double widthM = w.Width * 0.3048;
                Curve center = IrWallCenterCurve(w, loc, vg.Warnings);
                if (center == null) continue;
                if (widthM <= thinM)
                    vg.ThinWalls.Add(new { WallId = id, Type = typeName, WidthM = Math.Round(widthM, 3) });
                var e = IrToInEdge(center, id, "wall", widthM / 2);
                if (e == null) { vg.Warnings.Add($"牆 {id} 定位線非直線/圓弧，已略過。"); continue; }
                input.Add(e);
                maxHalf = Math.Max(maxHalf, widthM / 2);
                vg.WallCount++;
            }

            if (includeSep)
            {
                foreach (CurveElement ce in new FilteredElementCollector(doc, view.Id).OfCategory(BuiltInCategory.OST_RoomSeparationLines)
                             .WhereElementIsNotElementType().OfType<CurveElement>())
                {
                    IdType id = ce.Id.GetIdValue();
                    if (excludeIds.Contains(id)) continue;
                    var e = IrToInEdge(ce.GeometryCurve, id, "separation", 0);
                    if (e != null) { input.Add(e); vg.SeparationCount++; }
                }
            }

            if (parameters["additionalLines"] is JArray add)
            {
                // 補線座標常為四捨五入值：2mm 內對齊既有牆心/分隔線端點的 X、Y，避免產生微斜邊界與細縫
                var xs = new List<double>(); var ys = new List<double>();
                foreach (var e in input) { xs.Add(e.X0); xs.Add(e.X1); ys.Add(e.Y0); ys.Add(e.Y1); }
                Func<double, List<double>, double> snapTo = (v, list) =>
                {
                    double best = v, bd = 0.002;
                    foreach (var c in list) { double d = Math.Abs(c - v); if (d < bd) { bd = d; best = c; } }
                    return best;
                };
                foreach (var t in add)
                {
                    var a = t.Values<double>().ToList();
                    if (a.Count < 4) throw new Exception("additionalLines 每項須為 [x0,y0,x1,y1]（m）");
                    a[0] = snapTo(a[0], xs); a[2] = snapTo(a[2], xs); a[1] = snapTo(a[1], ys); a[3] = snapTo(a[3], ys);
                    input.Add(new IrCenterlineGraph.InEdge { X0 = a[0], Y0 = a[1], X1 = a[2], Y1 = a[3], Kind = "added" });
                    vg.AddedCount++;
                }
            }

            if (input.Count == 0) throw new Exception("視圖中找不到可用的牆心線");
            vg.ExtendTolM = parameters["extendToleranceM"]?.Value<double>() ?? Math.Round(Math.Max(0.3, maxHalf + 0.05), 3);

            // 柱（建築柱＋結構柱，剖切面高度）平面範圍：牆在柱處斷開時穿過柱接合
            var colBoxes = new List<double[]>();
            if (parameters["joinAtColumns"]?.Value<bool>() ?? true)
            {
                var colFilter = new ElementMulticategoryFilter(new List<BuiltInCategory> { BuiltInCategory.OST_Columns, BuiltInCategory.OST_StructuralColumns });
                foreach (Element c in new FilteredElementCollector(doc, view.Id).WherePasses(colFilter).WhereElementIsNotElementType())
                {
                    var bb = c.get_BoundingBox(null);
                    if (bb == null) continue;
                    if (cutOnly && !double.IsNaN(cutZ) && (bb.Min.Z > cutZ + 1e-6 || bb.Max.Z < cutZ - 1e-6)) continue;
                    colBoxes.Add(new[] { bb.Min.X * 0.3048, bb.Min.Y * 0.3048, bb.Max.X * 0.3048, bb.Max.Y * 0.3048 });
                }
            }
            vg.ColumnCount = colBoxes.Count;
            vg.G = IrCenterlineGraph.Build(input, vg.ExtendTolM, colBoxes);

            // Room（同視圖階段、已放置）
            foreach (Room r in new FilteredElementCollector(doc, view.Id).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType().Cast<Room>())
            {
                if (r.Area <= 0 || !(r.Location is LocationPoint lp)) continue;
                if (viewPhase != ElementId.InvalidElementId && r.get_Parameter(BuiltInParameter.ROOM_PHASE)?.AsElementId() is ElementId rp &&
                    rp != ElementId.InvalidElementId && rp != viewPhase) continue;
                var wr = new IrWcRoom { Room = r, X = lp.Point.X * 0.3048, Y = lp.Point.Y * 0.3048, Application = IrIsApplicationRoom(r) };
                var face = vg.G.FaceAt(wr.X, wr.Y);
                wr.FaceId = face?.FaceId ?? 0;
                try
                {
                    var loops = InteriorAreaDecomposer.FromCurveLoops(GetRoomLoops(r, SpatialElementBoundaryLocation.Center), null);
                    wr.CenterAreaM2 = Math.Abs(InteriorAreaDecomposer.SignedArea(loops));
                }
                catch { }
                vg.Rooms.Add(wr);
            }
            vg.Rooms = vg.Rooms.OrderBy(r => r.Room.Number, StringComparer.OrdinalIgnoreCase).ToList();
            return vg;
        }

        /// <summary>牆定位線 → 牆心線（定位線非牆中心時，兩側各試一次，以牆實體判斷哪側為中心）。</summary>
        private static Curve IrWallCenterCurve(Wall w, Curve loc, List<string> warnings)
        {
            int key = w.get_Parameter(BuiltInParameter.WALL_KEY_REF_PARAM)?.AsInteger() ?? 0;
            if (key == (int)WallLocationLine.WallCenterline) return loc;
            double off;
            var cs = w.WallType?.GetCompoundStructure();
            if (cs != null) off = Math.Abs(cs.GetOffsetForLocationLine((WallLocationLine)key));
            else off = (key == (int)WallLocationLine.FinishFaceExterior || key == (int)WallLocationLine.FinishFaceInterior) ? w.Width / 2 : 0;
            if (off < 1e-6) return loc;

            Curve best = null; int bestHits = -1;
            var solids = new List<Solid>();
            try
            {
                foreach (var o in w.get_Geometry(new Options { DetailLevel = ViewDetailLevel.Fine }))
                    if (o is Solid s && s.Volume > 1e-9) solids.Add(s);
            }
            catch { }
            var bb = w.get_BoundingBox(null);
            foreach (double sign in new[] { 1.0, -1.0 })
            {
                Curve c;
                try { c = loc.CreateOffset(sign * off, XYZ.BasisZ); } catch { continue; }
                int hits = 0;
                if (bb != null)
                    foreach (double t in new[] { 0.1, 0.3, 0.5, 0.7, 0.9 })
                    {
                        XYZ p = c.Evaluate(t, true);
                        var vline = Line.CreateBound(new XYZ(p.X, p.Y, bb.Min.Z - 0.1), new XYZ(p.X, p.Y, bb.Max.Z + 0.1));
                        foreach (var s in solids)
                        {
                            try { if (s.IntersectWithCurve(vline, new SolidCurveIntersectionOptions()).SegmentCount > 0) { hits++; break; } }
                            catch { }
                        }
                    }
                if (hits > bestHits) { bestHits = hits; best = c; }
            }
            if (bestHits <= 0)
            {
                warnings.Add($"牆 {w.Id.GetIdValue()} 定位線非牆中心，無法以實體判斷中心側，暫用定位線。");
                return loc;
            }
            return best;
        }

        private static IrCenterlineGraph.InEdge IrToInEdge(Curve c, long id, string kind, double halfWidth)
        {
            if (c == null) return null;
            const double F = 0.3048;
            XYZ s = c.GetEndPoint(0), e = c.GetEndPoint(1);
            if (c is Line)
                return new IrCenterlineGraph.InEdge { X0 = s.X * F, Y0 = s.Y * F, X1 = e.X * F, Y1 = e.Y * F, SourceId = id, Kind = kind, HalfWidth = halfWidth };
            if (c is Arc arc && arc.IsBound)
                return new IrCenterlineGraph.InEdge
                {
                    X0 = s.X * F, Y0 = s.Y * F, X1 = e.X * F, Y1 = e.Y * F, IsArc = true,
                    Cx = arc.Center.X * F, Cy = arc.Center.Y * F, R = arc.Radius * F, Ccw = arc.Normal.Z > 0,
                    SourceId = id, Kind = kind, HalfWidth = halfWidth
                };
            return null;
        }

        private static List<int> IrFaceNeighbors(IrCenterlineGraph.Graph g, IrCenterlineGraph.Cycle f)
        {
            int idx = g.Cycles.IndexOf(f);
            var res = new HashSet<int>();
            for (int i = 0; i < g.Hes.Count; i++)
            {
                if (g.Region(i) != idx) continue;
                int o = g.Region(i ^ 1);
                if (o >= 0 && o != idx) res.Add(g.Cycles[o].FaceId);
            }
            return res.OrderBy(x => x).ToList();
        }

        private static bool IrIsNarrow(IrCenterlineGraph.Cycle f)
        {
            // 面積 / 周長 過小（寬度 < 約 0.3 m）視為夾縫（雙牆之間等）
            double per = 0;
            for (int i = 0; i < f.Poly.Count; i++)
            {
                var a = f.Poly[i]; var b = f.Poly[(i + 1) % f.Poly.Count];
                per += Math.Sqrt((a[0] - b[0]) * (a[0] - b[0]) + (a[1] - b[1]) * (a[1] - b[1]));
            }
            return per > 0 && 2 * f.SignedArea / per < 0.3;
        }

        private static List<List<int>> IrContiguousGroups(IrCenterlineGraph.Graph g, List<int> faceIds)
        {
            var set = new HashSet<int>(faceIds);
            var seen = new HashSet<int>();
            var groups = new List<List<int>>();
            foreach (int id in faceIds.OrderBy(x => x))
            {
                if (seen.Contains(id)) continue;
                var grp = new List<int>();
                var st = new Stack<int>(); st.Push(id);
                while (st.Count > 0)
                {
                    int f = st.Pop();
                    if (!seen.Add(f)) continue;
                    grp.Add(f);
                    foreach (int n in IrFaceNeighbors(g, g.Face(f))) if (set.Contains(n) && !seen.Contains(n)) st.Push(n);
                }
                grp.Sort();
                groups.Add(grp);
            }
            return groups;
        }

        private static List<List<double[]>> IrFaceOutline(IrCenterlineGraph.Graph g, IrCenterlineGraph.Cycle f)
        {
            return g.UnionBoundary(new[] { f.FaceId }).Select(loop =>
                loop.Select(h => { var p = g.Vertices[h.From]; return new[] { Math.Round(p[0], 4), Math.Round(p[1], 4) }; }).ToList()).ToList();
        }

        /// <summary>面組聯集 → 分割器邊界（m，外框逆時針、孔順時針，共線邊合併）。</summary>
        private static List<List<InteriorAreaDecomposer.BEdge>> IrGroupLoops(IrCenterlineGraph.Graph g, IEnumerable<int> faceIds)
        {
            var result = new List<List<InteriorAreaDecomposer.BEdge>>();
            foreach (var loop in g.UnionBoundary(faceIds))
            {
                var edges = new List<InteriorAreaDecomposer.BEdge>();
                foreach (var h in loop)
                {
                    var s = g.Segs[h.Seg];
                    var p = g.Vertices[h.From]; var q = g.Vertices[h.To];
                    var be = new InteriorAreaDecomposer.BEdge { X0 = p[0], Y0 = p[1], X1 = q[0], Y1 = q[1] };
                    if (s.IsArc)
                    {
                        be.IsArc = true; be.Cx = s.Cx; be.Cy = s.Cy; be.R = s.R; be.Theta = Math.Abs(s.Sweep);
                        be.Ccw = (s.Sweep > 0) == h.Forward;
                    }
                    edges.Add(be);
                }
                edges = InteriorAreaDecomposer.MergeCollinearEdges(edges);
                if (edges.Count >= 2 || edges.Any(x => x.IsArc)) result.Add(edges);
            }
            return result;
        }

        /// <summary>面（含孔）→ Z=0 CurveLoop（Filled Region 用）。</summary>
        private static List<CurveLoop> IrFaceCurveLoops(IrCenterlineGraph.Graph g, int faceId, double zFt = 0)
        {
            var mv = Transform.CreateTranslation(new XYZ(0, 0, zFt));
            var loops = new List<CurveLoop>();
            foreach (var loop in IrGroupLoops(g, new[] { faceId }))
            {
                var cl = new CurveLoop();
                foreach (var e in loop)
                {
                    XYZ a = M2Ft(e.X0, e.Y0), b = M2Ft(e.X1, e.Y1);
                    if (e.IsArc)
                    {
                        double a0 = Math.Atan2(e.Y0 - e.Cy, e.X0 - e.Cx);
                        double mid = a0 + (e.Ccw ? 1 : -1) * e.Theta / 2;
                        cl.Append(Arc.Create(a, b, M2Ft(e.Cx + e.R * Math.Cos(mid), e.Cy + e.R * Math.Sin(mid))));
                    }
                    else cl.Append(Line.CreateBound(a, b));
                }
                loops.Add(zFt == 0 ? cl : CurveLoop.CreateViaTransform(cl, mv));
            }
            return loops;
        }
            // ------------------------------------------------------------------
        // create_interior_area_plan：封閉面 → Area Plan（面積方案 室內裝修執照申請面積）的 Area
        // ------------------------------------------------------------------
        private object CreateInteriorAreaPlan(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            bool dryRun = parameters["dryRun"]?.Value<bool>() ?? false;
            bool replace = parameters["replaceExisting"]?.Value<bool>() ?? false;
            bool bindParam = parameters["bindApplicationParameter"]?.Value<bool>() ?? false;
            bool skipSliver = parameters["skipSliverFaces"]?.Value<bool>() ?? true;
            string schemeName = parameters["areaSchemeName"]?.Value<string>() ?? "室內裝修執照申請面積";
            string paramName = parameters["applicationParameterName"]?.Value<string>() ?? "室裝申請範圍";
            string nonAppTypeName = parameters["nonApplicationFilledRegionTypeName"]?.Value<string>() ?? "室裝_非申請範圍";
            var warnings = new List<string>();

            var vg = IrBuildViewGraph(doc, parameters);
            warnings.AddRange(vg.Warnings);
            var g = vg.G;
            Level level = (vg.View as ViewPlan)?.GenLevel ?? throw new Exception("來源視圖沒有樓層");
            AreaScheme scheme = new FilteredElementCollector(doc).OfClass(typeof(AreaScheme)).Cast<AreaScheme>().FirstOrDefault(a => a.Name == schemeName)
                ?? throw new Exception($"找不到面積方案（Area Scheme）「{schemeName}」");
            ViewPlan areaPlan = new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
                .FirstOrDefault(v => !v.IsTemplate && v.ViewType == ViewType.AreaPlan && v.AreaScheme?.Id == scheme.Id && v.GenLevel?.Id == level.Id);
            var existingAreas = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Areas).WhereElementIsNotElementType().Cast<Area>()
                .Where(a => a.AreaScheme?.Id == scheme.Id && a.LevelId == level.Id).ToList();
            var existingLines = areaPlan == null ? new List<Element>() : new FilteredElementCollector(doc, areaPlan.Id)
                .OfCategory(BuiltInCategory.OST_AreaSchemeLines).WhereElementIsNotElementType().ToElements().ToList();

            // 室裝申請範圍 參數（Areas）
            string paramStatus = IrAreaParamStatus(doc, paramName, out Definition def, out ElementBinding binding);

            // 面 → Area 計畫
            var overrides = new Dictionary<int, JObject>();
            if (parameters["faceOverrides"] is JArray fo)
                foreach (JObject o in fo.OfType<JObject>()) overrides[o["faceId"]?.Value<int>() ?? 0] = o;
            var plan = new List<IrAreaPlanItem>();
            foreach (var f in g.Faces)
            {
                var rooms = vg.Rooms.Where(r => r.FaceId == f.FaceId).ToList();
                var it = new IrAreaPlanItem { FaceId = f.FaceId, AreaM2 = g.FaceArea(f), Rooms = rooms };
                it.Sliver = it.AreaM2 < 0.5 || IrIsNarrow(f);
                it.Application = rooms.Any(r => r.Application);
                it.Name = string.Join("、", rooms.Select(r => r.Room.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString()).Where(x => !string.IsNullOrEmpty(x)).Distinct());
                it.Number = string.Join("、", rooms.Select(r => r.Room.Number).Where(x => !string.IsNullOrEmpty(x)).Distinct());
                if (rooms.Count > 1)
                    it.Notes.Add(rooms.Any(r => r.Application) && rooms.Any(r => !r.Application)
                        ? "同一封閉面含申請與非申請 Room，暫依申請範圍處理，需確認（補線或 faceOverrides）" : "同一封閉面含多個 Room，名稱合併");
                if (rooms.Count == 0)
                {
                    it.Notes.Add("無 Room");
                    if (skipSliver && it.Sliver) it.Skip = true;
                }
                if (overrides.TryGetValue(f.FaceId, out var ov))
                {
                    if (ov["application"] != null) it.Application = ov["application"].Value<bool>();
                    if (ov["name"] != null) it.Name = ov["name"].Value<string>();
                    if (ov["number"] != null) it.Number = ov["number"].Value<string>();
                    if (ov["skip"] != null) it.Skip = ov["skip"].Value<bool>();
                    it.Notes.Add("faceOverrides");
                }
                if (!it.Skip) it.Point = IrFacePoint(g, f, rooms);
                if (!it.Skip && it.Point == null) { it.Skip = true; it.Notes.Add("找不到面內放置點"); }
                plan.Add(it);
            }
            foreach (var r in vg.Rooms.Where(r => r.FaceId <= 0))
                warnings.Add($"Room {GetRoomNumberName(r.Room)} 位置點不在任何封閉面內（{(r.Application ? "申請範圍，" : "")}牆心線未封閉，請補線）。");

            object Summary(object extra) => new
            {
                DryRun = dryRun,
                SourceViewId = vg.View.Id.GetIdValue(),
                Level = level.Name,
                AreaScheme = schemeName,
                AreaPlanId = areaPlan?.Id.GetIdValue(),
                AreaPlanName = areaPlan?.Name,
                ExistingAreaCount = existingAreas.Count,
                ExistingBoundaryLineCount = existingLines.Count,
                ApplicationParameter = paramStatus,
                WallCount = vg.WallCount,
                ColumnCount = vg.ColumnCount,
                BoundarySegmentCount = g.Segs.Count(x => !x.Dangling),
                DanglingSegmentCount = g.Segs.Count(x => x.Dangling),
                Areas = plan.Select(p => new
                {
                    p.FaceId, AreaM2 = Math.Round(p.AreaM2, 4), p.Number, p.Name, p.Application, p.Skip, p.Sliver,
                    Rooms = p.Rooms.Select(r => GetRoomNumberName(r.Room)).ToList(), p.Notes, p.AreaId, p.RevitAreaM2
                }).ToList(),
                ApplicationTotalM2 = Math.Round(plan.Where(p => !p.Skip && p.Application).Sum(p => p.AreaM2), 4),
                Extensions = g.Extensions,
                FreeEnds = g.FreeEnds.Select(p => new { Point = new[] { Math.Round(p[0], 3), Math.Round(p[1], 3) }, SourceId = (long)p[2] }).ToList(),
                ExcludedWalls = vg.ExcludedWalls,
                NonRoomBoundingWalls = vg.NonRoomBoundingWalls,
                LowWalls = vg.LowWalls,
                ThinWalls = vg.ThinWalls,
                Result = extra,
                Warnings = warnings.Concat(g.Warnings).ToList()
            };

            if (paramStatus == "missing")
                warnings.Add($"專案沒有「{paramName}」參數，無法寫入 Area（請先以 load_shared_parameters 建立）。");
            else if (paramStatus == "notBoundToAreas")
                warnings.Add($"「{paramName}」尚未綁定 Areas 品類；經使用者同意後以 bindApplicationParameter:true 加綁。");
            if (existingAreas.Count > 0 && !replace)
                warnings.Add($"此樓層面積方案已有 {existingAreas.Count} 個 Area；重建請加 replaceExisting:true（刪除既有 Area、面積邊界線與非申請斜線）。");
            if (dryRun) return Summary(null);

            if (existingAreas.Count > 0 && !replace) throw new Exception("已有 Area，未指定 replaceExisting:true");
            if (paramStatus == "missing") throw new Exception($"專案沒有「{paramName}」參數");
            if (paramStatus == "notBoundToAreas" && !bindParam) throw new Exception($"「{paramName}」未綁定 Areas，需 bindApplicationParameter:true（經使用者同意）");

            int lines = 0, hatched = 0;
            var hatchFail = new List<object>();
            using (var t = TransactionHelper.Begin(doc, "建立室裝申請面積 Area Plan"))
            {
                t.Start();
                if (paramStatus == "notBoundToAreas")
                {
                    binding.Categories.Insert(Category.GetCategory(doc, BuiltInCategory.OST_Areas));
                    doc.ParameterBindings.ReInsert(def, binding);
                    paramStatus = "boundNow";
                }
                if (replace)
                {
                    var del = existingAreas.Select(a => a.Id).Concat(existingLines.Select(e => e.Id)).ToList();
                    if (areaPlan != null)
                        del.AddRange(new FilteredElementCollector(doc, areaPlan.Id).OfClass(typeof(FilledRegion)).Cast<FilledRegion>()
                            .Where(fr => doc.GetElement(fr.GetTypeId())?.Name == nonAppTypeName).Select(fr => fr.Id));
                    if (del.Count > 0) doc.Delete(del);
                }
                if (areaPlan == null)
                {
                    areaPlan = ViewPlan.CreateAreaPlan(doc, scheme.Id, level.Id);
                    string nm = parameters["areaPlanName"]?.Value<string>();
                    if (!string.IsNullOrWhiteSpace(nm)) { try { areaPlan.Name = nm; } catch (Exception ex) { warnings.Add($"Area Plan 命名失敗：{ex.Message}"); } }
                }
                var ph = vg.View.get_Parameter(BuiltInParameter.VIEW_PHASE)?.AsElementId();
                var aph = areaPlan.get_Parameter(BuiltInParameter.VIEW_PHASE);
                if (ph != null && aph != null && !aph.IsReadOnly) { try { aph.Set(ph); } catch { } }

                double z = level.Elevation;
                var sp = SketchPlane.Create(doc, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, new XYZ(0, 0, z)));
                foreach (var sg in g.Segs.Where(x => !x.Dangling))
                {
                    XYZ a = new XYZ(sg.X0 * IR_M_TO_FT, sg.Y0 * IR_M_TO_FT, z), b = new XYZ(sg.X1 * IR_M_TO_FT, sg.Y1 * IR_M_TO_FT, z);
                    Curve c;
                    if (sg.IsArc) { var m = sg.At(0.5); c = Arc.Create(a, b, new XYZ(m[0] * IR_M_TO_FT, m[1] * IR_M_TO_FT, z)); }
                    else { if (a.DistanceTo(b) < doc.Application.ShortCurveTolerance) continue; c = Line.CreateBound(a, b); }
                    doc.Create.NewAreaBoundaryLine(sp, c, areaPlan);
                    lines++;
                }
                doc.Regenerate();

                foreach (var it in plan.Where(p => !p.Skip))
                {
                    var area = doc.Create.NewArea(areaPlan, new UV(it.Point[0] * IR_M_TO_FT, it.Point[1] * IR_M_TO_FT));
                    it.AreaId = area.Id.GetIdValue();
                    if (!string.IsNullOrEmpty(it.Name)) area.get_Parameter(BuiltInParameter.ROOM_NAME)?.Set(it.Name);
                    // Revit 會自動遞增編號（會與後面 Room 編號重複）：無 Room 編號者清空
                    try { area.get_Parameter(BuiltInParameter.ROOM_NUMBER)?.Set(it.Number ?? ""); } catch { it.Notes.Add("編號寫入失敗"); }
                    var prm = area.LookupParameter(paramName);
                    if (prm != null && !prm.IsReadOnly) prm.Set(it.Application ? 1 : 0);
                    else it.Notes.Add($"無法寫入 {paramName}");
                }

                // 非申請範圍斜線
                var frType = new FilteredElementCollector(doc).OfClass(typeof(FilledRegionType)).Cast<FilledRegionType>().FirstOrDefault(x => x.Name == nonAppTypeName);
                if (frType == null) warnings.Add($"找不到 Filled Region Type「{nonAppTypeName}」，非申請範圍未加斜線（不自動建立）。");
                else
                {
                    ElementId invisibleId = IrFindInvisibleFilledRegionLineStyle(doc);
                    foreach (var it in plan.Where(p => !p.Skip && !p.Application))
                    {
                        try
                        {
                            var fr = FilledRegion.Create(doc, frType.Id, areaPlan.Id, IrFaceCurveLoops(g, it.FaceId, z));
                            if (invisibleId != null) { try { fr.SetLineStyleId(invisibleId); } catch { } }
                            hatched++;
                        }
                        catch (Exception ex) { hatchFail.Add(new { it.FaceId, Reason = ex.Message }); }
                    }
                }
                t.Commit();
            }
            // 面積於交易提交後才計算完成
            foreach (var it in plan.Where(p => p.AreaId != 0))
            {
                var area = doc.GetElement(((IdType)it.AreaId).ToElementId()) as Area;
                double am2 = (area?.Area ?? 0) * 0.09290304;
                it.RevitAreaM2 = Math.Round(am2, 4);
                if (am2 <= 0) it.Notes.Add("Area 未封閉（面積 0）");
                else if (Math.Abs(am2 - it.AreaM2) >= 0.01) it.Notes.Add($"Revit Area 面積 {am2:F2}㎡ 與封閉面 {it.AreaM2:F2}㎡ 不同（面積方案計算規則）");
            }
            return Summary(new
            {
                AreaPlanId = areaPlan.Id.GetIdValue(),
                AreaPlanName = areaPlan.Name,
                AreaBoundaryLinesCreated = lines,
                AreasCreated = plan.Count(p => p.AreaId != 0),
                NonApplicationFilledRegions = hatched,
                FilledRegionFailures = hatchFail,
                ApplicationParameter = paramStatus
            });
        }

        private class IrAreaPlanItem
        {
            public int FaceId; public double AreaM2; public List<IrWcRoom> Rooms; public bool Application, Skip, Sliver;
            public string Name, Number; public double[] Point; public long AreaId; public double RevitAreaM2; public List<string> Notes = new List<string>();
        }

        /// <summary>參數狀態：boundToAreas / notBoundToAreas / missing。</summary>
        private static string IrAreaParamStatus(Document doc, string name, out Definition def, out ElementBinding binding)
        {
            def = null; binding = null;
            var it = doc.ParameterBindings.ForwardIterator();
            it.Reset();
            while (it.MoveNext())
            {
                if (it.Key?.Name != name) continue;
                def = it.Key; binding = it.Current as ElementBinding;
                if (binding == null) continue;
                foreach (Category c in binding.Categories)
                    if (c.Id.GetIdValue() == (IdType)BuiltInCategory.OST_Areas) return "boundToAreas";
                return binding is InstanceBinding ? "notBoundToAreas" : "typeBinding";
            }
            return "missing";
        }

        /// <summary>Area 放置點：面內 Room 位置點優先；否則形心（在面內且不在孔內）；再否則掃描線找內點。</summary>
        private static double[] IrFacePoint(IrCenterlineGraph.Graph g, IrCenterlineGraph.Cycle f, List<IrWcRoom> rooms)
        {
            if (rooms.Count > 0) return new[] { rooms[0].X, rooms[0].Y };
            if (g.FaceAt(f.Cx, f.Cy) == f) return new[] { f.Cx, f.Cy };
            double minY = f.Poly.Min(p => p[1]), maxY = f.Poly.Max(p => p[1]);
            for (int k = 1; k < 20; k++)
            {
                double y = minY + (maxY - minY) * k / 20.0;
                var xs = new List<double>();
                for (int i = 0, j = f.Poly.Count - 1; i < f.Poly.Count; j = i++)
                {
                    var a = f.Poly[i]; var b = f.Poly[j];
                    if ((a[1] > y) != (b[1] > y)) xs.Add(a[0] + (y - a[1]) * (b[0] - a[0]) / (b[1] - a[1]));
                }
                xs.Sort();
                for (int i = 0; i + 1 < xs.Count; i += 2)
                {
                    double x = (xs[i] + xs[i + 1]) / 2;
                    if (g.FaceAt(x, y) == f) return new[] { x, y };
                }
            }
            return null;
        }

        /// <summary>source=area：Area Plan 中的 Area（areaPlanId，或 levelName＋areaSchemeName）。</summary>
        private List<Area> IrCollectInteriorAreas(Document doc, JObject parameters, out ViewPlan areaPlan)
        {
            IdType apId = parameters["areaPlanId"]?.Value<IdType>() ?? 0;
            if (apId != 0)
            {
                areaPlan = doc.GetElement(apId.ToElementId()) as ViewPlan;
                if (areaPlan == null || areaPlan.ViewType != ViewType.AreaPlan) throw new Exception($"areaPlanId {apId} 不是 Area Plan");
            }
            else
            {
                string schemeName = parameters["areaSchemeName"]?.Value<string>() ?? "室內裝修執照申請面積";
                string levelName = parameters["levelName"]?.Value<string>() ?? throw new Exception("請提供 areaPlanId 或 levelName");
                areaPlan = new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
                    .FirstOrDefault(v => !v.IsTemplate && v.ViewType == ViewType.AreaPlan && v.AreaScheme?.Name == schemeName && v.GenLevel?.Name == levelName)
                    ?? throw new Exception($"找不到面積方案「{schemeName}」樓層「{levelName}」的 Area Plan");
            }
            var schemeId = areaPlan.AreaScheme.Id; var lvlId = areaPlan.GenLevel.Id;
            return new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Areas).WhereElementIsNotElementType().Cast<Area>()
                .Where(a => a.AreaScheme?.Id == schemeId && a.LevelId == lvlId && a.Area > 0)
                .OrderBy(a => a.Number, StringComparer.OrdinalIgnoreCase).ToList();
        }
    }
}
