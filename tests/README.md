# tests

Harnesses covering the parts of the add-in whose failure modes are silent — where the
code appears to work and produces a plausible wrong answer rather than an error.

They are plain console executables, not a unit-test framework. Exit code `0` means every
check passed; non-zero means at least one failed, so they drop into a script without a
runner. Each prints what it expected next to what it got, so a failure says which case
broke rather than just that something did.

## Running them

Build the add-in first — `MCP/bin/` is gitignored, so a fresh clone has none:

```powershell
cd MCP
dotnet build -c Release.R23 RevitMCP.csproj
```

Then:

```powershell
dotnet run -c Release --project tests\RevitMCP.Tests.SocketOrigin
```

To test another Revit year, pass the matching configuration:

```powershell
dotnet build -c Release tests\RevitMCP.Tests.SocketOrigin -p:RevitTestConfiguration=Release.R24
```

The Revit install is found by probing the usual `C:\Program Files\Autodesk\Revit <year>`
directories. Set `REVIT_TEST_DIR` to override.

**These cannot run in CI.** The repo's workflows are `ubuntu-latest`; these need .NET
Framework 4.8 and a local Revit install for `RevitAPI.dll`. Run them on a development
machine.

## RevitMCP.Tests.SocketOrigin

Starts the real `SocketService` from the built add-in and performs two raw RFC 6455
handshakes against it — one without an `Origin` header (what the Node bridge sends) and one
with (what a browser sends).

The expected results are `101` and `403`. Before the Origin check existed both returned
`101`, meaning any page open in the user's browser could connect to the add-in and issue
commands against the model being edited.

It listens on port **18964**, not the production 8964: it starts a real listener, and using
the live port would collide with a running add-in and pull its port-conflict handling —
including the process-kill path — into a test run. `ExclusiveLock` is disabled so the two
handshakes are independent; with the lock on, the second would fail with `409` for a reason
unrelated to what is being tested.

## RevitMCP.Tests.AreaDecomposer

Covers `MCP/Core/AreaDecomposer.cs`, the pure logic behind `check_area_calculation`, and `AreaFormulaPlan.cs` (which formulas `update_area_formulas` may overwrite) and `AreaPieceLayout.cs` (cut lines and piece numbers drawn by `update_area_cut_lines`): minimum
rectangle partitions, diagonal corners, rotation, coverage checks (gap, overlap and outside
measured separately so they cannot cancel), rounding order and parsing of existing formulas.
It includes 700 random outlines whose result must cover the shape exactly.

Unlike the other harnesses it compiles that one source file directly on .NET 8, so it needs
neither a Revit install nor a built add-in:

```powershell
dotnet run -c Release --project tests\RevitMCP.Tests.AreaDecomposer
```

Reading Area boundaries from a live model is not covered.

## RevitMCP.Tests.AreaFormulaNumbering

Covers the pure geometry and numbering logic behind `create_floor_area_formula`,
`renumber_parking_spaces` and `create_sequence_numbers`: polygon simplification (duplicate
and collinear vertex removal), shoelace area, rectangle/triangle classification, formula
term formatting and rounding, the skip-4 number sequence, letter labels, parking category
keyword matching, and the shared top-down/left-to-right ordering plus start-element rotation.

These are internal statics taking plain values, reached by reflection. Everything needing a
live `Document` -- boundary extraction from Revit, TextNote creation, parameter writes -- is
**not** covered here and the harness says so rather than implying it is.

53 checks. Six mutation probes were run against it on 2026-09-07 (disable collinear removal,
drop the right-angle triangle preference, switch to banker's rounding, make skip-4 test only
the units digit, accept a missing start element, chain row grouping off the previous point);
all six turned the suite red. A suite that has never been made to fail is not evidence.

## RevitMCP.Tests.PickTools

Covers the pure decision logic behind `pick_points` and `pick_elements`: the `count` and
`mode` argument rules, which view types can host a picked point (3D only with a work plane;
schedules and browsers never), how a pick session is summarised (`complete` / `partial` /
`cancelled`, where ESC is the normal way to end an open-ended point pick), feet-to-mm
rounding, and `OST_`/English category-name parsing.

The interactive part -- `Selection.PickPoint` / `PickObject(s)` waiting on the user inside
Revit, the category filter during a live pick, bringing the Revit window to the front -- is
**not** covered here and can only be checked by hand in Revit.

41 checks. Four mutation probes were run on 2026-12-04 (report a partial session as
complete, accept `count` 0, allow 3D without a work plane, drop the numeric-string guard in
category parsing). The first three turned the suite red; the fourth survived because the
guard was dead code -- the `OST_` prefix already stops numeric strings from parsing -- so the
guard was removed rather than kept untested.

The tool schemas, the 300 s Node-side timeout and the per-profile registration are covered
on the TypeScript side: `npm --prefix MCP-Server run build`, then
`npm --prefix MCP-Server run test:pick-tools-contract`.

## RevitMCP.Tests.WallOutline

Covers the pure geometry behind `create_wall_outline_area` (繞牆面積): the
`boundaryLocation` argument (`center` / `core` / `exterior`, `finish` rejected), loop
orientation, where probe points land beyond a wall edge (outside of the loop, perpendicular,
1 or 3 stations), and the per-edge outward offset that turns a wall-centre loop into an
exterior-face loop -- including a CW input, collinear walls of equal and of different
thickness (the latter must produce a jog), and an L shape's concave corner.

What needs a live model is **not** covered: placing temporary rooms, deciding interior vs
exterior walls from whether a probe room encloses, the rollback, and writing area boundary
lines / Areas / tags. Those are checked by hand in an Area Plan in Revit.

It also covers where each outline edge must move once Revit's room boundary is measured
against the wall's own centre plane (`OutlineEdgeShiftMm`) and where a compound wall's core
centre sits (`CoreCenterFromExteriorFaceMm`). Two whole-loop cases: the live TEST.rvt run on
2026-12-04 (boundary at the wall centre, 9500 x 8100, center 76.95 / exterior 80.51 m2,
checked against the walls' bounding boxes), and a hypothetical loop returned on the walls'
exterior faces. The tool measures each edge against the wall's two side faces rather than
trusting where Revit puts the room boundary. That is defensive: an earlier 2026-12-04 report
that the boundary followed the location-line parameter was a misdiagnosis, never reproduced.

41 checks. Five mutation probes were run on 2026-12-04 (flip the probe normal, drop the jog
point for parallel neighbouring edges, make the orientation test always false, ignore where
the boundary actually sits, put the core centre on the core's far face); all five turned the
suite red.

The tool schema, the dry-run default, the annotations and the 300 s Node-side timeout are
covered on the TypeScript side: `npm --prefix MCP-Server run build`, then
`npm --prefix MCP-Server run test:wall-outline-contract`.

## RevitMCP.Tests.TextReplace

Covers the pure string logic behind `batch_replace_text` (批次文字替換): the `targets`
argument (`textNote` / `roomName` / `roomNumber`, case-insensitive, canonical order, unknown
or empty rejected), finding matches (substring, non-overlapping, case-sensitive or not, and
`wholeMatch` ignoring the trailing paragraph break Revit keeps on a TextNote), and applying
them (several hits in one string, overlapping matches rejected).

What needs a live model is **not** covered: reading `FormattedText` from TextNotes, writing
back through `SetPlainText` so the rest of the formatting survives, Room name/number writes,
duplicate room-number warnings, and the read-back. Those are checked by hand in Revit.

21 checks. Four mutation probes were run on 2026-12-04 (let matches overlap, return targets
in input order, keep the trailing CR under `wholeMatch`, remove the overlap guard). The first
three turned the suite red. The fourth survived at first because the unguarded code still
threw `ArgumentOutOfRangeException`, a subclass of `ArgumentException`; the check now
requires the exact type and the mutant is killed.

The TypeScript contract is `npm --prefix MCP-Server run test:batch-replace-text-contract`.

## RevitMCP.Tests.WallTopFit

Covers the pure decisions behind `adjust_wall_tops_to_structure` (牆頂貼齊梁底／板底): where
along a wall the upward rays start (one at mid-length under 600 mm, else 3-9 stations inset
from the ends), which hit a station takes (the lowest in range; a column there means the
station sits inside a column that cuts the beam, so it is skipped rather than counted as
"nothing above"), turning the per-station undersides into one target (`uniform` / `mixed` /
`partial` / `noStructure`, highest hit wins so the wall never cuts into a beam), and planning
the write (keep an existing top constraint and change only the offset, else the highest level
at or below the target, else an unconnected height).

What needs a live model is **not** covered: the ray view, `ReferenceIntersector` hits on beams
and floors in the host and in links, skipping attached or non-basic walls, the parameter
writes and the read-back. Those are checked by hand in Revit.

32 checks. Five mutation probes were run on 2026-12-04 (take the lowest hit instead of the
highest, ignore the existing top level, drop the end inset, never report `partial`, report a
column hit as a beam); all five turned the suite red.

The TypeScript contract is `npm --prefix MCP-Server run test:wall-top-fit-contract`.

## RevitMCP.Tests.StructureChain

Covers the pure plan geometry behind the column -> beam -> floor chain.
`create_beams_between_columns` (依柱位自動上樑): which column pairs get a beam (adjacent
columns on one axis only, X runs then Y runs, an off-axis tolerance anchored on each axis's
first column so a slow drift is not chained into one axis, span limits) and whether an
existing beam already covers a span (same line, at least half the span).
`create_floors_from_beams` (樑圍出的封閉區自動建樓板): the plan footprint of a beam or
column along its own axis (extended along the beam only), turning the bottom faces of the
beam-and-column union into bays (every hole is a bay; a face lying inside a bay, such as an
isolated column or an inner beam ring, is an opening of the smallest bay around it),
cleaning a loop, area, and an interior point that stays inside a U shape (used to skip bays
that already have a floor).

What needs a live model is **not** covered: collecting columns, beams and floors from the
host and linked models, the Boolean union itself, and placing beams and floors. Those are
checked by hand in Revit.

36 checks at first. Six mutation probes were run on 2026-12-04 (anchor axis grouping on the last
column instead of the first, connect every pair on an axis instead of neighbours, ignore
rotation in the footprint, extend the footprint sideways too, count any overlap as covered,
always use the centroid as the interior point); all six turned the suite red. On 2026-12-06
the bay cut changed from "outer box − union" (a Boolean Difference that, live on TEST.rvt,
returned no bays without any error) to "holes in the union's bottom face"; four probes on
the new code (take the outer loop as a bay, drop islands, give an island to the largest
bay around it, drop the area guard) all turned the suite red -- the largest-bay probe only
after a nested-ring case was added.

Later on 2026-12-06 a live run showed Revit returning one face with two outer loops (an
existing floor cut in two by a beam), so loops are now told apart by how many other loops of
the same face enclose them (odd = hole = bay) instead of by order or size, and "is this point
on an existing floor" uses the even-odd rule over all loops (`PointOnFaceMm`). 41 checks;
three more probes (point-on-face = inside any loop, first loop is the outer one again, depth
without the area guard) all turned the suite red.

The TypeScript contract is `npm --prefix MCP-Server run test:structure-chain-contract`.

## RevitMCP.Tests.OpeningMarks

Covers the pure decisions behind `renumber_opening_type_marks` (門窗類型標記依尺寸重編): which
prefix a type gets (door category `D`, window category `W`, `DW` when the family or type name
contains a keyword, case-insensitive, an empty keyword never matching), the default keywords
when `dwKeywords` is not given (「門連窗」 and `DW`, added 2026-12-07 for families named `DW2` /
`DW6`; an explicit list replaces them), the rule that a keyword made only of ASCII characters
must not touch an ASCII letter on either side (`DW2`, `dw-6`, `門DW` match; `Sandwich`,
`SHADOW`, `DWG`, `XDW-1` do not; a later standalone hit still counts) while a non-ASCII keyword
keeps plain substring matching, the
`categories` argument (case-insensitive, canonical order, unknown or empty rejected), and how
marks are numbered: each prefix counts on its own, width ascending, then height, then type
name, with widths compared to the millimetre so feet-conversion noise does not split equal
sizes.

What needs a live model is **not** covered: reading type width/height parameters, counting
instances (only used types are numbered), detecting collisions with marks left on types that
are not renumbered, writing the Type Mark and the read-back. Those are checked by hand in Revit.

31 checks. Six more probes on 2026-12-07 against the `DW` default (treat ASCII keywords as
plain substrings, check only the letter before, only the letter after, give up after the first
hit, drop `DW` from the default, case-sensitive search) all turned the suite red. The `DWG` /
`XDW-1` cases are what separate the two one-side probes: `Sandwich` and `SHADOW` have a letter
on both sides, so either one-side check alone still rejects them. Six mutation probes were run on 2026-12-06 (compare raw widths instead of whole
millimetres, sort taller first, one counter across all prefixes, case-sensitive keywords, let
an empty keyword match everything, return categories in input order); all turned the suite
red. The raw-width probe survived at first because the equal-to-the-millimetre case put the
wider type first anyway; the case was rearranged so rounding decides the order, and the mutant
is killed.

The TypeScript contract is `npm --prefix MCP-Server run test:opening-marks-contract`.

## RevitMCP.Tests.Markdown

Covers the inline Markdown tokenizer behind the built-in AI assistant pane
(`MCP/UI/MarkdownInlineTokenizer.cs`): which spans become code, bold, italic or plain text,
and what each one shows. Backslash escapes follow CommonMark — a backslash before ASCII
punctuation shows only the punctuation and stops it acting as markup (`C1D1\_B3FL` shows
`C1D1_B3FL`, `\*x\*` is not italic); a backslash before anything else, and every backslash
inside a code span, is shown as typed.

What needs WPF is **not** covered: turning tokens into Runs, fonts and colours, and the
block-level parsing (headings, lists, tables). Those are checked by eye in the pane. A `\|`
inside a table cell is still split as a column separator.

17 checks. Six mutation probes were run on 2026-12-12 (drop the escape alternative, drop the
lookbehind that stops an escaped `*` closing italic, the same for bold, skip unescaping inside
bold, stop merging adjacent text, keep the backslash on an escape); all turned the suite red.
The bold-lookbehind probe survived at first because its case (`**a\*\*`) could not match bold
even without the guard; the case is now `**a\**` and the mutant is killed.

## RevitMCP.Tests.ExcelCellUpdate

Covers `MCP/Core/ExcelCellUpdate.cs`, the whole of the experimental `update_excel_cells`
(#170). It has no Revit dependency, so the harness compiles the source file directly on
net8.0 (like AreaDecomposer) with the same ClosedXML version as the add-in, and runs the real
write path on workbooks it generates in a temporary folder: header search within the first
30 rows (line breaks in headers, two candidate rows, duplicated header text), key → exactly one
row, formula refusal with the pure-constant exception, merged-cell and key-column refusals,
dry run leaving the file byte-identical, all-or-nothing, timestamped backup (never
overwritten within the same second), red marking, read-back of target and untouched cells,
idempotent re-run, `.xls`/`.xlsm`/relative/read-only/locked refusals, and workbooks with a
picture, a pivot table or a chart being refused untouched.

Not covered: the restore-from-backup branch after a read-back mismatch (ClosedXML cannot be
made to save wrong data on purpose) and Excel's own recalculation. Two mutation probes on
2026-12-22 (accept every formula; ignore DrawingML parts) turned the suite red.

```powershell
dotnet run -c Release --project tests\RevitMCP.Tests.ExcelCellUpdate
```

## RevitMCP.Tests.SheetRenumber

Covers `MCP/Core/SheetRenumberPlan.cs`, the plan behind the experimental
`apply_sheet_renumber_map` (#172): input validation, both conflict rules (duplicate targets,
including an unchanged entry's number; a target held by a sheet outside the map, placeholder
sheets included, compared case-insensitively), refusal when any sheet number already contains
`tempSuffix`, unchanged entries, unique temporary numbers, and a replay of the two phases
against a table that throws on duplicate numbers, showing swaps, rotations and chains never
collide. net8.0, no Revit install needed.

Not covered: Revit's own validation of sheet-number characters, TransactionGroup
assimilation and Undo — those need a live model.

```powershell
dotnet run -c Release --project tests\RevitMCP.Tests.SheetRenumber
```

## RevitMCP.Tests.AreaPlan

Covers `MCP/Core/AreaPlanLogic.cs`, the Revit-free ordering and numbering behind the
experimental area-plan tools (#173): NFKC + trim + upper-case natural sort of area numbers,
row/column banding with a mm tolerance, `{level}` prefix substitution and the refusal rules
for sequence numbering. net8.0, no Revit install needed.

Not covered: trial placement, Revit's duplicate-area warnings, tags and the Excel backup —
those need a live model.

```powershell
dotnet run -c Release --project tests\RevitMCP.Tests.AreaPlan
```

## RevitMCP.Tests.RoomFinish

Covers `MCP/Core/RoomFinishMath.cs`, the 2D geometry and grouping behind the experimental
room-finish tools (#174): inward offset by half the wall thickness with corner joins
(rectangle, L-shape, island loop), short and collapsing edges, threshold rectangles, wall
heights, finish-code normalisation and colour-filter grouping and names. net8.0, no Revit
install needed.

Not covered: reading room boundaries, wall placement on the location line, door–room
lookup and filter display — those need a live model.

```powershell
dotnet run -c Release --project tests\RevitMCP.Tests.RoomFinish
```

## RevitMCP.Tests.MaterialViewParam

Covers `MCP/Core/MaterialViewParam/MaterialViewParamLogic.cs`, the Revit-free logic behind
the experimental material, view and parameter tools (#174): NFKC case-insensitive material
name keys and the rename planner's refusals, the view-scale parser (half- and full-width,
`1:100`, `1/100`, range 1–24000), parameter-table conflict merging, floor-level parsing and
ordering per `domain/floor-level-ordering.md`, and view naming. It links against the built
`RevitMCP.dll`, so build a Release config first.

```powershell
dotnet run -c Release --project tests\RevitMCP.Tests.MaterialViewParam
```

## Adding to these

The add-in is referenced with `Private=false`, so it is never copied next to the harness and
a rebuilt `MCP/` is picked up without rebuilding the test. `tests/Directory.Build.props`
bakes the resolved path in as assembly metadata for the `AssemblyResolve` hook in
`tests/Shared/RevitAssemblies.cs`, which is linked into every harness project.

Anything reachable without a live `Document` belongs here. Anything needing an open model
does not — say so in the output rather than pretending it was covered.
