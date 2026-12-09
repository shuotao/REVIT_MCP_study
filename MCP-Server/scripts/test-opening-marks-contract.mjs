import assert from "node:assert/strict";
import { openingTypeTools } from "../build/tools/opening-type-tools.js";
import { withAnnotations } from "../build/tools/annotations.js";
import { commandTimeoutMs } from "../build/tools/revit-tools.js";

const tool = openingTypeTools.find(({ name }) => name === "renumber_opening_type_marks");
assert.ok(tool, "renumber_opening_type_marks must be registered next to create_opening_types");

// User choices 2026-12-06: D / W, keyword decides DW; width then height; Type Mark only, used types only.
const p = tool.inputSchema.properties;
assert.deepEqual(tool.inputSchema.required ?? [], [], "every argument has a default");
assert.deepEqual(p.categories?.items?.enum, ["door", "window"]);
// "DW" added 2026-12-07 (families named DW2 / DW6); matched only when no ASCII letter touches it.
assert.deepEqual(p.dwKeywords?.default, ["門連窗", "DW"]);
assert.match(p.dwKeywords?.description ?? "", /英文字母/, "must say ASCII keywords need non-letter neighbours");
assert.match(tool.description, /預設「門連窗」與「DW」/, "tool description must state both default keywords");
assert.equal(p.doorPrefix?.default, "D");
assert.equal(p.windowPrefix?.default, "W");
assert.equal(p.doorWindowPrefix?.default, "DW");
assert.equal(p.startNumber?.default, 1);
assert.equal(p.startNumber?.minimum, 1);
assert.equal(p.dryRun?.default, true, "preview first: a wrong renumber touches every tag in the set");
assert.match(tool.description, /類型標記/, "must say only the Type Mark is written");
assert.match(tool.description, /寬度由小到大/, "must state the sort order");
assert.match(tool.description, /沒有實體|未使用/, "must say unused types are not numbered");

const annotated = withAnnotations(tool);
assert.equal(annotated.annotations?.readOnlyHint, false, "writes Type Marks");
assert.equal(annotated.annotations?.destructiveHint, false, "overwrites a parameter, deletes nothing");
// Counts every door and window instance in the model: more than the 30 s default on a big project.
assert.equal(commandTimeoutMs(tool.name), 120000, "timeout");

console.log("opening type marks MCP contract: PASS");
