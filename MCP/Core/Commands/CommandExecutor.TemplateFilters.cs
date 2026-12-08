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
    /// 視圖樣板篩選器圖形覆寫的讀取與同步。
    /// 對應 domain/view-template-filter-override-sync.md。
    /// </summary>
    public partial class CommandExecutor
    {
        // ── 唯讀：讀取指定樣板中篩選器的圖形覆寫 ─────────────────────────────
        private object GetTemplateFilterOverrides(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;

            IdType templateId = parameters["templateId"]?.Value<IdType>() ?? 0;
            View template = ResolveTemplate(doc, templateId);
            if (template == null)
                throw new Exception($"找不到視圖樣板 ID: {templateId}（需為 IsTemplate 的視圖）");

            // 可選的篩選器名稱過濾（省略則回傳全部）
            HashSet<string> nameFilter = ReadStringSet(parameters["filterNames"] as JArray);

            var filters = new List<object>();
            foreach (ElementId fid in template.GetFilters())
            {
                var pfe = doc.GetElement(fid) as ParameterFilterElement;
                if (pfe == null) continue;
                if (nameFilter != null && !nameFilter.Contains(pfe.Name)) continue;

                OverrideGraphicSettings ogs = template.GetFilterOverrides(fid);
                filters.Add(new
                {
                    FilterId = fid.GetIdValue(),
                    FilterName = pfe.Name,
                    Visible = template.GetFilterVisibility(fid),
                    Overrides = SerializeOverrides(ogs)
                });
            }

            return new
            {
                Success = true,
                TemplateId = template.Id.GetIdValue(),
                TemplateName = template.Name,
                FilterCount = filters.Count,
                Filters = filters
            };
        }

        // ── 寫入：把來源樣板篩選器的覆寫複製到多個目標樣板 ────────────────────
        private object CopyTemplateFilterOverrides(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;

            IdType sourceId = parameters["sourceTemplateId"]?.Value<IdType>() ?? 0;
            View source = ResolveTemplate(doc, sourceId);
            if (source == null)
                throw new Exception($"找不到來源視圖樣板 ID: {sourceId}");

            HashSet<string> wanted = ReadStringSet(parameters["filterNames"] as JArray);
            if (wanted == null || wanted.Count == 0)
                throw new Exception("請以 filterNames 指定至少一個要複製的篩選器名稱");

            var targetIdsArr = parameters["targetTemplateIds"] as JArray;
            if (targetIdsArr == null || targetIdsArr.Count == 0)
                throw new Exception("請以 targetTemplateIds 指定至少一個目標樣板");

            bool overwrite = parameters["overwriteExisting"]?.Value<bool>() ?? true;
            bool copyVisibility = parameters["copyVisibility"]?.Value<bool>() ?? true;
            bool dryRun = parameters["dryRun"]?.Value<bool>() ?? false;

            // 蒐集來源篩選器：名稱 -> (filterId, overrides, visible)
            var sourceFilters = new Dictionary<string, (ElementId Fid, OverrideGraphicSettings Ogs, bool Vis)>();
            foreach (ElementId fid in source.GetFilters())
            {
                var pfe = doc.GetElement(fid) as ParameterFilterElement;
                if (pfe == null || !wanted.Contains(pfe.Name)) continue;
                sourceFilters[pfe.Name] = (fid, source.GetFilterOverrides(fid), source.GetFilterVisibility(fid));
            }

            var missingInSource = wanted.Where(n => !sourceFilters.ContainsKey(n)).ToList();

            // 解析目標樣板
            var targets = new List<View>();
            foreach (var t in targetIdsArr)
            {
                IdType tid = t.Value<IdType>();
                if (tid == sourceId) continue; // 來源＝目標，略過
                View tv = ResolveTemplate(doc, tid);
                if (tv != null) targets.Add(tv);
            }

            var results = new List<object>();
            int totalAdded = 0, totalOverwritten = 0, totalSkipped = 0;

            Action apply = () =>
            {
                foreach (View target in targets)
                {
                    var existing = new HashSet<IdType>(target.GetFilters().Select(id => id.GetIdValue()));
                    var applied = new List<string>();
                    var addedNew = new List<string>();
                    var overwritten = new List<string>();
                    var skipped = new List<string>();

                    foreach (var kv in sourceFilters)
                    {
                        string fname = kv.Key;
                        ElementId fid = kv.Value.Fid;
                        bool has = existing.Contains(fid.GetIdValue());

                        if (has && !overwrite)
                        {
                            skipped.Add(fname);
                            totalSkipped++;
                            continue;
                        }

                        if (!dryRun)
                        {
                            if (!has) target.AddFilter(fid);
                            target.SetFilterOverrides(fid, kv.Value.Ogs);
                            if (copyVisibility) target.SetFilterVisibility(fid, kv.Value.Vis);
                        }

                        applied.Add(fname);
                        if (has) { overwritten.Add(fname); totalOverwritten++; }
                        else { addedNew.Add(fname); totalAdded++; }
                    }

                    results.Add(new
                    {
                        TargetTemplateId = target.Id.GetIdValue(),
                        TargetTemplate = target.Name,
                        Applied = applied,
                        AddedNew = addedNew,
                        Overwritten = overwritten,
                        Skipped = skipped
                    });
                }
            };

            if (dryRun)
            {
                apply();
            }
            else
            {
                using (Transaction trans = new Transaction(doc, "複製視圖樣板篩選器覆寫"))
                {
                    trans.Start();
                    apply();
                    trans.Commit();
                }
            }

            return new
            {
                Success = true,
                DryRun = dryRun,
                SourceTemplateId = source.Id.GetIdValue(),
                SourceTemplate = source.Name,
                FiltersRequested = wanted.Count,
                MissingInSource = missingInSource,
                Results = results,
                Summary = $"{sourceFilters.Count} 個篩選器複製到 {targets.Count} 個目標樣板，" +
                          $"新增 {totalAdded} 處、覆寫 {totalOverwritten} 處、跳過 {totalSkipped} 處" +
                          (dryRun ? "（dry-run，未實際寫入）" : "") + "。"
            };
        }

        // ── 輔助 ─────────────────────────────────────────────────────────────

        /// <summary>解析視圖樣板：接受樣板本身的 ElementId。</summary>
        private View ResolveTemplate(Document doc, IdType id)
        {
            if (id == 0) return null;
            var view = doc.GetElement(id.ToElementId()) as View;
            if (view == null || !view.IsTemplate) return null;
            return view;
        }

        private static HashSet<string> ReadStringSet(JArray arr)
        {
            if (arr == null || arr.Count == 0) return null;
            var set = new HashSet<string>();
            foreach (var t in arr)
            {
                string s = t?.Value<string>();
                if (!string.IsNullOrWhiteSpace(s)) set.Add(s);
            }
            return set.Count == 0 ? null : set;
        }

        private object SerializeColor(Color c)
        {
            if (c == null || !c.IsValid) return null;
            return new { R = (int)c.Red, G = (int)c.Green, B = (int)c.Blue };
        }

        private object SerializeOverrides(OverrideGraphicSettings o)
        {
            if (o == null) return null;
            return new
            {
                Halftone = o.Halftone,
                SurfaceTransparency = o.Transparency,
                Projection = new
                {
                    LineColor = SerializeColor(o.ProjectionLineColor),
                    LineWeight = o.ProjectionLineWeight,
                    LinePatternId = o.ProjectionLinePatternId.GetIdValue(),
                    ForegroundPatternId = o.SurfaceForegroundPatternId.GetIdValue(),
                    ForegroundPatternColor = SerializeColor(o.SurfaceForegroundPatternColor),
                    BackgroundPatternId = o.SurfaceBackgroundPatternId.GetIdValue(),
                    BackgroundPatternColor = SerializeColor(o.SurfaceBackgroundPatternColor)
                },
                Cut = new
                {
                    LineColor = SerializeColor(o.CutLineColor),
                    LineWeight = o.CutLineWeight,
                    LinePatternId = o.CutLinePatternId.GetIdValue(),
                    ForegroundPatternId = o.CutForegroundPatternId.GetIdValue(),
                    ForegroundPatternColor = SerializeColor(o.CutForegroundPatternColor),
                    BackgroundPatternId = o.CutBackgroundPatternId.GetIdValue(),
                    BackgroundPatternColor = SerializeColor(o.CutBackgroundPatternColor)
                }
            };
        }
    }
}
