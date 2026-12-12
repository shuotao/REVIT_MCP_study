---
name: floor-level-ordering
description: "Normalizes Revit level names into sort keys and orders floor rows in reports and workbooks in building reading order (foundation first, basements, above-ground floors with mezzanines between them, roof-penthouse floors, unresolved last), separating building-block prefixes from basement codes with one fixed rule. Use when exporting or updating Excel/CSV rows by floor, updating a space table or quantity workbook, matching Revit levels to rows, or when 10F sorts before 2F, B-1F vs B1F must be told apart, or floor names arrive as free-form text such as Chinese numerals: 樓層排序, 樓層正規化, B1F, B-1F, R1F, RF, FN, 夾層, 棟別前綴, 地下層, 屋突層, floor order, level sorting, level name normalization, building prefix, 樓層名稱前處理."
---

# Floor level ordering

Any report or table that has floor rows follows one reading order unless the user specifies another. The parsing
rule, the ordering, the alias-matching rule, the report-writing principles and the validation cases are in
`domain/floor-level-ordering.md`; read it first. The method follows the domain document; this skill only
sequences the work.

## The one parsing rule

The rule is fixed and never depends on which other names appear in the same batch of levels.

After the block prefix (first bullet below) is stripped, and before the floor part is parsed, normalize it as the
domain document's parsing rule does: remove spaces and underscores, ignore letter case, treat `樓` as `F`, and
accept leading zeros in the number (`B01F` is `B1F`, `01F` is `1F`).

- A name that starts with one or two letters followed by `-` has a **building-block prefix**; strip the prefix,
  then parse the rest. `B-1F` is above-ground floor 1 of block B; `B-B1F` is basement 1 of block B; `R-1F` is
  above-ground floor 1 of block R; `A-RF` is the roof-top level of block A.
- Without a prefix: `B1F` / `B1` is a basement, `1F` / `1樓` is above ground, `2MF` is a mezzanine, `R1F` is a
  roof-penthouse level, `RF` is the roof-top level, `FN` / `BS` is the foundation (`FN` before `BS` when both
  exist).
- Anything else is unresolved: keep the original text and flag it for human confirmation.

Never decide from a leading `B` alone whether a name is a basement or a block, and never sort names as strings.

## Input preprocessing (optional)

The parsing rule above recognizes only the standard tokens it lists; **without preprocessing, any other spelling is
unresolved**. When the names come from free-form text (a remarks column, schedule, view or sheet names, CAD file
names), preprocess first, following the "輸入前處理（選用）" section of `domain/floor-level-ordering.md`. That
section is the only place the conversion table is defined. The points below are a reading aid that summarizes
how it behaves; apply the table from the domain document, and do not extend or reinterpret it here.

- The block prefix is judged and stripped first; preprocessing acts only on the floor part that remains, so `R-1F`
  is still floor 1 of block R and does not become a roof-penthouse level.
- Typical conversions: Chinese numerals to digits, `地下<n>層` to `B<n>F` (checked before `<n>層`, so
  "地下一層" is never read as floor 1), `<n>層` to `<n>F`, `<n>FL` variants, `R<n>` to `R<n>F`, and a bare
  `屋頂` or `屋突` to `RF` (only when it is the whole name or is followed by 層, 樓 or 平面; "屋頂詳圖" stays as is).
- A bare number becomes `<n>F` **only** in a remarks (scope) column. In file names and view, sheet or schedule
  names it stays unresolved, because it is usually a drawing number, room number or revision.
- A name that holds several floors (such as `3F-5F`) or an ambiguous bare number stays unresolved; never guess.
- The preview lists the original name, the preprocessed result and the parsed result side by side.

## Workflow

1. **Take the floor list from the current source, not from the template.** Read levels with `get_all_levels`
   (and room levels with `get_rooms_by_level` when the report is room-based) in this turn. Do not let the existing
   row order of a workbook, alphabetical order or a template's fixed rows define the project's floors.
2. **Build a sort key per level name** with the rule above. Keep the full original name as the identity used for
   matching; the key is only for sorting. `A-1F` and `B-1F` are different floors and are never merged.
3. **Order**: foundation first (`FN` before `BS`; skip whichever is absent), then basements deepest first, then above-ground floors and
   mezzanines mixed by number (a mezzanine sorts between floors: `1F`, `2MF`, `3F`; its number is the floor number
   plus 0.5), then roof-penthouse levels ascending with the plain roof last, then unresolved names with their
   original text and a "needs human confirmation" flag. With several blocks the floor comes first: sort by floor
   key, and only names with the same floor key are then ordered by block letter and full name
   (`A-B2F` → `B-B2F` → `A-B1F` → `B-B1F` → `A-1F` → `B-1F`).
4. **Matching names from an external list**: a workbook may omit the block prefix. The full name and the
   prefix-stripped name may both serve as aliases, but only when the alias is unique among this batch of levels.
   If `1F` could mean `A-1F` or `B-1F`, stop and ask the user; never map silently.
5. **Show the parse before relying on it.** In a preview, list the original name (and the preprocessed result when
   preprocessing was applied) together with the parsed block, category and number. When the user states that the
   project's convention differs from the fixed rule, use the mapping or master list the user provides; never infer
   a different convention from the data. A user-supplied master order also overrides the computed order.
6. **Write the workbook**: sort first, then write. When the template has too few rows, insert rows and keep
   formatting; clear spare template rows. Never merge quantities into a neighbouring floor, and never absorb an
   unknown floor silently. When quantities come from a detail sheet, let the summary sheet reference the detail
   subtotal cells by formula instead of typing constants.
7. **Check** with the domain document's validation cases: a project with floors above 10F and several basements,
   one with mezzanine and roof-penthouse levels, one with block prefixes, and one with a foundation level; when
   preprocessing is used, also the cases for `地下一層`, `屋頂詳圖`, `R-1F` and bare numbers in file names. Report any
   unresolved level names.

## Tools

| Tool | Use |
|---|---|
| `get_all_levels` | Level names and elevations for the current project |
| `get_rooms_by_level` | Room-based reports grouped by level |

Writing the workbook is covered by `revit-excel-workbook-update`; this skill only fixes the order.

## Reference

- `domain/floor-level-ordering.md`
- `domain/quantity-takeoff-excel.md`
- `domain/room-numbering-workflow.md`
