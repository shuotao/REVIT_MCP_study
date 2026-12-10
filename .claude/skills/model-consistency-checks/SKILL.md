---
name: model-consistency-checks
description: "Runs read-only internal consistency checks on a Revit model: walls not attached to slabs, inconsistent level offsets among groups of the same type, duplicate door/window marks, and overlapping parking bays, and reports findings with unreadable values kept separate. Use when the model must be audited for problems Revit does not warn about: 模型一致性, 牆未貼附樓板, 群組偏移不一致, 門窗編號重複, 車位重疊, model consistency, wall slab attachment, group offset, duplicate mark, parking overlap."
---

# Model consistency checks (read-only)

Read `domain/model-consistency-checks.md` first. It defines the four checks, their tolerances (declared by the
user, defaults are fallbacks only), decision rules and output columns. **This skill never writes to the
model.** The only allowed side effect is selecting elements for the user to inspect.

## Tool availability (read first)

The decision logic has no tool; compute it in the conversation or an external script from the data below.
Some required fields (attachment flags, group offset parameter, bounding-box bottoms/tops) may not be returned
by existing tools; when a field is missing, report "unreadable", never treat it as false, 0 or empty.

## Workflow

1. Confirm the Revit MCP connection; re-anchor with `get_active_view`, `get_project_info` and `get_all_levels`.
2. Ask the user which checks to run and the tolerances; write them into the report.
3. Align field names with `get_category_fields`, then fetch candidates with `query_elements_with_filter`
   (walls, model groups, doors/windows, parking).
4. Per check:
   - Wall-slab attachment: `get_wall_info` / `get_element_info` per wall for heights, offsets and attachment
     parameters.
   - Group offsets: `get_element_info` per group instance; compare within the same group type.
   - Duplicate marks: `get_field_values` or the query result for the mark field; group by mark.
   - Parking overlap: element geometry via `get_element_info`; overlaps per domain rules.
5. Report most important first, with an "unreadable / cannot decide" category and counts of skipped items.
6. Optional: `select_element` (`elementIds`) on the findings the user wants to inspect.

## Tools

| Tool | Use |
|---|---|
| `get_active_view`, `get_project_info`, `get_all_levels` | Re-anchor |
| `get_category_fields`, `get_field_values`, `query_elements_with_filter` | Candidates and field values |
| `get_element_info`, `get_wall_info` | Per-element parameters |
| `select_element` | Select findings for manual review (no model change) |

## Reference

- `domain/model-consistency-checks.md`
