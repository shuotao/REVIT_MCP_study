using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;

namespace RevitMCP.Core
{
    /// <summary>
    /// renumber_opening_type_marks：門窗類型標記依尺寸重編（W1/W2、DW、D）。
    ///
    /// 使用者 2026-12-06 選定：
    ///   前綴：門＝D、窗＝W；族群或類型名稱含關鍵字（預設「門連窗」）＝DW。前綴與關鍵字可用參數覆寫。
    ///   2026-12-07 預設關鍵字加「DW」（族群名 DW2、DW6 這類）；純 ASCII 關鍵字前後不可緊接英文字母，
    ///   所以 DW2、dw-6、門DW 算，Sandwich、Shadow 不算。非 ASCII 關鍵字（門連窗）仍是單純包含比對。
    ///   排序：同一前綴內寬度由小到大，同寬比高度（矮的在前），寬高都同再依類型名稱。
    ///   範圍：只寫類型標記（Type Mark），類型名稱不動；只編主模型中有實例的類型，未使用的只列出。
    /// 可接在 create_opening_types 之後：先建型別、放好門窗，再跑這支統一編號。
    ///
    /// 前綴、類別參數、編號是 internal static 純函式，由 tests/RevitMCP.Tests.OpeningMarks 覆蓋。
    /// </summary>
    public partial class CommandExecutor
    {
        private static readonly string[] OpeningCategoryOrder = { "door", "window" };

        #region 純函式（tests/RevitMCP.Tests.OpeningMarks）

        /// <summary>類型的前綴：名稱含任一關鍵字（不分大小寫）＝dwPrefix；否則門＝doorPrefix、窗＝windowPrefix。</summary>
        internal static string OpeningMarkPrefix(string category, string familyName, string typeName, List<string> dwKeywords,
            string doorPrefix, string windowPrefix, string dwPrefix)
        {
            if (category != "door" && category != "window")
                throw new ArgumentException($"未知的門窗類別「{category}」，只接受 door / window。");

            foreach (var k in dwKeywords ?? new List<string>())
            {
                if (string.IsNullOrWhiteSpace(k)) continue;
                if (NameHasOpeningKeyword(familyName, k) || NameHasOpeningKeyword(typeName, k))
                    return dwPrefix;
            }
            return category == "door" ? doorPrefix : windowPrefix;
        }

        /// <summary>dwKeywords 參數：沒給（或不是陣列）＝預設「門連窗」「DW」；給了就整組取代，空字串略過。</summary>
        internal static List<string> ResolveOpeningDwKeywords(JToken? token)
        {
            if (!(token is JArray arr)) return new List<string> { "門連窗", "DW" };
            return arr.Select(t => t?.Value<string>() ?? "").Where(s => s.Length > 0).ToList();
        }

        /// <summary>
        /// 不分大小寫找 keyword。純 ASCII 的 keyword 要求命中處前後都不是英文字母（DW2 算、Sandwich 不算），
        /// 名稱裡有多處時任一處符合即可；含非 ASCII 字元的 keyword（門連窗）照舊單純包含。
        /// </summary>
        private static bool NameHasOpeningKeyword(string? name, string keyword)
        {
            if (string.IsNullOrEmpty(name)) return false;
            bool ascii = keyword.All(c => c < 128);
            for (int i = name!.IndexOf(keyword, StringComparison.OrdinalIgnoreCase); i >= 0;
                 i = name.IndexOf(keyword, i + 1, StringComparison.OrdinalIgnoreCase))
            {
                if (!ascii) return true;
                int end = i + keyword.Length;
                bool letterBefore = i > 0 && IsAsciiLetter(name[i - 1]);
                bool letterAfter = end < name.Length && IsAsciiLetter(name[end]);
                if (!letterBefore && !letterAfter) return true;
            }
            return false;
        }

        private static bool IsAsciiLetter(char c) => (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z');

        /// <summary>categories 參數：沒給＝門與窗；大小寫不拘，固定依 door、window 順序；未知或空陣列報錯。</summary>
        internal static List<string> ResolveOpeningCategories(JToken? token)
        {
            if (token == null || token.Type == JTokenType.Null) return OpeningCategoryOrder.ToList();
            if (!(token is JArray arr) || arr.Count == 0)
                throw new ArgumentException("categories 必須是非空陣列，例如 [\"door\", \"window\"]。");

            var wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in arr)
            {
                string v = t?.Value<string>() ?? "";
                if (!OpeningCategoryOrder.Contains(v, StringComparer.OrdinalIgnoreCase))
                    throw new ArgumentException($"未知的類別「{v}」，只接受 door / window。");
                wanted.Add(v);
            }
            return OpeningCategoryOrder.Where(c => wanted.Contains(c)).ToList();
        }

        /// <summary>
        /// 每個類型（前綴, 寬 mm, 高 mm, 類型名）配一個標記，順序與輸入相同。
        /// 同前綴內：寬（取到 mm）小到大 → 高（取到 mm）小到大 → 類型名（ordinal）；從 startNumber 起編。
        /// </summary>
        internal static List<string> AssignOpeningMarks(List<Tuple<string, double, double, string>> types, int startNumber)
        {
            if (startNumber < 1) throw new ArgumentException("startNumber 必須 ≥ 1。");
            var marks = new string[types.Count];
            foreach (var group in Enumerable.Range(0, types.Count).GroupBy(i => types[i].Item1))
            {
                var ordered = group
                    .OrderBy(i => Math.Round(types[i].Item2))
                    .ThenBy(i => Math.Round(types[i].Item3))
                    .ThenBy(i => types[i].Item4, StringComparer.Ordinal)
                    .ToList();
                for (int k = 0; k < ordered.Count; k++)
                    marks[ordered[k]] = group.Key + (startNumber + k);
            }
            return marks.ToList();
        }

        #endregion

        private object RenumberOpeningTypeMarks(JObject parameters)
        {
            var doc = _uiApp.ActiveUIDocument.Document;
            var categories = ResolveOpeningCategories(parameters?["categories"]);
            var keywords = ResolveOpeningDwKeywords(parameters?["dwKeywords"]);
            string doorPrefix = parameters?["doorPrefix"]?.Value<string>() ?? "D";
            string windowPrefix = parameters?["windowPrefix"]?.Value<string>() ?? "W";
            string dwPrefix = parameters?["doorWindowPrefix"]?.Value<string>() ?? "DW";
            int startNumber = parameters?["startNumber"]?.Value<int>() ?? 1;
            bool dryRun = OptionalBool(parameters?["dryRun"], true);
            if (string.IsNullOrWhiteSpace(doorPrefix) || string.IsNullOrWhiteSpace(windowPrefix) || string.IsNullOrWhiteSpace(dwPrefix))
                throw new ArgumentException("前綴不可為空白。");

            var rows = new List<Dictionary<string, object?>>();
            var symbols = new List<FamilySymbol>();
            var numbered = new List<(Dictionary<string, object?> row, FamilySymbol sym, Tuple<string, double, double, string> key)>();

            foreach (var cat in categories)
            {
                var bic = cat == "door" ? BuiltInCategory.OST_Doors : BuiltInCategory.OST_Windows;
                var counts = new FilteredElementCollector(doc).OfCategory(bic).WhereElementIsNotElementType()
                    .OfType<FamilyInstance>()
                    .GroupBy(fi => fi.Symbol.Id)
                    .ToDictionary(g => g.Key, g => g.Count());

                foreach (var sym in new FilteredElementCollector(doc).OfCategory(bic).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>()
                             .OrderBy(s => s.FamilyName, StringComparer.Ordinal).ThenBy(s => s.Name, StringComparer.Ordinal))
                {
                    symbols.Add(sym);
                    counts.TryGetValue(sym.Id, out int n);
                    double? w = ReadOpeningTypeMm(sym, cat == "door" ? BuiltInParameter.DOOR_WIDTH : BuiltInParameter.WINDOW_WIDTH,
                        BuiltInParameter.FAMILY_WIDTH_PARAM, new[] { "寬度", "Width", "寬" });
                    double? h = ReadOpeningTypeMm(sym, cat == "door" ? BuiltInParameter.DOOR_HEIGHT : BuiltInParameter.WINDOW_HEIGHT,
                        BuiltInParameter.FAMILY_HEIGHT_PARAM, new[] { "高度", "Height", "高" });
                    string prefix = OpeningMarkPrefix(cat, sym.FamilyName, sym.Name, keywords, doorPrefix, windowPrefix, dwPrefix);
                    string oldMark = sym.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK)?.AsString() ?? "";

                    var row = new Dictionary<string, object?>
                    {
                        ["TypeId"] = sym.Id.GetIdValue(),
                        ["Category"] = cat,
                        ["Family"] = sym.FamilyName,
                        ["Type"] = sym.Name,
                        ["WidthMm"] = w.HasValue ? Math.Round(w.Value, 1) : (double?)null,
                        ["HeightMm"] = h.HasValue ? Math.Round(h.Value, 1) : (double?)null,
                        ["Instances"] = n,
                        ["Prefix"] = prefix,
                        ["OldMark"] = oldMark,
                    };
                    rows.Add(row);

                    if (n == 0) { row["Status"] = "unused"; continue; }
                    if (!w.HasValue || !h.HasValue) { row["Status"] = "noSize"; continue; }
                    numbered.Add((row, sym, Tuple.Create(prefix, w.Value, h.Value, sym.Name)));
                }
            }

            var newMarks = AssignOpeningMarks(numbered.Select(x => x.key).ToList(), startNumber);
            for (int i = 0; i < numbered.Count; i++)
            {
                var row = numbered[i].row;
                row["NewMark"] = newMarks[i];
                row["Status"] = (string?)row["OldMark"] == newMarks[i] ? "unchanged" : "change";
            }

            // 沒被重編的類型（未使用、讀不到尺寸）若剛好佔用新標記，明細表會出現重號。
            var newSet = new HashSet<string>(newMarks, StringComparer.Ordinal);
            var collisions = rows.Where(r => !r.ContainsKey("NewMark") && newSet.Contains((string?)r["OldMark"] ?? ""))
                .Select(r => new { TypeId = r["TypeId"], Family = r["Family"], Type = r["Type"], Mark = r["OldMark"], Status = r["Status"] })
                .ToList();

            var failures = new List<object>();
            int changed = 0;
            var toWrite = numbered.Where(x => (string?)x.row["Status"] == "change").ToList();
            if (!dryRun && toWrite.Count > 0)
            {
                using (var t = new Transaction(doc, "門窗類型標記依尺寸重編"))
                {
                    t.Start();
                    foreach (var (row, sym, _) in toWrite)
                    {
                        var p = sym.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK);
                        if (p == null || p.IsReadOnly)
                        {
                            row["Status"] = "failed";
                            failures.Add(new { TypeId = row["TypeId"], Type = row["Type"], Error = "類型標記參數不存在或唯讀" });
                            continue;
                        }
                        p.Set((string)row["NewMark"]!);
                        row["Status"] = "changed";
                        changed++;
                    }
                    t.Commit();
                }

                foreach (var (row, sym, _) in toWrite.Where(x => (string?)x.row["Status"] == "changed"))
                {
                    string now = sym.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK)?.AsString() ?? "";
                    if (now != (string)row["NewMark"]!) { row["Status"] = "mismatch"; row["ReadBack"] = now; }
                }
            }

            return new
            {
                Success = failures.Count == 0,
                DryRun = dryRun,
                Categories = categories,
                DoorWindowKeywords = keywords,
                Summary = new
                {
                    Types = rows.Count,
                    Numbered = numbered.Count,
                    ToChange = toWrite.Count,
                    Unchanged = rows.Count(r => (string?)r["Status"] == "unchanged"),
                    Unused = rows.Count(r => (string?)r["Status"] == "unused"),
                    NoSize = rows.Count(r => (string?)r["Status"] == "noSize"),
                    Changed = changed,
                    Failed = failures.Count,
                    Collisions = collisions.Count,
                },
                Types = rows
                    .OrderBy(r => r.ContainsKey("NewMark") ? 0 : 1)
                    .ThenBy(r => (string?)r["Prefix"], StringComparer.Ordinal)
                    .ThenBy(r => r.ContainsKey("NewMark") ? NaturalNumber((string)r["NewMark"]!) : 0)
                    .ToList(),
                Collisions = collisions,
                Failures = failures,
                Next = dryRun
                    ? "確認 Types 的 NewMark 後，以 dryRun=false 重跑寫入。Collisions 不為空時，先處理那些未重編類型的舊標記。"
                    : "門窗表、明細表、標籤會跟著類型標記更新；圖例可用 door-window-legend-tools 的 update 同步。",
            };
        }

        private static int NaturalNumber(string mark)
        {
            int i = mark.Length;
            while (i > 0 && char.IsDigit(mark[i - 1])) i--;
            return int.TryParse(mark.Substring(i), out int n) ? n : 0;
        }

        /// <summary>類型參數的長度（mm）：類別專屬 → 族群通用 → 名稱。都沒有回傳 null（可能是實例參數）。</summary>
        private static double? ReadOpeningTypeMm(FamilySymbol sym, BuiltInParameter specific, BuiltInParameter generic, string[] names)
        {
            foreach (var bip in new[] { specific, generic })
            {
                var p = sym.get_Parameter(bip);
                if (p != null && p.HasValue && p.StorageType == StorageType.Double && p.AsDouble() > 0) return p.AsDouble() * 304.8;
            }
            foreach (var name in names)
            {
                var p = sym.LookupParameter(name);
                if (p != null && p.HasValue && p.StorageType == StorageType.Double && p.AsDouble() > 0) return p.AsDouble() * 304.8;
            }
            return null;
        }
    }
}
