using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Analysis;
using Autodesk.Revit.DB.Architecture;
using Newtonsoft.Json.Linq;
using Media = System.Windows.Media;
using PlanPoint = System.Windows.Point;

#nullable disable

#if REVIT2025_OR_GREATER
using IdType = System.Int64;
#else
using IdType = System.Int32;
#endif

namespace RevitMCP.Core
{
    /// <summary>
    /// 室裝審查：跨階段房間比對（match_rooms_across_phases）與
    /// 逃生門自動步行距離檢討（create_egress_walking_distance_review）。
    /// 單位：輸入/輸出座標 mm；長度 m、2 位小數。
    /// </summary>
    public partial class CommandExecutor
    {
        #region match_rooms_across_phases

        private static bool IrYesNo(Element e, string paramName)
        {
            Parameter p = e.LookupParameter(paramName);
            return p != null && p.StorageType == StorageType.Integer && p.AsInteger() == 1;
        }

        private static Phase IrFindPhase(Document doc, string name)
        {
            foreach (Phase ph in doc.Phases)
                if (ph.Name == name) return ph;
            throw new Exception($"找不到階段: {name}");
        }

        private static ElementId IrRoomPhaseId(Room r) => r.get_Parameter(BuiltInParameter.ROOM_PHASE)?.AsElementId() ?? ElementId.InvalidElementId;

        private class IrRoomPoly
        {
            public List<List<double[]>> P;
            public double MinX, MinY, MaxX, MaxY;
        }

        private static IrRoomPoly IrRoomPolygon(Room room)
        {
            var polys = InteriorAreaDecomposer.ToPolylines(InteriorAreaDecomposer.FromCurveLoops(GetRoomLoops(room, SpatialElementBoundaryLocation.Finish), null));
            if (polys.Count == 0) return null;
            var pts = polys.SelectMany(x => x).ToList();
            return new IrRoomPoly { P = polys, MinX = pts.Min(v => v[0]), MinY = pts.Min(v => v[1]), MaxX = pts.Max(v => v[0]), MaxY = pts.Max(v => v[1]) };
        }

        /// <summary>重疊面積（㎡）：bbox 交集內以 step 格網取格心，計數同時落在兩房間內者。
        /// 不用 Solid Boolean：房間邊界含極短邊（1~6mm）時 Boolean 會失敗或回傳 0。</summary>
        private static double IrIntersectAreaM2(IrRoomPoly a, IrRoomPoly b, double step = 0.05)
        {
            if (a == null || b == null) return 0;
            double x0 = Math.Max(a.MinX, b.MinX), x1 = Math.Min(a.MaxX, b.MaxX);
            double y0 = Math.Max(a.MinY, b.MinY), y1 = Math.Min(a.MaxY, b.MaxY);
            if (x1 <= x0 || y1 <= y0) return 0;
            long hit = 0;
            for (double x = x0 + step / 2; x < x1; x += step)
                for (double y = y0 + step / 2; y < y1; y += step)
                    if (InteriorAreaDecomposer.PointInPolygons(x, y, a.P) && InteriorAreaDecomposer.PointInPolygons(x, y, b.P)) hit++;
            return hit * step * step;
        }

        private object MatchRoomsAcrossPhases(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            string paramName = parameters["parameterName"]?.Value<string>() ?? "室裝申請範圍";
            Phase src = IrFindPhase(doc, parameters["sourcePhase"]?.Value<string>() ?? "使照階段");
            Phase tgt = IrFindPhase(doc, parameters["targetPhase"]?.Value<string>() ?? "規劃階段");
            // 定案：部分重疊即整間 Yes（2026-12-15 使用者決定）
            double threshold = parameters["threshold"]?.Value<double>() ?? 0.05;
            double reviewMin = parameters["reviewMin"]?.Value<double>() ?? 0.01;
            bool apply = parameters["apply"]?.Value<bool>() ?? false;
            bool setNo = parameters["setNoForUnmatched"]?.Value<bool>() ?? false;
            var levelNames = (parameters["levelNames"] as JArray)?.Select(x => x.Value<string>()).ToList();

            var rooms = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType()
                .Cast<Room>().Where(r => r.Area > 0 && r.Location != null).ToList();
            if (levelNames != null && levelNames.Count > 0)
                rooms = rooms.Where(r => levelNames.Contains(r.Level?.Name)).ToList();

            var levels = new List<object>();
            var toYes = new List<Room>();
            var toNo = new List<Room>();

            foreach (var lg in rooms.GroupBy(r => r.LevelId).OrderBy(g => (doc.GetElement(g.Key) as Level)?.Elevation ?? 0))
            {
                string lvName = doc.GetElement(lg.Key)?.Name;
                var srcYes = lg.Where(r => IrRoomPhaseId(r) == src.Id && IrYesNo(r, paramName))
                    .Select(r => new { R = r, S = IrRoomPolygon(r) }).Where(x => x.S != null).ToList();
                var tgtRooms = lg.Where(r => IrRoomPhaseId(r) == tgt.Id).Select(r => new { R = r, S = IrRoomPolygon(r) }).ToList();
                if (srcYes.Count == 0 && tgtRooms.All(t => !IrYesNo(t.R, paramName))) continue;

                var tgtOut = new List<object>();
                var coverage = srcYes.ToDictionary(x => x.R.Id, x => 0.0);
                double proposedYesArea = 0;
                foreach (var t in tgtRooms)
                {
                    double areaM2 = t.R.Area * 0.3048 * 0.3048;
                    double ov = 0;
                    var hits = new List<string>();
                    foreach (var s in srcYes)
                    {
                        double a = IrIntersectAreaM2(t.S, s.S);
                        if (a > 0.01)
                        {
                            ov += a;
                            coverage[s.R.Id] += a;
                            hits.Add($"{s.R.Number} {s.R.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString()}({InteriorAreaDecomposer.Fmt(a)}㎡)");
                        }
                    }
                    double ratio = areaM2 > 0 ? ov / areaM2 : 0;
                    bool current = IrYesNo(t.R, paramName);
                    string proposal = ratio >= threshold ? "Yes" : (ratio >= reviewMin ? "需確認" : "No");
                    if (proposal == "Yes") proposedYesArea += areaM2;
                    if (proposal == "Yes" && !current) toYes.Add(t.R);
                    if (proposal == "No" && current && setNo) toNo.Add(t.R);
                    if (ratio < reviewMin && !current) continue; // 無關且目前為 No：不列出
                    tgtOut.Add(new
                    {
                        RoomId = t.R.Id.GetIdValue(),
                        Number = t.R.Number,
                        Name = t.R.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString(),
                        AreaM2 = InteriorAreaDecomposer.R2(areaM2),
                        OverlapM2 = InteriorAreaDecomposer.R2(ov),
                        Ratio = Math.Round(ratio, 3),
                        Current = current ? "Yes" : "No",
                        Proposal = proposal,
                        SourceRooms = hits
                    });
                }

                var srcOut = srcYes.Select(s =>
                {
                    double a = s.R.Area * 0.3048 * 0.3048;
                    return new
                    {
                        RoomId = s.R.Id.GetIdValue(),
                        Number = s.R.Number,
                        Name = s.R.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString(),
                        AreaM2 = InteriorAreaDecomposer.R2(a),
                        CoveredRatio = a > 0 ? Math.Round(coverage[s.R.Id] / a, 3) : 0
                    };
                }).ToList();

                levels.Add(new
                {
                    Level = lvName,
                    SourceYesCount = srcYes.Count,
                    SourceYesAreaM2 = InteriorAreaDecomposer.R2(srcOut.Sum(x => x.AreaM2)),
                    TargetProposedYesAreaM2 = InteriorAreaDecomposer.R2(proposedYesArea),
                    Targets = tgtOut,
                    SourceCoverage = srcOut.Where(x => x.CoveredRatio < 0.95).ToList()
                });
            }

            int written = 0;
            var failures = new List<string>();
            if (apply && (toYes.Count > 0 || toNo.Count > 0))
            {
                using (var trans = TransactionHelper.Begin(doc, "跨階段房間比對：寫入申請範圍"))
                {
                    trans.Start();
                    foreach (var r in toYes.Concat(toNo))
                    {
                        Parameter p = r.LookupParameter(paramName);
                        if (p == null || p.IsReadOnly) { failures.Add($"{r.Number}: 參數不存在或唯讀"); continue; }
                        p.Set(toYes.Contains(r) ? 1 : 0);
                        written++;
                    }
                    trans.Commit();
                }
            }

            return new
            {
                ParameterName = paramName,
                SourcePhase = src.Name,
                TargetPhase = tgt.Name,
                Threshold = threshold,
                Applied = apply,
                WillSetYes = toYes.Select(r => $"{r.Number} {r.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString()}").ToList(),
                WillSetNo = toNo.Select(r => $"{r.Number} {r.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString()}").ToList(),
                WrittenCount = written,
                Failures = failures,
                Levels = levels
            };
        }

        #endregion

        #region create_egress_walking_distance_review

        private class IrExit
        {
            public Element Door;
            public string Kind = "Door";
            public XYZ Dest;
            public XYZ Contact;
            public ElementId OpeningId;
            public string Label;
        }

        private static XYZ IrDoorContact(FamilyInstance door, XYZ approach, XYZ centre, List<List<double[]>> indoorLoops)
        {
            var geometry = door.get_Geometry(new Options { DetailLevel = ViewDetailLevel.Fine });
            if (geometry == null || approach.DistanceTo(centre) < 1e-6) return null;
            var solids = CcSolids(geometry).ToList();
            var direction = (centre - approach).Normalize();
            foreach (var height in new[] { 3.0, 1.5, 0.1 })
            {
                XYZ origin = approach + XYZ.BasisZ * height;
                var ray = Line.CreateBound(origin, centre + XYZ.BasisZ * height + direction * approach.DistanceTo(centre));
                using var options = new SolidCurveIntersectionOptions();
                XYZ nearest = null;
                foreach (var solid in solids)
                {
                    using var hit = solid.IntersectWithCurve(ray, options);
                    for (int j = 0; j < hit.SegmentCount; j++)
                    {
                        var segment = hit.GetCurveSegment(j);
                        var pt = segment.GetEndPoint(0);
                        if (nearest == null || pt.DistanceTo(origin) < nearest.DistanceTo(origin)) nearest = pt;
                    }
                }
                if (nearest != null)
                {
                    var flat = new XYZ(nearest.X, nearest.Y, approach.Z);
                    if (IrInsideSegment(approach, flat, indoorLoops)) return flat;
                }
            }
            // Offset glazing, jambs and double leaves can miss the centre ray. Intersect the
            // actual faces at walking height; restrict the final approach to the door opening.
            XYZ best = null;
            foreach (var solid in solids)
            foreach (Face face in solid.Faces)
            {
                var mesh = face.Triangulate();
                for (int i = 0; i < mesh.NumTriangles; i++)
                {
                    var tri = mesh.get_Triangle(i);
                    foreach (double height in new[] { 3.0, 1.5, 0.1 })
                    {
                        double plane = approach.Z + height;
                        var hits = new List<XYZ>(3);
                        for (int edge = 0; edge < 3; edge++)
                        {
                            var a = tri.get_Vertex(edge); var b = tri.get_Vertex((edge+1)%3);
                            if ((a.Z > plane) == (b.Z > plane)) continue;
                            var hit = a + (b-a) * ((plane-a.Z)/(b.Z-a.Z));
                            hits.Add(new XYZ(hit.X,hit.Y,approach.Z));
                        }
                        if (hits.Count != 2) continue;
                        var chord = hits[1]-hits[0];
                        var squared = chord.DotProduct(chord);
                        if (squared > 1e-12)
                        {
                            var t = (approach-hits[0]).DotProduct(chord)/squared;
                            hits.Add(hits[0]+chord*Math.Max(0,Math.Min(1,t)));
                        }
                        foreach (var hit in hits)
                            if ((best == null || hit.DistanceTo(approach) < best.DistanceTo(approach))
                                && IrInsideSegment(approach,hit,indoorLoops)) best = hit;
                    }
                }
            }
            return best;
        }

        private static XYZ IrRunContact(StairsRun run, XYZ end, double z)
        {
            XYZ nearest = null;
            foreach (var curve in run.GetFootprintBoundary())
            {
                var a = curve.GetEndPoint(0);
                var probe = new XYZ(end.X, end.Y, a.Z);
                var candidates = new List<XYZ> { a, curve.GetEndPoint(1) };
                var projection = curve.Project(probe);
                if (projection != null && curve.IsInside(projection.Parameter)) candidates.Add(projection.XYZPoint);
                foreach (var pt in candidates)
                {
                    var flat = new XYZ(pt.X, pt.Y, z);
                    if (nearest == null || flat.DistanceTo(end) < nearest.DistanceTo(end)) nearest = flat;
                }
            }
            return nearest;
        }

        private static double IrPolyLenM(IList<XYZ> pts)
        {
            double s = 0;
            for (int i = 0; i + 1 < pts.Count; i++) s += pts[i].DistanceTo(pts[i + 1]);
            return s * 0.3048;
        }

        // For straight facades use the actual fixed frame / panel extent, excluding operable doors.
        private static double IrWallLimit(Wall wall, Curve boundary, XYZ outward)
        {
            var mid = boundary.Evaluate(.5, true);
            var axis = (wall.Location as LocationCurve)?.Curve;
            var onAxis = axis?.Project(mid)?.XYZPoint ?? mid;
            var grid = wall.CurtainGrid;
            double offset = (onAxis - mid).DotProduct(outward) + wall.Width / 2;
            if (grid == null)
            {
                var distances = new List<double>();
                foreach (var side in new[] { ShellLayerType.Exterior, ShellLayerType.Interior })
                foreach (var reference in HostObjectUtils.GetSideFaces(wall, side))
                {
                    var face = wall.GetGeometryObjectFromReference(reference) as Face;
                    if (face is PlanarFace plane)
                    {
                        double dot = plane.FaceNormal.DotProduct(outward);
                        if (Math.Abs(dot) > .9)
                            distances.Add((plane.Origin-mid).DotProduct(plane.FaceNormal)/dot);
                    }
                    else if (face is CylindricalFace cylinder)
                    {
                        var radial = mid-cylinder.Origin;
                        radial -= cylinder.Axis * radial.DotProduct(cylinder.Axis);
                        if (radial.GetLength() > 1e-8)
                            distances.Add((cylinder.get_Radius(0).GetLength()-radial.GetLength())*radial.Normalize().DotProduct(outward));
                    }
                }
                if (distances.Count > 0) offset = distances.Max();
            }
            else if (axis is Line)
            {
                var options = new Options { DetailLevel = ViewDetailLevel.Fine };
                foreach (var id in grid.GetMullionIds().Concat(grid.GetPanelIds()))
                {
                    var part = wall.Document.GetElement(id);
                    if (part?.Category == null || part.Category.Id == new ElementId(BuiltInCategory.OST_Doors)) continue;
                    var geometry = part.get_Geometry(options);
                    if (geometry == null) continue;
                    foreach (var solid in CcSolids(geometry))
                    foreach (Edge edge in solid.Edges)
                    foreach (var vertex in edge.Tessellate())
                        offset = Math.Max(offset, (vertex-mid).DotProduct(outward));
                }
            }
            return Math.Max(0,offset);
        }

        private static Curve IrOuterRoomEdge(BoundarySegment segment, Room room, Curve curve, List<List<double[]>> polygons)
        {
            if (!(room.Document.GetElement(segment.ElementId) is Wall wall)) return curve;
            var mid = curve.Evaluate(.5, true);
            var right = curve.ComputeDerivatives(.5, true).BasisX.CrossProduct(XYZ.BasisZ).Normalize();
            var probe = mid + right * .001;
            var sign = InteriorAreaDecomposer.PointInPolygons(probe.X*.3048, probe.Y*.3048, polygons) ? -1 : 1;
            var distance = IrWallLimit(wall, curve, right*sign);
            return distance > 1e-7 ? curve.CreateOffset(distance*sign, XYZ.BasisZ) : curve;
        }

        // Outside obstacle = frame minus indoor outlines (even nesting depth) plus courtyards (odd depth).
        // Built ring by ring so one bad outline only yields a warning instead of failing the whole floor.
        private static Solid IrOutsideSolid(XYZ[] corners, List<List<double[]>> indoorLoops, double z, double tol, List<string> warnings)
        {
            Func<List<XYZ>, double, double, Solid> prism = (pts, bottom, height) =>
            {
                var at = pts.Select(p => new XYZ(p.X, p.Y, bottom)).ToList();
                double area = 0; for (int i = 0; i < at.Count; i++) { var a = at[i]; var b = at[(i+1)%at.Count]; area += a.X*b.Y - b.X*a.Y; }
                if (area < 0) at.Reverse();
                var loop = CurveLoop.Create(Enumerable.Range(0, at.Count).Select(i => (Curve)Line.CreateBound(at[i], at[(i+1)%at.Count])).ToList());
                return GeometryCreationUtilities.CreateExtrusionGeometry(new List<CurveLoop> { loop }, XYZ.BasisZ, height);
            };
            var solid = prism(corners.ToList(), z, 15);
            var rings = new List<(List<XYZ> Pts, int Depth, double Area)>();
            foreach (var ring in indoorLoops)
            {
                var pts = IrCleanRing(ring.Select(pt => new XYZ(pt[0]/.3048, pt[1]/.3048, z)).ToList(), Math.Max(tol, 0.003));
                if (pts.Count < 3) continue;
                double area = 0; for (int i = 0; i < pts.Count; i++) { var a = pts[i]; var b = pts[(i+1)%pts.Count]; area += a.X*b.Y - b.X*a.Y; }
                if (Math.Abs(area)/2*.0929 < .01) continue;
                rings.Add((pts, 0, Math.Abs(area)));
            }
            for (int i = 0; i < rings.Count; i++)
            {
                var probe = rings[i].Pts[0];
                int depth = 0;
                for (int j = 0; j < rings.Count; j++)
                    if (j != i && rings[j].Area > rings[i].Area &&
                        InteriorAreaDecomposer.PointInPolygons(probe.X*.3048, probe.Y*.3048,
                            new List<List<double[]>> { rings[j].Pts.Select(p => new[] { p.X*.3048, p.Y*.3048 }).ToList() }))
                        depth++;
                rings[i] = (rings[i].Pts, depth, rings[i].Area);
            }
            foreach (var r in rings.OrderBy(r => r.Depth).ThenByDescending(r => r.Area))
            {
                try
                {
                    bool indoor = r.Depth % 2 == 0;
                    var piece = indoor ? prism(r.Pts, z - 1, 17) : prism(r.Pts, z, 15);
                    solid = BooleanOperationsUtils.ExecuteBooleanOperation(solid, piece,
                        indoor ? BooleanOperationsType.Difference : BooleanOperationsType.Union);
                }
                catch (Exception ex) { warnings.Add($"室內輪廓（{r.Pts.Count} 點，深度 {r.Depth}）無法建立障礙實體，已略過：{ex.Message}"); }
            }
            return solid;
        }

        private static List<XYZ> IrCleanRing(List<XYZ> pts, double tol)
        {
            var list = new List<XYZ>();
            foreach (var p in pts) if (list.Count == 0 || list.Last().DistanceTo(p) > tol) list.Add(p);
            while (list.Count > 1 && list.Last().DistanceTo(list[0]) <= tol) list.RemoveAt(list.Count - 1);
            bool changed = true;
            while (changed && list.Count >= 3)
            {
                changed = false;
                for (int i = 0; i < list.Count && list.Count >= 3; i++)
                {
                    var a = list[(i - 1 + list.Count) % list.Count]; var b = list[i]; var c = list[(i + 1) % list.Count];
                    var ac = c - a; double len = ac.GetLength();
                    double off = len < 1e-9 ? a.DistanceTo(b) : Math.Abs(ac.X*(b.Y-a.Y) - ac.Y*(b.X-a.X)) / len;
                    if (off <= tol || a.DistanceTo(b) <= tol) { list.RemoveAt(i); changed = true; i--; }
                }
            }
            return list;
        }

        private static Media.PathFigure IrPlanRing(IEnumerable<XYZ> vertices)
        {
            var points = vertices.Select(p => new PlanPoint(p.X, p.Y)).ToList();
            return new Media.PathFigure(points[0], new[] { new Media.PolyLineSegment(points.Skip(1), true) }, true);
        }

        private static Media.PathGeometry IrPlanUnion(Media.Geometry first, Media.Geometry second)
        {
            return Media.Geometry.Combine(first, second, Media.GeometryCombineMode.Union, null,
                .0001, Media.ToleranceType.Absolute);
        }

        private static List<List<double[]>> IrIndoorLoops(IEnumerable<Room> rooms, double shortTolerance)
        {
            Media.Geometry floor = Media.Geometry.Empty;
            using var options = new SpatialElementBoundaryOptions { SpatialElementBoundaryLocation = SpatialElementBoundaryLocation.Center };
            foreach (var room in rooms)
            {
                try
                {
                    var boundaries = room.GetBoundarySegments(options);
                    if (boundaries == null || boundaries.Count == 0) throw new InvalidOperationException("缺少閉合邊界");
                    var curves = boundaries.Select(loop => loop.Select(s => s.GetCurve()).ToList()).ToList();
                    var polygons = InteriorAreaDecomposer.ToPolylines(InteriorAreaDecomposer.FromCurveLoops(curves, null));
                    var rings = curves.Select(loop => IrPlanRing(loop.SelectMany(curve => curve.Tessellate().Skip(1))));
                    Media.Geometry area = new Media.PathGeometry(rings, Media.FillRule.EvenOdd, null);
                    foreach (var loop in boundaries)
                    {
                        foreach (var segment in loop)
                        {
                            var inner = segment.GetCurve();
                            var outer = IrOuterRoomEdge(segment, room, inner, polygons);
                            if (ReferenceEquals(inner, outer)) continue;
                            var band = IrPlanRing(inner.Tessellate().Concat(outer.Tessellate().Reverse()));
                            area = IrPlanUnion(area, new Media.PathGeometry(new[] { band }));
                        }
                    }
                    floor = IrPlanUnion(floor, area);
                }
                catch (Exception ex) { throw new InvalidOperationException($"Room {room.Number} 牆外線平面合併失敗：{ex.Message}",ex); }
            }
            var result = new List<List<double[]>>();
            foreach (var ring in floor.GetOutlinedPathGeometry(.0001, Media.ToleranceType.Absolute)
                .GetFlattenedPathGeometry(.0001, Media.ToleranceType.Absolute).Figures)
            {
                var vertices = new List<PlanPoint> { ring.StartPoint };
                foreach (var segment in ring.Segments)
                {
                    if (segment is Media.PolyLineSegment poly) vertices.AddRange(poly.Points);
                    else if (segment is Media.LineSegment line) vertices.Add(line.Point);
                    else throw new InvalidOperationException("室內輪廓含非直線段");
                }
                var clean = new List<PlanPoint>();
                foreach (var pt in vertices)
                    if (clean.Count == 0 || (pt-clean.Last()).Length > shortTolerance) clean.Add(pt);
                while (clean.Count > 1 && (clean.Last()-clean[0]).Length <= shortTolerance) clean.RemoveAt(clean.Count-1);
                if (clean.Count < 3) continue;
                result.Add(clean.Select(pt => new[] { pt.X*.3048, pt.Y*.3048 }).ToList());
            }
            if (result.Count == 0) throw new InvalidOperationException("沒有可用的室內牆外線");
            return result;
        }

        private static bool IrInsideSegment(XYZ a, XYZ b, List<List<double[]>> loops)
        {
            var segment = new IrPathSeg { X0 = a.X * .3048, Y0 = a.Y * .3048, X1 = b.X * .3048, Y1 = b.Y * .3048 };
            return segment.Len - RepeatLength(segment, loops, "clipped") < 0.00001;
        }

        // Greedy shortcut: from each kept point jump to the farthest later point whose straight segment lies inside
        // the walkable area (room Finish boundaries + door openings − columns). Walls and columns are outside it, so a
        // kept bend is one that is really needed to pass a door opening or go round a wall / column.
        private static List<XYZ> IrSimplifyIndoor(View view, List<XYZ> path, List<List<double[]>> loops,
            XYZ startProxy = null, XYZ endProxy = null)
        {
            if (path.Count < 3) return new List<XYZ>(path);
            var simple = new List<XYZ> { path[0] };
            int last = path.Count - 1;
            for (int i = 0; i < last;)
            {
                int next = i + 1;
                for (int j = last; j > i + 1; j--)
                {
                    var a = path[i]; var b = path[j];
                    if (a.DistanceTo(b) < 0.001) continue;
                    // 允許 5cm 內擦到門框／牆角（最薄隔間牆 11cm，真正穿牆不會通過）
                    if (IrOutsideLenM(a, b, loops) <= IR_SHORTCUT_TOL_M) { next = j; break; }
                }
                simple.Add(path[next]);
                i = next;
            }
            return simple;
        }

        // Walkable plan area for straight-line checks: indoor room Finish boundaries ∪ door opening rectangles − columns.
        private static List<List<double[]>> IrWalkableLoops(Document doc, View view, IEnumerable<Room> rooms, double z, double tol)
        {
            Media.Geometry walk = Media.Geometry.Empty;
            using (var options = new SpatialElementBoundaryOptions { SpatialElementBoundaryLocation = SpatialElementBoundaryLocation.Finish })
            foreach (var room in rooms)
            {
                var boundaries = room.GetBoundarySegments(options);
                if (boundaries == null || boundaries.Count == 0) continue;
                var rings = boundaries.Select(loop => IrPlanRing(loop.SelectMany(seg => seg.GetCurve().Tessellate().Skip(1))));
                walk = IrPlanUnion(walk, new Media.PathGeometry(rings, Media.FillRule.EvenOdd, null));
            }
            foreach (var door in new FilteredElementCollector(doc, view.Id).OfCategory(BuiltInCategory.OST_Doors)
                .WhereElementIsNotElementType().OfType<FamilyInstance>())
            {
                if (!(door.Location is LocationPoint lp)) continue;
                double width = 0;
                foreach (var bip in new[] { BuiltInParameter.DOOR_WIDTH, BuiltInParameter.FAMILY_WIDTH_PARAM, BuiltInParameter.FAMILY_ROUGH_WIDTH_PARAM })
                {
                    width = door.get_Parameter(bip)?.AsDouble() ?? door.Symbol?.get_Parameter(bip)?.AsDouble() ?? 0;
                    if (width > 0.1) break;
                }
                if (width <= 0.1) continue;
                double wallWidth = door.Host is Wall hw ? hw.Width : 0;
                var along = new XYZ(door.HandOrientation.X, door.HandOrientation.Y, 0);
                var across = new XYZ(door.FacingOrientation.X, door.FacingOrientation.Y, 0);
                if (along.GetLength() < 1e-6 || across.GetLength() < 1e-6) continue;
                along = along.Normalize(); across = across.Normalize();
                double half = width / 2 - 0.02 / 0.3048, depth = wallWidth + 0.3 / 0.3048;
                var c = lp.Point;
                var ring = new[] { c - along*half - across*depth, c + along*half - across*depth, c + along*half + across*depth, c - along*half + across*depth };
                walk = IrPlanUnion(walk, new Media.PathGeometry(new[] { IrPlanRing(ring) }));
            }
            Media.Geometry cols = Media.Geometry.Empty;
            foreach (var col in new FilteredElementCollector(doc, view.Id).WherePasses(new ElementMulticategoryFilter(
                new[] { BuiltInCategory.OST_Columns, BuiltInCategory.OST_StructuralColumns })).WhereElementIsNotElementType())
            {
                var bb = col.get_BoundingBox(null);
                if (bb == null || bb.Min.Z > z + 3 || bb.Max.Z < z + 1) continue;
                var ring = new[] { new XYZ(bb.Min.X,bb.Min.Y,z), new XYZ(bb.Max.X,bb.Min.Y,z), new XYZ(bb.Max.X,bb.Max.Y,z), new XYZ(bb.Min.X,bb.Max.Y,z) };
                cols = IrPlanUnion(cols, new Media.PathGeometry(new[] { IrPlanRing(ring) }));
            }
            walk = Media.Geometry.Combine(walk, cols, Media.GeometryCombineMode.Exclude, null, .0001, Media.ToleranceType.Absolute);
            var result = new List<List<double[]>>();
            foreach (var fig in walk.GetFlattenedPathGeometry(.0001, Media.ToleranceType.Absolute).Figures)
            {
                var vertices = new List<PlanPoint> { fig.StartPoint };
                foreach (var seg in fig.Segments)
                {
                    if (seg is Media.PolyLineSegment poly) vertices.AddRange(poly.Points);
                    else if (seg is Media.LineSegment line) vertices.Add(line.Point);
                }
                var clean = new List<PlanPoint>();
                foreach (var pt in vertices) if (clean.Count == 0 || (pt - clean.Last()).Length > tol) clean.Add(pt);
                while (clean.Count > 1 && (clean.Last() - clean[0]).Length <= tol) clean.RemoveAt(clean.Count - 1);
                if (clean.Count >= 3) result.Add(clean.Select(pt => new[] { pt.X * .3048, pt.Y * .3048 }).ToList());
            }
            return result;
        }

        private const double IR_SHORTCUT_TOL_M = 0.05;
        // 直線 a→b 落在 loops 外的長度（m）；兩端各內縮 5mm，避免端點剛好在邊界上被誤判
        private static double IrOutsideLenM(XYZ a, XYZ b, List<List<double[]>> loops)
        {
            var trim = (b - a).Normalize() * Math.Min(0.005 / 0.3048, a.DistanceTo(b) / 4);
            var p = a + trim; var q = b - trim;
            var seg = new IrPathSeg { X0 = p.X * .3048, Y0 = p.Y * .3048, X1 = q.X * .3048, Y1 = q.Y * .3048 };
            return Math.Max(0, seg.Len - RepeatLength(seg, loops, "clipped"));
        }

        private static double IrDistToSegment(XYZ p, XYZ a, XYZ b)
        {
            var ab = new XYZ(b.X - a.X, b.Y - a.Y, 0); var ap = new XYZ(p.X - a.X, p.Y - a.Y, 0);
            double len2 = ab.DotProduct(ab);
            double t = len2 < 1e-12 ? 0 : Math.Max(0, Math.Min(1, ap.DotProduct(ab) / len2));
            return (ap - ab * t).GetLength();
        }

        private object CreateEgressWalkingDistanceReview(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var warnings = new List<string>();
            View view = ResolveViewOrActive(doc, parameters);
            if (!(view is ViewPlan vp) || vp.GenLevel == null) throw new Exception("請指定樓層平面視圖（ViewPlan）");
            Level level = vp.GenLevel;

            string roomParam = parameters["roomParameterName"]?.Value<string>() ?? "室裝申請範圍";
            string exitParam = parameters["exitDoorParameterName"]?.Value<string>() ?? "逃生門";
            var excludeKw = (parameters["excludeRoomNameKeywords"] as JArray)?.Select(x => x.Value<string>()).ToList()
                            ?? new List<string>();
            double walkLimit = parameters["walkingLimitM"]?.Value<double>() ?? 50;
            double repeatLimit = parameters["repeatLimitM"]?.Value<double>() ?? 25;
            string repeatMeasure = (parameters["repeatMeasure"]?.Value<string>() ?? "segment").ToLowerInvariant();
            string mainStyle = parameters["mainPathLineStyle"]?.Value<string>() ?? "步行距離_主路徑";
            string arrowStyle = parameters["arrowLineStyle"]?.Value<string>() ?? "步行距離_方向箭頭";
            string prefix = parameters["groupNamePrefix"]?.Value<string>() ?? (level.Name + "_步行距離L");
            double insetM = parameters["startInsetM"]?.Value<double>() ?? 0.3;
            double arrowLenM = parameters["arrowLengthM"]?.Value<double>() ?? 1.5;
            bool drawArrows = parameters["drawDirectionArrows"]?.Value<bool>() ?? true;
            bool labelPaths = parameters["labelPaths"]?.Value<bool>() ?? true;
            bool labelSegments = parameters["labelSegments"]?.Value<bool>() ?? true;
            string segSuffix = parameters["segmentLabelSuffix"]?.Value<string>() ?? "";
            bool useStairs = parameters["useStairs"]?.Value<bool>() ?? true;
            // 樓梯方向：auto＝避難層不取樓梯（只走逃生門）、地上層取往下梯段、地下層取往上梯段
            string stairDir = (parameters["stairDirection"]?.Value<string>() ?? "auto").Trim().ToLowerInvariant();
            if (!new[] { "auto", "down", "up", "any", "none" }.Contains(stairDir)) throw new ArgumentException("stairDirection 須為 auto/down/up/any/none");
            bool clearExisting = parameters["clearExisting"]?.Value<bool>() ?? true;
            bool dryRun = parameters["dryRun"]?.Value<bool>() ?? false;
            bool place = parameters["placeTextNote"]?.Value<bool>() ?? true;
            var loc = ParseBoundaryLocation(parameters["boundaryLocation"]?.Value<string>(), SpatialElementBoundaryLocation.Finish);
            double z = level.Elevation;
            string evacName = parameters["evacuationLevelName"]?.Value<string>();
            var allLevels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().ToList();
            Level evacLevel = !string.IsNullOrWhiteSpace(evacName) ? allLevels.FirstOrDefault(l => l.Name == evacName)
                : allLevels.FirstOrDefault(l => System.Text.RegularExpressions.Regex.IsMatch(l.Name, @"^1F(L)?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                  ?? allLevels.OrderBy(l => Math.Abs(l.Elevation)).FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(evacName) && evacLevel == null) throw new ArgumentException($"找不到避難層「{evacName}」");
            string stairUse = !useStairs ? "none" : stairDir;
            if (stairUse == "auto")
            {
                double ev = evacLevel?.Elevation ?? 0, tolAuto = 0.3 * IR_M_TO_FT;
                stairUse = Math.Abs(z - ev) <= tolAuto ? "none" : z > ev ? "down" : "up";
            }
            Phase viewPhase = doc.GetElement(view.get_Parameter(BuiltInParameter.VIEW_PHASE)?.AsElementId() ?? ElementId.InvalidElementId) as Phase;

            // 1. 視圖中可見的房間（自動符合視圖階段）
            var viewRooms = new FilteredElementCollector(doc, view.Id).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType()
                .Cast<Room>().Where(r => r.Area > 0 && r.LevelId == level.Id).ToList();
            var explicitIds = ReadIdList(parameters["roomIds"]);
            var targets = viewRooms.Where(r => (viewPhase == null || IrRoomPhaseId(r) == viewPhase.Id)
                && IrYesNo(r, roomParam) && IrYesNo(r, "居室")
                && (explicitIds.Count == 0 || explicitIds.Contains(r.Id.GetIdValue()))).ToList();
            var excluded = targets.Where(r => excludeKw.Any(k => (r.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString() ?? "").IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0)).ToList();
            targets = targets.Except(excluded).OrderBy(r => r.Number, StringComparer.Ordinal).ToList();
            if (targets.Count == 0) throw new Exception($"視圖「{view.Name}」中沒有 `{roomParam}`=Yes 且 `居室`=Yes 的可見起點");

            var outdoorNames = new[] { "室外", "戶外", "露台", "陽台", "中庭", "庭院", "晴空庭", "天井", "蓄水池", "屋頂平台" };
            var indoorRooms = viewRooms.Where(r => (viewPhase == null || IrRoomPhaseId(r) == viewPhase.Id) &&
                !outdoorNames.Any(word => (r.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString() ?? "").Contains(word))).ToList();
            var indoorLoops = IrIndoorLoops(indoorRooms, doc.Application.ShortCurveTolerance);
            var walkLoops = IrWalkableLoops(doc, view, indoorRooms, z, doc.Application.ShortCurveTolerance);
            bool Inside(XYZ point) => InteriorAreaDecomposer.PointInPolygons(point.X * .3048, point.Y * .3048, indoorLoops);
            // 2. 逃生門 → 目的點（門外側 = 不在申請範圍居室內的一側）
            var targetIds = new HashSet<ElementId>(targets.Concat(excluded).Select(r => r.Id));
            var exits = new List<IrExit>();
            var curtainHosts = new Dictionary<ElementId, Wall>();
            foreach (var wall in new FilteredElementCollector(doc, view.Id).OfClass(typeof(Wall)).Cast<Wall>())
                if (wall.CurtainGrid != null)
                    foreach (var panelId in wall.CurtainGrid.GetPanelIds()) curtainHosts[panelId] = wall;
            foreach (var door in new FilteredElementCollector(doc, view.Id).OfCategory(BuiltInCategory.OST_Doors).WhereElementIsNotElementType()
                         .OfType<FamilyInstance>().Where(d => IrYesNo(d, exitParam)))
            {
                if (door.LevelId != level.Id) continue;
                XYZ center = (door.Location as LocationPoint)?.Point;
                var host = door.Host as Wall;
                if (curtainHosts.TryGetValue(door.Id, out var curtainWall)) host = curtainWall;
                var axis = (host?.Location as LocationCurve)?.Curve;
                if (center == null)
                {
                    var box = door.get_BoundingBox(null);
                    if (box != null)
                    {
                        center = box.Transform.OfPoint((box.Min + box.Max) * 0.5);
                        if (axis != null) center = axis.Project(center)?.XYZPoint ?? center;
                    }
                }
                var normal = door.FacingOrientation;
                if (normal == null || Math.Sqrt(normal.X * normal.X + normal.Y * normal.Y) < 1e-6)
                    normal = host?.Orientation;
                if (center == null || normal == null || new XYZ(normal.X, normal.Y, 0).GetLength() < 1e-6)
                {
                    warnings.Add($"逃生門 {door.Id.GetIdValue()} 缺少可用位置或朝向，無法計算。");
                    continue;
                }
                XYZ p = new XYZ(center.X, center.Y, z);
                XYZ f = new XYZ(normal.X, normal.Y, 0).Normalize();
                double half = (host?.Width ?? 0.6) / 2 + 0.3 * IR_M_TO_FT;
                XYZ a = p + f * half, b = p - f * half;
                Room ra = doc.GetRoomAtPoint(a + XYZ.BasisZ * 4, viewPhase), rb = doc.GetRoomAtPoint(b + XYZ.BasisZ * 4, viewPhase);
                Func<Room, int> score = r => r == null ? 2 : targetIds.Contains(r.Id) ? 0 : ((r.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString() ?? "").Contains("梯") ? 3 : 1);
                bool useA = score(ra) >= score(rb);
                Room outRoom = useA ? ra : rb;
                string mark = door.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.AsString();
                string outName = outRoom?.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString();
                string label = !string.IsNullOrWhiteSpace(outName) && outName.Contains("梯") ? outName
                             : !string.IsNullOrWhiteSpace(mark) ? mark : $"門{door.Id.GetIdValue()}";
                // 終點取門的「來向側」（非出口側）：路徑在門前接觸門實體即止，不穿過門再折返
                // （舊版取出口側目的點，Path of Travel 會先穿門走到門外再回頭接觸門扇）
                // 兩側同級（皆非申請居室、皆非梯間）且皆在室內時，兩側都列為候選，由最短路徑決定來向
                var sides = new List<XYZ>();
                if (score(ra) == score(rb) && Inside(a) && Inside(b)) { sides.Add(a); sides.Add(b); }
                else
                {
                    var near = useA ? b : a;
                    if (!Inside(near)) near = useA ? a : b;
                    if (!Inside(near)) { warnings.Add($"門 {label} 的兩側均不在室內範圍"); continue; }
                    sides.Add(near);
                }
                foreach (var side in sides)
                {
                    var destination = side;
                    var contact = IrDoorContact(door, destination, p, indoorLoops);
                    if (contact == null && sides.Count == 1)
                    {
                        var other = destination.IsAlmostEqualTo(a) ? b : a;
                        if (Inside(other))
                        {
                            contact = IrDoorContact(door, other, p, indoorLoops);
                            if (contact != null) destination = other;
                        }
                    }
                    if (contact == null || !IrInsideSegment(destination, contact, indoorLoops))
                    {
                        // 外開門：門扇在牆外側，室內碰不到門實體 → 終點改取門洞室內側邊緣
                        // （由室內側目的點朝門中心直走，仍在室內範圍內的最遠點）
                        var far = destination + (p - destination) * 2;
                        double lo = 0, hi = 1;
                        for (int it = 0; it < 30; it++)
                        {
                            double mid = (lo + hi) / 2;
                            if (IrInsideSegment(destination, destination + (far - destination) * mid, indoorLoops)) lo = mid; else hi = mid;
                        }
                        var edge = destination + (far - destination) * lo;
                        if (edge.DistanceTo(destination) < 0.01 / 0.3048)
                        { warnings.Add($"門 {label} 找不到室內可達的門實體接點"); continue; }
                        contact = edge;
                        warnings.Add($"門 {label} 為外開門（室內碰不到門扇），終點改取門洞室內側邊緣");
                    }
                    exits.Add(new IrExit { Door = door, Dest = destination, Contact = contact, Label = label,
                        OpeningId = host?.CurtainGrid != null ? host.Id : door.Id });
                }
            }
            // 2b. 樓梯 → 目的點：抵達本層的梯段端點（梯段下端往外 0.3m／上端往前 0.3m）
            if (stairUse != "none")
            {
                double tol = 0.3 * IR_M_TO_FT;
                foreach (var st in new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Stairs).WhereElementIsNotElementType().OfType<Stairs>())
                {
                    if (viewPhase != null)
                    {
                        var ps = st.GetPhaseStatus(viewPhase.Id);
                        if (ps != ElementOnPhaseStatus.Existing && ps != ElementOnPhaseStatus.New && ps != ElementOnPhaseStatus.Temporary) continue;
                    }
                    double sb = st.BaseElevation;
                    if (z < sb - tol || z > sb + st.Height + tol) continue;
                    XYZ stDest = null, stairContact = null;
                    foreach (ElementId rid in st.GetStairsRuns())
                    {
                        if (!(doc.GetElement(rid) is StairsRun run)) continue;
                        var path = run.GetStairsPath()?.ToList();
                        if (path == null || path.Count == 0) continue;
                        XYZ p0 = path[0].GetEndPoint(0), p1 = path[path.Count - 1].GetEndPoint(1);
                        XYZ d0 = (path[0].GetEndPoint(1) - p0); d0 = new XYZ(d0.X, d0.Y, 0).Normalize();
                        XYZ d1 = (p1 - path[path.Count - 1].GetEndPoint(0)); d1 = new XYZ(d1.X, d1.Y, 0).Normalize();
                        bool upHere = Math.Abs(sb + run.BaseElevation - z) <= tol;   // 本層為梯段下端 → 往上梯段
                        bool downHere = Math.Abs(sb + run.TopElevation - z) <= tol;  // 本層為梯段上端 → 往下梯段
                        if (upHere && (stairUse == "up" || stairUse == "any"))
                        {
                            stDest = new XYZ(p0.X, p0.Y, z) - d0 * tol;
                            stairContact = IrRunContact(run, new XYZ(p0.X, p0.Y, z), z);
                            break;
                        }
                        if (downHere && (stairUse == "down" || stairUse == "any"))
                        {
                            stDest = new XYZ(p1.X, p1.Y, z) + d1 * tol;
                            stairContact = IrRunContact(run, new XYZ(p1.X, p1.Y, z), z);
                            break;
                        }
                    }
                    if (stDest == null) continue;
                    if (stairContact == null || !IrInsideSegment(stDest, stairContact, indoorLoops))
                    { warnings.Add($"樓梯 {st.Id.GetIdValue()} 無室內可達的梯段邊緣接點"); continue; }
                    Room sr = doc.GetRoomAtPoint(stDest + XYZ.BasisZ * 4, viewPhase);
                    string srName = sr?.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString();
                    string smark = st.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.AsString();
                    string slabel = !string.IsNullOrWhiteSpace(srName) && srName.Contains("梯") ? srName
                                  : !string.IsNullOrWhiteSpace(smark) ? smark : $"樓梯{st.Id.GetIdValue()}";
                    // 與同名逃生門（同一梯間）重複時，保留門
                    if (exits.Any(e => e.Label == slabel)) continue;
                    exits.Add(new IrExit { Door = st, Dest = stDest, Contact = stairContact, OpeningId = st.Id, Label = slabel, Kind = "Stairs" });
                }
            }
            // 2c. 裁剪框外的終點會讓 Path of Travel 失敗 → 排除並警告
            Func<XYZ, bool> inCrop = p => true;
            if (view.CropBoxActive)
            {
                var cb = view.CropBox; var inv = cb.Transform.Inverse;
                inCrop = p => { var q = inv.OfPoint(p); return q.X >= cb.Min.X && q.X <= cb.Max.X && q.Y >= cb.Min.Y && q.Y <= cb.Max.Y; };
                foreach (var e in exits.Where(e => !inCrop(e.Dest)).ToList())
                {
                    warnings.Add($"出口 {e.Label}（{e.Door.Id.GetIdValue()}）在視圖裁剪框外，已排除");
                    exits.Remove(e);
                }
            }
            if (exits.Count == 0) throw new Exception($"視圖「{view.Name}」中沒有 `{exitParam}`=Yes 的門，也找不到抵達本層的樓梯");


            // 3. 每間居室候選起點：邊界頂點往房心內縮 + 房間位置點
            var cand = new List<(Room R, XYZ P, XYZ V)>();
            var roomPolys = new Dictionary<ElementId, List<List<double[]>>>();
            foreach (var r in targets)
            {
                var loops = GetRoomLoops(r, SpatialElementBoundaryLocation.Finish);
                var polys = InteriorAreaDecomposer.ToPolylines(InteriorAreaDecomposer.FromCurveLoops(loops, null));
                roomPolys[r.Id] = InteriorAreaDecomposer.ToPolylines(InteriorAreaDecomposer.FromCurveLoops(GetRoomLoops(r, loc), null));
                if (polys.Count == 0) { warnings.Add($"{r.Number}: 無法取得房間邊界，略過"); continue; }
                XYZ c = (r.Location as LocationPoint)?.Point;
                double cx = c != null ? c.X * 0.3048 : polys[0].Average(v => v[0]);
                double cy = c != null ? c.Y * 0.3048 : polys[0].Average(v => v[1]);
                foreach (var v in polys[0])
                {
                    double dx = cx - v[0], dy = cy - v[1], d = Math.Sqrt(dx * dx + dy * dy);
                    if (d < 1e-6) continue;
                    foreach (double inset in new[] { insetM, insetM * 2 })
                    {
                        double x = v[0] + dx / d * inset, y = v[1] + dy / d * inset;
                        if (InteriorAreaDecomposer.PointInPolygons(x, y, polys)) { cand.Add((r, new XYZ(x * IR_M_TO_FT, y * IR_M_TO_FT, z), new XYZ(v[0] * IR_M_TO_FT, v[1] * IR_M_TO_FT, z))); break; }
                    }
                }
                // 起點須在房間邊界線上：房間位置點只在沒有任何角點候選時備用
                if (c != null && !cand.Any(k => k.R.Id == r.Id)) { cand.Add((r, new XYZ(c.X, c.Y, z), null)); warnings.Add($"{r.Number}: 無邊界角點候選，起點改用房間位置點"); }
            }

            // Keep the project's route settings intact, including when a preview or search fails.
            using var routeSettingsGroup = new TransactionGroup(doc, "暫時套用步距設定");
            routeSettingsGroup.Start();
            using (var settingsTransaction = new Transaction(doc, "步距家具類別"))
            {
                settingsTransaction.Start();
                var settings = RouteAnalysisSettings.GetRouteAnalysisSettings(doc);
                var ignored = settings.EnableIgnoredCategoryIds
                    ? settings.GetIgnoredCategoryIds().ToHashSet()
                    : new HashSet<ElementId>();
                if (!settings.EnableIgnoredCategoryIds) settings.IgnoreImports = false;
                ignored.Add(new ElementId(BuiltInCategory.OST_Furniture));
                ignored.Add(new ElementId(BuiltInCategory.OST_FurnitureSystems));
                settings.SetIgnoredCategoryIds(ignored.ToList());
                settings.EnableIgnoredCategoryIds = true;
                // A temporary solid fills the exterior and courtyards, so the solver can find an indoor detour.
                var vertices = indoorLoops.SelectMany(loop => loop).ToList();
                double x0 = vertices.Min(v => v[0]) / .3048 - 10, x1 = vertices.Max(v => v[0]) / .3048 + 10;
                double y0 = vertices.Min(v => v[1]) / .3048 - 10, y1 = vertices.Max(v => v[1]) / .3048 + 10;
                var corners = new[] { new XYZ(x0,y0,z), new XYZ(x1,y0,z), new XYZ(x1,y1,z), new XYZ(x0,y1,z) };
                var outside = IrOutsideSolid(corners, indoorLoops, z, doc.Application.ShortCurveTolerance, warnings);
                var obstacle = DirectShape.CreateElement(doc, new ElementId(BuiltInCategory.OST_GenericModel));
                if (viewPhase != null && obstacle.HasPhases() && obstacle.ArePhasesModifiable())
                    obstacle.CreatedPhaseId = viewPhase.Id;
                obstacle.SetShape(new GeometryObject[] { outside });
                settingsTransaction.Commit();
            }
            var starts = cand.Select(c => c.P).ToList();
            var routes = starts.Select(_ => new List<(IrExit Exit, List<XYZ> Pts, double Len)>()).ToList();
            foreach (var destination in exits)
            {
                if (starts.Count == 0) break;
                var paths = PathOfTravel.FindShortestPaths(view, new List<XYZ> { destination.Dest }, starts);
                for (int i = 0; i < starts.Count && i < paths.Count; i++)
                {
                    var points = paths[i]?.ToList();
                    if (points == null || points.Count < 2 || points.Last().DistanceTo(destination.Dest) > 0.005) continue;
                    points[points.Count - 1] = destination.Dest;
                    if (points.Last().DistanceTo(destination.Contact) > 1e-7) points.Add(destination.Contact);
                    if (Enumerable.Range(1, points.Count - 1).All(k => IrInsideSegment(points[k-1], points[k], indoorLoops)))
                        routes[i].Add((destination, points, IrPolyLenM(points)));
                }
            }
            var best = new Dictionary<ElementId, (XYZ Start, List<XYZ> Pts, double Len, int Index, XYZ Corner)>();
            for (int i = 0; i < cand.Count; i++)
            {
                if (routes[i].Count == 0) continue;
                routes[i] = routes[i].OrderBy(route => route.Len).ThenBy(route => route.Exit.Door.Id.GetIdValue()).ToList();
                var nearest = routes[i][0];
                double len = nearest.Len + (cand[i].V != null ? cand[i].V.DistanceTo(cand[i].P) * .3048 : 0);
                if (!best.TryGetValue(cand[i].R.Id, out var current) || len > current.Len)
                    best[cand[i].R.Id] = (cand[i].P, nearest.Pts, len, i, cand[i].V);
            }

            // 3b. 全部失敗時診斷：以 PathOfTravel.Create 取得計算狀態（交易回滾，不留元素）
            var diagnostics = new List<string>();
            if (best.Count == 0 && cand.Count > 0 && !doc.IsModifiable)
            {
                diagnostics.Add($"候選起點 {cand.Count} 個，裁剪框外 {cand.Count(c0 => !inCrop(c0.P))} 個；逐出口比較 {exits.Count} 個終點，均無可達路徑");
                using (var t = new Transaction(doc, "步行距離診斷"))
                {
                    t.Start();
                    foreach (var c0 in cand.Where(c1 => c1.P != null).GroupBy(c1 => c1.R.Id).Select(g => g.Last()).Take(3))
                        foreach (var e in exits.Take(4))
                        {
                            try
                            {
                                var pot = PathOfTravel.Create(view, c0.P, e.Dest, out PathOfTravelCalculationStatus st);
                                diagnostics.Add($"{c0.R.Number} → {e.Label}: {st}{(pot != null ? " (建立成功)" : "")}");
                            }
                            catch (Exception ex) { diagnostics.Add($"{c0.R.Number} → {e.Label}: 例外 {ex.Message}"); }
                        }
                    t.RollBack();
                }
            }

            // 4. 整理每條路徑
            var walkLines = new List<string>();
            var repeatLines = new List<string>();
            var results = new List<object>();
            var drawPlans = new List<(string GroupName, List<IrPathSeg> Main, List<IrPathSeg> Arrow, string Tag, XYZ TagAt)>();
            int n = 0;
            double maxX = double.MinValue, maxY = double.MinValue;
            foreach (var r in targets)
            {
                string rname = $"{r.Number} {r.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString()}";
                if (!best.TryGetValue(r.Id, out var bp)) { warnings.Add($"{rname}: 找不到通往逃生門的路徑（檢查障礙物或門的可通行性）"); continue; }
                n++;
                string lname = "L" + n;
                var ranked = routes[bp.Index];
                var exit = ranked[0].Exit;

                var polys = roomPolys[r.Id];
                var routePts = new List<XYZ>(bp.Pts);
                XYZ startPt = bp.Corner ?? bp.Start;
                if (bp.Corner != null)
                {
                    // 起點移到房間邊界角點；角點到第二點可在房內直達時取代內縮點
                    if (routePts.Count > 1 && IrOutsideLenM(bp.Corner, routePts[1], walkLoops) <= IR_SHORTCUT_TOL_M) routePts[0] = bp.Corner;
                    else routePts.Insert(0, bp.Corner);
                }
                bp = (bp.Start, routePts, bp.Len, bp.Index, bp.Corner);
                var prefixPoints = new List<XYZ> { bp.Pts[0] };
                var suffixPoints = new List<XYZ>();
                for (int i = 1; i < bp.Pts.Count; i++)
                {
                    var a = bp.Pts[i-1]; var b = bp.Pts[i];
                    if (suffixPoints.Count == 0)
                    {
                        var segment = new IrPathSeg { X0 = a.X*.3048, Y0 = a.Y*.3048, X1 = b.X*.3048, Y1 = b.Y*.3048 };
                        if (segment.Len < 1e-9) continue;
                        var cuts = InteriorAreaDecomposer.SegmentBoundaryIntersections(segment.X0, segment.Y0, segment.X1, segment.Y1, polys);
                        cuts.Add(1);
                        double last = 0;
                        foreach (double cut in cuts)
                        {
                            if (cut <= last + 1e-9) continue;
                            var mid = a + (b-a) * ((last+cut)/2);
                            if (!InteriorAreaDecomposer.PointInPolygons(mid.X*.3048, mid.Y*.3048, polys)) break;
                            last = cut;
                        }
                        if (last >= 1-1e-9) { prefixPoints.Add(b); continue; }
                        if (last > 1e-9) prefixPoints.Add(repeatMeasure == "clipped" ? a + (b-a)*last : b);
                        suffixPoints.Add(prefixPoints.Last());
                    }
                    if (suffixPoints.Last().DistanceTo(b) > 1e-8) suffixPoints.Add(b);
                }
                XYZ anchor = prefixPoints.Last();
                var prefixLine = IrSimplifyIndoor(view, prefixPoints, walkLoops);
                var pts = new List<XYZ>(prefixLine);
                if (suffixPoints.Count > 1) pts.AddRange(IrSimplifyIndoor(view, suffixPoints, walkLoops).Skip(1));
                var segs = new List<IrPathSeg>();
                for (int i = 0; i + 1 < pts.Count; i++)
                    segs.Add(new IrPathSeg { X0 = pts[i].X*.3048, Y0 = pts[i].Y*.3048, X1 = pts[i+1].X*.3048, Y1 = pts[i+1].Y*.3048 });
                foreach (var s in segs) { maxX = Math.Max(maxX, Math.Max(s.X0, s.X1)); maxY = Math.Max(maxY, Math.Max(s.Y0, s.Y1)); }
                var terms = segs.Select(s => InteriorAreaDecomposer.R2(s.Len)).ToList();
                // 每個保留折點：跨過它直連時落在可通行範圍外的長度（m），供校對
                var bendCheck = Enumerable.Range(1, Math.Max(0, pts.Count - 2))
                    .Select(k => Math.Round(IrOutsideLenM(pts[k-1], pts[k+1], walkLoops), 3)).ToList();
                double total = InteriorAreaDecomposer.R2(terms.Sum());
                string head = $"{lname}({r.Number}往{exit.Label})";
                walkLines.Add(FormatCheckLine(head, terms, total, walkLimit));

                var rterms = terms.Take(prefixLine.Count - 1).ToList();
                if (rterms.Count > 0) repeatLines.Add(FormatCheckLine(lname, rterms, InteriorAreaDecomposer.R2(rterms.Sum()), repeatLimit));

                // 複數逃生口：往第二近逃生口的方向箭頭（離開居室後）
                var arrow = new List<IrPathSeg>();
                string secondLabel = null; double? secondLen = null;
                if (drawArrows && ranked.Count > 1)
                {
                    var mainDirection = suffixPoints.Count > 1 ? pts[prefixLine.Count] - anchor : anchor - pts[pts.Count-2];
                    foreach (var second in ranked.Where(route => route.Exit.OpeningId != exit.OpeningId))
                    {
                    var branch = PathOfTravel.FindShortestPaths(view, new List<XYZ> { second.Exit.Dest }, new List<XYZ> { anchor }).FirstOrDefault()?.ToList();
                    if (branch != null && branch.Count >= 2 && Enumerable.Range(1, branch.Count - 1).All(k => IrInsideSegment(branch[k-1], branch[k], indoorLoops)))
                    {
                        branch[0] = anchor;
                        var simple = IrSimplifyIndoor(view, branch, walkLoops);
                        // A coincident first leg is not a second direction at the arrow origin.
                        if ((simple[1] - anchor).Normalize().DotProduct(mainDirection.Normalize()) >= Math.Cos(Math.PI / 12)) continue;
                        arrow = IrStraightArrow(anchor, simple[1], arrowLenM);
                        if (arrow.Any(s => !IrInsideSegment(new XYZ(s.X0/.3048,s.Y0/.3048,z),
                            new XYZ(s.X1/.3048,s.Y1/.3048,z), indoorLoops))) arrow.Clear();
                    }
                    if (arrow.Count > 0)
                    {
                        secondLen = InteriorAreaDecomposer.R2(second.Len);
                        secondLabel = second.Exit.Label;
                        break;
                    }
                    }
                    if (arrow.Count == 0) warnings.Add($"{r.Number} 無法從重複步距終點畫到第二出口的室內方向箭頭");
                }

                string groupName = $"{prefix}{n}({r.Number}往{exit.Label})";
                drawPlans.Add((groupName, segs, arrow, lname, startPt));
                results.Add(new
                {
                    Path = lname,
                    GroupName = groupName,
                    RoomId = r.Id.GetIdValue(),
                    Room = rname,
                    ExitElementId = exit.Door.Id.GetIdValue(),
                    ExitKind = exit.Kind,
                    OpeningId = exit.OpeningId.GetIdValue(),
                    EndMm = new[] { exit.Contact.X * 304.8, exit.Contact.Y * 304.8 },
                    Exit = exit.Label,
                    StartMm = new[] { Math.Round(startPt.X * 304.8), Math.Round(startPt.Y * 304.8) },
                    TermsM = terms,
                    TotalM = total,
                    BendOutsideM = bendCheck,
                    WalkingOk = total < walkLimit,
                    RepeatTermsM = rterms,
                    RepeatTotalM = InteriorAreaDecomposer.R2(rterms.Sum()),
                    RepeatOk = rterms.Sum() < repeatLimit,
                    ExitDistances = exits.Select(e => new {
                        ElementId = e.Door.Id.GetIdValue(), OpeningId = e.OpeningId.GetIdValue(), e.Label,
                        DistanceM = ranked.Where(route => route.Exit == e)
                            .Select(route => (double?)InteriorAreaDecomposer.R2(route.Len)).FirstOrDefault()
                    }).ToList(),
                    RepeatEndMm = new[] { anchor.X * 304.8, anchor.Y * 304.8 },
                    SecondExit = secondLabel,
                    SecondExitM = secondLen
                });
            }

            routeSettingsGroup.RollBack();

            string titlePrefix = parameters["titlePrefix"]?.Value<string>() ?? level.Name;
            var all = new List<string> { $"{titlePrefix} 步行距離檢討：".Trim() };
            all.AddRange(walkLines);
            if (repeatLines.Count > 0) { all.Add("重複步行距離檢討："); all.AddRange(repeatLines); }

            IdType? noteId = null;
            var groupIds = new List<IdType>();
            int deletedTypes = 0, deletedNotes = 0; IdType? stackedGroup = null;
            if (!dryRun && drawPlans.Count > 0)
            {
                using (var trans = TransactionHelper.Begin(doc, "自動步行距離檢討"))
                {
                    trans.Start();
                    if (parameters["createMissingLineStyles"]?.Value<bool>() ?? true)
                    {
                        IrEnsureLineStyle(doc, mainStyle, new Color(255, 0, 0), 5, warnings);
                        IrEnsureLineStyle(doc, arrowStyle, new Color(255, 0, 0), 2, warnings);
                    }
                    var rx = new System.Text.RegularExpressions.Regex("^" + System.Text.RegularExpressions.Regex.Escape(prefix) + @"\d+");
                    if (clearExisting)
                    {
                        var oldTypes = new FilteredElementCollector(doc).OfClass(typeof(GroupType)).Cast<GroupType>()
                            .Where(gt => rx.IsMatch(gt.Name ?? "")).Select(gt => gt.Id).ToList();
                        if (oldTypes.Count > 0) { doc.Delete(oldTypes); deletedTypes = oldTypes.Count; }
                        // 舊的步行距離檢討文字（未包 Group，重跑會累積）
                        string head = $"{titlePrefix} 步行距離檢討：".Trim();
                        var oldNotes = new FilteredElementCollector(doc, view.Id).OfClass(typeof(TextNote)).Cast<TextNote>()
                            .Where(t => (t.Text ?? "").Split('\r', '\n')[0].Trim() == head).Select(t => t.Id).ToList();
                        if (oldNotes.Count > 0) { doc.Delete(oldNotes); deletedNotes = oldNotes.Count; }
                    }
                    var type = ResolveTextNoteType(doc, parameters["textNoteTypeId"]?.Value<IdType>(), parameters["textNoteTypeName"]?.Value<string>(), warnings);
                    foreach (var dp in drawPlans)
                    {
                        var ids = new List<ElementId>();
                        foreach (var s in dp.Main)
                        {
                            var dc = IrDrawLine(doc, view, s.X0, s.Y0, s.X1, s.Y1);
                            if (dc == null) continue;
                            IrApplyLineStyle(doc, dc, mainStyle, warnings);
                            ids.Add(dc.Id);
                            if (labelSegments)
                            {
                                // 線段中點標長度（m，2 位小數，與計算式各項一致），文字與線段平行、置於線段上方
                                double dx = s.X1 - s.X0, dy = s.Y1 - s.Y0, len = Math.Sqrt(dx * dx + dy * dy);
                                if (len < 1e-6) continue;
                                double ang = Math.Atan2(dy, dx);
                                while (ang > Math.PI / 2 + 1e-9) ang -= Math.PI;
                                while (ang <= -Math.PI / 2 + 1e-9) ang += Math.PI;
                                double nx = -Math.Sin(ang), ny = Math.Cos(ang), off = 0.8 * view.Scale / 1000.0;
                                ids.Add(IrCreateText(doc, view, M2Ft((s.X0 + s.X1) / 2 + nx * off, (s.Y0 + s.Y1) / 2 + ny * off),
                                    InteriorAreaDecomposer.Fmt(InteriorAreaDecomposer.R2(len)) + segSuffix, type.Id, ang,
                                    HorizontalTextAlignment.Center, VerticalTextAlignment.Bottom).Id);
                            }
                        }
                        foreach (var s in dp.Arrow)
                        {
                            var dc = IrDrawLine(doc, view, s.X0, s.Y0, s.X1, s.Y1);
                            if (dc == null) continue;
                            IrApplyLineStyle(doc, dc, arrowStyle, warnings);
                            ids.Add(dc.Id);
                        }
                        if (labelPaths)
                            ids.Add(IrCreateText(doc, view, new XYZ(dp.TagAt.X, dp.TagAt.Y, 0), dp.Tag, type.Id).Id);
                        if (ids.Count == 0) continue;
                        Group g = doc.Create.NewGroup(ids);
                        string gname = dp.GroupName;
                        int k = 2;
                        while (new FilteredElementCollector(doc).OfClass(typeof(GroupType)).Any(gt => gt.Name == gname)) gname = $"{dp.GroupName}_{k++}";
                        g.GroupType.Name = gname;
                        groupIds.Add(g.Id.GetIdValue());
                    }
                    if (place)
                    {
                        double paper = view.Scale / 1000.0;
                        // 圖的右側：本層所有牆最右緣 + 紙面 10mm，頂端對齊（隔間牆數量計算接在下方、靠左對齊）
                        var ext = A2PlanExtentM(doc, level, view);
                        double tx = (parameters["textX"]?.Value<double>() / 1000.0) ?? (ext.MaxX + 10 * paper);
                        double ty = (parameters["textY"]?.Value<double>() / 1000.0) ?? ext.MaxY;
                        var walkNote = IrCreateText(doc, view, M2Ft(tx, ty), string.Join("\r", all), type.Id);
                        noteId = walkNote.Id.GetIdValue();
                        // 隔間牆數量計算文字移到下方、靠左對齊
                        if (parameters["stackPartitionText"]?.Value<bool>() ?? true)
                            stackedGroup = A2StackPartitionBelow(doc, view, walkNote, parameters["partitionGroupName"]?.Value<string>() ?? $"{level.Name}_隔間牆數量計算");
                    }
                    trans.Commit();
                }
            }

            return new
            {
                ViewId = view.Id.GetIdValue(),
                ViewName = view.Name,
                DryRun = dryRun,
                RoomCount = targets.Count,
                EvacuationLevel = evacLevel?.Name,
                StairDirectionUsed = stairUse,
                ExcludedRooms = excluded.Select(r => $"{r.Number} {r.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString()}").ToList(),
                Exits = exits.Select(e => new { ElementId = e.Door.Id.GetIdValue(), e.Kind, e.Label, DestMm = new[] { Math.Round(e.Dest.X * 304.8), Math.Round(e.Dest.Y * 304.8) } }).ToList(),
                WalkingLimitM = walkLimit,
                RepeatLimitM = repeatLimit,
                ReviewText = string.Join("\n", all),
                TextNoteId = noteId,
                GroupIds = groupIds,
                DeletedOldGroupTypes = deletedTypes,
                DeletedOldReviewNotes = deletedNotes,
                StackedPartitionGroupId = stackedGroup,
                Paths = results,
                Warnings = warnings,
                Diagnostics = diagnostics
            };
        }

        private static List<IrPathSeg> IrStraightArrow(XYZ start, XYZ next, double lengthM)
        {
            var line = new List<IrPathSeg>();
            double length = Math.Min(lengthM, start.DistanceTo(next) * .3048);
            if (length < .005) return line;
            var d = (next-start).Normalize();
            double dx = d.X, dy = d.Y, sx = start.X * .3048, sy = start.Y * .3048;
            double ex = sx + dx * length, ey = sy + dy * length;
            line.Add(new IrPathSeg { X0 = sx, Y0 = sy, X1 = ex, Y1 = ey });
            double h = Math.Min(.3, length / 3), w = .4 * h;
            double bx = ex - dx * h, by = ey - dy * h, nx = -dy, ny = dx;
            double lx = bx + nx * w, ly = by + ny * w, rx = bx - nx * w, ry = by - ny * w;
            line.Add(new IrPathSeg { X0 = ex, Y0 = ey, X1 = lx, Y1 = ly });
            line.Add(new IrPathSeg { X0 = lx, Y0 = ly, X1 = rx, Y1 = ry });
            line.Add(new IrPathSeg { X0 = rx, Y0 = ry, X1 = ex, Y1 = ey });
            return line;
        }

        #endregion
    }
}
