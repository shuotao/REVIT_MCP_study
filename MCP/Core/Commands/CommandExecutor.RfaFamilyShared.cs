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
    /// 實驗性 rfa_* 工具（CommandExecutor.RfaFamily4..15.cs）共用的輔助函式。
    /// 內容抽自 fork 對 RfaFamily.cs / RfaFamily3.cs 的修改；為了不動到 10 個穩定 rfa_* 工具的行為，
    /// 這裡只放「新增」的 helper，穩定工具的程式碼維持原樣。
    /// </summary>
    public partial class CommandExecutor
    {
        #region 交易失敗預處理 / 撓曲自檢 / 值比對

        /// <summary>
        /// 交易失敗預處理器：Warning 記錄後刪除；有任何 Error 時記錄訊息並回傳 ProceedWithRollBack，
        /// 讓交易靜默復原（不跳 Revit 對話框），呼叫端以 Commit 狀態判斷是否被復原。
        /// （SilentFailuresPreprocessor 遇 Error 只記 log 並 Continue，Error 仍會交給 Revit UI 跳出對話框。）
        /// </summary>
        private sealed class RfaRollbackOnErrorPreprocessor : IFailuresPreprocessor
        {
            public readonly List<string> Errors = new List<string>();
            public readonly List<string> Warnings = new List<string>();

            public FailureProcessingResult PreprocessFailures(FailuresAccessor accessor)
            {
                bool hasError = false;
                foreach (FailureMessageAccessor msg in accessor.GetFailureMessages())
                {
                    string text;
                    try { text = msg.GetDescriptionText(); } catch { text = "(無法讀取 Revit 失敗訊息)"; }
                    FailureSeverity sev;
                    try { sev = msg.GetSeverity(); } catch { sev = FailureSeverity.Error; }
                    if (sev == FailureSeverity.None) continue;
                    if (sev == FailureSeverity.Warning)
                    {
                        if (!Warnings.Contains(text)) Warnings.Add(text);
                        try { accessor.DeleteWarning(msg); } catch { }
                    }
                    else
                    {
                        if (!Errors.Contains(text)) Errors.Add(text);
                        hasError = true;
                    }
                }
                if (hasError)
                {
                    Logger.Error($"[RfaRollbackOnErrorPreprocessor] 交易「{accessor.GetTransactionName()}」有錯誤，已復原：{string.Join(" | ", Errors)}");
                    return FailureProcessingResult.ProceedWithRollBack;
                }
                return FailureProcessingResult.Continue;
            }
        }

        /// <summary>為交易套用 RfaRollbackOnErrorPreprocessor（交易尚未 Start 前呼叫），回傳該預處理器以讀取錯誤</summary>
        private static RfaRollbackOnErrorPreprocessor RfaUseRollbackOnError(Transaction t)
        {
            var failures = new RfaRollbackOnErrorPreprocessor();
            var fho = t.GetFailureHandlingOptions();
            fho.SetFailuresPreprocessor(failures);
            fho.SetClearAfterRollback(true);
            t.SetFailureHandlingOptions(fho);
            return failures;
        }

        /// <summary>把預處理器記錄到的 Revit 錯誤訊息組成「：訊息」字串；沒有則回傳空字串</summary>
        private static string RfaFailureText(RfaRollbackOnErrorPreprocessor failures)
        {
            return failures != null && failures.Errors.Count > 0 ? "：" + string.Join("；", failures.Errors) : string.Empty;
        }

        /// <summary>
        /// 撓曲自檢共用流程：在一個「一定復原」的交易群組內，以 RfaRollbackOnErrorPreprocessor 提交試驗值
        /// （Revit 若判定約束無法滿足，交易靜默復原、不跳對話框，並視為撓曲失敗、附上 Revit 訊息）；
        /// 提交成功後呼叫 measure 量測（只讀），最後整個群組 RollBack，試驗值絕不保留。
        /// 回傳 measure 的結果，或以 "FAILED" 開頭的失敗說明。
        /// </summary>
        private static string RfaRunFlexTrial(Document doc, string name, Action apply, Func<string> measure)
        {
            using (var tg = new TransactionGroup(doc, name))
            {
                try
                {
                    tg.Start();
                    using (var t = new Transaction(doc, name))
                    {
                        var failures = RfaUseRollbackOnError(t);
                        t.Start();
                        try
                        {
                            apply();
                        }
                        catch (Exception ex)
                        {
                            if (t.HasStarted() && !t.HasEnded()) t.RollBack();
                            return $"FAILED：設定試驗值時發生錯誤：{ex.Message}";
                        }
                        TransactionStatus st = t.Commit();
                        if (st != TransactionStatus.Committed || failures.Errors.Count > 0)
                            return $"FAILED：Revit 無法套用試驗值，交易已復原（{st}）{RfaFailureText(failures)}";
                    }
                    return measure();
                }
                catch (Exception ex)
                {
                    return $"FAILED：{ex.Message}";
                }
                finally
                {
                    try { if (tg.HasStarted() && !tg.HasEnded()) tg.RollBack(); }
                    catch (Exception ex) { Logger.Error($"[RfaRunFlexTrial] 交易群組「{name}」復原失敗：{ex.Message}"); }
                }
            }
        }

        /// <summary>
        /// 比對類型中參數的實際值與要求值（長度容差 0.01 mm、角度 0.001°）。
        /// actual 為讀回的值（與 RfaReadValue 相同單位）。
        /// </summary>
        private static bool RfaValueMatches(Document doc, FamilyType ft, FamilyParameter fp, JToken requested, out object actual)
        {
            actual = RfaReadValue(doc, ft, fp);
            if (requested == null || requested.Type == JTokenType.Null) return actual == null;
            if (actual == null) return false;
            try
            {
                ForgeTypeId spec = fp.Definition.GetDataType();
                switch (fp.StorageType)
                {
                    case StorageType.Double:
                    {
                        double want = requested.Value<double>();
                        double got = Convert.ToDouble(actual);
                        double tol = spec == SpecTypeId.Length ? 0.01
                                   : spec == SpecTypeId.Angle ? 0.001
                                   : 1e-5 * Math.Max(1.0, Math.Abs(want));
                        return Math.Abs(got - want) <= tol;
                    }
                    case StorageType.Integer:
                        if (actual is bool b)
                        {
                            bool wantB = requested.Type == JTokenType.Boolean ? requested.Value<bool>() : requested.Value<long>() != 0;
                            return b == wantB;
                        }
                        return Convert.ToInt64(actual) == (requested.Type == JTokenType.Boolean ? (requested.Value<bool>() ? 1 : 0) : requested.Value<long>());
                    case StorageType.String:
                        return string.Equals(Convert.ToString(actual), requested.Value<string>() ?? string.Empty, StringComparison.Ordinal);
                    case StorageType.ElementId:
                        if (requested.Type == JTokenType.Integer)
                        {
                            ElementId id = ft.AsElementId(fp);
                            return id != null && id.GetIdValue() == (IdType)requested.Value<long>();
                        }
                        return string.Equals(Convert.ToString(actual), requested.Value<string>(), StringComparison.Ordinal);
                    default:
                        return string.Equals(Convert.ToString(actual), requested.ToString(), StringComparison.Ordinal);
                }
            }
            catch
            {
                return false;
            }
        }

        #endregion

        #region 曲線約束（參考線／符號線共用）

        /// <summary>
        /// 把曲線元素（參考線或符號線）的 curve / start / end / center 約束到參考平面：
        /// 沒給 distanceParameter 就對齊鎖定，有給就標距離並掛參數。必須在交易內、Regenerate 之後呼叫。
        /// </summary>
        private static void RfaConstrainCurve(Document doc, FamilyManager fm, CurveElement mc, JArray cs,
                                              string noun, List<object> results, List<string> warnings)
        {
            if (cs == null) return;
            double tol = RfaMm(0.5);
            Curve g = mc.GeometryCurve;
            bool isArc = g is Arc;
            double zMax = Math.Max(g.GetEndPoint(0).Z, Math.Max(g.GetEndPoint(1).Z, g.Evaluate(0.5, true).Z));

            foreach (JObject c in cs.OfType<JObject>())
            {
                string target = (c["target"]?.Value<string>() ?? "curve").Trim().ToLowerInvariant();
                string pn = c["referencePlane"]?.Value<string>() ?? throw new Exception("constraints 每項需要 referencePlane");
                string dp = c["distanceParameter"]?.Value<string>();
                ReferencePlane rp = RfaFindRefPlane(doc, pn);
                XYZ n = rp.Normal.Normalize();
                XYZ o = rp.GetPlane().Origin;

                Reference r;
                XYZ at;
                XYZ perp = null, parallel = null;
                switch (target)
                {
                    case "curve":
                        if (isArc) throw new Exception("圓弧不能以 curve 對齊參考平面；請改用 center 或 start / end");
                        XYZ dir = ((Line)g).Direction.Normalize();
                        if (Math.Abs(dir.DotProduct(n)) > 1e-6) throw new Exception($"{noun}不平行於參考平面「{pn}」，無法以 curve 約束");
                        r = g.Reference; at = g.Evaluate(0.5, true); perp = dir;
                        break;
                    case "start":
                    case "end":
                        r = g.GetEndPointReference(target == "start" ? 0 : 1);
                        at = g.GetEndPoint(target == "start" ? 0 : 1);
                        if (isArc) parallel = ((Arc)g).Normal; else perp = ((Line)g).Direction;
                        break;
                    case "center":
                        if (!isArc) throw new Exception("只有圓弧有 center");
                        r = mc.CenterPointReference; at = ((Arc)g).Center; parallel = ((Arc)g).Normal;
                        break;
                    default:
                        throw new Exception($"不支援的 target「{target}」（可用: curve, start, end, center）");
                }
                if (r == null) throw new Exception($"取不到 {target} 的參考");

                double dist = Math.Abs((at - o).DotProduct(n));
                if (!string.IsNullOrEmpty(dp))
                {
                    FamilyParameter fp = RfaFindParam(fm, dp) ?? throw new Exception($"找不到族群參數「{dp}」");
                    double want = fm.CurrentType?.AsDouble(fp) ?? -1;
                    if (Math.Abs(want - dist) > tol)
                        throw new Exception($"{target} 到「{pn}」的距離是 {RfaToMm(dist)} mm，但參數「{dp}」是 {RfaToMm(want)} mm");
                }
                else if (dist > tol)
                    throw new Exception($"{target} 不在參考平面「{pn}」上（相距 {RfaToMm(dist)} mm），要對齊請先讓它落在平面上，否則給 distanceParameter");

                View view = RfaPickConstraintView(doc, n, perp, parallel, c["viewName"]?.Value<string>());
                string note = RfaEnsurePlanShows(doc, view, zMax);
                if (note != null && !warnings.Contains(note)) warnings.Add(note);

                try
                {
                    if (string.IsNullOrEmpty(dp))
                    {
                        Dimension al = doc.FamilyCreate.NewAlignment(view, rp.GetReference(), r);
                        al.IsLocked = true;
                        results.Add(new { target, kind = "align", referencePlane = pn, id = al.Id.GetIdValue(), view = view.Name });
                    }
                    else
                    {
                        XYZ side = view.ViewDirection.Normalize().CrossProduct(n).Normalize();
                        XYZ basePt = at + side * RfaMm(200);
                        double sP = o.DotProduct(n), sB = basePt.DotProduct(n);
                        XYZ a = basePt + n * (Math.Min(sP, sB) - sB - RfaMm(50));
                        XYZ b = basePt + n * (Math.Max(sP, sB) - sB + RfaMm(50));
                        var refs = new ReferenceArray();
                        refs.Append(rp.GetReference());
                        refs.Append(r);
                        Dimension d = doc.FamilyCreate.NewDimension(view, Line.CreateBound(a, b), refs);
                        d.FamilyLabel = RfaFindParam(fm, dp);
                        results.Add(new { target, kind = "distance", referencePlane = pn, label = dp, id = d.Id.GetIdValue(), view = view.Name });
                    }
                }
                catch (Exception ex)
                {
                    throw new Exception($"約束 {target} →「{pn}」失敗（視圖「{view.Name}」）：{ex.Message}");
                }
            }
        }

        #endregion
    }
}
