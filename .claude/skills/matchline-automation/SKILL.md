---
name: matchline-automation
description: "Plans and verifies matchlines on a parent view that has been split into dependent views: pairs adjacent crop regions, draws the matchline, labels the neighbouring sheet number, removes stale matchline annotations and validates the result per sheet. Use when a large plan is split into dependent views placed on different sheets and the joins need matchlines with connecting sheet numbers: 銜接線, 切圖界線, 接續圖號, 從屬視圖邊界標註, 大圖拆分, matchline, dependent view split, continuation sheet number."
---

# Matchline automation

## Use cases

- A large plan is split into dependent views (zones A, B, C...) that sit on different sheets; the parent view
  needs a marked join and a label such as "matchline, continues on <sheet number>".
- The crop regions moved, and every matchline and sheet-number label must be refreshed without leaving duplicates.

Read `domain/matchline-automation.md` first, and `domain/dependent-view-crop-workflow.md` when the dependent
views still have to be created. The method follows the domain document; which tools can be called follows the tool
table in this skill (checked against both the TypeScript definitions and the Revit handlers). The domain document
names a sheet-scan entry point, `detect_sheet_matchlines` (†): it has neither a TypeScript definition nor a
dispatcher case, so never call it.

## Tool availability (read first)

Every capability marked † in this skill has no TypeScript definition and no Revit handler. Each one needs human
confirmation in Revit or a separate implementation (definition and handler). Never invent a raw command payload.

Limits of the existing drawing tools that matter here:

- `create_text_note` accepts the view id, an x/y position and the text. `textSize` is in the schema, but the
  handler does not apply it. The text type is the first text type found in the project and the alignment is
  fixed to left. Controlling the text height, choosing the text type, and setting alignment or rotation for a
  vertical join are † (adjust by hand in Revit or implement).
- Coordinates passed to `create_text_note` and `create_detail_lines` are in millimetres (the handlers convert to
  internal feet). Numbers taken from the domain document, such as the label offset, are in feet: convert them to
  millimetres before passing them (1.2 ft ≈ 366 mm).
- No callable tool lists the project's text types, so confirming that the wanted text type exists is †.
- `create_detail_lines` accepts a line style name per line and matches it as a substring of the available style
  names; confirm the exact, distinctive name with `get_line_styles` first.
- Reading a view's crop region is †, so the pairing geometry has to come from the user or a separate implementation.
- Reading the text content of existing text notes in a view is †. `query_elements` has no view parameter;
  `query_elements_with_filter` can be limited to a view, but returns element names and parameter values, and the
  text of a text note is not a parameter. Identifying stale annotations by keyword therefore needs human
  confirmation or a separate implementation.

## Workflow

1. **Anchor the parent view in this turn.** Do not hardcode a view id; ids change when a central model syncs.
   Ask the user to switch to the parent view, call `get_active_view`, and have the user confirm that the returned
   view is the parent. `get_viewport_map` returns only sheet id, sheet number, sheet name, viewport id, view id,
   view name and view type; it carries no parent/dependent relationship, so identifying a dependent view's parent
   from the sheet layout is †. Never guess the parent from view names and report it as confirmed. Run the
   matchline pass from the parent view, with its dependent views already placed on sheets; otherwise there is no
   sheet number to print.
2. **Fix the label keyword and styles with the user.** Agree on one fixed label keyword (for example the word used
   for "matchline" in the label) and keep it identical between runs: the cleanup in the next run only finds labels
   written with the same keyword in the same language. Confirm the matchline line style with `get_line_styles`; the
   text type has to be confirmed in Revit (†). Do not assume a style name from another project. If a style is
   missing, stop and ask.
3. **Pair the dependent views.** For each pair of crop regions (†), find the shared or adjacent boundary, take the
   centre of the overlap and the join direction (horizontal or vertical), and read the sheet number each neighbour
   sits on from `get_viewport_map`. The pairing is quadratic in the number of dependent views, so expect a long run
   for large splits; raise the timeout rather than retrying, since a timed-out call may still have completed in
   Revit and a retry would draw duplicates.
4. **Clean up before drawing.** Remove earlier matchline annotations identified by a stable marker. Prefer a marker
   parameter written on the annotation when one is available; otherwise match each element type on its own
   evidence: text notes by the fixed label keyword, detail lines by the matchline line style (a text note has no
   line style and a line has no text). Availability of a writable marker parameter on text notes and detail curves
   per version: 待查證（依建置版本 R22–R26 分支確認）. Never delete by proximity alone. Because the text content cannot
   be read through the existing tools (†), have the user confirm the element ids to delete before calling
   `delete_element`.
5. **Draw** the matchline with `create_detail_lines` and the label with `create_text_note`, centred on the join and
   offset slightly from the line so the text neither covers the line nor drifts away (the domain document gives the
   offset used in practice, in feet; convert it to millimetres before passing coordinates). Text height, alignment,
   text type and rotation for a vertical join are † and must be adjusted by hand or implemented.
6. **Verify per sheet.** Re-read each affected sheet with `get_sheet_viewport_details`, list the parent view's
   detail lines with `query_elements_with_filter` limited to that view, and compare matchline counts with the
   expected pairs; label text has to be checked visually (†). A sheet with zero matchlines usually means the
   dependent relationship is missing or the crop regions do not touch. A sheet that is not part of the split is
   skipped, not forced.
7. Report: parent view, pairs found, lines and labels created, stale items removed, sheets verified, unresolved
   sheets, and every step that was done by hand because of a † limit.

## Tools

| Tool | Use |
|---|---|
| `get_active_view` | Anchor the parent view (user switches to it and confirms); also a cheap connectivity pre-check |
| `get_viewport_map`, `get_sheet_viewport_details` | Sheet number of each dependent view; sheet layout; no parent/dependent relationship |
| `get_line_styles` | Confirm the matchline line style exists |
| `create_dependent_views` | Create the dependent views first when they do not exist |
| `create_detail_lines` | Draw the matchline with the confirmed line style; coordinates in mm |
| `create_text_note` | Place the label (view, position in mm, text); `textSize` not applied, first text type, left-aligned |
| `query_elements_with_filter` | List annotation elements in one view for counting; does not return text content |
| `delete_element` | Remove stale annotations, only ids identified by the marker rule and confirmed by the user |

## Extension steps (not currently available)

These capabilities have no TypeScript definition and no Revit handler. Confirm by hand in Revit, or implement them:

- † One-shot pairing of dependent views, drawing of matchlines and labels, and cleanup of stale ones.
- † Reading a view's crop region (needed for the pairing step).
- † Scanning sheets for existing matchlines (the domain document's `detect_sheet_matchlines`).
- † Listing text types; creating text notes with a chosen text type, text height, alignment and rotation.
- † Identifying the parent view of a dependent view from the sheet layout.
- † Reading the text content of text notes in a view.

## Reference

- `domain/matchline-automation.md`
- `domain/dependent-view-crop-workflow.md`
- `domain/sheet-viewport-management.md`
