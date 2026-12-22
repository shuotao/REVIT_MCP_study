using System;
using System.Collections.Generic;
using System.Linq;
using RevitMCP.Core;
using L = RevitMCP.Core.AreaPlanLogic;

namespace RevitMCP.Tests.AreaPlan
{
    /// <summary>
    /// Pure checks for the area-plan tools of proposal #173 (domain/area-scheme-management.md):
    /// number folding and natural order, position banding, renumber plans (conflicts, two-phase
    /// swaps, temp markers), even-odd point-in-loops, scanline seeds (L shape, ring), boundary
    /// line keys, duplicate-group keep rules, category letters and formula codes.
    /// What needs a live model (trial placement, Revit warnings, transactions, xlsx output) is NOT
    /// covered. Expected values are hand-worked literals. Exit code 0 = every check passed.
    /// </summary>
    internal static class Program
    {
        private static int _checks, _failures;

        private static int Main()
        {
            Folding();
            NaturalOrder();
            Formatting();
            Position();
            Sorting();
            Renumber();
            PointInLoops();
            Seeds();
            SegmentKeys();
            Duplicates();
            Letters();
            Paths();
            Console.WriteLine($"[harness] {_checks - _failures}/{_checks} checks passed");
            if (_failures > 0) Console.WriteLine($"[harness] FAILED: {_failures} check(s)");
            return _failures == 0 ? 0 : 1;
        }

        private static void Check(string name, object expected, object actual)
        {
            _checks++;
            if (Equals(expected, actual)) return;
            _failures++;
            Console.WriteLine($"  FAIL {name}: expected {expected ?? "null"}, got {actual ?? "null"}");
        }

        private static List<IList<double[]>> Loops(params double[][][] loops) => loops.Select(l => (IList<double[]>)l.ToList()).ToList();
        private static double[] P(double x, double y) => new[] { x, y };

        private static void Folding()
        {
            Check("fold full-width", "A1", L.FoldNumber("Ａ１"));
            Check("fold spaces+case", "B-12", L.FoldNumber(" b - 12 "));
            Check("fold null", "", L.FoldNumber(null));
            Check("fold full-width space", "C3", L.FoldNumber("c\u30003"));
        }

        private static void NaturalOrder()
        {
            Check("A2 < A10", -1, L.NaturalCompare("A2", "A10"));
            Check("A10 > A2", 1, L.NaturalCompare("A10", "A2"));
            Check("A1 == Ａ１ folded, ordinal tiebreak nonzero", true, L.NaturalCompare("A1", "Ａ１") != 0);
            Check("a1 vs A1 folded equal then ordinal", true, L.NaturalCompare("a1", "A1") != 0);
            Check("A01 vs A1: shorter first", 1, L.NaturalCompare("A01", "A1"));
            Check("B1 > A99", 1, L.NaturalCompare("B1", "A99"));
            Check("empty first", -1, L.NaturalCompare("", "A"));
            var list = new List<string> { "A10", "A2", "A1", "B1", "A2a" };
            list.Sort(L.NaturalCompare);
            Check("sorted", "A1,A2,A2a,A10,B1", string.Join(",", list));
        }

        private static void Formatting()
        {
            Check("pad", "3F-007", L.FormatNumber("{level}-", "3F", 7, 3));
            Check("no pad", "A12", L.FormatNumber("A", "1F", 12, 0));
            Check("wider than pad", "1234", L.FormatNumber(null, null, 1234, 2));
        }

        private static L.OrderItem It(string id, double x, double y, string num = null) =>
            new L.OrderItem { Id = id, HasPosition = true, X = x, Y = y, Number = num };

        private static void Position()
        {
            // Two rows: y≈10000 (anchor 10000, 9400 within 1000) and y=5000.
            var items = new[]
            {
                It("c", 3000, 9400), It("a", 1000, 10000), It("b", 2000, 9800),
                It("e", 2000, 5000), It("d", 1000, 5000),
                new L.OrderItem { Id = "u2", HasPosition = false, Number = "A10" },
                new L.OrderItem { Id = "u1", HasPosition = false, Number = "A2" },
            };
            Check("rows", "a,b,c,d,e,u1,u2", string.Join(",", L.OrderByPosition(items, false, 1000).Select(i => i.Id)));

            // Anchor rule: 10000, 9300 (within 1000 of anchor), 8500 (within 1000 of 9300 but NOT of anchor) -> new row.
            var chain = new[] { It("p", 5000, 10000), It("q", 1000, 9300), It("r", 0, 8500) };
            Check("anchor not chained", "q,p,r", string.Join(",", L.OrderByPosition(chain, false, 1000).Select(i => i.Id)));

            // Columns: x bands, top to bottom inside.
            var cols = new[] { It("b", 1000, 0), It("a", 1200, 500), It("c", 5000, 900) };
            Check("columns", "a,b,c", string.Join(",", L.OrderByPosition(cols, true, 1000).Select(i => i.Id)));
        }

        private static void Sorting()
        {
            var items = new[]
            {
                new L.OrderItem { Id = "1", HasPosition = true, Number = "A10", Name = "B", Area = 5 },
                new L.OrderItem { Id = "2", HasPosition = true, Number = "A2", Name = "A", Area = 9 },
                new L.OrderItem { Id = "3", HasPosition = false, Number = "A1", Name = "C", Area = 0 },
            };
            Check("by number, unplaced last", "2,1,3", string.Join(",", L.Order(items, "number", false, 1000).Select(i => i.Id)));
            Check("by name", "2,1,3", string.Join(",", L.Order(items, "name", false, 1000).Select(i => i.Id)));
            Check("by area desc", "2,1,3", string.Join(",", L.Order(items, "area", false, 1000).Select(i => i.Id)));
            bool threw = false;
            try { L.Order(items, "bogus", false, 1000); } catch (ArgumentException) { threw = true; }
            Check("bad sortBy throws", true, threw);
        }

        private static L.RenumberEntry E(string id, string o, string n) => new L.RenumberEntry { Id = id, OldNumber = o, NewNumber = n };

        private static void Renumber()
        {
            var simple = L.PlanRenumber(new[] { E("1", "X", "A1"), E("2", "A2", "A2") }, new[] { "Z9" });
            Check("simple changes", 1, simple.Changes.Count);
            Check("simple unchanged", 1, simple.Unchanged.Count);
            Check("simple no conflict", 0, simple.Conflicts.Count);
            Check("simple one phase", false, simple.NeedsTwoPhase);

            var swap = L.PlanRenumber(new[] { E("1", "A1", "A2"), E("2", "A2", "A1") }, new string[0]);
            Check("swap two phase", true, swap.NeedsTwoPhase);
            Check("swap temp count", 2, swap.TempNumbers.Count);
            Check("swap temp first", "~TMP1", swap.TempNumbers[0]);

            // Shift chain: 1->2, 2->3 also needs two phase (2 is held by another member).
            var shift = L.PlanRenumber(new[] { E("a", "1", "2"), E("b", "2", "3") }, new string[0]);
            Check("shift two phase", true, shift.NeedsTwoPhase);

            var outside = L.PlanRenumber(new[] { E("1", "X", "A1") }, new[] { "ａ１" });
            Check("outside occupied (folded) -> conflict", 1, outside.Conflicts.Count);

            var dup = L.PlanRenumber(new[] { E("1", "X", "A1"), E("2", "Y", "a 1") }, new string[0]);
            Check("duplicate targets -> conflict", 1, dup.Conflicts.Count);

            // Temp marker extends when an existing number already starts with it.
            var temps = L.MakeTempNumbers(2, new HashSet<string> { "~TMP5", "A1" });
            Check("temp marker extended", "~~TMP1", temps[0]);
        }

        private static void PointInLoops()
        {
            var square = new[] { P(0, 0), P(10, 0), P(10, 10), P(0, 10) };
            var hole = new[] { P(4, 4), P(6, 4), P(6, 6), P(4, 6) };
            var loops = Loops(square, hole);
            Check("inside", true, L.PointInLoops(2, 2, loops));
            Check("in hole -> false", false, L.PointInLoops(5, 5, loops));
            Check("outside", false, L.PointInLoops(12, 5, loops));
            // Ray through a shared vertex counts once: y=10 is the top vertex row; y=0 bottom.
            var diamond = Loops(new[] { P(0, 5), P(5, 0), P(10, 5), P(5, 10) });
            Check("ray through vertex row", true, L.PointInLoops(3, 5, diamond));
        }

        private static void Seeds()
        {
            // L shape: 0..10 x 0..2 plus 0..2 x 0..10. Centroid (≈3.2,3.2) is outside.
            var lshape = Loops(new[] { P(0, 0), P(10, 0), P(10, 2), P(2, 2), P(2, 10), P(0, 10) });
            Check("L centroid outside", false, L.PointInLoops(3.2, 3.2, lshape));
            var s = L.ScanlineSeed(lshape);
            Check("L seed inside", true, s != null && L.PointInLoops(s[0], s[1], lshape));
            Check("L seed x (widest band 0..10)", 5.0, s[0]);
            Check("L seed y", 1.0, s[1]);

            // Ring: outer 0..10, hole 2..8 -> seed must not fall in the hole.
            var ring = Loops(new[] { P(0, 0), P(10, 0), P(10, 10), P(0, 10) }, new[] { P(2, 2), P(8, 2), P(8, 8), P(2, 8) });
            var r = L.ScanlineSeed(ring);
            Check("ring seed inside", true, r != null && L.PointInLoops(r[0], r[1], ring));

            string src;
            var loc = L.ChooseSeed(P(1, 1), lshape, out src);
            Check("location kept when inside", "location", src);
            loc = L.ChooseSeed(P(6, 6), lshape, out src);
            Check("location outside -> scanline", "scanline", src);
            Check("scanline seed returned", 5.0, loc[0]);
            L.ChooseSeed(null, new List<IList<double[]>>(), out src);
            Check("no loops -> none", "none", src);
        }

        private static void SegmentKeys()
        {
            string ab = L.SegmentKey(P(0, 0), P(500, 0), P(1000, 0), 1);
            string ba = L.SegmentKey(P(1000, 0), P(500, 0), P(0, 0), 1);
            Check("direction normalised", ab, ba);
            string near = L.SegmentKey(P(0.3, 0), P(500.2, 0), P(1000.4, 0), 1);
            Check("quantised to 1 mm", ab, near);
            string arcUp = L.SegmentKey(P(0, 0), P(500, 200), P(1000, 0), 1);
            string arcDown = L.SegmentKey(P(0, 0), P(500, -200), P(1000, 0), 1);
            Check("opposite arcs differ", false, arcUp == arcDown);
        }

        private static L.DuplicateMember M(long id, bool data) => new L.DuplicateMember { Id = id, HasData = data };

        private static void Duplicates()
        {
            var one = L.DecideDuplicateGroup(new[] { M(30, false), M(20, true), M(10, false) });
            Check("one with data kept", 20L, one.KeepId);
            Check("one with data deletes", "10,30", string.Join(",", one.DeleteIds));

            var two = L.DecideDuplicateGroup(new[] { M(1, true), M(2, true), M(3, false) });
            Check("two with data -> untouched", null, two.KeepId);
            Check("two with data deletes none", 0, two.DeleteIds.Count);

            var none = L.DecideDuplicateGroup(new[] { M(7, false), M(5, false) });
            Check("none -> smallest kept", 5L, none.KeepId);
            Check("none deletes other", "7", string.Join(",", none.DeleteIds));

            var merged = L.MergeGroups(new[] { new long[] { 1, 2 }, new long[] { 2, 3 }, new long[] { 8, 9 } });
            Check("merge components", 2, merged.Count);
            Check("merge first", "1,2,3", string.Join(",", merged[0]));
        }

        private static void Letters()
        {
            Check("A", "A", L.LetterName(0));
            Check("Z", "Z", L.LetterName(25));
            Check("AA", "AA", L.LetterName(26));
            var map = L.AssignCategoryLetters(new[] { "陽台", "居室", "梯廳", "居室" }, new Dictionary<string, string> { ["居室"] = "H" });
            Check("override", "H", map["居室"]);
            Check("unmapped stable 1", "A", map[L.NaturalCompare("梯廳", "陽台") < 0 ? "梯廳" : "陽台"]);
            Check("unmapped stable 2", "B", map[L.NaturalCompare("梯廳", "陽台") < 0 ? "陽台" : "梯廳"]);
            var skip = L.AssignCategoryLetters(new[] { "x", "y" }, new Dictionary<string, string> { ["x"] = "A" });
            Check("skip used letter", "B", skip["y"]);

            var codes = L.AssignFormulaCodes(new[]
            {
                new L.FormulaGroupItem { Id = "5", Unit = "A2", Category = "居室" },
                new L.FormulaGroupItem { Id = "1", Unit = "A1", Category = "居室" },
                new L.FormulaGroupItem { Id = "2", Unit = "A1", Category = "居室" },
                new L.FormulaGroupItem { Id = "3", Unit = "A1", Category = "陽台" },
                new L.FormulaGroupItem { Id = "4", Unit = "A2", Category = "陽台" },
            }, new Dictionary<string, string> { ["居室"] = "H", ["陽台"] = "B" });
            Check("codes continue across units", "1=H1,2=H2,3=B1,5=H3,4=B2", string.Join(",", codes.Select(k => k.Key + "=" + k.Value)));
        }

        private static void Paths()
        {
            Check("relative refused", true, L.ValidateXlsxPathShape("out.xlsx") != null);
            Check("wrong ext refused", true, L.ValidateXlsxPathShape(@"C:\x\out.xls") != null);
            Check("ok shape", null, L.ValidateXlsxPathShape(@"C:\x\out.xlsx"));
            var used = new List<string>();
            Check("sheet sanitised", "ab", L.SafeSheetName("a[b]", used));
            Check("sheet dedup", "ab(2)", L.SafeSheetName("ab", used));
            Check("sheet length", 31, L.SafeSheetName(new string('x', 40), used).Length);
        }
    }
}
