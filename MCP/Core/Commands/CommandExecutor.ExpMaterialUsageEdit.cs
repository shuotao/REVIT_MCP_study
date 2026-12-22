using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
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
    /// (實驗性，wave T-C2，#174) get_material_usage（唯讀）與 batch_edit_materials（寫入）。
    /// 方法：domain/material-inventory-batch-edit.md §1–§3。未經本專案 Revit 實機驗證。
    /// </summary>
    public partial class CommandExecutor
    {
        private const double TC2SqFtToSqM = 0.09290304;
        private const double TC2CuFtToCuM = 0.028316846592;

        // ───────────────────────── get_material_usage（唯讀，不開 Transaction） ─────────────────────────

        private sealed class TC2MaterialUse
        {
            public readonly HashSet<long> InstanceIds = new HashSet<long>();
            public readonly HashSet<long> PaintInstanceIds = new HashSet<long>();
            public readonly HashSet<long> TypeIds = new HashSet<long>();
            public double AreaSqFt;
            public double VolumeCuFt;
            public double PaintAreaSqFt;
        }

        private object ExpGetMaterialUsage(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            string scope = (parameters["scope"]?.Value<string>() ?? "project").Trim().ToLowerInvariant();
            string search = parameters["search"]?.Value<string>();
            string usage = (parameters["usage"]?.Value<string>() ?? "all").Trim().ToLowerInvariant();
            int limit = Math.Max(1, parameters["limit"]?.Value<int?>() ?? 500);
            bool includeTypeIds = parameters["includeTypeIds"]?.Value<bool?>() ?? false;

            if (scope != "project" && scope != "active-view" && scope != "selection")
                throw new Exception("scope 必須是 project、active-view 或 selection");
            if (usage != "all" && usage != "used" && usage != "unused")
                throw new Exception("usage 必須是 all、used 或 unused");

            var materials = new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>().ToList();
            var uses = materials.ToDictionary(m => (long)m.Id.GetIdValue(), m => new TC2MaterialUse());
            var warnings = new List<string>();

            // 1. 範圍內的實例元素
            List<Element> instances;
            if (scope == "project")
            {
                instances = new FilteredElementCollector(doc).WhereElementIsNotElementType().ToList();
            }
            else if (scope == "active-view")
            {
                View active = doc.ActiveView ?? throw new Exception("沒有作用中視圖");
                instances = new FilteredElementCollector(doc, active.Id).WhereElementIsNotElementType().ToList();
            }
            else
            {
                var sel = _uiApp.ActiveUIDocument.Selection.GetElementIds();
                if (sel.Count == 0) throw new Exception("scope=selection 但目前沒有選取任何元素");
                instances = sel.Select(id => doc.GetElement(id)).Where(e => e != null && !(e is ElementType)).ToList();
            }
            instances = instances.Where(e => e.Category != null && e.Category.CategoryType == CategoryType.Model && !(e is Material)).ToList();

            int skippedBoth = 0;
            int partialFailures = 0;
            foreach (Element e in instances)
            {
                long eid = e.Id.GetIdValue();
                bool okMat = true, okPaint = true;
                try
                {
                    foreach (ElementId mid in e.GetMaterialIds(false))
                    {
                        if (!uses.TryGetValue(mid.GetIdValue(), out var u)) continue;
                        if (!u.InstanceIds.Add(eid)) continue; // 同一（元素、材質、來源）只記一筆
                        try { u.AreaSqFt += e.GetMaterialArea(mid, false); } catch { }
                        try { u.VolumeCuFt += e.GetMaterialVolume(mid); } catch { }
                    }
                }
                catch { okMat = false; }
                try
                {
                    foreach (ElementId mid in e.GetMaterialIds(true))
                    {
                        if (!uses.TryGetValue(mid.GetIdValue(), out var u)) continue;
                        if (!u.PaintInstanceIds.Add(eid)) continue;
                        try { u.PaintAreaSqFt += e.GetMaterialArea(mid, true); } catch { }
                    }
                }
                catch { okPaint = false; }

                if (!okMat && !okPaint) skippedBoth++;
                else if (!okMat || !okPaint)
                {
                    partialFailures++;
                    if (partialFailures <= 20)
                        warnings.Add($"元素 {eid}：{(!okMat ? "非油漆材質" : "油漆材質")}讀取失敗，只保留另一路結果");
                }
            }

            // 2. 類型層參照：複合結構各層材質 + 類型上的材質型參數
            IEnumerable<ElementType> types;
            if (scope == "project")
            {
                types = new FilteredElementCollector(doc).WhereElementIsElementType().Cast<ElementType>();
            }
            else
            {
                var typeIds = new HashSet<ElementId>(instances.Select(e => e.GetTypeId()).Where(id => id != null && id != ElementId.InvalidElementId));
                types = typeIds.Select(id => doc.GetElement(id) as ElementType).Where(t => t != null);
            }
            int typeScanFailures = 0;
            foreach (ElementType t in types)
            {
                long tid = t.Id.GetIdValue();
                try
                {
                    if (t is HostObjAttributes hoa)
                    {
                        CompoundStructure cs = hoa.GetCompoundStructure();
                        if (cs != null)
                        {
                            foreach (CompoundStructureLayer layer in cs.GetLayers())
                                if (layer.MaterialId != null && uses.TryGetValue(layer.MaterialId.GetIdValue(), out var u)) u.TypeIds.Add(tid);
                        }
                    }
                    foreach (Parameter p in t.Parameters)
                    {
                        if (p.StorageType != StorageType.ElementId) continue;
                        ElementId v = p.AsElementId();
                        if (v == null || v == ElementId.InvalidElementId) continue;
                        if (uses.TryGetValue(v.GetIdValue(), out var u)) u.TypeIds.Add(tid);
                    }
                }
                catch { typeScanFailures++; }
            }
            if (typeScanFailures > 0) warnings.Add($"{typeScanFailures} 個類型的材質參照讀取失敗，已略過");

            // 3. 篩選與輸出
            string searchKey = string.IsNullOrWhiteSpace(search) ? null : NameKey.Of(search);
            var rows = new List<object>();
            int matched = 0, usedCount = 0, unusedCount = 0;
            foreach (Material m in materials.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
            {
                long mid = m.Id.GetIdValue();
                var u = uses[mid];
                string desc = TC2ParamString(m, BuiltInParameter.ALL_MODEL_DESCRIPTION);
                string mark = TC2ParamString(m, BuiltInParameter.ALL_MODEL_MARK);
                string manu = TC2ParamString(m, BuiltInParameter.ALL_MODEL_MANUFACTURER);
                string model = TC2ParamString(m, BuiltInParameter.ALL_MODEL_MODEL);
                if (searchKey != null)
                {
                    var hay = new[] { m.Name, mid.ToString(CultureInfo.InvariantCulture), m.MaterialClass, m.MaterialCategory, desc, mark, manu, model };
                    if (!hay.Any(h => h != null && NameKey.Of(h).Contains(searchKey))) continue;
                }
                var allInstances = new HashSet<long>(u.InstanceIds);
                allInstances.UnionWith(u.PaintInstanceIds);
                bool isUsed = allInstances.Count > 0 || u.TypeIds.Count > 0;
                if (usage == "used" && !isUsed) continue;
                if (usage == "unused" && isUsed) continue;
                matched++;
                if (isUsed) usedCount++; else unusedCount++;
                if (rows.Count >= limit) continue;
                rows.Add(new
                {
                    MaterialId = mid,
                    Name = m.Name,
                    MaterialClass = m.MaterialClass,
                    Description = desc,
                    Mark = mark,
                    Manufacturer = manu,
                    Model = model,
                    IsUsed = isUsed,
                    UsageCount = allInstances.Count + u.TypeIds.Count,
                    InstanceCount = u.InstanceIds.Count,
                    PaintInstanceCount = u.PaintInstanceIds.Count,
                    TypeRefCount = u.TypeIds.Count,
                    AreaM2 = Math.Round(u.AreaSqFt * TC2SqFtToSqM, 4),
                    VolumeM3 = Math.Round(u.VolumeCuFt * TC2CuFtToCuM, 4),
                    PaintAreaM2 = Math.Round(u.PaintAreaSqFt * TC2SqFtToSqM, 4),
                    SampleInstanceIds = allInstances.OrderBy(x => x).Take(10).ToList(),
                    TypeIds = includeTypeIds ? u.TypeIds.OrderBy(x => x).Take(50).ToList() : null
                });
            }

            return new
            {
                Success = true,
                ReadOnly = true,
                Scope = scope,
                ScannedInstances = instances.Count,
                SkippedInstances = skippedBoth,
                TotalMaterials = materials.Count,
                MatchedMaterials = matched,
                UsedCount = usedCount,
                UnusedCount = unusedCount,
                Returned = rows.Count,
                Truncated = matched > rows.Count,
                Materials = rows,
                Warnings = warnings,
                Note = "「未使用」只代表本次掃描範圍內沒找到實例或類型參照，不等於可以安全清除（範圍外、連結模型、族群內部、視圖篩選器／物件型式等都不在掃描內）。面積 m²、體積 m³。"
            };
        }

        private static string TC2ParamString(Element e, BuiltInParameter bip)
        {
            try
            {
                Parameter p = e.get_Parameter(bip);
                if (p == null) return null;
                return p.StorageType == StorageType.String ? p.AsString() : p.AsValueString();
            }
            catch { return null; }
        }

        // ───────────────────────── batch_edit_materials（寫入，dryRun 預設 true） ─────────────────────────

        private sealed class TC2FieldEdit
        {
            public string Field;
            public object OldValue;
            public object NewValue;
            public Action<Material> Apply;
            public Func<Material, bool> Verify;
        }

        private object ExpBatchEditMaterials(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            bool dryRun = parameters["dryRun"]?.Value<bool?>() ?? true;
            var idTokens = parameters["materialIds"] as JArray;
            if (idTokens == null || idTokens.Count == 0) throw new Exception("materialIds 為必填且不可為空");

            var blockers = new List<string>();
            var selected = new List<Material>();
            var seen = new HashSet<long>();
            foreach (JToken t in idTokens)
            {
                long id = t.Value<long>();
                if (!seen.Add(id)) continue;
                if (doc.GetElement(new ElementId((IdType)id)) is Material m) selected.Add(m);
                else blockers.Add($"找不到材質 Id {id}");
            }

            JObject renameObj = parameters["rename"] as JObject;
            JObject editObj = parameters["edit"] as JObject;
            RenameRule rule = null;
            if (renameObj != null)
            {
                rule = new RenameRule
                {
                    Prefix = renameObj["prefix"]?.Value<string>() ?? "",
                    Find = renameObj["find"]?.Value<string>() ?? "",
                    Replace = renameObj["replace"]?.Value<string>() ?? "",
                    Suffix = renameObj["suffix"]?.Value<string>() ?? "",
                    MatchCase = renameObj["matchCase"]?.Value<bool?>() ?? false
                };
                if (rule.IsEmpty) rule = null;
            }
            bool hasEdit = editObj != null && editObj.Properties().Any(p => p.Value.Type != JTokenType.Null);
            if (rule == null && !hasEdit)
                throw new Exception("沒有指定任何改名規則（rename.prefix / find / suffix）或欄位編輯（edit）");

            // 1. 改名預檢（任何交易開始前）
            RenamePlan plan = null;
            if (rule != null)
            {
                var selIds = new HashSet<long>(selected.Select(m => (long)m.Id.GetIdValue()));
                var unselected = new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>()
                    .Where(m => !selIds.Contains(m.Id.GetIdValue())).Select(m => m.Name);
                plan = MaterialRenamePlanner.Plan(
                    selected.Select(m => new RenameInput { Id = m.Id.GetIdValue(), CurrentName = m.Name }).ToList(),
                    unselected, rule);
                if (plan.HasBlocked) blockers.Add($"{plan.Rows.Count(r => r.Status == RenameStatus.Blocked)} 個材質的新名稱被擋下（見 Rows[].RenameBlockedReasons）");
            }

            // 2. 欄位值驗證並逐材質算出變更
            var edits = new Dictionary<long, List<TC2FieldEdit>>();
            foreach (Material m in selected) edits[m.Id.GetIdValue()] = new List<TC2FieldEdit>();
            if (hasEdit) TC2BuildMaterialEdits(doc, editObj, selected, edits, blockers);

            var rows = selected.Select(m =>
            {
                long id = m.Id.GetIdValue();
                var pr = plan?.Rows.First(r => r.Id == id);
                return new
                {
                    MaterialId = id,
                    OldName = m.Name,
                    NewName = pr != null && pr.Status != RenameStatus.Unchanged ? pr.NewName : m.Name,
                    RenameStatus = pr?.Status.ToString() ?? "NotRequested",
                    RenameBlockedReasons = pr?.Reasons,
                    FieldChanges = edits[id].Select(f => new { f.Field, Old = f.OldValue, New = f.NewValue }).ToList()
                };
            }).ToList();

            int renameCount = plan?.RenameCount ?? 0;
            int fieldChangeCount = edits.Values.Sum(l => l.Count);
            var warnings = new List<string>();
            if (plan != null) warnings.AddRange(plan.Warnings);

            if (blockers.Count > 0)
            {
                return new
                {
                    Success = false,
                    DryRun = dryRun,
                    Blocked = true,
                    Blockers = blockers,
                    Rows = rows,
                    Message = "預檢未通過，整批未寫入（模型未變更）。請修正上列原因後重跑。"
                };
            }
            if (renameCount == 0 && fieldChangeCount == 0)
            {
                return new
                {
                    Success = true,
                    DryRun = dryRun,
                    NothingToDo = true,
                    Rows = rows,
                    Warnings = warnings,
                    Message = "所有選取材質已是目標名稱與欄位值，不需要寫入（冪等：未開交易）。"
                };
            }
            if (dryRun)
            {
                return new
                {
                    Success = true,
                    DryRun = true,
                    RenameCount = renameCount,
                    FieldChangeCount = fieldChangeCount,
                    Rows = rows,
                    Warnings = warnings,
                    Message = "dryRun：預檢通過，未修改模型。確認後以 dryRun=false 寫入（單一交易、交易內讀回、全有全無）。"
                };
            }

            // 3. 單一交易寫入 → Regenerate → 交易內逐欄讀回；任一不一致即回復整個交易
            using (Transaction trans = TransactionHelper.Begin(doc, "批次編輯材質"))
            {
                trans.Start();
                try
                {
                    foreach (Material m in selected)
                    {
                        long id = m.Id.GetIdValue();
                        var pr = plan?.Rows.First(r => r.Id == id);
                        if (pr != null && pr.Status == RenameStatus.Rename) m.Name = pr.NewName;
                        foreach (var f in edits[id]) f.Apply(m);
                    }
                    doc.Regenerate();
                    foreach (Material m in selected)
                    {
                        long id = m.Id.GetIdValue();
                        var pr = plan?.Rows.First(r => r.Id == id);
                        if (pr != null && pr.Status == RenameStatus.Rename && m.Name != pr.NewName)
                            throw new InvalidOperationException($"材質 {id} 讀回名稱「{m.Name}」≠ 預期「{pr.NewName}」");
                        foreach (var f in edits[id])
                            if (!f.Verify(m)) throw new InvalidOperationException($"材質 {id} 欄位 {f.Field} 讀回值與預期不符");
                    }
                }
                catch (Exception ex)
                {
                    if (trans.HasStarted() && !trans.HasEnded()) trans.RollBack();
                    return new
                    {
                        Success = false,
                        DryRun = false,
                        RolledBack = true,
                        Error = ex.Message,
                        Rows = rows,
                        Message = "寫入或讀回失敗，整個交易已回復，沒有任何材質被修改。"
                    };
                }
                TransactionStatus st = trans.Commit();
                if (st != TransactionStatus.Committed)
                {
                    return new
                    {
                        Success = false,
                        DryRun = false,
                        RolledBack = true,
                        TransactionStatus = st.ToString(),
                        Rows = rows,
                        Message = $"交易未提交（狀態 {st}），Revit 已回復，沒有任何材質被修改。"
                    };
                }
            }

            return new
            {
                Success = true,
                DryRun = false,
                Committed = true,
                RenameCount = renameCount,
                FieldChangeCount = fieldChangeCount,
                Rows = rows,
                Warnings = warnings,
                Message = $"已寫入並提交：改名 {renameCount} 個、欄位變更 {fieldChangeCount} 項（交易內已逐欄讀回驗證）。可用 Revit 復原一次撤銷。"
            };
        }

        private void TC2BuildMaterialEdits(Document doc, JObject edit, List<Material> selected, Dictionary<long, List<TC2FieldEdit>> edits, List<string> blockers)
        {
            var known = new HashSet<string>(StringComparer.Ordinal)
            {
                "color", "transparency", "shininess", "smoothness", "useRenderAppearance",
                "surfaceForegroundPattern", "surfaceForegroundColor", "cutForegroundPattern", "cutForegroundColor",
                "materialClass", "description", "mark", "manufacturer", "model"
            };
            foreach (var p in edit.Properties())
                if (!known.Contains(p.Name)) blockers.Add($"edit.{p.Name} 不是支援的欄位（支援：{string.Join(", ", known)}）");

            Color color = TC2ParseColor(edit["color"], "edit.color", blockers);
            Color sfColor = TC2ParseColor(edit["surfaceForegroundColor"], "edit.surfaceForegroundColor", blockers);
            Color cfColor = TC2ParseColor(edit["cutForegroundColor"], "edit.cutForegroundColor", blockers);
            int? transparency = TC2ParseRange(edit["transparency"], "edit.transparency", 0, 100, blockers);
            int? shininess = TC2ParseRange(edit["shininess"], "edit.shininess", 0, 128, blockers);
            int? smoothness = TC2ParseRange(edit["smoothness"], "edit.smoothness", 0, 100, blockers);
            bool? useRender = edit["useRenderAppearance"]?.Type == JTokenType.Boolean ? edit["useRenderAppearance"].Value<bool>() : (bool?)null;

            ElementId sfPattern = null, cfPattern = null;
            string sfName = edit["surfaceForegroundPattern"]?.Value<string>();
            string cfName = edit["cutForegroundPattern"]?.Value<string>();
            if (!string.IsNullOrWhiteSpace(sfName)) sfPattern = TC2ResolvePattern(doc, sfName, false, "edit.surfaceForegroundPattern", blockers);
            if (!string.IsNullOrWhiteSpace(cfName)) cfPattern = TC2ResolvePattern(doc, cfName, true, "edit.cutForegroundPattern", blockers);

            var textFields = new List<KeyValuePair<string, BuiltInParameter>>
            {
                new KeyValuePair<string, BuiltInParameter>("description", BuiltInParameter.ALL_MODEL_DESCRIPTION),
                new KeyValuePair<string, BuiltInParameter>("mark", BuiltInParameter.ALL_MODEL_MARK),
                new KeyValuePair<string, BuiltInParameter>("manufacturer", BuiltInParameter.ALL_MODEL_MANUFACTURER),
                new KeyValuePair<string, BuiltInParameter>("model", BuiltInParameter.ALL_MODEL_MODEL),
            };
            string materialClass = edit["materialClass"]?.Type == JTokenType.String ? edit["materialClass"].Value<string>() : null;

            foreach (Material m in selected)
            {
                var list = edits[m.Id.GetIdValue()];
                if (color != null && !TC2SameColor(m.Color, color))
                {
                    Color c = color;
                    list.Add(new TC2FieldEdit
                    {
                        Field = "color", OldValue = DescribeColor(m.Color), NewValue = DescribeColor(c),
                        // 著色色彩要生效需關閉「使用彩現外觀」，除非使用者明確指定 useRenderAppearance
                        Apply = x => { if (!useRender.HasValue) x.UseRenderAppearanceForShading = false; x.Color = c; },
                        Verify = x => TC2SameColor(x.Color, c)
                    });
                }
                if (useRender.HasValue && m.UseRenderAppearanceForShading != useRender.Value)
                {
                    bool v = useRender.Value;
                    list.Add(new TC2FieldEdit { Field = "useRenderAppearance", OldValue = m.UseRenderAppearanceForShading, NewValue = v, Apply = x => x.UseRenderAppearanceForShading = v, Verify = x => x.UseRenderAppearanceForShading == v });
                }
                if (transparency.HasValue && m.Transparency != transparency.Value)
                {
                    int v = transparency.Value;
                    list.Add(new TC2FieldEdit { Field = "transparency", OldValue = m.Transparency, NewValue = v, Apply = x => x.Transparency = v, Verify = x => x.Transparency == v });
                }
                if (shininess.HasValue && m.Shininess != shininess.Value)
                {
                    int v = shininess.Value;
                    list.Add(new TC2FieldEdit { Field = "shininess", OldValue = m.Shininess, NewValue = v, Apply = x => x.Shininess = v, Verify = x => x.Shininess == v });
                }
                if (smoothness.HasValue && m.Smoothness != smoothness.Value)
                {
                    int v = smoothness.Value;
                    list.Add(new TC2FieldEdit { Field = "smoothness", OldValue = m.Smoothness, NewValue = v, Apply = x => x.Smoothness = v, Verify = x => x.Smoothness == v });
                }
                if (sfPattern != null && m.SurfaceForegroundPatternId != sfPattern)
                {
                    ElementId v = sfPattern;
                    list.Add(new TC2FieldEdit { Field = "surfaceForegroundPattern", OldValue = DescribePatternName(doc, m.SurfaceForegroundPatternId), NewValue = DescribePatternName(doc, v), Apply = x => x.SurfaceForegroundPatternId = v, Verify = x => x.SurfaceForegroundPatternId == v });
                }
                if (sfColor != null && !TC2SameColor(m.SurfaceForegroundPatternColor, sfColor))
                {
                    Color c = sfColor;
                    list.Add(new TC2FieldEdit { Field = "surfaceForegroundColor", OldValue = DescribeColor(m.SurfaceForegroundPatternColor), NewValue = DescribeColor(c), Apply = x => x.SurfaceForegroundPatternColor = c, Verify = x => TC2SameColor(x.SurfaceForegroundPatternColor, c) });
                }
                if (cfPattern != null && m.CutForegroundPatternId != cfPattern)
                {
                    ElementId v = cfPattern;
                    list.Add(new TC2FieldEdit { Field = "cutForegroundPattern", OldValue = DescribePatternName(doc, m.CutForegroundPatternId), NewValue = DescribePatternName(doc, v), Apply = x => x.CutForegroundPatternId = v, Verify = x => x.CutForegroundPatternId == v });
                }
                if (cfColor != null && !TC2SameColor(m.CutForegroundPatternColor, cfColor))
                {
                    Color c = cfColor;
                    list.Add(new TC2FieldEdit { Field = "cutForegroundColor", OldValue = DescribeColor(m.CutForegroundPatternColor), NewValue = DescribeColor(c), Apply = x => x.CutForegroundPatternColor = c, Verify = x => TC2SameColor(x.CutForegroundPatternColor, c) });
                }
                if (materialClass != null && (m.MaterialClass ?? "") != materialClass)
                {
                    string v = materialClass;
                    list.Add(new TC2FieldEdit { Field = "materialClass", OldValue = m.MaterialClass, NewValue = v, Apply = x => x.MaterialClass = v, Verify = x => (x.MaterialClass ?? "") == v });
                }
                foreach (var tf in textFields)
                {
                    JToken tok = edit[tf.Key];
                    if (tok == null || tok.Type == JTokenType.Null) continue;
                    string v = tok.ToString();
                    Parameter p = m.get_Parameter(tf.Value);
                    if (p == null || p.StorageType != StorageType.String)
                    {
                        blockers.Add($"材質 {m.Id.GetIdValue()}「{m.Name}」沒有可寫的文字欄位 {tf.Key}");
                        continue;
                    }
                    if (p.IsReadOnly) { blockers.Add($"材質 {m.Id.GetIdValue()} 的 {tf.Key} 是唯讀"); continue; }
                    if ((p.AsString() ?? "") == v) continue;
                    BuiltInParameter bip = tf.Value;
                    list.Add(new TC2FieldEdit
                    {
                        Field = tf.Key, OldValue = p.AsString(), NewValue = v,
                        Apply = x => { if (!x.get_Parameter(bip).Set(v)) throw new InvalidOperationException($"材質 {x.Id.GetIdValue()} 的 {tf.Key} 寫入失敗"); },
                        Verify = x => (x.get_Parameter(bip).AsString() ?? "") == v
                    });
                }
            }
        }

        private static bool TC2SameColor(Color a, Color b)
        {
            if (a == null || b == null || !a.IsValid || !b.IsValid) return false;
            return a.Red == b.Red && a.Green == b.Green && a.Blue == b.Blue;
        }

        /// <summary>RGB 各 0–255；超出範圍是預檢錯誤（不夾值）。</summary>
        private static Color TC2ParseColor(JToken token, string label, List<string> blockers)
        {
            if (token == null || token.Type == JTokenType.Null) return null;
            int?[] v = { token["r"]?.Value<int?>(), token["g"]?.Value<int?>(), token["b"]?.Value<int?>() };
            if (v.Any(x => !x.HasValue)) { blockers.Add($"{label} 需要 r、g、b 三個整數"); return null; }
            if (v.Any(x => x.Value < 0 || x.Value > 255)) { blockers.Add($"{label} 的 r/g/b 必須在 0–255"); return null; }
            return new Color((byte)v[0].Value, (byte)v[1].Value, (byte)v[2].Value);
        }

        private static int? TC2ParseRange(JToken token, string label, int min, int max, List<string> blockers)
        {
            if (token == null || token.Type == JTokenType.Null) return null;
            if (token.Type != JTokenType.Integer) { blockers.Add($"{label} 必須是整數 {min}–{max}"); return null; }
            int v = token.Value<int>();
            if (v < min || v > max) { blockers.Add($"{label}={v} 超出範圍 {min}–{max}"); return null; }
            return v;
        }

        /// <summary>
        /// 填充樣式解析：切割圖案只接受繪圖（Drafting）樣式或實心填滿；表面圖案優先模型樣式、其次繪圖樣式。
        /// 同名同目標多個時擋下。"none" = 清除。
        /// </summary>
        private ElementId TC2ResolvePattern(Document doc, string name, bool forCut, string label, List<string> blockers)
        {
            string n = name.Trim();
            if (n.Equals("none", StringComparison.OrdinalIgnoreCase)) return ElementId.InvalidElementId;
            var all = new FilteredElementCollector(doc).OfClass(typeof(FillPatternElement)).Cast<FillPatternElement>().ToList();
            if (n.Equals("solid", StringComparison.OrdinalIgnoreCase) || n == "<Solid fill>" || n == "實心填滿" || n == "<實心填滿>")
            {
                var solid = all.FirstOrDefault(f => f.GetFillPattern().IsSolidFill);
                if (solid == null) { blockers.Add($"{label}：找不到實心填滿樣式"); return null; }
                return solid.Id;
            }
            var named = all.Where(f => f.Name.Equals(n, StringComparison.OrdinalIgnoreCase)).ToList();
            var drafting = named.Where(f => f.GetFillPattern().Target == FillPatternTarget.Drafting).ToList();
            var modelP = named.Where(f => f.GetFillPattern().Target == FillPatternTarget.Model).ToList();
            List<FillPatternElement> pick = forCut ? drafting : (modelP.Count > 0 ? modelP : drafting);
            if (pick.Count == 1) return pick[0].Id;
            if (pick.Count > 1) { blockers.Add($"{label}：有 {pick.Count} 個同名填充樣式「{n}」"); return null; }
            blockers.Add(forCut && modelP.Count > 0
                ? $"{label}：「{n}」是模型填充樣式，切割圖案只接受繪圖填充樣式"
                : $"{label}：找不到填充樣式「{n}」");
            return null;
        }
    }
}
