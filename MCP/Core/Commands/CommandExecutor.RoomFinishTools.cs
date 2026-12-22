using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Newtonsoft.Json.Linq;
using P2 = RevitMCP.Core.RoomFinishMath.P2;

#if REVIT2025_OR_GREATER
using IdType = System.Int64;
#else
using IdType = System.Int32;
#endif

namespace RevitMCP.Core
{
    /// <summary>
    /// Experimental room-finish tools from proposal #174 (wave T-C1):
    ///   apply_room_finish_color_scheme, copy_room_finish_values,
    ///   create_room_finish_walls, create_room_finish_slabs.
    ///
    /// Methods: domain/room-finish-element-modeling.md (walls, slabs, thresholds, roofs) and
    /// domain/finish-schedule-governance.md (finish fields and code normalisation).
    /// Pure geometry / naming / colour logic lives in RoomFinishMath.cs (tested offline in
    /// tests/RevitMCP.Tests.RoomFinish). Field resolution follows remap_room_finish_codes and
    /// sync_room_ceiling_finish_from_ceilings (same default Chinese field names); those tools are unchanged.
    ///
    /// Every writer: dryRun defaults to true; one transaction; Commit() must return Committed;
    /// any failure rolls the whole run back unless the caller opts into continueOnError (walls/slabs only,
    /// the domain's per-element sub-transaction mode); re-runs skip elements that already exist.
    /// </summary>
    public partial class CommandExecutor
    {
        private const double RfcMm = 1.0 / 304.8;

        #region shared helpers

        private static bool RfcDryRun(JObject p) => p["dryRun"]?.Value<bool>() ?? true;

        private static IdType? RfcId(JToken t)
        {
            if (t == null || t.Type == JTokenType.Null) return null;
            return t.Value<IdType>();
        }

        private static double? RfcDouble(JToken t, string name)
        {
            if (t == null || t.Type == JTokenType.Null) return null;
            if (t.Type == JTokenType.String && string.IsNullOrWhiteSpace(t.Value<string>())) return null;
            try { return t.Value<double>(); }
            catch { throw new ArgumentException($"{name} must be a number, got '{t}'."); }
        }

        /// <summary>Level by id or exact name. Returns null when neither is given; throws when given but not found.</summary>
        private static Level RfcLevel(Document doc, JToken idTok, JToken nameTok, string label)
        {
            IdType? id = RfcId(idTok);
            if (id.HasValue)
            {
                Level byId = doc.GetElement(id.Value.ToElementId()) as Level;
                if (byId == null) throw new ArgumentException($"{label}: element {id.Value} is not a Level.");
                return byId;
            }
            string name = nameTok?.Value<string>();
            if (string.IsNullOrWhiteSpace(name)) return null;
            var matches = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>()
                .Where(l => string.Equals(l.Name, name.Trim(), StringComparison.Ordinal)).ToList();
            if (matches.Count == 0) throw new ArgumentException($"{label}: no level named '{name}'.");
            return matches[0];
        }

        /// <summary>
        /// Rooms from roomIds, or every room on levelId/levelName. Unplaced rooms (area 0 / no location)
        /// and ids that are not rooms are skipped and listed. Neither given = refused (no whole-model default).
        /// </summary>
        private static List<Room> RfcRooms(Document doc, JObject p, List<object> skipped)
        {
            var ids = (p["roomIds"] as JArray)?.Select(v => v.Value<IdType>()).Distinct().ToList();
            IEnumerable<Room> candidates;
            if (ids != null && ids.Count > 0)
            {
                var list = new List<Room>();
                foreach (IdType id in ids)
                {
                    Room r = doc.GetElement(id.ToElementId()) as Room;
                    if (r == null) skipped.Add(new { RoomId = id, Reason = "not a room" });
                    else list.Add(r);
                }
                candidates = list;
            }
            else
            {
                Level level = RfcLevel(doc, p["levelId"], p["levelName"], "levelId/levelName");
                if (level == null) throw new ArgumentException("Give roomIds, or levelId / levelName.");
                candidates = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms)
                    .WhereElementIsNotElementType().Cast<Room>().Where(r => r.LevelId == level.Id).ToList();
            }

            var rooms = new List<Room>();
            foreach (Room r in candidates)
            {
                if (r.Area <= 0 || r.Location == null)
                    skipped.Add(new { RoomId = r.Id.GetIdValue(), r.Number, Reason = "unplaced or not enclosed (area 0 / no location)" });
                else rooms.Add(r);
            }
            return rooms.OrderBy(r => r.Number ?? "", StringComparer.Ordinal).ThenBy(r => r.Id.GetIdValue()).ToList();
        }

        private static string RfcRoomName(Room r) => r.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString() ?? r.Name ?? "";

        /// <summary>
        /// ceiling | wall | floor | base -> the built-in room finish parameter, falling back to the default
        /// Chinese names used by remap_room_finish_codes (天花板塗層 / 牆面塗層 / 樓板塗層 / 踢腳);
        /// anything else -> LookupParameter(field).
        /// </summary>
        private static Parameter RfcFinishParam(Room room, string field)
        {
            string f = (field ?? "").Trim();
            BuiltInParameter? bip = null;
            string fallback = null;
            switch (f.ToLowerInvariant())
            {
                case "ceiling": bip = BuiltInParameter.ROOM_FINISH_CEILING; fallback = "天花板塗層"; break;
                case "wall": bip = BuiltInParameter.ROOM_FINISH_WALL; fallback = "牆面塗層"; break;
                case "floor": bip = BuiltInParameter.ROOM_FINISH_FLOOR; fallback = "樓板塗層"; break;
                case "base": bip = BuiltInParameter.ROOM_FINISH_BASE; fallback = "踢腳"; break;
            }
            if (bip.HasValue)
            {
                return room.get_Parameter(bip.Value) ?? room.LookupParameter(fallback);
            }
            return room.LookupParameter(f);
        }

        /// <summary>Identity fields (number, name, level, IFC*) by requested name, definition name or built-in id.</summary>
        private static bool RfcIsIdentity(Parameter p, string field)
        {
            if (RoomFinishMath.IsIdentityFieldName(field)) return true;
            if (p == null) return false;
            if (RoomFinishMath.IsIdentityFieldName(p.Definition?.Name)) return true;
            if (p.Definition is InternalDefinition idef)
            {
                BuiltInParameter b = idef.BuiltInParameter;
                if (b == BuiltInParameter.ROOM_NUMBER || b == BuiltInParameter.ROOM_NAME ||
                    b == BuiltInParameter.ROOM_LEVEL_ID || b == BuiltInParameter.LEVEL_PARAM)
                    return true;
                if (b.ToString().StartsWith("IFC", StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        private static List<string> RfcFields(JObject p)
        {
            var fields = (p["fields"] as JArray)?.Select(v => v.Value<string>())
                .Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (fields == null || fields.Count == 0)
                fields = new List<string> { "ceiling", "wall", "floor", "base" };
            return fields;
        }

        private static P2 RfcP(XYZ x) => new P2(x.X, x.Y);
        private static XYZ RfcXyz(P2 p, double z) => new XYZ(p.X, p.Y, z);

        /// <summary>The curve moved to elevation z (boundary curves are horizontal).</summary>
        private static Curve RfcAtZ(Curve c, double z)
        {
            double dz = z - c.GetEndPoint(0).Z;
            if (Math.Abs(dz) < 1e-9) return c;
            return c.CreateTransformed(Transform.CreateTranslation(new XYZ(0, 0, dz)));
        }

        /// <summary>Finish-face boundary loops of a room; index of the outer (largest) loop returned separately.</summary>
        private static List<List<Curve>> RfcBoundaryLoops(Room room, out int outerIndex)
        {
            var opts = new SpatialElementBoundaryOptions
            {
                SpatialElementBoundaryLocation = SpatialElementBoundaryLocation.Finish
            };
            var loops = new List<List<Curve>>();
            IList<IList<BoundarySegment>> segs = room.GetBoundarySegments(opts);
            if (segs != null)
            {
                foreach (var loop in segs)
                {
                    var curves = loop.Select(s => s.GetCurve()).Where(c => c != null).ToList();
                    if (curves.Count > 0) loops.Add(curves);
                }
            }
            outerIndex = -1;
            double best = -1;
            for (int i = 0; i < loops.Count; i++)
            {
                double a = Math.Abs(RoomFinishMath.SignedArea(RfcTessellate(loops[i])));
                if (a > best) { best = a; outerIndex = i; }
            }
            return loops;
        }

        private static List<P2> RfcTessellate(List<Curve> loop)
        {
            var pts = new List<P2>();
            foreach (Curve c in loop)
            {
                IList<XYZ> t = c.Tessellate();
                for (int i = 0; i < t.Count - 1; i++) pts.Add(RfcP(t[i]));
            }
            return pts;
        }

        /// <summary>XY extents of a set of loops: minX, minY, maxX, maxY.</summary>
        private static double[] RfcExtents(IEnumerable<CurveLoop> loops)
        {
            double[] e = { double.MaxValue, double.MaxValue, double.MinValue, double.MinValue };
            foreach (CurveLoop l in loops)
                foreach (Curve c in l)
                    foreach (XYZ q in c.Tessellate())
                    {
                        e[0] = Math.Min(e[0], q.X); e[1] = Math.Min(e[1], q.Y);
                        e[2] = Math.Max(e[2], q.X); e[3] = Math.Max(e[3], q.Y);
                    }
            return e;
        }

        private static bool RfcExtentsMatch(BoundingBoxXYZ bb, double[] e, double tol)
        {
            if (bb == null) return false;
            return Math.Abs(bb.Min.X - e[0]) <= tol && Math.Abs(bb.Min.Y - e[1]) <= tol &&
                   Math.Abs(bb.Max.X - e[2]) <= tol && Math.Abs(bb.Max.Y - e[3]) <= tol;
        }

        private static string RfcCommitStatus(Transaction t)
        {
            TransactionStatus st = t.Commit();
            return st == TransactionStatus.Committed ? null : st.ToString();
        }

        #endregion

        #region apply_room_finish_color_scheme

        private object ApplyRoomFinishColorScheme(JObject p)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            bool dryRun = RfcDryRun(p);
            string field = p["field"]?.Value<string>()?.Trim();
            if (string.IsNullOrWhiteSpace(field)) throw new ArgumentException("field is required (ceiling | wall | floor | base, or a writable text room parameter name).");
            string prefix = p["filterPrefix"]?.Value<string>() ?? "粉刷-";
            if (string.IsNullOrWhiteSpace(prefix))
                throw new ArgumentException("filterPrefix must not be empty: it marks the filters this tool owns, and only those are touched.");
            string colorMode = (p["colorMode"]?.Value<string>() ?? "byCode").Trim();
            if (!colorMode.Equals("byCode", StringComparison.OrdinalIgnoreCase) && !colorMode.Equals("even", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("colorMode must be 'byCode' or 'even'.");
            if (RoomFinishMath.IsIdentityFieldName(field))
                throw new ArgumentException($"field '{field}' identifies the room (number / name / level / IFC*) and is refused.");

            IdType? viewId = RfcId(p["viewId"]);
            View view = viewId.HasValue ? doc.GetElement(viewId.Value.ToElementId()) as View : doc.ActiveView;
            if (view == null) throw new ArgumentException(viewId.HasValue ? $"viewId {viewId.Value} is not a view." : "No active view.");
            if (view.IsTemplate) throw new ArgumentException($"View '{view.Name}' is a view template.");
            if (!(view is ViewPlan) || (view.ViewType != ViewType.FloorPlan && view.ViewType != ViewType.CeilingPlan))
                throw new ArgumentException($"View '{view.Name}' ({view.ViewType}) is not a floor or ceiling plan.");

            var rooms = new FilteredElementCollector(doc, view.Id).OfCategory(BuiltInCategory.OST_Rooms)
                .WhereElementIsNotElementType().Cast<Room>().Where(r => r.Area > 0).ToList();

            Parameter sample = rooms.Select(r => RfcFinishParam(r, field)).FirstOrDefault(x => x != null);
            if (rooms.Count > 0 && sample == null)
                throw new ArgumentException($"No room in view '{view.Name}' has a parameter '{field}'.");
            if (sample != null)
            {
                if (RfcIsIdentity(sample, field))
                    throw new ArgumentException($"Parameter '{sample.Definition.Name}' identifies the room and is refused.");
                if (sample.StorageType != StorageType.String)
                    throw new ArgumentException($"Parameter '{sample.Definition.Name}' is not a text parameter ({sample.StorageType}).");
                if (sample.IsReadOnly)
                    throw new ArgumentException($"Parameter '{sample.Definition.Name}' is read-only.");
            }
            string label = sample?.Definition?.Name ?? field;

            var values = new List<string>();
            int blankRooms = 0, missingParamRooms = 0;
            foreach (Room r in rooms)
            {
                Parameter rp = RfcFinishParam(r, field);
                if (rp == null) { missingParamRooms++; continue; }
                string v = rp.AsString();
                if (RoomFinishMath.IsBlankFinishValue(v)) { blankRooms++; continue; }
                values.Add(v);
            }
            var groups = RoomFinishMath.BuildColorGroups(values, prefix, label, colorMode);

            var blockers = new List<string>();
            ElementId solid = GetSolidFillPatternId(doc);
            if (solid == null || solid == ElementId.InvalidElementId)
                blockers.Add("The document has no solid fill pattern (FillPattern.IsSolidFill). Create or load one, then re-run.");
            if (!view.AreGraphicsOverridesAllowed())
                blockers.Add($"View '{view.Name}' does not allow graphic overrides.");
            if (view.ViewTemplateId != ElementId.InvalidElementId && doc.GetElement(view.ViewTemplateId) is View tpl)
            {
                var nonControlled = new HashSet<IdType>(tpl.GetNonControlledTemplateParameterIds().Select(i => i.GetIdValue()));
                if (!nonControlled.Contains((IdType)(int)BuiltInParameter.VIS_GRAPHICS_FILTERS))
                    blockers.Add($"View template '{tpl.Name}' controls V/G filters of this view; set the filters on the template or release that control first.");
            }

            var existing = new FilteredElementCollector(doc).OfClass(typeof(ParameterFilterElement))
                .Cast<ParameterFilterElement>()
                .Where(f => f.Name.StartsWith(prefix, StringComparison.Ordinal)).ToList();
            var byName = new Dictionary<string, ParameterFilterElement>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in existing) if (!byName.ContainsKey(f.Name)) byName[f.Name] = f;
            // A non-owned filter (other prefix) with a colliding name cannot exist: every planned name starts with the prefix.

            string fieldStem = RoomFinishMath.SanitizeElementName(prefix + label + "-");
            var planned = new HashSet<string>(groups.Select(g => g.FilterName), StringComparer.OrdinalIgnoreCase);
            var stale = existing.Where(f => f.Name.StartsWith(fieldStem, StringComparison.OrdinalIgnoreCase) && !planned.Contains(f.Name))
                .Select(f => new { FilterId = f.Id.GetIdValue(), f.Name, AppliedToView = view.GetFilters().Contains(f.Id) }).ToList();

            var rows = groups.Select(g => new
            {
                g.FilterName,
                Value = g.Key,
                RawValues = g.RawValues,
                Color = $"#{g.R:X2}{g.G:X2}{g.B:X2}",
                Rgb = new[] { (int)g.R, g.G, g.B },
                g.RoomCount,
                Action = byName.ContainsKey(g.FilterName) ? "update" : "create"
            }).ToList();

            int created = 0, updated = 0;
            if (!dryRun)
            {
                if (blockers.Count > 0) throw new InvalidOperationException("Refused: " + string.Join(" | ", blockers));
                if (sample == null) throw new InvalidOperationException($"No placed room in view '{view.Name}'; nothing to colour.");

                ElementId paramId = sample.Definition is InternalDefinition idef && idef.BuiltInParameter != BuiltInParameter.INVALID
                    ? new ElementId(idef.BuiltInParameter)
                    : sample.Id;
                var cats = new List<ElementId> { new ElementId(BuiltInCategory.OST_Rooms) };

                using (Transaction t = TransactionHelper.Begin(doc, "Apply room finish color scheme"))
                {
                    t.Start();
                    try
                    {
                        foreach (var g in groups)
                        {
                            var ruleFilters = new List<ElementFilter>();
                            foreach (string raw in g.RawValues)
                            {
#if REVIT2023_OR_GREATER
                                FilterRule rule = ParameterFilterRuleFactory.CreateEqualsRule(paramId, raw);
#else
                                FilterRule rule = ParameterFilterRuleFactory.CreateEqualsRule(paramId, raw, true);
#endif
                                ruleFilters.Add(new ElementParameterFilter(rule));
                            }
                            ElementFilter ef = ruleFilters.Count == 1 ? ruleFilters[0] : new LogicalOrFilter(ruleFilters);

                            if (byName.TryGetValue(g.FilterName, out ParameterFilterElement pfe))
                            {
                                pfe.SetCategories(cats);
                                pfe.SetElementFilter(ef);
                                updated++;
                            }
                            else
                            {
                                pfe = ParameterFilterElement.Create(doc, g.FilterName, cats, ef);
                                created++;
                            }

                            if (!view.GetFilters().Contains(pfe.Id)) view.AddFilter(pfe.Id);
                            view.SetFilterVisibility(pfe.Id, true);
                            var color = new Color(g.R, g.G, g.B);
                            var ogs = new OverrideGraphicSettings();
                            ogs.SetSurfaceForegroundPatternId(solid);
                            ogs.SetSurfaceForegroundPatternColor(color);
                            ogs.SetSurfaceForegroundPatternVisible(true);
                            ogs.SetCutForegroundPatternId(solid);
                            ogs.SetCutForegroundPatternColor(color);
                            ogs.SetCutForegroundPatternVisible(true);
                            view.SetFilterOverrides(pfe.Id, ogs);
                        }
                    }
                    catch
                    {
                        t.RollBack();
                        throw;
                    }
                    string bad = RfcCommitStatus(t);
                    if (bad != null) throw new InvalidOperationException($"Transaction not committed ({bad}); Revit rolled the colour scheme back.");
                }
            }

            return new
            {
                Success = true,
                DryRun = dryRun,
                ViewId = view.Id.GetIdValue(),
                ViewName = view.Name,
                Field = label,
                FilterPrefix = prefix,
                ColorMode = colorMode,
                RoomsInView = rooms.Count,
                RoomsColoured = groups.Sum(g => g.RoomCount),
                RoomsWithBlankValue = blankRooms,
                RoomsMissingParameter = missingParamRooms,
                Filters = rows,
                PlannedCreate = rows.Count(r => r.Action == "create"),
                PlannedUpdate = rows.Count(r => r.Action == "update"),
                Created = created,
                Updated = updated,
                StaleFilters = stale,
                StaleFiltersNote = stale.Count > 0
                    ? "Filters with this prefix and field whose value no room in this view has any more. They are left untouched (not removed, not deleted)."
                    : null,
                Blockers = blockers,
                Notes = new[]
                {
                    "Blank values and '-' get no filter (finish-schedule-governance: they mean no code).",
                    "Room colours show only when Rooms > Interior Fill is visible in the view's Visibility/Graphics.",
                    "Room parameters are never modified by this tool."
                }
            };
        }

        #endregion

        #region copy_room_finish_values

        private object CopyRoomFinishValues(JObject p)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            bool dryRun = RfcDryRun(p);
            bool copyBlank = p["copyBlank"]?.Value<bool>() ?? false;
            IdType sourceId = RfcId(p["sourceRoomId"]) ?? throw new ArgumentException("sourceRoomId is required.");
            var targetIds = (p["targetRoomIds"] as JArray)?.Select(v => v.Value<IdType>()).Distinct().ToList();
            if (targetIds == null || targetIds.Count == 0) throw new ArgumentException("targetRoomIds is required.");
            Room source = doc.GetElement(sourceId.ToElementId()) as Room
                ?? throw new ArgumentException($"sourceRoomId {sourceId} is not a room.");
            List<string> fields = RfcFields(p);

            // Resolve and validate every field on the source first; a bad field refuses the whole call.
            var sourceValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var fieldLabels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var notes = new List<object>();
            foreach (string f in fields)
            {
                Parameter sp = RfcFinishParam(source, f);
                if (sp == null) throw new ArgumentException($"Source room has no parameter '{f}'.");
                if (RfcIsIdentity(sp, f)) throw new ArgumentException($"Field '{f}' identifies the room (number / name / level / IFC*) and is refused.");
                if (sp.StorageType != StorageType.String) throw new ArgumentException($"Field '{f}' ({sp.Definition.Name}) is not a text parameter.");
                fieldLabels[f] = sp.Definition.Name;
                string v = sp.AsString() ?? "";
                if (RoomFinishMath.IsBlankFinishValue(v) && !copyBlank)
                {
                    notes.Add(new { Field = sp.Definition.Name, Reason = "source value is blank; not copied (copyBlank=false)" });
                    continue;
                }
                sourceValues[f] = RoomFinishMath.IsBlankFinishValue(v) ? "" : v;
            }

            var changes = new List<RfcFieldChange>();
            var skipped = new List<object>();
            foreach (IdType tid in targetIds)
            {
                Room target = doc.GetElement(tid.ToElementId()) as Room;
                if (target == null) { skipped.Add(new { RoomId = tid, Reason = "not a room" }); continue; }
                if (target.Id == source.Id) { skipped.Add(new { RoomId = tid, target.Number, Reason = "target is the source room" }); continue; }
                foreach (var kv in sourceValues)
                {
                    Parameter tp = RfcFinishParam(target, kv.Key);
                    string lbl = fieldLabels[kv.Key];
                    if (tp == null) { skipped.Add(new { RoomId = tid, target.Number, Field = lbl, Reason = "missing parameter" }); continue; }
                    if (tp.IsReadOnly) { skipped.Add(new { RoomId = tid, target.Number, Field = lbl, Reason = "read-only parameter" }); continue; }
                    if (tp.StorageType != StorageType.String) { skipped.Add(new { RoomId = tid, target.Number, Field = lbl, Reason = "not a text parameter" }); continue; }
                    string old = tp.AsString() ?? "";
                    if (string.Equals(old, kv.Value, StringComparison.Ordinal)) continue;
                    changes.Add(new RfcFieldChange
                    {
                        Room = target,
                        FieldKey = kv.Key,
                        Field = lbl,
                        Old = old,
                        New = kv.Value,
                        CodeDiff = RoomFinishMath.CodeDiff(old, kv.Value)
                    });
                }
            }

            int applied = 0;
            if (!dryRun && changes.Count > 0)
            {
                using (Transaction t = TransactionHelper.Begin(doc, "Copy room finish values"))
                {
                    t.Start();
                    var failures = new List<string>();
                    foreach (var c in changes)
                    {
                        try
                        {
                            Parameter tp = RfcFinishParam(c.Room, c.FieldKey);
                            if (tp != null && tp.Set(c.New)) applied++;
                            else failures.Add($"{c.Room.Number}/{c.Field}: Revit refused the value");
                        }
                        catch (Exception ex) { failures.Add($"{c.Room.Number}/{c.Field}: {ex.Message}"); }
                    }
                    if (failures.Count > 0)
                    {
                        t.RollBack();
                        throw new InvalidOperationException("Copy rolled back, nothing changed: " + string.Join("; ", failures.Take(20)));
                    }
                    string bad = RfcCommitStatus(t);
                    if (bad != null) throw new InvalidOperationException($"Transaction not committed ({bad}); nothing changed.");
                }
            }

            return new
            {
                Success = true,
                DryRun = dryRun,
                Source = new { RoomId = source.Id.GetIdValue(), source.Number, Name = RfcRoomName(source) },
                Fields = fields.Select(f => fieldLabels[f]).ToList(),
                CopyBlank = copyBlank,
                PlannedChanges = changes.Count,
                AppliedChanges = applied,
                Changes = changes.Select(c => new
                {
                    RoomId = c.Room.Id.GetIdValue(),
                    Room = c.Room.Number,
                    RoomName = RfcRoomName(c.Room),
                    c.Field,
                    c.Old,
                    c.New,
                    c.CodeDiff
                }).ToList(),
                SourceNotes = notes,
                Skipped = skipped
            };
        }

        private class RfcFieldChange
        {
            public Room Room;
            public string FieldKey, Field, Old, New, CodeDiff;
        }

        #endregion

        #region create_room_finish_walls

        private class RfcWallPlan
        {
            public Room Room;
            public int LoopIndex;
            public bool Island;
            public Curve Curve;
            public bool Exists;
            public IdType CreatedId;
        }

        private object CreateRoomFinishWalls(JObject p)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            bool dryRun = RfcDryRun(p);
            bool continueOnError = p["continueOnError"]?.Value<bool>() ?? false;

            IdType wallTypeId = RfcId(p["wallTypeId"]) ?? throw new ArgumentException("wallTypeId is required.");
            WallType wt = doc.GetElement(wallTypeId.ToElementId()) as WallType
                ?? throw new ArgumentException($"wallTypeId {wallTypeId} is not a wall type.");
            if (wt.Kind != WallKind.Basic) throw new ArgumentException($"Wall type '{wt.Name}' is {wt.Kind}; only basic walls are allowed.");
            double thickness = wt.Width;
            if (thickness <= 0) throw new ArgumentException($"Wall type '{wt.Name}' has no thickness.");

            double baseOffset = (RfcDouble(p["baseOffsetMm"], "baseOffsetMm") ?? 0) * RfcMm;
            double topOffset = (RfcDouble(p["topOffsetMm"], "topOffsetMm") ?? 0) * RfcMm;
            double? heightMm = RfcDouble(p["heightMm"], "heightMm");
            if (heightMm.HasValue && heightMm.Value < 1) throw new ArgumentException("heightMm must be >= 1.");
            Level baseLevelArg = RfcLevel(doc, p["baseLevelId"], p["baseLevelName"], "baseLevelId/baseLevelName");
            Level topLevel = RfcLevel(doc, p["topLevelId"], p["topLevelName"], "topLevelId/topLevelName");
            if (topLevel == null && !heightMm.HasValue) throw new ArgumentException("Give a top level (topLevelId / topLevelName) or heightMm.");

            var skipped = new List<object>();
            List<Room> rooms = RfcRooms(doc, p, skipped);
            var warnings = new List<object>();
            var plans = new List<RfcWallPlan>();
            var roomErrors = new List<object>();
            var heights = new Dictionary<ElementId, double>();

            // existing walls of this type, per base level, for the re-run check
            var existingByLevel = new Dictionary<ElementId, List<Curve>>();
            List<Curve> ExistingOn(ElementId levelId)
            {
                if (!existingByLevel.TryGetValue(levelId, out var list))
                {
                    list = new FilteredElementCollector(doc).OfClass(typeof(Wall)).Cast<Wall>()
                        .Where(w => w.GetTypeId() == wt.Id && w.LevelId == levelId)
                        .Select(w => (w.Location as LocationCurve)?.Curve).Where(c => c != null).ToList();
                    existingByLevel[levelId] = list;
                }
                return list;
            }

            double tol = 2 * RfcMm;
            foreach (Room room in rooms)
            {
                Level baseLevel = baseLevelArg ?? doc.GetElement(room.LevelId) as Level;
                if (baseLevel == null) { roomErrors.Add(new { RoomId = room.Id.GetIdValue(), room.Number, Reason = "room has no level" }); continue; }
                double? h = RoomFinishMath.WallHeight(baseLevel.ProjectElevation, baseOffset,
                    topLevel?.ProjectElevation, topOffset, heightMm.HasValue ? heightMm.Value * RfcMm : (double?)null,
                    1 * RfcMm, 10 * RfcMm, out string hErr);
                if (!h.HasValue) { roomErrors.Add(new { RoomId = room.Id.GetIdValue(), room.Number, Reason = hErr }); continue; }
                heights[room.Id] = h.Value;
                double z = baseLevel.ProjectElevation;

                List<List<Curve>> loops = RfcBoundaryLoops(room, out int outer);
                if (loops.Count == 0) { roomErrors.Add(new { RoomId = room.Id.GetIdValue(), room.Number, Reason = "no closed finish boundary" }); continue; }

                for (int li = 0; li < loops.Count; li++)
                {
                    bool isOuter = li == outer;
                    List<Curve> loop = loops[li];
                    var newCurves = new List<Curve>();
                    if (loop.All(c => c is Line))
                    {
                        var pts = RoomFinishMath.CleanLoop(loop.Select(c => RfcP(c.GetEndPoint(0))).ToList(), 1 * RfcMm);
                        if (pts.Count < 3)
                        {
                            warnings.Add(new { RoomId = room.Id.GetIdValue(), room.Number, Loop = li, Warning = "fewer than 3 vertices after cleanup; loop skipped" });
                            continue;
                        }
                        pts = RoomFinishMath.OrientInteriorLeft(pts, isOuter);
                        foreach (var e in RoomFinishMath.OffsetStraightLoop(pts, thickness / 2, 10 * RfcMm))
                        {
                            if (e.SkipReason != null)
                            {
                                warnings.Add(new { RoomId = room.Id.GetIdValue(), room.Number, Loop = li, Edge = e.SourceIndex,
                                    Warning = e.SkipReason == "short" ? "edge shorter than 10 mm after offset; skipped" : "edge collapsed by the offset (room narrower than the wall); skipped" });
                                continue;
                            }
                            newCurves.Add(Line.CreateBound(RfcXyz(e.Start, z), RfcXyz(e.End, z)));
                        }
                    }
                    else
                    {
                        warnings.Add(new { RoomId = room.Id.GetIdValue(), room.Number, Loop = li,
                            Warning = "loop contains arcs: each curve offset on its own, corners NOT trimmed (small overlaps or gaps possible; check visually)" });
                        double sign = (RoomFinishMath.SignedArea(RfcTessellate(loop)) > 0) == isOuter ? 1 : -1;
                        for (int ci = 0; ci < loop.Count; ci++)
                        {
                            Curve c = RfcAtZ(loop[ci], z);
                            if (c.Length <= 1 * RfcMm) continue;
                            Transform d = c.ComputeDerivatives(0.5, true);
                            XYZ tan = d.BasisX.Normalize();
                            XYZ inward = new XYZ(-tan.Y, tan.X, 0) * sign;
                            Curve off = c.CreateOffset(thickness / 2, XYZ.BasisZ);
                            XYZ moved = off.Evaluate(0.5, true) - d.Origin;
                            if (moved.DotProduct(inward) < 0) off = c.CreateOffset(-thickness / 2, XYZ.BasisZ);
                            if (off.Length < 10 * RfcMm)
                            {
                                warnings.Add(new { RoomId = room.Id.GetIdValue(), room.Number, Loop = li, Edge = ci, Warning = "edge shorter than 10 mm after offset; skipped" });
                                continue;
                            }
                            newCurves.Add(off);
                        }
                    }

                    foreach (Curve nc in newCurves)
                    {
                        P2 a0 = RfcP(nc.GetEndPoint(0)), a1 = RfcP(nc.GetEndPoint(1)), am = RfcP(nc.Evaluate(0.5, true));
                        bool exists = ExistingOn(baseLevel.Id).Any(ec =>
                            RoomFinishMath.SegmentsMatch(a0, a1, RfcP(ec.GetEndPoint(0)), RfcP(ec.GetEndPoint(1)), tol) &&
                            RoomFinishMath.Dist(am, RfcP(ec.Evaluate(0.5, true))) <= tol);
                        plans.Add(new RfcWallPlan { Room = room, LoopIndex = li, Island = !isOuter, Curve = nc, Exists = exists });
                    }
                }
            }

            var failures = new List<object>();
            int createdCount = 0;
            if (!dryRun && plans.Any(x => !x.Exists))
            {
                using (Transaction t = TransactionHelper.Begin(doc, "Create room finish walls"))
                {
                    t.Start();
                    foreach (var w in plans.Where(x => !x.Exists))
                    {
                        Level baseLevel = baseLevelArg ?? doc.GetElement(w.Room.LevelId) as Level;
                        SubTransaction st = continueOnError ? new SubTransaction(doc) : null;
                        try
                        {
                            st?.Start();
                            Wall wall = Wall.Create(doc, w.Curve, wt.Id, baseLevel.Id, heights[w.Room.Id], baseOffset, false, false);
                            wall.get_Parameter(BuiltInParameter.WALL_ATTR_ROOM_BOUNDING)?.Set(0);
                            if (topLevel != null)
                            {
                                wall.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE)?.Set(topLevel.Id);
                                wall.get_Parameter(BuiltInParameter.WALL_TOP_OFFSET)?.Set(topOffset);
                            }
                            st?.Commit();
                            w.CreatedId = wall.Id.GetIdValue();
                            createdCount++;
                        }
                        catch (Exception ex)
                        {
                            if (st != null && st.HasStarted()) st.RollBack();
                            failures.Add(new { RoomId = w.Room.Id.GetIdValue(), w.Room.Number, Loop = w.LoopIndex, Error = ex.Message });
                            if (!continueOnError) break;
                        }
                        finally { st?.Dispose(); }
                    }

                    if (!continueOnError && failures.Count > 0)
                    {
                        t.RollBack();
                        throw new InvalidOperationException("Finish walls rolled back, nothing created: " + JArray.FromObject(failures).ToString(Newtonsoft.Json.Formatting.None));
                    }
                    string bad = RfcCommitStatus(t);
                    if (bad != null) throw new InvalidOperationException($"Transaction not committed ({bad}); Revit rolled every finish wall back.");
                }
            }

            return new
            {
                Success = true,
                DryRun = dryRun,
                ContinueOnError = continueOnError,
                WallType = new { Id = wt.Id.GetIdValue(), wt.Name, ThicknessMm = Math.Round(thickness / RfcMm, 1) },
                TopLevel = topLevel?.Name,
                Rooms = rooms.Select(r => new
                {
                    RoomId = r.Id.GetIdValue(),
                    r.Number,
                    Name = RfcRoomName(r),
                    HeightMm = heights.ContainsKey(r.Id) ? Math.Round(heights[r.Id] / RfcMm, 1) : (double?)null,
                    PlannedWalls = plans.Count(x => x.Room.Id == r.Id && !x.Exists),
                    AlreadyExisting = plans.Count(x => x.Room.Id == r.Id && x.Exists),
                    IslandWalls = plans.Count(x => x.Room.Id == r.Id && x.Island && !x.Exists),
                    CreatedWallIds = plans.Where(x => x.Room.Id == r.Id && x.CreatedId != 0).Select(x => x.CreatedId).ToList()
                }).ToList(),
                PlannedWalls = plans.Count(x => !x.Exists),
                AlreadyExisting = plans.Count(x => x.Exists),
                Created = createdCount,
                Failures = failures,
                RoomErrors = roomErrors,
                Skipped = skipped,
                Warnings = warnings,
                Notes = new[]
                {
                    "Walls are placed on the centre line (finish boundary offset inward by half the wall thickness) and have Room Bounding switched off.",
                    "A wall of the same type with the same end points on the same level is treated as already existing and skipped."
                }
            };
        }

        #endregion

        #region create_room_finish_slabs

        private class RfcSlabPlan
        {
            public string Label;
            public IdType RoomId;
            public string RoomNumber;
            public IdType DoorId;
            public Level Level;
            public List<CurveLoop> Loops;
            public CurveArray RoofFootprint;
            public double Offset;
            public bool Exists;
            public IdType CreatedId;
            public string Note;
        }

        private object CreateRoomFinishSlabs(JObject p)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            bool dryRun = RfcDryRun(p);
            bool continueOnError = p["continueOnError"]?.Value<bool>() ?? false;
            string mode = (p["mode"]?.Value<string>() ?? "floor").Trim().ToLowerInvariant();
            if (mode != "floor" && mode != "ceiling" && mode != "threshold" && mode != "roof")
                throw new ArgumentException("mode must be floor, ceiling, threshold or roof.");
            double offset = (RfcDouble(p["offsetMm"], "offsetMm") ?? 0) * RfcMm;

            FloorType ft = null;
            RoofType rt = null;
            if (mode == "roof")
            {
                IdType rid = RfcId(p["roofTypeId"]) ?? throw new ArgumentException("roofTypeId is required for mode=roof.");
                rt = doc.GetElement(rid.ToElementId()) as RoofType ?? throw new ArgumentException($"roofTypeId {rid} is not a roof type.");
            }
            else
            {
                IdType fid = RfcId(p["floorTypeId"]) ?? throw new ArgumentException($"floorTypeId is required for mode={mode}.");
                ft = doc.GetElement(fid.ToElementId()) as FloorType ?? throw new ArgumentException($"floorTypeId {fid} is not a floor type.");
                if (ft.IsFoundationSlab) throw new ArgumentException($"Floor type '{ft.Name}' is a foundation slab; not allowed.");
            }

            double ceilingOffset = 0;
            double thickness = 0;
            if (mode == "ceiling")
            {
                double? ch = RfcDouble(p["ceilingHeightMm"], "ceilingHeightMm");
                if (!ch.HasValue) throw new ArgumentException("ceilingHeightMm is required for mode=ceiling.");
                if (ch.Value < 0) throw new ArgumentException("ceilingHeightMm must not be negative.");
                CompoundStructure cs = ft.GetCompoundStructure();
                thickness = cs != null ? cs.GetWidth() : (ft.get_Parameter(BuiltInParameter.FLOOR_ATTR_DEFAULT_THICKNESS_PARAM)?.AsDouble() ?? 0);
                if (thickness <= 0) throw new ArgumentException($"Cannot read the thickness of floor type '{ft.Name}'.");
                // domain step 5: slab top offset = ceiling height + type thickness, so the underside sits at the ceiling height
                ceilingOffset = ch.Value * RfcMm + thickness;
            }

            var skipped = new List<object>();
            List<Room> rooms = RfcRooms(doc, p, skipped);
            var plans = new List<RfcSlabPlan>();
            var warnings = new List<object>();

            if (mode == "threshold")
            {
                var roomIds = new HashSet<ElementId>(rooms.Select(r => r.Id));
                var phases = doc.Phases.Cast<Phase>().ToList();
                var doors = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Doors)
                    .WhereElementIsNotElementType().OfType<FamilyInstance>().ToList();
                foreach (FamilyInstance door in doors)
                {
                    var linked = new HashSet<ElementId>();
                    foreach (Phase ph in phases)
                    {
                        Room a = null, b = null;
                        try { a = door.get_FromRoom(ph); } catch { }
                        try { b = door.get_ToRoom(ph); } catch { }
                        if (a != null && roomIds.Contains(a.Id)) linked.Add(a.Id);
                        if (b != null && roomIds.Contains(b.Id)) linked.Add(b.Id);
                    }
                    if (linked.Count == 0) continue;
                    Room firstRoom = rooms.First(r => linked.Contains(r.Id));
                    string label = $"door {door.Id.GetIdValue()}";

                    Wall host = door.Host as Wall;
                    Line hostLine = (host?.Location as LocationCurve)?.Curve as Line;
                    if (host == null || hostLine == null)
                    {
                        skipped.Add(new { DoorId = door.Id.GetIdValue(), Reason = host == null ? "host is not a wall" : "host wall is not straight" });
                        continue;
                    }
                    XYZ ip = (door.Location as LocationPoint)?.Point;
                    if (ip == null) { skipped.Add(new { DoorId = door.Id.GetIdValue(), Reason = "door has no insertion point" }); continue; }

                    // width: family width (never the rough width); depth: host wall thickness
                    Parameter wp = door.get_Parameter(BuiltInParameter.FAMILY_WIDTH_PARAM)
                        ?? door.Symbol?.get_Parameter(BuiltInParameter.FAMILY_WIDTH_PARAM)
                        ?? door.get_Parameter(BuiltInParameter.DOOR_WIDTH)
                        ?? door.Symbol?.get_Parameter(BuiltInParameter.DOOR_WIDTH);
                    double width = wp != null && wp.StorageType == StorageType.Double ? wp.AsDouble() : 0;
                    if (width <= 0)
                    {
                        Parameter tw = door.Symbol?.get_Parameter(BuiltInParameter.FAMILY_WIDTH_PARAM) ?? door.Symbol?.get_Parameter(BuiltInParameter.DOOR_WIDTH);
                        width = tw != null && tw.StorageType == StorageType.Double ? tw.AsDouble() : 0;
                    }
                    if (width <= 0) { skipped.Add(new { DoorId = door.Id.GetIdValue(), Reason = "door family width not found (rough width is not used)" }); continue; }
                    double depth = host.Width;

                    // centre on the wall centre line: project the insertion point on the location line, then
                    // shift by the location-line offset for finish-face location lines.
                    XYZ dir = hostLine.Direction;
                    XYZ onLine = hostLine.Project(ip)?.XYZPoint ?? ip;
                    int keyRef = host.get_Parameter(BuiltInParameter.WALL_KEY_REF_PARAM)?.AsInteger() ?? 0;
                    XYZ centre = onLine;
                    if (keyRef == 2) centre = onLine - host.Orientation * (depth / 2);       // exterior finish face
                    else if (keyRef == 3) centre = onLine + host.Orientation * (depth / 2);  // interior finish face
                    else if (keyRef != 0)
                        warnings.Add(new { DoorId = door.Id.GetIdValue(), Warning = "host wall location line is a core line; threshold centred on that line, check visually" });

                    Level lvl = doc.GetElement(door.LevelId) as Level ?? doc.GetElement(firstRoom.LevelId) as Level;
                    double z = lvl.ProjectElevation;
                    var rect = RoomFinishMath.ThresholdRectangle(RfcP(centre), dir.X, dir.Y, width, depth);
                    var loop = new CurveLoop();
                    for (int i = 0; i < rect.Count; i++)
                        loop.Append(Line.CreateBound(RfcXyz(rect[i], z), RfcXyz(rect[(i + 1) % rect.Count], z)));
                    plans.Add(new RfcSlabPlan
                    {
                        Label = label,
                        RoomId = firstRoom.Id.GetIdValue(),
                        RoomNumber = firstRoom.Number,
                        DoorId = door.Id.GetIdValue(),
                        Level = lvl,
                        Loops = new List<CurveLoop> { loop },
                        Offset = 0,
                        Note = $"width {Math.Round(width / RfcMm)} mm x depth {Math.Round(depth / RfcMm)} mm"
                    });
                }
            }
            else
            {
                foreach (Room room in rooms)
                {
                    Level lvl = doc.GetElement(room.LevelId) as Level;
                    if (lvl == null) { skipped.Add(new { RoomId = room.Id.GetIdValue(), room.Number, Reason = "room has no level" }); continue; }
                    double z = lvl.ProjectElevation;
                    List<List<Curve>> loops = RfcBoundaryLoops(room, out int outer);
                    if (loops.Count == 0) { skipped.Add(new { RoomId = room.Id.GetIdValue(), room.Number, Reason = "no closed finish boundary" }); continue; }

                    var plan = new RfcSlabPlan
                    {
                        Label = $"room {room.Number}",
                        RoomId = room.Id.GetIdValue(),
                        RoomNumber = room.Number,
                        Level = lvl,
                        Offset = mode == "ceiling" ? ceilingOffset : offset
                    };
                    try
                    {
                        if (mode == "roof")
                        {
                            plan.RoofFootprint = new CurveArray();
                            foreach (Curve c in loops[outer]) plan.RoofFootprint.Append(RfcAtZ(c, z));
                            plan.Loops = new List<CurveLoop> { CurveLoop.Create(loops[outer].Select(c => RfcAtZ(c, z)).ToList()) };
                            if (loops.Count > 1) plan.Note = "outer loop only; island loops ignored for the roof";
                        }
                        else
                        {
                            plan.Loops = loops.Select(l => CurveLoop.Create(l.Select(c => RfcAtZ(c, z)).ToList())).ToList();
                            if (loops.Count > 1) plan.Note = $"{loops.Count - 1} island loop(s) cut out";
                        }
                    }
                    catch (Exception ex)
                    {
                        skipped.Add(new { RoomId = room.Id.GetIdValue(), room.Number, Reason = "boundary is not a valid closed loop: " + ex.Message });
                        continue;
                    }
                    plans.Add(plan);
                }
            }

            // re-run check: same type, same level, same offset, same XY extents
            double tol = 2 * RfcMm;
            ElementId typeId = mode == "roof" ? rt.Id : ft.Id;
            var existing = mode == "roof"
                ? new FilteredElementCollector(doc).OfClass(typeof(FootPrintRoof)).Cast<Element>().Where(e => e.GetTypeId() == typeId).ToList()
                : new FilteredElementCollector(doc).OfClass(typeof(Floor)).Cast<Element>().Where(e => e.GetTypeId() == typeId).ToList();
            BuiltInParameter offParam = mode == "roof" ? BuiltInParameter.ROOF_LEVEL_OFFSET_PARAM : BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM;
            BuiltInParameter levelParam = mode == "roof" ? BuiltInParameter.ROOF_BASE_LEVEL_PARAM : BuiltInParameter.LEVEL_PARAM;
            foreach (var plan in plans)
            {
                double[] ext = RfcExtents(plan.Loops);
                plan.Exists = existing.Any(e =>
                {
                    ElementId lid = e.LevelId != ElementId.InvalidElementId ? e.LevelId : (e.get_Parameter(levelParam)?.AsElementId() ?? ElementId.InvalidElementId);
                    if (lid != plan.Level.Id) return false;
                    double eo = e.get_Parameter(offParam)?.AsDouble() ?? 0;
                    if (Math.Abs(eo - plan.Offset) > tol) return false;
                    return RfcExtentsMatch(e.get_BoundingBox(null), ext, tol);
                });
            }

            var failures = new List<object>();
            int createdCount = 0;
            if (!dryRun && plans.Any(x => !x.Exists))
            {
                using (Transaction t = TransactionHelper.Begin(doc, "Create room finish slabs (" + mode + ")"))
                {
                    t.Start();
                    foreach (var plan in plans.Where(x => !x.Exists))
                    {
                        SubTransaction st = continueOnError ? new SubTransaction(doc) : null;
                        try
                        {
                            st?.Start();
                            Element created;
                            if (mode == "roof")
                            {
                                FootPrintRoof roof = doc.Create.NewFootPrintRoof(plan.RoofFootprint, plan.Level, rt, out ModelCurveArray mca);
                                foreach (ModelCurve mc in mca) roof.set_DefinesSlope(mc, false);
                                roof.get_Parameter(BuiltInParameter.ROOF_LEVEL_OFFSET_PARAM)?.Set(plan.Offset);
                                created = roof;
                            }
                            else
                            {
                                Floor floor = Floor.Create(doc, plan.Loops, ft.Id, plan.Level.Id);
                                floor.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM)?.Set(plan.Offset);
                                created = floor;
                            }
                            st?.Commit();
                            plan.CreatedId = created.Id.GetIdValue();
                            createdCount++;
                        }
                        catch (Exception ex)
                        {
                            if (st != null && st.HasStarted()) st.RollBack();
                            failures.Add(new { plan.Label, plan.RoomId, plan.DoorId, Error = ex.Message });
                            if (!continueOnError) break;
                        }
                        finally { st?.Dispose(); }
                    }

                    if (!continueOnError && failures.Count > 0)
                    {
                        t.RollBack();
                        throw new InvalidOperationException("Finish slabs rolled back, nothing created: " + JArray.FromObject(failures).ToString(Newtonsoft.Json.Formatting.None));
                    }
                    string bad = RfcCommitStatus(t);
                    if (bad != null) throw new InvalidOperationException($"Transaction not committed ({bad}); Revit rolled every slab back.");
                }
            }

            return new
            {
                Success = true,
                DryRun = dryRun,
                Mode = mode,
                ContinueOnError = continueOnError,
                Type = mode == "roof" ? new { Id = rt.Id.GetIdValue(), rt.Name } : new { Id = ft.Id.GetIdValue(), ft.Name },
                CeilingSlabThicknessMm = mode == "ceiling" ? Math.Round(thickness / RfcMm, 1) : (double?)null,
                Items = plans.Select(x => new
                {
                    x.Label,
                    x.RoomId,
                    Room = x.RoomNumber,
                    DoorId = x.DoorId == 0 ? (IdType?)null : x.DoorId,
                    Level = x.Level.Name,
                    OffsetMm = Math.Round(x.Offset / RfcMm, 1),
                    Status = x.Exists ? "already exists" : (x.CreatedId != 0 ? "created" : (dryRun ? "planned" : "not created")),
                    CreatedId = x.CreatedId == 0 ? (IdType?)null : x.CreatedId,
                    x.Note
                }).ToList(),
                Planned = plans.Count(x => !x.Exists),
                AlreadyExisting = plans.Count(x => x.Exists),
                Created = createdCount,
                Failures = failures,
                Skipped = skipped,
                Warnings = warnings
            };
        }

        #endregion
    }
}
