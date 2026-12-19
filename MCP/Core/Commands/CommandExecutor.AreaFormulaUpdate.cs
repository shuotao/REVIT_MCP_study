using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;

// Revit 2025+ ElementId: int → long
#if REVIT2025_OR_GREATER
using IdType = System.Int64;
#else
using IdType = System.Int32;
#endif

namespace RevitMCP.Core
{
    /// <summary>
    /// 把重新列出的計算式寫回 Area 的文字參數。計算與核對完全沿用 CommandExecutor.AreaCalculationCheck.cs，
    /// 這裡只決定哪些能寫，並在單一交易中寫入：全部成功或全部不寫。
    /// 方法定義於 domain/permit-floor-area-formula.md 第 10.6 節。
    /// </summary>
    public partial class CommandExecutor
    {
        private object UpdateAreaFormulas(JObject parameters)
        {
            bool dryRun = parameters["dryRun"]?.Value<bool?>() ?? true;
            bool overwriteUnrecognized = parameters["overwriteUnrecognized"]?.Value<bool?>() ?? false;
            bool matchPieces = parameters["matchPieces"]?.Value<bool?>() ?? false;
            string expectedPlanId = parameters["planId"]?.Value<string>()?.Trim();
            if (string.IsNullOrWhiteSpace(parameters["formulaParameter"]?.Value<string>()))
                throw new Exception("必須指定 formulaParameter（要寫入的 Area 文字參數名稱）。");
            if (!dryRun && string.IsNullOrEmpty(expectedPlanId))
                throw new Exception("dryRun=false 時必須帶 planId：先以 dryRun=true 預覽，確認後把回傳的 PlanId 帶回來。");

            AreaCalculationRequest request = ReadAreaCalculationRequest(parameters);
            Document doc = request.Doc;
            string parameterName = request.FormulaParameter;
            string totalParameter = parameters["totalParameter"]?.Value<string>()?.Trim();
            if (totalParameter == "") totalParameter = null;
            List<string> referenceParameters = ReadNameArray(parameters, "referenceParameters");
            if (totalParameter == parameterName || referenceParameters.Contains(parameterName))
                throw new Exception("totalParameter 與 referenceParameters 不能和 formulaParameter 是同一個參數。");
            foreach (string name in referenceParameters.Concat(totalParameter == null ? new string[0] : new[] { totalParameter }))
                if (request.Targets.All(a => a.LookupParameter(name) == null))
                    throw new Exception($"所有 Area 都沒有名為「{name}」的參數，請確認名稱。");

            // 1. 逐條決定
            List<AreaFormulaDecision> decisions = DecideAreaFormulas(request, totalParameter, overwriteUnrecognized, matchPieces);
            List<AreaParameterWrite> writes = decisions.SelectMany(d => d.Writes).ToList();
            int totalChangeCount = writes.Count(w => w.NewM2.HasValue), outdatedReferences = 0;
            Dictionary<string, int> counts = decisions.GroupBy(d => d.Action).ToDictionary(g => g.Key, g => g.Count());
            var items = new List<object>();
            foreach (AreaFormulaDecision decision in decisions)
            {
                ExistingFormulaCheck formula = decision.Formula;
                // 只核對、不寫入的參數：結尾「=合計」與新合計不同就提醒
                var outdated = new List<object>();
                if (decision.NewTotalM2.HasValue)
                    foreach (string name in referenceParameters)
                        foreach (string text in decision.Areas.Select(a => a.LookupParameter(name)?.AsString()).Distinct())
                        {
                            decimal? stated = AreaFormulaPlan.StatedTotal(text);
                            if (stated == decision.NewTotalM2) continue;
                            outdated.Add(new { Parameter = name, Text = text, StatedM2 = stated });
                        }
                if (outdated.Count > 0) outdatedReferences++;
                items.Add(new
                {
                    formula.Scope,
                    decision.Action,
                    formula.Status,
                    formula.AreaIds,
                    OldFormula = formula.ExistingFormula,
                    NewFormula = formula.ProposedFormula,
                    formula.RevitAreaM2,
                    decision.NewTotalM2,
                    Totals = totalParameter == null ? null : decision.Totals,
                    OutdatedReferences = outdated.Count == 0 ? null : outdated,
                    Reasons = decision.Reasons.Count > 0 ? decision.Reasons : formula.Detail == null ? null : new List<string> { formula.Detail }
                });
            }

            // 2. 代碼涵蓋「寫到哪裡、原本是什麼、要改成什麼」，任何一項變了就不是使用者看過的那份預覽
            string planId = AreaFormulaPlan.Id(new[] { request.View.UniqueId, parameterName, totalParameter }
                .Concat(writes.SelectMany(w => new[] { w.Area.UniqueId, w.Parameter, w.OldText, w.NewText })));
            bool written = false;
            var unverified = new List<IdType>();
            if (!dryRun)
            {
                if (!string.Equals(planId, expectedPlanId, StringComparison.OrdinalIgnoreCase))
                    throw new Exception("預覽之後模型或設定已經改變，未寫入任何內容。請重新以 dryRun=true 預覽並確認。");
                if (writes.Count > 0)
                {
                    WriteAreaFormulas(doc, writes);
                    written = true;
                    unverified = writes.Where(w => !w.IsApplied()).Select(w => w.Area.Id.GetIdValue()).Distinct().ToList();
                }
            }

            Func<string, int> count = action => counts.ContainsKey(action) ? counts[action] : 0;
            int skipped = count(AreaFormulaPlan.Blocked) + count(AreaFormulaPlan.NeedsConfirmation);
            string scale = $"{count(AreaFormulaPlan.Write)} 條計算式"
                           + (totalParameter == null ? "" : $"、{totalChangeCount} 個「{totalParameter}」")
                           + $"（{writes.Select(w => w.Area.Id).Distinct().Count()} 個 Area）";
            return new
            {
                DryRun = dryRun,
                Written = written,
                PlanId = planId,
                Message = (written ? $"已更新 {scale}，可在 Revit 一次復原。"
                           : writes.Count == 0 ? "沒有需要寫入的內容。未修改模型。"
                           : $"預覽：將更新 {scale}。未修改模型。")
                          + $"計算式維持不變 {count(AreaFormulaPlan.Keep)} 條。"
                          + (outdatedReferences > 0 ? $"提醒：{outdatedReferences} 條的 {string.Join("、", referenceParameters)} 合計與新列式不同，本工具不會更新它。" : "")
                          + (skipped > 0 ? $"另有 {skipped} 條沒有寫入，原因見 Items。" : "")
                          + (request.Hidden.Count > 0 ? $"同樓層有 {request.Hidden.Count} 個 Area 不在此視圖中，未處理。" : "")
                          + (unverified.Count > 0 ? $"警告：{unverified.Count} 個 Area 寫入後讀回的內容不同，可能被其他外掛改寫。" : ""),
                ViewId = request.View.Id.GetIdValue(),
                ViewName = request.View.Name,
                FormulaParameter = parameterName,
                TotalParameter = totalParameter,
                CutStyle = request.CutStyle,
                ActionSummary = counts,
                AreaCountToWrite = writes.Select(w => w.Area.Id).Distinct().Count(),
                TotalChangeCount = totalChangeCount,
                OutdatedReferenceCount = outdatedReferences,
                ReadBackMismatchIds = unverified,
                NotInView = request.Hidden.Select(a => new { ElementId = a.Id.GetIdValue(), a.Number, Name = AreaDisplayName(a) }).ToList(),
                Items = items
            };
        }

        /// <summary>一條計算式（一個範圍）的處理決定，以及要寫入的尺寸列式與數值合計。</summary>
        private sealed class AreaFormulaDecision
        {
            public ExistingFormulaCheck Formula;
            public List<Area> Areas;
            public List<string> Reasons;
            public string Action;
            public decimal? NewTotalM2;
            public List<object> Totals;
            public List<AreaParameterWrite> Writes;
        }

        /// <summary>
        /// 逐條決定尺寸列式與數值合計要不要寫。同一條計算式只要有一個 Area 不能寫，整條都不寫，避免同一範圍出現兩種內容。
        /// </summary>
        private static List<AreaFormulaDecision> DecideAreaFormulas(AreaCalculationRequest request, string totalParameter,
            bool overwriteUnrecognized, bool matchPieces)
        {
            Document doc = request.Doc;
            string parameterName = request.FormulaParameter;
            var hiddenScopes = new HashSet<string>(request.Hidden.Select(request.ScopeOf));
            var decisions = new List<AreaFormulaDecision>();
            foreach (ExistingFormulaCheck formula in CheckExistingFormulas(request))
            {
                List<Area> areas = formula.AreaIds.Select(id => (Area)doc.GetElement(id.ToElementId())).ToList();
                List<string> reasons = FormulaBlockReasons(request, formula, areas, hiddenScopes);
                if (totalParameter != null) reasons.AddRange(TotalParameterProblems(areas, totalParameter));
                string action = AreaFormulaPlan.Decide(formula.Status, reasons.Count > 0, overwriteUnrecognized);
                decimal? newTotal = formula.ProposedFormula == null ? (decimal?)null : areas.Sum(a => request.Check(a).Formula.TotalM2);
                // 算式本身沒過期，但切法不同時合計可能差 0.01；各 Area 的合計要加得回算式，只好一起換
                if (action == AreaFormulaPlan.Keep && totalParameter != null && formula.StatedM2 != newTotal)
                {
                    action = AreaFormulaPlan.Write;
                    formula.Detail = $"既有計算式正確，但合計 {formula.StatedM2} 與各 Area 列式合計 {newTotal} 不同，改寫成一致的切法。";
                }
                // 圖上的編號是「第幾項」，要畫切線時各項順序必須與切塊一致
                if (action == AreaFormulaPlan.Keep && matchPieces
                    && !AreaDecomposer.SameTerms(formula.ExistingFormula, formula.ProposedFormula, request.LengthDecimals, request.AreaDecimals))
                {
                    action = AreaFormulaPlan.Write;
                    formula.Detail = "既有計算式正確，但切法或順序與目前的切塊不同，改寫後圖上編號才對得上。";
                }
                if (action == AreaFormulaPlan.Blocked && reasons.Count == 0) reasons.Add($"狀態 {formula.Status} 不支援寫入。");
                var writes = new List<AreaParameterWrite>();
                if (action == AreaFormulaPlan.Write)
                    writes.AddRange(areas.Select(a => new AreaParameterWrite
                    {
                        Area = a, Parameter = parameterName, OldText = a.LookupParameter(parameterName).AsString(), NewText = formula.ProposedFormula
                    }));

                // 數值合計：算式要寫或維持不變的都核對；被擋下或待確認的範圍完全不碰
                var totals = new List<object>();
                if (totalParameter != null && (action == AreaFormulaPlan.Write || action == AreaFormulaPlan.Keep))
                    foreach (Area area in areas)
                    {
                        Parameter parameter = area.LookupParameter(totalParameter);
                        decimal value = request.Check(area).Formula.TotalM2;
                        double? oldM2 = parameter.HasValue ? ReadAreaNumberM2(parameter) : (double?)null;
                        bool change = !oldM2.HasValue || Math.Abs(oldM2.Value - (double)value) > 1e-6;
                        if (change)
                        {
                            writes.Add(new AreaParameterWrite
                            {
                                Area = area, Parameter = totalParameter, NewM2 = (double)value,
                                OldText = oldM2?.ToString("R", CultureInfo.InvariantCulture),
                                NewText = value.ToString(CultureInfo.InvariantCulture)
                            });
                        }
                        totals.Add(new
                        {
                            ElementId = area.Id.GetIdValue(),
                            OldM2 = oldM2.HasValue ? Math.Round(oldM2.Value, 4) : (double?)null,
                            NewM2 = value,
                            Change = change
                        });
                    }
                decisions.Add(new AreaFormulaDecision
                {
                    Formula = formula, Areas = areas, Reasons = reasons, Action = action, NewTotalM2 = newTotal, Totals = totals, Writes = writes
                });
            }
            return decisions;
        }

        /// <summary>這條計算式不能寫的所有原因；空清單代表可以寫。</summary>
        private static List<string> FormulaBlockReasons(AreaCalculationRequest request, ExistingFormulaCheck formula, List<Area> areas,
            HashSet<string> hiddenScopes)
        {
            var reasons = new List<string>();
            foreach (AreaCheckOutcome outcome in areas.Select(request.Check))
                reasons.AddRange(outcome.Errors.Select(e => $"{outcome.Name}：{e}"));
            if (formula.ProposedFormula == null)
            {
                if (reasons.Count == 0) reasons.Add("無法列出計算式。");
            }
            else
            {
                AreaDecomposer.ParsedFormula parsed = AreaDecomposer.ParseFormula(formula.ProposedFormula, request.LengthDecimals, request.AreaDecimals);
                if (parsed.Status != "ok" || parsed.StatedTotalM2 != parsed.RecomputedTotalM2)
                    reasons.Add("新計算式重新讀回後算不攏。");
            }
            if (request.FormulaScope.Any(name => areas.Any(a => AreaParameterText(a, name) == BlankParameterText)))
                reasons.Add("分組參數是空白的，無法確定這些 Area 是否該合寫一條。");
            if (hiddenScopes.Contains(request.ScopeOf(areas[0])))
                reasons.Add("同一範圍有 Area 不在此視圖中，列出的計算式會不完整。");

            foreach (Area area in areas)
            {
                string label = $"Area {area.Id.GetIdValue()}";
                IList<Parameter> matches = area.GetParameters(request.FormulaParameter);
                if (matches.Count != 1)
                    reasons.Add(matches.Count == 0
                        ? $"{label} 沒有「{request.FormulaParameter}」參數。"
                        : $"{label} 有 {matches.Count} 個同名的「{request.FormulaParameter}」參數，無法確定要寫哪一個。");
                else if (matches[0].StorageType != StorageType.String)
                    reasons.Add($"{label} 的「{request.FormulaParameter}」不是文字參數。");
                else if (matches[0].IsReadOnly)
                    reasons.Add($"{label} 的「{request.FormulaParameter}」是唯讀的。");

                string owner;
                if (request.Doc.IsWorkshared
                    && WorksharingUtils.GetCheckoutStatus(request.Doc, area.Id, out owner) == CheckoutStatus.OwnedByOtherUser)
                    reasons.Add($"{label} 目前由 {owner} 借出，無法修改。");
            }
            return reasons;
        }

        /// <summary>一個要寫入的參數值。NewM2 有值時是數值參數，否則是文字參數。</summary>
        private sealed class AreaParameterWrite
        {
            public Area Area;
            public string Parameter, OldText, NewText;
            public double? NewM2;

            public bool Apply()
            {
                Parameter parameter = Area.LookupParameter(Parameter);
                return NewM2.HasValue
                    ? parameter.Set(IsAreaSpec(parameter) ? NewM2.Value / SquareFeetToSquareMeters : NewM2.Value)
                    : parameter.Set(NewText);
            }

            public bool IsApplied()
            {
                Parameter parameter = Area.LookupParameter(Parameter);
                return NewM2.HasValue ? Math.Abs(ReadAreaNumberM2(parameter) - NewM2.Value) <= 1e-6 : parameter.AsString() == NewText;
            }
        }

        private const double SquareFeetToSquareMeters = FeetToMm * FeetToMm / 1e6;

        private static bool IsAreaSpec(Parameter parameter) => parameter.Definition.GetDataType() == SpecTypeId.Area;

        /// <summary>面積型參數換算成 m²；一般數字型參數視為已經是 m²。</summary>
        private static double ReadAreaNumberM2(Parameter parameter) =>
            parameter.AsDouble() * (IsAreaSpec(parameter) ? SquareFeetToSquareMeters : 1.0);

        private static List<string> TotalParameterProblems(List<Area> areas, string name)
        {
            var reasons = new List<string>();
            foreach (Area area in areas)
            {
                string label = $"Area {area.Id.GetIdValue()} 的「{name}」";
                IList<Parameter> matches = area.GetParameters(name);
                if (matches.Count != 1) reasons.Add(matches.Count == 0 ? $"{label}不存在。" : $"{label}有 {matches.Count} 個同名參數。");
                else if (matches[0].StorageType != StorageType.Double
                         || !(IsAreaSpec(matches[0]) || matches[0].Definition.GetDataType() == SpecTypeId.Number))
                    reasons.Add($"{label}不是面積或數字參數。");
                else if (matches[0].IsReadOnly) reasons.Add($"{label}是唯讀的。");
            }
            return reasons;
        }

        private static void WriteAreaFormulas(Document doc, List<AreaParameterWrite> writes)
        {
            if (doc.IsReadOnly) throw new Exception("文件是唯讀的，無法寫入。");
            using (Transaction trans = TransactionHelper.Begin(doc, "更新面積計算列式"))
            {
                trans.Start();
                try
                {
                    foreach (AreaParameterWrite write in writes)
                        if (!write.Apply())
                            throw new Exception($"Area {write.Area.Id.GetIdValue()} 的「{write.Parameter}」拒絕寫入。");
                    TransactionHelper.CommitOrThrow(trans);
                }
                catch (Exception ex)
                {
                    if (trans.GetStatus() == TransactionStatus.Started) trans.RollBack();
                    throw new Exception($"更新計算式失敗，已全部還原，沒有寫入任何內容: {ex.Message}", ex);
                }
            }
        }
    }
}
