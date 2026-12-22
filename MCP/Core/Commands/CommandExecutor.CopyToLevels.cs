using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;

#if REVIT2025_OR_GREATER
using IdType = System.Int64;
#else
using IdType = System.Int32;
#endif

namespace RevitMCP.Core
{
    public partial class CommandExecutor
    {
        #region Copy elements to levels

        private const double CopyLevelsMmPerFoot = 304.8;
        private const double CopyLevelsTolFt = 1.0 / CopyLevelsMmPerFoot; // 1 mm

        private sealed class CopyLevelsSource
        {
            public Element Element;
            public ElementId TypeId;
            public XYZ P0;            // wall start / instance point
            public XYZ P1;            // wall end (null for non-walls)
            public bool JoinAtStart = true;
            public bool JoinAtEnd = true;
            public double BaseZ;      // walls: world base / top elevation (ft)
            public double TopZ;
            public Level TopLevel;    // walls: top constraint level, null when unconnected
            public double TopOffset;
            public ElementId PhaseCreated = ElementId.InvalidElementId;
            public ElementId PhaseDemolished = ElementId.InvalidElementId;
            public double GroupOffset;                       // groups: Origin Level Offset (ft)
            public List<(ElementId cat, ElementId created, ElementId demolished)> GroupMembers; // groups: member phases in GetMemberIds order
        }

        private static ElementId CopyLevelsPhase(Element e, BuiltInParameter bip)
        {
            Parameter p = e.get_Parameter(bip);
            return p != null ? p.AsElementId() : ElementId.InvalidElementId;
        }

        /// <summary>Sets Phase Created/Demolished in an order that never leaves Created after Demolished.</summary>
        private static string CopyLevelsSetPhases(Element e, ElementId created, ElementId demolished)
        {
            Parameter pc = e.get_Parameter(BuiltInParameter.PHASE_CREATED);
            Parameter pd = e.get_Parameter(BuiltInParameter.PHASE_DEMOLISHED);
            try
            {
                if (pd != null && !pd.IsReadOnly && pd.AsElementId() != ElementId.InvalidElementId) pd.Set(ElementId.InvalidElementId);
                if (pc != null && !pc.IsReadOnly && created != ElementId.InvalidElementId && pc.AsElementId() != created) pc.Set(created);
                if (pd != null && !pd.IsReadOnly && demolished != ElementId.InvalidElementId) pd.Set(demolished);
                return null;
            }
            catch (Exception ex)
            {
                return $"元素 {e.Id.GetIdValue()} 設定階段失敗：{ex.Message}";
            }
        }

        /// <summary>
        /// Copies elements that all sit on one level to other levels: translates by the level
        /// elevation difference, re-hosts walls (and level-based instances where the API allows)
        /// onto the target level keeping their world height, restores the source's disallowed
        /// wall joins and exact location lines, and optionally sets Phase Created / Demolished.
        /// dryRun (default) performs everything inside a TransactionGroup and rolls back.
        /// </summary>
        private object CopyElementsToLevels(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            bool dryRun = parameters["dryRun"]?.Value<bool>() ?? true;
            bool allowOverlap = parameters["allowOverlap"]?.Value<bool>() ?? false;
            string phaseCreatedName = parameters["phaseCreated"]?.Value<string>();
            string phaseDemolishedName = parameters["phaseDemolished"]?.Value<string>();

            var idTokens = parameters["elementIds"] as JArray;
            if (idTokens == null || idTokens.Count == 0) throw new Exception("elementIds 必填且不可為空");
            var levelTokens = parameters["targetLevels"] as JArray;
            if (levelTokens == null || levelTokens.Count == 0) throw new Exception("targetLevels 必填且不可為空");

            // ---- resolve sources ----
            var sources = new List<CopyLevelsSource>();
            var missing = new List<IdType>();
            foreach (JToken t in idTokens)
            {
                IdType idv = t.Value<IdType>();
                Element e = doc.GetElement(new ElementId(idv));
                if (e == null) { missing.Add(idv); continue; }
                if (e.GroupId != ElementId.InvalidElementId) throw new Exception($"元素 {idv} 在群組內，請先解除群組");
                var s = new CopyLevelsSource
                {
                    Element = e,
                    TypeId = e.GetTypeId(),
                    PhaseCreated = CopyLevelsPhase(e, BuiltInParameter.PHASE_CREATED),
                    PhaseDemolished = CopyLevelsPhase(e, BuiltInParameter.PHASE_DEMOLISHED),
                };
                if (e is Group grp)
                {
                    s.GroupOffset = grp.get_Parameter(BuiltInParameter.GROUP_OFFSET_FROM_LEVEL)?.AsDouble() ?? 0;
                    s.GroupMembers = grp.GetMemberIds().Select(m => doc.GetElement(m)).Select(m => (
                        m.Category?.Id ?? ElementId.InvalidElementId,
                        CopyLevelsPhase(m, BuiltInParameter.PHASE_CREATED),
                        CopyLevelsPhase(m, BuiltInParameter.PHASE_DEMOLISHED))).ToList();
                }
                if (e is Wall w && w.Location is LocationCurve lc && lc.Curve is Line line)
                {
                    s.P0 = line.GetEndPoint(0);
                    s.P1 = line.GetEndPoint(1);
                    s.JoinAtStart = WallUtils.IsWallJoinAllowedAtEnd(w, 0);
                    s.JoinAtEnd = WallUtils.IsWallJoinAllowedAtEnd(w, 1);
                    Level bl = doc.GetElement(w.get_Parameter(BuiltInParameter.WALL_BASE_CONSTRAINT).AsElementId()) as Level;
                    if (bl == null) throw new Exception($"牆 {idv} 讀不到底部樓層");
                    s.BaseZ = bl.Elevation + w.get_Parameter(BuiltInParameter.WALL_BASE_OFFSET).AsDouble();
                    ElementId topId = w.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE).AsElementId();
                    s.TopLevel = topId != ElementId.InvalidElementId ? doc.GetElement(topId) as Level : null;
                    if (s.TopLevel != null)
                    {
                        s.TopOffset = w.get_Parameter(BuiltInParameter.WALL_TOP_OFFSET).AsDouble();
                        s.TopZ = s.TopLevel.Elevation + s.TopOffset;
                    }
                    else
                    {
                        s.TopZ = s.BaseZ + w.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM).AsDouble();
                    }
                }
                else if (e is Wall)
                {
                    throw new Exception($"牆 {idv} 不是直線牆，本工具只處理直線牆");
                }
                else if (e.Location is LocationPoint lp)
                {
                    s.P0 = lp.Point;
                }
                else
                {
                    throw new Exception($"元素 {idv}（{e.Category?.Name}）沒有可用的位置，無法核對");
                }
                sources.Add(s);
            }
            if (missing.Count > 0) throw new Exception("找不到元素：" + string.Join(", ", missing));

            // all sources must share one level (a group's level is its Reference Level)
            var levelIds = sources.Select(s => CopyLevelsLevelOf(s.Element)).Where(id => id != ElementId.InvalidElementId).Distinct().ToList();
            if (levelIds.Count != 1) throw new Exception("所有元素必須在同一個樓層（目前樓層數：" + levelIds.Count + "）");
            Level sourceLevel = (Level)doc.GetElement(levelIds[0]);

            // hosted instances must have their host in the set (otherwise the copy loses its host)
            var idSet = new HashSet<ElementId>(sources.Select(s => s.Element.Id));
            foreach (var s in sources)
            {
                if (s.Element is FamilyInstance fi && fi.Host != null && !idSet.Contains(fi.Host.Id))
                    throw new Exception($"元素 {s.Element.Id.GetIdValue()} 的主體 {fi.Host.Id.GetIdValue()} 不在 elementIds 內");
            }

            // ---- resolve target levels ----
            var allLevels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().ToList();
            var targets = new List<Level>();
            foreach (JToken t in levelTokens)
            {
                string name = t.Value<string>();
                Level lv = allLevels.FirstOrDefault(l => l.Name == name);
                if (lv == null) throw new Exception($"找不到樓層：{name}");
                if (lv.Id == sourceLevel.Id) throw new Exception($"目標樓層不可等於來源樓層：{name}");
                targets.Add(lv);
            }

            // ---- resolve phases ----
            Phase phaseCreated = null, phaseDemolished = null;
            bool clearDemolished = false;
            if (!string.IsNullOrEmpty(phaseCreatedName))
            {
                phaseCreated = doc.Phases.Cast<Phase>().FirstOrDefault(p => p.Name == phaseCreatedName)
                    ?? throw new Exception($"找不到階段：{phaseCreatedName}");
            }
            if (!string.IsNullOrEmpty(phaseDemolishedName))
            {
                if (phaseDemolishedName.Equals("None", StringComparison.OrdinalIgnoreCase)) clearDemolished = true;
                else phaseDemolished = doc.Phases.Cast<Phase>().FirstOrDefault(p => p.Name == phaseDemolishedName)
                    ?? throw new Exception($"找不到階段：{phaseDemolishedName}");
            }

            var levelResults = new JArray();
            var blocked = new JArray();

            // ---- overlap check (same type, same location on the target level) ----
            foreach (Level target in targets)
            {
                double dz = target.Elevation - sourceLevel.Elevation;
                var existing = new FilteredElementCollector(doc).WherePasses(new ElementLevelFilter(target.Id))
                    .WhereElementIsNotElementType().ToElements();
                foreach (var s in sources)
                {
                    XYZ p0 = s.P0 + new XYZ(0, 0, dz);
                    XYZ p1 = s.P1 != null ? s.P1 + new XYZ(0, 0, dz) : null;
                    foreach (Element e in existing)
                    {
                        if (e.GetTypeId() != s.TypeId) continue;
                        bool same = false;
                        if (p1 != null && e is Wall ew && ew.Location is LocationCurve elc)
                        {
                            XYZ a = elc.Curve.GetEndPoint(0), b = elc.Curve.GetEndPoint(1);
                            same = (CopyLevelsSameXY(a, p0) && CopyLevelsSameXY(b, p1)) || (CopyLevelsSameXY(a, p1) && CopyLevelsSameXY(b, p0));
                        }
                        else if (p1 == null && e.Location is LocationPoint elp)
                        {
                            same = CopyLevelsSameXY(elp.Point, p0);
                        }
                        if (same)
                        {
                            blocked.Add(new JObject
                            {
                                ["TargetLevel"] = target.Name,
                                ["SourceId"] = s.Element.Id.GetIdValue(),
                                ["ExistingId"] = e.Id.GetIdValue(),
                                ["Reason"] = "目標樓層已有同類型、同位置的元素"
                            });
                            break;
                        }
                    }
                }
            }
            if (blocked.Count > 0 && !allowOverlap)
            {
                return new JObject
                {
                    ["Success"] = false,
                    ["Committed"] = false,
                    ["DryRun"] = dryRun,
                    ["Message"] = "目標樓層已有重疊元素，整批未執行（allowOverlap=true 可略過此檢查）",
                    ["Blocked"] = blocked
                };
            }

            // ---- execute ----
            bool ok = true;
            using (var group = new TransactionGroup(doc, "複製元素到樓層"))
            {
                group.Start();
                foreach (Level target in targets)
                {
                    double dz = target.Elevation - sourceLevel.Elevation;
                    XYZ delta = new XYZ(0, 0, dz);
                    var copies = new JArray();
                    var problems = new JArray();
                    var adjustments = new JArray();

                    using (Transaction t = TransactionHelper.Begin(doc, "複製到 " + target.Name))
                    {
                        t.Start();
                        ICollection<ElementId> newIds = ElementTransformUtils.CopyElements(doc, idSet, delta);
                        doc.Regenerate();

                        // match each copy to its source by type + translated location
                        var unmatched = newIds.Select(id => doc.GetElement(id)).Where(e => e != null).ToList();
                        var pairs = new List<(CopyLevelsSource src, Element copy)>();
                        foreach (var s in sources)
                        {
                            XYZ p0 = s.P0 + delta;
                            XYZ p1 = s.P1 != null ? s.P1 + delta : null;
                            Element match = null;
                            foreach (Element c in unmatched)
                            {
                                if (c.GetTypeId() != s.TypeId) continue;
                                if (p1 != null && c is Wall)
                                {
                                    // copies of walls are matched by direction and midpoint (joins may have moved ends)
                                    var cl = (((Wall)c).Location as LocationCurve)?.Curve as Line;
                                    if (cl == null) continue;
                                    XYZ srcDir = (p1 - p0).Normalize();
                                    if (Math.Abs(Math.Abs(cl.Direction.DotProduct(srcDir)) - 1) > 1e-6) continue;
                                    XYZ mid = (p0 + p1) / 2;
                                    XYZ proj = cl.Project(mid)?.XYZPoint;
                                    if (proj == null || !CopyLevelsSameXY(proj, mid, 50)) continue;
                                    match = c; break;
                                }
                                if (p1 == null && c.Location is LocationPoint clp && CopyLevelsSameXY(clp.Point, p0, 5))
                                {
                                    match = c; break;
                                }
                            }
                            if (match == null)
                            {
                                problems.Add($"來源 {s.Element.Id.GetIdValue()} 找不到對應的複本");
                                continue;
                            }
                            unmatched.Remove(match);
                            pairs.Add((s, match));
                        }
                        foreach (Element extra in unmatched)
                            problems.Add($"多出未配對的複本 {extra.Id.GetIdValue()}（{extra.Category?.Name}）");

                        // walls: re-level, restore join state and exact location line
                        foreach (var (s, c) in pairs)
                        {
                            if (!(c is Wall w)) continue;
                            if (!s.JoinAtStart) WallUtils.DisallowWallJoinAtEnd(w, 0);
                            if (!s.JoinAtEnd) WallUtils.DisallowWallJoinAtEnd(w, 1);
                            CopyLevelsRelevelWall(doc, w, s, target, dz, allLevels, problems);
                        }
                        doc.Regenerate();
                        foreach (var (s, c) in pairs)
                        {
                            if (!(c is Wall w)) continue;
                            var lc = (LocationCurve)w.Location;
                            XYZ e0 = new XYZ(s.P0.X, s.P0.Y, lc.Curve.GetEndPoint(0).Z);
                            XYZ e1 = new XYZ(s.P1.X, s.P1.Y, lc.Curve.GetEndPoint(1).Z);
                            if (!CopyLevelsSameXY(lc.Curve.GetEndPoint(0), e0) || !CopyLevelsSameXY(lc.Curve.GetEndPoint(1), e1))
                                lc.Curve = Line.CreateBound(e0, e1);
                        }
                        doc.Regenerate();

                        // groups: move the Reference Level to the target, keep the source offset
                        foreach (var (s, c) in pairs)
                        {
                            if (!(c is Group g)) continue;
                            XYZ before = ((LocationPoint)g.Location).Point;
                            Parameter gl = g.get_Parameter(BuiltInParameter.GROUP_LEVEL);
                            Parameter go = g.get_Parameter(BuiltInParameter.GROUP_OFFSET_FROM_LEVEL);
                            if (gl == null || go == null || gl.IsReadOnly) { problems.Add($"群組複本 {g.Id.GetIdValue()} 無法修改參考樓層"); continue; }
                            gl.Set(target.Id);
                            go.Set(s.GroupOffset);
                            doc.Regenerate();
                            XYZ after = ((LocationPoint)g.Location).Point;
                            if (Math.Abs(after.Z - (s.P0.Z + dz)) > CopyLevelsTolFt)
                                problems.Add($"群組複本 {g.Id.GetIdValue()} 改樓層後高度偏差 {Math.Round((after.Z - (s.P0.Z + dz)) * CopyLevelsMmPerFoot, 1)} mm");
                        }

                        // other level-based instances (doors follow their host)
                        foreach (var (s, c) in pairs)
                        {
                            if (c is Wall || c is Group) continue;
                            if (c.LevelId != target.Id)
                            {
                                Parameter lp = c.get_Parameter(BuiltInParameter.FAMILY_LEVEL_PARAM);
                                if (lp != null && !lp.IsReadOnly) lp.Set(target.Id);
                            }
                        }

                        // phases: explicit values for every copy, otherwise each copy keeps its own source's phases
                        // (CopyElements does not carry Phase Demolished over)
                        ElementId Want(ElementId source, Phase given, bool clear) =>
                            given != null ? given.Id : clear ? ElementId.InvalidElementId : source;
                        foreach (var (s, c) in pairs)
                        {
                            if (c is Group g)
                            {
                                var members = g.GetMemberIds().Select(m => doc.GetElement(m)).ToList();
                                if (members.Count != s.GroupMembers.Count)
                                {
                                    problems.Add($"群組複本 {g.Id.GetIdValue()} 成員數 {members.Count} 與來源 {s.GroupMembers.Count} 不同");
                                    continue;
                                }
                                for (int i = 0; i < members.Count; i++)
                                {
                                    var src = s.GroupMembers[i];
                                    if ((members[i].Category?.Id ?? ElementId.InvalidElementId) != src.cat)
                                    {
                                        problems.Add($"群組複本 {g.Id.GetIdValue()} 成員順序與來源不一致，無法對應階段");
                                        break;
                                    }
                                    string err = CopyLevelsSetPhases(members[i],
                                        Want(src.created, phaseCreated, false),
                                        Want(src.demolished, phaseDemolished, clearDemolished));
                                    if (err != null) problems.Add(err);
                                }
                                continue;
                            }
                            string e2 = CopyLevelsSetPhases(c,
                                Want(s.PhaseCreated, phaseCreated, false),
                                Want(s.PhaseDemolished, phaseDemolished, clearDemolished));
                            if (e2 != null) problems.Add(e2);
                        }
                        doc.Regenerate();

                        // a copied wall end may auto-join an existing wall on the target level and get pulled off
                        // the source position: cut that join and put the end back
                        foreach (var (s, c) in pairs)
                        {
                            if (!(c is Wall w)) continue;
                            var lc = (LocationCurve)w.Location;
                            XYZ[] want = { s.P0, s.P1 };
                            bool moved = false;
                            for (int end = 0; end < 2; end++)
                            {
                                XYZ got = lc.Curve.GetEndPoint(end);
                                if (CopyLevelsSameXY(got, want[end])) continue;
                                var joined = new JArray();
                                foreach (Element j in lc.get_ElementsAtJoin(end)) if (j.Id != w.Id) joined.Add(j.Id.GetIdValue());
                                adjustments.Add(new JObject
                                {
                                    ["CopyId"] = w.Id.GetIdValue(),
                                    ["End"] = end,
                                    ["DriftMm"] = Math.Round(new XYZ(got.X - want[end].X, got.Y - want[end].Y, 0).GetLength() * CopyLevelsMmPerFoot, 1),
                                    ["JoinedTo"] = joined,
                                });
                                if (WallUtils.IsWallJoinAllowedAtEnd(w, end)) WallUtils.DisallowWallJoinAtEnd(w, end);
                                moved = true;
                            }
                            if (moved)
                            {
                                doc.Regenerate();
                                XYZ a = lc.Curve.GetEndPoint(0), b = lc.Curve.GetEndPoint(1);
                                lc.Curve = Line.CreateBound(new XYZ(s.P0.X, s.P0.Y, a.Z), new XYZ(s.P1.X, s.P1.Y, b.Z));
                            }
                        }
                        doc.Regenerate();

                        // verify
                        foreach (var (s, c) in pairs)
                        {
                            ElementId copyLevel = CopyLevelsLevelOf(c);
                            string levelName = (doc.GetElement(copyLevel) as Level)?.Name;
                            if (copyLevel != target.Id) problems.Add($"複本 {c.Id.GetIdValue()} 的樓層是 {levelName}，不是 {target.Name}");
                            var item = new JObject
                            {
                                ["SourceId"] = s.Element.Id.GetIdValue(),
                                ["CopyId"] = c.Id.GetIdValue(),
                                ["Category"] = c.Category?.Name,
                                ["Level"] = levelName,
                                ["PhaseCreated"] = c.get_Parameter(BuiltInParameter.PHASE_CREATED)?.AsValueString(),
                                ["PhaseDemolished"] = c.get_Parameter(BuiltInParameter.PHASE_DEMOLISHED)?.AsValueString(),
                            };
                            if (c is Wall w2)
                            {
                                Line l = (Line)((LocationCurve)w2.Location).Curve;
                                item["StartJoinAllowed"] = WallUtils.IsWallJoinAllowedAtEnd(w2, 0);
                                item["EndJoinAllowed"] = WallUtils.IsWallJoinAllowedAtEnd(w2, 1);
                                double d0 = new XYZ(l.GetEndPoint(0).X - s.P0.X, l.GetEndPoint(0).Y - s.P0.Y, 0).GetLength() * CopyLevelsMmPerFoot;
                                double d1 = new XYZ(l.GetEndPoint(1).X - s.P1.X, l.GetEndPoint(1).Y - s.P1.Y, 0).GetLength() * CopyLevelsMmPerFoot;
                                if (d0 > 1.0 || d1 > 1.0)
                                    problems.Add($"牆複本 {c.Id.GetIdValue()} 的定位線與來源不一致（起點偏 {Math.Round(d0, 1)} mm、終點偏 {Math.Round(d1, 1)} mm）");
                            }
                            else if (c is Group cg)
                            {
                                var phaseSummary = new JObject();
                                foreach (var grpPh in cg.GetMemberIds().Select(m => doc.GetElement(m))
                                    .GroupBy(m => $"{m.Category?.Name}: {m.get_Parameter(BuiltInParameter.PHASE_CREATED)?.AsValueString()} -> {m.get_Parameter(BuiltInParameter.PHASE_DEMOLISHED)?.AsValueString() ?? "None"}"))
                                    phaseSummary[grpPh.Key] = grpPh.Count();
                                item["MemberPhases"] = phaseSummary;
                            }
                            else if (c is FamilyInstance fi)
                            {
                                item["HostId"] = fi.Host?.Id.GetIdValue();
                                if (fi.Host == null) problems.Add($"複本 {c.Id.GetIdValue()} 沒有主體");
                            }
                            BoundingBoxXYZ bb = c.get_BoundingBox(null);
                            if (bb != null) item["BBoxMinZmm"] = Math.Round(bb.Min.Z * CopyLevelsMmPerFoot, 1);
                            copies.Add(item);
                        }

                        if (problems.Count > 0)
                        {
                            t.RollBack();
                            ok = false;
                        }
                        else
                        {
                            t.Commit();
                        }
                    }

                    levelResults.Add(new JObject
                    {
                        ["TargetLevel"] = target.Name,
                        ["DeltaZmm"] = Math.Round(dz * CopyLevelsMmPerFoot, 1),
                        ["CopyCount"] = copies.Count,
                        ["Problems"] = problems,
                        ["JoinAdjustments"] = adjustments,
                        ["Copies"] = copies
                    });
                    if (!ok) break;
                }

                if (dryRun || !ok) group.RollBack();
                else group.Assimilate();
            }

            return new JObject
            {
                ["Success"] = ok,
                ["Committed"] = ok && !dryRun,
                ["DryRun"] = dryRun,
                ["SourceLevel"] = sourceLevel.Name,
                ["SourceCount"] = sources.Count,
                ["SourceGroups"] = new JArray(sources.Where(s => s.Element is Group).Select(s =>
                {
                    var summary = new JObject();
                    foreach (var grpPh in ((Group)s.Element).GetMemberIds().Select(m => doc.GetElement(m))
                        .GroupBy(m => $"{m.Category?.Name}: {m.get_Parameter(BuiltInParameter.PHASE_CREATED)?.AsValueString()} -> {m.get_Parameter(BuiltInParameter.PHASE_DEMOLISHED)?.AsValueString() ?? "None"}"))
                        summary[grpPh.Key] = grpPh.Count();
                    return (JToken)new JObject { ["GroupId"] = s.Element.Id.GetIdValue(), ["Name"] = s.Element.Name, ["MemberPhases"] = summary };
                })),
                ["OverlapsIgnored"] = blocked,
                ["Levels"] = levelResults
            };
        }

        private static ElementId CopyLevelsLevelOf(Element e)
        {
            if (e is Group)
                return e.get_Parameter(BuiltInParameter.GROUP_LEVEL)?.AsElementId() ?? ElementId.InvalidElementId;
            return e.LevelId;
        }

        private static bool CopyLevelsSameXY(XYZ a, XYZ b, double tolMm = 1.0)
        {
            double tol = tolMm / CopyLevelsMmPerFoot;
            return Math.Abs(a.X - b.X) <= tol && Math.Abs(a.Y - b.Y) <= tol;
        }

        /// <summary>
        /// Puts a copied wall on the target level with the source wall's base offset; a source top
        /// constraint moves to the level dz above it (unconnected with the same height if none exists).
        /// </summary>
        private static void CopyLevelsRelevelWall(Document doc, Wall w, CopyLevelsSource s, Level target, double dz, List<Level> allLevels, JArray problems)
        {
            Parameter baseLevel = w.get_Parameter(BuiltInParameter.WALL_BASE_CONSTRAINT);
            Parameter baseOffset = w.get_Parameter(BuiltInParameter.WALL_BASE_OFFSET);
            Parameter topLevel = w.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE);
            Parameter topOffset = w.get_Parameter(BuiltInParameter.WALL_TOP_OFFSET);
            Parameter height = w.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM);
            if (baseLevel == null || baseOffset == null || topLevel == null || height == null)
            {
                problems.Add($"牆複本 {w.Id.GetIdValue()} 缺少樓層/高度參數");
                return;
            }

            // detach the top first so moving the base cannot fail on "top below base"
            topLevel.Set(ElementId.InvalidElementId);
            height.Set(s.TopZ - s.BaseZ);
            baseLevel.Set(target.Id);
            baseOffset.Set(s.BaseZ + dz - target.Elevation);

            if (s.TopLevel != null)
            {
                Level mapped = allLevels.FirstOrDefault(l => Math.Abs(l.Elevation - (s.TopLevel.Elevation + dz)) < CopyLevelsTolFt);
                if (mapped != null)
                {
                    topLevel.Set(mapped.Id);
                    topOffset?.Set(s.TopOffset);
                }
                else
                {
                    problems.Add($"牆複本 {w.Id.GetIdValue()}：找不到與 {s.TopLevel.Name} 相差 {Math.Round(dz * CopyLevelsMmPerFoot)} mm 的樓層，改為未連接高度");
                }
            }
        }

        #endregion
    }
}
