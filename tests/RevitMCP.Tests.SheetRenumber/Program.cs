using System;
using System.Collections.Generic;
using System.Linq;
using RevitMCP.Core;

namespace RevitMCP.Tests.SheetRenumber
{
    /// <summary>
    /// Pure checks for apply_sheet_renumber_map (#172): input validation, the two conflict rules
    /// (duplicate targets; target held by an unmapped sheet, placeholders included), residue
    /// refusal, unchanged entries, temporary numbers, and a simulated two-phase write against a
    /// uniqueness-enforcing sheet table (so A↔B swaps and chains are shown to never collide).
    /// What needs a live model is NOT covered: Revit's own validation of sheet-number characters,
    /// TransactionGroup assimilation and Undo. All sheet numbers are synthetic.
    /// Exit code 0 = every check passed.
    /// </summary>
    internal static class Program
    {
        private static int _checks, _failures;
        private const string Suffix = SheetRenumberPlanner.DefaultTempSuffix;

        private static int Main()
        {
            Validation();
            Conflicts();
            Residue();
            Unchanged();
            TempNumbers();
            SimulatedWrites();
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

        private static List<SheetRenumberSheet> Sheets(params (long id, string number, bool placeholder)[] items) =>
            items.Select(i => new SheetRenumberSheet { Id = i.id, Number = i.number, Name = "Sheet " + i.number, IsPlaceholder = i.placeholder }).ToList();

        private static List<SheetRenumberMapping> Map(params (long id, string number)[] items) =>
            items.Select(i => new SheetRenumberMapping { SheetId = i.id, NewNumber = i.number }).ToList();

        private static readonly List<SheetRenumberSheet> Base = Sheets(
            (1, "A101", false), (2, "A102", false), (3, "A103", false), (4, "A104", true), (5, "A105", false));

        private static void Validation()
        {
            var r = SheetRenumberPlanner.Plan(Base, Map((1, "X1"), (1, "X2")), Suffix);
            Check("repeated sheetId is an error", true, r.Errors.Any(e => e.Contains("出現多次")));
            Check("repeated sheetId blocks writing", false, r.CanWrite);

            r = SheetRenumberPlanner.Plan(Base, Map((99, "X1")), Suffix);
            Check("unknown sheetId is an error", true, r.Errors.Any(e => e.Contains("99")));

            r = SheetRenumberPlanner.Plan(Base, Map((1, "")), Suffix);
            Check("empty newNumber is an error", 1, r.Errors.Count);
            r = SheetRenumberPlanner.Plan(Base, Map((1, "   ")), Suffix);
            Check("blank newNumber is an error", 1, r.Errors.Count);
            r = SheetRenumberPlanner.Plan(Base, Map((1, " X1")), Suffix);
            Check("padded newNumber is an error", 1, r.Errors.Count);
            r = SheetRenumberPlanner.Plan(Base, Map((1, "X1" + Suffix)), Suffix);
            Check("newNumber containing tempSuffix is an error", 1, r.Errors.Count);
            r = SheetRenumberPlanner.Plan(Base, Map((1, "X1")), "");
            Check("empty tempSuffix is an error", false, r.CanWrite);
            r = SheetRenumberPlanner.Plan(Base, Map(), Suffix);
            Check("empty mappings is an error", false, r.CanWrite);
            r = SheetRenumberPlanner.Plan(Base, Map((1, "X1")), Suffix);
            Check("a valid single rename can write", true, r.CanWrite);
            Check("a valid single rename has one change", 1, r.Changes.Count);
        }

        private static void Conflicts()
        {
            // swap A101 <-> A102: both holders are in the map → no conflict
            var r = SheetRenumberPlanner.Plan(Base, Map((1, "A102"), (2, "A101")), Suffix);
            Check("swap has no conflict", 0, r.Conflicts.Count);
            Check("swap can write", true, r.CanWrite);

            // three-way rotation
            r = SheetRenumberPlanner.Plan(Base, Map((1, "A102"), (2, "A103"), (3, "A101")), Suffix);
            Check("rotation has no conflict", true, r.CanWrite);

            // target held by an unmapped sheet
            r = SheetRenumberPlanner.Plan(Base, Map((1, "A103")), Suffix);
            Check("occupied target is a conflict", 1, r.Conflicts.Count);
            var c = r.Conflicts.Single();
            Check("occupied conflict kind", SheetRenumberPlanner.KindOccupied, c.Kind);
            Check("occupied conflict names the occupant", 3L, c.OccupantId);
            Check("occupant is not a placeholder", false, c.OccupantIsPlaceholder);
            Check("occupied blocks writing", false, r.CanWrite);

            // target held by an unmapped placeholder sheet
            r = SheetRenumberPlanner.Plan(Base, Map((1, "A104")), Suffix);
            Check("placeholder-held target is a conflict", 1, r.Conflicts.Count);
            Check("placeholder occupant is flagged", true, r.Conflicts.Single().OccupantIsPlaceholder);
            Check("placeholder occupant id", 4L, r.Conflicts.Single().OccupantId);

            // case-only collision is still a conflict (stricter than ordinal)
            r = SheetRenumberPlanner.Plan(Base, Map((1, "a103")), Suffix);
            Check("case-only occupied target is a conflict", 1, r.Conflicts.Count);

            // two mapped sheets on the same target
            r = SheetRenumberPlanner.Plan(Base, Map((1, "Z1"), (2, "Z1")), Suffix);
            Check("duplicate target is a conflict", 1, r.Conflicts.Count);
            Check("duplicate target kind", SheetRenumberPlanner.KindDuplicateTarget, r.Conflicts.Single().Kind);
            Check("duplicate target lists both sheets", 2, r.Conflicts.Single().MappedSheetIds.Count);

            r = SheetRenumberPlanner.Plan(Base, Map((1, "Z1"), (2, "z1")), Suffix);
            Check("case-only duplicate target is a conflict", 1, r.Conflicts.Count);

            // a mapped sheet moving away frees its number for another mapped sheet
            r = SheetRenumberPlanner.Plan(Base, Map((1, "A102"), (2, "A199")), Suffix);
            Check("chain into a vacated number has no conflict", true, r.CanWrite);
        }

        private static void Residue()
        {
            var withResidue = Sheets((1, "A101", false), (2, "A102" + Suffix + "1a2b3c", false));
            var r = SheetRenumberPlanner.Plan(withResidue, Map((1, "A110")), Suffix);
            Check("residue is reported", 1, r.Residue.Count);
            Check("residue blocks writing", false, r.CanWrite);
            Check("residue alone is not an input error", 0, r.Errors.Count);

            var custom = Sheets((1, "A101", false), (2, "A102__tmpX", false));
            r = SheetRenumberPlanner.Plan(custom, Map((1, "A110")), "##");
            Check("residue is relative to the given tempSuffix", 0, r.Residue.Count);
        }

        private static void Unchanged()
        {
            var r = SheetRenumberPlanner.Plan(Base, Map((1, "A101"), (2, "A120")), Suffix);
            Check("same number is unchanged", 1, r.Unchanged.Count);
            Check("only the real change is a change", 1, r.Changes.Count);
            Check("unchanged does not block", true, r.CanWrite);

            // re-running the same map after it has been applied: everything unchanged
            var applied = Sheets((1, "A102", false), (2, "A101", false));
            r = SheetRenumberPlanner.Plan(applied, Map((1, "A102"), (2, "A101")), Suffix);
            Check("re-run is all unchanged", 2, r.Unchanged.Count);
            Check("re-run has nothing to write", 0, r.Changes.Count);

            // an unchanged entry still holds its number against other mapped targets
            r = SheetRenumberPlanner.Plan(Base, Map((1, "A101"), (2, "A101")), Suffix);
            Check("target equal to an unchanged entry's number is a duplicate", 1, r.Conflicts.Count);

            // case-only rename of the same sheet is a change, not a conflict
            r = SheetRenumberPlanner.Plan(Base, Map((1, "a101")), Suffix);
            Check("case-only self rename is a change", 1, r.Changes.Count);
            Check("case-only self rename has no conflict", 0, r.Conflicts.Count);
        }

        private static void TempNumbers()
        {
            Check("temp number layout", "A101__tmpabc123", SheetRenumberPlanner.TempNumber("A101", "__tmp", "abc123"));

            var r = SheetRenumberPlanner.Plan(Base, Map((1, "A102"), (2, "A101"), (3, "A130")), Suffix);
            int n = 0;
            SheetRenumberPlanner.AssignTempNumbers(r.Changes, Suffix, () => (n++).ToString("x6"));
            Check("every change has a temp number", true, r.Changes.All(c => c.TempNumber != null));
            Check("temp numbers contain the suffix", true, r.Changes.All(c => c.TempNumber.Contains(Suffix)));
            Check("temp numbers start with the old number", true, r.Changes.All(c => c.TempNumber.StartsWith(c.OldNumber)));
            Check("temp numbers are unique", r.Changes.Count, r.Changes.Select(c => c.TempNumber.ToUpperInvariant()).Distinct().Count());

            // a generator that keeps repeating still yields unique temps (case-folded old numbers collide)
            var odd = new List<SheetRenumberChange>
            {
                new SheetRenumberChange { SheetId = 1, OldNumber = "a1", NewNumber = "x" },
                new SheetRenumberChange { SheetId = 2, OldNumber = "A1", NewNumber = "y" },
            };
            var codes = new Queue<string>(new[] { "same", "same", "other" });
            SheetRenumberPlanner.AssignTempNumbers(odd, Suffix, () => codes.Dequeue());
            Check("colliding codes are retried", false, string.Equals(odd[0].TempNumber, odd[1].TempNumber, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Replays the executor's two phases against a table that throws on duplicate numbers
        /// (case-insensitive), exactly where Revit would throw.
        /// </summary>
        private static void SimulatedWrites()
        {
            Check("swap applies", "A102,A101,A103,A104,A105", Simulate(Map((1, "A102"), (2, "A101"))));
            Check("rotation applies", "A102,A103,A101,A104,A105", Simulate(Map((1, "A102"), (2, "A103"), (3, "A101"))));
            Check("chain applies", "A102,A199,A103,A104,A105", Simulate(Map((1, "A102"), (2, "A199"))));

            // what a single-phase write would hit: the swap collides immediately
            var table = Base.ToDictionary(s => s.Id, s => s.Number);
            bool threw = false;
            try { SetNumber(table, 1, "A102"); } catch (InvalidOperationException) { threw = true; }
            Check("single-phase swap would collide", true, threw);
        }

        private static string Simulate(List<SheetRenumberMapping> map)
        {
            var plan = SheetRenumberPlanner.Plan(Base, map, Suffix);
            if (!plan.CanWrite) return "blocked";
            int n = 0;
            SheetRenumberPlanner.AssignTempNumbers(plan.Changes, Suffix, () => (n++).ToString("x6"));
            var table = Base.ToDictionary(s => s.Id, s => s.Number);
            try
            {
                foreach (var c in plan.Changes) SetNumber(table, c.SheetId, c.TempNumber);
                foreach (var c in plan.Changes) SetNumber(table, c.SheetId, c.NewNumber);
            }
            catch (InvalidOperationException ex) { return "collision: " + ex.Message; }
            return string.Join(",", Base.Select(s => table[s.Id]));
        }

        private static void SetNumber(Dictionary<long, string> table, long id, string number)
        {
            if (table.Any(kv => kv.Key != id && string.Equals(kv.Value, number, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException(number);
            table[id] = number;
        }
    }
}
