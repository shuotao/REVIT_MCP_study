using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Newtonsoft.Json.Linq;

#if REVIT2025_OR_GREATER
using IdType = System.Int64;
#else
using IdType = System.Int32;
#endif

namespace RevitMCP.Core
{
    /// <summary>
    /// batch_replace_text：全專案（或指定視圖／樓層）批次替換 TextNote 文字與 Room 名稱／編號。
    /// 例如「客廳 → 臥室」、拿舊案圖面改新案時的案名文字。
    ///
    /// TextNote 走 FormattedText：比對位置由純函式算出，再由後往前逐段 SetPlainText，
    /// 所以比對範圍以外的粗體、底線、清單等格式都保留。Room 名稱／編號直接寫參數。
    ///
    /// 比對、套用、目標解析是 internal static 純函式，由 tests/RevitMCP.Tests.TextReplace 覆蓋；
    /// 收集元素與寫入只能在 Revit 內手動驗證。
    /// </summary>
    public partial class CommandExecutor
    {
        /// <summary>回傳清單最多列幾筆變更，避免大專案把回應撐爆；總數另外回報。</summary>
        private const int ReplaceTextListLimit = 300;

        private static readonly string[] ReplaceTextTargetOrder = { "textNote", "roomName", "roomNumber" };

        #region 純函式（tests/RevitMCP.Tests.TextReplace）

        /// <summary>targets 省略＝三種都做；接受大小寫不同的寫法，輸出固定順序、不重複。</summary>
        internal static List<string> ResolveReplaceTargets(JToken? token)
        {
            if (token == null || token.Type == JTokenType.Null)
                return ReplaceTextTargetOrder.ToList();
            if (!(token is JArray array) || array.Count == 0)
                throw new ArgumentException("targets 必須是非空陣列，可用值：textNote、roomName、roomNumber。");

            var wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (JToken item in array)
            {
                string value = item.ToString().Trim();
                if (!ReplaceTextTargetOrder.Contains(value, StringComparer.OrdinalIgnoreCase))
                    throw new ArgumentException($"未知的 target \"{value}\"，可用值：textNote、roomName、roomNumber。");
                wanted.Add(value);
            }
            return ReplaceTextTargetOrder.Where(t => wanted.Contains(t)).ToList();
        }

        /// <summary>
        /// 找出 find 在 text 中的位置，回傳 [start, length] 清單（由左到右、不重疊）。
        /// wholeMatch：整段文字（忽略結尾的換行，TextNote 一定以 \r 結尾）等於 find 才算。
        /// </summary>
        internal static List<int[]> FindTextMatches(string text, string find, bool matchCase, bool wholeMatch)
        {
            if (string.IsNullOrEmpty(find))
                throw new ArgumentException("find 不能是空字串。");

            var result = new List<int[]>();
            if (string.IsNullOrEmpty(text)) return result;

            StringComparison comparison = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

            if (wholeMatch)
            {
                string core = text.TrimEnd('\r', '\n');
                if (string.Equals(core, find, comparison))
                    result.Add(new[] { 0, core.Length });
                return result;
            }

            int index = 0;
            while (index <= text.Length - find.Length)
            {
                int hit = text.IndexOf(find, index, comparison);
                if (hit < 0) break;
                result.Add(new[] { hit, find.Length });
                index = hit + find.Length;
            }
            return result;
        }

        /// <summary>依 FindTextMatches 的結果組出替換後文字。比對範圍不可重疊。</summary>
        internal static string ApplyTextMatches(string text, List<int[]> matches, string replace)
        {
            if (matches == null || matches.Count == 0) return text;

            var ordered = matches.OrderBy(m => m[0]).ToList();
            var sb = new StringBuilder();
            int cursor = 0;
            foreach (int[] m in ordered)
            {
                if (m[0] < cursor)
                    throw new ArgumentException($"比對範圍重疊：位置 {m[0]} 落在前一段（到 {cursor}）之內。");
                sb.Append(text, cursor, m[0] - cursor);
                sb.Append(replace ?? "");
                cursor = m[0] + m[1];
            }
            sb.Append(text, cursor, text.Length - cursor);
            return sb.ToString();
        }

        #endregion

        #region 指令

        private sealed class TextReplaceCandidate
        {
            public string Kind = "";
            public Element Element = null!;
            public string Where = "";
            public string Before = "";
            public string After = "";
            public List<int[]> Matches = new List<int[]>();
        }

        private object BatchReplaceText(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument?.Document ?? throw new InvalidOperationException("沒有開啟中的 Revit 文件。");

            JToken? findToken = parameters?["find"];
            JToken? replaceToken = parameters?["replace"];
            if (parameters == null || findToken == null || replaceToken == null)
                throw new ArgumentException("需要 find 與 replace（replace 可為空字串＝刪除）。");
            string find = findToken.ToString();
            string replace = replaceToken.ToString();
            if (find.Length == 0)
                throw new ArgumentException("find 不能是空字串。");

            List<string> targets = ResolveReplaceTargets(parameters["targets"]);
            bool wholeMatch = OptionalBool(parameters["wholeMatch"], false);
            bool matchCase = OptionalBool(parameters["matchCase"], false);
            bool dryRun = OptionalBool(parameters["dryRun"], true);

            HashSet<IdType>? viewFilter = null;
            if (parameters["viewIds"] is JArray viewIds && viewIds.Count > 0)
                viewFilter = new HashSet<IdType>(viewIds.Select(v => v.Value<IdType>()));
            HashSet<string>? levelFilter = null;
            if (parameters["levelNames"] is JArray levelNames && levelNames.Count > 0)
                levelFilter = new HashSet<string>(levelNames.Select(v => v.ToString()), StringComparer.OrdinalIgnoreCase);

            var warnings = new List<string>();
            if (find == replace)
                warnings.Add("find 與 replace 相同，不會有任何改變。");

            var candidates = new List<TextReplaceCandidate>();

            if (targets.Contains("textNote"))
            {
                foreach (TextNote note in new FilteredElementCollector(doc).OfClass(typeof(TextNote)).Cast<TextNote>())
                {
                    if (viewFilter != null && !viewFilter.Contains(note.OwnerViewId.GetIdValue())) continue;
                    string plain = note.GetFormattedText().GetPlainText();
                    var matches = FindTextMatches(plain, find, matchCase, wholeMatch);
                    if (matches.Count == 0) continue;
                    View? owner = doc.GetElement(note.OwnerViewId) as View;
                    candidates.Add(new TextReplaceCandidate
                    {
                        Kind = "textNote",
                        Element = note,
                        Where = owner?.Name ?? "",
                        Before = plain,
                        After = ApplyTextMatches(plain, matches, replace),
                        Matches = matches,
                    });
                }
            }

            bool wantName = targets.Contains("roomName");
            bool wantNumber = targets.Contains("roomNumber");
            var rooms = (wantName || wantNumber)
                ? new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType().OfType<Room>().ToList()
                : new List<Room>();
            foreach (Room room in rooms)
            {
                string levelName = room.Level?.Name ?? "";
                if (levelFilter != null && !levelFilter.Contains(levelName)) continue;

                if (wantName)
                {
                    string name = room.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString() ?? "";
                    var matches = FindTextMatches(name, find, matchCase, wholeMatch);
                    if (matches.Count > 0)
                        candidates.Add(new TextReplaceCandidate { Kind = "roomName", Element = room, Where = levelName, Before = name, After = ApplyTextMatches(name, matches, replace), Matches = matches });
                }
                if (wantNumber)
                {
                    string number = room.Number ?? "";
                    var matches = FindTextMatches(number, find, matchCase, wholeMatch);
                    if (matches.Count > 0)
                        candidates.Add(new TextReplaceCandidate { Kind = "roomNumber", Element = room, Where = levelName, Before = number, After = ApplyTextMatches(number, matches, replace), Matches = matches });
                }
            }

            // Room 編號改完會不會撞號（Revit 只發警告，不擋）
            if (wantNumber)
            {
                var renumbered = candidates.Where(c => c.Kind == "roomNumber").ToDictionary(c => c.Element.Id, c => c.After);
                var finalNumbers = rooms.Select(r => renumbered.TryGetValue(r.Id, out string? n) ? n : (r.Number ?? "")).Where(n => n.Length > 0);
                foreach (var dup in finalNumbers.GroupBy(n => n).Where(g => g.Count() > 1 && renumbered.ContainsValue(g.Key)))
                    warnings.Add($"替換後房間編號「{dup.Key}」會有 {dup.Count()} 間重複，Revit 會發出重複編號警告。");
            }
            if (candidates.Any(c => c.Kind != "textNote" && c.After.Trim().Length == 0))
                warnings.Add("有房間名稱或編號替換後會變成空白，請確認。");

            var failures = new List<object>();
            int written = 0;
            if (!dryRun && candidates.Count > 0)
            {
                using (Transaction trans = TransactionHelper.Begin(doc, $"批次文字替換：{find} → {replace}"))
                {
                    trans.Start();
                    try
                    {
                        foreach (var c in candidates)
                        {
                            try
                            {
                                WriteReplacement(c, replace);
                                written++;
                            }
                            catch (Exception ex)
                            {
                                failures.Add(new { c.Kind, Id = c.Element.Id.GetIdValue(), c.Where, Error = ex.Message });
                            }
                        }
                        TransactionHelper.CommitOrThrow(trans);
                    }
                    catch (Exception ex)
                    {
                        if (trans.GetStatus() == TransactionStatus.Started)
                            trans.RollBack();
                        throw new Exception($"批次文字替換失敗，已回滾：{ex.Message}", ex);
                    }
                }

                // 回讀 TextNote，確認格式化文字真的變成預期內容
                foreach (var c in candidates.Where(c => c.Kind == "textNote"))
                {
                    if (!(doc.GetElement(c.Element.Id) is TextNote tn)) continue;
                    string actual = tn.GetFormattedText().GetPlainText();
                    if (actual.TrimEnd('\r', '\n') != c.After.TrimEnd('\r', '\n'))
                        warnings.Add($"TextNote {c.Element.Id.GetIdValue()} 回讀內容與預期不同：「{Display(actual)}」。");
                }
            }

            return new
            {
                DryRun = dryRun,
                Find = find,
                Replace = replace,
                Targets = targets,
                WholeMatch = wholeMatch,
                MatchCase = matchCase,
                Counts = new
                {
                    TextNotes = candidates.Count(c => c.Kind == "textNote"),
                    RoomNames = candidates.Count(c => c.Kind == "roomName"),
                    RoomNumbers = candidates.Count(c => c.Kind == "roomNumber"),
                    Occurrences = candidates.Sum(c => c.Matches.Count),
                },
                Written = dryRun ? (int?)null : written,
                Changes = candidates.Take(ReplaceTextListLimit).Select(c => new
                {
                    c.Kind,
                    Id = c.Element.Id.GetIdValue(),
                    c.Where,
                    Before = Display(c.Before),
                    After = Display(c.After),
                    Occurrences = c.Matches.Count,
                }).ToList(),
                ChangesTruncated = candidates.Count > ReplaceTextListLimit,
                Failures = failures,
                Warnings = warnings,
                Next = dryRun
                    ? (candidates.Count == 0 ? "沒有符合的文字。" : "確認 Changes 後以 dryRun=false 寫入（單一交易，可在 Revit 一次復原）。")
                    : "已寫入，可在 Revit 用一次「復原」撤銷。",
            };
        }

        /// <summary>寫一筆替換。TextNote 由後往前逐段 SetPlainText，保留比對範圍以外的格式。</summary>
        private static void WriteReplacement(TextReplaceCandidate c, string replace)
        {
            switch (c.Kind)
            {
                case "textNote":
                    var note = (TextNote)c.Element;
                    FormattedText ft = note.GetFormattedText();
                    foreach (int[] m in c.Matches.OrderByDescending(m => m[0]))
                        ft.SetPlainText(new TextRange(m[0], m[1]), replace);
                    note.SetFormattedText(ft);
                    break;
                case "roomName":
                    Parameter p = c.Element.get_Parameter(BuiltInParameter.ROOM_NAME)
                                  ?? throw new InvalidOperationException("房間沒有名稱參數。");
                    if (p.IsReadOnly) throw new InvalidOperationException("房間名稱參數唯讀。");
                    p.Set(c.After);
                    break;
                case "roomNumber":
                    ((Room)c.Element).Number = c.After;
                    break;
                default:
                    throw new InvalidOperationException($"未知的種類 {c.Kind}。");
            }
        }

        private static string Display(string text) => text.TrimEnd('\r', '\n').Replace("\r", "⏎");

        #endregion
    }
}
