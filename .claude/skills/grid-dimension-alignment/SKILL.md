---
name: grid-dimension-alignment
description: "Adds grid dimension chains to plan views that lack them, finds and hides duplicate grid dimensions across a main view and its dependent views, and prepares grid end alignment in a plan view, always as preview, confirm, then write. Use when plans on sheets need overall and segment grid dimensions, duplicated grid dimensions must be cleaned up, or grid ends should be aligned: 網格尺寸, 軸線尺寸, 柱線標註, 補網格尺寸, 重複尺寸隱藏, 網格對齊, 軸號重編, grid dimension, grid dimension chain, duplicate dimension, hide duplicate, grid alignment."
---

# Grid dimensions and grid alignment

Read `domain/grid-dimension-and-alignment.md` before changing model data. It defines A (add grid dimension
chains), B (hide duplicate grid dimensions) and C (one-shot grid alignment), the shared guards (temporary
hide/isolate refusal, `ProjectElevation` for Z, paper-mm to model-mm conversion) and the preview/confirm rules.
Room clear dimensions are a different method: use the `auto-dimension` skill.

## Tool availability (read first)

- **A** can be composed from existing primitives: grid references from `get_element_faces_in_view`, dimensions
  from `create_dimensions_from_references`. The batch analysis layer (which views lack grid dimensions, chain
  layout, dependent-view hiding) has no tool; do it per view following the domain document.
- **B**: only the hide write exists (`hide_elements`, undo with `unhide_elements`). Candidate detection and the
  "keep at least one visible" check: no tool yet; the user must identify the duplicates, or implement per domain.
- **C** (grid end alignment, crop by grid, label renumbering): no tool yet; manual in Revit or implement per
  domain. `align_view_cropbox_to_element` and `shift_view_cropbox` do not crop by grid intersections.
- `create_dimension` is **not** for grid dimensions: it dimensions two points with detail lines, not grids.

## Workflow

1. Confirm the Revit MCP connection and re-anchor with `get_active_view`. Refuse if the view is not a plan or
   is in temporary hide/isolate (ask the user to reset it).
2. Read grids with `get_all_grids`; optionally `calculate_grid_bounds` for a named grid range.
3. **A: add a chain (per view).**
   1. `get_view_dimension_references` to see whether grid dimensions already exist; skip views that have them.
   2. `get_element_faces_in_view` (`viewId`, `elementId` = each grid) to get each grid's stable reference.
   3. Order the references along the chain, place the line per the domain layout rules (top and left, offset in
      paper mm x view scale), and show the plan: view, side, grid labels, line position.
   4. After confirmation, `create_dimensions_from_references` (`viewId`, `dimensions[].references`,
      `dimensions[].line`, optional `typeId`). Read back with `get_view_dimension_references`.
   5. In a dependent view, the new dimension may appear in the whole view group; follow the domain's
      "show only in the target view" step and hide it in the other views with `hide_elements` after confirmation.
4. **B: hide duplicates.** List the user-identified duplicate dimension IDs per view and the one kept visible;
   after confirmation call `hide_elements` (`elementIds`, `viewId`) per view. Report how to undo
   (`unhide_elements`).
5. **C: alignment.** Produce only the analysis the domain document describes (current vs planned ends from
   `get_all_grids`) and state that applying it has no tool yet.
6. Report views changed, dimensions created/hidden, skipped views with reasons, and steps not available.

## Safety

- Never write before the user confirms the preview; run writes sequentially.
- Hiding is per view and reversible; never delete dimensions as a substitute.
- Grid names are model-wide; do not rename grids from this skill.

## Tools

| Tool | Use |
|---|---|
| `get_active_view` | Re-anchor the active view |
| `get_all_grids`, `calculate_grid_bounds` | Grid data and grid-range bounds |
| `get_view_dimension_references` | Existing dimensions and their references (read-only) |
| `get_element_faces_in_view` | Stable references for grids in a view |
| `create_dimensions_from_references` | Create grid dimension chains from references |
| `hide_elements`, `unhide_elements` | Hide duplicates per view / undo |

## Reference

- `domain/grid-dimension-and-alignment.md`
- `domain/stair-annotation-replication.md`
- `domain/section-datum-adjustment.md`
