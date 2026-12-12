import assert from "node:assert/strict";
import { textNoteTools } from "../build/tools/text-note-tools.js";
import { withAnnotations } from "../build/tools/annotations.js";
import { commandTimeoutMs } from "../build/tools/revit-tools.js";

const tool = textNoteTools.find(({ name }) => name === "batch_replace_text");
assert.ok(tool, "batch_replace_text must be registered next to move_text_notes_in_views");

const props = tool.inputSchema.properties;

assert.deepEqual(tool.inputSchema.required, ["find", "replace"], "find and replace are the whole request");
assert.equal(props.find.type, "string");
assert.equal(props.replace.type, "string");

// Targets the user chose on 2026-12-04: TextNote text and Room name / number.
assert.equal(props.targets?.type, "array");
assert.deepEqual(props.targets?.items?.enum, ["textNote", "roomName", "roomNumber"]);

assert.equal(props.wholeMatch?.type, "boolean");
assert.equal(props.wholeMatch?.default, false, "substring by default");
assert.equal(props.matchCase?.default, false);

assert.equal(props.dryRun?.type, "boolean");
assert.equal(props.dryRun?.default, true, "list every change before writing anything");

assert.equal(props.viewIds?.type, "array", "TextNotes can be limited to views");
assert.equal(props.levelNames?.type, "array", "Rooms can be limited to levels");

assert.match(tool.description, /Room/, "must say Room names/numbers are covered");
assert.match(tool.description, /dryRun/);

const annotated = withAnnotations(tool);
assert.equal(annotated.annotations?.readOnlyHint, false, "rewrites text");
assert.equal(annotated.annotations?.destructiveHint, false, "nothing is deleted");

// A whole project can hold thousands of TextNotes and Rooms.
assert.equal(commandTimeoutMs("batch_replace_text"), 120000);

console.log("batch replace text MCP contract: PASS");
