import assert from "node:assert/strict";
import { structureTools } from "../build/tools/structure-tools.js";
import { withAnnotations } from "../build/tools/annotations.js";
import { commandTimeoutMs } from "../build/tools/revit-tools.js";

const beams = structureTools.find(({ name }) => name === "create_beams_between_columns");
const floors = structureTools.find(({ name }) => name === "create_floors_from_beams");
assert.ok(beams, "create_beams_between_columns must be registered in structure-tools");
assert.ok(floors, "create_floors_from_beams must be registered in structure-tools");

// Beams: type is given, never guessed (user choice 2026-12-04).
const bp = beams.inputSchema.properties;
assert.deepEqual([...beams.inputSchema.required].sort(), ["beamType", "levelName"]);
assert.equal(bp.includeLinks?.default, true, "columns usually live in a linked structural model");
assert.equal(bp.dryRun?.default, true);
assert.equal(bp.skipExisting?.default, true);
assert.equal(bp.alignToleranceMm?.default, 50);
assert.equal(bp.minSpanMm?.default, 500);
assert.equal(bp.maxSpanMm?.default, 12000);
assert.match(beams.description, /相鄰/, "must say only adjacent columns on one axis connect");

// Floors: one per bay, inner beam faces, columns as boundary (user choice 2026-12-04).
const fp = floors.inputSchema.properties;
assert.deepEqual([...floors.inputSchema.required].sort(), ["floorType", "levelName"]);
assert.equal(fp.includeLinks?.default, true);
assert.equal(fp.includeColumns?.default, true);
assert.equal(fp.dryRun?.default, true);
assert.equal(fp.skipExisting?.default, true);
assert.equal(fp.gapMm?.default, 20);
assert.equal(fp.minAreaM2?.default, 1);
assert.equal(fp.beamTopToleranceMm?.default, 300);
assert.match(floors.description, /內緣/, "must say the boundary is the beams' inner faces");
assert.match(floors.description, /柱/, "must say columns are part of the boundary");

for (const tool of [beams, floors]) {
    const annotated = withAnnotations(tool);
    assert.equal(annotated.annotations?.readOnlyHint, false, `${tool.name} writes`);
    assert.equal(annotated.annotations?.destructiveHint, false, `${tool.name} only adds elements`);
    // Whole floor, linked models, geometry and Boolean cuts: can take minutes.
    assert.equal(commandTimeoutMs(tool.name), 300000, `${tool.name} timeout`);
}

console.log("structure chain MCP contract: PASS");
