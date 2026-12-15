import "./test-temp.js";
import assert from "node:assert/strict";
import test from "node:test";
import { editorInventory } from "./editor-inventory.js";

test("Editor instances redact other projects, tokens, logs and process flags and omit workers",async()=>{
	const view = await editorInventory("/fixture",async()=>[
		{pid:3,args:["Unity","-projectPath","/other-private","-logFile","private.log"]},
		{pid:1,args:["Unity","-projectPath","/fixture","-secret","hidden"]},
		{pid:2,args:["Unity","-name","AssetImportWorker1"]},
		{pid:4,args:["Unity"]},
	]);
	assert.equal(view.total,3);
	assert.deepEqual(view.instances.map(i=>i.matchesScope),[true,false,null]);
	assert.doesNotMatch(JSON.stringify(view),/private|fixture|secret|hidden/);
});
