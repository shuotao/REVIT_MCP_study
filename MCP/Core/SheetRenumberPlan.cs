using System;
using System.Collections.Generic;
using System.Linq;

namespace RevitMCP.Core
{
    /// <summary>A sheet as the planner sees it (no Revit types: ids are plain longs).</summary>
    public sealed class SheetRenumberSheet
    {
        public long Id;
        public string Number;
        public string Name;
        public bool IsPlaceholder;
    }

    public sealed class SheetRenumberMapping
    {
        public long SheetId;
        public string NewNumber;
    }

    public sealed class SheetRenumberChange
    {
        public long SheetId;
        public string SheetName;
        public bool IsPlaceholder;
        public string OldNumber;
        public string NewNumber;
        /// <summary>Filled in by the executor right before phase 1.</summary>
        public string TempNumber;
    }

    public sealed class SheetRenumberConflict
    {
        /// <summary>duplicate-target / occupied-by-unmapped-sheet</summary>
        public string Kind;
        public string Number;
        public List<long> MappedSheetIds = new List<long>();
        public long? OccupantId;
        public string OccupantNumber;
        public string OccupantName;
        public bool OccupantIsPlaceholder;
    }

    public sealed class SheetRenumberPlanResult
    {
        public List<SheetRenumberChange> Changes = new List<SheetRenumberChange>();
        public List<SheetRenumberChange> Unchanged = new List<SheetRenumberChange>();
        public List<SheetRenumberConflict> Conflicts = new List<SheetRenumberConflict>();
        /// <summary>Invalid input: unknown / repeated sheetId, empty or suffix-bearing newNumber, bad tempSuffix.</summary>
        public List<string> Errors = new List<string>();
        /// <summary>Existing sheets whose number already contains tempSuffix (left over from an interrupted run).</summary>
        public List<SheetRenumberSheet> Residue = new List<SheetRenumberSheet>();

        public bool CanWrite => Errors.Count == 0 && Conflicts.Count == 0 && Residue.Count == 0;
    }

    /// <summary>
    /// apply_sheet_renumber_map (#172): validation, conflict detection and the plan, with no Revit
    /// dependency (tests/RevitMCP.Tests.SheetRenumber). Method: domain/sheet-renumber-and-placeholder.md 1.3/1.4.
    ///
    /// Sheet numbers are compared case-insensitively for conflicts: stricter than an ordinal
    /// comparison, so a case-only collision is reported before writing instead of failing inside
    /// the transaction. "Unchanged" (newNumber equals the current number) is an exact ordinal match.
    /// </summary>
    public static class SheetRenumberPlanner
    {
        public const string DefaultTempSuffix = "__tmp";
        public const string KindDuplicateTarget = "duplicate-target";
        public const string KindOccupied = "occupied-by-unmapped-sheet";

        private static readonly StringComparer NumberComparer = StringComparer.OrdinalIgnoreCase;

        public static SheetRenumberPlanResult Plan(IList<SheetRenumberSheet> sheets, IList<SheetRenumberMapping> mappings, string tempSuffix)
        {
            var r = new SheetRenumberPlanResult();
            if (string.IsNullOrEmpty(tempSuffix) || tempSuffix.Trim().Length == 0)
                r.Errors.Add("tempSuffix 不可為空白");
            if (mappings == null || mappings.Count == 0)
                r.Errors.Add("mappings 不可為空");
            if (r.Errors.Count > 0) return r;

            var byId = new Dictionary<long, SheetRenumberSheet>();
            foreach (var s in sheets) byId[s.Id] = s;

            // residue from an earlier interrupted run: refuse the whole call
            foreach (var s in sheets)
            {
                if ((s.Number ?? "").IndexOf(tempSuffix, StringComparison.OrdinalIgnoreCase) >= 0)
                    r.Residue.Add(s);
            }

            var seenIds = new HashSet<long>();
            var valid = new List<SheetRenumberChange>();
            foreach (var m in mappings)
            {
                if (!seenIds.Add(m.SheetId)) { r.Errors.Add($"sheetId {m.SheetId} 在 mappings 中出現多次"); continue; }
                if (!byId.TryGetValue(m.SheetId, out var sheet)) { r.Errors.Add($"找不到 sheetId {m.SheetId} 的圖紙"); continue; }
                string target = m.NewNumber;
                if (string.IsNullOrEmpty(target) || target.Trim().Length == 0) { r.Errors.Add($"sheetId {m.SheetId} 的 newNumber 為空白"); continue; }
                if (target != target.Trim()) { r.Errors.Add($"sheetId {m.SheetId} 的 newNumber「{target}」前後有空白，請明確給出圖號"); continue; }
                if (target.IndexOf(tempSuffix, StringComparison.OrdinalIgnoreCase) >= 0) { r.Errors.Add($"sheetId {m.SheetId} 的 newNumber「{target}」含有暫存標記 tempSuffix「{tempSuffix}」"); continue; }

                var change = new SheetRenumberChange
                {
                    SheetId = sheet.Id,
                    SheetName = sheet.Name,
                    IsPlaceholder = sheet.IsPlaceholder,
                    OldNumber = sheet.Number,
                    NewNumber = target,
                };
                if (string.Equals(sheet.Number, target, StringComparison.Ordinal)) r.Unchanged.Add(change);
                else valid.Add(change);
            }

            // Conflict rule 1: two mapped sheets end on the same number. Unchanged entries keep their
            // number, so they take part in this check too.
            var allTargets = valid.Concat(r.Unchanged).ToList();
            foreach (var g in allTargets.GroupBy(c => c.NewNumber, NumberComparer).Where(g => g.Count() > 1))
            {
                r.Conflicts.Add(new SheetRenumberConflict
                {
                    Kind = KindDuplicateTarget,
                    Number = g.Key,
                    MappedSheetIds = g.Select(c => c.SheetId).ToList(),
                });
            }

            // Conflict rule 2: a target currently held by a sheet that is NOT in the map
            // (placeholder sheets included — they hold numbers too).
            var mappedIds = new HashSet<long>(mappings.Select(m => m.SheetId));
            var holders = sheets.Where(s => !mappedIds.Contains(s.Id))
                .GroupBy(s => s.Number ?? "", NumberComparer)
                .ToDictionary(g => g.Key, g => g.First(), NumberComparer);
            foreach (var c in valid)
            {
                if (!holders.TryGetValue(c.NewNumber, out var occupant)) continue;
                r.Conflicts.Add(new SheetRenumberConflict
                {
                    Kind = KindOccupied,
                    Number = c.NewNumber,
                    MappedSheetIds = new List<long> { c.SheetId },
                    OccupantId = occupant.Id,
                    OccupantNumber = occupant.Number,
                    OccupantName = occupant.Name,
                    OccupantIsPlaceholder = occupant.IsPlaceholder,
                });
            }

            r.Changes = valid;
            return r;
        }

        /// <summary>Temporary number for phase 1: old number + tempSuffix + short random code.</summary>
        public static string TempNumber(string oldNumber, string tempSuffix, string randomCode)
            => (oldNumber ?? "") + tempSuffix + randomCode;

        /// <summary>
        /// Assigns unique temporary numbers. Old numbers are unique and none contains tempSuffix
        /// (residue is refused), so old+suffix+code cannot collide with an existing number; the
        /// code only guards against two temps colliding after case folding.
        /// </summary>
        public static void AssignTempNumbers(IList<SheetRenumberChange> changes, string tempSuffix, Func<string> randomCode)
        {
            var used = new HashSet<string>(NumberComparer);
            foreach (var c in changes)
            {
                string t;
                int guard = 0;
                do
                {
                    t = TempNumber(c.OldNumber, tempSuffix, randomCode());
                    if (++guard > 100) throw new InvalidOperationException("無法產生唯一的暫存圖號");
                } while (!used.Add(t));
                c.TempNumber = t;
            }
        }
    }
}
