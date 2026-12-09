import assert from "node:assert/strict";
import { areaFormulaTools } from "../build/tools/area-formula-tools.js";
import { withAnnotations } from "../build/tools/annotations.js";
import { commandTimeoutMs } from "../build/tools/revit-tools.js";

const tool = areaFormulaTools.find(({ name }) => name === "create_wall_outline_area");
assert.ok(tool, "create_wall_outline_area must be registered next to create_floor_area_formula");

const props = tool.inputSchema.properties;

// The seed point is the whole input: it says which building to trace.
assert.deepEqual(tool.inputSchema.required, ["x", "y"], "x and y (seed point inside the building) are required");
assert.equal(props.x.type, "number");
assert.equal(props.y.type, "number");

assert.deepEqual(props.boundaryLocation?.enum, ["center", "core", "exterior"]);
assert.equal(props.boundaryLocation?.default, "center", "wall centre is the default, same as create_floor_area_formula");

assert.equal(props.dryRun?.type, "boolean");
assert.equal(props.dryRun?.default, true, "dry-run first: the tool must not write unless asked");
assert.equal(props.placeArea?.default, true);
assert.equal(props.tagArea?.default, true);

// The description must tell the AI where it works and how it fits the permit workflow.
assert.match(tool.description, /建地平面/, "must say it only works in an area plan");
assert.match(tool.description, /pick_points/, "must point at pick_points for the seed point");
assert.match(tool.description, /create_floor_area_formula/, "must say what comes next");

const annotated = withAnnotations(tool);
assert.equal(annotated.annotations?.readOnlyHint, false, "writes area boundary lines");
assert.equal(annotated.annotations?.destructiveHint, false, "adds elements, removes none");

// Probing walls with temporary rooms scales with the number of walls: give it the long tier.
assert.equal(commandTimeoutMs("create_wall_outline_area"), 300000);

console.log("wall outline area MCP contract: PASS");
