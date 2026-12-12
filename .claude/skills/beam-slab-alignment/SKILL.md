---
name: beam-slab-alignment
description: "Plans and verifies lowering existing structural-framing beams so the beam top aligns with the underside of the correct floor slab, by writing the start-level and end-level offset instance parameters after a dry-run and a calibration-beam check. Use when beam tops must be brought to slab undersides in batch, or when a beam is aligned to the wrong slab: 降樑, 樑頂貼齊樓板底, 梁貼齊樓板底, 起始樓層偏移, 結束樓層偏移, beam top to floor bottom, slab underside alignment, start/end level offset."
---

# Beam top to slab underside alignment

Applies to existing native structural-framing beams: it writes each beam's own start/end level-offset instance
parameters so the beam top lands on the correct slab underside. IFC or linked structure is out of scope
(see `domain/ifc-structural-sync.md`).

Read `domain/beam-slab-alignment.md` before changing model data. It defines the slab-candidate filter, the
slab-selection rule, the target parameters, the failure modes and the calibration procedure. The method follows
the domain document; which tools can be called follows the tool table in this skill (checked against both the
TypeScript definitions and the Revit handlers).

## Tool availability (read first)

The batch command named in the domain document, `align_beams_top_to_floor_bottom` (†) (slab-underside sampling,
slab selection, joins disallowed before writing, offset writing, post-write geometry correction, with a dry-run
mode), **has neither a TypeScript definition nor a Revit handler, so do not call it.** Choose one route:

- **Implement it** (TypeScript definition and Revit handler) following the domain document's rule and its
  dry-run/apply parameters; or
- **External computation route, for a handful of beams only**, with the limits below.

### External computation route: limits and gates

- **Flat slabs and horizontal beams only.** Stop and ask the user if any candidate slab is sloped or shape-edited,
  or the beam is sloped; the domain document requires per-sample interpolation of the slab face for those, which no
  existing tool provides.
- **No slab underside from existing tools.** `get_element_geometry` returns only a centerline, a bounding box and
  solid statistics; it does not return the slab's underside face. For a flat, unedited slab the bounding-box
  minimum Z can serve as an approximation of the underside, and for a horizontal beam the bounding-box maximum Z
  as the current beam top; state both assumptions in the preview table and have the user confirm them.
- **One elevation basis: geometry only.** Take both Z values from `get_element_geometry` (millimetres, in the
  model's internal coordinates) and never mix in level elevations:
  - Δ = slab underside Z − current beam top Z (both from `get_element_geometry`; negative means lower the beam).
  - New offset (mm) = current offset (mm, read from `get_element_info` after confirming the project length unit)
    + Δ, for the start offset and the end offset separately; then convert to internal units (÷ 304.8, feet) for
    the write.
  - Do not subtract the `Elevation` returned by `get_all_levels` from a geometry Z. That value is measured from the
    project base point while geometry is in internal coordinates, so the two can differ by a constant shift (see the
    elevation-basis section of `domain/quantity-takeoff-excel.md`). The offsets are level-relative, so adding Δ to
    the current offset needs no level elevation at all.
- **Parameter names.** `modify_element_parameter` finds the parameter by its name, not by a built-in id. Use the
  localized start/end offset names and their fallbacks listed in the domain document's target-parameter section;
  confirm which name the beam actually carries from the `get_element_info` parameter list before writing.
- **Units.** `modify_element_parameter` writes a Double parameter with the raw number it receives, without any
  unit conversion. The `value` must be in Revit internal units (feet): divide millimetres by 304.8 before calling.
  A millimetre number sent as-is moves the beam by roughly 300 times the intended amount.
- **One beam first.** Write a single beam, read it back with `get_element_info`, and confirm both offsets before
  writing any other beam. `get_element_info` returns parameter values as display strings in the project's units
  (usually millimetres), so the read-back catches a feet/millimetre mix-up: the displayed offset should equal the
  planned offset in millimetres. The read-back only confirms what was written; it cannot detect a wrong elevation
  basis or a wrong slab, so check the resulting beam top against the slab visually as well.
- **Missing domain steps.** This route does not disallow end joins before writing and does not re-sample the
  actual beam geometry afterwards for a residual correction; the domain document requires both. Tell the user that
  joins may still extend or trim the visible beam above the slab, and check the result visually.

Do not describe a dry-run as having run if no tool or script actually produced it.

## Workflow

1. Confirm the Revit MCP connection and re-anchor the active document and levels with `get_project_info` and
   `get_all_levels` in this turn. Level names identify the beams' reference levels; level elevations are not used
   in the offset computation.
2. Query slab candidates (Floor elements) with `query_elements_with_filter`, after aligning field names with
   `get_category_fields`. Restrict candidates to real structural slabs by the naming filter the project and the
   user agree on (the domain document states the default); exclude finish layers, cover boards and facade panels
   unless the user widens the set.
3. Produce the dry-run (the † capability, or the external computation). For every beam to be adjusted, inspect the
   slab selected for each end, the sample-hit count, the slab area and the slab's level offset. Both ends should
   normally use the same slab.
4. Check that the user's calibration beams, or the sample beams the user names, resolve to the expected slabs
   before any write. Never reuse calibration beams from another project.
5. Apply only to the confirmed beam set. Applying to a whole building needs the user's agreement and keeps the
   maximum-delta safety cap. Raise the cap only temporarily for diagnosis, and never apply a large shift unconfirmed.
6. Re-run the dry-run after writing. Success is zero planned adjustments for the processed beams, or only skip
   reasons the user accepts.
7. Report: beams changed, slab chosen per beam, skipped beams with reasons, which route was used, and which
   verification actually ran.

## Safety

- Run the Revit commands of this workflow sequentially; do not run write and check commands in parallel.
- Each command should use a single Revit transaction.
- After any change to the slab-selection rule, do not apply to the whole building until at least one
  user-supplied calibration beam passes a dry-run.
- Never silently fall back to nearest-slab or largest-slab selection; the domain document explains why both fail.
- If an add-in DLL must be redeployed and the copy fails on a file lock, stop and ask the user to close Revit.

## Tools

| Tool | Use |
|---|---|
| `get_project_info`, `get_all_levels` | Re-anchor document and level names; never subtract level elevations from geometry Z |
| `get_category_fields`, `query_elements_with_filter` | Slab and beam candidates, with confirmed field names |
| `get_element_info` | Beam parameters by name, including the current start/end offsets (display strings in project units); read-back after each write |
| `get_element_geometry` | Centerline, bounding box and solid statistics in mm, internal coordinates; source of both Z values; no slab underside face |
| `modify_element_parameter` | Write approved offsets by parameter name; Double values in feet, no unit conversion, no dry-run |

## Extension steps (not currently available)

These capabilities have no TypeScript definition and no Revit handler. Implement them before this workflow can
use them:

- † `align_beams_top_to_floor_bottom`: batch sampling of the slab underside, slab selection, joins disallowed
  before writing, offset writing and post-write geometry correction, with a dry-run mode that reports the
  planned adjustments without writing.

## Reference

- `domain/beam-slab-alignment.md`
- `domain/ifc-structural-sync.md`
- `domain/tool-capability-boundary.md`
