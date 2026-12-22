using System;
using System.Collections.Generic;
using System.Globalization;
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
    /// (實驗性，wave T-C2，#174) batch_set_element_parameters：「元素 × 參數 × 值」表格，單一全有全無交易。
    /// 方法：domain/schedule-batch-management.md D-5／D-6（類型目標歸併、衝突拒寫、整批回復）。
    /// 參數查找與寫值沿用 batch_modify_elements 的 FindParam / ParamDisplay / SetParamValue（不改其行為）。
    /// 未經本專案 Revit 實機驗證。
    /// </summary>
    public partial class CommandExecutor
    {
        private const int TC2MaxCells = 5000;

        private object ExpBatchSetElementParameters(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            bool dryRun = parameters["dryRun"]?.Value<bool?>() ?? true;
            var changes = parameters["changes"] as JArray;
            if (changes == null || changes.Count == 0) throw new Exception("changes 為必填且不可為空");
            if (changes.Count > TC2MaxCells) throw new Exception($"changes 最多 {TC2MaxCells} 筆（收到 {changes.Count}）");

            // 1. 逐格解析寫入目標與參數（開交易前）
            var errors = new List<object>();
            var cells = new List<ParamCell>();
            var paramByKey = new Dictionary<string, Parameter>();
            var tokenByKey = new Dictionary<string, JToken>();
            for (int i = 0; i < changes.Count; i++)
            {
                if (!(changes[i] is JObject c)) { errors.Add(new { Index = i, Reason = "不是物件" }); continue; }
                long elementId = c["elementId"]?.Type == JTokenType.Integer ? c["elementId"].Value<long>() : 0;
                string pname = c["parameter"]?.Value<string>();
                JToken value = c["value"];
                string target = (c["target"]?.Value<string>() ?? "auto").Trim().ToLowerInvariant();
                string err = null;
                if (elementId == 0) err = "缺少 elementId";
                else if (string.IsNullOrWhiteSpace(pname)) err = "缺少 parameter";
                else if (value == null || value.Type == JTokenType.Null) err = "缺少 value";
                else if (target != "auto" && target != "instance" && target != "type") err = "target 必須是 auto、instance 或 type";
                if (err != null) { errors.Add(new { Index = i, ElementId = elementId, Parameter = pname, Reason = err }); continue; }

                Element e = doc.GetElement(new ElementId((IdType)elementId));
                if (e == null) { errors.Add(new { Index = i, ElementId = elementId, Parameter = pname, Reason = "找不到元素" }); continue; }

                Element writeTarget = null;
                string kind = null;
                Parameter p = null;
                if (e is ElementType)
                {
                    writeTarget = e; kind = "type"; p = FindParam(e, pname);
                }
                else
                {
                    if (target == "instance" || target == "auto")
                    {
                        p = FindParam(e, pname);
                        if (p != null) { writeTarget = e; kind = "instance"; }
                    }
                    if (p == null && (target == "type" || target == "auto"))
                    {
                        ElementId tid = e.GetTypeId();
                        Element t = tid != null && tid != ElementId.InvalidElementId ? doc.GetElement(tid) : null;
                        if (t == null && target == "type") { errors.Add(new { Index = i, ElementId = elementId, Parameter = pname, Reason = "元素沒有類型" }); continue; }
                        if (t != null)
                        {
                            p = FindParam(t, pname);
                            if (p != null) { writeTarget = t; kind = "type"; }
                        }
                    }
                }
                if (p == null) { errors.Add(new { Index = i, ElementId = elementId, Parameter = pname, Reason = $"找不到參數（target={target}）" }); continue; }
                if (p.IsReadOnly) { errors.Add(new { Index = i, ElementId = elementId, Parameter = pname, Reason = $"參數是唯讀的（{kind}）" }); continue; }
                if (p.StorageType == StorageType.None) { errors.Add(new { Index = i, ElementId = elementId, Parameter = pname, Reason = "不支援的參數儲存型別" }); continue; }

                long targetId = writeTarget.Id.GetIdValue();
                string paramKey = p.Id != null && p.Id != ElementId.InvalidElementId
                    ? "id:" + p.Id.GetIdValue().ToString(CultureInfo.InvariantCulture)
                    : "name:" + p.Definition?.Name;
                string norm = TC2NormalizeValue(value);
                cells.Add(new ParamCell
                {
                    Index = i, ElementId = elementId, TargetId = targetId, TargetKind = kind,
                    ParamKey = paramKey, ParamName = p.Definition?.Name ?? pname, Value = norm
                });
                string wk = targetId.ToString(CultureInfo.InvariantCulture) + "|" + paramKey;
                if (!paramByKey.ContainsKey(wk))
                {
                    paramByKey[wk] = p;
                    tokenByKey[wk] = value.Type == JTokenType.String ? new JValue(ParameterChangeMerger.ValueKey(value.Value<string>())) : value;
                }
            }

            // 2. 依（寫入目標, 參數）歸併；同一目標被要求寫成不同值 → 衝突
            ParamMergeResult merged = ParameterChangeMerger.Merge(cells);
            var conflicts = merged.Conflicts.Select(cf => new
            {
                cf.TargetId, cf.TargetKind, Parameter = cf.ParamName,
                Values = cf.Values.Select(v => new { Value = v.Key, InputIndexes = v.Value }).ToList()
            }).ToList();

            if (errors.Count > 0 || conflicts.Count > 0)
            {
                return new
                {
                    Success = false,
                    DryRun = dryRun,
                    Blocked = true,
                    Errors = errors,
                    Conflicts = conflicts,
                    Message = "有無法解析的格或類型參數衝突，整批拒絕，模型未變更。" +
                              (conflicts.Count > 0 ? "衝突＝同一個寫入目標（多半是同一類型）被要求寫成不同值；請決定要哪個值後重送。" : "")
                };
            }

            // 3. 交易內試寫（dryRun 結束時回復；正式寫入時全有全無）
            var results = new List<object>();
            int changedWrites = 0;
            using (Transaction trans = TransactionHelper.Begin(doc, "批次寫入元素參數"))
            {
                trans.Start();
                ParamWrite current = null;
                try
                {
                    foreach (ParamWrite w in merged.Writes)
                    {
                        current = w;
                        string wk = w.TargetId.ToString(CultureInfo.InvariantCulture) + "|" + w.ParamKey;
                        Parameter p = paramByKey[wk];
                        string before = ParamDisplay(p);
                        SetParamValue(doc, p, tokenByKey[wk], w.CellIndexes[0]);
                        string after = ParamDisplay(p);
                        bool changed = !string.Equals(before ?? "", after ?? "", StringComparison.Ordinal);
                        if (changed) changedWrites++;
                        results.Add(new
                        {
                            w.TargetId, w.TargetKind, Parameter = w.ParamName, Before = before, After = after,
                            Status = changed ? "WillChange" : "AlreadyEqual",
                            InputIndexes = w.CellIndexes, ElementIds = w.ElementIds,
                            Note = w.TargetKind == "type" ? "類型參數：會影響該類型的所有實例" : null
                        });
                    }
                }
                catch (Exception ex)
                {
                    if (trans.HasStarted() && !trans.HasEnded()) trans.RollBack();
                    return new
                    {
                        Success = false,
                        DryRun = dryRun,
                        RolledBack = true,
                        FailedWrite = current == null ? null : new { current.TargetId, Parameter = current.ParamName, Value = current.Value, InputIndexes = current.CellIndexes },
                        Error = ex.Message,
                        Message = "寫入失敗（元素／參數＝值：原因 見上），整批已回復，模型未變更。"
                    };
                }

                if (dryRun || changedWrites == 0)
                {
                    trans.RollBack();
                    return new
                    {
                        Success = true,
                        DryRun = dryRun,
                        InputCells = changes.Count,
                        Writes = merged.Writes.Count,
                        WillChange = changedWrites,
                        Results = results,
                        Message = changedWrites == 0
                            ? "所有格都已是目標值，不需要寫入（試寫後已回復，模型未變更）。"
                            : $"dryRun：試寫後已回復。{changedWrites} 個（目標, 參數）會變更；After 是 Revit 實際接受後的顯示值。確認後以 dryRun=false 寫入。"
                    };
                }

                TransactionStatus st = trans.Commit();
                if (st != TransactionStatus.Committed)
                    return new { Success = false, RolledBack = true, TransactionStatus = st.ToString(), Message = $"交易未提交（狀態 {st}），模型未變更。" };
            }

            return new
            {
                Success = true,
                DryRun = false,
                Committed = true,
                InputCells = changes.Count,
                Writes = merged.Writes.Count,
                Changed = changedWrites,
                Results = results,
                Message = $"已在單一交易寫入並提交 {changedWrites} 個（目標, 參數）。可用 Revit 復原一次撤銷。"
            };
        }

        private static string TC2NormalizeValue(JToken v)
        {
            switch (v.Type)
            {
                case JTokenType.Boolean: return v.Value<bool>() ? "true" : "false";
                case JTokenType.Integer: return v.Value<long>().ToString(CultureInfo.InvariantCulture);
                case JTokenType.Float: return v.Value<double>().ToString("R", CultureInfo.InvariantCulture);
                default: return ParameterChangeMerger.ValueKey(v.ToString());
            }
        }
    }
}
