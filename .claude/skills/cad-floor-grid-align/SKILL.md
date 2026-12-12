---
name: cad-floor-grid-align
description: "Plans and runs the CAD-to-Revit floor, grid and multi-view alignment workflow: linking CAD files into floor plans by level, aligning them to Revit grids, turning CAD axis layers into Revit grids with labels, and building floor outlines from CAD, always previewing before any write. Use when floors, shafts or grids must be created from CAD, or several CAD sheets must be aligned to the grid by floor: CAD 建樓板, 挖樓梯電梯挑空, CAD 軸線建柱線, 軸號對應, 多樓層 CAD 對位, CAD 對齊網格, 連結 CAD, floor from CAD, grid from CAD, align CAD to grid, axis label, floor opening, shaft."
---

# CAD floor, grid and multi-view alignment

Read `domain/dwg-floor-grid-align-import.md` before changing model data. It defines the floor-outline rule
(wall/column outline union, not the CAD outer line), opening detection, the grid naming and bubble-end rules,
the automatic offset method (label voting plus grid-spacing sequence matching, rejecting ambiguous or rotated
drawings) and the transaction boundaries. The method follows the domain document; which tools can be called
follows the tool table below.

## Tool availability (read first)

- Grids from a CAD layer, link-by-floor with a user-supplied anchor, and floor creation from an outline exist.
- **No tool computes the CAD offset automatically**, detects floor openings from CAD marks, creates floor
  openings, or applies the domain document's bubble-end / duplicate-name rules. For those: no tool yet; do them
  manually in Revit, or implement them following the domain document. Never describe them as having run.
- `create_floor` takes an outer boundary only (no openings) and falls back to the lowest level when the level
  name is not found; check the returned level before going on.

## Workflow

1. Confirm the Revit MCP connection. Re-anchor with `get_active_view` (it must be a floor plan for the grid
   tools), then `get_project_info`, `get_all_levels` and `get_all_grids` for existing levels and grid names.
2. **Link CAD to views.**
   - Single file: `link_cad_to_view` (`filePath`, `viewId` or `viewName`, `placement`, `unit`, `thisViewOnly`).
     Position comes only from the placement mode and insertion point; it does not snap to grids.
   - Several floors: `link_cads_by_floor` needs, per file, a CAD anchor point (mm) at a known grid intersection
     plus `gridLabelX` / `gridLabelY`. Ask the user for the anchor; the automatic offset of the domain document is
     not available. Present the file-to-view pairing (by floor code in the file name) for confirmation first.
     It commits successful items even when others fail, so review its per-item report.
3. **Grids from CAD.**
   - `preview_dwg_grids` without `layerName` lists candidate axis layers in the active plan's CAD; ask the user to
     pick the layer (exact layer name, never a partial match).
   - `preview_dwg_grids` with `layerName`, `minLengthMm`, `extendMm`, `verticalLabels`, `autoName` previews the
     grids and names. Show the table; compare names with the CAD axis labels.
   - After confirmation, `create_grids_from_dwg` with the same parameters. When the user needs names or
     bubble ends that differ from the tool's automatic rule, compute start/end points and names per the domain
     document and use `create_grids` instead (bubble end = end point).
   - Read back with `get_all_grids` and compare names and coordinates with the preview.
4. **Floor outline.** Compute the outline per the domain document (outline union of walls and columns on that
   level), list the points and the target level/type, get confirmation, then `create_floor`. Openings (stairs,
   lifts, voids): no tool yet; tell the user to edit the floor boundary manually.
5. Report: links placed and their offsets, grids created/skipped with reasons, floors created, and which
   domain steps were done manually or not done.

## Safety

- Preview first, write only after the user confirms; run write commands sequentially.
- Rotated CAD is out of scope: stop and tell the user.
- Equally spaced grids make label-free matching ambiguous; do not guess an anchor.

## Tools

| Tool | Use |
|---|---|
| `get_active_view`, `get_project_info`, `get_all_levels` | Re-anchor view, document and levels |
| `get_all_grids` | Existing grid names/coordinates; read-back after creation |
| `link_cad_to_view` | Link one CAD file to a view (no grid snapping) |
| `link_cads_by_floor` | Link several CAD files by floor code and align by a user-given anchor + two grid labels |
| `preview_dwg_grids` | List axis-layer candidates, or preview grids and names (read-only) |
| `create_grids_from_dwg` | Create grids from the chosen CAD layer |
| `create_grids` | Create grids from computed coordinates (mm) and names |
| `create_floor` | Create a floor from an outer boundary (no openings) |

## Reference

- `domain/dwg-floor-grid-align-import.md`
- `domain/dwg-column-import.md`
- `domain/tool-capability-boundary.md`
