import assert from "node:assert/strict";
import { pickTools } from "../build/tools/pick-tools.js";
import { withAnnotations } from "../build/tools/annotations.js";
import { commandTimeoutMs } from "../build/tools/revit-tools.js";
import { registerRevitTools } from "../build/tools/index.js";

// --- both tools exist ---
const pickPoints = pickTools.find(({ name }) => name === "pick_points");
const pickElements = pickTools.find(({ name }) => name === "pick_elements");
assert.ok(pickPoints, "pick_points must be registered in pickTools");
assert.ok(pickElements, "pick_elements must be registered in pickTools");

// --- pick_points contract ---
const countProp = pickPoints.inputSchema.properties.count;
assert.ok(countProp, "pick_points must expose count");
assert.equal(countProp.minimum, 1, "count minimum is 1 (omit count to pick until ESC)");
assert.equal(countProp.maximum, 100, "count maximum must match the C# PickPointsMaxCount");
assert.equal(pickPoints.inputSchema.properties.snap?.type, "boolean");
assert.equal(pickPoints.inputSchema.properties.prompt?.type, "string");
assert.deepEqual(pickPoints.inputSchema.required ?? [], [], "every pick_points argument is optional");

// --- pick_elements contract ---
const modeProp = pickElements.inputSchema.properties.mode;
assert.deepEqual(modeProp?.enum, ["single", "multiple"]);
assert.equal(modeProp?.default, "single");
assert.equal(pickElements.inputSchema.properties.categories?.type, "array");
assert.deepEqual(pickElements.inputSchema.required ?? [], [], "every pick_elements argument is optional");

// --- descriptions must warn the AI that the call blocks on the user ---
for (const tool of [pickPoints, pickElements]) {
  assert.match(tool.description, /300/, `${tool.name} description must state the 300 s wait`);
  assert.match(tool.description, /ESC/, `${tool.name} description must say how the user cancels`);
}

// --- annotations: picking never writes the model ---
for (const tool of [pickPoints, pickElements]) {
  const annotated = withAnnotations(tool);
  assert.equal(annotated.annotations?.readOnlyHint, true, `${tool.name} must be readOnlyHint=true`);
  assert.equal(annotated.annotations?.destructiveHint, false, `${tool.name} must be destructiveHint=false`);
}

// --- timeout: interactive commands wait 300 s, others keep their tier ---
assert.equal(commandTimeoutMs("pick_points"), 300000);
assert.equal(commandTimeoutMs("pick_elements"), 300000);
assert.equal(commandTimeoutMs("get_project_info"), 30000, "default tier unchanged");
assert.equal(commandTimeoutMs("open_document"), 120000, "slow tier unchanged");
assert.equal(commandTimeoutMs("check_mep_spacing"), 300000, "long-running tier unchanged");

// --- every profile carries the pick tools (generic interaction, not a workflow) ---
const profiles = ["full", "architect", "mep", "structural", "fire-safety"];
const saved = process.env.MCP_PROFILE;
for (const profile of profiles) {
  process.env.MCP_PROFILE = profile;
  const names = registerRevitTools().map(({ name }) => name);
  assert.ok(names.includes("pick_points"), `profile ${profile} must include pick_points`);
  assert.ok(names.includes("pick_elements"), `profile ${profile} must include pick_elements`);
}
if (saved === undefined) delete process.env.MCP_PROFILE;
else process.env.MCP_PROFILE = saved;

console.log("pick tools MCP contract: PASS");
