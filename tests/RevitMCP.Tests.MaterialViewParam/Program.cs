using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using RevitMCP.Core.MaterialViewParam;
using RevitMCP.Tests;

namespace RevitMCP.Tests.MaterialViewParam
{
    /// <summary>
    /// Exercises the pure logic behind the wave T-C2 (#174) experimental tools:
    /// batch_edit_materials name pre-check (NFKC, case-insensitive), the scale parser shared by
    /// batch_set_view_scale / create_plans_by_level, batch_set_element_parameters conflict merging,
    /// floor-level parsing and ordering (domain/floor-level-ordering.md) and plan view naming.
    ///
    /// What needs a live model is NOT covered: material reads/writes and in-transaction read-back,
    /// SpatialElementGeometryCalculator face reconciliation, ViewPlan.Create / dependent views,
    /// View.Scale writability, parameter lookup and SetValueString. Those need Revit.
    ///
    /// Expected values are hand-written literals. Sample names are neutral. Exit code 0 = all passed.
    /// </summary>
    internal static class Program
    {
        private static int _failures;
        private static int _checks;

        private static int Main()
        {
            if (!RevitAssemblies.TryInstallResolver()) return 2;
            try
            {
                return Run();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[harness] FATAL {ex.GetType().FullName}: {ex.Message}");
                if (ex.InnerException != null)
                    Console.WriteLine($"[harness]   inner {ex.InnerException.GetType().FullName}: {ex.InnerException.Message}");
                return 2;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int Run()
        {
            Console.WriteLine($"[harness] target: {typeof(MaterialRenamePlanner).Assembly.Location}");
            Console.WriteLine();

            NameKeyChecks();
            RenameChecks();
            ScaleChecks();
            MergeChecks();
            FloorChecks();
            ViewNameChecks();

            Console.WriteLine();
            Console.WriteLine($"[harness] {_checks - _failures}/{_checks} passed");
            return _failures == 0 ? 0 : 1;
        }

        // ---------- name key ----------

        private static void NameKeyChecks()
        {
            Console.WriteLine("name key");
            Check("full-width letters equal half-width", true, NameKey.SameName("ＡＢＣ", "abc"));
            Check("case-insensitive", true, NameKey.SameName("Concrete", "CONCRETE"));
            Check("different names differ", false, NameKey.SameName("Concrete", "Concrete 2"));
        }

        // ---------- batch_edit_materials rename plan ----------

        private static List<RenameInput> Sel(params object[] pairs)
        {
            var list = new List<RenameInput>();
            for (int i = 0; i < pairs.Length; i += 2) list.Add(new RenameInput { Id = Convert.ToInt64(pairs[i]), CurrentName = (string)pairs[i + 1] });
            return list;
        }

        private static RenamePlanRow Row(RenamePlan p, long id) => p.Rows.First(r => r.Id == id);

        private static void RenameChecks()
        {
            Console.WriteLine("rename plan");

            // prefix + suffix, no clash
            var p = MaterialRenamePlanner.Plan(Sel(1, "Wood", 2, "Glass"), new[] { "Steel" }, new RenameRule { Prefix = "A-", Suffix = "-01" });
            Check("prefix/suffix applied", "A-Wood-01", Row(p, 1).NewName);
            Check("clean plan not blocked", false, p.HasBlocked);
            Check("rename count", 2, p.RenameCount);

            // find/replace is literal and case-insensitive by default
            p = MaterialRenamePlanner.Plan(Sel(1, "Paint (old).x"), new string[0], new RenameRule { Find = "(OLD).", Replace = "$1new" });
            Check("find is literal, replace does not expand $1", "Paint $1newx", Row(p, 1).NewName);

            p = MaterialRenamePlanner.Plan(Sel(1, "Tile OLD"), new string[0], new RenameRule { Find = "old", Replace = "New", MatchCase = true });
            Check("matchCase=true does not hit different case", RenameStatus.Unchanged, Row(p, 1).Status);
            Check("all unchanged gives warning", true, p.Warnings.Any(w => w.Contains("沒有材質名稱需要變更")));

            // empty new name
            p = MaterialRenamePlanner.Plan(Sel(1, "Temp"), new string[0], new RenameRule { Find = "Temp", Replace = "" });
            Check("empty new name blocked", RenameStatus.Blocked, Row(p, 1).Status);
            Check("plan has blocked", true, p.HasBlocked);

            // forbidden char
            p = MaterialRenamePlanner.Plan(Sel(1, "Brick"), new string[0], new RenameRule { Suffix = ":2" });
            Check("forbidden char blocked", RenameStatus.Blocked, Row(p, 1).Status);

            // two selected become the same name (case/width-insensitive)
            p = MaterialRenamePlanner.Plan(Sel(1, "Board-A", 2, "Board-B"), new string[0], new RenameRule { Find = "-A", Replace = "" });
            // Board-A -> Board ; Board-B unchanged -> no clash
            Check("only one renamed, no batch clash", false, p.HasBlocked);
            p = MaterialRenamePlanner.Plan(Sel(1, "Board A", 2, "Board Ｂ"), new string[0], new RenameRule { Find = "Board ", Replace = "", Suffix = "x" });
            Check("distinct results not blocked", false, p.HasBlocked);
            p = MaterialRenamePlanner.Plan(Sel(1, "Stone a", 2, "Stone A "), new string[0], new RenameRule { Find = " a", Replace = "" });
            // "Stone a" -> "Stone"; "Stone A " -> "Stone " (trailing space -> blocked by trim rule, and key clash with "Stone")
            Check("same-name-after-rename both blocked (1)", RenameStatus.Blocked, Row(p, 1).Status);
            Check("same-name-after-rename both blocked (2)", RenameStatus.Blocked, Row(p, 2).Status);
            Check("batch clash reason present", true, Row(p, 1).Reasons.Any(r => r.Contains("同一名稱")));

            p = MaterialRenamePlanner.Plan(Sel(1, "Oak", 2, "OAK2"), new string[0], new RenameRule { Find = "2", Replace = "" });
            // OAK2 -> OAK, which equals Oak's current name (selected, unchanged) -> occupation/batch clash
            Check("new name equal to other selected current name blocked", RenameStatus.Blocked, Row(p, 2).Status);
            Check("occupation reason present", true, Row(p, 2).Reasons.Any(r => r.Contains("另一個選取材質")));

            // swap A<->B is refused
            var swap = MaterialRenamePlanner.Plan(Sel(1, "Red", 2, "Blue"), new string[0], new RenameRule());
            Check("empty rule leaves all unchanged", 0, swap.RenameCount);
            var chain = MaterialRenamePlanner.Plan(Sel(1, "M1", 2, "M1-x"), new string[0], new RenameRule { Suffix = "-x" });
            // M1 -> M1-x equals the current name of selected #2 -> blocked
            Check("chain/occupy blocked", RenameStatus.Blocked, Row(chain, 1).Status);
            Check("chain other row not blocked by occupation", RenameStatus.Rename, Row(chain, 2).Status);

            // clash with an unselected material, full-width + case
            p = MaterialRenamePlanner.Plan(Sel(1, "Plaster"), new[] { "ＰＬＡＳＴＥＲ-NEW" }, new RenameRule { Suffix = "-new" });
            Check("clash with unselected (NFKC, case-insensitive) blocked", RenameStatus.Blocked, Row(p, 1).Status);
            Check("unselected reason present", true, Row(p, 1).Reasons.Any(r => r.Contains("未選取")));

            // case-only rename of itself is allowed
            p = MaterialRenamePlanner.Plan(Sel(1, "glass"), new[] { "Steel" }, new RenameRule { Find = "glass", Replace = "Glass", MatchCase = true });
            Check("case-only rename allowed", RenameStatus.Rename, Row(p, 1).Status);

            // two pre-existing same-key names that are not renamed are not blocked
            p = MaterialRenamePlanner.Plan(Sel(1, "Alpha", 2, "ALPHA", 3, "Beta"), new string[0], new RenameRule { Find = "Beta", Replace = "Gamma" });
            Check("untouched pre-existing duplicates not blocked", false, p.HasBlocked);
        }

        // ---------- scale ----------

        private static void ScaleChecks()
        {
            Console.WriteLine("scale parser");
            Check("100", 100, Parse("100"));
            Check("1:100", 100, Parse("1:100"));
            Check("1/100", 100, Parse("1/100"));
            Check("full-width １：１００", 100, Parse("１：１００"));
            Check("full-width １／５０", 50, Parse("１／５０"));
            Check("spaces 1 : 200", 200, Parse(" 1 : 200 "));
            Check("lower bound 1", 1, Parse("1"));
            Check("upper bound 24000", 24000, Parse("24000"));
            Check("24001 refused", -1, Parse("24001"));
            Check("0 refused", -1, Parse("0"));
            Check("1:0 refused", -1, Parse("1:0"));
            Check("2:100 refused", -1, Parse("2:100"));
            Check("decimal refused", -1, Parse("100.5"));
            Check("negative refused", -1, Parse("-100"));
            Check("text refused", -1, Parse("abc"));
            Check("empty refused", -1, Parse(""));
            Check("huge refused", -1, Parse("99999999999999999999"));
        }

        private static int Parse(string s) => ScaleParser.TryParse(s, out int v, out _) ? v : -1;

        // ---------- batch_set_element_parameters merge ----------

        private static ParamCell Cell(int i, long el, long target, string kind, string key, string value) =>
            new ParamCell { Index = i, ElementId = el, TargetId = target, TargetKind = kind, ParamKey = key, ParamName = key, Value = value };

        private static void MergeChecks()
        {
            Console.WriteLine("parameter merge");
            // two instances of the same type ask the type parameter for the same value (ignoring whitespace) -> one write
            var r = ParameterChangeMerger.Merge(new[]
            {
                Cell(0, 101, 900, "type", "p:Mark", "A1"),
                Cell(1, 102, 900, "type", "p:Mark", " A1 "),
                Cell(2, 101, 101, "instance", "p:Comments", "x"),
            });
            Check("no conflict when same value", false, r.HasConflict);
            Check("merged to two writes", 2, r.Writes.Count);
            Check("type write collects both cells", "0,1", string.Join(",", r.Writes[0].CellIndexes));
            Check("type write lists both elements", "101,102", string.Join(",", r.Writes[0].ElementIds));

            // same type, different values -> conflict
            r = ParameterChangeMerger.Merge(new[]
            {
                Cell(0, 101, 900, "type", "p:Mark", "A1"),
                Cell(1, 102, 900, "type", "p:Mark", "B2"),
                Cell(2, 103, 900, "type", "p:Mark", "A1"),
            });
            Check("different values on same type conflict", true, r.HasConflict);
            Check("one conflict", 1, r.Conflicts.Count);
            Check("conflict lists both values", 2, r.Conflicts[0].Values.Count);
            Check("conflict value A1 indexes", "0,2", string.Join(",", r.Conflicts[0].Values[0].Value));
            Check("conflicting group produces no write", 0, r.Writes.Count);

            // case difference is a real difference
            r = ParameterChangeMerger.Merge(new[] { Cell(0, 1, 1, "instance", "k", "abc"), Cell(1, 1, 1, "instance", "k", "ABC") });
            Check("case difference is a conflict", true, r.HasConflict);

            // same parameter on different targets is fine
            r = ParameterChangeMerger.Merge(new[] { Cell(0, 1, 1, "instance", "k", "a"), Cell(1, 2, 2, "instance", "k", "b") });
            Check("different targets no conflict", false, r.HasConflict);
            Check("different targets two writes", 2, r.Writes.Count);
        }

        // ---------- floor ordering ----------

        private static void FloorChecks()
        {
            Console.WriteLine("floor level ordering");
            Check("B1F basement", FloorCategory.Basement, FloorLevelOrdering.Parse("B1F").Category);
            Check("B01F value -1", -1.0, FloorLevelOrdering.Parse("B01F").Value);
            Check("B-1F is building B above", FloorCategory.Above, FloorLevelOrdering.Parse("B-1F").Category);
            Check("B-1F building", "B", FloorLevelOrdering.Parse("B-1F").Building);
            Check("B-B1F basement of B", FloorCategory.Basement, FloorLevelOrdering.Parse("B-B1F").Category);
            Check("R-1F is building R above", FloorCategory.Above, FloorLevelOrdering.Parse("R-1F").Category);
            Check("2MF value 2.5", 2.5, FloorLevelOrdering.Parse("2MF").Value);
            Check("1樓 above 1", 1.0, FloorLevelOrdering.Parse("1樓").Value);
            Check("FN foundation", FloorCategory.Foundation, FloorLevelOrdering.Parse("FN").Category);
            Check("RF roof", FloorCategory.Roof, FloorLevelOrdering.Parse("RF").Category);
            Check("工作層 unresolved", FloorCategory.Unresolved, FloorLevelOrdering.Parse("工作層").Category);
            Check("地下一層 -> B1F", "B1F", FloorLevelOrdering.Parse("地下一層").Preprocessed);
            Check("十二樓 -> 12F", "12F", FloorLevelOrdering.Parse("十二樓").Preprocessed);
            Check("二十三層 -> 23F", "23F", FloorLevelOrdering.Parse("二十三層").Preprocessed);
            Check("屋頂 -> RF", "RF", FloorLevelOrdering.Parse("屋頂").Preprocessed);
            Check("屋頂詳圖 stays unresolved", FloorCategory.Unresolved, FloorLevelOrdering.Parse("屋頂詳圖").Category);
            Check("12FL -> 12F", "12F", FloorLevelOrdering.Parse("12FL").Preprocessed);
            Check("B3FL -> B3F", "B3F", FloorLevelOrdering.Parse("B3FL").Preprocessed);
            Check("R2 -> R2F", "R2F", FloorLevelOrdering.Parse("R2").Preprocessed);
            Check("pure number stays unresolved", FloorCategory.Unresolved, FloorLevelOrdering.Parse("3").Category);
            Check("11F not read as 1F", 11.0, FloorLevelOrdering.Parse("11F").Value);
            Check("chinese 十 = 10", 10, FloorLevelOrdering.ChineseNumber("十"));
            Check("chinese 十一 = 11", 11, FloorLevelOrdering.ChineseNumber("十一"));
            Check("chinese 九十九 = 99", 99, FloorLevelOrdering.ChineseNumber("九十九"));

            var names = new[] { "RF", "10F", "2F", "B1F", "工作層", "1F", "R1F", "B3F", "2MF", "FN", "BS", "3F", "R2F", "B2F" };
            var sorted = FloorLevelOrdering.Sort(names, n => n, n => 0.0);
            Check("full ordering", "FN,BS,B3F,B2F,B1F,1F,2F,2MF,3F,10F,R1F,R2F,RF,工作層", string.Join(",", sorted));

            var multi = FloorLevelOrdering.Sort(new[] { "B-1F", "A-1F", "B-B2F", "A-B1F", "A-B2F", "B-B1F" }, n => n, n => 0.0);
            Check("multi-building: floor first, then building", "A-B2F,B-B2F,A-B1F,B-B1F,A-1F,B-1F", string.Join(",", multi));

            var unresolved = FloorLevelOrdering.Sort(new[] { "Top", "Mid", "1F" }, n => n, n => n == "Top" ? 30.0 : n == "Mid" ? 10.0 : 0.0);
            Check("unresolved last, by elevation", "1F,Mid,Top", string.Join(",", unresolved));
        }

        // ---------- view naming ----------

        private static void ViewNameChecks()
        {
            Console.WriteLine("view naming");
            Check("prefix-level-suffix", "FP-1F-Draft", ViewNamePlanner.Compose("FP", "1F", "Draft", "keep"));
            Check("empty prefix skipped", "1F-Draft", ViewNamePlanner.Compose("", "1F", "Draft", "keep"));
            Check("empty suffix skipped", "FP-1F", ViewNamePlanner.Compose("FP", "1F", null, "keep"));
            Check("case only on level", "Plan-b1f-X", ViewNamePlanner.Compose("Plan", "B1F", "X", "lower"));
            Check("upper case", "Plan-LEVEL A", ViewNamePlanner.Compose("Plan", "Level a", "", "upper"));
            Check("forbidden chars -> _", "A_B-1F", ViewNamePlanner.Compose("A:B", "1F", "", "keep"));
            Check("all empty -> fallback", "平面圖", ViewNamePlanner.Compose("", "", "", "keep"));

            var taken = new HashSet<string> { NameKey.Of("Plan-1F") };
            Check("clash gets (2)", "plan-1f (2)", ViewNamePlanner.Dedupe("plan-1f", taken));
            Check("next clash gets (3)", "Plan-1F (3)", ViewNamePlanner.Dedupe("Plan-1F", taken));
            Check("no clash unchanged", "Plan-2F", ViewNamePlanner.Dedupe("Plan-2F", taken));
            Check("in-batch duplicate detected", "Plan-2F (2)", ViewNamePlanner.Dedupe("Plan-2F", taken));
        }

        private static void Check(string label, object expected, object actual)
        {
            _checks++;
            bool ok = Equals(expected, actual);
            if (!ok && expected is double e && actual is double a) ok = Math.Abs(e - a) < 1e-9;
            Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {label}");
            if (!ok)
            {
                Console.WriteLine($"        expected: {expected}");
                Console.WriteLine($"        actual  : {actual}");
                _failures++;
            }
        }
    }
}
