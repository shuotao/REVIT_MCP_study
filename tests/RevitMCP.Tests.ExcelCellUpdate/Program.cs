using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ClosedXML.Excel;
using DocumentFormat.OpenXml.Packaging;
using RevitMCP.Core;

namespace RevitMCP.Tests.ExcelCellUpdate
{
    /// <summary>
    /// Checks for update_excel_cells (#170). Unlike most harnesses this one runs the real write
    /// path end to end — header search, key lookup, formula refusal, all-or-nothing, backup,
    /// save, reopen-and-compare, red marking, idempotent re-run, file refusals — because
    /// ExcelCellUpdater has no Revit dependency. Every workbook is generated here with neutral
    /// sample data in a temporary folder that is deleted at the end.
    /// Not covered: the restore-from-backup branch after a read-back mismatch (no way to force
    /// ClosedXML to save wrong data on purpose), and real Excel recalculation.
    /// Exit code 0 = every check passed.
    /// </summary>
    internal static class Program
    {
        private static int _checks, _failures;
        private static string _dir;
        private static readonly DateTime Stamp = new DateTime(2026, 1, 2, 3, 4, 5);

        private static int Main()
        {
            _dir = Path.Combine(Path.GetTempPath(), "revitmcp-excel-test-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(_dir);
            try
            {
                PureHelpers();
                HeaderSearch();
                Planning();
                DryRun();
                AllOrNothing();
                Write();
                FileRefusals();
                UnsupportedContent();
            }
            finally
            {
                foreach (var f in Directory.GetFiles(_dir)) File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(_dir, true);
            }
            Console.WriteLine($"[harness] {_checks - _failures}/{_checks} checks passed");
            return _failures == 0 ? 0 : 1;
        }

        private static void Check(string name, object expected, object actual)
        {
            _checks++;
            if (Equals(expected, actual)) return;
            _failures++;
            Console.WriteLine($"  FAIL {name}: expected {expected ?? "null"}, got {actual ?? "null"}");
        }

        // ------------------------------------------------------------ sample workbook

        /// <summary>
        /// Sheet "Qty": two title rows, header on row 3, data rows 4-8.
        ///   A: Item  B: Area (m2) [header text with a line break]  C: Count  D: Total (=B*C)  E: Note
        /// Row 6 has a constant formula in Count (=3+4); row 7 a duplicated key; row 8 a merged Note.
        /// Sheet "Other" holds an unrelated formula that must survive the save.
        /// </summary>
        private static string Sample(string name = null)
        {
            string path = Path.Combine(_dir, (name ?? "sample-" + Guid.NewGuid().ToString("N").Substring(0, 6)) + ".xlsx");
            using (var wb = new XLWorkbook())
            {
                var ws = wb.AddWorksheet("Qty");
                ws.Cell(1, 1).Value = "Sample quantity sheet";
                ws.Cell(2, 1).Value = "Area (m2)"; // decoy: a lone header-like text above the real header
                ws.Cell(3, 1).Value = "Item";
                ws.Cell(3, 2).Value = "Area\n(m2)";
                ws.Cell(3, 3).Value = "Count";
                ws.Cell(3, 4).Value = "Total";
                ws.Cell(3, 5).Value = "Note";
                Row(ws, 4, "R-01", 10.5, 2, "first");
                Row(ws, 5, 101, 20, 1, "numeric key");
                Row(ws, 6, "R-03", 7, 0, "constant formula row");
                ws.Cell(6, 3).FormulaA1 = "3+4";
                Row(ws, 7, "DUP", 1, 1, "dup a");
                Row(ws, 8, "DUP", 2, 2, "dup b");
                Row(ws, 9, "R-09", 3, 3, "merged");
                ws.Range(9, 5, 9, 6).Merge();
                ws.Cell(10, 1).Value = "R-10";
                ws.Cell(10, 6).Value = "inside merge test"; // F10 alone (not merged)
                var other = wb.AddWorksheet("Other");
                other.Cell(1, 1).Value = 5;
                other.Cell(1, 2).FormulaA1 = "Qty!B4*2";
                other.Cell(2, 1).Value = "untouched text";
                wb.SaveAs(path);
            }
            return path;
        }

        private static void Row(IXLWorksheet ws, int r, object key, double area, double count, string note)
        {
            if (key is int i) ws.Cell(r, 1).Value = i; else ws.Cell(r, 1).Value = (string)key;
            ws.Cell(r, 2).Value = area;
            ws.Cell(r, 3).Value = count;
            ws.Cell(r, 4).FormulaA1 = $"B{r}*C{r}";
            ws.Cell(r, 5).Value = note;
        }

        private static ExcelCellUpdateRequest Req(string path, bool dryRun, params (string key, string col, object value)[] updates) =>
            new ExcelCellUpdateRequest
            {
                FilePath = path,
                SheetName = "Qty",
                KeyColumn = "Item",
                DryRun = dryRun,
                Updates = updates.Select(u => new ExcelCellUpdateItem { Key = u.key, Column = u.col, Value = u.value }).ToList(),
            };

        private static List<Dictionary<string, object>> Cells(Dictionary<string, object> r) =>
            r.TryGetValue("cells", out var c) ? (List<Dictionary<string, object>>)c : new List<Dictionary<string, object>>();

        private static List<string> Errors(Dictionary<string, object> r) => (List<string>)r["errors"];

        private static string Backups(string path) =>
            string.Join("|", Directory.GetFiles(Path.GetDirectoryName(path), Path.GetFileNameWithoutExtension(path) + ".bak-*").Select(Path.GetFileName));

        // ------------------------------------------------------------ slices

        private static void PureHelpers()
        {
            Console.WriteLine("pure helpers");
            Check("=10+4 is constant", true, ExcelCellUpdater.IsConstantArithmeticFormula("=10+4"));
            Check("3+4 (ClosedXML form) is constant", true, ExcelCellUpdater.IsConstantArithmeticFormula("3+4"));
            Check("(2.5+3)*4/2-1 is constant", true, ExcelCellUpdater.IsConstantArithmeticFormula("(2.5+3)*4/2-1"));
            Check("cell reference is not constant", false, ExcelCellUpdater.IsConstantArithmeticFormula("A1+1"));
            Check("absolute reference is not constant", false, ExcelCellUpdater.IsConstantArithmeticFormula("$A$1"));
            Check("function is not constant", false, ExcelCellUpdater.IsConstantArithmeticFormula("SUM(1,2)"));
            Check("cross-sheet reference is not constant", false, ExcelCellUpdater.IsConstantArithmeticFormula("Other!1"));
            Check("exponent notation is not constant", false, ExcelCellUpdater.IsConstantArithmeticFormula("1E3"));
            Check("power operator is not constant", false, ExcelCellUpdater.IsConstantArithmeticFormula("2^3"));
            Check("percent is not constant", false, ExcelCellUpdater.IsConstantArithmeticFormula("50%"));
            Check("unbalanced parentheses are not constant", false, ExcelCellUpdater.IsConstantArithmeticFormula("(1+2"));
            Check("operators without digits are not constant", false, ExcelCellUpdater.IsConstantArithmeticFormula("+-"));
            Check("empty is not constant", false, ExcelCellUpdater.IsConstantArithmeticFormula(""));

            Check("header normalisation collapses line breaks", "Area (m2)", ExcelCellUpdater.NormalizeHeader("  Area\r\n (m2) "));
            Check("number key text", "101", ExcelCellUpdater.KeyText(101.0));
            Check("decimal key text", "1.5", ExcelCellUpdater.KeyText(1.5));
            Check("text key is trimmed", "R-01", ExcelCellUpdater.KeyText(" R-01 "));

            Check("plain number", 3.5, ExcelCellUpdater.ToPlainValue(XLCellValue.FromObject(3.5)));
            Check("plain text", "x", ExcelCellUpdater.ToPlainValue(XLCellValue.FromObject("x")));
            Check("plain blank", null, ExcelCellUpdater.ToPlainValue(Blank.Value));
            Check("plain boolean", true, ExcelCellUpdater.ToPlainValue(XLCellValue.FromObject(true)));

            Check("backup name", Path.Combine("d", "book.bak-20260102-030405.xlsx"), ExcelCellUpdater.BackupPathFor(Path.Combine("d", "book.xlsx"), Stamp));

            var found = new SortedSet<string>();
            ExcelCellUpdater.ClassifyPart("/xl/drawings/vmlDrawing1.vml", found);
            Check("legacy comment VML is allowed", 0, found.Count);
            ExcelCellUpdater.ClassifyPart("/xl/drawings/drawing1.xml", found);
            Check("DrawingML part is refused", 1, found.Count);
            ExcelCellUpdater.ClassifyPart("/xl/pivotTables/pivotTable1.xml", found);
            ExcelCellUpdater.ClassifyPart("/xl/charts/chart1.xml", found);
            ExcelCellUpdater.ClassifyPart("/xl/media/image1.png", found);
            Check("pivot, chart and media parts are refused", 4, found.Count);
            var nested = new SortedSet<string>();
            ExcelCellUpdater.ClassifyPart("/xl/drawings/charts/chart1.xml", nested);
            Check("chart part under drawings/ is refused", true, nested.Contains("圖表 (chart)"));
        }

        private static void HeaderSearch()
        {
            Console.WriteLine("header search");
            using (var wb = new XLWorkbook(Sample()))
            {
                var ws = wb.Worksheet("Qty");
                var h = ExcelCellUpdater.FindHeaderRow(ws, "Item", new[] { "Area (m2)", "Count" });
                Check("header found below title rows", 3, h.HeaderRow);
                Check("header with a line break matches", 2, h.Columns["Area (m2)"]);
                Check("no header error", null, h.Error);

                h = ExcelCellUpdater.FindHeaderRow(ws, "Item", new[] { "Missing" });
                Check("missing column → error", true, h.Error != null);

                ws.Cell(31, 1).Value = "Item"; ws.Cell(31, 3).Value = "Count";
                h = ExcelCellUpdater.FindHeaderRow(ws, "Item", new[] { "Count" });
                Check("header-like row beyond row 30 is ignored", 3, h.HeaderRow);

                ws.Cell(20, 1).Value = "Item"; ws.Cell(20, 3).Value = "Count";
                h = ExcelCellUpdater.FindHeaderRow(ws, "Item", new[] { "Count" });
                Check("two header rows → error", true, h.Error != null && h.Error.Contains("20"));
            }
            using (var wb = new XLWorkbook(Sample()))
            {
                var ws = wb.Worksheet("Qty");
                ws.Cell(3, 7).Value = "Count";
                var h = ExcelCellUpdater.FindHeaderRow(ws, "Item", new[] { "Count" });
                Check("duplicated header text → error", true, h.Error != null && h.Error.Contains("重複"));
            }
        }

        private static void Planning()
        {
            Console.WriteLine("planning");
            var r = ExcelCellUpdater.Execute(Req(Sample(), true,
                ("R-01", "Count", 5.0),          // write
                ("101", "Area (m2)", 20.0),      // unchanged, numeric key matched as text
                ("R-03", "Count", 9.0),          // constant formula → write + flag
                ("R-01", "Total", 1.0),          // real formula → error
                ("NOPE", "Count", 1.0),          // key not found
                ("DUP", "Count", 1.0),           // key on two rows
                ("R-01", "Item", "X"),           // key column itself
                ("R-01", "Note", "a"),           // duplicated pair (with next)
                ("R-01", "Note", "b"),
                ("R-09", "Note", "ok")           // merged anchor (E9) is writable
            ), Stamp);
            var cells = Cells(r);
            string S(int i) => (string)cells[i]["status"];
            Check("write status", "write", S(0));
            Check("old value is a plain number", 2.0, cells[0]["oldValue"]);
            Check("cell address", "C4", cells[0]["cell"]);
            Check("numeric key unchanged", "unchanged", S(1));
            Check("constant formula is writable", "write", S(2));
            Check("constant formula is flagged", true, cells[2].ContainsKey("replacesConstantFormula"));
            Check("constant formula listed", "=3+4", cells[2]["oldFormula"]);
            Check("real formula is refused", "error", S(3));
            Check("refused formula is listed", "=B4*C4", cells[3]["oldFormula"]);
            Check("cached formula value is a plain number or null", true, cells[3]["oldValue"] == null || cells[3]["oldValue"] is double);
            Check("missing key is an error", "error", S(4));
            Check("duplicated key is an error", "error", S(5));
            Check("key column cannot be written", "error", S(6));
            Check("duplicated pair is an error (1)", "error", S(7));
            Check("duplicated pair is an error (2)", "error", S(8));
            Check("merged anchor is writable", "write", S(9));
            Check("no value in the plan is an XLCellValue", false,
                cells.Any(c => c["oldValue"] is XLCellValue || c["newValue"] is XLCellValue));
            Check("errors make the preview unsuccessful", false, r["success"]);

            // merged non-anchor: F9 is inside E9:F9 — needs a header for column F
            string p = Sample();
            using (var wb = new XLWorkbook(p)) { wb.Worksheet("Qty").Cell(3, 6).Value = "Extra"; wb.Save(); }
            r = ExcelCellUpdater.Execute(Req(p, true, ("R-09", "Extra", "x"), ("R-10", "Extra", "y")), Stamp);
            Check("merged non-anchor is an error", "error", Cells(r)[0]["status"]);
            Check("ordinary cell next to it is writable", "write", Cells(r)[1]["status"]);

            r = ExcelCellUpdater.Execute(Req(Sample(), true, ("R-01", "Count", null)), Stamp);
            Check("null value is an error", "error", Cells(r)[0]["status"]);

            var req = Req(Sample(), true, ("R-01", "Count", 1.0));
            req.SheetName = "Nope";
            r = ExcelCellUpdater.Execute(req, Stamp);
            Check("unknown sheet is an error", true, Errors(r).Any(e => e.Contains("Nope")));
        }

        private static void DryRun()
        {
            Console.WriteLine("dry run");
            string path = Sample();
            byte[] before = File.ReadAllBytes(path);
            var r = ExcelCellUpdater.Execute(Req(path, true, ("R-01", "Count", 5.0)), Stamp);
            Check("dry run succeeds", true, r["success"]);
            Check("dry run leaves the file byte-identical", true, before.SequenceEqual(File.ReadAllBytes(path)));
            Check("dry run makes no backup", "", Backups(path));
            Check("dry run mentions recalculation", true, ((string)r["note"]).Contains("重算"));

            var req = Req(path, true, ("R-01", "Count", 5.0));
            req.Updates.Clear();
            Check("empty updates is refused", false, ExcelCellUpdater.Execute(req, Stamp)["success"]);
        }

        private static void AllOrNothing()
        {
            Console.WriteLine("all or nothing");
            string path = Sample();
            byte[] before = File.ReadAllBytes(path);
            var r = ExcelCellUpdater.Execute(Req(path, false, ("R-01", "Count", 5.0), ("NOPE", "Count", 1.0)), Stamp);
            Check("one error refuses the batch", false, r["success"]);
            Check("refused batch leaves the file byte-identical", true, before.SequenceEqual(File.ReadAllBytes(path)));
            Check("refused batch makes no backup", "", Backups(path));
        }

        private static void Write()
        {
            Console.WriteLine("write");
            string path = Sample("book");
            byte[] original = File.ReadAllBytes(path);
            var r = ExcelCellUpdater.Execute(Req(path, false, ("R-01", "Count", 5.0), ("R-03", "Count", 9.0), ("101", "Note", "changed text"), ("101", "Area (m2)", 20.0)), Stamp);
            Check("write succeeds", true, r["success"]);
            Check("written count excludes unchanged", 3, r["written"]);
            var verification = (Dictionary<string, object>)r["verification"];
            Check("read-back passed", true, verification["passed"]);
            string backup = (string)r["backupPath"];
            Check("backup is next to the file with a timestamp", Path.Combine(_dir, "book.bak-20260102-030405.xlsx"), backup);
            Check("backup holds the original bytes", true, original.SequenceEqual(File.ReadAllBytes(backup)));

            using (var wb = new XLWorkbook(path))
            {
                var ws = wb.Worksheet("Qty");
                Check("number written", 5.0, ws.Cell("C4").GetValue<double>());
                Check("constant formula replaced", false, ws.Cell("C6").HasFormula);
                Check("constant formula value", 9.0, ws.Cell("C6").GetValue<double>());
                Check("text written", "changed text", ws.Cell("E5").GetString());
                Check("changed cell is red", XLColor.Red, ws.Cell("C4").Style.Font.FontColor);
                Check("unchanged cell is not red", false, ws.Cell("B5").Style.Font.FontColor.Equals(XLColor.Red));
                Check("dependent formula kept", "B4*C4", ws.Cell("D4").FormulaA1);
                Check("other sheet formula kept", "Qty!B4*2", wb.Worksheet("Other").Cell("B1").FormulaA1);
                Check("other sheet text kept", "untouched text", wb.Worksheet("Other").Cell("A2").GetString());
                Check("title row kept", "Sample quantity sheet", ws.Cell("A1").GetString());
                Check("merge kept", true, ws.Cell("E9").IsMerged());
            }
            Check("no temp file left behind", 0, Directory.GetFiles(_dir, ".mcp-tmp-*").Length);

            // idempotent re-run: nothing to write, no second backup
            var again = ExcelCellUpdater.Execute(Req(path, false, ("R-01", "Count", 5.0), ("R-03", "Count", 9.0), ("101", "Note", "changed text")), Stamp.AddSeconds(1));
            Check("re-run succeeds", true, again["success"]);
            Check("re-run writes nothing", 0, again["written"]);
            Check("re-run makes no new backup", "book.bak-20260102-030405.xlsx", Backups(path));

            // same-second second write never overwrites the first backup
            var third = ExcelCellUpdater.Execute(Req(path, false, ("R-01", "Count", 6.0)), Stamp);
            Check("same-second write succeeds", true, third["success"]);
            Check("same-second backup gets a counter", Path.Combine(_dir, "book.bak-20260102-030405-2.xlsx"), third["backupPath"]);

            // markChanges=false leaves the font alone
            string plain = Sample();
            var req = Req(plain, false, ("R-01", "Count", 8.0));
            req.MarkChanges = false;
            Check("unmarked write succeeds", true, ExcelCellUpdater.Execute(req, Stamp)["success"]);
            using (var wb = new XLWorkbook(plain))
                Check("unmarked cell is not red", false, wb.Worksheet("Qty").Cell("C4").Style.Font.FontColor.Equals(XLColor.Red));
        }

        private static void FileRefusals()
        {
            Console.WriteLine("file refusals");
            var r = ExcelCellUpdater.Execute(Req(Path.Combine(_dir, "old.xls"), true, ("R-01", "Count", 1.0)), Stamp);
            Check(".xls is refused", true, Errors(r).Any(e => e.Contains(".xls")));
            r = ExcelCellUpdater.Execute(Req(Path.Combine(_dir, "macro.xlsm"), true, ("R-01", "Count", 1.0)), Stamp);
            Check(".xlsm is refused", false, r["success"]);
            r = ExcelCellUpdater.Execute(Req("relative.xlsx", true, ("R-01", "Count", 1.0)), Stamp);
            Check("relative path is refused", true, Errors(r).Any(e => e.Contains("絕對路徑")));
            r = ExcelCellUpdater.Execute(Req(Path.Combine(_dir, "missing.xlsx"), true, ("R-01", "Count", 1.0)), Stamp);
            Check("missing file is refused", false, r["success"]);

            string ro = Sample();
            File.SetAttributes(ro, FileAttributes.ReadOnly);
            byte[] roBytes = File.ReadAllBytes(ro);
            r = ExcelCellUpdater.Execute(Req(ro, false, ("R-01", "Count", 5.0)), Stamp);
            Check("read-only file is refused", true, Errors(r).Any(e => e.Contains("唯讀")));
            Check("read-only file untouched", true, roBytes.SequenceEqual(File.ReadAllBytes(ro)));
            File.SetAttributes(ro, FileAttributes.Normal);

            string locked = Sample();
            byte[] lockedBytes = File.ReadAllBytes(locked);
            using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            {
                r = ExcelCellUpdater.Execute(Req(locked, true, ("R-01", "Count", 5.0)), Stamp);
                Check("locked file can still be previewed", true, r["success"]);
                Check("locked file preview warns", true, ((List<string>)r["warnings"]).Any(w => w.Contains("鎖定")));
                r = ExcelCellUpdater.Execute(Req(locked, false, ("R-01", "Count", 5.0)), Stamp);
                Check("locked file write is refused", true, Errors(r).Any(e => e.Contains("鎖定")));
            }
            Check("locked file untouched", true, lockedBytes.SequenceEqual(File.ReadAllBytes(locked)));
            Check("locked file got no backup", "", Backups(locked));
        }

        private static void UnsupportedContent()
        {
            Console.WriteLine("unsupported content");

            // picture (real, via ClosedXML)
            string pic = Sample();
            using (var wb = new XLWorkbook(pic))
            {
                using (var png = new MemoryStream(Convert.FromBase64String(OnePixelPng)))
                    wb.Worksheet("Qty").AddPicture(png).MoveTo(wb.Worksheet("Qty").Cell("H2"));
                wb.Save();
            }
            ExpectRefused("picture", pic);

            // pivot table (real, via ClosedXML)
            string pivot = Sample();
            using (var wb = new XLWorkbook(pivot))
            {
                var src = wb.Worksheet("Qty").Range("A3:C6");
                var target = wb.AddWorksheet("Pivot");
                var pt = target.PivotTables.Add("pt1", target.Cell(1, 1), src);
                pt.RowLabels.Add("Item");
                pt.Values.Add("Count");
                wb.Save();
            }
            ExpectRefused("pivot table", pivot);

            // chart: ClosedXML cannot author charts, so add the chart part with the Open XML SDK
            string chart = Sample();
            using (var doc = SpreadsheetDocument.Open(chart, true))
            {
                var wsPart = doc.WorkbookPart.WorksheetParts.First();
                var drawings = wsPart.AddNewPart<DrawingsPart>();
                drawings.AddNewPart<ChartPart>();
            }
            ExpectRefused("chart", chart);
            using (var ms = new MemoryStream(File.ReadAllBytes(chart)))
                Check("chart is named as such", true, ExcelCellUpdater.FindUnsupportedContent(ms.ToArray()).Contains("圖表 (chart)"));

            // a plain workbook is not refused
            var ok = ExcelCellUpdater.Execute(Req(Sample(), true, ("R-01", "Count", 5.0)), Stamp);
            Check("plain workbook is accepted", true, ok["success"]);
        }

        private static void ExpectRefused(string what, string path)
        {
            byte[] before = File.ReadAllBytes(path);
            var r = ExcelCellUpdater.Execute(Req(path, false, ("R-01", "Count", 5.0)), Stamp);
            Check($"{what}: write refused", false, r["success"]);
            Check($"{what}: reason given", true, Errors(r).Any(e => e.Contains("ClosedXML")));
            Check($"{what}: file untouched", true, before.SequenceEqual(File.ReadAllBytes(path)));
            Check($"{what}: no backup", "", Backups(path));
            var preview = ExcelCellUpdater.Execute(Req(path, true, ("R-01", "Count", 5.0)), Stamp);
            Check($"{what}: preview reports it too", false, preview["success"]);
        }

        // 1x1 transparent PNG
        private const string OnePixelPng =
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==";
    }
}
