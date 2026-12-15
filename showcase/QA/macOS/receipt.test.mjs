import assert from "node:assert/strict";
import test from "node:test";
import { checkReport } from "./receipt.mjs";

const pin = (a,b) => ({archiveSha256:a.repeat(64),sha256:b.repeat(64)});
const pins = {Mac:pin("a","b"),MacReproduction:pin("c","d")};
const builds = Object.fromEntries(Object.entries(pins).map(([k,p]) => [k,{archiveSha256:p.archiveSha256,executableSha256:p.sha256}]));
const resumed = {verdict:"pass",outcome:"recovered_battery_and_won",path:{actions:["remove_crane","walk_dock","install_beacon","signal_ferry"]}};
function solo(mode,count,fields) {
    return {format:"last-ferry-solo-v1",mode,verdict:"pass",elapsedMs:15,builds,processes:Array.from({length:count},()=>({stopped:true})),...fields};
}
test("the reported verdict requires observed routes and the configured archive",()=>{
    const report = solo("trials",3,{requested:3,reported:3,rows:["fast","cautious","exploratory"].map((policy,i)=>({
        seed:i+1, policy, verdict:"pass", success:true, outcome:"won",actions:[i===1?"walk_dock":"walk_cliff"]
    }))});
    assert.match(checkReport("trials",report,pins),/walk_dock/);
    report.rows[0].actions=["walk_dock"];
    assert.throws(()=>checkReport("trials",report,pins));
    const fixed=solo("invariant",2,{continuation:resumed});
    assert.match(checkReport("invariant",fixed,pins),/crane/);
    assert.throws(()=>checkReport("invariant",fixed,{...pins,Mac:pin("e","f")}));
});
test("compare requires both lanes, the observed serializer fault, and an independent repaired save",()=>{
    const report=solo("compare",5,{first:{verdict:"fail",continuation:{outcome:"missing_battery_restore_rejected"}},
        second:{verdict:"pass",continuation:resumed},reproduced:resumed,firstDivergence:{name:"serialized",fields:[{field:"battery",left:"crane",right:null}]},
        original:{sha256:"e".repeat(64)},repairedCopy:{sha256:"f".repeat(64)}});
    assert.match(checkReport("compare",report,pins),/reproduced/);
    report.repairedCopy.sha256=report.original.sha256;
    assert.throws(()=>checkReport("compare",report,pins));
});
test("crew requires Mac evidence, a recovered duplicate and both owned players stopped",()=>{
    const report={format:"last-ferry-crew-v1",platform:"darwin",build:"Mac",correctness:"passed",...builds.Mac,elapsedMs:100,
        capacity:{requested:2,authenticatedPlayerProcesses:2},cleanup:[{stopped:true},{stopped:true}],snapshots:[{phase:"ferry home"}],
        impairment:{committedDuringDisconnect:true,repeatedRequests:2}};
    assert.match(checkReport("crew",report,pins),/Two authenticated seats/);
    report.platform="win32";
    assert.throws(()=>checkReport("crew",report,pins));
    report.platform="darwin";report.cleanup[0].stopped=false;
    assert.throws(()=>checkReport("crew",report,pins));
});
