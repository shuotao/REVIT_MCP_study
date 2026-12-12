using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace RevitMCP.Core
{
    /// <summary>
    /// 計算式寫回的決策（純運算、無 Revit 依賴，可離線測試）。
    /// 規則定義於 domain/permit-floor-area-formula.md 第 10.6 節。
    /// </summary>
    internal static class AreaFormulaPlan
    {
        internal const string Write = "write";
        internal const string Keep = "keep";
        internal const string Blocked = "blocked";
        internal const string NeedsConfirmation = "needs-confirmation";

        /// <summary>
        /// 一條計算式該怎麼處理。只有認得的狀態才會寫入；未來新增的狀態落在 blocked，不會被默默覆蓋。
        /// </summary>
        internal static string Decide(string status, bool hasBlockReason, bool overwriteUnrecognized)
        {
            if (hasBlockReason) return Blocked;
            switch (status)
            {
                case "current":
                    return Keep;
                case "stale":
                case "lengths-changed":
                case "inconsistent":
                case "empty":
                    return Write;
                // 內容可能是人寫的備註，或涵蓋範圍設定錯誤；覆蓋前要有人看過
                case "unparsable":
                case "conflicting":
                    return overwriteUnrecognized ? Write : NeedsConfirmation;
                default:
                    return Blocked;
            }
        }

        /// <summary>取出文字結尾「=合計」的數字；沒有就回傳 null。不檢查前面的內容。</summary>
        internal static decimal? StatedTotal(string text)
        {
            Match match = Regex.Match(text ?? "", @"[=＝]\s*([0-9]+(?:\.[0-9]+)?)\s*$");
            decimal value;
            return match.Success && decimal.TryParse(match.Groups[1].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value)
                ? value : (decimal?)null;
        }

        /// <summary>
        /// 預覽內容的代碼。寫入時重算一次，不同就代表預覽之後模型或設定變了。
        /// 每欄前面加長度，避免不同的欄位切法串成同一段文字。
        /// </summary>
        internal static string Id(IEnumerable<string> fields)
        {
            var text = new StringBuilder();
            foreach (string field in fields) text.Append((field ?? "").Length).Append(':').Append(field ?? "");
            using (SHA256 sha = SHA256.Create())
                return string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(text.ToString())).Take(8).Select(b => b.ToString("x2")));
        }
    }
}
