using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;

#if REVIT2025_OR_GREATER
using IdType = System.Int64;
#else
using IdType = System.Int32;
#endif

namespace RevitMCP.Core
{
    /// <summary>
    /// create_wall_face_finish: model a single-layer Basic Wall finish against the real side faces of host walls.
    ///
    /// Method (all decisions are enforced in code, nothing is assumed from a particular project):
    /// - Hosts: wallIds, otherwise the current selection. Only straight, vertical, non-stacked Basic Walls whose
    ///   level / base offset / phase / design option can be read are accepted. Anything else refuses the whole batch.
    /// - Geometry: the finish follows the host's actual exterior / interior side face (HostObjectUtils.GetSideFaces),
    ///   so its ends are trimmed to where the host face really ends (joins, T-junctions). Every face edge must be a
    ///   straight line parallel or perpendicular to the wall, and the face must be a rectangle of the requested
    ///   height minus rectangular openings. Each opening must be traced to a door / window / opening insert of the host
    ///   and is preserved by dividing the finish into rectangles around the void. Proven rectangular intersections
    ///   across the full finish thickness are removed using the same layout. Ambiguous geometry is refused.
    /// - Finish wall: independent Basic Wall, explicit type, host level, piece base offset and unconnected height,
    ///   Location Line = Wall Centerline, non-structural, not room bounding, host Phase Created / Demolished,
    ///   created in the active design option, which must equal the host's design option. End joins are disallowed
    ///   immediately after creation and geometry joins are removed if Revit adds any.
    /// - Corners: where two planned finishes of different hosts overlap at a perpendicular corner, the finish of the
    ///   host with the higher id is trimmed back by the overlap. Any other overlap (also with existing walls) refuses.
    /// - Idempotency: an existing wall that matches the plan in type, centerline, level, offset, height, flags, phase,
    ///   design option and volume is reported as AlreadyFinished and skipped.
    /// - A transaction group covers creation and verification. Dry run commits the trial transaction for Revit failure
    ///   processing and rolls back the group. Application assimilates only after verification.
    /// </summary>
    public partial class CommandExecutor
    {
        #region create_wall_face_finish

        private const double WfMmPerFoot = 304.8;
        private const double WfTolFt = 0.5 / WfMmPerFoot;          // geometric tolerance, 0.5 mm
        private const double WfVerifyTolFt = 1.0 / WfMmPerFoot;    // read-back tolerance, 1 mm
        private const double WfVolumeRelTol = 0.003;
        private const double WfOverlapVolumeFt3 = 1e-8;

        private sealed class WfRequest
        {
            public Document Doc;
            public WallType FinishType;
            public double ThicknessFt;
            public double HeightFt;
            public readonly Dictionary<IdType, Wall> Replacements = new Dictionary<IdType, Wall>();
            public bool Exterior;
            public bool Interior;
            public bool ActiveOptionKnown;
            public ElementId ActiveOptionId = ElementId.InvalidElementId;
        }

        private sealed class WfGap
        {
            public double U0, U1, V0, V1;
            public List<IdType> InsertIds = new List<IdType>();
        }

        private sealed class WfInsertBox
        {
            public IdType Id;
            public double U0, U1, Z0, Z1;
        }

        private sealed class WfHostPlan
        {
            public IdType Id;
            public Wall Host;
            public string TypeName;
            public List<string> Refusals = new List<string>();
            public List<string> Notes = new List<string>();
            public XYZ Start;
            public XYZ D;
            public ElementId LevelId = ElementId.InvalidElementId;
            public double BaseOffset;
            public int RoomBounding;
            public WorksetId FinishWorkset;
            public double BaseZ;
            public double LevelElevation;
            public ElementId CreatedPhase = ElementId.InvalidElementId;
            public ElementId DemolishedPhase = ElementId.InvalidElementId;
            public ElementId OptionId = ElementId.InvalidElementId;
            public List<WfSegment> Segments = new List<WfSegment>();
        }

        private sealed class WfSegment
        {
            public WfHostPlan Host;
            public string Side;
            public int FaceIndex;
            public int PieceIndex;
            public XYZ N;
            public double S;
            public double U0, U1, OrigU0, OrigU1;
            public double BaseZ, HeightFt, ThicknessFt;
            public List<WfGap> Gaps = new List<WfGap>();
            public string Action = "Create";   // Create | Skip | Refuse
            public List<string> Reasons = new List<string>();
            public IdType ExistingId;
            public double ExpectedVolume;
            public Wall Created;
            public List<string> JoinsRemoved = new List<string>();
            public double TrimStartFt, TrimEndFt;

            public WfSegment CopyPiece(WfGap bounds, int index)
            {
                var piece = (WfSegment)MemberwiseClone();
                piece.PieceIndex = index;
                piece.U0 = bounds.U0;
                piece.U1 = bounds.U1;
                piece.BaseZ = bounds.V0;
                piece.HeightFt = bounds.V1 - bounds.V0;
                piece.TrimStartFt = bounds.U0 - OrigU0;
                piece.TrimEndFt = OrigU1 - bounds.U1;
                piece.Reasons = new List<string>();
                piece.JoinsRemoved = new List<string>();
                return piece;
            }
        }

        private sealed class WfFailurePreprocessor : IFailuresPreprocessor
        {
            public readonly List<string> Warnings = new List<string>();
            public readonly List<string> Errors = new List<string>();

            public FailureProcessingResult PreprocessFailures(FailuresAccessor accessor)
            {
                foreach (FailureMessageAccessor message in accessor.GetFailureMessages())
                {
                    if (message.GetSeverity() == FailureSeverity.Warning)
                    {
                        Warnings.Add(message.GetDescriptionText());
                        accessor.DeleteWarning(message);
                        continue;
                    }
                    string ids = string.Join(", ", message.GetFailingElementIds().Select(i => i.GetIdValue().ToString()));
                    Errors.Add(message.GetDescriptionText() + " [elements: " + ids + "]");
                }
                return Errors.Count > 0 ? FailureProcessingResult.ProceedWithRollBack : FailureProcessingResult.Continue;
            }
        }

        private static double WfMm(double feet)
        {
            return Math.Round(feet * WfMmPerFoot, 2);
        }

        private static void WfRefuse(WfSegment s, string reason)
        {
            s.Action = "Refuse";
            s.Reasons.Add(reason);
        }

        private static XYZ WfPoint(WfSegment s, double u, double w, double z)
        {
            XYZ o = s.Host.Start;
            XYZ d = s.Host.D;
            return new XYZ(o.X + d.X * u + s.N.X * w, o.Y + d.Y * u + s.N.Y * w, z);
        }

        // DesignOption.GetActiveDesignOptionId is resolved by reflection so the single csproj compiles against
        // every supported Revit API; when it is unavailable the active option is reported as unknown (fail closed).
        private static bool WfTryGetActiveDesignOption(Document doc, out ElementId optionId)
        {
            optionId = ElementId.InvalidElementId;
            try
            {
                MethodInfo getActive = typeof(DesignOption).GetMethod("GetActiveDesignOptionId",
                    BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(Document) }, null);
                if (getActive == null) return false;
                optionId = getActive.Invoke(null, new object[] { doc }) as ElementId ?? ElementId.InvalidElementId;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static List<Solid> WfSolids(Element e)
        {
            var result = new List<Solid>();
            GeometryElement ge = e.get_Geometry(new Options { DetailLevel = ViewDetailLevel.Fine, ComputeReferences = false });
            if (ge == null) return result;
            foreach (GeometryObject go in ge)
            {
                Solid solid = go as Solid;
                if (solid != null)
                {
                    if (solid.Volume > 1e-9) result.Add(solid);
                    continue;
                }
                GeometryInstance gi = go as GeometryInstance;
                if (gi == null) continue;
                foreach (GeometryObject inner in gi.GetInstanceGeometry())
                {
                    Solid innerSolid = inner as Solid;
                    if (innerSolid != null && innerSolid.Volume > 1e-9) result.Add(innerSolid);
                }
            }
            return result;
        }

        private static double WfVolume(Element e)
        {
            return WfSolids(e).Sum(s => s.Volume);
        }

        private static List<WfInsertBox> WfInsertBoxes(WfHostPlan hp)
        {
            var boxes = new List<WfInsertBox>();
            Document doc = hp.Host.Document;
            foreach (ElementId id in hp.Host.FindInserts(true, false, true, true))
            {
                BoundingBoxXYZ bb = doc.GetElement(id)?.get_BoundingBox(null);
                if (bb == null) continue;
                double u0 = double.MaxValue, u1 = double.MinValue, z0 = double.MaxValue, z1 = double.MinValue;
                foreach (double x in new[] { bb.Min.X, bb.Max.X })
                    foreach (double y in new[] { bb.Min.Y, bb.Max.Y })
                        foreach (double z in new[] { bb.Min.Z, bb.Max.Z })
                        {
                            XYZ p = bb.Transform != null ? bb.Transform.OfPoint(new XYZ(x, y, z)) : new XYZ(x, y, z);
                            double u = (p - hp.Start).DotProduct(hp.D);
                            u0 = Math.Min(u0, u); u1 = Math.Max(u1, u);
                            z0 = Math.Min(z0, p.Z); z1 = Math.Max(z1, p.Z);
                        }
                boxes.Add(new WfInsertBox { Id = id.GetIdValue(), U0 = u0, U1 = u1, Z0 = z0, Z1 = z1 });
            }
            return boxes;
        }

        private static bool WfGapsTouch(WfGap a, WfGap b)
        {
            return a.U0 - WfTolFt <= b.U1 && b.U0 - WfTolFt <= a.U1 &&
                   a.V0 - WfTolFt <= b.V1 && b.V0 - WfTolFt <= a.V1;
        }

        /// <summary>
        /// Analyses one planar host side face in the wall's (u along the wall, v = Z) frame. Fills the segment extents
        /// and the rectangular gaps (openings); refuses the segment on any geometry that is not verifiably regular.
        /// </summary>
        private static void WfAnalyseFace(WfRequest req, WfHostPlan hp, WfSegment seg, PlanarFace face, List<WfInsertBox> inserts)
        {
            var horizontal = new List<double[]>();   // u0, u1, v
            var us = new List<double>();
            double vMin = double.MaxValue, vMax = double.MinValue;

            IList<CurveLoop> loops = face.GetEdgesAsCurveLoops();
            if (loops == null || loops.Count == 0) { WfRefuse(seg, "The side face has no boundary loops."); return; }

            foreach (CurveLoop loop in loops)
            {
                foreach (Curve curve in loop)
                {
                    Line line = curve as Line;
                    if (line == null)
                    {
                        WfRefuse(seg, "The side face has a non-straight edge (arc or spline), so its boundary or an opening is not a regular rectangle.");
                        return;
                    }
                    XYZ a = line.GetEndPoint(0);
                    XYZ b = line.GetEndPoint(1);
                    double ua = (a - hp.Start).DotProduct(hp.D);
                    double ub = (b - hp.Start).DotProduct(hp.D);
                    double du = Math.Abs(ub - ua);
                    double dz = Math.Abs(b.Z - a.Z);
                    us.Add(ua); us.Add(ub);
                    vMin = Math.Min(vMin, Math.Min(a.Z, b.Z));
                    vMax = Math.Max(vMax, Math.Max(a.Z, b.Z));
                    if (du <= WfTolFt && dz <= WfTolFt) continue;
                    if (dz <= WfTolFt) horizontal.Add(new[] { ua, ub, (a.Z + b.Z) / 2 });
                    else if (du > WfTolFt)
                    {
                        WfRefuse(seg, "The side face has an inclined edge; only edges parallel or perpendicular to the wall are supported.");
                        return;
                    }
                }
            }

            us.Sort();
            var breakpoints = new List<double>();
            foreach (double u in us)
                if (breakpoints.Count == 0 || u - breakpoints[breakpoints.Count - 1] > WfTolFt) breakpoints.Add(u);
            if (breakpoints.Count < 2) { WfRefuse(seg, "The side face has no usable length."); return; }

            seg.OrigU0 = seg.U0 = breakpoints[0];
            seg.OrigU1 = seg.U1 = breakpoints[breakpoints.Count - 1];

            if (Math.Abs(vMin - hp.BaseZ) > WfTolFt)
            {
                WfRefuse(seg, $"The side face bottom ({WfMm(vMin)} mm) differs from the host base ({WfMm(hp.BaseZ)} mm); base extension, attached base or an edited profile is not supported.");
                return;
            }
            if (vMax < hp.BaseZ + req.HeightFt - WfTolFt)
            {
                WfRefuse(seg, $"heightMm exceeds the host side face height ({WfMm(vMax - vMin)} mm); lower heightMm.");
                return;
            }
            seg.BaseZ = hp.BaseZ;
            double finishTop = seg.BaseZ + seg.HeightFt;

            // Strip decomposition: in every strip between u breakpoints, the face is a union of v intervals;
            // only missing material within the finish height affects the finish.
            var stripGaps = new List<WfGap>();
            for (int i = 0; i < breakpoints.Count - 1; i++)
            {
                double uA = breakpoints[i], uB = breakpoints[i + 1];
                double mid = (uA + uB) / 2;
                List<double> vs = horizontal
                    .Where(e => Math.Min(e[0], e[1]) <= mid && Math.Max(e[0], e[1]) >= mid)
                    .Select(e => e[2]).OrderBy(v => v).ToList();
                if (vs.Count == 0 || vs.Count % 2 != 0)
                {
                    WfRefuse(seg, "The side face boundary is not a closed orthogonal outline (unbalanced edges); cannot verify openings.");
                    return;
                }
                var inside = new List<double[]>();
                for (int k = 0; k < vs.Count; k += 2)
                {
                    if (inside.Count > 0 && vs[k] - inside[inside.Count - 1][1] <= WfTolFt)
                        inside[inside.Count - 1][1] = vs[k + 1];
                    else
                        inside.Add(new[] { vs[k], vs[k + 1] });
                }
                double prev = vMin;
                foreach (double[] interval in inside)
                {
                    double gapTop = Math.Min(interval[0], finishTop);
                    if (gapTop - prev > WfTolFt)
                        stripGaps.Add(new WfGap { U0 = uA, U1 = uB, V0 = prev, V1 = gapTop });
                    prev = Math.Max(prev, interval[1]);
                }
                if (finishTop - prev > WfTolFt)
                    stripGaps.Add(new WfGap { U0 = uA, U1 = uB, V0 = prev, V1 = finishTop });
            }

            // Merge strips that carry the same gap into rectangles.
            var rects = new List<WfGap>();
            foreach (WfGap g in stripGaps)
            {
                WfGap open = rects.FirstOrDefault(r => Math.Abs(r.U1 - g.U0) <= WfTolFt &&
                                                       Math.Abs(r.V0 - g.V0) <= WfTolFt && Math.Abs(r.V1 - g.V1) <= WfTolFt);
                if (open != null) open.U1 = g.U1;
                else rects.Add(new WfGap { U0 = g.U0, U1 = g.U1, V0 = g.V0, V1 = g.V1 });
            }
            for (int i = 0; i < rects.Count; i++)
                for (int j = i + 1; j < rects.Count; j++)
                    if (WfGapsTouch(rects[i], rects[j]))
                    {
                        WfRefuse(seg, "An opening in the side face is not a single regular rectangle (L-shaped, stepped or touching another opening).");
                        return;
                    }

            foreach (WfGap r in rects)
            {
                foreach (WfInsertBox box in inserts)
                {
                    double ou = Math.Min(r.U1, box.U1) - Math.Max(r.U0, box.U0);
                    double ov = Math.Min(r.V1, box.Z1) - Math.Max(r.V0, box.Z0);
                    if (ou > WfTolFt && ov > WfTolFt) r.InsertIds.Add(box.Id);
                }
                if (r.InsertIds.Count == 0)
                {
                    WfRefuse(seg, $"A cut-out in the side face (u {WfMm(r.U0 - seg.OrigU0)}..{WfMm(r.U1 - seg.OrigU0)} mm from the face start, z {WfMm(r.V0 - hp.BaseZ)}..{WfMm(r.V1 - hp.BaseZ)} mm above the base) does not match any door, window or opening inserted in the host; profile edits and stepped outlines are not supported.");
                    return;
                }
            }
            seg.Gaps = rects;
        }

        private static XYZ[] WfQuad(WfSegment s)
        {
            return new[]
            {
                WfPoint(s, s.U0, s.S, 0), WfPoint(s, s.U1, s.S, 0),
                WfPoint(s, s.U1, s.S + s.ThicknessFt, 0), WfPoint(s, s.U0, s.S + s.ThicknessFt, 0)
            };
        }

        private static bool WfQuadsOverlap(XYZ[] a, XYZ[] b)
        {
            foreach (XYZ[] q in new[] { a, b })
            {
                foreach (int corner in new[] { 1, 3 })
                {
                    XYZ e = q[corner] - q[0];
                    XYZ axis = new XYZ(-e.Y, e.X, 0);
                    if (axis.GetLength() < 1e-9) continue;
                    axis = axis.Normalize();
                    double aMin = a.Min(p => p.DotProduct(axis)), aMax = a.Max(p => p.DotProduct(axis));
                    double bMin = b.Min(p => p.DotProduct(axis)), bMax = b.Max(p => p.DotProduct(axis));
                    if (Math.Min(aMax, bMax) - Math.Max(aMin, bMin) <= WfTolFt) return false;
                }
            }
            return true;
        }

        private static bool WfSegmentsOverlap(WfSegment a, WfSegment b)
        {
            if (Math.Min(a.BaseZ + a.HeightFt, b.BaseZ + b.HeightFt) - Math.Max(a.BaseZ, b.BaseZ) <= WfTolFt) return false;
            return WfQuadsOverlap(WfQuad(a), WfQuad(b));
        }

        /// <summary>Trims segment x back from the overlap with y. Returns a problem text, or null.</summary>
        private static string WfTrim(WfSegment x, WfSegment y)
        {
            if (Math.Abs(x.Host.D.DotProduct(y.Host.D)) > 0.01)
                return "Two finishes overlap but their hosts are not perpendicular, so no corner trim is defined.";
            double a = double.MaxValue, b = double.MinValue;
            foreach (XYZ p in WfQuad(y))
            {
                double u = (p - x.Host.Start).DotProduct(x.Host.D);
                a = Math.Min(a, u); b = Math.Max(b, u);
            }
            double lo = Math.Max(a, x.U0), hi = Math.Min(b, x.U1);
            bool atStart = lo <= x.U0 + WfTolFt;
            bool atEnd = hi >= x.U1 - WfTolFt;
            if (atStart == atEnd)
                return "The overlap with a neighbouring finish is not confined to exactly one end of the finish.";
            if ((atStart ? x.U1 - hi : lo - x.U0) <= WfTolFt)
                return "The corner trim leaves no finish length.";
            if (atStart) { x.TrimStartFt += hi - x.U0; x.U0 = hi; }
            else { x.TrimEndFt += x.U1 - lo; x.U1 = lo; }
            return null;
        }

        private static void WfResolveCorners(List<WfSegment> segments)
        {
            int guard = segments.Count * segments.Count * 2 + 4;
            bool changed = true;
            while (changed && guard-- > 0)
            {
                changed = false;
                for (int i = 0; i < segments.Count; i++)
                    for (int j = i + 1; j < segments.Count; j++)
                    {
                        WfSegment a = segments[i], b = segments[j];
                        if (a.Action == "Refuse" || b.Action == "Refuse") continue;
                        if (!WfSegmentsOverlap(a, b)) continue;
                        if (a.Host.Id == b.Host.Id)
                        {
                            WfRefuse(a, "Two finish segments of the same host overlap.");
                            WfRefuse(b, "Two finish segments of the same host overlap.");
                            continue;
                        }
                        WfSegment x = a.Host.Id > b.Host.Id ? a : b;
                        WfSegment y = x == a ? b : a;
                        string problem = WfTrim(x, y);
                        if (problem != null && WfTrim(y, x) == null)
                            problem = null;
                        if (problem != null)
                        {
                            WfRefuse(x, $"{problem} (neighbour finish on host {y.Host.Id})");
                            WfRefuse(y, $"{problem} (neighbour finish on host {x.Host.Id})");
                        }
                        else changed = true;
                    }
            }
            foreach (WfSegment s in segments)
            {
                if (s.Action == "Refuse") continue;
                s.ExpectedVolume = (s.U1 - s.U0) * s.HeightFt * s.ThicknessFt;
            }
            for (int i = 0; i < segments.Count; i++)
                for (int j = i + 1; j < segments.Count; j++)
                    if (segments[i].Action != "Refuse" && segments[j].Action != "Refuse" && WfSegmentsOverlap(segments[i], segments[j]))
                    {
                        WfRefuse(segments[i], $"Still overlaps the planned finish of host {segments[j].Host.Id} after corner trimming.");
                        WfRefuse(segments[j], $"Still overlaps the planned finish of host {segments[i].Host.Id} after corner trimming.");
                    }
        }

        private static WfHostPlan WfPlanHost(WfRequest req, IdType id)
        {
            Document doc = req.Doc;
            var hp = new WfHostPlan { Id = id };
            Wall wall = doc.GetElement(new ElementId(id)) as Wall;
            if (wall == null) { hp.Refusals.Add("Element is not a wall."); return hp; }
            hp.Host = wall;
            WallType type = wall.WallType;
            hp.TypeName = type?.Name;

            if (type == null || type.Kind != WallKind.Basic)
                hp.Refusals.Add("Host is not a Basic Wall (curtain and stacked walls are not supported).");
            if (wall.IsStackedWallMember)
                hp.Refusals.Add("Host is a stacked wall member.");
            if (type != null && type.Id == req.FinishType.Id)
                hp.Refusals.Add("Host already uses the finish wall type; refusing to finish a finish.");
            if (wall.CrossSection != WallCrossSection.Vertical)
                hp.Refusals.Add("Host cross section is not vertical (slanted or tapered walls are not supported).");

            Line line = (wall.Location as LocationCurve)?.Curve as Line;
            if (line == null) hp.Refusals.Add("Host location is not a straight line.");

            Level level = doc.GetElement(wall.LevelId) as Level;
            if (level == null) hp.Refusals.Add("Host base level cannot be resolved.");

            Parameter offsetParam = wall.get_Parameter(BuiltInParameter.WALL_BASE_OFFSET);
            if (offsetParam == null || !offsetParam.HasValue) hp.Refusals.Add("Host base offset cannot be read.");

            ElementId createdPhase = wall.CreatedPhaseId;
            if (createdPhase == ElementId.InvalidElementId || !(doc.GetElement(createdPhase) is Phase))
                hp.Refusals.Add("Host Phase Created is missing or invalid.");
            ElementId demolishedPhase = wall.DemolishedPhaseId;
            if (demolishedPhase != ElementId.InvalidElementId && !(doc.GetElement(demolishedPhase) is Phase))
                hp.Refusals.Add("Host Phase Demolished does not resolve to a phase.");

            hp.OptionId = wall.DesignOption?.Id ?? ElementId.InvalidElementId;
            if (!req.ActiveOptionKnown)
                hp.Refusals.Add("The active design option cannot be determined in this Revit version.");
            else if (hp.OptionId != req.ActiveOptionId)
                hp.Refusals.Add("Host design option differs from the active design option; activate the host's option (or Main Model) first.");

            if (hp.Refusals.Count > 0) return hp;

            XYZ s = line.GetEndPoint(0), e = line.GetEndPoint(1);
            XYZ flat = new XYZ(e.X - s.X, e.Y - s.Y, 0);
            if (Math.Abs(e.Z - s.Z) > WfTolFt || flat.GetLength() <= WfTolFt)
            {
                hp.Refusals.Add("Host location line is sloped or has no plan length.");
                return hp;
            }
            hp.Start = s;
            hp.D = flat.Normalize();
            hp.LevelId = level.Id;
            hp.LevelElevation = level.Elevation;
            hp.BaseOffset = offsetParam.AsDouble();
            hp.BaseZ = level.Elevation + hp.BaseOffset;
            hp.CreatedPhase = createdPhase;
            hp.DemolishedPhase = demolishedPhase;

            List<WfInsertBox> inserts = WfInsertBoxes(hp);
            var sides = new List<KeyValuePair<string, ShellLayerType>>();
            if (req.Exterior) sides.Add(new KeyValuePair<string, ShellLayerType>("Exterior", ShellLayerType.Exterior));
            if (req.Interior) sides.Add(new KeyValuePair<string, ShellLayerType>("Interior", ShellLayerType.Interior));

            foreach (KeyValuePair<string, ShellLayerType> side in sides)
            {
                IList<Reference> refs = null;
                try { refs = HostObjectUtils.GetSideFaces(wall, side.Value); }
                catch (Exception ex) { hp.Refusals.Add($"{side.Key} side faces cannot be read: {ex.Message}"); continue; }
                if (refs == null || refs.Count == 0) { hp.Refusals.Add($"Host has no {side.Key} side face."); continue; }

                for (int i = 0; i < refs.Count; i++)
                {
                    var seg = new WfSegment
                    {
                        Host = hp, Side = side.Key, FaceIndex = i,
                        HeightFt = req.HeightFt, ThicknessFt = req.ThicknessFt
                    };
                    hp.Segments.Add(seg);

                    PlanarFace face = wall.GetGeometryObjectFromReference(refs[i]) as PlanarFace;
                    if (face == null) { WfRefuse(seg, "Side face is not planar."); continue; }
                    XYZ n = face.FaceNormal;
                    if (Math.Abs(n.Z) > 1e-4 || Math.Abs(n.DotProduct(hp.D)) > 1e-4)
                    {
                        WfRefuse(seg, "Side face is not vertical and parallel to the wall.");
                        continue;
                    }
                    seg.N = new XYZ(n.X, n.Y, 0).Normalize();
                    double orient = seg.N.DotProduct(wall.Orientation);
                    if ((side.Value == ShellLayerType.Exterior && orient <= 0.99) || (side.Value == ShellLayerType.Interior && orient >= -0.99))
                    {
                        WfRefuse(seg, "Side face normal disagrees with the wall orientation; refusing an ambiguous side.");
                        continue;
                    }
                    seg.S = (face.Origin - hp.Start).DotProduct(seg.N);
                    WfAnalyseFace(req, hp, seg, face, inserts);
                }
            }
            return hp;
        }

        private static bool WfPlannedSolid(WfSegment s, out Solid solid, out Outline outline)
        {
            solid = null; outline = null;
            double e = WfTolFt;
            double len = s.U1 - s.U0 - 2 * e, thick = s.ThicknessFt - 2 * e, h = s.HeightFt - 2 * e;
            if (len <= 0 || thick <= 0 || h <= 0) return false;
            double z = s.BaseZ + e;
            XYZ[] c =
            {
                WfPoint(s, s.U0 + e, s.S + e, z), WfPoint(s, s.U1 - e, s.S + e, z),
                WfPoint(s, s.U1 - e, s.S + s.ThicknessFt - e, z), WfPoint(s, s.U0 + e, s.S + s.ThicknessFt - e, z)
            };
            double area = 0;
            for (int i = 0; i < 4; i++) area += c[i].X * c[(i + 1) % 4].Y - c[(i + 1) % 4].X * c[i].Y;
            if (area < 0) Array.Reverse(c);
            var loop = new CurveLoop();
            for (int i = 0; i < 4; i++) loop.Append(Line.CreateBound(c[i], c[(i + 1) % 4]));
            solid = GeometryCreationUtilities.CreateExtrusionGeometry(new List<CurveLoop> { loop }, XYZ.BasisZ, h);
            outline = new Outline(
                new XYZ(c.Min(p => p.X) - WfTolFt, c.Min(p => p.Y) - WfTolFt, s.BaseZ - WfTolFt),
                new XYZ(c.Max(p => p.X) + WfTolFt, c.Max(p => p.Y) + WfTolFt, s.BaseZ + s.HeightFt + WfTolFt));
            return true;
        }

        private static string WfMatchExisting(WfRequest req, WfSegment s, Wall w)
        {
            if (w.WallType == null || w.WallType.Id != req.FinishType.Id) return "type differs";
            Line line = (w.Location as LocationCurve)?.Curve as Line;
            if (line == null) return "location is not a straight line";
            XYZ p0 = WfPoint(s, s.U0, s.S + s.ThicknessFt / 2, 0);
            XYZ p1 = WfPoint(s, s.U1, s.S + s.ThicknessFt / 2, 0);
            XYZ a = line.GetEndPoint(0), b = line.GetEndPoint(1);
            Func<XYZ, XYZ, double> d2 = (p, q) => Math.Sqrt((p.X - q.X) * (p.X - q.X) + (p.Y - q.Y) * (p.Y - q.Y));
            bool same = d2(a, p0) <= WfTolFt && d2(b, p1) <= WfTolFt;
            bool reversed = d2(a, p1) <= WfTolFt && d2(b, p0) <= WfTolFt;
            if (!same && !reversed) return "centerline differs";
            if (w.LevelId != s.Host.LevelId) return "base level differs";
            Parameter off = w.get_Parameter(BuiltInParameter.WALL_BASE_OFFSET);
            if (off == null || Math.Abs(off.AsDouble() - (s.BaseZ - s.Host.LevelElevation)) > WfTolFt) return "base offset differs";
            Parameter ht = w.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM);
            Parameter top = w.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE);
            if (ht == null || Math.Abs(ht.AsDouble() - s.HeightFt) > WfTolFt ||
                (top != null && top.AsElementId() != ElementId.InvalidElementId)) return "height differs or top is constrained";
            Parameter loc = w.get_Parameter(BuiltInParameter.WALL_KEY_REF_PARAM);
            if (loc == null || loc.AsInteger() != (int)WallLocationLine.WallCenterline) return "location line is not Wall Centerline";
            Parameter rb = w.get_Parameter(BuiltInParameter.WALL_ATTR_ROOM_BOUNDING);
            if (rb == null || rb.AsInteger() != 0) return "room bounding is on";
            Parameter st = w.get_Parameter(BuiltInParameter.WALL_STRUCTURAL_SIGNIFICANT);
            if (st == null || st.AsInteger() != 0) return "structural flag is on";
            if (w.CreatedPhaseId != s.Host.CreatedPhase || w.DemolishedPhaseId != s.Host.DemolishedPhase) return "phase differs";
            if ((w.DesignOption?.Id ?? ElementId.InvalidElementId) != s.Host.OptionId) return "design option differs";
            double volume = WfVolume(w);
            if (Math.Abs(volume - s.ExpectedVolume) > Math.Max(s.ExpectedVolume * WfVolumeRelTol, 1e-6))
                return "geometry (openings or extent) differs";
            return null;
        }

        private static bool WfCanCoexist(WfSegment finish, Wall other)
        {
            DesignOption hostOption = finish.Host.Host.DesignOption;
            DesignOption otherOption = other.DesignOption;
            if (hostOption != null && otherOption != null && hostOption.Id != otherOption.Id)
            {
                ElementId hostSet = hostOption.get_Parameter(BuiltInParameter.OPTION_SET_ID)?.AsElementId();
                ElementId otherSet = otherOption.get_Parameter(BuiltInParameter.OPTION_SET_ID)?.AsElementId();
                if (hostSet != null && hostSet != ElementId.InvalidElementId && hostSet == otherSet)
                    return false;
            }

            ElementOnPhaseStatus otherStatus = other.GetPhaseStatus(finish.Host.CreatedPhase);
            ElementOnPhaseStatus hostStatus = finish.Host.Host.GetPhaseStatus(other.CreatedPhaseId);
            return otherStatus != ElementOnPhaseStatus.Past && otherStatus != ElementOnPhaseStatus.Demolished &&
                hostStatus != ElementOnPhaseStatus.Past && hostStatus != ElementOnPhaseStatus.Demolished;
        }

        private static List<WfSegment> WfSplitAtAdjacentWalls(WfRequest req, WfSegment s)
        {
            var original = new List<WfSegment> { s };
            if (!WfPlannedSolid(s, out Solid planned, out Outline outline))
                return original;

            var cuts = new List<WfGap>(s.Gaps);
            double top = s.BaseZ + s.HeightFt;
            double[] plannedExtents = WfExtents(new[] { planned }, s);
            var candidates = new FilteredElementCollector(req.Doc).OfClass(typeof(Wall))
                .WherePasses(new BoundingBoxIntersectsFilter(outline)).Cast<Wall>();
            foreach (Wall wall in candidates)
            {
                if (wall.Id == s.Host.Host.Id || req.Replacements.Values.Any(old => old.Id == wall.Id) || !WfCanCoexist(s, wall))
                    continue;
                if (!((wall.Location as LocationCurve)?.Curve is Line line) ||
                    Math.Abs(line.Direction.DotProduct(s.Host.D)) > 0.01)
                    continue;

                try
                {
                    foreach (Solid solid in WfSolids(wall))
                    {
                        Solid overlap = BooleanOperationsUtils.ExecuteBooleanOperation(planned, solid, BooleanOperationsType.Intersect);
                        if (overlap == null || overlap.Volume <= WfOverlapVolumeFt3)
                            continue;
                        double[] bounds = WfExtents(new[] { overlap }, s);
                        double start = bounds[0] <= plannedExtents[0] + WfTolFt ? s.U0 : bounds[0];
                        double end = bounds[1] >= plannedExtents[1] - WfTolFt ? s.U1 : bounds[1];
                        // A single-layer finish cannot keep its specified thickness inside an intersection.
                        // Use the intersecting solid's projected envelope as a square clearance cut.
                        var cut = new WfGap
                        {
                            U0 = start,
                            U1 = end,
                            V0 = bounds[4] <= plannedExtents[4] + WfTolFt ? s.BaseZ : bounds[4],
                            V1 = bounds[5] >= plannedExtents[5] - WfTolFt ? top : bounds[5]
                        };
                        cuts.Add(cut);
                        s.Host.Notes.Add($"{s.Side} face {s.FaceIndex}: allowed clearance around wall {wall.Id.GetIdValue()} " +
                            $"({WfMm(cut.U1 - cut.U0)} × {WfMm(cut.V1 - cut.V0)} mm).");
                    }
                }
                catch (Exception ex)
                {
                    WfRefuse(s, $"Cannot evaluate the finish against adjacent wall {wall.Id.GetIdValue()}: {ex.Message}");
                    return original;
                }
            }

            if (cuts.Count == 0)
                return original;

            var rectangles = new List<WfGap>();
            double[] elevations = cuts.SelectMany(c => new[] { c.V0, c.V1 })
                .Concat(new[] { s.BaseZ, top }).Distinct().OrderBy(z => z).ToArray();
            for (int i = 0; i < elevations.Length - 1; i++)
            {
                double bottom = elevations[i], ceiling = elevations[i + 1];
                double mid = (bottom + ceiling) / 2;
                double cursor = s.U0;
                foreach (WfGap cut in cuts.Where(c => c.V0 < mid && c.V1 > mid).OrderBy(c => c.U0))
                {
                    WfAddFinishBand(rectangles, cursor, cut.U0, bottom, ceiling);
                    cursor = Math.Max(cursor, cut.U1);
                }
                WfAddFinishBand(rectangles, cursor, s.U1, bottom, ceiling);
            }
            double minimumLength = req.Doc.Application.ShortCurveTolerance + 2 * WfTolFt;
            foreach (WfGap sliver in rectangles.Where(r => r.U1 - r.U0 <= minimumLength || r.V1 - r.V0 <= 2 * WfTolFt).ToList())
            {
                s.Host.Notes.Add($"{s.Side} face {s.FaceIndex}: omitted undersized piece " +
                    $"({WfMm(sliver.U1 - sliver.U0)} × {WfMm(sliver.V1 - sliver.V0)} mm).");
                rectangles.Remove(sliver);
            }
            if (rectangles.Count == 0)
            {
                WfRefuse(s, "Openings or adjacent walls leave no usable finish rectangle or a piece below Revit's minimum size.");
                return original;
            }
            return rectangles.Select((r, i) => s.CopyPiece(r, i)).ToList();
        }

        private static void WfAddFinishBand(List<WfGap> rectangles, double start, double end, double bottom, double top)
        {
            if (end - start <= WfTolFt)
                return;
            WfGap previous = rectangles.LastOrDefault(r => r.V1 == bottom && r.U0 == start && r.U1 == end);
            if (previous != null)
                previous.V1 = top;
            else
                rectangles.Add(new WfGap { U0 = start, U1 = end, V0 = bottom, V1 = top });
        }

        private static void WfCheckExisting(WfRequest req, WfSegment s, HashSet<IdType> hostIds)
        {
            Document doc = req.Doc;
            Solid planned; Outline outline;
            if (!WfPlannedSolid(s, out planned, out outline)) { WfRefuse(s, "Finish is too small to check for overlaps."); return; }

            var overlaps = new List<Wall>();
            foreach (Wall w in new FilteredElementCollector(doc).OfClass(typeof(Wall)).WherePasses(new BoundingBoxIntersectsFilter(outline)).Cast<Wall>())
            {
                if (w.Id.GetIdValue() == s.Host.Id || req.Replacements.Values.Any(old => old.Id == w.Id) || !WfCanCoexist(s, w)) continue;
                try
                {
                    foreach (Solid other in WfSolids(w))
                    {
                        Solid common = BooleanOperationsUtils.ExecuteBooleanOperation(planned, other, BooleanOperationsType.Intersect);
                        if (common != null && common.Volume > WfOverlapVolumeFt3) { overlaps.Add(w); break; }
                    }
                }
                catch (Exception ex)
                {
                    WfRefuse(s, $"Cannot evaluate overlap with wall {w.Id.GetIdValue()}: {ex.Message}");
                    return;
                }
            }
            if (overlaps.Count == 0) return;

            if (overlaps.Count == 1 && !hostIds.Contains(overlaps[0].Id.GetIdValue()))
            {
                string mismatch = WfMatchExisting(req, s, overlaps[0]);
                if (mismatch == null)
                {
                    s.Action = "Skip";
                    s.ExistingId = overlaps[0].Id.GetIdValue();
                    s.Reasons.Add("AlreadyFinished: an existing wall matches the planned finish.");
                    return;
                }
                WfRefuse(s, $"Overlaps existing wall {overlaps[0].Id.GetIdValue()} which does not match the plan ({mismatch}). Remove or fix it first.");
                return;
            }
            WfRefuse(s, "Overlaps existing wall(s): " + string.Join(", ", overlaps.Select(w => w.Id.GetIdValue())) +
                ". If these are finishes of an adjacent host, include that host in the same request so corners are trimmed consistently.");
        }

        private static double[] WfExtents(IEnumerable<Solid> solids, WfSegment s)
        {
            // [uMin, uMax, wMin, wMax, zMin, zMax]
            double[] r = { double.MaxValue, double.MinValue, double.MaxValue, double.MinValue, double.MaxValue, double.MinValue };
            foreach (Solid solid in solids)
                foreach (Edge edge in solid.Edges)
                    foreach (XYZ p in new[] { edge.AsCurve().GetEndPoint(0), edge.AsCurve().GetEndPoint(1) })
                    {
                        double u = (p - s.Host.Start).DotProduct(s.Host.D);
                        double w = (p - s.Host.Start).DotProduct(s.N);
                        r[0] = Math.Min(r[0], u); r[1] = Math.Max(r[1], u);
                        r[2] = Math.Min(r[2], w); r[3] = Math.Max(r[3], w);
                        r[4] = Math.Min(r[4], p.Z); r[5] = Math.Max(r[5], p.Z);
                    }
            return r;
        }

        private static void WfVerify(WfRequest req, WfSegment s, List<string> problems)
        {
            Wall w = s.Created;
            string tag = $"Host {s.Host.Id} {s.Side}[{s.FaceIndex}] -> wall {w.Id.GetIdValue()}: ";

            if (w.WallType.Id != req.FinishType.Id) problems.Add(tag + "wall type is not the requested finish type.");
            if (w.LevelId != s.Host.LevelId) problems.Add(tag + "base level differs from the host.");
            Parameter off = w.get_Parameter(BuiltInParameter.WALL_BASE_OFFSET);
            if (off == null || Math.Abs(off.AsDouble() - (s.BaseZ - s.Host.LevelElevation)) > WfVerifyTolFt)
                problems.Add(tag + "base offset differs from the planned piece.");
            Parameter ht = w.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM);
            if (ht == null || Math.Abs(ht.AsDouble() - s.HeightFt) > WfVerifyTolFt) problems.Add(tag + "height differs from heightMm.");
            Parameter top = w.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE);
            if (top != null && top.AsElementId() != ElementId.InvalidElementId) problems.Add(tag + "top is constrained to a level.");
            Parameter loc = w.get_Parameter(BuiltInParameter.WALL_KEY_REF_PARAM);
            if (loc == null || loc.AsInteger() != (int)WallLocationLine.WallCenterline) problems.Add(tag + "location line is not Wall Centerline.");
            Parameter rb = w.get_Parameter(BuiltInParameter.WALL_ATTR_ROOM_BOUNDING);
            if (rb == null || rb.AsInteger() != s.Host.RoomBounding) problems.Add(tag + "Room Bounding differs from the plan.");
            if (s.Host.FinishWorkset != null && w.WorksetId.IntegerValue != s.Host.FinishWorkset.IntegerValue)
                problems.Add(tag + "Workset differs from the replaced finish.");
            Parameter st = w.get_Parameter(BuiltInParameter.WALL_STRUCTURAL_SIGNIFICANT);
            if (st == null || st.AsInteger() != 0) problems.Add(tag + "Structural flag is on.");
            if (w.CreatedPhaseId != s.Host.CreatedPhase) problems.Add(tag + "Phase Created differs from the plan.");
            if (w.DemolishedPhaseId != s.Host.DemolishedPhase) problems.Add(tag + "Phase Demolished differs from the plan.");
            if ((w.DesignOption?.Id ?? ElementId.InvalidElementId) != s.Host.OptionId) problems.Add(tag + "design option differs from the host.");
            if (WallUtils.IsWallJoinAllowedAtEnd(w, 0) || WallUtils.IsWallJoinAllowedAtEnd(w, 1)) problems.Add(tag + "an end join is still allowed.");
            if (w.Orientation.DotProduct(s.N) < 0.99) problems.Add(tag + "wall orientation does not face away from the host.");

            Line line = (w.Location as LocationCurve)?.Curve as Line;
            if (line == null) problems.Add(tag + "location is not a straight line.");
            else
            {
                XYZ p0 = WfPoint(s, s.U0, s.S + s.ThicknessFt / 2, 0);
                XYZ p1 = WfPoint(s, s.U1, s.S + s.ThicknessFt / 2, 0);
                XYZ a = line.GetEndPoint(0), b = line.GetEndPoint(1);
                Func<XYZ, XYZ, double> d2 = (p, q) => Math.Sqrt((p.X - q.X) * (p.X - q.X) + (p.Y - q.Y) * (p.Y - q.Y));
                bool ok = (d2(a, p0) <= WfVerifyTolFt && d2(b, p1) <= WfVerifyTolFt) || (d2(a, p1) <= WfVerifyTolFt && d2(b, p0) <= WfVerifyTolFt);
                if (!ok) problems.Add(tag + "centerline is not where it was planned.");
            }

            List<Solid> solids = WfSolids(w);
            if (solids.Count == 0) { problems.Add(tag + "no geometry could be read back."); return; }
            double[] ex = WfExtents(solids, s);
            if (Math.Abs(ex[0] - s.U0) > WfVerifyTolFt || Math.Abs(ex[1] - s.U1) > WfVerifyTolFt) problems.Add(tag + "length extents differ from the host face (trimmed endpoints).");
            if (Math.Abs(ex[2] - s.S) > WfVerifyTolFt || Math.Abs(ex[3] - (s.S + s.ThicknessFt)) > WfVerifyTolFt) problems.Add(tag + "finish is not flush against the host face or its thickness differs.");
            if (Math.Abs(ex[4] - s.BaseZ) > WfVerifyTolFt || Math.Abs(ex[5] - (s.BaseZ + s.HeightFt)) > WfVerifyTolFt) problems.Add(tag + "base elevation or height differs from the plan.");
            double volume = solids.Sum(x => x.Volume);
            if (Math.Abs(volume - s.ExpectedVolume) > Math.Max(s.ExpectedVolume * WfVolumeRelTol, 1e-6))
                problems.Add(tag + $"volume {volume:F4} ft3 differs from the planned rectangular piece volume {s.ExpectedVolume:F4} ft3.");
        }

        private static JObject WfSegmentJson(WfSegment s)
        {
            var seg = new JObject
            {
                ["Side"] = s.Side,
                ["FaceIndex"] = s.FaceIndex,
                ["PieceIndex"] = s.PieceIndex,
                ["Action"] = s.Action == "Skip" ? "Skip (AlreadyFinished)" : s.Action,
                ["Reasons"] = new JArray(s.Reasons)
            };
            if (s.N != null && s.Host.Start != null && s.U1 > s.U0)
            {
                XYZ p0 = WfPoint(s, s.U0, s.S + s.ThicknessFt / 2, s.BaseZ) * WfMmPerFoot;
                XYZ p1 = WfPoint(s, s.U1, s.S + s.ThicknessFt / 2, s.BaseZ) * WfMmPerFoot;
                seg["CenterlineStartMm"] = new JArray(Math.Round(p0.X, 2), Math.Round(p0.Y, 2));
                seg["CenterlineEndMm"] = new JArray(Math.Round(p1.X, 2), Math.Round(p1.Y, 2));
                seg["LengthMm"] = WfMm(s.U1 - s.U0);
                seg["HeightMm"] = WfMm(s.HeightFt);
                seg["ThicknessMm"] = WfMm(s.ThicknessFt);
                seg["TrimmedAtStartMm"] = WfMm(s.TrimStartFt);
                seg["TrimmedAtEndMm"] = WfMm(s.TrimEndFt);
                seg["BaseElevationMm"] = WfMm(s.BaseZ);
                var openings = new JArray();
                foreach (WfGap o in s.Gaps)
                    openings.Add(new JObject
                    {
                        ["FromHostFaceStartMm"] = WfMm(o.U0 - s.OrigU0),
                        ["ToHostFaceStartMm"] = WfMm(o.U1 - s.OrigU0),
                        ["BottomAboveHostBaseMm"] = WfMm(o.V0 - s.Host.BaseZ),
                        ["TopAboveHostBaseMm"] = WfMm(o.V1 - s.Host.BaseZ),
                        ["HostInsertIds"] = new JArray(o.InsertIds)
                    });
                seg["Openings"] = openings;
            }
            if (s.ExistingId != 0) seg["ExistingFinishWallId"] = s.ExistingId;
            if (s.Created != null) seg["FinishWallId"] = s.Created.Id.GetIdValue();
            if (s.JoinsRemoved.Count > 0) seg["GeometryJoinsRemoved"] = new JArray(s.JoinsRemoved);
            return seg;
        }

        private static JObject WfResult(bool success, bool committed, bool dryRun, string outcome, string message,
            List<WfHostPlan> plans, WfRequest req, IEnumerable<string> problems, IEnumerable<string> warnings)
        {
            var hosts = new JArray();
            foreach (WfHostPlan hp in plans)
            {
                bool refused = hp.Refusals.Count > 0 || hp.Segments.Any(s => s.Action == "Refuse");
                string status;
                if (refused) status = "Refused";
                else if (hp.Segments.Count > 0 && hp.Segments.All(s => s.Action == "Skip")) status = "AlreadyFinished";
                else if (outcome == "Committed") status = "Created";
                else if (outcome == "DryRun") status = "WouldCreate";
                else status = "NotApplied";
                hosts.Add(new JObject
                {
                    ["WallId"] = hp.Id,
                    ["TypeName"] = hp.TypeName,
                    ["Status"] = status,
                    ["Reasons"] = new JArray(hp.Refusals),
                    ["Notes"] = new JArray(hp.Notes),
                    ["Segments"] = new JArray(hp.Segments.Select(WfSegmentJson))
                });
            }
            return new JObject
            {
                ["Success"] = success,
                ["Committed"] = committed,
                ["DryRun"] = dryRun,
                ["Outcome"] = outcome,
                ["Message"] = message,
                ["FinishWallType"] = req.FinishType.Name,
                ["Walls"] = hosts,
                ["Problems"] = new JArray(problems ?? new string[0]),
                ["Warnings"] = new JArray((warnings ?? new string[0]).Distinct()),
                ["Notes"] = new JArray(
                    "Finish ends are square; at convex corners the two finishes leave a small notch, at concave corners the finish of the host with the higher element id is trimmed.",
                    "Workset of new walls is the active workset; ownership of hosts is not changed.")
            };
        }

        /// <summary>
        /// create_wall_face_finish. See the class summary for the rules; coordinates in mm, defaults to a rolled-back dry run.
        /// </summary>
        private object CreateWallFaceFinish(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            if (doc.IsFamilyDocument)
                throw new InvalidOperationException("create_wall_face_finish requires a project document, not a family document.");

            bool dryRun = parameters["dryRun"]?.Value<bool>() ?? true;
            string side = (parameters["side"]?.Value<string>() ?? "").Trim().ToLowerInvariant();
            if (side != "exterior" && side != "interior" && side != "both")
                throw new ArgumentException("side is required and must be exterior, interior or both.");
            double heightMm = parameters["heightMm"]?.Value<double>() ?? 0;
            if (double.IsNaN(heightMm) || double.IsInfinity(heightMm) || heightMm <= 0)
                throw new ArgumentException("heightMm is required and must be greater than 0.");
            if (parameters["finishWallTypeId"] == null)
                throw new ArgumentException("finishWallTypeId is required.");

            WallType finishType = doc.GetElement(new ElementId(parameters["finishWallTypeId"].Value<IdType>())) as WallType;
            if (finishType == null) throw new ArgumentException("finishWallTypeId is not a wall type.");
            if (finishType.Kind != WallKind.Basic) throw new ArgumentException("The finish wall type must be a Basic Wall type.");
            CompoundStructure cs = finishType.GetCompoundStructure();
            if (cs == null || cs.LayerCount != 1 || !cs.IsVerticallyHomogeneous())
                throw new ArgumentException("The finish wall type must be a Basic Wall type with one layer that runs continuously from bottom to top.");
            double thickness = cs.GetLayerWidth(0);
            if (thickness <= WfTolFt) throw new ArgumentException("The finish wall type layer has no thickness.");

            var req = new WfRequest
            {
                Doc = doc,
                FinishType = finishType,
                ThicknessFt = thickness,
                HeightFt = heightMm / WfMmPerFoot,
                Exterior = side != "interior",
                Interior = side != "exterior"
            };
            req.ActiveOptionKnown = WfTryGetActiveDesignOption(doc, out req.ActiveOptionId);

            List<IdType> hostIds;
            JToken wallIdsToken = parameters["wallIds"];
            if (wallIdsToken != null && wallIdsToken.Type != JTokenType.Null)
            {
                JArray arr = wallIdsToken as JArray;
                if (arr == null || arr.Count == 0) throw new ArgumentException("wallIds must be a non-empty array when provided.");
                hostIds = arr.Select(t => t.Value<IdType>()).Distinct().ToList();
            }
            else
            {
                hostIds = _uiApp.ActiveUIDocument.Selection.GetElementIds().Select(i => i.GetIdValue()).Distinct().ToList();
                if (hostIds.Count == 0) throw new ArgumentException("No wallIds were given and nothing is selected.");
            }

            if (parameters["replaceFinishWallIds"] is JArray replacementIds)
            {
                if (side == "both" || replacementIds.Count != hostIds.Count)
                    throw new ArgumentException("Provide one replacement wall per host, in wallIds order, and select one side.");
                var seen = new HashSet<IdType>(hostIds);
                for (int i = 0; i < hostIds.Count; i++)
                {
                    IdType id = replacementIds[i].Value<IdType>();
                    if (!seen.Add(id) || !(doc.GetElement(new ElementId(id)) is Wall old) ||
                        old.GetTypeId() != finishType.Id || old.Pinned || old.GroupId != ElementId.InvalidElementId ||
                        old.FindInserts(true, true, true, true).Count != 0 ||
                        !((old.Location as LocationCurve)?.Curve is Line))
                        throw new ArgumentException($"Wall {id} is not an eligible finish replacement.");
                    req.Replacements.Add(hostIds[i], old);
                }
            }

            // ---------- plan (no model change) ----------
            var plans = hostIds.OrderBy(i => i).Select(i => WfPlanHost(req, i)).ToList();
            foreach (WfHostPlan plan in plans.Where(p => p.Refusals.Count == 0 && req.Replacements.ContainsKey(p.Id)))
            {
                Wall old = req.Replacements[plan.Id];
                var line = (Line)((LocationCurve)old.Location).Curve;
                BoundingBoxXYZ bounds = old.get_BoundingBox(null);
                double u0 = (line.GetEndPoint(0) - plan.Start).DotProduct(plan.D);
                double u1 = (line.GetEndPoint(1) - plan.Start).DotProduct(plan.D);
                double start = Math.Min(u0, u1), end = Math.Max(u0, u1);
                WfSegment segment = plan.Segments.SingleOrDefault(s => s.Action != "Refuse" &&
                    s.U0 <= start + WfTolFt && s.U1 >= end - WfTolFt &&
                    Math.Abs(s.N.DotProduct(line.GetEndPoint(0) - WfPoint(s, 0, s.S + s.ThicknessFt / 2, s.BaseZ))) <= WfTolFt &&
                    Math.Abs(s.N.DotProduct(line.GetEndPoint(1) - WfPoint(s, 0, s.S + s.ThicknessFt / 2, s.BaseZ))) <= WfTolFt);
                if (segment == null || bounds == null || Math.Abs(bounds.Min.Z - segment.BaseZ) > WfTolFt ||
                    Math.Abs(bounds.Max.Z - segment.BaseZ - segment.HeightFt) > WfTolFt ||
                    old.LevelId != plan.LevelId || (old.DesignOption?.Id ?? ElementId.InvalidElementId) != plan.OptionId)
                {
                    plan.Refusals.Add($"Finish {old.Id.GetIdValue()} does not match the requested face, elevation or design option.");
                    continue;
                }

                plan.CreatedPhase = old.CreatedPhaseId;
                plan.DemolishedPhase = old.DemolishedPhaseId;
                plan.RoomBounding = old.get_Parameter(BuiltInParameter.WALL_ATTR_ROOM_BOUNDING).AsInteger();
                if (doc.IsWorkshared) plan.FinishWorkset = old.WorksetId;
                segment.U0 = segment.OrigU0 = start;
                segment.U1 = segment.OrigU1 = end;
                segment.Gaps = segment.Gaps.Where(g => g.U0 < end && g.U1 > start).Select(g => new WfGap
                {
                    U0 = Math.Max(start, g.U0), U1 = Math.Min(end, g.U1),
                    V0 = g.V0, V1 = g.V1, InsertIds = g.InsertIds
                }).ToList();
                plan.Segments = new List<WfSegment> { segment };
            }

            foreach (WfHostPlan plan in plans)
                plan.Segments = plan.Segments.SelectMany(s => s.Action == "Refuse"
                    ? new List<WfSegment> { s }
                    : WfSplitAtAdjacentWalls(req, s)).ToList();
            var allSegments = plans.SelectMany(p => p.Segments).ToList();
            var live = allSegments.Where(s => s.Action != "Refuse").ToList();
            WfResolveCorners(live);
            var hostIdSet = new HashSet<IdType>(hostIds);
            foreach (WfSegment candidate in allSegments.Where(x => x.Action == "Create").ToList())
                WfCheckExisting(req, candidate, hostIdSet);

            bool anyRefused = plans.Any(p => p.Refusals.Count > 0) || allSegments.Any(s => s.Action == "Refuse");
            if (anyRefused)
                return WfResult(false, false, dryRun, "Refused", "Nothing was changed: at least one wall was refused (see Walls[].Reasons and Segments[].Reasons).", plans, req, null, null);

            List<WfSegment> toCreate = allSegments.Where(s => s.Action == "Create").ToList();
            if (toCreate.Count == 0)
                return WfResult(true, false, dryRun, "NothingToDo", "Every requested finish already exists and matches; nothing to create.", plans, req, null, null);

            // Snapshot volumes of walls around the planned finishes: hosts and neighbours must not change.
            var volumesBefore = new Dictionary<IdType, double>();
            foreach (WfSegment s in toCreate)
            {
                Solid unusedSolid; Outline outline;
                if (!WfPlannedSolid(s, out unusedSolid, out outline)) continue;
                var grown = new Outline(outline.MinimumPoint - new XYZ(0.1, 0.1, 0.1), outline.MaximumPoint + new XYZ(0.1, 0.1, 0.1));
                foreach (Wall w in new FilteredElementCollector(doc).OfClass(typeof(Wall)).WherePasses(new BoundingBoxIntersectsFilter(grown)).Cast<Wall>())
                    if (!volumesBefore.ContainsKey(w.Id.GetIdValue()) && !req.Replacements.Values.Any(old => old.Id == w.Id))
                        volumesBefore[w.Id.GetIdValue()] = WfVolume(w);
            }
            foreach (WfHostPlan hp in plans)
                if (!volumesBefore.ContainsKey(hp.Id)) volumesBefore[hp.Id] = WfVolume(hp.Host);

            // ---------- execute: one transaction, verify before commit ----------
            var preprocessor = new WfFailurePreprocessor();
            var problems = new List<string>();
            using var group = new TransactionGroup(doc, "Create wall face finish");
            if (group.Start() != TransactionStatus.Started)
                throw new InvalidOperationException("Cannot start the wall face finish transaction group.");
            using (Transaction trans = new Transaction(doc, "Create wall face finish"))
            {
                trans.Start();
                FailureHandlingOptions options = trans.GetFailureHandlingOptions();
                options.SetFailuresPreprocessor(preprocessor);
                options.SetClearAfterRollback(true);
                trans.SetFailureHandlingOptions(options);
                try
                {
                    foreach (Wall old in req.Replacements.Values)
                    {
                        ElementId id = old.Id;
                        if (!doc.Delete(id).SequenceEqual(new[] { id }))
                            throw new InvalidOperationException($"Deleting finish {id.GetIdValue()} would also delete dependent elements.");
                    }

                    foreach (WfSegment s in toCreate)
                    {
                        XYZ p0 = WfPoint(s, s.U0, s.S + s.ThicknessFt / 2, s.Host.LevelElevation);
                        XYZ p1 = WfPoint(s, s.U1, s.S + s.ThicknessFt / 2, s.Host.LevelElevation);
                        Wall w = Wall.Create(doc, Line.CreateBound(p0, p1), finishType.Id, s.Host.LevelId,
                            s.HeightFt, s.BaseZ - s.Host.LevelElevation, false, false);
                        s.Created = w;
                        WallUtils.DisallowWallJoinAtEnd(w, 0);
                        WallUtils.DisallowWallJoinAtEnd(w, 1);
                    }
                    doc.Regenerate();

                    foreach (WfSegment s in toCreate)
                    {
                        Wall w = s.Created;
                        Parameter rb = w.get_Parameter(BuiltInParameter.WALL_ATTR_ROOM_BOUNDING);
                        if (rb == null || rb.IsReadOnly || !(rb.AsInteger() == s.Host.RoomBounding || rb.Set(s.Host.RoomBounding)))
                            problems.Add($"Wall {w.Id.GetIdValue()}: Room Bounding cannot be set.");
                        if (s.Host.FinishWorkset != null && w.WorksetId.IntegerValue != s.Host.FinishWorkset.IntegerValue)
                        {
                            Parameter workset = w.get_Parameter(BuiltInParameter.ELEM_PARTITION_PARAM);
                            if (workset == null || workset.IsReadOnly || !workset.Set(s.Host.FinishWorkset.IntegerValue))
                                problems.Add($"Wall {w.Id.GetIdValue()}: Workset cannot be set.");
                        }
                        Parameter st = w.get_Parameter(BuiltInParameter.WALL_STRUCTURAL_SIGNIFICANT);
                        if (st != null && !st.IsReadOnly && st.AsInteger() != 0) st.Set(0);
                        Parameter created = w.get_Parameter(BuiltInParameter.PHASE_CREATED);
                        if (created == null || created.IsReadOnly || !(created.AsElementId() == s.Host.CreatedPhase || created.Set(s.Host.CreatedPhase)))
                            problems.Add($"Wall {w.Id.GetIdValue()}: Phase Created cannot be set to the host phase.");
                        if (w.DemolishedPhaseId != s.Host.DemolishedPhase)
                        {
                            Parameter demolished = w.get_Parameter(BuiltInParameter.PHASE_DEMOLISHED);
                            if (demolished == null || demolished.IsReadOnly || !demolished.Set(s.Host.DemolishedPhase))
                                problems.Add($"Wall {w.Id.GetIdValue()}: Phase Demolished cannot be set to the host phase.");
                        }
                        if (w.Orientation.DotProduct(s.N) < 0) w.Flip();
                        foreach (ElementId joined in JoinGeometryUtils.GetJoinedElements(doc, w).ToList())
                        {
                            JoinGeometryUtils.UnjoinGeometry(doc, w, doc.GetElement(joined));
                            s.JoinsRemoved.Add(joined.GetIdValue().ToString());
                        }
                    }
                    doc.Regenerate();

                    if (problems.Count == 0)
                    {
                        foreach (WfSegment s in toCreate) WfVerify(req, s, problems);

                        var created = new HashSet<IdType>(toCreate.Select(s => s.Created.Id.GetIdValue()));
                        foreach (KeyValuePair<IdType, double> before in volumesBefore)
                        {
                            if (created.Contains(before.Key)) continue;
                            Element e = doc.GetElement(new ElementId(before.Key));
                            double after = e == null ? -1 : WfVolume(e);
                            if (Math.Abs(after - before.Value) > Math.Max(before.Value * 1e-4, 1e-7))
                                problems.Add($"Existing wall {before.Key} changed geometry after the finish was created (volume {before.Value:F4} -> {after:F4} ft3).");
                        }
                    }
                }
                catch (Exception ex)
                {
                    problems.Add("Unexpected failure while creating the finish: " + ex.Message);
                }

                if (problems.Count > 0 || preprocessor.Errors.Count > 0)
                {
                    trans.RollBack();
                    foreach (WfSegment s in toCreate) { s.Created = null; s.JoinsRemoved.Clear(); }
                    return WfResult(false, false, dryRun, "RolledBack", "Rolled back: verification or Revit failed; the model is unchanged.",
                        plans, req, problems.Concat(preprocessor.Errors), preprocessor.Warnings);
                }

                TransactionStatus status = trans.Commit();
                if (status != TransactionStatus.Committed)
                {
                    foreach (WfSegment s in toCreate) { s.Created = null; s.JoinsRemoved.Clear(); }
                    return WfResult(false, false, dryRun, "RolledBack", $"Transaction ended as {status}; the model is unchanged.",
                        plans, req, preprocessor.Errors, preprocessor.Warnings);
                }
            }

            foreach (WfSegment segment in toCreate)
                WfVerify(req, segment, problems);
            foreach (var before in volumesBefore)
            {
                Element existing = doc.GetElement(new ElementId(before.Key));
                if (existing == null || Math.Abs(WfVolume(existing) - before.Value) > Math.Max(before.Value * 1e-4, 1e-7))
                    problems.Add($"Existing wall {before.Key} changed geometry during transaction commit.");
            }
            if (dryRun || problems.Count > 0)
            {
                if (group.RollBack() != TransactionStatus.RolledBack)
                    throw new InvalidOperationException("Could not confirm rollback of the wall face finish trial.");
                foreach (WfSegment segment in toCreate)
                    segment.Created = null;
                return WfResult(problems.Count == 0, false, dryRun, problems.Count == 0 ? "DryRun" : "RolledBack",
                    problems.Count == 0 ? "Trial committed, verified and rolled back. Set dryRun=false to apply." :
                        "Post-commit verification failed and the transaction group was rolled back.",
                    plans, req, problems, preprocessor.Warnings);
            }
            if (group.Assimilate() != TransactionStatus.Committed)
                throw new InvalidOperationException("Could not confirm the wall face finish transaction group commit.");

            return WfResult(true, true, dryRun, "Committed", $"Created {toCreate.Count} finish wall(s); {allSegments.Count - toCreate.Count} already existed.",
                plans, req, null, preprocessor.Warnings);
        }

        #endregion
    }
}
