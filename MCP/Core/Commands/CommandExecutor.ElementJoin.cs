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
        /// <summary>
        /// join_element_geometry：以來源類別為中心，與「實體真的相交」的 target 類別元素做幾何接合
        /// （JoinGeometryUtils.JoinGeometry）。和 unjoin_element_joins 方向相反，但只接合實體重疊者
        /// （ElementIntersectsElementFilter），不會把只是靠近的元素硬接起來。
        /// sourceCuts=true（預設）時確保來源元素切割目標元素（例如柱切牆）。
        /// dryRun=true（預設）只列出會接合的配對，不開 Transaction。
        /// </summary>
        private object JoinElementGeometry(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;

            var sourceNames = new List<string>();
            if (parameters["sourceCategories"] is JArray sourceCatsArray)
                sourceNames.AddRange(sourceCatsArray.Select(t => t.Value<string>()).Where(n => !string.IsNullOrEmpty(n)));
            string singleSource = parameters["sourceCategory"]?.Value<string>();
            if (!string.IsNullOrEmpty(singleSource) && !sourceNames.Contains(singleSource))
                sourceNames.Add(singleSource);
            if (sourceNames.Count == 0)
                throw new Exception("必須提供 sourceCategory 或 sourceCategories 參數（例如 StructuralColumns、Walls、Floors）");

            var sourceCats = new List<BuiltInCategory>();
            foreach (string name in sourceNames)
            {
                if (!Enum.TryParse($"OST_{name}", out BuiltInCategory cat))
                    throw new Exception($"無法解析 sourceCategory: {name}");
                sourceCats.Add(cat);
            }

            var targetNames = new List<string>();
            if (parameters["targetCategories"] is JArray targetArray && targetArray.Count > 0)
                targetNames.AddRange(targetArray.Select(t => t.Value<string>()).Where(n => !string.IsNullOrEmpty(n)));
            else
                targetNames.AddRange(new[] { "Walls", "Floors", "StructuralFraming" });

            var targetCats = new List<BuiltInCategory>();
            foreach (string name in targetNames)
            {
                if (!Enum.TryParse($"OST_{name}", out BuiltInCategory cat))
                    throw new Exception($"無法解析 targetCategory: {name}");
                targetCats.Add(cat);
            }

            bool dryRun = parameters["dryRun"]?.Value<bool>() ?? true;
            bool sourceCuts = parameters["sourceCuts"]?.Value<bool>() ?? true;

            var sourceIds = new List<ElementId>();
            if (parameters["elementIds"] is JArray idArray && idArray.Count > 0)
            {
                sourceIds.AddRange(idArray.Select(t => new ElementId(t.Value<IdType>())));
            }
            else
            {
                IdType? viewId = parameters["viewId"]?.Value<IdType>();
                foreach (BuiltInCategory cat in sourceCats)
                {
                    var collector = viewId.HasValue
                        ? new FilteredElementCollector(doc, new ElementId(viewId.Value))
                        : new FilteredElementCollector(doc);
                    sourceIds.AddRange(collector.OfCategory(cat).WhereElementIsNotElementType().ToElementIds());
                }
            }

            var targetCatFilter = new ElementMulticategoryFilter(targetCats);
            var seen = new HashSet<string>();
            var candidates = new List<Tuple<Element, Element>>();
            int alreadyJoined = 0;

            foreach (ElementId sid in sourceIds)
            {
                Element source = doc.GetElement(sid);
                if (source == null) continue;

                var neighbors = new FilteredElementCollector(doc)
                    .WherePasses(targetCatFilter)
                    .WhereElementIsNotElementType()
                    .WherePasses(new ElementIntersectsElementFilter(source))
                    .ToElements();

                foreach (Element target in neighbors)
                {
                    if (target.Id == source.Id) continue;
                    string key = PairKey(source.Id, target.Id);
                    if (!seen.Add(key)) continue;

                    if (JoinGeometryUtils.AreElementsJoined(doc, source, target))
                    {
                        alreadyJoined++;
                        continue;
                    }
                    candidates.Add(Tuple.Create(source, target));
                }
            }

            var pairs = candidates.Select(c => new
            {
                SourceId = c.Item1.Id.GetIdValue(),
                SourceCategory = c.Item1.Category?.Name,
                TargetId = c.Item2.Id.GetIdValue(),
                TargetCategory = c.Item2.Category?.Name
            }).ToList();

            if (dryRun)
            {
                return new
                {
                    Success = true,
                    DryRun = true,
                    SourceCount = sourceIds.Count,
                    PlannedJoins = candidates.Count,
                    AlreadyJoined = alreadyJoined,
                    Pairs = pairs,
                    Message = $"[dryRun] 會接合 {candidates.Count} 對實體重疊的元素（已接合 {alreadyJoined} 對略過）。確認後以 dryRun=false 執行。"
                };
            }

            int joined = 0, switched = 0;
            var failures = new List<object>();

            using (Transaction trans = TransactionHelper.Begin(doc, "Join Element Geometry"))
            {
                trans.Start();
                foreach (var c in candidates)
                {
                    try
                    {
                        JoinGeometryUtils.JoinGeometry(doc, c.Item1, c.Item2);
                        joined++;
                        if (sourceCuts && !JoinGeometryUtils.IsCuttingElementInJoin(doc, c.Item1, c.Item2))
                        {
                            JoinGeometryUtils.SwitchJoinOrder(doc, c.Item1, c.Item2);
                            switched++;
                        }
                    }
                    catch (Exception ex)
                    {
                        failures.Add(new
                        {
                            SourceId = c.Item1.Id.GetIdValue(),
                            TargetId = c.Item2.Id.GetIdValue(),
                            Error = ex.Message
                        });
                    }
                }
                trans.Commit();
            }

            return new
            {
                Success = true,
                DryRun = false,
                SourceCount = sourceIds.Count,
                JoinedCount = joined,
                SwitchedOrder = switched,
                AlreadyJoined = alreadyJoined,
                FailedCount = failures.Count,
                Failures = failures,
                Message = $"已接合 {joined} 對元素（其中 {switched} 對調整為來源切割目標；已接合 {alreadyJoined} 對略過；失敗 {failures.Count} 對）"
            };
        }
    }
}
