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
    /// <summary>
    /// place_views_on_sheets: the canonical batch "put views / schedules on sheets" command.
    ///
    /// Merged from two fork contributions (harvest wave H5):
    ///  - 7alexhuang-ux: batch placements list across sheets, explicit xMm/yMm, title-block-frame fallback,
    ///    moveExisting for views already on the same sheet.
    ///  - CWLIN: schedule support (ScheduleSheetInstance), even horizontal distribution inside the title block when no
    ///    position is given, refusal of views already placed on another sheet.
    ///
    /// Input: placements [{ viewId, sheetId, xMm?, yMm?, leftMm?, topMm? }], moveExisting (default false), dryRun (default false).
    /// Sheet coordinates are millimetres in the sheet's own coordinate system. For schedules leftMm/topMm measure from the
    /// title block's left/top edge when xMm/yMm are omitted. Placements without any position are spread evenly (per sheet)
    /// across the title block width, vertically centred. dryRun runs the placements and rolls the transaction back.
    /// </summary>
    public partial class CommandExecutor
    {
        private const double SheetMillimetersPerFoot = 304.8;
        private const int PlaceViewsMaxPlacements = 300;

        private sealed class PlaceViewsEntry
        {
            public int Index;
            public IdType SheetIdValue, ViewIdValue;
            public ViewSheet Sheet;
            public View View;
            public double? XFt, YFt, LeftFt, TopFt;
            public XYZ Target;
        }

        private object PlaceViewsOnSheets(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var placements = parameters?["placements"] as JArray;
            bool moveExisting = parameters?["moveExisting"]?.Value<bool>() ?? false;
            bool dryRun = parameters?["dryRun"]?.Value<bool>() ?? false;

            if (placements == null || placements.Count == 0)
                throw new ArgumentException("placements is required: a non-empty array of { viewId, sheetId, xMm?, yMm? }.");
            if (placements.Count > PlaceViewsMaxPlacements)
                throw new ArgumentException($"placements has {placements.Count} entries; the maximum is {PlaceViewsMaxPlacements} per call.");

            var results = new List<JObject>();
            var entries = new List<PlaceViewsEntry>();
            var seenViews = new HashSet<(IdType, IdType)>();

            // ---- validate each entry (no model change); a bad entry is reported and skipped, the others continue ----
            for (int i = 0; i < placements.Count; i++)
            {
                JToken item = placements[i];
                IdType sheetIdValue = item?["sheetId"]?.Value<IdType>() ?? 0;
                IdType viewIdValue = item?["viewId"]?.Value<IdType>() ?? 0;
                try
                {
                    if (sheetIdValue == 0 || viewIdValue == 0)
                        throw new InvalidOperationException("sheetId and viewId must both be valid element ids.");
                    ViewSheet sheet = doc.GetElement(sheetIdValue.ToElementId()) as ViewSheet;
                    View view = doc.GetElement(viewIdValue.ToElementId()) as View;
                    if (sheet == null) throw new InvalidOperationException($"Sheet {sheetIdValue} not found.");
                    if (view == null || view is ViewSheet || view.IsTemplate)
                        throw new InvalidOperationException($"View {viewIdValue} not found or not placeable (sheet or template).");
                    if (!seenViews.Add((sheetIdValue, viewIdValue)))
                        throw new InvalidOperationException("Duplicate entry (same view and sheet already listed).");

                    var entry = new PlaceViewsEntry { Index = i, SheetIdValue = sheetIdValue, ViewIdValue = viewIdValue, Sheet = sheet, View = view };
                    if (item["xMm"] != null && item["yMm"] != null)
                    {
                        entry.XFt = item["xMm"].Value<double>() / SheetMillimetersPerFoot;
                        entry.YFt = item["yMm"].Value<double>() / SheetMillimetersPerFoot;
                    }
                    else if (item["xMm"] != null || item["yMm"] != null)
                    {
                        throw new InvalidOperationException("Give both xMm and yMm, or neither.");
                    }

                    if (item["leftMm"] != null) entry.LeftFt = item["leftMm"].Value<double>() / SheetMillimetersPerFoot;
                    if (item["topMm"] != null) entry.TopFt = item["topMm"].Value<double>() / SheetMillimetersPerFoot;
                    entries.Add(entry);
                }
                catch (Exception ex)
                {
                    results.Add(new JObject { ["Index"] = i, ["Success"] = false, ["Action"] = "Refused", ["SheetId"] = sheetIdValue, ["ViewId"] = viewIdValue, ["Error"] = ex.Message });
                }
            }

            // ---- resolve positions: explicit, else spread evenly per sheet inside the title block ----
            var frames = new Dictionary<ElementId, double[]>();
            foreach (var group in entries.GroupBy(e => e.Sheet.Id))
            {
                double[] frame = SheetFrame(doc, group.First().Sheet);
                frames[group.Key] = frame;
                var unplaced = group.Where(e => !e.XFt.HasValue && !(e.View is ViewSchedule)).ToList();
                for (int k = 0; k < unplaced.Count; k++)
                {
                    double cx = frame[0] + (frame[1] - frame[0]) * (k + 0.5) / unplaced.Count;
                    unplaced[k].Target = new XYZ(cx, (frame[2] + frame[3]) / 2.0, 0);
                }

                foreach (var e in group)
                {
                    if (e.XFt.HasValue) e.Target = new XYZ(e.XFt.Value, e.YFt.Value, 0);
                    else if (e.View is ViewSchedule)
                    {
                        double left = e.LeftFt ?? 15 / SheetMillimetersPerFoot;
                        double top = e.TopFt ?? 15 / SheetMillimetersPerFoot;
                        e.Target = new XYZ(frame[0] + left, frame[3] - top, 0);
                    }
                }
            }

            int created = 0, moved = 0, skipped = 0;
            using (var trans = new Transaction(doc, "Place views on sheets"))
            {
                trans.Start();
                foreach (PlaceViewsEntry e in entries)
                {
                    var row = new JObject { ["Index"] = e.Index, ["SheetId"] = e.SheetIdValue, ["SheetNumber"] = e.Sheet.SheetNumber, ["ViewId"] = e.ViewIdValue, ["ViewName"] = e.View.Name };
                    try
                    {
                        ElementId viewId = e.View.Id;
                        if (e.View is ViewSchedule)
                        {
                            ScheduleSheetInstance existingSchedule = new FilteredElementCollector(doc, e.Sheet.Id)
                                .OfClass(typeof(ScheduleSheetInstance)).Cast<ScheduleSheetInstance>()
                                .FirstOrDefault(s => s.ScheduleId == viewId);
                            if (existingSchedule != null)
                            {
                                if (!moveExisting)
                                {
                                    row["Success"] = true; row["Action"] = "Skipped"; row["Reason"] = "Schedule is already on this sheet.";
                                    skipped++;
                                }
                                else
                                {
                                    existingSchedule.Point = e.Target;
                                    row["Success"] = true; row["Action"] = dryRun ? "WouldMove" : "Moved"; row["ScheduleInstanceId"] = existingSchedule.Id.GetIdValue();
                                    moved++;
                                }
                            }
                            else
                            {
                                ScheduleSheetInstance inst = ScheduleSheetInstance.Create(doc, e.Sheet.Id, viewId, e.Target);
                                row["Success"] = true; row["Action"] = dryRun ? "WouldCreate" : "Created"; row["ScheduleInstanceId"] = inst.Id.GetIdValue();
                                created++;
                            }

                            results.Add(row);
                            continue;
                        }

                        Viewport existing = e.Sheet.GetAllViewports()
                            .Select(id => doc.GetElement(id) as Viewport)
                            .FirstOrDefault(vp => vp != null && vp.ViewId == viewId);
                        if (existing != null)
                        {
                            if (moveExisting)
                            {
                                existing.SetBoxCenter(e.Target);
                                row["Success"] = true; row["Action"] = dryRun ? "WouldMove" : "Moved"; row["ViewportId"] = existing.Id.GetIdValue();
                                moved++;
                            }
                            else
                            {
                                row["Success"] = true; row["Action"] = "Skipped"; row["Reason"] = "View is already on this sheet."; row["ViewportId"] = existing.Id.GetIdValue();
                                skipped++;
                            }

                            results.Add(row);
                            continue;
                        }

                        // A model view can sit on only one sheet: refuse and say where it is.
                        Viewport elsewhere = new FilteredElementCollector(doc).OfClass(typeof(Viewport)).Cast<Viewport>()
                            .FirstOrDefault(vp => vp.ViewId == viewId);
                        if (elsewhere != null && !(e.View.ViewType == ViewType.Legend))
                        {
                            var otherSheet = doc.GetElement(elsewhere.SheetId) as ViewSheet;
                            throw new InvalidOperationException($"View is already placed on sheet {otherSheet?.SheetNumber ?? elsewhere.SheetId.GetIdValue().ToString()}; a view can be on one sheet only.");
                        }

                        if (!Viewport.CanAddViewToSheet(doc, e.Sheet.Id, viewId))
                            throw new InvalidOperationException("Revit does not allow this view on the target sheet (unsupported view type).");

                        Viewport vpNew = Viewport.Create(doc, e.Sheet.Id, viewId, e.Target);
                        row["Success"] = true; row["Action"] = dryRun ? "WouldCreate" : "Created"; row["ViewportId"] = vpNew.Id.GetIdValue();
                        created++;
                        results.Add(row);
                    }
                    catch (Exception ex)
                    {
                        row["Success"] = false; row["Action"] = "Failed"; row["Error"] = ex.Message;
                        results.Add(row);
                    }

                    if (row["Success"] != null && row["Success"].Value<bool>() && row["Action"] != null)
                    {
                        row["Xmm"] = Math.Round(e.Target.X * SheetMillimetersPerFoot, 1);
                        row["Ymm"] = Math.Round(e.Target.Y * SheetMillimetersPerFoot, 1);
                    }
                }

                if (dryRun) trans.RollBack(); else trans.Commit();
            }

            int failed = results.Count(r => !(r["Success"]?.Value<bool>() ?? false));
            return new
            {
                Success = failed == 0,
                DryRun = dryRun,
                Total = placements.Count,
                CreatedCount = created,
                MovedCount = moved,
                SkippedCount = skipped,
                FailedCount = failed,
                Results = results.OrderBy(r => r.Value<int>("Index")).ToList()
            };
        }

        /// <summary>[minX, maxX, minY, maxY] of the sheet's title block(s) in sheet feet; sheet outline when there is none.</summary>
        private static double[] SheetFrame(Document doc, ViewSheet sheet)
        {
            double minX = double.MaxValue, maxX = double.MinValue, minY = double.MaxValue, maxY = double.MinValue;
            bool found = false;
            foreach (Element tb in new FilteredElementCollector(doc, sheet.Id)
                .OfCategory(BuiltInCategory.OST_TitleBlocks).WhereElementIsNotElementType())
            {
                BoundingBoxXYZ b = tb.get_BoundingBox(sheet);
                if (b == null) continue;
                found = true;
                minX = Math.Min(minX, b.Min.X); maxX = Math.Max(maxX, b.Max.X);
                minY = Math.Min(minY, b.Min.Y); maxY = Math.Max(maxY, b.Max.Y);
            }

            if (!found)
            {
                BoundingBoxUV o = sheet.Outline;
                return new[] { o.Min.U, o.Max.U, o.Min.V, o.Max.V };
            }

            return new[] { minX, maxX, minY, maxY };
        }
    }
}
