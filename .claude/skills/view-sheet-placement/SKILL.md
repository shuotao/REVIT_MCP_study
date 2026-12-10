---
name: view-sheet-placement
description: "Builds a view-to-sheet placement plan for many views, checks it against sheets and title blocks, places the views after user confirmation, then centres titles and verifies the result. Use when many views must be put on new or existing sheets in a planned order, or placed viewports need verification: 視圖放到圖紙, 批次放置視圖, 預排計畫, 圖紙排版, 視埠放置, 標題置中, place views on sheets, view to sheet plan, batch viewport placement, sheet layout plan."
---

# View-to-sheet placement plan

Read `domain/view-to-sheet-placement-plan.md` before writing. It defines the light-weight inputs, filtering and
natural sort, the plan's invariants (one view, one sheet), "do not guess" pairing, layout calculation and the
single-transaction placement. Existing-skill boundaries: arranging drafting viewports on one sheet is
`viewport-arrangement`; aligning a series of placed viewports to an anchor is `align-views-on-sheets`;
section-number-driven automatic layout is `domain/auto-sheet-layout.md`.

## Tool availability (read first)

- No tool builds the plan, measures view outlines without leaving traces, round-trips the plan through Excel,
  or places views onto an **existing** sheet. Build the plan in the conversation; for existing sheets: no tool
  yet, manual placement in Revit or implement per domain.
- `create_sheet_with_views` creates a **new** sheet and places views (supports `dryRun`).
- `arrange_viewports_on_sheet` places and arranges drafting views on one sheet only, in two transactions.

## Workflow

1. Confirm the Revit MCP connection; re-anchor with `get_active_view` and `get_project_info`.
2. Inputs (light-weight only): `get_all_views`, `get_all_sheets`, `get_titleblocks`, `get_viewport_map`
   (which views are already placed).
3. Build the plan per the domain document: filter, natural-sort, pair views to sheets without guessing, and show
   it as a table (sheet number/name, ordered views, scale, status new / already here / conflict). Get explicit
   confirmation; unresolved pairs stay unassigned.
4. Place:
   - New sheets: `create_sheet_with_views` with `dryRun: true` first (`number`, `name`, `views`, optional
     `templateSheetId`, `titleBlockTypeId`, `centerMm`); show the result, then run with `dryRun: false`.
   - Drafting views on one sheet: `arrange_viewports_on_sheet` after confirmation.
   - Existing sheets with other view types: no tool yet (see above).
5. Positions and titles (optional): `position_viewports_on_sheet` for anchor-based placement;
   `move_viewport_titles` (`mode: below-view-center`, `gapMm`, `dryRun: true` first) or
   `set_viewport_title_position` (read without `titleMm`, then write) to centre titles.
6. Verify per domain section 10: `get_sheet_viewport_details` (centres and boxes inside the title block, count
   equals the plan) and `get_viewport_map` (each view on the planned sheet). Do not trust "no exception".
7. Report sheets created, views placed, skipped/conflicting views with reasons, and what was left manual.

## Safety

- Nothing is written before the plan is confirmed; dry-run first wherever a tool supports it.
- Do not save the project automatically.
- Run write commands sequentially.

## Tools

| Tool | Use |
|---|---|
| `get_active_view`, `get_project_info` | Re-anchor |
| `get_all_views`, `get_all_sheets`, `get_titleblocks`, `get_viewport_map` | Plan inputs |
| `create_sheet_with_views` | New sheet with views, `dryRun` supported |
| `arrange_viewports_on_sheet` | Drafting views on one sheet |
| `position_viewports_on_sheet` | Anchor-based viewport positions |
| `move_viewport_titles`, `set_viewport_title_position` | Title centring |
| `get_sheet_viewport_details` | Read-back verification |

## Reference

- `domain/view-to-sheet-placement-plan.md`
- `domain/sheet-viewport-management.md`
- `domain/viewport-type-scale-sync.md`
