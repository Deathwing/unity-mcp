// Run from the package root. The Editor only ever receives a newly staged project.
import { execFileSync } from "node:child_process";
import { createHash, randomBytes } from "node:crypto";
import { copyFile, mkdir, readFile, realpath, writeFile } from "node:fs/promises";
import { join, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import assert from "node:assert/strict";
import { verify } from "./verify.mjs";

const root = fileURLToPath(new URL("../../../", import.meta.url));
const [editor, output, option, ...extra] = process.argv.slice(2);
assert(process.platform === "win32" && editor && output && !extra.length && (!option || option === "--linux"),
    "Usage on Windows: node --import tsx showcase/QA/SourceReview/run.mjs <Unity.exe> <new directory> [--linux]");
const unity = await realpath(editor);
const where = resolve(output);
const sha = bytes => createHash("sha256").update(bytes).digest("hex");
const stage = join(root, "showcase/QA/macOS/stage.mjs");
const inventory = execFileSync(process.execPath, [stage, "stage", root, where], { windowsHide: true, encoding: "utf8" }).trim();
assert.match(inventory, /^[0-9a-f]{64}$/);
const project = await realpath(join(where, "showcase"));
const helper = join(root, "showcase/QA/SourceReview/FerryMappingReview.cs");
await copyFile(helper, join(project, "Assets/Editor/FerryMappingReview.cs"));
const folder = join(project, "Library/MappingReview");
await mkdir(folder, { recursive: true });
const nonce = randomBytes(24).toString("hex");
await writeFile(join(folder, "nonce"), nonce, { flag: "wx" });
const source = join(project, "Assets/Ferry/FerryGame.cs");
const original = await readFile(source);
const json = async file => JSON.parse(await readFile(file, "utf8"));
function editorRun(lane) {
    const target = lane === "linux" ? ["Linux64", "-standaloneBuildSubtarget", "Server"] : ["Win64"];
    const method = lane === "capture" ? "Capture" : "Build";
    const log = join(where, lane + ".log");
    console.log("Editor", lane, log);
    execFileSync(unity, ["-batchmode", "-nographics", "-buildTarget", ...target, "-projectPath", project,
        "-logFile", log, "-executeMethod", "FerryMappingReview." + method, ...(method === "Capture" ? [] : ["-quit"])], {
        windowsHide: true, stdio: "ignore",
        env: { ...process.env, UNITY_MCP_DISABLE: "1", FERRY_REVIEW_PROJECT: project,
            FERRY_REVIEW_NONCE: nonce, FERRY_REVIEW_LANE: lane }
    });
}
editorRun("capture");
const review = await json(join(folder, "review.json"));
assert.match(review.reviewId, /^[0-9a-f]{32}$/);
assert.equal(sha(original), review.before);
assert.equal(review.before, review.reverted);
assert.notEqual(review.before, review.accepted);
assert.deepEqual(await readFile(source), original);
const receipt = { inventory, helper: sha(await readFile(helper)), review, builds: {} };
let current = original;
const lanes = ["before", "accepted", ...(option ? ["linux"] : []), "reverted"];
for (const lane of lanes) {
    const name = lane === "linux" ? "accepted" : lane;
    const bytes = await readFile(join(folder, name + ".txt"));
    assert.equal(sha(bytes), review[name]);
    assert.deepEqual(await readFile(source), current);
    if (!current.equals(bytes)) await writeFile(source, bytes);
    current = bytes;
    editorRun(lane);
    const [digest, define, guid] = (await readFile(join(folder, lane + ".build"), "utf8")).trim().split(/\r?\n/);
    assert.equal(digest, review[name]);
    assert.equal(define, "ASTERION_BROKEN_SAVE");
    assert.match(guid, /^[0-9a-f]{32}$/i);
    const executable = "Builds/Review/" + lane + (lane === "linux" ? "/LastFerry" : "/LastFerry.exe");
    receipt.builds[lane] = { digest, define, guid, executable, sha256: sha(await readFile(join(project, executable))) };
}
assert.deepEqual(await readFile(source), original);
await writeFile(join(where,"builds.json"), JSON.stringify(receipt, null, 2), { flag: "wx" });
console.log("Studio review and verified builds", review.reviewId);
const result = await verify({ root, where, project, receipt });
console.log("Windows comparison", result.status, join(where, "windows.json"));
