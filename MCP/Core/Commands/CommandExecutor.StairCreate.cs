using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Newtonsoft.Json.Linq;

namespace RevitMCP.Core
{
    public partial class CommandExecutor
    {
        /// <summary>
        /// Collects warning texts and deletes them so no dialog blocks the MCP call.
        /// Errors are left in place, so Revit rolls the transaction back.
        /// </summary>
        private sealed class StairCreateFailureCollector : IFailuresPreprocessor
        {
            public readonly List<string> Warnings = new List<string>();

            public FailureProcessingResult PreprocessFailures(FailuresAccessor a)
            {
                foreach (FailureMessageAccessor f in a.GetFailureMessages())
                {
                    if (f.GetSeverity() == FailureSeverity.Warning)
                    {
                        Warnings.Add(f.GetDescriptionText());
                        a.DeleteWarning(f);
                    }
                }
                return FailureProcessingResult.Continue;
            }
        }

        /// <summary>
        /// create_stair: native Revit stair (Stairs by component) with one straight run.
        /// Inputs in mm / degrees. The top level is set to None and the height is riserCount x riserHeight.
        /// </summary>
        private object CreateStair(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            if (doc.IsFamilyDocument)
                throw new Exception("作用中文件是族群檔；原生樓梯只能建在專案 (.rvt) 中，請先切換到專案。");

            int riserCount = parameters["riserCount"]?.Value<int>() ?? 0;
            double riserHeightMm = parameters["riserHeight"]?.Value<double>() ?? 0;
            double treadDepthMm = parameters["treadDepth"]?.Value<double>() ?? 0;
            double widthMm = parameters["width"]?.Value<double>() ?? 1200;
            double startX = parameters["startX"]?.Value<double>() ?? 0;
            double startY = parameters["startY"]?.Value<double>() ?? 0;
            double angleDeg = parameters["angleDeg"]?.Value<double>() ?? 0;
            double baseOffsetMm = parameters["baseOffset"]?.Value<double>() ?? 0;
            bool endsWithRiser = parameters["endsWithRiser"]?.Value<bool>() ?? true;
            string levelName = parameters["levelName"]?.Value<string>();
            string typeName = parameters["stairType"]?.Value<string>();
            string justText = (parameters["justification"]?.Value<string>() ?? "center").ToLowerInvariant();

            if (riserCount < 1) throw new Exception("riserCount 必須 ≥ 1");
            if (riserHeightMm <= 0) throw new Exception("riserHeight 必須 > 0 (mm)");
            if (treadDepthMm <= 0) throw new Exception("treadDepth 必須 > 0 (mm)");
            if (widthMm <= 0) throw new Exception("width 必須 > 0 (mm)");

            // ---- base level ----
            List<Level> levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>()
                .OrderBy(l => l.Elevation).ToList();
            Level baseLevel;
            if (!string.IsNullOrWhiteSpace(levelName))
            {
                baseLevel = levels.FirstOrDefault(l => l.Name == levelName);
                if (baseLevel == null)
                    throw new Exception($"找不到樓層「{levelName}」。可用：{string.Join(", ", levels.Select(l => l.Name))}");
            }
            else
            {
                baseLevel = _uiApp.ActiveUIDocument.ActiveView?.GenLevel;
                if (baseLevel == null)
                    throw new Exception($"作用中視圖沒有關聯樓層，請指定 levelName。可用：{string.Join(", ", levels.Select(l => l.Name))}");
            }

            // StairsEditScope.Start needs a top level; any level above the base works, it is set to None afterwards.
            Level topLevel = levels.FirstOrDefault(l => l.Elevation > baseLevel.Elevation + 1e-6);
            if (topLevel == null)
                throw new Exception($"樓層「{baseLevel.Name}」上方沒有其他樓層；StairsEditScope 需要一個上方樓層作為起始頂部（建立後會改為「無」）。");

            // ---- stair type ----
            List<StairsType> stairTypes = new FilteredElementCollector(doc).OfClass(typeof(StairsType))
                .Cast<StairsType>().OrderBy(t => t.Name).ToList();
            if (stairTypes.Count == 0) throw new Exception("專案中沒有任何樓梯類型 (StairsType)。");
            StairsType stairType;
            if (!string.IsNullOrWhiteSpace(typeName))
            {
                stairType = stairTypes.FirstOrDefault(t => t.Name == typeName);
                if (stairType == null)
                    throw new Exception($"找不到樓梯類型「{typeName}」。可用：{string.Join(", ", stairTypes.Select(t => t.Name))}");
            }
            else
            {
                string[] solidHints = { "Cast-In-Place", "Monolithic", "現場澆置", "現澆", "整體" };
                stairType = stairTypes.FirstOrDefault(t => solidHints.Any(h => t.Name.IndexOf(h, StringComparison.OrdinalIgnoreCase) >= 0))
                            ?? stairTypes[0];
            }

            StairsRunJustification just =
                justText == "left" ? StairsRunJustification.Left :
                justText == "right" ? StairsRunJustification.Right :
                StairsRunJustification.Center;

            double ft = 1.0 / 304.8;
            double heightFt = riserCount * riserHeightMm * ft;
            int treadCount = endsWithRiser ? riserCount - 1 : riserCount;
            double runLengthFt = Math.Max(treadCount, 1) * treadDepthMm * ft;
            double a = angleDeg * Math.PI / 180.0;
            XYZ dir = new XYZ(Math.Cos(a), Math.Sin(a), 0);
            double z = baseLevel.Elevation + baseOffsetMm * ft;
            XYZ p0 = new XYZ(startX * ft, startY * ft, z);
            XYZ p1 = p0 + dir * runLengthFt;

            var collector = new StairCreateFailureCollector();
            var notes = new List<string>();
            ElementId stairsId;
            ElementId runId;

            using (StairsEditScope scope = new StairsEditScope(doc, "MCP 建立樓梯"))
            {
                stairsId = scope.Start(baseLevel.Id, topLevel.Id);
                using (Transaction t = new Transaction(doc, "MCP 樓梯梯段"))
                {
                    t.Start();
                    var opts = t.GetFailureHandlingOptions();
                    opts.SetFailuresPreprocessor(collector);
                    t.SetFailureHandlingOptions(opts);

                    Stairs stairs = (Stairs)doc.GetElement(stairsId);
                    if (stairs.GetTypeId() != stairType.Id) stairs.ChangeTypeId(stairType.Id);

                    Parameter pBaseOff = stairs.get_Parameter(BuiltInParameter.STAIRS_BASE_OFFSET);
                    if (pBaseOff != null && !pBaseOff.IsReadOnly) pBaseOff.Set(baseOffsetMm * ft);

                    Parameter pTop = stairs.get_Parameter(BuiltInParameter.STAIRS_TOP_LEVEL_PARAM);
                    if (pTop != null && !pTop.IsReadOnly) pTop.Set(ElementId.InvalidElementId);
                    else notes.Add("無法把頂部樓層設為「無」");

                    try { stairs.Height = heightFt; }
                    catch (Exception ex) { notes.Add("設定樓梯高度失敗：" + ex.Message); }
                    try { stairs.DesiredRisersNumber = riserCount; }
                    catch (Exception ex) { notes.Add("設定所需級數失敗：" + ex.Message); }
                    try { stairs.ActualTreadDepth = treadDepthMm * ft; }
                    catch (Exception ex) { notes.Add("設定踏深失敗（可能小於類型最小踏深）：" + ex.Message); }

                    StairsRun run = StairsRun.CreateStraightRun(doc, stairsId, Line.CreateBound(p0, p1), just);
                    runId = run.Id;
                    try { run.ActualRunWidth = widthMm * ft; }
                    catch (Exception ex) { notes.Add("設定梯段寬度失敗：" + ex.Message); }
                    try { if (run.EndsWithRiser != endsWithRiser) run.EndsWithRiser = endsWithRiser; }
                    catch (Exception ex) { notes.Add("設定 EndsWithRiser 失敗：" + ex.Message); }

                    t.Commit();
                }
                scope.Commit(collector);
            }

            // ---- read back ----
            Stairs created = doc.GetElement(stairsId) as Stairs;
            if (created == null)
                throw new Exception("樓梯未建立（Revit 回滾了編輯）。警告：" + string.Join(" | ", collector.Warnings));
            StairsRun createdRun = doc.GetElement(runId) as StairsRun;
            BoundingBoxXYZ bb = created.get_BoundingBox(null);
            Func<double, double> mm = v => Math.Round(v * 304.8, 2);

            return new
            {
                StairId = created.Id.GetIdValue(),
                RunId = createdRun?.Id.GetIdValue(),
                StairType = doc.GetElement(created.GetTypeId())?.Name,
                AvailableStairTypes = stairTypes.Select(st => st.Name).ToList(),
                BaseLevel = baseLevel.Name,
                TopLevel = doc.GetElement(created.get_Parameter(BuiltInParameter.STAIRS_TOP_LEVEL_PARAM)?.AsElementId() ?? ElementId.InvalidElementId)?.Name ?? "None",
                HeightMm = mm(created.Height),
                DesiredRisers = created.DesiredRisersNumber,
                ActualRisers = created.ActualRisersNumber,
                ActualTreads = created.ActualTreadsNumber,
                ActualRiserHeightMm = mm(created.ActualRiserHeight),
                ActualTreadDepthMm = mm(created.ActualTreadDepth),
                RunWidthMm = createdRun != null ? mm(createdRun.ActualRunWidth) : (double?)null,
                RunEndsWithRiser = createdRun?.EndsWithRiser,
                RunStartMm = new[] { startX, startY, mm(z) },
                RunEndMm = new[] { mm(p1.X), mm(p1.Y), mm(p1.Z) },
                BoundingBoxMm = bb == null ? null : new
                {
                    min = new[] { mm(bb.Min.X), mm(bb.Min.Y), mm(bb.Min.Z) },
                    max = new[] { mm(bb.Max.X), mm(bb.Max.Y), mm(bb.Max.Z) }
                },
                Notes = notes,
                RevitWarnings = collector.Warnings
            };
        }
    }
}
