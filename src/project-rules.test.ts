import "./test-temp.js";
import test from "node:test";
import assert from "node:assert/strict";
import * as fs from "node:fs/promises";
import * as path from "node:path";
import { tmpdir } from "node:os";
import { runProjectMemory } from "./project-memory.js";
import { ratio } from "./project-rules.js";

test("portable Studio standards bind reviewed alternatives to the rule version, source and prefab evidence", async t => {
	const base = await fs.mkdtemp(path.join(tmpdir(), "mcp-rules-"));
	t.after(() => fs.rm(base, { recursive:true, force:true }));
	const a = path.join(base,"a"), b = path.join(base,"b");
	await fs.mkdir(path.join(a,"Assets/UI"), {recursive:true});
	await fs.writeFile(path.join(a,"Assets/Policy.txt"), "High contrast menus");
	const entry = await runProjectMemory({ action:"record", kind:"decision", title:"Readable menu", text:"Use contrasting labels",
		sources:["Assets/Policy.txt"] }, a);
	const decision = (entry.record as any).id;
	let root = a;
	const row = { path:"Assets/UI/Menu.prefab", guid:"a".repeat(32), objectPath:"Menu/Title[0]", dependencyHash:"first",
		foreground:"#777777", background:"#ffffff" };
	const call = async (standard: unknown) => runProjectMemory({action:"standard",standard},root,undefined,undefined,
		async () => ({offset:0,scanned:1,total:1,items:[row],skipped:0}));
	const spec = { folder:"Assets/UI", minimum:4.5, decision };
	const human = { confirm:true, approvedBy:"Fixture reviewer" };
	const {expected} = await call({op:"propose", ...spec});
	assert.equal((await call({op:"adopt", ...spec,expected})).success,false);
	assert.equal((await call({op:"adopt", ...spec,minimum:7,expected,...human})).success,false);
	assert.equal((await call({op:"adopt", ...spec,expected,...human})).version,1);
	assert.equal((await call({op:"adopt", ...spec,expected,...human})).success,false);
	const alternatives = [{ name:"Black",foreground:"#000000" },{ name:"Grey",foreground:"#888888" }];
	const {review, failing,comparison} = await call({ op:"check", alternatives, save:true });
	assert.equal(failing,1);
	assert.deepEqual(comparison,[{name:"Black",remaining:0},{name:"Grey",remaining:1}]);
	assert.equal((await call({op:"approve",review,select:"Grey",...human})).success,false);
	const badPage = await runProjectMemory({action:"standard",standard:{op:"check"}},a,undefined,undefined,
		async () => ({offset:0,scanned:16,total:17,items:[row],skipped:0}));
	assert.equal(badPage.success,false);
	const sibling = { ...row, foreground:"#000000", objectPath:"Menu/Title[1]" };
	const shared = await runProjectMemory({action:"standard",standard:{op:"check",alternatives:[alternatives[0],{name:"Dark panel",background:"#000000"}]}},a,undefined,undefined,
		async () => ({offset:0,scanned:1,total:1,items:[row,sibling],skipped:0}));
	assert.deepEqual(shared.comparison,[{name:"Black",remaining:0},{name:"Dark panel",remaining:1}]);
	const race = await runProjectMemory({action:"standard",standard:{op:"approve",review,select:"Black",...human}},a,undefined,undefined,
		async () => {
			await fs.writeFile(path.join(a,"Assets/Policy.txt"),"Changed during scan");
			return {offset:0,scanned:1,total:1,items:[row],skipped:0};
		});
	assert.equal(race.success,false);
	await fs.writeFile(path.join(a,"Assets/Policy.txt"),"High contrast menus");
	assert.equal((await call({op:"approve",review,select:"Black",...human})).success,true);
	await fs.cp(path.join(a,"Assets"),path.join(b,"Assets"),{recursive:true});
	await fs.cp(path.join(a,"ProjectSettings"),path.join(b,"ProjectSettings"),{recursive:true});
	root = b;
	const reopen = () => call({op:"reopen",review});
	assert.equal(((await reopen()).approval as any).select,"Black");
	row.dependencyHash = "changed";
	assert.equal((await reopen()).approval,null);
	row.dependencyHash = "first";
	await fs.writeFile(path.join(b,"Assets/Policy.txt"),"Changed");
	assert.equal((await reopen()).sourceStatus,"stale");
	assert.equal((await reopen()).approval,null);
	root = a;
	const revision = { ...spec, minimum:7, exceptions:[{ guid:row.guid, objectPath:row.objectPath, dependencyHash:"first", reason:"Logo" }] };
	const proposal = await call({op:"propose",...revision});
	assert.equal((await call({op:"adopt",...revision,expected:proposal.expected,...human})).version,2);
	assert.equal((await reopen()).approval,null);
	assert.equal((await call({op:"check"})).exceptions,1);
	row.dependencyHash = "other";
	assert.equal((await call({op:"check"})).failing,1);
	await fs.rename(path.join(a,"ProjectSettings/UnityMCP/Contrast/v1.json"), path.join(a,"ProjectSettings/UnityMCP/Contrast/v3.json"));
	assert.equal((await call({op:"check"})).success,false);
	assert.equal(ratio("#000000","#ffffff"),21);
});
