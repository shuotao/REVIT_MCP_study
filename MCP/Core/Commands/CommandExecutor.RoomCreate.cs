using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Newtonsoft.Json.Linq;

#if REVIT2025_OR_GREATER
using IdType = System.Int64;
#else
using IdType = System.Int32;
#endif

namespace RevitMCP.Core
{
    /// <summary>
    /// create_rooms_in_empty_regions: place a Room in every enclosed plan circuit of a
    /// floor plan's level that has no room yet, in that view's phase.
    /// - Circuits come from Document.get_PlanTopology(level, phase).
    /// - A circuit counts as occupied if PlanCircuit.IsRoomLocated, or if an existing room
    ///   in the same phase contains the circuit's inside point (double check).
    /// - Circuits smaller than minAreaM2 are skipped (shafts, wall gaps).
    /// - dryRun (default true) only reports; execution is one Transaction (Ctrl+Z reverts).
    /// </summary>
    public partial class CommandExecutor
    {
        private object CreateRoomsInEmptyRegions(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;

            IdType? viewIdVal = parameters["viewId"]?.Value<IdType?>();
            string viewName = parameters["viewName"]?.Value<string>();
            string roomName = parameters["roomName"]?.Value<string>();
            bool dryRun = parameters["dryRun"]?.Value<bool?>() ?? true;
            double minAreaM2 = parameters["minAreaM2"]?.Value<double?>() ?? 1.0;

            if (string.IsNullOrWhiteSpace(roomName))
                throw new Exception("roomName is required.");

            ViewPlan view = null;
            if (viewIdVal.HasValue)
                view = doc.GetElement(viewIdVal.Value.ToElementId()) as ViewPlan;
            else if (!string.IsNullOrWhiteSpace(viewName))
            {
                var matches = new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
                    .Where(v => !v.IsTemplate && v.Name == viewName).ToList();
                if (matches.Count > 1) throw new Exception($"View name '{viewName}' is ambiguous ({matches.Count} matches); pass viewId.");
                view = matches.FirstOrDefault();
            }
            if (view == null) throw new Exception("Floor plan view not found (viewId / viewName).");

            Level level = view.GenLevel;
            if (level == null) throw new Exception($"View '{view.Name}' has no associated level.");

            ElementId phaseId = view.get_Parameter(BuiltInParameter.VIEW_PHASE)?.AsElementId();
            Phase phase = phaseId != null ? doc.GetElement(phaseId) as Phase : null;
            if (phase == null) throw new Exception($"View '{view.Name}' has no phase.");

            const double sqftToM2 = 0.09290304;
            const double ftToMm = 304.8;
            double testZ = level.ProjectElevation + 1.0; // 1 ft above level

            var candidates = new List<PlanCircuit>();
            var report = new List<object>();
            int occupied = 0, tooSmall = 0;
            var created = new List<object>();
            int autoTagsRemoved = 0;

            // get_PlanTopology may rebuild a stale topology, which modifies the document,
            // so it must run inside a transaction. dryRun rolls the transaction back.
            using (var t = new Transaction(doc, "Create rooms in empty regions"))
            {
            var opts = t.GetFailureHandlingOptions();
            opts.SetFailuresPreprocessor(new WarningSwallower());
            t.SetFailureHandlingOptions(opts);
            t.Start();

            PlanTopology topo = doc.get_PlanTopology(level, phase);
            foreach (PlanCircuit c in topo.Circuits)
            {
                double areaM2 = c.Area * sqftToM2;
                UV p = c.GetPointInside();
                Room existing = doc.GetRoomAtPoint(new XYZ(p.U, p.V, testZ), phase);
                bool isOccupied = c.IsRoomLocated || existing != null;
                string status;
                if (isOccupied) { status = "occupied"; occupied++; }
                else if (areaM2 < minAreaM2) { status = "too_small"; tooSmall++; }
                else { status = "candidate"; candidates.Add(c); }

                report.Add(new
                {
                    Status = status,
                    AreaM2 = Math.Round(areaM2, 2),
                    PointMm = new { X = Math.Round(p.U * ftToMm, 0), Y = Math.Round(p.V * ftToMm, 0) },
                    ExistingRoom = existing == null ? null : new { Id = existing.Id.GetIdValue(), existing.Number, existing.Name }
                });
            }

            if (dryRun || candidates.Count == 0)
            {
                t.RollBack();
            }
            else
            {
                var createdRaw = new List<Tuple<ElementId, UV>>();
                foreach (var c in candidates)
                {
                    Room unplaced = doc.Create.NewRoom(phase);
                    Room room = doc.Create.NewRoom(unplaced, c);
                    room.Name = roomName;
                    createdRaw.Add(Tuple.Create(room.Id, c.GetPointInside()));
                }
                // NewRoom(room, circuit) also drops a RoomTag into some plan view of that level
                // (not necessarily this one). Remove those; tags are placed with tag_rooms_in_view.
                doc.Regenerate();
                var newRoomIds = new HashSet<IdType>(createdRaw.Select(cr => cr.Item1.GetIdValue()));
                var autoTagIds = new FilteredElementCollector(doc)
                    .OfClass(typeof(SpatialElementTag)).OfType<RoomTag>()
                    .Where(rt => { try { return rt.Room != null && newRoomIds.Contains(rt.Room.Id.GetIdValue()); } catch { return false; } })
                    .Select(rt => rt.Id).ToList();
                if (autoTagIds.Count > 0) doc.Delete(autoTagIds);
                autoTagsRemoved = autoTagIds.Count;
                t.Commit();
                // Report area after regeneration
                foreach (var cr in createdRaw)
                {
                    var r = doc.GetElement(cr.Item1) as Room;
                    created.Add(new
                    {
                        Id = cr.Item1.GetIdValue(),
                        Number = r?.Number,
                        Name = r?.Name,
                        AreaM2 = r == null ? 0 : Math.Round(r.Area * sqftToM2, 2),
                        PointMm = new { X = Math.Round(cr.Item2.U * ftToMm, 0), Y = Math.Round(cr.Item2.V * ftToMm, 0) }
                    });
                }
            }
            }

            return new
            {
                View = new { Id = view.Id.GetIdValue(), view.Name },
                Level = level.Name,
                Phase = phase.Name,
                DryRun = dryRun,
                CircuitCount = report.Count,
                OccupiedCount = occupied,
                TooSmallCount = tooSmall,
                CandidateCount = candidates.Count,
                CreatedCount = created.Count,
                AutoTagsRemoved = autoTagsRemoved,
                Created = created,
                Circuits = report
            };
        }
    }
}
