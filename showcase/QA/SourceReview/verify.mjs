import assert from "node:assert/strict";
import { execFile } from "node:child_process";
import { createHash } from "node:crypto";
import { readFile, realpath, rename, writeFile } from "node:fs/promises";
import { basename, dirname, join, relative, resolve, sep } from "node:path";
import { promisify } from "node:util";
import { resolveLabBuild } from "../../../src/playtest-lab-player.ts";

const execute = promisify(execFile);
const sha = bytes => createHash("sha256").update(bytes).digest("hex");
const json = async file => JSON.parse(await readFile(file, "utf8"));
const lanes = ["before", "accepted", "reverted"];
const won = "recovered_battery_and_won";
const rejected = "missing_battery_restore_rejected";
const digest = /^[0-9a-f]{64}$/;
const roles = ["suspectCapture", "suspectResume", "referenceCapture", "referenceResume", "repairResume"];

async function campaign(root, project, suspect, builds) {
    const { stdout } = await execute(process.execPath, ["--import", "tsx", "scripts/ferry-solo.mts", "compare", project, suspect, "accepted"],
        { cwd: root, windowsHide: true, maxBuffer: 4 * 1024 * 1024 });
    const summary = JSON.parse(stdout.trim().split(/\r?\n/).at(-1));
    assert.equal(summary.verdict, "pass");
    const reportFile = await realpath(summary.reportPath);
    const journeys = await realpath(join(project, "Library/UnityMCP/Journeys"));
    const parts = relative(journeys, reportFile).split(sep);
    assert(parts.length === 2 && /^run-[a-zA-Z0-9_-]+$/.test(parts[0]) && parts[1] === "solo-report.json");
    const folder = dirname(reportFile);
    const report = await json(reportFile);
    assert(report.format === "last-ferry-solo-v1" && report.mode === "compare" && report.verdict === "pass" && report.outcome === won);
    assert.deepEqual(Object.keys(report.builds).sort(), [suspect,"accepted"].sort());
    for (const name of [suspect, "accepted"]) {
        assert.equal(report.builds[name].executableSha256, builds[name].sha256);
        assert.equal(report.builds[name].archiveSha256, builds[name].archiveSha256);
        assert.equal(report.builds[name].executable.split(sep).join("/"), builds[name].executable);
    }
    assert.deepEqual(report.processes.map(p => p.role), roles);
    assert(report.processes.every(p => p.seed === 14 && p.stopped === true && Number.isSafeInteger(p.pid) && p.pid > 0 && p.processStartedAt));
    assert.equal(report.first.verdict, "fail");
    assert.equal(report.first.continuation.outcome, rejected);
    assert.match(report.first.continuation.error, /missing fact battery/i);
    assert.equal(report.second.verdict, "pass");
    assert.equal(report.firstDivergence.name, "serialized");
    assert.deepEqual(report.firstDivergence.fields, [{field:"battery",left:"crane",right:null}]);
    async function bytes(name, expected) {
        const path = join(folder, name);
        assert.equal(await realpath(path), path);
        const raw = await readFile(path);
        const actual = sha(raw);
        assert.equal(actual, expected);
        return { sha256: actual, data: JSON.parse(raw.toString("utf8")) };
    }
    assert.equal(report.first.record.sha256, report.original.sha256);
    const bad = await bytes("suspect-original-save.json", report.original.sha256);
    const good = await bytes("reference-original-save.json", report.second.record.sha256);
    const repair = await bytes("repaired-copy.json", report.repairedCopy.sha256);
    assert(!bad.data.values.some(t => t.key === "battery"));
    assert.deepEqual(good.data.values.filter(t => t.key === "battery"), [{key:"battery",value:"crane"}]);
    const normalized = save => ({...save, values:[...save.values].sort((a,b) => a.key.localeCompare(b.key))});
    assert.deepEqual(normalized(repair.data), normalized(good.data));
    assert.deepEqual(normalized({...good.data,values:good.data.values.filter(t=>t.key!=="battery")}),normalized(bad.data));
    const final = {};
    for (const [prefix, outcome] of [["referenceResume",report.second.continuation],["repairResume",report.reproduced]]) {
        assert(outcome.verdict === "pass" && outcome.outcome === won);
        const name = prefix + "-mission.json";
        assert.equal(outcome.path.relativeReplayPath, name);
        const path = join(folder, name);
        assert.equal(await realpath(path), path);
        const replay = await json(path);
        assert(replay.outcome === "won" && replay.seed === 14);
        assert.deepEqual(normalized(replay.frames[0].save), normalized(good.data));
        assert.deepEqual(replay.actions, ["remove_crane","walk_dock","install_beacon","signal_ferry"]);
        const end = replay.frames.at(-1).save;
        assert(end.values.some(t => t.key === "ferry" && t.value === "home"));
        assert(end.values.some(t => t.key === "battery" && t.value === "beacon"));
        final[prefix] = { outcome:won, ferry:"home", battery:"beacon", tick:end.tick, sequence:end.sequence };
    }
    return { run:basename(folder), seed:14, rejected, failingSaveSha256:bad.sha256, acceptedSaveSha256:good.sha256,
        repairedSaveSha256:repair.sha256, divergentField:"battery", final, stoppedPlayers:roles.length };
}

export async function verify({ root, where, project, receipt }) {
    assert.equal(process.platform, "win32");
    root = await realpath(root);
    where = await realpath(where);
    assert.equal(await realpath(project), join(where,"showcase"));
    project = join(where,"showcase");
    assert.notEqual(project, resolve(root,"showcase"));
    assert.deepEqual(await json(join(where,"builds.json")), receipt);
    assert.match(receipt.review.reviewId, /^[0-9a-f]{32}$/);
    assert.match(receipt.inventory, digest);
    assert.match(receipt.helper, digest);
    assert.equal(receipt.review.before, receipt.review.reverted);
    assert.notEqual(receipt.review.before, receipt.review.accepted);
    const owned = join(project,"Library/MappingReview");
    assert.match(await readFile(join(owned,"nonce"),"utf8"), /^[0-9a-f]{48}$/);
    const result = { format:"last-ferry-source-review-windows-v1", id:receipt.review.reviewId, platform:"Windows",
        sourceInventorySha256:receipt.inventory, helperSha256:receipt.helper, seed:14, lanes:{}, comparisons:{} };
    let stage = "verify_build_receipts";
    try {
        const builds = {};
        for (const name of lanes) {
            const lane = receipt.builds[name];
            const executable = "Builds/Review/" + name + "/LastFerry.exe";
            assert.equal(lane.executable, executable);
            assert.match(lane.digest, digest);
            assert.equal(lane.digest,receipt.review[name]);
            assert.equal(lane.define,"ASTERION_BROKEN_SAVE");
            assert.match(lane.guid,/^[0-9a-f]{32}$/i);
            const stamp = (await readFile(join(owned,name+".build"),"utf8")).trim().split(/\r?\n/);
            assert.deepEqual(stamp,[lane.digest,lane.define,lane.guid]);
            const path = join(project,executable);
            assert.equal(await realpath(path),path);
            const sha256 = sha(await readFile(path));
            assert.equal(sha256,lane.sha256);
            builds[name] = { executable, sha256 };
            result.lanes[name] = { sourceSha256:lane.digest, executableSha256:sha256, buildGuid:lane.guid };
        }
        stage = "pin_three_archives";
        const config = {allowLaunch:true,profileAware:true,builds};
        const manifest = join(project,"ProjectSettings/UnityMCPPlaytestLab.json");
        // This is a private, newly staged project. Reserve a new manifest before resolving any lane.
        await writeFile(manifest, JSON.stringify(config), {flag:"wx",mode:0o600});
        try {
            for (const name of lanes) {
                const build = await resolveLabBuild(project,name,new AbortController().signal);
                assert.match(build.archiveSha256,digest);
                builds[name].archiveSha256 = build.archiveSha256;
                result.lanes[name].archiveSha256 = build.archiveSha256;
            }
            assert.notEqual(builds.before.archiveSha256,builds.accepted.archiveSha256);
            assert.notEqual(builds.reverted.archiveSha256,builds.accepted.archiveSha256);
            const temporary = manifest + ".pinned";
            await writeFile(temporary,JSON.stringify(config,null,2),{flag:"wx",mode:0o600});
            await rename(temporary,manifest);
        } catch (error) {
            await writeFile(manifest, JSON.stringify({allowLaunch:false, builds:{}}));
            throw error;
        }
        for (const name of lanes) await resolveLabBuild(project,name,new AbortController().signal);
        for (const name of ["before","reverted"]) {
            stage = name + "_versus_accepted";
            result.comparisons[name] = await campaign(root,project,name,builds);
        }
        stage = "compare_raw_saves";
        const {before,reverted} = result.comparisons;
        assert.notEqual(before.run,reverted.run);
        for (const key of ["failingSaveSha256","acceptedSaveSha256","repairedSaveSha256"])
            assert.equal(before[key],reverted[key]);
        assert.notEqual(before.failingSaveSha256,before.acceptedSaveSha256);
        result.status = "passed";
    } catch (error) {
        result.status = "failed";
        result.failedStage = stage;
        throw error;
    } finally {
        await writeFile(join(where,"windows.json"),JSON.stringify(result,null,2)+"\n",{flag:"wx",mode:0o600});
    }
    return result;
}
