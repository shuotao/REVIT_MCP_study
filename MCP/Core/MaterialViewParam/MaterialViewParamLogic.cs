using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace RevitMCP.Core.MaterialViewParam
{
    // 純 C#（不參考 RevitAPI）：#174 wave T-C2 六支實驗性工具共用的判斷邏輯。
    // 讓名稱預檢、比例解析、參數衝突歸併、樓層排序、視圖命名能在
    // tests/RevitMCP.Tests.MaterialViewParam 不開 Revit 就測。
    // 方法來源：domain/material-inventory-batch-edit.md、domain/view-sheet-naming-and-scale-management.md、
    // domain/schedule-batch-management.md、domain/plan-and-room-elevation-view-creation.md、
    // domain/floor-level-ordering.md。

    /// <summary>名稱比對鍵：NFKC 正規化、去頭尾空白、不分大小寫。</summary>
    public static class NameKey
    {
        public static string Of(string name)
        {
            if (name == null) return "";
            string s = name.Normalize(NormalizationForm.FormKC).Trim();
            return s.ToUpperInvariant();
        }

        public static bool SameName(string a, string b) => Of(a) == Of(b);
    }

    // ───────────────────────── batch_edit_materials：改名預檢 ─────────────────────────

    public sealed class RenameRule
    {
        public string Prefix = "";
        public string Find = "";
        public string Replace = "";
        public string Suffix = "";
        /// <summary>尋找字串是否區分大小寫（預設不區分）。尋找字串一律當字面字串。</summary>
        public bool MatchCase;

        public bool IsEmpty =>
            string.IsNullOrEmpty(Prefix) && string.IsNullOrEmpty(Find) && string.IsNullOrEmpty(Suffix);
    }

    public sealed class RenameInput
    {
        public long Id;
        public string CurrentName = "";
    }

    public enum RenameStatus { Unchanged, Rename, Blocked }

    public sealed class RenamePlanRow
    {
        public long Id;
        public string OldName = "";
        public string NewName = "";
        public RenameStatus Status;
        public List<string> Reasons = new List<string>();
    }

    public sealed class RenamePlan
    {
        public List<RenamePlanRow> Rows = new List<RenamePlanRow>();
        public List<string> Warnings = new List<string>();
        public bool HasBlocked => Rows.Any(r => r.Status == RenameStatus.Blocked);
        public int RenameCount => Rows.Count(r => r.Status == RenameStatus.Rename);
    }

    public static class MaterialRenamePlanner
    {
        /// <summary>Revit 名稱禁用字元（與視圖命名同一組）。</summary>
        public const string ForbiddenChars = "\\:{}[]|;<>?`~";

        public static string Apply(string name, RenameRule rule)
        {
            string core = name ?? "";
            if (!string.IsNullOrEmpty(rule.Find))
            {
                var opts = rule.MatchCase ? RegexOptions.None : RegexOptions.IgnoreCase;
                // 尋找字串當字面字串；取代字串不展開群組參照（$ 一律轉義）。
                core = Regex.Replace(core, Regex.Escape(rule.Find), (rule.Replace ?? "").Replace("$", "$$"), opts | RegexOptions.CultureInvariant);
            }
            return (rule.Prefix ?? "") + core + (rule.Suffix ?? "");
        }

        /// <summary>
        /// 產生改名計畫並逐列判定。任一列 Blocked 時呼叫端必須整批拒寫（domain §2：任一成立即阻擋）。
        /// unselectedNames：專案中「未被選取」的其他材質現名。
        /// </summary>
        public static RenamePlan Plan(IList<RenameInput> selected, IEnumerable<string> unselectedNames, RenameRule rule)
        {
            var plan = new RenamePlan();
            var unselected = new HashSet<string>((unselectedNames ?? Enumerable.Empty<string>()).Select(NameKey.Of));

            foreach (var m in selected)
            {
                string newName = Apply(m.CurrentName, rule);
                var row = new RenamePlanRow { Id = m.Id, OldName = m.CurrentName ?? "", NewName = newName };
                row.Status = string.Equals(newName, row.OldName, StringComparison.Ordinal) ? RenameStatus.Unchanged : RenameStatus.Rename;
                plan.Rows.Add(row);
            }

            // 1. 新名稱空白／含禁用字元
            foreach (var row in plan.Rows.Where(r => r.Status == RenameStatus.Rename))
            {
                if (string.IsNullOrWhiteSpace(row.NewName)) Block(row, "新名稱空白");
                else if (row.NewName.IndexOfAny(ForbiddenChars.ToCharArray()) >= 0)
                    Block(row, "新名稱含 Revit 禁用字元（\\ : { } [ ] | ; < > ? ` ~）");
                else if (row.NewName != row.NewName.Trim()) Block(row, "新名稱有前後空白");
            }

            // 2. 批次內多個材質變成同一名稱（每一列「最終名稱」都算，含不變的列）
            var finalByKey = plan.Rows.GroupBy(r => NameKey.Of(r.Status == RenameStatus.Unchanged ? r.OldName : r.NewName));
            // 原本就同名且都不改名的列不算（那不是這次改名造成的）
            foreach (var g in finalByKey.Where(g => g.Count() > 1 && g.Any(r => r.Status != RenameStatus.Unchanged)))
            {
                foreach (var row in g)
                {
                    if (row.Status == RenameStatus.Unchanged) row.Status = RenameStatus.Blocked;
                    Block(row, $"批次內 {g.Count()} 個材質會得到同一名稱「{g.First().NewName}」");
                }
            }

            // 3. 交換／佔用：新名稱等於「另一個被選取材質」的目前名稱（交換需暫名演算法，未實作故擋下）
            foreach (var row in plan.Rows.Where(r => r.Status != RenameStatus.Unchanged))
            {
                string key = NameKey.Of(row.NewName);
                var other = plan.Rows.FirstOrDefault(o => o.Id != row.Id && NameKey.Of(o.OldName) == key);
                if (other != null) Block(row, $"新名稱等於另一個選取材質（Id {other.Id}）的目前名稱；互換／佔用尚未實作");
            }

            // 4. 與未選取材質重名
            foreach (var row in plan.Rows.Where(r => r.Status != RenameStatus.Unchanged))
            {
                if (unselected.Contains(NameKey.Of(row.NewName))) Block(row, "新名稱與專案中未選取的材質重名");
            }

            if (plan.Rows.Count > 0 && plan.Rows.All(r => r.Status == RenameStatus.Unchanged))
                plan.Warnings.Add("沒有材質名稱需要變更");
            return plan;
        }

        private static void Block(RenamePlanRow row, string reason)
        {
            row.Status = RenameStatus.Blocked;
            if (!row.Reasons.Contains(reason)) row.Reasons.Add(reason);
        }
    }

    // ───────────────────────── batch_set_view_scale / create_plans_by_level：比例 ─────────────────────────

    public static class ScaleParser
    {
        public const int Min = 1;
        public const int Max = 24000;

        /// <summary>
        /// 接受 100、"100"、"1:100"、"1/100"、全形 "１：１００"（NFKC 正規化）。範圍 1–24000。
        /// 失敗回 false 並給原因；呼叫端在開交易前就擋下（Revit 寫入超出範圍會丟例外而非夾值）。
        /// </summary>
        public static bool TryParse(string raw, out int scale, out string error)
        {
            scale = 0;
            error = null;
            if (raw == null || raw.Trim().Length == 0) { error = "比例為空"; return false; }
            string s = raw.Normalize(NormalizationForm.FormKC).Trim().Replace(" ", "");
            string denom = s;
            var m = Regex.Match(s, @"^(\d+)[:/](\d+)$");
            if (m.Success)
            {
                if (m.Groups[1].Value.TrimStart('0') != "1")
                {
                    error = $"比例「{raw}」的分子必須是 1（例如 1:100）";
                    return false;
                }
                denom = m.Groups[2].Value;
            }
            if (!Regex.IsMatch(denom, @"^\d+$"))
            {
                error = $"無法解析比例「{raw}」；請用 100、1:100 或 1/100";
                return false;
            }
            if (!long.TryParse(denom, NumberStyles.None, CultureInfo.InvariantCulture, out long v) || v < Min || v > Max)
            {
                error = $"比例「{raw}」超出範圍 {Min}–{Max}";
                return false;
            }
            scale = (int)v;
            return true;
        }
    }

    // ───────────────────────── batch_set_element_parameters：衝突歸併 ─────────────────────────

    public sealed class ParamCell
    {
        /// <summary>輸入列序號（0 起算）。</summary>
        public int Index;
        public long ElementId;
        /// <summary>實際寫入目標（實例本身或其類型）的 Id。</summary>
        public long TargetId;
        /// <summary>"instance" 或 "type"。</summary>
        public string TargetKind = "instance";
        /// <summary>解析後參數的身分鍵（例如參數 Id），同一參數的不同寫法要得到同一個鍵。</summary>
        public string ParamKey = "";
        public string ParamName = "";
        /// <summary>正規化後的值（呼叫端先把 bool／數字轉成字串）。</summary>
        public string Value = "";
    }

    public sealed class ParamWrite
    {
        public long TargetId;
        public string TargetKind = "";
        public string ParamKey = "";
        public string ParamName = "";
        public string Value = "";
        public List<int> CellIndexes = new List<int>();
        public List<long> ElementIds = new List<long>();
    }

    public sealed class ParamConflict
    {
        public long TargetId;
        public string TargetKind = "";
        public string ParamName = "";
        /// <summary>每個相異值 → 要求這個值的輸入列序號。</summary>
        public List<KeyValuePair<string, List<int>>> Values = new List<KeyValuePair<string, List<int>>>();
    }

    public sealed class ParamMergeResult
    {
        public List<ParamWrite> Writes = new List<ParamWrite>();
        public List<ParamConflict> Conflicts = new List<ParamConflict>();
        public bool HasConflict => Conflicts.Count > 0;
    }

    public static class ParameterChangeMerger
    {
        /// <summary>值比對鍵：忽略前後空白，其餘（含大小寫）照原樣比。</summary>
        public static string ValueKey(string v) => (v ?? "").Trim();

        /// <summary>
        /// 依（寫入目標, 參數）歸併。同一目標同一參數被要求寫成不同值 → 衝突（呼叫端整批拒絕）；
        /// 相同值的重複要求合併成一次寫入。
        /// </summary>
        public static ParamMergeResult Merge(IEnumerable<ParamCell> cells)
        {
            var result = new ParamMergeResult();
            var groups = cells
                .GroupBy(c => c.TargetId.ToString(CultureInfo.InvariantCulture) + "|" + c.ParamKey)
                .OrderBy(g => g.Min(c => c.Index));
            foreach (var g in groups)
            {
                var first = g.OrderBy(c => c.Index).First();
                var byValue = g.GroupBy(c => ValueKey(c.Value))
                    .OrderBy(v => v.Min(c => c.Index))
                    .ToList();
                if (byValue.Count > 1)
                {
                    result.Conflicts.Add(new ParamConflict
                    {
                        TargetId = first.TargetId,
                        TargetKind = first.TargetKind,
                        ParamName = first.ParamName,
                        Values = byValue.Select(v => new KeyValuePair<string, List<int>>(v.Key, v.Select(c => c.Index).OrderBy(i => i).ToList())).ToList()
                    });
                    continue;
                }
                result.Writes.Add(new ParamWrite
                {
                    TargetId = first.TargetId,
                    TargetKind = first.TargetKind,
                    ParamKey = first.ParamKey,
                    ParamName = first.ParamName,
                    Value = byValue[0].Key,
                    CellIndexes = g.Select(c => c.Index).OrderBy(i => i).ToList(),
                    ElementIds = g.Select(c => c.ElementId).Distinct().OrderBy(i => i).ToList()
                });
            }
            return result;
        }
    }

    // ───────────────────────── create_plans_by_level：樓層解析與排序 ─────────────────────────

    /// <summary>排序類別，數值即排序先後（domain/floor-level-ordering.md）。</summary>
    public enum FloorCategory { Foundation = 0, Basement = 1, Above = 2, Roof = 3, Unresolved = 4 }

    public sealed class FloorKey
    {
        public string Raw = "";
        /// <summary>前處理後、解析前的樓層部分（不含棟別前綴）。</summary>
        public string Preprocessed = "";
        /// <summary>棟別前綴（1～2 碼英文字母），無則空字串。</summary>
        public string Building = "";
        public FloorCategory Category = FloorCategory.Unresolved;
        public double Value;

        public string CategoryLabel
        {
            get
            {
                switch (Category)
                {
                    case FloorCategory.Foundation: return "基礎";
                    case FloorCategory.Basement: return "地下層";
                    case FloorCategory.Above: return "地上層（含夾層）";
                    case FloorCategory.Roof: return "屋突層";
                    default: return "未解析（需人工確認）";
                }
            }
        }
    }

    public static class FloorLevelOrdering
    {
        private static readonly Regex BuildingPrefix = new Regex(@"^([A-Za-z]{1,2})-(.+)$", RegexOptions.CultureInvariant);

        /// <summary>
        /// 解析 Level 名稱。規則固定，不看同批其他名稱。
        /// preprocess=true 時先套 domain「輸入前處理」表（中文數字、地下n層、屋突n層、n層、屋頂、nFL、Rn）；
        /// 純數字不轉（那一列只適用於備註欄）。
        /// </summary>
        public static FloorKey Parse(string raw, bool preprocess = true)
        {
            var key = new FloorKey { Raw = raw ?? "" };
            string s = (raw ?? "").Normalize(NormalizationForm.FormKC).Trim();

            var bm = BuildingPrefix.Match(s);
            if (bm.Success)
            {
                key.Building = bm.Groups[1].Value.ToUpperInvariant();
                s = bm.Groups[2].Value;
            }

            s = s.Replace(" ", "").Replace("_", "").Replace("　", "");
            if (preprocess) s = Preprocess(s);
            s = s.Replace("樓", "F").ToUpperInvariant();
            key.Preprocessed = s;

            Match m;
            if (s == "FN") { key.Category = FloorCategory.Foundation; key.Value = 0; }
            else if (s == "BS") { key.Category = FloorCategory.Foundation; key.Value = 1; }
            else if ((m = Regex.Match(s, @"^B(\d+)F?$")).Success) { key.Category = FloorCategory.Basement; key.Value = -ParseInt(m.Groups[1].Value); }
            else if ((m = Regex.Match(s, @"^(\d+)MF$")).Success) { key.Category = FloorCategory.Above; key.Value = ParseInt(m.Groups[1].Value) + 0.5; }
            else if ((m = Regex.Match(s, @"^(\d+)F$")).Success) { key.Category = FloorCategory.Above; key.Value = ParseInt(m.Groups[1].Value); }
            else if ((m = Regex.Match(s, @"^R(\d+)F$")).Success) { key.Category = FloorCategory.Roof; key.Value = ParseInt(m.Groups[1].Value); }
            else if (s == "RF") { key.Category = FloorCategory.Roof; key.Value = double.MaxValue; }
            else key.Category = FloorCategory.Unresolved;
            return key;
        }

        private static int ParseInt(string digits) =>
            int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int v) ? v : int.MaxValue;

        /// <summary>domain「輸入前處理」表，由上而下。輸入已 NFKC、去空白。</summary>
        public static string Preprocess(string s)
        {
            s = Regex.Replace(s, "[一二三四五六七八九十]+", mm => ChineseNumber(mm.Value)?.ToString(CultureInfo.InvariantCulture) ?? mm.Value);
            s = Regex.Replace(s, @"^地下(\d+)[層樓]$", "B$1F");
            s = Regex.Replace(s, @"^屋突(\d+)[層樓]$", "R$1F");
            s = Regex.Replace(s, @"^(\d+)層$", "$1F");
            s = Regex.Replace(s, @"^(屋頂|屋突)(層|樓|平面)?$", "RF");
            s = Regex.Replace(s, @"^([Bb])(\d+)[Ff][Ll]$", "B$2F");
            s = Regex.Replace(s, @"^(\d+)[Ff][Ll]$", "$1F");
            s = Regex.Replace(s, @"^[Ff][Ll](\d+)$", "$1F");
            s = Regex.Replace(s, @"^[Rr](\d+)$", "R$1F");
            return s;
        }

        /// <summary>一～九十九。超出或格式不符回 null（原樣保留）。</summary>
        public static int? ChineseNumber(string s)
        {
            const string digits = "一二三四五六七八九";
            if (string.IsNullOrEmpty(s)) return null;
            int ten = s.IndexOf('十');
            if (ten < 0)
            {
                if (s.Length != 1) return null;
                int d = digits.IndexOf(s[0]);
                return d >= 0 ? d + 1 : (int?)null;
            }
            if (s.IndexOf('十', ten + 1) >= 0) return null;
            int tens = 1;
            if (ten == 1) { int d = digits.IndexOf(s[0]); if (d < 0) return null; tens = d + 1; }
            else if (ten > 1) return null;
            int ones = 0;
            string rest = s.Substring(ten + 1);
            if (rest.Length == 1) { int d = digits.IndexOf(rest[0]); if (d < 0) return null; ones = d + 1; }
            else if (rest.Length > 1) return null;
            return tens * 10 + ones;
        }

        /// <summary>
        /// 排序：(類別, 數值) → 同鍵依棟別字母 → 完整名稱。未解析者依標高再依名稱排最後。
        /// </summary>
        public static int Compare(FloorKey a, double elevA, FloorKey b, double elevB)
        {
            int c = ((int)a.Category).CompareTo((int)b.Category);
            if (c != 0) return c;
            if (a.Category == FloorCategory.Unresolved)
            {
                c = elevA.CompareTo(elevB);
                if (c != 0) return c;
                return string.Compare(a.Raw, b.Raw, StringComparison.OrdinalIgnoreCase);
            }
            c = a.Value.CompareTo(b.Value);
            if (c != 0) return c;
            c = string.Compare(a.Building, b.Building, StringComparison.Ordinal);
            if (c != 0) return c;
            return string.Compare(a.Raw, b.Raw, StringComparison.OrdinalIgnoreCase);
        }

        public static List<T> Sort<T>(IEnumerable<T> items, Func<T, string> name, Func<T, double> elevation)
        {
            var list = items.Select(i => new { Item = i, Key = Parse(name(i)), Elev = elevation(i) }).ToList();
            list.Sort((x, y) => Compare(x.Key, x.Elev, y.Key, y.Elev));
            return list.Select(x => x.Item).ToList();
        }
    }

    // ───────────────────────── create_plans_by_level：視圖命名 ─────────────────────────

    public static class ViewNamePlanner
    {
        public const string ForbiddenChars = "\\:{}[]|;<>?`~";

        public static string ApplyCase(string s, string mode)
        {
            switch ((mode ?? "keep").Trim().ToLowerInvariant())
            {
                case "lower": return (s ?? "").ToLowerInvariant();
                case "upper": return (s ?? "").ToUpperInvariant();
                default: return s ?? "";
            }
        }

        public static string Sanitize(string s)
        {
            var sb = new StringBuilder();
            foreach (char ch in s ?? "") sb.Append(ForbiddenChars.IndexOf(ch) >= 0 ? '_' : ch);
            return sb.ToString().Trim();
        }

        /// <summary>
        /// 前綴-{樓層}-後綴；空段略過不留多餘的 "-"；大小寫只作用在樓層名。
        /// 清理後為空 → 樓層名 → fallback（domain §2.3 規則 1、2）。
        /// </summary>
        public static string Compose(string prefix, string levelName, string suffix, string levelCase, string fallback = "平面圖")
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(prefix)) parts.Add(prefix.Trim());
            string lv = ApplyCase((levelName ?? "").Trim(), levelCase);
            if (lv.Length > 0) parts.Add(lv);
            if (!string.IsNullOrWhiteSpace(suffix)) parts.Add(suffix.Trim());
            string name = Sanitize(string.Join("-", parts));
            if (name.Length == 0) name = Sanitize(levelName ?? "");
            if (name.Length == 0) name = fallback;
            return name;
        }

        /// <summary>
        /// 撞名時加 " (2)"、" (3)"…；比對不分大小寫（NFKC）。taken 會加入回傳名稱。
        /// </summary>
        public static string Dedupe(string name, HashSet<string> takenKeys)
        {
            string candidate = name;
            int n = 2;
            while (takenKeys.Contains(NameKey.Of(candidate)))
            {
                candidate = $"{name} ({n})";
                n++;
            }
            takenKeys.Add(NameKey.Of(candidate));
            return candidate;
        }
    }
}
