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
    /// tag_rooms_in_view: place a RoomTag at each room's location point in a plan view.
    /// - Rooms: roomIds, or every placed room on the view's level whose phase is the view's phase.
    /// - Rooms that already have a tag in this view are skipped (skipTagged, default true).
    /// - Tag type: tagTypeId, else the most used room tag type in matchTagTypeFromViewId,
    ///   else Revit's default room tag type.
    /// - dryRun (default true) only reports; execution is one Transaction (Ctrl+Z reverts).
    /// </summary>
    public partial class CommandExecutor
    {
        private object TagRoomsInView(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;

            IdType? viewIdVal = parameters["viewId"]?.Value<IdType?>();
            string viewName = parameters["viewName"]?.Value<string>();
            IdType? tagTypeIdVal = parameters["tagTypeId"]?.Value<IdType?>();
            IdType? matchViewIdVal = parameters["matchTagTypeFromViewId"]?.Value<IdType?>();
            bool skipTagged = parameters["skipTagged"]?.Value<bool?>() ?? true;
            bool dryRun = parameters["dryRun"]?.Value<bool?>() ?? true;
            var roomIdsTok = parameters["roomIds"] as JArray;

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
            if (view == null) throw new Exception("Plan view not found (viewId / viewName).");
            Level level = view.GenLevel;
            if (level == null) throw new Exception($"View '{view.Name}' has no associated level.");
            ElementId viewPhaseId = view.get_Parameter(BuiltInParameter.VIEW_PHASE)?.AsElementId();

            // Resolve tag type
            ElementId tagTypeId = ElementId.InvalidElementId;
            string tagTypeSource = "revit_default";
            if (tagTypeIdVal.HasValue)
            {
                var tt = doc.GetElement(tagTypeIdVal.Value.ToElementId()) as FamilySymbol;
                if (tt == null || tt.Category == null || tt.Category.Id.GetIdValue() != (IdType)(int)BuiltInCategory.OST_RoomTags)
                    throw new Exception($"tagTypeId {tagTypeIdVal.Value} is not a room tag type.");
                tagTypeId = tt.Id;
                tagTypeSource = "tagTypeId";
            }
            else if (matchViewIdVal.HasValue)
            {
                var refTags = new FilteredElementCollector(doc, matchViewIdVal.Value.ToElementId())
                    .OfClass(typeof(SpatialElementTag)).OfType<RoomTag>().ToList();
                var top = refTags.GroupBy(t => t.GetTypeId().GetIdValue()).OrderByDescending(g => g.Count()).FirstOrDefault();
                if (top == null) throw new Exception($"View {matchViewIdVal.Value} has no room tags to copy the type from.");
                tagTypeId = top.Key.ToElementId();
                tagTypeSource = "matchTagTypeFromViewId";
            }

            // Rooms already tagged in this view
            var taggedInView = new HashSet<IdType>();
            foreach (RoomTag t in new FilteredElementCollector(doc, view.Id).OfClass(typeof(SpatialElementTag)).OfType<RoomTag>())
            {
                try { if (t.Room != null) taggedInView.Add(t.Room.Id.GetIdValue()); } catch { }
            }

            // Collect rooms
            List<Room> rooms;
            if (roomIdsTok != null && roomIdsTok.Count > 0)
            {
                rooms = new List<Room>();
                foreach (var tok in roomIdsTok)
                {
                    var r = doc.GetElement(tok.Value<IdType>().ToElementId()) as Room;
                    if (r == null) throw new Exception($"Element {tok} is not a room.");
                    rooms.Add(r);
                }
            }
            else
            {
                rooms = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms)
                    .WhereElementIsNotElementType().Cast<Room>()
                    .Where(r => r.Area > 0 && r.LevelId == level.Id
                        && (viewPhaseId == null || r.get_Parameter(BuiltInParameter.ROOM_PHASE)?.AsElementId() == viewPhaseId))
                    .ToList();
            }

            var plan = new List<Tuple<Room, UV>>();
            var report = new List<object>();
            int skipped = 0;
            foreach (var r in rooms)
            {
                string status;
                UV uv = null;
                var lp = r.Location as LocationPoint;
                if (r.Area <= 0 || lp == null) status = "unplaced";
                else if (r.LevelId != level.Id) status = "other_level";
                else if (skipTagged && taggedInView.Contains(r.Id.GetIdValue())) status = "already_tagged";
                else { status = "tag"; uv = new UV(lp.Point.X, lp.Point.Y); plan.Add(Tuple.Create(r, uv)); }
                if (status != "tag") skipped++;
                report.Add(new { RoomId = r.Id.GetIdValue(), r.Number, Name = r.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString(), Status = status });
            }

            var created = new List<object>();
            if (!dryRun && plan.Count > 0)
            {
                using (var t = new Transaction(doc, "Tag rooms in view"))
                {
                    var opts = t.GetFailureHandlingOptions();
                    opts.SetFailuresPreprocessor(new WarningSwallower());
                    t.SetFailureHandlingOptions(opts);
                    t.Start();
                    foreach (var p in plan)
                    {
                        RoomTag tag = doc.Create.NewRoomTag(new LinkElementId(p.Item1.Id), p.Item2, view.Id);
                        if (tag == null) continue;
                        if (tagTypeId != ElementId.InvalidElementId && tag.GetTypeId() != tagTypeId)
                            tag.ChangeTypeId(tagTypeId);
                        created.Add(new { TagId = tag.Id.GetIdValue(), RoomId = p.Item1.Id.GetIdValue(), p.Item1.Number });
                    }
                    t.Commit();
                }
            }

            string tagTypeName = tagTypeId != ElementId.InvalidElementId
                ? (doc.GetElement(tagTypeId) as FamilySymbol) is FamilySymbol fs ? $"{fs.FamilyName}: {fs.Name}" : null
                : null;

            return new
            {
                View = new { Id = view.Id.GetIdValue(), view.Name },
                Level = level.Name,
                DryRun = dryRun,
                TagType = new { Id = tagTypeId == ElementId.InvalidElementId ? (IdType?)null : tagTypeId.GetIdValue(), Name = tagTypeName, Source = tagTypeSource },
                RoomCount = rooms.Count,
                ToTagCount = plan.Count,
                SkippedCount = skipped,
                CreatedCount = created.Count,
                Created = created,
                Rooms = report
            };
        }
    }
}
