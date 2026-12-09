---
name: fill-pattern-conversion
description: "Converts drafting-type fill patterns into model-type fill patterns so hatching stays fixed to the model when a section or detail view is rotated on a sheet, either for filled regions the user selects or for every rotated section and detail viewport in the project. Use when hatch direction does not rotate with a rotated viewport, section hatching looks wrong on a sheet, or drafting patterns must become model patterns: 填滿圖案, 製圖樣式轉模型樣式, 旋轉視埠紋理方向, 剖面線方向不對, fill pattern, drafting to model pattern, rotated viewport hatch."
---

# Fill pattern conversion (drafting to model)

## Problem

A drafting-type fill pattern keeps its direction in sheet space, so it does not rotate with a view that is
rotated on a sheet. A model-type pattern follows the view, but its spacing must be multiplied by the view scale to
keep the same printed size.

Read `domain/revit-fill-pattern-conversion.md` first. The method follows the domain document; which tools can be
called follows the tool table in this skill (checked against both the TypeScript definitions and the Revit
handlers). The domain document also names a diagnostic entry point, `check_viewports_rotation` (†): it has neither a
TypeScript definition nor a dispatcher case, so never call it.

## What the two tools actually do

Both tools take no parameters, so their scope cannot be narrowed by arguments.

| | `convert_drafting_to_model_pattern` | `auto_convert_rotated_viewport_patterns` |
|---|---|---|
| Input | The filled regions the user has selected in Revit beforehand (fails if nothing is selected; non-filled-region elements are skipped) | None; scans every viewport on every sheet in the project |
| Scale used | The scale of the **active view** | The scale of each processed view |
| Views covered | Whatever the selection is in; rotation is not checked | Only section and detail views whose viewport is rotated; plan views are not converted. Rotation is judged from both the viewport rotation and the rotation-on-sheet parameter, because the two are not always reported consistently |
| Groups | Not checked | Filled regions inside groups are skipped and counted |

Common to both: only the foreground pattern is converted (the background pattern is left as it is; a type without
a foreground pattern is skipped); a pattern that is already a model pattern is skipped; the new pattern and the new
filled-region type are named after the original with the scale appended, and an existing pattern of that name is
reused rather than duplicated.

## Workflow

1. Re-anchor the context in this turn: `get_active_view` for the current view; `get_viewport_map` to see which
   views sit on which sheets, and `get_sheet_viewport_details` for the viewports of a sheet.
2. Decide the route with the user:
   - **Trial or targeted fix**: `convert_drafting_to_model_pattern`. Switch to the target view itself first (for
     example with `set_active_view`), then have the user select the filled regions in that view. Running it while
     a sheet is the active view uses the sheet's scale and produces wrong spacing. Re-anchor with `get_active_view`
     right before the call.
   - **Project-wide fix of rotated sections and details**: `auto_convert_rotated_viewport_patterns`. It cannot be
     limited to a few viewports, so the only way to trial first is the selection route above.
3. Conversion creates new fill patterns and filled-region types that are hard to clean up in bulk, so confirm the
   trial result before running project-wide.
4. After conversion, open one affected sheet and compare the hatch direction and printed spacing with the original.
   Report what was converted, what was skipped (groups, already-model patterns, non-rotated or non-section views)
   and the view scale each conversion used.

If a particular viewport was not converted, check in Revit whether its view is a section or detail view, whether
its regions are inside a group, and its rotation and rotation-on-sheet values; there is no callable diagnostic tool
for this.

## Tools

| Tool | Use |
|---|---|
| `get_active_view` | Anchor the current view; confirm it is the target view, not a sheet, before the selection route |
| `set_active_view` | Switch to the target view before selecting regions |
| `get_viewport_map` | Which views are placed on which sheets |
| `get_sheet_viewport_details` | Viewports of a sheet |
| `convert_drafting_to_model_pattern` | Convert the selected filled regions using the active view's scale (no parameters) |
| `auto_convert_rotated_viewport_patterns` | Convert filled regions in all rotated section and detail viewports (no parameters) |

† `check_viewports_rotation` (named in the domain document): no TypeScript definition and no dispatcher case;
never call it.

## Reference

- `domain/revit-fill-pattern-conversion.md`
- `domain/sheet-viewport-management.md`
