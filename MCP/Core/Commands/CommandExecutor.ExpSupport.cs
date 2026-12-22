#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace RevitMCP.Core
{
    // Shared helpers for the experimental interior-review / ceiling tools (harvested from the cwlin fork).
    // Copies of fork-private helpers under "Exp"-prefixed names so this wave does not depend on, or collide
    // with, the same helpers harvested elsewhere (RfaFamily.cs / RoomFilledRegions.cs).
    public partial class CommandExecutor
    {
        /// <summary>將每圈轉成折線（弧線細分），移除短於 minM（公尺）的邊與共線點，重建為閉合 CurveLoop。</summary>
        private static List<CurveLoop> ExpCleanLoops(List<CurveLoop> loops, double minM)
        {
            double tol = minM / 0.3048;
            var result = new List<CurveLoop>();
            foreach (var loop in loops)
            {
                var pts = new List<XYZ>();
                foreach (Curve c in loop)
                {
                    var t = c.Tessellate();
                    for (int i = 0; i < t.Count - 1; i++) pts.Add(new XYZ(t[i].X, t[i].Y, 0));
                }
                // 去除過近點
                var clean = new List<XYZ>();
                foreach (var p in pts)
                    if (clean.Count == 0 || clean[clean.Count - 1].DistanceTo(p) >= tol) clean.Add(p);
                while (clean.Count > 2 && clean[0].DistanceTo(clean[clean.Count - 1]) < tol) clean.RemoveAt(clean.Count - 1);
                // 去除共線點
                bool changed = true;
                while (changed && clean.Count > 3)
                {
                    changed = false;
                    for (int i = 0; i < clean.Count; i++)
                    {
                        XYZ a = clean[(i - 1 + clean.Count) % clean.Count], b = clean[i], c = clean[(i + 1) % clean.Count];
                        double cross = (b - a).CrossProduct(c - b).Z;
                        if (Math.Abs(cross) / Math.Max((c - a).GetLength(), 1e-9) < tol * 0.2) { clean.RemoveAt(i); changed = true; break; }
                    }
                }
                if (clean.Count < 3) continue;
                var cl = new CurveLoop();
                for (int i = 0; i < clean.Count; i++) cl.Append(Line.CreateBound(clean[i], clean[(i + 1) % clean.Count]));
                result.Add(cl);
            }
            return result;
        }

        /// <summary>每圈往自身內側偏移 dM（公尺），使內外圈接觸點分開。</summary>
        private static List<CurveLoop> ExpShrinkLoops(List<CurveLoop> loops, double dM)
        {
            double d = dM / 0.3048;
            var result = new List<CurveLoop>();
            foreach (var loop in loops)
            {
                double a0 = Math.Abs(ExpLoopArea(loop));
                CurveLoop best = null;
                foreach (double s in new[] { d, -d })
                {
                    try
                    {
                        var off = CurveLoop.CreateViaOffset(loop, s, XYZ.BasisZ);
                        if (Math.Abs(ExpLoopArea(off)) < a0) { best = off; break; }
                    }
                    catch { }
                }
                result.Add(best ?? loop);
            }
            return result;
        }

        private static double ExpLoopArea(CurveLoop loop)
        {
            var pts = new List<XYZ>();
            foreach (Curve c in loop) { var t = c.Tessellate(); for (int i = 0; i < t.Count - 1; i++) pts.Add(t[i]); }
            double s = 0;
            for (int i = 0; i < pts.Count; i++) { var p = pts[i]; var q = pts[(i + 1) % pts.Count]; s += p.X * q.Y - q.X * p.Y; }
            return s / 2;
        }

        /// <summary>
        /// 交易失敗預處理器：Warning 記錄後刪除；有任何 Error 時記錄訊息並回傳 ProceedWithRollBack，
        /// 讓交易靜默復原（不跳 Revit 對話框），呼叫端以 Commit 狀態判斷是否被復原。
        /// （SilentFailuresPreprocessor 遇 Error 只記 log 並 Continue，Error 仍會交給 Revit UI 跳出對話框。）
        /// </summary>
        private sealed class ExpRollbackOnErrorPreprocessor : IFailuresPreprocessor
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
                    Logger.Error($"[ExpRollbackOnErrorPreprocessor] 交易「{accessor.GetTransactionName()}」有錯誤，已復原：{string.Join(" | ", Errors)}");
                    return FailureProcessingResult.ProceedWithRollBack;
                }
                return FailureProcessingResult.Continue;
            }
        }

        /// <summary>為交易套用 ExpRollbackOnErrorPreprocessor（交易尚未 Start 前呼叫），回傳該預處理器以讀取錯誤</summary>
        private static ExpRollbackOnErrorPreprocessor ExpUseRollbackOnError(Transaction t)
        {
            var failures = new ExpRollbackOnErrorPreprocessor();
            var fho = t.GetFailureHandlingOptions();
            fho.SetFailuresPreprocessor(failures);
            fho.SetClearAfterRollback(true);
            t.SetFailureHandlingOptions(fho);
            return failures;
        }

        /// <summary>把預處理器記錄到的 Revit 錯誤訊息組成「：訊息」字串；沒有則回傳空字串</summary>
        private static string ExpFailureText(ExpRollbackOnErrorPreprocessor failures)
        {
            return failures != null && failures.Errors.Count > 0 ? "：" + string.Join("；", failures.Errors) : string.Empty;
        }

    }
}
