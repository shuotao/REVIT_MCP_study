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
    /// RFA 族群編輯工具第十五批：剪下幾何（Cut Geometry）。
    ///
    /// 以 API 建立的空心形體不會自動剪任何東西（domain 5.1 實測）：
    /// 牆／天花板／樓板式樣板裡的主體不會被剪開，同族群內的實心也不會。
    /// rfa_cut_geometry 以 SolidSolidCutUtils 建立「剪下」關係，等同 Revit 的「修改 → 剪下幾何」：
    /// - 對樣板主體：2026-11-30 Revit 2027 實測，空心 → 樣板主體牆被 API 拒絕（CutNotAppropriateForElements），
    ///   需由使用者在族群編輯器手動「剪下幾何」（先點主體、再點空心）；本工具仍會嘗試並回報原因。
    /// - 對實心形體：建立剪下後，實心體積應扣除空心交集（尚未實機驗證）。
    /// 回傳每個目標剪下前後的實體體積，用來確認剪下確實發生。
    /// </summary>
    public partial class CommandExecutor
    {
        #region rfa_cut_geometry

        // 集合初始設定式（逐一 Add），不用 BuiltInCategory[] 陣列常值：理由見 RoomCeilingRedraw.cs 的 RrExcludedBip 註解。
        private static readonly List<BuiltInCategory> RfaHostCategories = new List<BuiltInCategory>
        {
            BuiltInCategory.OST_Walls,
            BuiltInCategory.OST_Ceilings,
            BuiltInCategory.OST_Floors,
            BuiltInCategory.OST_Roofs,
        };

        /// <summary>元素所有實體的體積總和（mm³）；讀不到時回傳 null</summary>
        private static double? RfaSolidVolumeMm3(Element e)
        {
            try
            {
                var opt = new Options { ComputeReferences = false, DetailLevel = ViewDetailLevel.Fine };
                GeometryElement ge = e.get_Geometry(opt);
                if (ge == null) return null;
                double ft3 = 0;
                bool any = false;
                foreach (Solid s in RfaEnumerateSolids(ge))
                {
                    if (s.Volume > 0) { ft3 += s.Volume; any = true; }
                }
                if (!any) return 0;
                return Math.Round(UnitUtils.ConvertFromInternalUnits(ft3, UnitTypeId.CubicMillimeters), 0);
            }
            catch { return null; }
        }

        private static IEnumerable<Solid> RfaEnumerateSolids(GeometryElement ge)
        {
            foreach (GeometryObject o in ge)
            {
                if (o is Solid s) yield return s;
                else if (o is GeometryInstance gi)
                {
                    GeometryElement inner = gi.GetInstanceGeometry();
                    if (inner == null) continue;
                    foreach (Solid si in RfaEnumerateSolids(inner)) yield return si;
                }
            }
        }

        private object RfaCutGeometry(JObject parameters)
        {
            Document doc = GetActiveFamilyDocument();

            var cuttingTok = parameters["cuttingIds"] as JArray;
            if (cuttingTok == null || cuttingTok.Count == 0)
                throw new Exception("cuttingIds 必填：要拿來剪的空心形體 id（見 rfa_get_document_info 的 forms，isSolid: false）");
            bool remove = parameters["remove"]?.Value<bool>() ?? false;

            var cutters = new List<Element>();
            foreach (JToken t in cuttingTok)
            {
                IdType idv = (IdType)t.Value<long>();
                Element e = doc.GetElement(idv.ToElementId())
                            ?? throw new Exception($"cuttingIds：找不到元素 {idv}");
                cutters.Add(e);
            }

            // 目標：未指定時取樣板主體（牆／天花板／樓板／屋頂）
            var targets = new List<Element>();
            bool autoHost = false;
            if (parameters["targetIds"] is JArray targetTok && targetTok.Count > 0)
            {
                foreach (JToken t in targetTok)
                {
                    IdType idv = (IdType)t.Value<long>();
                    Element e = doc.GetElement(idv.ToElementId())
                                ?? throw new Exception($"targetIds：找不到元素 {idv}");
                    targets.Add(e);
                }
            }
            else
            {
                autoHost = true;
                foreach (BuiltInCategory bic in RfaHostCategories)
                {
                    targets.AddRange(new FilteredElementCollector(doc).OfCategory(bic).WhereElementIsNotElementType().ToElements());
                }
                if (targets.Count == 0)
                    throw new Exception("沒有指定 targetIds，且族群檔中找不到樣板主體（牆／天花板／樓板／屋頂）。非主體式樣板請以 targetIds 指定要剪的實心形體。");
            }

            var before = targets.ToDictionary(e => e.Id.GetIdValue(), e => RfaSolidVolumeMm3(e));
            var pairs = new List<object>();
            var errors = new List<object>();
            var warnings = new List<string>();

            using (var t = new Transaction(doc, remove ? "MCP: rfa_cut_geometry（取消剪下）" : "MCP: rfa_cut_geometry"))
            {
                t.Start();
                foreach (Element c in cutters)
                {
                    foreach (Element target in targets)
                    {
                        if (c.Id == target.Id) continue;
                        string pair = $"{c.Id.GetIdValue()} → {target.Id.GetIdValue()}";
                        try
                        {
                            bool exists = SolidSolidCutUtils.CutExistsBetweenElements(target, c, out bool firstCutsSecond);
                            if (remove)
                            {
                                if (!exists) { warnings.Add($"{pair}：原本就沒有剪下關係"); continue; }
                                SolidSolidCutUtils.RemoveCutBetweenSolids(doc, target, c);
                                pairs.Add(new { cuttingId = c.Id.GetIdValue(), targetId = target.Id.GetIdValue(), action = "removed" });
                                continue;
                            }
                            if (exists)
                            {
                                pairs.Add(new { cuttingId = c.Id.GetIdValue(), targetId = target.Id.GetIdValue(), action = "alreadyCut" });
                                continue;
                            }
                            if (!SolidSolidCutUtils.CanElementCutElement(c, target, out CutFailureReason reason))
                            {
                                errors.Add(new { cuttingId = c.Id.GetIdValue(), targetId = target.Id.GetIdValue(), reason = reason.ToString() });
                                continue;
                            }
                            SolidSolidCutUtils.AddCutBetweenSolids(doc, target, c);
                            pairs.Add(new { cuttingId = c.Id.GetIdValue(), targetId = target.Id.GetIdValue(), action = "added" });
                        }
                        catch (Exception ex)
                        {
                            errors.Add(new { cuttingId = c.Id.GetIdValue(), targetId = target.Id.GetIdValue(), reason = ex.Message });
                        }
                    }
                }

                if (pairs.Count == 0)
                {
                    t.RollBack();
                    return new
                    {
                        executed = false,
                        remove,
                        autoHostTargets = autoHost,
                        pairs,
                        errors,
                        warnings,
                        note = errors.Count > 0 && autoHost
                            ? "沒有建立任何剪下關係，交易已復原。Revit API 不接受空心剪樣板主體（實測 CutNotAppropriateForElements）：請在族群編輯器手動「修改 → 剪下幾何」，先點主體、再點空心，之後以 get_element_geometry（solid）確認主體體積減少。"
                            : "沒有建立或移除任何剪下關係，交易已復原。",
                    };
                }

                TransactionStatus st = t.Commit();
                if (st != TransactionStatus.Committed)
                    throw new Exception($"rfa_cut_geometry 交易未成功提交（狀態：{st}），所有變更已復原");
            }

            var volumes = targets.Select(e =>
            {
                IdType id = e.Id.GetIdValue();
                double? b = before[id];
                double? a = RfaSolidVolumeMm3(e);
                return new
                {
                    targetId = id,
                    category = e.Category?.Name,
                    name = e.Name,
                    volumeBeforeMm3 = b,
                    volumeAfterMm3 = a,
                    deltaMm3 = (a.HasValue && b.HasValue) ? (double?)(a.Value - b.Value) : null,
                };
            }).ToList();

            if (!remove && volumes.Any(v => v.deltaMm3.HasValue && Math.Abs(v.deltaMm3.Value) < 1))
                warnings.Add("有目標建立了剪下關係但體積沒有變化：空心可能沒有和它相交，請以 boundingBoxMm 核對位置。");

            return new
            {
                executed = true,
                remove,
                autoHostTargets = autoHost,
                pairs,
                volumes,
                errors,
                warnings,
            };
        }

        #endregion
    }
}
