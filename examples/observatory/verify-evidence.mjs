import assert from "node:assert/strict";
import { resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { diagnoseMissionTrace } from "../../src/mission-trace.ts";

const project = process.argv[2] ? resolve(process.argv[2]) : fileURLToPath(new URL(".", import.meta.url));
const evidence = "Library/UnityMCP/ObservatoryEvidence/";
const result = await diagnoseMissionTrace(project, evidence + "expected.json", evidence + "missing-lens.json");
assert.equal(result.outcome, "diverged");
assert.equal(result.firstDivergence?.tick, 2);
assert.equal(result.firstDivergence?.name, "serialized");
assert.deepEqual(result.firstDivergence?.fields, [{ field: "lensCustodian", left: "mount", right: null }]);
assert.equal(result.firstDivergence?.rightEvidence.writes[0].recordedWrite.name, "WriteLogbook");
console.log(JSON.stringify(result, null, 2));
