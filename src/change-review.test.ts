import "./test-temp.js";
import { execFile } from "node:child_process";
import { promisify } from "node:util";
import { existsSync, readdirSync } from "node:fs";
import { test } from "node:test";
import assert from "node:assert/strict";
import * as fs from "node:fs/promises";
import * as path from "node:path";
import { tmpdir } from "node:os";
import { CHANGE_REVIEW_TOOL, runChangeReview } from "./change-review.js";

test("saved-file baseline, reference evidence, paired selective rollback, recovery and stale guards",async t => {
	const root = await fs.mkdtemp(path.join(tmpdir(),"change-review-"));
	t.after(() => fs.rm(root,{recursive:true,force:true}));
	await fs.mkdir(path.join(root,"Assets"));
	const write = (name:string, value:string) => fs.writeFile(path.join(root,"Assets",name),value);
	const read = (name:string) => fs.readFile(path.join(root,"Assets",name),"utf8");
	const scene = "Level.unity", script = "Logic.cs", added = "Extra.asset";
	await write(scene, "ref: {fileID: 17}\n");
	await write(scene+".meta","old meta");
	await write(script,"existing uncommitted script");
	const call = async (args:Record<string,unknown>, verify?: (paths:readonly string[])=>Promise<void>):Promise<any> =>
		runChangeReview(args,root,undefined,verify);
	const {checkpoint} = await call({action:"start"});
	await write(scene, "ref: {fileID: 99}\n");
	await write(scene+".meta","new meta");
	await write(added,"created");
	await fs.unlink(path.join(root,"Assets",script));
	const {changes,total} = await call({action:"review",checkpoint});
	assert.equal(total,4);
	assert.deepEqual(changes.find((row:any) => row.path === "Assets/"+scene).references.added,["local:99"]);
	const paths = ["Assets/"+scene, "Assets/"+script];
	const preview = await call({action:"preview",checkpoint,paths});
	assert.deepEqual(preview.paths,["Assets/Level.unity","Assets/Level.unity.meta","Assets/Logic.cs"]);
	const rollback = {action:"rollback",checkpoint,paths,approve:preview.approve};
	await assert.rejects(call(rollback),/dirty-state/);
	await assert.rejects(call(rollback,async () => { throw new Error("dirty scene"); }),/dirty scene/);
	await write(scene+".meta","edited after preview");
	await assert.rejects(call(rollback,async()=>{}),/stale/);
	await write(scene+".meta","new meta");
	const result = await call(rollback,async names=>assert.deepEqual(names,preview.paths));
	assert.equal(result.verified,true);
	assert.equal(await read(script),"existing uncommitted script");
	assert.equal(await read(scene),"ref: {fileID: 17}\n");
	assert.equal(await read(added),"created");
	assert.equal(await fs.readFile(path.join(result.recovery,"current-0"),"utf8"),"ref: {fileID: 99}\n");
	const extra = {checkpoint,paths:["Assets/"+added]};
	const {approve} = await call({action:"preview",...extra});
	await call({action:"rollback",...extra,approve},async()=>{});
	assert.equal((await call({action:"review",checkpoint})).total,0);
	await call({action:"close",checkpoint});
	await assert.rejects(call({action:"review",checkpoint}));
	assert.ok(Buffer.byteLength(JSON.stringify(CHANGE_REVIEW_TOOL.inputSchema)) < 1100);
});

test("rejects escaping, linked and concurrently changed paths", async t => {
	const root = await fs.mkdtemp(path.join(tmpdir(),"change-review-"));
	t.after(()=>fs.rm(root,{recursive:true,force:true}));
	const assets=path.join(root,"Assets");
	await fs.mkdir(assets);
	const target=path.join(assets,"A.cs");
	await fs.writeFile(target,"a");
	const call = async (args:Record<string,unknown>, cb?:()=>Promise<void>):Promise<any> => runChangeReview(args,root,undefined,cb);
	await assert.rejects(call({action:"start",paths:["Assets/../secret"]}));
	const {checkpoint} = await call({action:"start",paths:["Assets/A.cs"]});
	await fs.writeFile(target,"b");
	const selection={checkpoint,paths:["Assets/A.cs"]};
	const {approve}=await call({action:"preview",...selection});
	await assert.rejects(call({action:"rollback",...selection,approve},()=>fs.writeFile(target,"intervening edit")),/changed during rollback/);
	assert.equal(await fs.readFile(target,"utf8"),"intervening edit");
	await fs.mkdir(path.join(root,"elsewhere"));
	await fs.symlink(path.join(root,"elsewhere"),path.join(assets,"junction"),"junction");
	await assert.rejects(call({action:"start",paths:["Assets/junction/inside"]}));
	const active=path.join(root,"Library","McpChangeReview","active");
	await fs.mkdir(active);
	await assert.rejects(call({action:"review",checkpoint}),/holds/);
	await fs.rmdir(active);
	await fs.link(target,path.join(assets,"Alias.cs"));
	await assert.rejects(call({action:"review",checkpoint}),/ordinary project files/);
});

test("a fresh server process reads a persistent baseline and returns bounded reference evidence", async t => {
	const root = await fs.mkdtemp(path.join(tmpdir(),"change-review-"));
	t.after(() => fs.rm(root,{recursive:true,force:true}));
	await fs.mkdir(path.join(root,"Assets"));
	const scene = path.join(root,"Assets","World.unity");
	const guid = "0123456789abcdef0123456789abcdef";
	await fs.writeFile(scene,"m_Script: {fileID: 11500000, guid: " + guid + ", type: 3}\n");
	const started = await runChangeReview({action:"start"},root);
	assert.ok("checkpoint" in started && started.checkpoint);
	const {checkpoint} = started;
	await fs.writeFile(scene,Array.from({length:25},(_,i) => "ref: {fileID: " + (i+1) + "}").join("\n"));
	const source = 'import {runChangeReview} from "./src/change-review.ts"; console.log(JSON.stringify(await runChangeReview({action:"review",checkpoint:process.argv[2]},process.argv[1])));';
	const {stdout} = await promisify(execFile)(process.execPath,["--import","tsx","--input-type=module","-e",source,root,checkpoint!]);
	const [change] = JSON.parse(stdout).changes;
	assert.equal(change.references.addedCount,25);
	assert.equal(change.references.added.length,20);
	assert.deepEqual(change.references.removed,[guid+":11500000"]);
});

test("replaced parent and unchanged metadata block rollback before any selected file is changed",async t => {
	const root = await fs.mkdtemp(path.join(tmpdir(),"change-review-"));
	t.after(()=>fs.rm(root,{recursive:true,force:true}));
	const sub = path.join(root,"Assets","Sub");
	await fs.mkdir(sub,{recursive:true});
	const outside = path.join(root,"outside-scope");
	await fs.mkdir(outside);
	const target = path.join(sub,"target.cs");
	const sibling = path.join(root,"Assets","A.cs");
	for (const name of [target,sibling]) await fs.writeFile(name,"before");
	await fs.writeFile(target+".meta","stable");
	const call = async (args:Record<string,unknown>,guard?:()=>Promise<void>):Promise<any> => runChangeReview(args,root,undefined,guard);
	const {checkpoint} = await call({action:"start"});
	for (const name of [target,sibling]) await fs.writeFile(name,"changed");
	const selection = {checkpoint,paths:["Assets/A.cs","Assets/Sub/target.cs"]};
	const {approve} = await call({action:"preview",...selection});
	const rollback = {action:"rollback",approve,...selection};
	await assert.rejects(call(rollback,()=>fs.writeFile(target+".meta","another owner")),/changed during rollback/);
	assert.equal(await fs.readFile(sibling,"utf8"),"changed");
	await fs.writeFile(target+".meta","stable");
	await fs.writeFile(path.join(outside,"target.cs"),"external bytes");
	await assert.rejects(call(rollback,async()=>{
		await fs.rename(sub,sub+"-original");
		await fs.symlink(outside,sub,"junction");
	}),/ordinary in-project directories/);
	assert.equal(await fs.readFile(path.join(outside,"target.cs"),"utf8"),"external bytes");
	assert.equal(await fs.readFile(sibling,"utf8"),"changed");
});

test("an interrupted delete returns displaced files and preserves the recovery receipt", async t => {
	const root = await fs.mkdtemp(path.join(tmpdir(),"change-review-"));
	t.after(()=>fs.rm(root,{recursive:true,force:true}));
	const assets=path.join(root,"Assets");
	await fs.mkdir(assets);
	const started = await runChangeReview({action:"start"},root);
	assert.ok("checkpoint" in started && started.checkpoint);
	const {checkpoint} = started;
	await fs.writeFile(path.join(assets,"Added.asset"),"added");
	await fs.writeFile(path.join(assets,"Added.asset.meta"),"new guid");
	const selection = {checkpoint,paths:["Assets/Added.asset.meta"]};
	const preview = await runChangeReview({action:"preview",...selection},root);
	assert.ok("approve" in preview && preview.approve);
	const {approve,paths} = preview;
	assert.deepEqual(paths,["Assets/Added.asset","Assets/Added.asset.meta"]);
	const signal=new AbortController().signal;
	const store=path.join(root,"Library","McpChangeReview");
	signal.throwIfAborted = () => {
		const recovery = readdirSync(store).find(name=>name.startsWith("rollback-"));
		if (recovery && existsSync(path.join(store,recovery,"moved-0"))) throw new Error("test interruption");
	};
	await assert.rejects(runChangeReview({action:"rollback",approve,...selection},root,signal,async()=>{}),/Returned originals.*Added.asset/);
	assert.equal(await fs.readFile(path.join(assets,"Added.asset"),"utf8"),"added");
	assert.equal(await fs.readFile(path.join(assets,"Added.asset.meta"),"utf8"),"new guid");
	const recovery=(await fs.readdir(store)).find(name=>name.startsWith("rollback-"))!;
	assert.equal(await fs.readFile(path.join(store,recovery,"current-0"),"utf8"),"added");
});

test("default checkpoint streams a binary above 128 MiB and a scoped checkpoint excludes it",async t => {
	const root = await fs.mkdtemp(path.join(tmpdir(),"change-review-"));
	t.after(()=>fs.rm(root,{recursive:true,force:true}));
	const assets=path.join(root,"Assets");
	await fs.mkdir(assets);
	const binary=path.join(assets,"Video.mp4");
	const size=129*1024*1024;
	await fs.writeFile(binary,"start");
	await fs.truncate(binary,size);
	await fs.writeFile(path.join(assets,"Logic.cs"),"existing work");
	const call = async (args:Record<string,unknown>,guard?:()=>Promise<void>):Promise<any> => runChangeReview(args,root,undefined,guard);
	const {checkpoint} = await call({action:"start"});
	const scoped = await call({action:"start",paths:["Assets/Logic.cs"]});
	assert.equal(scoped.fileCount,1);
	await fs.writeFile(binary,"replacement");
	assert.equal((await call({action:"review",checkpoint:scoped.checkpoint})).total,0);
	const {changes}=await call({action:"review",checkpoint});
	assert.equal(changes[0].path,"Assets/Video.mp4");
	const selection={checkpoint,paths:[changes[0].path]};
	const {approve}=await call({action:"preview",...selection});
	assert.equal((await call({action:"rollback",approve,...selection},async()=>{})).verified,true);
	assert.equal((await fs.stat(binary)).size,size);
});

test("failed replacement restores completed files and preserves an intervening edit", async t => {
	const root = await fs.mkdtemp(path.join(tmpdir(),"change-review-"));
	t.after(() => fs.rm(root,{recursive:true,force:true}));
	const paths = ["Assets/A.asset","Assets/B.asset","Assets/C.asset"];
	await fs.mkdir(path.join(root,"Assets"));
	const write = (name:string,value:string) => fs.writeFile(path.join(root,name),value);
	const read = (name:string) => fs.readFile(path.join(root,name),"utf8");
	for (const name of paths) await write(name,"baseline");
	const started = await runChangeReview({action:"start",paths},root);
	assert.ok("checkpoint" in started && started.checkpoint);
	const {checkpoint} = started;
	for (const name of paths) await write(name,"working revision");
	const preview = await runChangeReview({action:"preview",checkpoint,paths},root);
	assert.ok("approve" in preview && preview.approve);
	const {approve} = preview;
	let injected = false;
	const guard = async () => {
		if (!injected && await read(paths[1]).catch(() => "") === "baseline") {
			injected = true;
			await write(paths[0],"new user edit");
			throw new Error("injected failure");
		}
	};
	await assert.rejects(runChangeReview({action:"rollback",approve,checkpoint,paths},root,undefined,async()=>{},guard),
		/Unresolved paths: \["Assets\/A.asset"\]/);
	assert.deepEqual(await Promise.all(paths.map(read)),["new user edit","working revision","working revision"]);
});

test("recovery in a new process compensates an interrupted multi-file rollback", async t => {
	const root = await fs.mkdtemp(path.join(tmpdir(),"change-review-"));
	t.after(() => fs.rm(root,{recursive:true,force:true}));
	const paths = ["Assets/A.asset","Assets/B.asset"];
	await fs.mkdir(path.join(root,"Assets"));
	const write = (name:string,value:string) => fs.writeFile(path.join(root,name),value);
	const read = (name:string) => fs.readFile(path.join(root,name),"utf8");
	for (const name of paths) await write(name,"checkpoint bytes");
	const started = await runChangeReview({action:"start",paths},root);
	assert.ok("checkpoint" in started && started.checkpoint);
	const {checkpoint} = started;
	for (const name of paths) await write(name,"pre-transaction bytes");
	const preview = await runChangeReview({action:"preview",checkpoint,paths},root);
	assert.ok("approve" in preview && preview.approve);
	const {approve} = preview;
	const source = [
		'import {runChangeReview} from "./src/change-review.ts";',
		'import {readFile} from "node:fs/promises";',
		'const root = process.argv[1];',
		'await runChangeReview(JSON.parse(process.argv[2]),root,undefined,async()=>{},async()=>{',
		'  if (await readFile(root+"/Assets/A.asset","utf8").catch(()=>"") === "checkpoint bytes") process.exit(77);',
		'});',
	].join("\n");
	const args = {action:"rollback",checkpoint,paths,approve};
	await assert.rejects(promisify(execFile)(process.execPath,["--import","tsx","--input-type=module","-e",source,root,JSON.stringify(args)]),
		(error:NodeJS.ErrnoException) => Number(error.code) === 77);
	const store = path.join(root,"Library","McpChangeReview");
	const recovery = (await fs.readdir(store)).find(name=>name.startsWith("rollback-"));
	// A demonstrably live local owner must block even an explicit recovery.
	const active = path.join(store,"active");
	const [marker] = await fs.readdir(active);
	const live = marker.replace(/^(\w+)-\d+-/, (_,machine)=>machine+"-"+process.pid+"-");
	await fs.rename(path.join(active,marker),path.join(active,live));
	await assert.rejects(runChangeReview({action:"recover",checkpoint,recovery},root,undefined,async()=>{}),/holds/);
	await fs.rename(path.join(active,live),path.join(active,marker));
	// The original child has exited. Recovery must reclaim its lock automatically.
	await assert.rejects(runChangeReview({action:"review",checkpoint},root),/holds/);
	const result = await runChangeReview({action:"recover",checkpoint,recovery},root,undefined,async()=>{});
	assert.ok("recovered" in result && result.recovered);
	assert.deepEqual(await Promise.all(paths.map(read)),["pre-transaction bytes","pre-transaction bytes"]);
	await assert.rejects(runChangeReview({action:"recover",checkpoint,recovery},root,undefined,async()=>{}),/already reverted/);
});
