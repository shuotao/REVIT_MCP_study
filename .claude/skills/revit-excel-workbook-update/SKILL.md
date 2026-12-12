---
name: revit-excel-workbook-update
description: "Orchestrates building or repairing a tool that writes Revit quantities into a user's existing Excel workbook (.xls/.xlsx): workbook contract inspection, dry-run preview, column-address governance, formula protection, timestamped backup, change marking, canonical-form read-back and subtotal verification. Use when a Revit quantity must be written into the user's own estimate workbook instead of a new report: 更新既有 Excel, 保護公式, dry-run, 回讀驗證, 備份, 就地更新, Excel COM, #REF!, 欄位位址, 變動標示, update existing workbook, in-place update, formula protection."
---

# Revit to existing Excel workbook update

Use this skill when a tool updates a user-provided `.xls` or `.xlsx` workbook instead of generating a new report.
The method lives in the domain document; this skill sequences the work. The verification ladder below follows the
domain document's ladder; gates a, b and c after it are added by this skill on top of the domain ladder.

There is currently no MCP tool that writes into an existing Excel workbook. (Some report tools generate a new
`.xlsx` file; none of them opens and updates a user's existing workbook.) The write side (open the workbook
once, locate rows and columns, compute the dry-run diff, back up, write, recalculate, read back, restore on
failure) is a dagger capability (†): it must be implemented separately, for example with Excel COM or an external
program. The read side can use the Revit tools listed below. This skill does not assume any particular write
implementation exists.

## Required reading

Read `domain/revit-excel-workbook-update.md` before changing any code. For the calculation rules of each takeoff
category, see `domain/quantity-takeoff-excel.md`. When the workbook has a room master sheet, also read
`domain/room-space-table-sync.md`; when rows are grouped by floor, read `domain/floor-level-ordering.md`.

## Workflow

1. **Inspect the workbook contract**: sheet names, target item labels, input columns, multiplier columns, formula
   columns, subtotal/index sheets, hidden rows, protected formulas. Read each sheet's used range values in one
   pass; do not rely on `Range.Find`, which cannot see text produced by formulas.
2. **Inspect the Revit source boundary** with the read tools: named schedules, category collectors, selected
   elements, level names, type names, dimensions, element ids. Re-query in the current turn; never reuse ids or
   counts from an earlier turn.
3. **Build a dry-run preview before writing**: source counts, matched workbook rows, old value -> new value,
   actual formulas, warnings, blocked items. List rooms or items the workbook has but Revit lacks; never delete
   silently.
4. **Confirm**: the user sees the preview in a confirmation step before any write. A plain yes/no dialog is not a
   preview. Unresolved warnings are stated, not waved through.
5. **Back up**: timestamped backup of the workbook in the same folder, verified valid; refuse a read-only
   workbook. Snapshot the whole workbook's values right after opening read-write so changes can be diffed later.
6. **Write the smallest set of input cells.** Preserve formulas, formatting, row order, sheet names and
   cross-sheet links. Resolve every formula reference from a semantic anchor (unique label, column name, key) at
   the last moment after the final layout is known; never type a column letter, a cell address or a column
   number as a literal, and never treat a remembered row or column number as identity.
7. **Recalculate, mark, save**: mark changed cells so the user can see what moved, then save. Mark every cell
   whose value changed (including totals and subtotals that changed through formulas) and every cell whose formula
   changed even when its value did not. "Clear the previous marks" restores only the marks this tool set last
   time: a cell's original fill is restored, and cells the user edited afterwards or another tool also marked are
   left alone.
8. **Read back and verify** (see gates) and show a "what changed" report built from the before/after diff, not
   from what the tool claims it wrote.
9. **Mutation-test dynamic workbooks**: insert a title row, append a data row, reorder material columns, move the
   labelled total row; every total range must still cover exactly the current data.

## Gates

- Re-read keys, formulas and protection state immediately before writing when preview and write are separate steps
  (the workbook may have changed during confirmation).
- Fail closed when a row label, header anchor or business key is missing or duplicated; never take the first
  plausible match. A formula whitelist failure blocks the write but never the preview.
- Compare formulas in Excel's canonical form on both sides (preview diff, pre-write re-check, read-back). Excel
  rewrites constants on write (`=0.90+0.60` is stored as `=0.9+0.6`), so raw-string comparison produces phantom
  changes and a failed read-back that rolls the whole update back. Details: the domain section on canonical-form
  read-back.
- Open Excel once per update and run locate, write, recalculate, save and read-back in that one session, printing a
  stage marker for each. Respect function-argument and formula-length limits of the file format; split long
  formulas and make sure every formula shape written is accepted by the tool's own whitelist.
- Audit every summary `SUM` against the actual first and last data rows, and audit cross-sheet references to
  managed total rows across the whole workbook. A valid numeric result is not proof the reference is current.
- Prefer a whole-column `SUMIFS` keyed on the room number over a sum of individual row references, so deleting a
  row does not leave `#REF!`.
- After save: no new `#REF!`, `#VALUE!`, `#NAME?` or `#DIV/0!`; protected formulas unchanged; subtotal/index links
  intact. Compare error-cell counts before and after, and claim "same as before", never "zero errors", when the
  workbook already had some.
- Unresolved warnings that could materially change a quantity block a completion claim.

## Source-boundary guardrails

- Do not replace an explicit schedule boundary with a broad category fallback unless the user approves.
- Within one collection run, de-duplicate by ElementId; for elements from a linked model, include the link
  instance id in the key. Identify levels by `(source model, LevelId)`, not by the host level id or a bare name;
  use the full level name or elevation only when mapping levels across models, and then only through an explicit
  mapping. Identity across runs
  (the key stored in the workbook or a database) is `(SourceModelKey, UniqueId)`; an ElementId is not a stable
  cross-run key.
- Geometry comparisons against levels use the elevation basis named in the domain document (it points to the
  elevation-basis section of `domain/quantity-takeoff-excel.md`); a constant offset in net heights or ceiling
  matches usually means the wrong basis.
- Keep full level names. Do not merge names that merely look alike; floor naming and alias matching follow
  `floor-level-ordering`.
- Match workbook rows by normalized item text plus dimension evidence before any fixed row number.
- Classification must be reproducible: exact schedule membership for the broad class, dimensions with an explicit
  unit and tolerance for the subclass, names or parameters only as a fallback. Items that cannot be classified go
  to warnings, never into the nearest type. Convert units once, at the classification boundary.
- When a quantity rule depends on procurement or office convention, expose it as a user option and show in the
  preview how each option changes the cells about to be written.

## Verification ladder

The rungs below follow the domain document's verification ladder. Run every rung that applies and state which did
not run:

1. Unit tests of the pure logic, kept in modules that run without Revit or Excel. When the production runtime
   differs from the test runtime (language or version), also compile and load the code on the production runtime;
   a pass on a different runtime is a false green.
2. Mutation test of the fix: remove the fix and confirm a test fails. A test that stays green without the fix
   guards nothing.
3. Output comparison against frozen fixtures (cells, formulas, merged ranges, COM call sequence), together with
   the domain document's static scan for hand-written addresses. When an output change is deliberate, regenerate
   the fixture, read the diff summary to confirm it is the intended change, then re-run. Regenerating a fixture
   without reading the diff disables the gate.
4. Rehearsal on a copy of the real workbook with real Excel COM, including a formula with a trailing-zero constant
   written then read back, row insert and delete, error-cell counts before and after, and a backup that exists.
5. Live run on a real model.

Offline-all-green never replaces the live run, and the report says plainly when the live run has not happened.

## Gates added by this skill (beyond the domain ladder)

The following a, b and c are gates this skill adds outside the domain document's verification ladder:

a. **Wiring test.** A text-level test that asserts each entry point calls the intended function, so a correct
   function that is no longer called cannot pass unnoticed.
b. **Static address scan, before and after.** Search the source for hand-written column letters, cell or range
   literals and numeric column indexes passed to cell accessors (excluding documentation strings and explicitly
   marked exceptions); any hit fails. Run it before and after the change and diff the two results: only the files
   being fixed may differ.
c. **Shared code.** Before editing a module that several workbook tools share, list every tool that uses it. Do
   not fix the workbook in front of you by hardcoding: a fix that repairs one tool can silently break a sibling that
   shares the module. The report names the files changed, the other tools that share them, and the rungs and gates
   above that each of those tools passed.

## Tools

Read side only (both the TypeScript definition and the Revit handler already exist):

| Tool | Use |
|---|---|
| `get_project_info`, `get_all_levels` | Document and level names for the source boundary |
| `get_rooms_by_level`, `get_room_info` | Room identity, number, name, level, area |
| `get_room_surface_areas` | Wall, floor and ceiling surfaces with opening deductions |
| `calculate_room_scaffold_perimeters` | Per-room finish-boundary perimeter for a room-based sheet. Its defaults exclude some levels (for example `FN`, `TF`) and some room-name keywords: pass empty `excludeLevels` and `excludeKeywords` (as `domain/room-space-table-sync.md` requires) and check the room count against all placed rooms. Returns ElementId but currently no UniqueId, so cross-run identity needs a separate read or an extension of the tool |
| `get_room_door_counts`, `get_room_window_counts` | Opening counts per room |
| `list_schedules`, `read_schedule` | Named schedules as the quantity boundary, and their contents |
| `query_elements`, `query_elements_with_filter` | Category collectors; align field names with `get_category_fields` first |
| `get_linked_models`, `query_linked_elements` | Optional linked-model sources |
| `read_excel_tables` | Read-only inspection of `.xlsx` table structure within the print area; it does not replace the per-cell read of formula text and protection state needed before a write |

The write side is a dagger capability (†) with no existing tool: opening the workbook in a single session, row and
column location, dry-run diffing, backup, writing, recalculation, read-back comparison and failure restore all
need their own implementation.

## Reference

- `domain/revit-excel-workbook-update.md`
- `domain/quantity-takeoff-excel.md`
- `domain/room-space-table-sync.md`
- `domain/floor-level-ordering.md`
