using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using DocumentFormat.OpenXml.Packaging;

namespace RevitMCP.Core
{
    /// <summary>One requested write: the row is found by <see cref="Key"/>, the column by header text.</summary>
    public sealed class ExcelCellUpdateItem
    {
        public string Key;
        public string Column;
        /// <summary>double or string. Anything else is reported as an error for that item.</summary>
        public object Value;
    }

    public sealed class ExcelCellUpdateRequest
    {
        public string FilePath;
        public string SheetName;
        public string KeyColumn;
        public List<ExcelCellUpdateItem> Updates = new List<ExcelCellUpdateItem>();
        public bool DryRun = true;
        public bool MarkChanges = true;
    }

    /// <summary>Plan for one requested cell. Field names follow the tool contract in issue #170.</summary>
    public sealed class ExcelCellPlan
    {
        public string Key;
        public string Column;
        public string Cell;
        public object OldValue;
        public string OldFormula;
        public object NewValue;
        public bool Changed;
        /// <summary>write / unchanged / error</summary>
        public string Status;
        public bool ReplacesConstantFormula;
        public string Message;

        internal int Row;
        internal int Col;

        public Dictionary<string, object> ToDictionary()
        {
            var d = new Dictionary<string, object>
            {
                ["key"] = Key,
                ["column"] = Column,
                ["cell"] = Cell,
                ["oldValue"] = OldValue,
                ["oldFormula"] = OldFormula,
                ["newValue"] = NewValue,
                ["changed"] = Changed,
                ["status"] = Status,
            };
            if (ReplacesConstantFormula) d["replacesConstantFormula"] = true;
            if (!string.IsNullOrEmpty(Message)) d["message"] = Message;
            return d;
        }
    }

    public sealed class ExcelHeaderMatch
    {
        public int HeaderRow;
        /// <summary>Normalised header text → 1-based column number.</summary>
        public Dictionary<string, int> Columns = new Dictionary<string, int>(StringComparer.Ordinal);
        public string Error;
    }

    /// <summary>
    /// update_excel_cells (#170): write values into a user's EXISTING .xlsx without touching Revit.
    /// Pure C# + ClosedXML, no RevitAPI reference, so the whole flow (including the real write,
    /// backup, read-back and restore) is exercised offline by tests/RevitMCP.Tests.ExcelCellUpdate.
    /// Method: domain/revit-excel-workbook-update.md.
    /// </summary>
    public static class ExcelCellUpdater
    {
        public const int HeaderSearchRows = 30;
        public const string StatusWrite = "write";
        public const string StatusUnchanged = "unchanged";
        public const string StatusError = "error";

        // Package parts ClosedXML does not round-trip (or only partly). A workbook holding any of
        // them is refused: saving it with ClosedXML would silently drop charts, pivot tables,
        // pictures, shapes, embedded objects, form controls or slicers. vmlDrawing*.vml (legacy
        // comment boxes) is deliberately NOT in this list — ClosedXML regenerates those.
        private static readonly (string Prefix, string What)[] UnsupportedParts =
        {
            ("xl/charts/", "圖表 (chart)"),
            ("xl/chartsheets/", "圖表工作表 (chart sheet)"),
            ("xl/pivotTables/", "樞紐分析表 (pivot table)"),
            ("xl/pivotCache/", "樞紐分析快取 (pivot cache)"),
            ("xl/media/", "圖片／媒體 (picture/media)"),
            ("xl/embeddings/", "內嵌物件 (embedded object)"),
            ("xl/ctrlProps/", "表單控制項 (form control)"),
            ("xl/activeX/", "ActiveX 控制項"),
            ("xl/slicers/", "交叉分析篩選器 (slicer)"),
            ("xl/slicerCaches/", "交叉分析篩選器快取 (slicer cache)"),
            ("xl/timelines/", "時間表 (timeline)"),
            ("xl/timelineCaches/", "時間表快取 (timeline cache)"),
        };

        private static readonly Regex DrawingMlPart = new Regex(@"^xl/drawings/drawing[^/]*\.xml$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex ConstantArithmetic = new Regex(@"^[\s0-9.+\-*/()]+$", RegexOptions.CultureInvariant);
        private static readonly Regex Whitespace = new Regex(@"\s+", RegexOptions.CultureInvariant);

        // ---------------------------------------------------------------- pure helpers

        /// <summary>Header comparison key: trimmed, any whitespace run (line breaks included) → one space. Case-sensitive.</summary>
        public static string NormalizeHeader(string text)
        {
            if (text == null) return "";
            return Whitespace.Replace(text, " ").Trim();
        }

        /// <summary>
        /// True only for pure constant arithmetic such as "=10+4" or "(3+4)*2": digits, decimal
        /// point, + - * / and parentheses. Any letter (cell reference, function, name, exponent
        /// notation), '!', '$', ':', '&amp;', '^', '%', quotes or commas → false.
        /// </summary>
        public static bool IsConstantArithmeticFormula(string formula)
        {
            if (string.IsNullOrWhiteSpace(formula)) return false;
            string f = formula.Trim();
            if (f.StartsWith("=")) f = f.Substring(1);
            if (!ConstantArithmetic.IsMatch(f)) return false;
            if (!f.Any(char.IsDigit)) return false;
            // balanced parentheses
            int depth = 0;
            foreach (char c in f)
            {
                if (c == '(') depth++;
                else if (c == ')' && --depth < 0) return false;
            }
            return depth == 0;
        }

        /// <summary>
        /// ClosedXML returns cell values as the XLCellValue struct; serialising it directly yields a
        /// bag of fields. Convert to plain JSON-friendly values.
        /// </summary>
        public static object ToPlainValue(XLCellValue v)
        {
            switch (v.Type)
            {
                case XLDataType.Blank: return null;
                case XLDataType.Boolean: return v.GetBoolean();
                case XLDataType.Number: return v.GetNumber();
                case XLDataType.Text: return v.GetText();
                case XLDataType.Error: return "#ERROR:" + v.GetError();
                case XLDataType.DateTime: return v.GetDateTime().ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
                case XLDataType.TimeSpan: return v.GetTimeSpan().ToString("c", CultureInfo.InvariantCulture);
                default: return v.ToString();
            }
        }

        /// <summary>Key comparison text for a cell value (numbers in invariant culture, text trimmed).</summary>
        public static string KeyText(object plain)
        {
            switch (plain)
            {
                case null: return "";
                case double d: return d.ToString("R", CultureInfo.InvariantCulture);
                case string s: return s.Trim();
                case bool b: return b ? "TRUE" : "FALSE";
                default: return Convert.ToString(plain, CultureInfo.InvariantCulture).Trim();
            }
        }

        /// <summary>Lists unsupported package parts (by kind) inside an .xlsx byte image.</summary>
        public static List<string> FindUnsupportedContent(byte[] xlsx)
        {
            var found = new SortedSet<string>(StringComparer.Ordinal);
            using (var ms = new MemoryStream(xlsx, false))
            using (var pkg = SpreadsheetDocument.Open(ms, false))
            {
                // Walk every part reachable through relationships (what Excel and ClosedXML load).
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var stack = new Stack<OpenXmlPartContainer>();
                stack.Push(pkg);
                while (stack.Count > 0)
                {
                    var container = stack.Pop();
                    foreach (var pair in container.Parts)
                    {
                        string name = pair.OpenXmlPart.Uri.OriginalString.Replace('\\', '/').TrimStart('/');
                        if (!seen.Add(name)) continue;
                        ClassifyPart(name, found);
                        ClassifyPartType(pair.OpenXmlPart, found);
                        stack.Push(pair.OpenXmlPart);
                    }
                }
            }
            return found.ToList();
        }

        /// <summary>Same classification by Open XML part type, so a part stored under an unusual path is still caught.</summary>
        private static void ClassifyPartType(OpenXmlPart part, ISet<string> found)
        {
            switch (part)
            {
                case ChartPart _: found.Add("圖表 (chart)"); break;
                case ChartsheetPart _: found.Add("圖表工作表 (chart sheet)"); break;
                case DrawingsPart _: found.Add("繪圖物件 (DrawingML: 圖片／圖表／圖形)"); break;
                case PivotTablePart _: found.Add("樞紐分析表 (pivot table)"); break;
                case PivotTableCacheDefinitionPart _: found.Add("樞紐分析快取 (pivot cache)"); break;
                case ImagePart _: found.Add("圖片／媒體 (picture/media)"); break;
                case EmbeddedObjectPart _:
                case EmbeddedPackagePart _: found.Add("內嵌物件 (embedded object)"); break;
                case EmbeddedControlPersistencePart _:
                case ControlPropertiesPart _: found.Add("表單控制項 (form control)"); break;
                case SlicersPart _: found.Add("交叉分析篩選器 (slicer)"); break;
                case SlicerCachePart _: found.Add("交叉分析篩選器快取 (slicer cache)"); break;
                case TimeLinePart _: found.Add("時間表 (timeline)"); break;
                case TimeLineCachePart _: found.Add("時間表快取 (timeline cache)"); break;
            }
        }

        /// <summary>Adds the kind of unsupported content a package part name denotes, if any.</summary>
        public static void ClassifyPart(string partName, ISet<string> found)
        {
            string name = (partName ?? "").Replace('\\', '/').TrimStart('/');
            foreach (var (prefix, what) in UnsupportedParts)
            {
                if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) found.Add(what);
            }
            if (DrawingMlPart.IsMatch(name)) found.Add("繪圖物件 (DrawingML: 圖片／圖表／圖形)");
            if (name.IndexOf("/charts/", StringComparison.OrdinalIgnoreCase) >= 0) found.Add("圖表 (chart)");
        }

        /// <summary>
        /// Finds the header row: within the first <see cref="HeaderSearchRows"/> rows, the single
        /// row that contains the key column header and every target column header, each exactly
        /// once. Zero or several candidate rows, or a duplicated header inside the row, is an error.
        /// </summary>
        public static ExcelHeaderMatch FindHeaderRow(IXLWorksheet ws, string keyColumn, IEnumerable<string> targetColumns)
        {
            var result = new ExcelHeaderMatch();
            var wanted = new List<string> { NormalizeHeader(keyColumn) };
            foreach (var c in targetColumns)
            {
                string n = NormalizeHeader(c);
                if (!wanted.Contains(n)) wanted.Add(n);
            }
            if (wanted.Any(string.IsNullOrEmpty))
            {
                result.Error = "表頭名稱不可為空白";
                return result;
            }

            int lastCol = ws.LastColumnUsed()?.ColumnNumber() ?? 0;
            int lastRow = Math.Min(HeaderSearchRows, ws.LastRowUsed()?.RowNumber() ?? 0);
            var candidates = new List<int>();
            var duplicates = new List<string>();
            for (int r = 1; r <= lastRow; r++)
            {
                var counts = new Dictionary<string, List<int>>(StringComparer.Ordinal);
                for (int c = 1; c <= lastCol; c++)
                {
                    var cell = ws.Cell(r, c);
                    string text = NormalizeHeader(KeyText(ToPlainValue(cell.CachedValue)));
                    if (text.Length == 0 || !wanted.Contains(text)) continue;
                    if (!counts.TryGetValue(text, out var list)) counts[text] = list = new List<int>();
                    list.Add(c);
                }
                if (wanted.All(w => counts.ContainsKey(w)))
                {
                    candidates.Add(r);
                    foreach (var kv in counts.Where(kv => kv.Value.Count > 1))
                        duplicates.Add($"第 {r} 列的「{kv.Key}」出現 {kv.Value.Count} 次");
                    result.Columns = counts.ToDictionary(kv => kv.Key, kv => kv.Value[0], StringComparer.Ordinal);
                }
            }

            if (candidates.Count == 0)
            {
                result.Columns = new Dictionary<string, int>(StringComparer.Ordinal);
                result.Error = $"前 {HeaderSearchRows} 列中找不到同時含有 {string.Join("、", wanted.Select(w => "「" + w + "」"))} 的表頭列";
                return result;
            }
            if (candidates.Count > 1)
            {
                result.Columns = new Dictionary<string, int>(StringComparer.Ordinal);
                result.Error = $"前 {HeaderSearchRows} 列中有 {candidates.Count} 列都符合表頭條件（第 {string.Join("、", candidates)} 列），無法判定唯一表頭列";
                return result;
            }
            if (duplicates.Count > 0)
            {
                result.Columns = new Dictionary<string, int>(StringComparer.Ordinal);
                result.Error = "表頭欄名重複，無法判定欄位：" + string.Join("；", duplicates);
                return result;
            }
            result.HeaderRow = candidates[0];
            return result;
        }

        /// <summary>
        /// Builds the per-cell plan against a loaded worksheet. Never modifies the worksheet.
        /// Returns the plans plus request-level errors (header, sheet).
        /// </summary>
        public static List<ExcelCellPlan> BuildPlan(IXLWorksheet ws, ExcelCellUpdateRequest req, List<string> errors, out int headerRow)
        {
            headerRow = 0;
            var plans = new List<ExcelCellPlan>();
            var header = FindHeaderRow(ws, req.KeyColumn, req.Updates.Select(u => u.Column ?? ""));
            if (header.Error != null)
            {
                errors.Add(header.Error);
                foreach (var u in req.Updates)
                    plans.Add(new ExcelCellPlan { Key = u.Key, Column = u.Column, NewValue = u.Value, Status = StatusError, Message = "表頭列無法定位" });
                return plans;
            }
            headerRow = header.HeaderRow;
            int keyCol = header.Columns[NormalizeHeader(req.KeyColumn)];
            int lastRow = ws.LastRowUsed()?.RowNumber() ?? headerRow;

            // key → data rows
            var keyRows = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            for (int r = headerRow + 1; r <= lastRow; r++)
            {
                string k = KeyText(ToPlainValue(ws.Cell(r, keyCol).CachedValue));
                if (k.Length == 0) continue;
                if (!keyRows.TryGetValue(k, out var list)) keyRows[k] = list = new List<int>();
                list.Add(r);
            }

            // the same (key, column) requested twice is ambiguous — refuse both
            var pairCount = req.Updates
                .GroupBy(u => (KeyText(u.Key), NormalizeHeader(u.Column)))
                .ToDictionary(g => g.Key, g => g.Count());

            foreach (var u in req.Updates)
            {
                var p = new ExcelCellPlan { Key = u.Key, Column = u.Column, NewValue = u.Value };
                plans.Add(p);
                string key = KeyText(u.Key);
                string col = NormalizeHeader(u.Column);

                if (key.Length == 0) { Fail(p, "key 為空白"); continue; }
                if (!(u.Value is double) && !(u.Value is string)) { Fail(p, "value 只接受數字或字串"); continue; }
                if (u.Value is double dv && (double.IsNaN(dv) || double.IsInfinity(dv))) { Fail(p, "value 不是有限數字"); continue; }
                if (pairCount[(key, col)] > 1) { Fail(p, "同一個 key 與欄位在 updates 中出現多次"); continue; }
                if (!keyRows.TryGetValue(key, out var rows)) { Fail(p, $"鍵值欄「{NormalizeHeader(req.KeyColumn)}」中找不到 key「{key}」"); continue; }
                if (rows.Count > 1) { Fail(p, $"key「{key}」命中 {rows.Count} 列（第 {string.Join("、", rows)} 列），無法判定唯一列"); continue; }

                int row = rows[0];
                int c = header.Columns[col];
                var cell = ws.Cell(row, c);
                p.Row = row;
                p.Col = c;
                p.Cell = cell.Address.ToStringRelative();
                p.OldValue = ToPlainValue(cell.CachedValue);

                if (c == keyCol) { Fail(p, "不可改寫鍵值欄本身"); continue; }
                if (cell.IsMerged())
                {
                    var merged = cell.MergedRange();
                    if (merged != null && !string.Equals(merged.FirstCell().Address.ToStringRelative(), p.Cell, StringComparison.OrdinalIgnoreCase))
                    {
                        Fail(p, $"目標格位於合併儲存格 {merged.RangeAddress.ToStringRelative()} 內、且不是左上角");
                        continue;
                    }
                }
                if (cell.HasFormula)
                {
                    p.OldFormula = "=" + cell.FormulaA1;
                    if (!IsConstantArithmeticFormula(cell.FormulaA1))
                    {
                        Fail(p, "目標格含公式，拒絕覆寫（只允許覆寫純常數算式）");
                        continue;
                    }
                    p.ReplacesConstantFormula = true;
                    p.Changed = true; // the formula itself is removed even when the value matches
                    p.Status = StatusWrite;
                    continue;
                }

                p.Changed = !ValuesEqual(p.OldValue, u.Value);
                p.Status = p.Changed ? StatusWrite : StatusUnchanged;
            }
            return plans;
        }

        private static void Fail(ExcelCellPlan p, string message)
        {
            p.Status = StatusError;
            p.Changed = false;
            p.Message = message;
        }

        public static bool ValuesEqual(object oldPlain, object newValue)
        {
            if (newValue is string ns)
            {
                if (oldPlain == null) return ns.Length == 0;
                return oldPlain is string os && string.Equals(os, ns, StringComparison.Ordinal);
            }
            if (newValue is double nd)
                return oldPlain is double od && od.Equals(nd);
            return false;
        }

        // ---------------------------------------------------------------- full flow

        /// <summary>
        /// Runs the whole tool: validate → plan → (dryRun stops here) → backup → write → save →
        /// reopen and compare → restore from backup on any mismatch. Returns a JSON-friendly
        /// dictionary. <paramref name="now"/> names the backup (injected for tests).
        /// </summary>
        public static Dictionary<string, object> Execute(ExcelCellUpdateRequest req, DateTime now)
        {
            var errors = new List<string>();
            var warnings = new List<string>();
            var result = new Dictionary<string, object>
            {
                ["success"] = false,
                ["dryRun"] = req.DryRun,
                ["filePath"] = req.FilePath,
                ["sheetName"] = req.SheetName,
                ["keyColumn"] = req.KeyColumn,
                ["errors"] = errors,
                ["warnings"] = warnings,
            };

            // ---- request and file validation
            if (string.IsNullOrWhiteSpace(req.FilePath)) errors.Add("請提供 filePath");
            if (string.IsNullOrWhiteSpace(req.SheetName)) errors.Add("請提供 sheetName");
            if (string.IsNullOrWhiteSpace(req.KeyColumn)) errors.Add("請提供 keyColumn");
            if (req.Updates == null || req.Updates.Count == 0) errors.Add("請提供 updates（至少一筆）");
            if (errors.Count > 0) return result;

            if (!Path.IsPathRooted(req.FilePath)) { errors.Add("filePath 必須是絕對路徑"); return result; }
            string ext = Path.GetExtension(req.FilePath);
            if (!string.Equals(ext, ".xlsx", StringComparison.OrdinalIgnoreCase))
            {
                errors.Add(string.Equals(ext, ".xls", StringComparison.OrdinalIgnoreCase)
                    ? "不支援舊版 .xls，只支援 .xlsx（請先在 Excel 另存為 .xlsx）"
                    : $"只支援 .xlsx（收到 {(string.IsNullOrEmpty(ext) ? "無副檔名" : ext)}）");
                return result;
            }
            if (!File.Exists(req.FilePath)) { errors.Add($"找不到檔案：{req.FilePath}"); return result; }

            if ((File.GetAttributes(req.FilePath) & FileAttributes.ReadOnly) != 0)
                errors.Add("檔案為唯讀，拒絕寫入");

            byte[] original;
            try
            {
                // FileShare.ReadWrite lets a preview read a workbook that Excel currently has open.
                using (var fs = new FileStream(req.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var ms = new MemoryStream())
                {
                    fs.CopyTo(ms);
                    original = ms.ToArray();
                }
            }
            catch (Exception ex)
            {
                errors.Add($"無法讀取檔案：{ex.Message}");
                return result;
            }

            List<string> unsupported;
            try { unsupported = FindUnsupportedContent(original); }
            catch (Exception ex) { errors.Add($"不是有效的 .xlsx 檔案：{ex.Message}"); return result; }
            if (unsupported.Count > 0)
                errors.Add("活頁簿含有 " + string.Join("、", unsupported)
                    + "：以 ClosedXML 存檔會遺失這些物件（無聲的資料毀損），拒絕寫入");

            string lockProblem = LockProblem(req.FilePath);
            if (lockProblem != null)
            {
                if (req.DryRun) warnings.Add(lockProblem + "；實際寫入前請先關閉該檔案");
                else errors.Add(lockProblem);
            }

            List<ExcelCellPlan> plans;
            int headerRow;
            try
            {
                using (var wb = Load(original))
                {
                    if (!wb.TryGetWorksheet(req.SheetName, out var ws))
                    {
                        errors.Add($"找不到工作表「{req.SheetName}」（現有：{string.Join("、", wb.Worksheets.Select(w => w.Name))}）");
                        return result;
                    }
                    plans = BuildPlan(ws, req, errors, out headerRow);
                }
            }
            catch (Exception ex)
            {
                errors.Add($"無法開啟活頁簿：{ex.Message}");
                return result;
            }

            int errorCount = plans.Count(p => p.Status == StatusError);
            var toWrite = plans.Where(p => p.Status == StatusWrite).ToList();
            result["headerRow"] = headerRow;
            result["cells"] = plans.Select(p => p.ToDictionary()).ToList();
            result["summary"] = new Dictionary<string, object>
            {
                ["requested"] = plans.Count,
                ["toWrite"] = toWrite.Count,
                ["unchanged"] = plans.Count(p => p.Status == StatusUnchanged),
                ["errors"] = errorCount,
                ["replacesConstantFormula"] = plans.Count(p => p.ReplacesConstantFormula),
            };
            foreach (var p in plans.Where(p => p.Status == StatusError))
                errors.Add($"{p.Key} / {p.Column}{(p.Cell != null ? " (" + p.Cell + ")" : "")}：{p.Message}");

            if (req.DryRun)
            {
                result["success"] = errors.Count == 0;
                result["message"] = errors.Count == 0
                    ? $"預覽：{toWrite.Count} 格將寫入、{plans.Count(p => p.Status == StatusUnchanged)} 格不變。未修改檔案；確認後以 dryRun=false 寫入。"
                    : "預覽發現錯誤；有任何錯誤時 dryRun=false 會整批拒寫。未修改檔案。";
                result["note"] = "寫入後不會重算公式；依賴這些格的公式結果要在 Excel 開啟後才會更新。";
                return result;
            }

            if (errors.Count > 0)
            {
                result["message"] = "有錯誤，整批不寫入（all-or-nothing）。未修改檔案。";
                return result;
            }
            if (toWrite.Count == 0)
            {
                result["success"] = true;
                result["written"] = 0;
                result["message"] = "所有目標格的值都已相同，無需寫入（未建立備份、未修改檔案）。";
                return result;
            }

            // ---- backup
            string backupPath;
            try { backupPath = CreateBackup(req.FilePath, original, now); }
            catch (Exception ex)
            {
                errors.Add($"建立備份失敗，未寫入：{ex.Message}");
                return result;
            }
            result["backupPath"] = backupPath;

            // ---- write + save (to a temp file first, then replace the original)
            string tempPath = Path.Combine(Path.GetDirectoryName(req.FilePath) ?? "", ".mcp-tmp-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".xlsx");
            try
            {
                using (var wb = Load(original))
                {
                    var ws = wb.Worksheet(req.SheetName);
                    foreach (var p in toWrite)
                    {
                        var cell = ws.Cell(p.Row, p.Col);
                        if (p.NewValue is double d) cell.SetValue(d);
                        else cell.SetValue((string)p.NewValue);
                        if (req.MarkChanges) cell.Style.Font.FontColor = XLColor.Red;
                    }
                    wb.SaveAs(tempPath);
                }
                File.Copy(tempPath, req.FilePath, true);
            }
            catch (Exception ex)
            {
                TryDelete(tempPath);
                string restore = Restore(backupPath, req.FilePath);
                errors.Add($"寫入或存檔失敗：{ex.Message}；{restore}");
                return result;
            }
            TryDelete(tempPath);

            // ---- reopen and compare
            var mismatches = Verify(req, original, toWrite);
            result["verification"] = new Dictionary<string, object>
            {
                ["passed"] = mismatches.Count == 0,
                ["checkedCells"] = toWrite.Count,
                ["mismatches"] = mismatches,
            };
            if (mismatches.Count > 0)
            {
                string restore = Restore(backupPath, req.FilePath);
                errors.Add("存檔後回讀比對不符；" + restore);
                result["message"] = "回讀驗證失敗，已嘗試以備份還原。";
                return result;
            }

            result["success"] = true;
            result["written"] = toWrite.Count;
            result["markedRed"] = req.MarkChanges;
            result["message"] = $"已寫入 {toWrite.Count} 格，回讀比對通過。備份：{backupPath}";
            result["note"] = "寫入後不會重算公式；依賴這些格的公式結果要在 Excel 開啟後才會更新。";
            return result;
        }

        private static XLWorkbook Load(byte[] bytes) => new XLWorkbook(new MemoryStream(bytes, false));

        /// <summary>Null when the file can be opened for exclusive write; otherwise the reason.</summary>
        public static string LockProblem(string path)
        {
            try
            {
                using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                return null;
            }
            catch (UnauthorizedAccessException)
            {
                return "檔案無寫入權限（唯讀或權限不足）";
            }
            catch (IOException ex)
            {
                return $"檔案被其他程式鎖定（可能正在 Excel 中開啟）：{ex.Message}";
            }
        }

        public static string BackupPathFor(string filePath, DateTime now)
        {
            string dir = Path.GetDirectoryName(filePath) ?? "";
            string stem = Path.GetFileNameWithoutExtension(filePath);
            return Path.Combine(dir, $"{stem}.bak-{now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}.xlsx");
        }

        private static string CreateBackup(string filePath, byte[] original, DateTime now)
        {
            string path = BackupPathFor(filePath, now);
            // never overwrite an earlier backup taken in the same second
            for (int n = 2; File.Exists(path); n++)
            {
                if (n > 99) throw new IOException("同一秒內的備份檔名已用盡");
                path = BackupPathFor(filePath, now).Replace(".xlsx", $"-{n}.xlsx");
            }
            using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                fs.Write(original, 0, original.Length);
            var check = File.ReadAllBytes(path);
            if (!check.SequenceEqual(original)) throw new IOException("備份檔內容與原檔不一致");
            return path;
        }

        private static string Restore(string backupPath, string filePath)
        {
            try
            {
                File.Copy(backupPath, filePath, true);
                return $"已由備份還原：{backupPath}";
            }
            catch (Exception ex)
            {
                return $"自動還原失敗（{ex.Message}），請手動以備份檔還原：{backupPath}";
            }
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ }
        }

        /// <summary>
        /// Reopens the saved file. Target cells must hold the new value and no formula. Every other
        /// cell in every sheet must keep its formula text, and every other non-formula cell its
        /// value (cached formula results are not compared: they may legitimately go stale).
        /// </summary>
        private static List<string> Verify(ExcelCellUpdateRequest req, byte[] original, List<ExcelCellPlan> written)
        {
            var problems = new List<string>();
            try
            {
                byte[] saved = File.ReadAllBytes(req.FilePath);
                var unsupportedAfter = FindUnsupportedContent(saved);
                using (var before = Load(original))
                using (var after = Load(saved))
                {
                    var targets = new HashSet<string>(written.Select(p => p.Cell), StringComparer.OrdinalIgnoreCase);
                    var wsAfter = after.Worksheet(req.SheetName);
                    foreach (var p in written)
                    {
                        var cell = wsAfter.Cell(p.Row, p.Col);
                        if (cell.HasFormula) problems.Add($"{p.Cell}：回讀仍含公式");
                        object got = ToPlainValue(cell.CachedValue);
                        if (!ValuesEqual(got, p.NewValue)) problems.Add($"{p.Cell}：預期 {p.NewValue}，回讀 {got ?? "(空白)"}");
                    }

                    var namesBefore = before.Worksheets.Select(w => w.Name).ToList();
                    var namesAfter = after.Worksheets.Select(w => w.Name).ToList();
                    if (!namesBefore.SequenceEqual(namesAfter)) problems.Add("工作表清單在存檔後改變");

                    foreach (var wsBefore in before.Worksheets)
                    {
                        if (!after.TryGetWorksheet(wsBefore.Name, out var wsA)) continue;
                        bool isTarget = string.Equals(wsBefore.Name, wsAfter.Name, StringComparison.OrdinalIgnoreCase);
                        var addresses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var c in wsBefore.CellsUsed(XLCellsUsedOptions.Contents)) addresses.Add(c.Address.ToStringRelative());
                        foreach (var c in wsA.CellsUsed(XLCellsUsedOptions.Contents)) addresses.Add(c.Address.ToStringRelative());
                        foreach (var addr in addresses)
                        {
                            if (isTarget && targets.Contains(addr)) continue;
                            var b = wsBefore.Cell(addr);
                            var a = wsA.Cell(addr);
                            string fb = b.HasFormula ? b.FormulaA1 : null;
                            string fa = a.HasFormula ? a.FormulaA1 : null;
                            if (!string.Equals(fb, fa, StringComparison.Ordinal))
                            {
                                problems.Add($"{wsBefore.Name}!{addr}：公式在存檔後改變");
                                continue;
                            }
                            if (fb != null) continue;
                            object vb = ToPlainValue(b.CachedValue), va = ToPlainValue(a.CachedValue);
                            if (!Equals(vb, va)) problems.Add($"{wsBefore.Name}!{addr}：非目標格的值在存檔後改變");
                        }
                        if (problems.Count > 50) { problems.Add("（差異過多，已截斷）"); break; }
                    }
                }
                if (unsupportedAfter.Count > 0) problems.Add("存檔後出現不支援的物件：" + string.Join("、", unsupportedAfter));
            }
            catch (Exception ex)
            {
                problems.Add($"回讀失敗：{ex.Message}");
            }
            return problems;
        }
    }
}
