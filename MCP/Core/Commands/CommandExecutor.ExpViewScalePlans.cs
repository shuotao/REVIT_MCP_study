using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitMCP.Core.MaterialViewParam;

#if REVIT2025_OR_GREATER
using IdType = System.Int64;
#else
using IdType = System.Int32;
#endif

namespace RevitMCP.Core
{
    /// <summary>
    /// (實驗性，wave T-C2，#174) create_plans_by_level 與 batch_set_view_scale。
    /// 方法：domain/plan-and-room-elevation-view-creation.md §2、domain/view-sheet-naming-and-scale-management.md §2、
    /// domain/floor-level-ordering.md（樓層分組與排序）。未經本專案 Revit 實機驗證。
    /// </summary>
    public partial class CommandExecutor
    {
        // ───────────────────────── 共用：比例 ─────────────────────────

        private static int TC2ParseScaleToken(JToken token)
        {
            string raw = token.Type == JTokenType.Integer || token.Type == JTokenType.Float ? token.ToString() : token.Value<string>();
            if (!ScaleParser.TryParse(raw, out int scale, out string err)) throw new Exception(err);
            return scale;
        }

        /// <summary>樣板是否控制比例：GetTemplateParameterIds() 扣掉 GetNonControlledTemplateParameterIds() 後含比例參數。</summary>
        private static bool TC2TemplateControlsScale(View template)
        {
            if (template == null) return false;
            var nonControlled = new HashSet<ElementId>(template.GetNonControlledTemplateParameterIds());
            var scaleIds = new List<ElementId>
            {
                new ElementId(BuiltInParameter.VIEW_SCALE_PULLDOWN_METRIC),
                new ElementId(BuiltInParameter.VIEW_SCALE_PULLDOWN_IMPERIAL),
                new ElementId(BuiltInParameter.VIEW_SCALE),
            };
            return template.GetTemplateParameterIds().Any(id => !nonControlled.Contains(id) && scaleIds.Contains(id));
        }

        private static Parameter TC2ScaleParam(View v)
        {
            return v.get_Parameter(BuiltInParameter.VIEW_SCALE_PULLDOWN_METRIC)
                ?? v.get_Parameter(BuiltInParameter.VIEW_SCALE_PULLDOWN_IMPERIAL)
                ?? v.get_Parameter(BuiltInParameter.VIEW_SCALE);
        }

        // ───────────────────────── batch_set_view_scale ─────────────────────────

        private object ExpBatchSetViewScale(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            bool dryRun = parameters["dryRun"]?.Value<bool?>() ?? true;
            JToken scaleTok = parameters["scale"];
            bool setMode = scaleTok != null && scaleTok.Type != JTokenType.Null && scaleTok.ToString().Trim().Length > 0;
            int target = setMode ? TC2ParseScaleToken(scaleTok) : 0; // 超出範圍在開交易前就擋下

            var viewIds = (parameters["viewIds"] as JArray)?.Select(t => t.Value<long>()).ToList() ?? new List<long>();
            var sheetIds = (parameters["sheetIds"] as JArray)?.Select(t => t.Value<long>()).ToList() ?? new List<long>();
            if (viewIds.Count == 0 && sheetIds.Count == 0)
                throw new Exception("請提供 viewIds 或 sheetIds（至少一個）。本工具不預設掃整個專案。");

            var notes = new List<object>();
            var views = new Dictionary<long, View>(); // 以視圖 Id 為鍵去重
            foreach (long id in viewIds)
            {
                Element e = doc.GetElement(new ElementId((IdType)id));
                if (e is ViewSheet) notes.Add(new { Id = id, Reason = "這是圖紙；圖紙本身沒有比例，請改放在 sheetIds" });
                else if (e is View v) views[id] = v;
                else notes.Add(new { Id = id, Reason = "找不到視圖" });
            }
            foreach (long id in sheetIds)
            {
                if (doc.GetElement(new ElementId((IdType)id)) is ViewSheet sheet)
                {
                    foreach (ElementId vid in sheet.GetAllPlacedViews())
                        if (doc.GetElement(vid) is View v) views[vid.GetIdValue()] = v;
                }
                else notes.Add(new { Id = id, Reason = "找不到圖紙" });
            }

            var blockedList = new List<Tuple<long, string, string>>();
            var toChange = new List<View>();
            var already = new List<object>();
            var changeRows = new List<object>();
            var inventory = new Dictionary<string, List<View>>();

            foreach (View v in views.Values.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
            {
                long vid = v.Id.GetIdValue();
                string reason = null;
                Parameter p = null;
                int? current = null;
                if (v.IsTemplate) reason = "這是視圖樣板，本工具不改樣板";
                else if (v.ViewType == ViewType.ProjectBrowser || v.ViewType == ViewType.SystemBrowser || v.ViewType == ViewType.Internal || v.ViewType == ViewType.Undefined || v is ViewSchedule)
                    reason = "此視圖類型沒有比例";
                else
                {
                    p = TC2ScaleParam(v);
                    if (p == null) reason = "此視圖類型沒有比例";
                    else
                    {
                        try { current = v.Scale; } catch { current = null; }
                        View tpl = v.ViewTemplateId != ElementId.InvalidElementId ? doc.GetElement(v.ViewTemplateId) as View : null;
                        if (tpl != null && TC2TemplateControlsScale(tpl)) reason = $"比例由視圖樣板控制（{tpl.Name}）";
                        else if (p.IsReadOnly) reason = tpl != null ? $"比例由視圖樣板控制（{tpl.Name}）" : "比例唯讀（例如從屬視圖）";
                    }
                }

                string bucket = current.HasValue ? $"1:{current.Value}" : "無比例";
                if (!inventory.TryGetValue(bucket, out var list)) inventory[bucket] = list = new List<View>();
                list.Add(v);

                if (!setMode) continue;
                if (reason != null) { blockedList.Add(Tuple.Create(vid, v.Name, reason)); continue; }
                if (current.HasValue && current.Value == target) { already.Add(new { ViewId = vid, ViewName = v.Name, Scale = target }); continue; }
                toChange.Add(v);
                changeRows.Add(new { ViewId = vid, ViewName = v.Name, OldScale = current.HasValue ? $"1:{current.Value}" : "(讀不到)", NewScale = $"1:{target}" });
            }

            var inventoryOut = inventory
                .OrderBy(k => k.Key == "無比例" ? int.MaxValue : int.Parse(k.Key.Substring(2)))
                .Select(k => new { Scale = k.Key, Count = k.Value.Count, Samples = k.Value.Take(5).Select(x => x.Name).ToList() }).ToList();
            int scaledBuckets = inventory.Keys.Count(k => k != "無比例");

            if (!setMode)
            {
                return new
                {
                    Success = true,
                    Mode = "inventory",
                    ReadOnly = true,
                    ViewCount = views.Count,
                    Inventory = inventoryOut,
                    Notes = notes,
                    Hint = scaledBuckets > 1 ? "這批視圖有超過一種比例；出圖前通常應統一。" : null,
                    Message = "盤點模式（未給 scale）：未開交易、未修改模型。"
                };
            }

            var blocked = blockedList.Select(b => new { ViewId = b.Item1, ViewName = b.Item2, Reason = b.Item3 }).ToList();
            var blockedSummary = blockedList.GroupBy(b => b.Item3).Select(g => new { Reason = g.Key, Count = g.Count() }).ToList();
            if (toChange.Count == 0 || dryRun)
            {
                return new
                {
                    Success = true,
                    Mode = "set",
                    DryRun = dryRun,
                    TargetScale = $"1:{target}",
                    WillChange = changeRows,
                    AlreadyTarget = already,
                    Blocked = blocked,
                    BlockedSummary = blockedSummary,
                    Notes = notes,
                    Message = toChange.Count == 0
                        ? "沒有需要變更的視圖（全部已是目標比例或被阻擋），未開交易。"
                        : $"dryRun：{toChange.Count} 個視圖將改為 1:{target}，未修改模型。確認後以 dryRun=false 寫入（單一交易，全有全無）。"
                };
            }

            using (Transaction trans = TransactionHelper.Begin(doc, "批次設定視圖比例"))
            {
                trans.Start();
                try
                {
                    foreach (View v in toChange) v.Scale = target;
                }
                catch (Exception ex)
                {
                    if (trans.HasStarted() && !trans.HasEnded()) trans.RollBack();
                    return new { Success = false, RolledBack = true, Error = ex.Message, Message = "寫入失敗，整批已回復，沒有任何視圖比例被修改。" };
                }
                TransactionStatus st = trans.Commit();
                if (st != TransactionStatus.Committed)
                    return new { Success = false, RolledBack = true, TransactionStatus = st.ToString(), Message = $"交易未提交（狀態 {st}），沒有任何視圖比例被修改。" };
            }

            // 有視圖被改比例的圖紙號碼（去重排序）
            var changedIds = new HashSet<ElementId>(toChange.Select(v => v.Id));
            var affectedSheets = new FilteredElementCollector(doc).OfClass(typeof(Viewport)).Cast<Viewport>()
                .Where(vp => changedIds.Contains(vp.ViewId))
                .Select(vp => (doc.GetElement(vp.SheetId) as ViewSheet)?.SheetNumber)
                .Where(n => !string.IsNullOrEmpty(n)).Distinct().OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();

            return new
            {
                Success = true,
                Mode = "set",
                DryRun = false,
                Committed = true,
                TargetScale = $"1:{target}",
                Changed = toChange.Select(v => new { ViewId = (long)v.Id.GetIdValue(), ViewName = v.Name, ScaleAfter = $"1:{v.Scale}" }).ToList(),
                AlreadyTarget = already,
                Blocked = blocked,
                BlockedSummary = blockedSummary,
                AffectedSheetNumbers = affectedSheets,
                Notes = notes,
                Message = $"已將 {toChange.Count} 個視圖改為 1:{target}（ScaleAfter 為提交後回讀）。受影響圖紙的視埠標題類型可能需要重新同步（見 domain/viewport-type-scale-sync.md）。"
            };
        }

        // ───────────────────────── create_plans_by_level ─────────────────────────

        private sealed class TC2PlanRow
        {
            public Level Level;
            public FloorKey Key;
            public string PlannedName;
            public string FinalName;
            public string Status; // Create / AlreadyExists / Failed / Created
            public string Note;
            public string TitleOnSheet;
            public ViewPlan Existing;
            public ViewPlan Created;
            public List<TC2DependentRow> Dependents = new List<TC2DependentRow>();
        }

        private sealed class TC2DependentRow
        {
            public Element ScopeBox;
            public string FinalName;
            public string Status;
            public string Note;
            public ElementId CreatedId;
        }

        private object ExpCreatePlansByLevel(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            bool dryRun = parameters["dryRun"]?.Value<bool?>() ?? true;
            bool atomic = parameters["atomic"]?.Value<bool?>() ?? false;
            string planType = (parameters["planType"]?.Value<string>() ?? "floor").Trim().ToLowerInvariant();

            ViewFamily family;
            ViewType viewType;
            switch (planType)
            {
                case "floor": family = ViewFamily.FloorPlan; viewType = ViewType.FloorPlan; break;
                case "ceiling": family = ViewFamily.CeilingPlan; viewType = ViewType.CeilingPlan; break;
                case "structural": family = ViewFamily.StructuralPlan; viewType = ViewType.EngineeringPlan; break;
                default: throw new Exception("planType 必須是 floor、ceiling 或 structural");
            }

            // 視圖類型
            ViewFamilyType vft;
            IdType? vftId = parameters["viewFamilyTypeId"]?.Value<IdType?>();
            if (vftId.HasValue)
            {
                vft = doc.GetElement(new ElementId(vftId.Value)) as ViewFamilyType
                    ?? throw new Exception($"viewFamilyTypeId {vftId} 不是視圖類型");
                if (vft.ViewFamily != family) throw new Exception($"視圖類型「{vft.Name}」屬於 {vft.ViewFamily}，與 planType={planType} 不符");
            }
            else
            {
                vft = new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>()
                    .Where(t => t.ViewFamily == family).OrderBy(t => t.Id.GetIdValue()).FirstOrDefault()
                    ?? throw new Exception($"專案中沒有 {family} 視圖類型");
            }

            // 樓層：指定的全部要解析得到，否則開交易前就拒絕
            var allLevels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().ToList();
            var chosen = new List<Level>();
            var levelErrors = new List<string>();
            if (parameters["levelIds"] is JArray lids && lids.Count > 0)
                foreach (var t in lids)
                {
                    long id = t.Value<long>();
                    var lv = allLevels.FirstOrDefault(l => l.Id.GetIdValue() == id);
                    if (lv == null) levelErrors.Add($"找不到樓層 Id {id}"); else chosen.Add(lv);
                }
            if (parameters["levelNames"] is JArray lnames && lnames.Count > 0)
                foreach (var t in lnames)
                {
                    string n = t.ToString();
                    var lv = allLevels.FirstOrDefault(l => l.Name == n);
                    if (lv == null)
                    {
                        var ci = allLevels.Where(l => NameKey.SameName(l.Name, n)).ToList();
                        if (ci.Count == 1) lv = ci[0];
                    }
                    if (lv == null) levelErrors.Add($"找不到唯一的樓層「{n}」（名稱比對：完全相同，或 NFKC 不分大小寫後恰好一個）");
                    else chosen.Add(lv);
                }
            if (levelErrors.Count > 0) throw new Exception(string.Join("；", levelErrors));
            if (chosen.Count == 0) chosen = allLevels;
            chosen = chosen.GroupBy(l => l.Id.GetIdValue()).Select(g => g.First()).ToList();
            chosen = FloorLevelOrdering.Sort(chosen, l => l.Name, l => l.Elevation);

            // 比例、樣板、範圍框
            int? scale = null;
            if (parameters["scale"] != null && parameters["scale"].Type != JTokenType.Null && parameters["scale"].ToString().Trim().Length > 0)
                scale = TC2ParseScaleToken(parameters["scale"]);
            View template = null;
            IdType? tplId = parameters["viewTemplateId"]?.Value<IdType?>();
            if (tplId.HasValue)
            {
                template = doc.GetElement(new ElementId(tplId.Value)) as View;
                if (template == null || !template.IsTemplate) throw new Exception($"viewTemplateId {tplId} 不是視圖樣板");
            }
            bool tplControlsScale = TC2TemplateControlsScale(template);
            var warnings = new List<string>();
            if (template != null && template.ViewType != viewType)
                warnings.Add($"⚠ 類型不符：樣板「{template.Name}」的 ViewType 是 {template.ViewType}，新視圖是 {viewType}；套用可能失敗（失敗列會回報）");
            if (scale.HasValue && tplControlsScale)
                warnings.Add($"樣板「{template.Name}」控制比例，以樣板為準，不寫入指定比例 1:{scale}");

            var scopeBoxes = new List<Element>();
            if (parameters["scopeBoxIds"] is JArray sbs)
                foreach (var t in sbs)
                {
                    Element sb = doc.GetElement(new ElementId(t.Value<IdType>()));
                    if (sb?.Category == null || sb.Category.Id.GetIdValue() != (int)BuiltInCategory.OST_VolumeOfInterest)
                        throw new Exception($"scopeBoxIds 中的 {t} 不是範圍框");
                    scopeBoxes.Add(sb);
                }

            string prefix = parameters["prefix"]?.Value<string>();
            string suffix = parameters["suffix"]?.Value<string>();
            string levelCase = parameters["levelCase"]?.Value<string>() ?? "keep";
            string stPrefix = parameters["sheetTitlePrefix"]?.Value<string>();
            string stSuffix = parameters["sheetTitleSuffix"]?.Value<string>();
            string stCase = parameters["sheetTitleCase"]?.Value<string>() ?? "keep";
            bool writeTitle = !string.IsNullOrWhiteSpace(stPrefix) || !string.IsNullOrWhiteSpace(stSuffix);

            // 既有同 ViewType 視圖（撞名比對；樣板也會佔用名稱，一併列入避免寫入時丟例外）
            var sameTypeViews = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Where(v => v.ViewType == viewType).ToList();
            var taken = new HashSet<string>(sameTypeViews.Select(v => NameKey.Of(v.Name)));

            var rows = new List<TC2PlanRow>();
            foreach (Level lv in chosen)
            {
                var row = new TC2PlanRow { Level = lv, Key = FloorLevelOrdering.Parse(lv.Name) };
                row.PlannedName = ViewNamePlanner.Compose(prefix, lv.Name, suffix, levelCase);
                if (writeTitle)
                {
                    var parts = new List<string>();
                    if (!string.IsNullOrWhiteSpace(stPrefix)) parts.Add(stPrefix.Trim());
                    parts.Add(ViewNamePlanner.ApplyCase(lv.Name.Trim(), stCase));
                    if (!string.IsNullOrWhiteSpace(stSuffix)) parts.Add(stSuffix.Trim());
                    row.TitleOnSheet = string.Join("-", parts);
                }
                // 冪等：同名、同 ViewType、同樓層的非樣板、非從屬平面已存在 → 跳過並回報
                row.Existing = sameTypeViews.OfType<ViewPlan>().FirstOrDefault(v => !v.IsTemplate
                    && NameKey.SameName(v.Name, row.PlannedName) && v.GenLevel != null && v.GenLevel.Id == lv.Id
                    && v.GetPrimaryViewId() == ElementId.InvalidElementId);
                if (row.Existing != null)
                {
                    row.Status = "AlreadyExists";
                    row.FinalName = row.Existing.Name;
                    row.Note = "同名同樓層平面已存在，略過（不覆寫）";
                }
                else
                {
                    row.FinalName = ViewNamePlanner.Dedupe(row.PlannedName, taken);
                    row.Status = "Create";
                    if (row.FinalName != row.PlannedName) row.Note = $"與既有視圖或同批名稱撞名，改名為「{row.FinalName}」";
                }

                foreach (Element sb in scopeBoxes)
                {
                    var dep = new TC2DependentRow { ScopeBox = sb };
                    string depName = ViewNamePlanner.Sanitize(row.FinalName + "-" + sb.Name);
                    if (depName.Length == 0) depName = row.FinalName;
                    if (row.Existing != null)
                    {
                        var existingDep = sameTypeViews.FirstOrDefault(v => !v.IsTemplate && NameKey.SameName(v.Name, depName) && v.GetPrimaryViewId() == row.Existing.Id);
                        if (existingDep != null)
                        {
                            dep.FinalName = existingDep.Name;
                            dep.Status = "AlreadyExists";
                            dep.Note = "同名從屬視圖已存在，略過";
                            row.Dependents.Add(dep);
                            continue;
                        }
                    }
                    dep.FinalName = ViewNamePlanner.Dedupe(depName, taken);
                    dep.Status = "Create";
                    if (dep.FinalName != depName) dep.Note = $"撞名，改名為「{dep.FinalName}」";
                    row.Dependents.Add(dep);
                }
                rows.Add(row);
            }

            object Describe(TC2PlanRow r) => new
            {
                LevelId = (long)r.Level.Id.GetIdValue(),
                LevelName = r.Level.Name,
                ElevationM = Math.Round(r.Level.Elevation * 0.3048, 4),
                Group = r.Key.CategoryLabel,
                ParsedFloor = new { Building = r.Key.Building, Preprocessed = r.Key.Preprocessed, Category = r.Key.Category.ToString(), Value = r.Key.Category == FloorCategory.Roof && r.Key.Value == double.MaxValue ? (double?)null : r.Key.Value },
                PlannedName = r.PlannedName,
                ViewName = r.Created != null ? r.Created.Name : r.FinalName,
                ViewId = r.Created != null ? (long?)r.Created.Id.GetIdValue() : (r.Existing != null ? (long?)r.Existing.Id.GetIdValue() : null),
                Status = r.Status,
                Note = r.Note,
                TitleOnSheet = r.TitleOnSheet,
                Dependents = r.Dependents.Select(d => new
                {
                    ScopeBoxId = (long)d.ScopeBox.Id.GetIdValue(),
                    ScopeBoxName = d.ScopeBox.Name,
                    ViewName = d.FinalName,
                    ViewId = d.CreatedId != null ? (long?)d.CreatedId.GetIdValue() : null,
                    d.Status,
                    d.Note
                }).ToList()
            };

            var groups = rows.GroupBy(r => r.Key.CategoryLabel).Select(g => new { Group = g.Key, Levels = g.Select(r => r.Level.Name).ToList() }).ToList();
            int toCreate = rows.Count(r => r.Status == "Create") + rows.Sum(r => r.Dependents.Count(d => d.Status == "Create"));

            var common = new
            {
                PlanType = planType,
                ViewFamilyType = new { Id = (long)vft.Id.GetIdValue(), vft.Name },
                Scale = scale.HasValue ? $"1:{scale}" : "類型預設",
                ScaleWritten = scale.HasValue && !tplControlsScale,
                ViewTemplate = template != null ? new { Id = (long)template.Id.GetIdValue(), template.Name, ControlsScale = tplControlsScale } : null,
                LevelGroups = groups
            };

            if (dryRun || toCreate == 0)
            {
                return new
                {
                    Success = true,
                    DryRun = dryRun,
                    Settings = common,
                    ToCreate = toCreate,
                    Rows = rows.Select(Describe).ToList(),
                    Warnings = warnings,
                    Message = toCreate == 0
                        ? "所有視圖都已存在，沒有要建立的項目（冪等：未開交易）。"
                        : $"dryRun：將建立 {toCreate} 個視圖，未修改模型。確認後以 dryRun=false 建立。"
                };
            }

            int created = 0, failed = 0;
            using (Transaction trans = TransactionHelper.Begin(doc, "依樓層建立平面"))
            {
                trans.Start();
                try
                {
                    foreach (var row in rows)
                    {
                        if (row.Status == "Create")
                        {
                            using (SubTransaction st = new SubTransaction(doc))
                            {
                                st.Start();
                                try
                                {
                                    ViewPlan vp = ViewPlan.Create(doc, vft.Id, row.Level.Id);
                                    vp.Name = row.FinalName;
                                    if (scale.HasValue && !tplControlsScale) vp.Scale = scale.Value; // 先比例
                                    if (template != null) vp.ViewTemplateId = template.Id;           // 再樣板
                                    if (writeTitle)
                                    {
                                        Parameter tp = vp.get_Parameter(BuiltInParameter.VIEW_DESCRIPTION);
                                        if (tp == null || tp.IsReadOnly || !tp.Set(row.TitleOnSheet))
                                            throw new InvalidOperationException("無法寫入圖紙上的標題（VIEW_DESCRIPTION）");
                                    }
                                    st.Commit();
                                    row.Created = vp;
                                    row.Status = "Created";
                                    created++;
                                }
                                catch (Exception ex)
                                {
                                    if (st.HasStarted() && !st.HasEnded()) st.RollBack();
                                    row.Status = "Failed";
                                    row.Note = ex.Message;
                                    failed++;
                                    if (atomic) throw;
                                }
                            }
                        }

                        ViewPlan parent = row.Created ?? row.Existing;
                        foreach (var dep in row.Dependents.Where(d => d.Status == "Create"))
                        {
                            if (parent == null)
                            {
                                dep.Status = "Failed"; dep.Note = "母視圖建立失敗，從屬視圖不建立"; failed++;
                                if (atomic) throw new InvalidOperationException(dep.Note);
                                continue;
                            }
                            using (SubTransaction st = new SubTransaction(doc))
                            {
                                st.Start();
                                try
                                {
                                    if (!parent.CanViewBeDuplicated(ViewDuplicateOption.AsDependent))
                                        throw new InvalidOperationException("母視圖不能建立從屬視圖");
                                    View depView = doc.GetElement(parent.Duplicate(ViewDuplicateOption.AsDependent)) as View;
                                    depView.Name = dep.FinalName;
                                    Parameter sbp = depView.get_Parameter(BuiltInParameter.VIEWER_VOLUME_OF_INTEREST_CROP);
                                    if (sbp == null || sbp.IsReadOnly || !sbp.Set(dep.ScopeBox.Id))
                                        throw new InvalidOperationException("從屬視圖無法指定範圍框（參數不存在或唯讀）");
                                    depView.CropBoxActive = true;
                                    st.Commit();
                                    dep.CreatedId = depView.Id;
                                    dep.Status = "Created";
                                    created++;
                                }
                                catch (Exception ex)
                                {
                                    if (st.HasStarted() && !st.HasEnded()) st.RollBack();
                                    dep.Status = "Failed";
                                    dep.Note = ex.Message;
                                    failed++;
                                    if (atomic) throw;
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (trans.HasStarted() && !trans.HasEnded()) trans.RollBack();
                    return new
                    {
                        Success = false,
                        RolledBack = true,
                        Error = ex.Message,
                        Rows = rows.Select(r => new { LevelName = r.Level.Name, r.FinalName, r.Status, r.Note }).ToList(),
                        Message = "atomic=true 且有列失敗，整批已回復，沒有建立任何視圖。"
                    };
                }

                if (created == 0)
                {
                    trans.RollBack();
                    return new { Success = false, Rows = rows.Select(Describe).ToList(), Warnings = warnings, Message = "每一列都失敗，沒有建立任何視圖。" };
                }
                TransactionStatus status = trans.Commit();
                if (status != TransactionStatus.Committed)
                    return new { Success = false, RolledBack = true, TransactionStatus = status.ToString(), Message = $"交易未提交（狀態 {status}），沒有建立任何視圖。" };
            }

            return new
            {
                Success = failed == 0,
                DryRun = false,
                Committed = true,
                Settings = common,
                Created = created,
                Failed = failed,
                Rows = rows.Select(Describe).ToList(),
                Warnings = warnings,
                Message = $"已建立 {created} 個視圖" + (failed > 0 ? $"，{failed} 列失敗已略過（見 Rows[].Note）" : "") + "。ViewName 為提交後回讀；整批可用 Revit 復原一次撤銷。"
            };
        }
    }
}
