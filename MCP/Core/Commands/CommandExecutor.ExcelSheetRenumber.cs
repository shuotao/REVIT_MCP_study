using System;
using System.Collections.Generic;
using System.Globalization;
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
    /// Wave T-A (experimental): update_excel_cells (#170) and apply_sheet_renumber_map (#172).
    /// Pure logic lives in ExcelCellUpdate.cs / SheetRenumberPlan.cs (offline-tested).
    /// </summary>
    public partial class CommandExecutor
    {
        // ------------------------------------------------------------------ update_excel_cells

        /// <summary>
        /// Writes into a user's existing .xlsx. Never touches the Revit model (no Transaction).
        /// dryRun defaults to true. See ExcelCellUpdater.Execute for the safety rules.
        /// </summary>
        private object UpdateExcelCells(JObject parameters)
        {
            var req = new ExcelCellUpdateRequest
            {
                FilePath = parameters["filePath"]?.Value<string>(),
                SheetName = parameters["sheetName"]?.Value<string>(),
                KeyColumn = parameters["keyColumn"]?.Value<string>(),
                DryRun = parameters["dryRun"]?.Type == JTokenType.Boolean ? parameters["dryRun"].Value<bool>() : true,
                MarkChanges = parameters["markChanges"]?.Type == JTokenType.Boolean ? parameters["markChanges"].Value<bool>() : true,
            };

            if (parameters["updates"] is JArray arr)
            {
                foreach (var t in arr)
                {
                    if (!(t is JObject o))
                    {
                        req.Updates.Add(new ExcelCellUpdateItem { Key = "", Column = "", Value = null });
                        continue;
                    }
                    req.Updates.Add(new ExcelCellUpdateItem
                    {
                        Key = TokenToKey(o["key"]),
                        Column = o["column"]?.Type == JTokenType.String ? o["column"].Value<string>() : (o["column"]?.ToString() ?? ""),
                        Value = TokenToCellValue(o["value"]),
                    });
                }
            }

            return ExcelCellUpdater.Execute(req, DateTime.Now);
        }

        private static string TokenToKey(JToken t)
        {
            if (t == null || t.Type == JTokenType.Null) return "";
            if (t.Type == JTokenType.Integer || t.Type == JTokenType.Float)
                return ExcelCellUpdater.KeyText(t.Value<double>());
            return t.Value<string>() ?? "";
        }

        /// <summary>number → double, string → string, anything else → null (reported as an error).</summary>
        private static object TokenToCellValue(JToken t)
        {
            if (t == null) return null;
            switch (t.Type)
            {
                case JTokenType.Integer:
                case JTokenType.Float:
                    return t.Value<double>();
                case JTokenType.String:
                    return t.Value<string>();
                default:
                    return null;
            }
        }

        // ------------------------------------------------------------------ apply_sheet_renumber_map

        /// <summary>
        /// Renumbers sheets from an explicit {sheetId, newNumber} map in one TransactionGroup:
        /// phase 1 moves every changing sheet to a temporary number, phase 2 sets the final number,
        /// so A↔B swaps work. Conflicts / residue / invalid input → nothing is written.
        /// </summary>
        private object ApplySheetRenumberMap(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            bool dryRun = parameters["dryRun"]?.Type == JTokenType.Boolean ? parameters["dryRun"].Value<bool>() : true;
            string tempSuffix = parameters["tempSuffix"]?.Type == JTokenType.String
                ? parameters["tempSuffix"].Value<string>()
                : SheetRenumberPlanner.DefaultTempSuffix;

            var inputErrors = new List<string>();
            var mappings = new List<SheetRenumberMapping>();
            if (parameters["mappings"] is JArray arr)
            {
                int i = 0;
                foreach (var t in arr)
                {
                    i++;
                    var o = t as JObject;
                    var idTok = o?["sheetId"];
                    if (idTok == null || idTok.Type != JTokenType.Integer)
                    {
                        inputErrors.Add($"mappings 第 {i} 筆缺少整數 sheetId");
                        continue;
                    }
                    mappings.Add(new SheetRenumberMapping
                    {
                        SheetId = idTok.Value<long>(),
                        NewNumber = o["newNumber"]?.Type == JTokenType.String ? o["newNumber"].Value<string>() : null,
                    });
                }
            }

            var sheets = new FilteredElementCollector(doc)
                .OfClass(typeof(ViewSheet))
                .Cast<ViewSheet>()
                .Select(s => new SheetRenumberSheet
                {
                    Id = (long)s.Id.GetIdValue(),
                    Number = s.SheetNumber,
                    Name = s.Name,
                    IsPlaceholder = s.IsPlaceholder,
                })
                .ToList();

            var plan = SheetRenumberPlanner.Plan(sheets, mappings, tempSuffix);
            plan.Errors.InsertRange(0, inputErrors);

            var preview = new
            {
                Changes = plan.Changes.Select(c => new { c.SheetId, c.SheetName, c.OldNumber, c.NewNumber, c.IsPlaceholder }).ToList(),
                Unchanged = plan.Unchanged.Select(c => new { c.SheetId, c.SheetName, c.OldNumber, c.IsPlaceholder }).ToList(),
                Conflicts = plan.Conflicts.Select(c => new
                {
                    c.Kind,
                    c.Number,
                    c.MappedSheetIds,
                    c.OccupantId,
                    c.OccupantNumber,
                    c.OccupantName,
                    c.OccupantIsPlaceholder,
                }).ToList(),
                Residue = plan.Residue.Select(s => new { s.Id, s.Number, s.Name, s.IsPlaceholder }).ToList(),
                plan.Errors,
            };

            if (!plan.CanWrite)
            {
                string why = plan.Residue.Count > 0
                    ? $"專案中已有 {plan.Residue.Count} 張圖紙的圖號含暫存標記「{tempSuffix}」（先前中斷的殘留），請先處理後再執行"
                    : plan.Conflicts.Count > 0
                        ? $"有 {plan.Conflicts.Count} 個目標圖號衝突（對照表內重複，或被不在對照表內的圖紙佔用，含佔位圖紙）"
                        : "對照表有錯誤";
                return new
                {
                    Success = false,
                    DryRun = dryRun,
                    Written = false,
                    Message = why + "；未寫入任何圖號。",
                    Preview = preview,
                };
            }

            if (dryRun)
            {
                return new
                {
                    Success = true,
                    DryRun = true,
                    Written = false,
                    Message = plan.Changes.Count == 0
                        ? "沒有需要變更的圖紙（全部新號等於現號）。"
                        : $"預覽：{plan.Changes.Count} 張圖紙將改號、{plan.Unchanged.Count} 張不變。未修改模型；確認後以 dryRun=false 寫入（單一 TransactionGroup，可一次復原）。",
                    Preview = preview,
                };
            }

            if (plan.Changes.Count == 0)
            {
                return new
                {
                    Success = true,
                    DryRun = false,
                    Written = false,
                    Message = "沒有需要變更的圖紙（全部新號等於現號），未開啟交易。",
                    Preview = preview,
                };
            }

            SheetRenumberPlanner.AssignTempNumbers(plan.Changes, tempSuffix,
                () => Guid.NewGuid().ToString("N").Substring(0, 6));

            string failure = null;
            using (var tg = new TransactionGroup(doc, "依對照表重編圖號"))
            {
                tg.Start();
                try
                {
                    failure = RunRenumberPhase(doc, plan.Changes, "重編圖號：暫存", c => c.TempNumber);
                    if (failure == null)
                        failure = RunRenumberPhase(doc, plan.Changes, "重編圖號：最終", c => c.NewNumber);
                    if (failure == null)
                    {
                        foreach (var c in plan.Changes)
                        {
                            var s = doc.GetElement(ToSheetElementId(c.SheetId)) as ViewSheet;
                            if (s == null || !string.Equals(s.SheetNumber, c.NewNumber, StringComparison.Ordinal))
                            {
                                failure = $"回讀不符：sheetId {c.SheetId} 預期 {c.NewNumber}，實際 {s?.SheetNumber ?? "(找不到)"}";
                                break;
                            }
                        }
                    }

                    if (failure == null)
                    {
                        var st = tg.Assimilate();
                        if (st != TransactionStatus.Committed) failure = $"TransactionGroup.Assimilate 回傳 {st}";
                    }
                    else
                    {
                        tg.RollBack();
                    }
                }
                catch (Exception ex)
                {
                    failure = ex.Message;
                    if (tg.HasStarted() && !tg.HasEnded()) tg.RollBack();
                }
            }

            if (failure != null)
            {
                return new
                {
                    Success = false,
                    DryRun = false,
                    Written = false,
                    Message = $"重編失敗，整批已回滾：{failure}",
                    Preview = preview,
                };
            }

            return new
            {
                Success = true,
                DryRun = false,
                Written = true,
                ChangedCount = plan.Changes.Count,
                UnchangedCount = plan.Unchanged.Count,
                Message = $"已重編 {plan.Changes.Count} 張圖紙（單一復原步驟，可一次 Undo 還原）。請以 get_all_sheets 回讀確認。",
                Preview = preview,
            };
        }

        /// <summary>One phase in its own Transaction. Returns null on success, else the reason (transaction rolled back).</summary>
        private static string RunRenumberPhase(Document doc, List<SheetRenumberChange> changes, string name, Func<SheetRenumberChange, string> numberOf)
        {
            using (var t = new Transaction(doc, name))
            {
                t.Start();
                foreach (var c in changes)
                {
                    var sheet = doc.GetElement(ToSheetElementId(c.SheetId)) as ViewSheet;
                    if (sheet == null)
                    {
                        t.RollBack();
                        return $"找不到 sheetId {c.SheetId}";
                    }
                    try
                    {
                        sheet.SheetNumber = numberOf(c);
                    }
                    catch (Exception ex)
                    {
                        t.RollBack();
                        return $"{name}：sheetId {c.SheetId} 設為「{numberOf(c)}」失敗：{ex.Message}";
                    }
                }
                var status = t.Commit();
                if (status != TransactionStatus.Committed) return $"{name}：Transaction.Commit 回傳 {status}";
            }
            return null;
        }

        private static ElementId ToSheetElementId(long id)
        {
#if REVIT2025_OR_GREATER
            return ((IdType)id).ToElementId();
#else
            if (id < int.MinValue || id > int.MaxValue) return ElementId.InvalidElementId;
            return ((IdType)id).ToElementId();
#endif
        }
    }
}
