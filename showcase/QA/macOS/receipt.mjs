import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { createHash } from "node:crypto";
import { readFile, realpath, writeFile } from "node:fs/promises";
import { arch, totalmem } from "node:os";
import { basename, dirname, join, relative, resolve } from "node:path";
import { pathToFileURL } from "node:url";

const hash = /^[a-f0-9]{64}$/;
const json = async file => JSON.parse(await readFile(file, "utf8"));
const stages = ["source", "dependencies", "import", "editmode", "development", "reproduction", "manifest", "trials", "invariant", "compare", "crew", "complete"];
const won = "recovered_battery_and_won";
function route(result) {
    assert.equal(result.verdict, "pass");
    assert.equal(result.outcome, won);
    for (const id of ["remove_crane", "walk_dock", "install_beacon", "signal_ferry"]) assert(result.path.actions.includes(id));
}
export function checkReport(mode, report, pins) {
    assert(hash.test(pins.Mac.sha256) && hash.test(pins.Mac.archiveSha256));
    assert(hash.test(pins.MacReproduction.sha256) && hash.test(pins.MacReproduction.archiveSha256));
    assert.notEqual(pins.Mac.archiveSha256, pins.MacReproduction.archiveSha256);
    assert(Number.isSafeInteger(report.elapsedMs) && report.elapsedMs >= 0);
    if (mode === "crew") {
        assert.equal(report.format, "last-ferry-crew-v1");
        assert.equal(report.platform, "darwin");
        assert.equal(report.build, "Mac");
        assert.equal(report.correctness, "passed");
        assert.equal(report.archiveSha256, pins.Mac.archiveSha256);
        assert.equal(report.executableSha256, pins.Mac.sha256);
        assert.deepEqual(report.capacity, {requested: 2, authenticatedPlayerProcesses: 2});
        assert.equal(report.cleanup.length, 2);
        assert(report.cleanup.every(p => p.stopped === true));
        assert.equal(report.snapshots.at(-1).phase, "ferry home");
        assert(report.impairment.committedDuringDisconnect && report.impairment.repeatedRequests > 0);
        return "Two authenticated seats; handoff committed during disconnect; ferry home.";
    }
    assert.equal(report.format, "last-ferry-solo-v1");
    assert.equal(report.mode, mode);
    assert.equal(report.verdict, "pass");
    for (const name of mode === "compare" ? ["Mac", "MacReproduction"] : ["Mac"]) {
        assert.equal(report.builds[name].archiveSha256, pins[name].archiveSha256);
        assert.equal(report.builds[name].executableSha256, pins[name].sha256);
    }
    const processCount = { trials: 3, invariant: 2, compare: 5 }[mode];
    assert.equal(report.processes.length, processCount);
    assert(report.processes.every(p => p.stopped === true));
    if (mode === "trials") {
        assert.equal(report.requested, 3);
        assert.equal(report.reported, 3);
        assert.deepEqual(report.rows.map(r => [r.seed, r.policy]), [[1,"fast"],[2,"cautious"],[3,"exploratory"]]);
        const routes = report.rows.map(r => {
            assert(r.verdict === "pass" && r.success === true && r.outcome === "won");
            const crossings = r.actions.filter(a => a === "walk_cliff" || a === "walk_dock");
            assert.equal(crossings.length, 1);
            return crossings[0];
        });
        assert.deepEqual(routes.slice(0, 2), ["walk_cliff", "walk_dock"]);
        return "Fast, cautious, exploratory: " + routes.join(", ");
    }
    if (mode === "invariant") {
        route(report.continuation);
        return "Recovered the cell at the crane and won via the dock.";
    }
    assert.equal(mode, "compare");
    assert.equal(report.first.verdict, "fail");
    assert.equal(report.first.continuation.outcome, "missing_battery_restore_rejected");
    assert.equal(report.second.verdict, "pass");
    route(report.second.continuation);
    route(report.reproduced);
    assert.equal(report.firstDivergence.name, "serialized");
    assert.deepEqual(report.firstDivergence.fields, [{field:"battery",left:"crane",right:null}]);
    assert(hash.test(report.original.sha256) && hash.test(report.repairedCopy.sha256));
    assert.notEqual(report.original.sha256, report.repairedCopy.sha256);
    return "Missing battery owner reproduced; fixed encoding and separate repaired save both resumed.";
}

async function loadReport(work, mode) {
    const lines = (await readFile(join(work, "logs", mode + ".jsonl"), "utf8")).trim().split(/\r?\n/);
    const root = await realpath(join(work, "unity-mcp/showcase/Library/UnityMCP/Journeys"));
    const file = await realpath(JSON.parse(lines.at(-1)).reportPath);
    const parts = relative(root, file).split("/");
    assert(parts.length === 2 && /^run-[a-zA-Z0-9_-]+$/.test(parts[0]) && parts[1] === (mode === "crew" ? "crew" : "solo") + "-report.json");
    const report = await json(file);
    if (mode === "compare") {
        for (const item of [report.original, report.repairedCopy]) {
            assert(/^[a-zA-Z0-9_-]+\.json$/.test(item.relativePath));
            const evidence = join(dirname(file), item.relativePath);
            assert.equal(await realpath(evidence), evidence);
            assert.equal(createHash("sha256").update(await readFile(evidence)).digest("hex"), item.sha256);
        }
    }
    return report;
}

async function collect(work, stage, rc) {
    assert(stages.includes(stage) && Number.isInteger(rc));
    work = await realpath(work);
    const sys = (command, args) => execFileSync(command, args, {encoding:"utf8"}).trim();
    const model = sys("/usr/sbin/sysctl", ["-n","hw.model"]);
    const os = sys("/usr/bin/sw_vers", ["-productVersion"]);
    assert(/^[A-Za-z0-9,-]{1,48}$/.test(model) && /^\d+(?:\.\d+){0,3}$/.test(os));
    const run = {schemaVersion:1,id:"Last Ferry native Mac QA",platform:"macOS",
        device:{model,os:"macOS " + os,cpu:arch(),memoryMB:Math.round(totalmem()/1048576)},build:{name:"Last Ferry Development"},steps:[]};
    let pins;
    const logs = join(work,"logs");
    const text = async name => (await readFile(join(logs,name),"utf8")).trim();
    const repo = join(work,"unity-mcp");
    for (const name of stages.slice(0,-1)) {
        const step = {name,status:"passed"};
        run.steps.push(step);
        try {
            assert(!(name === stage && rc !== 0));
            if (name === "source") {
                const fingerprint = await text("source");
                assert(hash.test(fingerprint));
                run.build.fingerprint = "Source SHA-256 " + fingerprint;
                const date = await text("started");
                run.startedAt = new Date(date).toISOString();
                for (const [field,file] of [["server","package.json"],["plugin","unity-plugin/package.json"]]) {
                    const version = (await json(join(repo,file))).version;
                    assert(/^\d+\.\d+\.\d+(?:[-+][\w.-]+)?$/.test(version));
                    run.build[field] = version;
                }
            } else if (name === "import") {
                const match = /Initialize engine version: (6000\.\d+\.\d+[a-z]\d+) \(/.exec(await text("import.log"));
                assert(match);
                run.build.unity = match[1];
            } else if (name === "editmode") {
                const tests = Number(await text("tests"));
                const rows = (await text("fixtures")).split("\n");
                assert(Number.isSafeInteger(tests) && tests > 0 && rows.length === 4);
                const expected = ["ExpeditionTests", "Asterion.Tests.FerryTests", "Asterion.Tests.FerryGenerationTests", "Asterion.Tests.FerryFlowTests"];
                rows.forEach((row,i) => {const [fixture,count] = row.split(" "); assert(fixture === expected[i] && /^[1-9]\d*$/.test(count));});
                step.reason = tests + " passed; verified all four required fixture classes.";
            } else if (name === "manifest") {
                pins = (await json(join(repo,"showcase/ProjectSettings/UnityMCPPlaytestLab.json"))).builds;
                for (const build of [pins.Mac,pins.MacReproduction]) assert(hash.test(build.sha256) && hash.test(build.archiveSha256));
                assert.notEqual(pins.Mac.archiveSha256,pins.MacReproduction.archiveSha256);
                run.build.sha256 = pins.Mac.archiveSha256;
                step.reason = "Development archive " + pins.Mac.archiveSha256 + "; reproduction archive " + pins.MacReproduction.archiveSha256;
            } else if (["trials","invariant","compare","crew"].includes(name)) {
                const report = await loadReport(work,name);
                step.reason = checkReport(name,report,pins);
                step.durationMs = report.elapsedMs;
            }
        } catch {
            step.status = "failed";
            step.reason = "Stage failed or required evidence could not be verified.";
            break;
        }
    }
    await writeFile(join(work,"run.json"), JSON.stringify(run,null,2)+"\n",{flag:"wx",mode:0o600});
    return rc === 0 && stage === "complete" && run.steps.every(s => s.status === "passed");
}
if (process.argv[1] && pathToFileURL(resolve(process.argv[1])).href === import.meta.url) {
    if (!await collect(process.argv[2],process.argv[3],Number(process.argv[4]))) process.exitCode = 1;
}
