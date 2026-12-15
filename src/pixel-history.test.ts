import "./test-temp.js";
import test from "node:test";
import assert from "node:assert/strict";
import { describeHistory, pixelHistory } from "./pixel-history.js";

test("pixel history correlates exact marker and shader pairs and cannot disambiguate shared pairs", () => {
	const same = { marker:"HUD", shader:"UI", material:"Gold", renderer:"Panel" };
	const frame = { api:"D3D11", version:"test", total:2, final:[0,0,0,1],
		events:[{ event:10, markers:["HUD"], shader:"UI", passed:false, rejectedBy:["depthTestFailed"] }] };
	const result = describeHistory([frame,{...frame,final:[1,0,0,1]}],{capture:"one.rdc",
		candidates:[same,{...same,renderer:"Other"},{...same,marker:"Other"}]}, ["first","second"]);
	assert.equal(result.frames[0].events![0].correlation,"ambiguous");
	assert.equal(result.frames[0].nextOffset,1);
	assert.equal(result.comparison?.changed,true);
	assert.equal(describeHistory([frame],{ capture:"one.rdc",candidates:[{...same,marker:"Wrong"}] },["first"])
		.frames[0].events![0].correlation,"unknown");
});
test("pixel replay rejects invalid coordinates and tool-provided executables", async () => {
	for (const bad of [{ pixel:[2,0,2,2],target:"x" },{ target:"a" },{ executable:"test" },{ compare:{capture:"two.rdc",target:"y"} }]) {
		const r = await pixelHistory({ capture:"one.rdc",...bad },process.cwd());
		assert.equal(r.success,false);
	}
});
