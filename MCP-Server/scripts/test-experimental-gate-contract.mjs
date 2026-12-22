// Contract test for the experimental-tool gate in build/tools/index.ts.
//
// EXPERIMENTAL_MODULES is module-private (and may legitimately be empty), so this test does not
// touch production code: it copies the BUILT index.js to a sibling temp file, prepends one fake
// experimental module to the EXPERIMENTAL_MODULES literal, and exercises the copy. The copy is
// deleted afterwards. Run after `npm run build`.
import assert from "node:assert/strict";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";

const here = path.dirname(fileURLToPath(import.meta.url));
const toolsDir = path.resolve(here, "../build/tools");
const src = fs.readFileSync(path.join(toolsDir, "index.js"), "utf8");

const marker = "const EXPERIMENTAL_MODULES = [";
assert.equal(src.split(marker).length, 2, "compiled index.js must declare EXPERIMENTAL_MODULES exactly once");

const FAKE = "zz_fake_experimental_probe";
const fakeTool =
  `{ name: "${FAKE}", description: "probe tool", inputSchema: { type: "object", properties: {} } }`;
const patched = src.replace(marker, `${marker}\n    [${fakeTool}],`);

const tmp = path.join(toolsDir, `index.expgate-test-${process.pid}.js`);
fs.writeFileSync(tmp, patched);

const FLAG = "revit-mcp/experimental";
const savedEnv = process.env.REVIT_MCP_EXPERIMENTAL;
const savedErr = console.error;
console.error = () => {}; // registry logs its summary to stderr
try {
  const m = await import(pathToFileURL(tmp).href);

  // --- default: gate closed ---
  delete process.env.REVIT_MCP_EXPERIMENTAL;
  const stable = m.registerRevitTools();
  const all = m.registerAllRevitTools();
  assert.ok(!stable.some((t) => t.name === FAKE), "default registry must not list the experimental tool");
  assert.ok(!stable.some((t) => t._meta?.[FLAG] === true), "default registry must hold no flagged tool");
  assert.equal(m.isExperimentalToolBlocked(FAKE), true, "experimental tool must be blocked by default");
  assert.equal(m.isExperimentalToolBlocked("get_active_view"), false, "stable tools are never blocked");
  assert.equal(m.isExperimentalToolBlocked("no_such_tool"), false, "unknown names are not 'experimental-blocked'");
  // case variants must not slip past the gate (Revit dispatches CommandName.ToLower())
  assert.equal(m.isExperimentalToolBlocked(FAKE.toUpperCase()), true, "upper-case experimental name must still be blocked");
  // allowlist: only exact names from the active tools/list are callable (computed once, default env here)
  assert.equal(m.isToolCallable("get_active_view"), true, "listed stable tool is callable");
  assert.equal(m.isToolCallable("GET_ACTIVE_VIEW"), false, "case variant of a listed tool is not callable");
  assert.equal(m.isToolCallable(FAKE), false, "unlisted experimental tool is not callable");
  assert.equal(m.isToolCallable("no_such_tool"), false, "unknown name is not callable");

  // --- full universe: always includes it, marked and prefixed ---
  const probe = all.find((t) => t.name === FAKE);
  assert.ok(probe, "registerAllRevitTools() must include the experimental tool regardless of env");
  assert.equal(probe._meta?.[FLAG], true, "experimental tool must carry _meta flag");
  assert.ok(probe.description.startsWith(m.EXPERIMENTAL_DESCRIPTION_PREFIX), "description must start with the fixed prefix");
  assert.ok(probe.description.endsWith("probe tool"), "original description must be preserved after the prefix");
  assert.ok(probe.title.startsWith("[實驗性] "), "experimental title is prefixed, derived from the original description");
  assert.ok(m.experimentalToolNames().has(FAKE));
  assert.equal(all.length, stable.length + m.experimentalToolNames().size, "all = stable + experimental, disjoint");
  assert.equal(probe.annotations?.readOnlyHint !== undefined, true, "annotations still injected for experimental tools");

  // --- opt-in: env=1 lists it and stops blocking ---
  process.env.REVIT_MCP_EXPERIMENTAL = "1";
  assert.equal(m.isExperimentalEnabled(), true);
  assert.equal(m.isExperimentalToolBlocked(FAKE), false, "env=1 must unblock");
  const optIn = m.registerRevitTools();
  assert.ok(optIn.some((t) => t.name === FAKE), "env=1 default registry must include the experimental tool");

  // --- only the exact value "1" opts in ---
  for (const v of ["0", "true", "", "yes"]) {
    process.env.REVIT_MCP_EXPERIMENTAL = v;
    assert.equal(m.isExperimentalToolBlocked(FAKE), true, `value ${JSON.stringify(v)} must not opt in`);
  }

  // --- prefix is idempotent (no double prefix) ---
  delete process.env.REVIT_MCP_EXPERIMENTAL;
  const again = m.registerAllRevitTools().find((t) => t.name === FAKE);
  assert.equal(again.description.split(m.EXPERIMENTAL_DESCRIPTION_PREFIX).length, 2, "prefix applied exactly once");
} finally {
  console.error = savedErr;
  if (savedEnv === undefined) delete process.env.REVIT_MCP_EXPERIMENTAL;
  else process.env.REVIT_MCP_EXPERIMENTAL = savedEnv;
  fs.rmSync(tmp, { force: true });
}

console.log("experimental gate contract: OK");
