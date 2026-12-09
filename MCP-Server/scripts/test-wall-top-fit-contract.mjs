import assert from "node:assert/strict";
import { wallTools } from "../build/tools/wall-tools.js";
import { withAnnotations } from "../build/tools/annotations.js";
import { commandTimeoutMs } from "../build/tools/revit-tools.js";

const tool = wallTools.find(({ name }) => name === "adjust_wall_tops_to_structure");
assert.ok(tool, "adjust_wall_tops_to_structure must be registered next to join_wall_tops");

const props = tool.inputSchema.properties;

assert.equal(props.wallIds?.type, "array");
assert.equal(props.levelNames?.type, "array");
assert.equal(props.includeLinks?.default, true, "structure usually lives in a linked model (user choice 2026-12-04)");
assert.equal(props.dryRun?.type, "boolean");
assert.equal(props.dryRun?.default, true);
assert.equal(props.clearanceMm?.default, 0);
assert.equal(props.minHeightMm?.default, 1500, "skips the slab the wall stands on");
assert.equal(props.maxHeightMm?.default, 8000);

assert.match(tool.description, /join_wall_tops/, "must say how it differs from join_wall_tops");
assert.match(tool.description, /頂部偏移/, "must say it writes top constraint + offset");

const annotated = withAnnotations(tool);
assert.equal(annotated.annotations?.readOnlyHint, false);
assert.equal(annotated.annotations?.destructiveHint, false);

// Several rays per wall, linked models included: a whole floor can take minutes.
assert.equal(commandTimeoutMs("adjust_wall_tops_to_structure"), 300000);

console.log("wall top fit MCP contract: PASS");
