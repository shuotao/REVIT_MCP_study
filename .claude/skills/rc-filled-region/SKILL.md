---
name: rc-filled-region
description: "Creates and refreshes dark-grey filled-region stickers over the cut faces of reinforced-concrete walls, columns, slabs and beams in section and detail views, with geometry-fingerprint smart updates and batch processing by sheet or view. Use when RC sections must be blacked-out or greyed, or when stickers must be re-synced after the model changed: RC 貼紙, RC 填滿, 結構塗黑, 塗灰, 剖面 RC, 智慧更新, 批次貼紙, filled region, RC section fill, smart update."
---

# RC smart filled region

## Use cases

- Section and detail views need the RC cut faces filled dark grey.
- The model changes often, and the fills on every sheet must be synced without redrawing unchanged views.
- A whole set of sections on several sheets needs the fills in one pass.

Read `domain/rc-filled-region-workflow.md` first. The method follows the domain document; which tools can be
called follows the tool table in this skill (checked against both the TypeScript definitions and the Revit
handlers). The domain document's standard steps run a stand-alone entry script from the server's scratch folder
that sends commands straight to the add-in (†). That route bypasses the MCP tool layer: never run or recreate it.
Use the two MCP tools below instead; the target sheet numbers are passed as tool parameters, not edited into a
script.

## Workflow

1. **Confirm the fill type exists.** The filled-region type name is a parameter (default is a localized dark-grey
   type name). If the name is not found, the whole batch fails rather than partly succeeding, so check the type in the
   project first and confirm the name with the user.
2. **Check for stickers made before the marker existed.** The tool only cleans and updates regions carrying its
   own marker in the Comments parameter and using the filled-region type of the current run, so older dark-grey
   regions without the marker must be removed by hand first (select the old regions, confirm Comments is empty,
   delete), or they will overlap the new ones.
3. **Trial on one view.** The single-view tool works on the active view, so make the target section view active
   first (`set_active_view`), re-anchor with `get_active_view`, then run it and inspect the result: only cut faces
   filled, nothing on background elements, hand-drawn regions untouched.
4. **Batch.** Run the batch tool by sheet numbers (the view of every viewport on the sheet is processed, plan
   views included) or by explicit view ids. Resolve sheet and view identities in this turn (`get_all_sheets`,
   `get_sheet_viewport_details`); do not reuse ids from an earlier session.
5. **Read the report per view.** Each view is reported as unchanged and skipped, updated (old regions removed, new
   created) or newly created. Unchanged is the expected result for views the model did not touch.
6. **Verify visually** on one or two sheets, and report counts per view, the fill type used and any view that failed.

## Behaviour to expect (as defined by the domain document)

- RC elements are recognised by type-name keywords (rc, concrete, and their Chinese equivalents), so elements
  named otherwise are not filled; report them rather than guessing.
- Only faces cut by the view are filled, selected by face-normal against view direction and a distance tolerance.
- Changes are detected by a geometry fingerprint (centroid plus area of each cut loop) at sub-millimetre
  precision, so unchanged geometry is not redrawn.
- Regions the tool created carry a marker in Comments and only those are managed; hand-drawn regions are not deleted.
- Sheet and viewport resolution happens in the Revit handler, so large view data is not sent back over the socket.

## Handler behaviour to watch for (checked against the Revit handler)

- **Cleanup needs both the marker and the current type.** Old stickers are removed only when they carry the
  marker in Comments **and** use the filled-region type passed in this run. If the type name changes between runs,
  the old stickers are not cleaned and the new ones overlap them; remove the old ones by hand first, or keep the
  same type name.
- **Every view on a listed sheet is processed.** Batching by sheet number processes the view of every viewport on
  that sheet, with no filter on view type, so a plan view placed on the same sheet is filled too. Pass explicit
  view ids when a sheet mixes plans with sections.
- **Unknown sheet numbers are skipped silently.** A sheet number that does not exist is ignored without a message;
  the call fails only when no view at all resolves. Compare the views reported back with the sheets requested.
- **The `rc` keyword is a substring match.** The type-name check is a case-insensitive substring match, so `rc`
  can also hit unrelated type names that merely contain those letters. Review which elements were filled in the
  trial view before batching.

## Tools

| Tool | Use |
|---|---|
| `get_all_sheets`, `get_sheet_viewport_details` | Resolve sheet numbers and their viewports in this turn |
| `set_active_view`, `get_active_view` | Make the trial view active and confirm it before the single-view tool |
| `create_rc_filled_region` | Fill the RC cut faces in the active view (parameter: filled-region type name) |
| `batch_create_rc_filled_region` | Batch by `sheetNumbers` or `viewIds`, smart update (parameters: sheet numbers, view ids, filled-region type name) |

## Reference

- `domain/rc-filled-region-workflow.md`
- `domain/tool-capability-boundary.md`
