// Usage: node benchmarks/prefab-read.mjs <disposable-project> <reviewed-parser-root> [<open-mcp-server-root>]
// Compare live and offline MCP calls. Only locators and reader settings go on wire.
import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { StdioClientTransport } from "@modelcontextprotocol/sdk/client/stdio.js";
import { createHash } from "node:crypto";
import { mkdir, mkdtemp, readFile, realpath, writeFile } from "node:fs/promises";
import { createRequire } from "node:module";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { isDeepStrictEqual } from "node:util";
import assert from "node:assert/strict";

const root = fileURLToPath(new URL("../", import.meta.url));
const project = await realpath(process.argv[2]);
const parser = await realpath(process.argv[3]);
const open = process.argv[4] && await realpath(process.argv[4]);
const { parse: parseYaml } = createRequire(path.join(parser,"package.json"))("yaml");
const digest = data => createHash("sha256").update(data).digest("hex");
const readKey = file => readFile(path.join(project,"Library",file));
const asJson = bytes => JSON.parse(bytes.toString("utf8").replace(/^\uFEFF/,""));
const key = await readKey("PrefabCases.json");
const suite = asJson(key);
assert.equal(suite.cases.length,8);
const challenge = open && await readKey("PrefabChallenges.json");
const extra = challenge && asJson(challenge);
if (extra) assert.equal(extra.cases.length,15);
const results = {
  seed:suite.seed, manifest:digest(key), propertyChecksPerCase:6, setupMs:{}, results:{},
  ...(extra && { challengeSeed:extra.seed, challengeManifest:digest(challenge) })
};

// Give both offline readers only the fixture assets, with relative paths and
// GUIDs intact so that prefab dependencies remain resolvable. Keep for audit.
const mirror = await mkdtemp(path.join(project,"Library","ReaderCopy-"));
results.readerCopy = path.basename(mirror);
for (const dir of ["Assets","ProjectSettings","Packages"]) await mkdir(path.join(mirror,dir));
await writeFile(path.join(mirror,"Packages","manifest.json"),'{"dependencies":{}}');
await writeFile(path.join(mirror,"ProjectSettings","ProjectVersion.txt"),await readFile(path.join(project,"ProjectSettings","ProjectVersion.txt")));
const cases = [];
for (const item of [...suite.cases,...(extra?.cases??[])]) {
  assert.match(item.file,/^Assets\/Prefab(?:Cases|Challenges)_[0-9a-f]{8}\/N\d+_\d+(?:_(?:base|wide|names|variant|nested))?\.prefab$/);
  assert.match(item.guid,/^[0-9a-f]{32}$/);
  const file = await realpath(path.join(project,item.file));
  assert.equal(file,path.resolve(project,item.file));
  assert.equal(await realpath(file+".meta"),file+".meta");
  const asset = await readFile(file), meta = await readFile(file+".meta");
  assert.ok(meta.toString().includes("guid: "+item.guid));
  const copy = path.join(mirror,item.file);
  await mkdir(path.dirname(copy),{recursive:true});
  await writeFile(copy,asset,{flag:"wx"});
  await writeFile(copy+".meta",meta,{flag:"wx"});
  const nodes = item.nodes.map(n => ({
    ...n,parentIndex:n.parentIndex ?? (n.parent ? item.nodes.findIndex(p=>p.name===n.parent) : -1)
  }));
  cases.push({family:item.family??"standard",assetPath:item.file,file,copy,guid:item.guid,nodes,
    initial:[digest(asset),digest(meta)]});
}
results.cases = cases.length;
results.nodes = cases.reduce((n,c)=>n+c.nodes.length,0);

const component = /^(Box|Capsule|Sphere)Collider$/;
function unpack(packed) {
  const {format,columns,types,rows,componentCounts,...base} = packed;
  const siblings=new Map();
  assert.equal(format,"prefab-rows/1");
  const nodes = rows.map((row,index)=>{
    const fields = Object.fromEntries(columns.map((name,i)=>[name,row[i]]));
    const {componentTypeIds,...properties} = fields;
    const components = componentTypeIds.map(id=>id===null?null:types[id]);
    const siblingIndex=siblings.get(properties.parentIndex)??0;
    siblings.set(properties.parentIndex,siblingIndex+1);
    const componentCount=componentCounts?.[index]??components.length;
    return {...properties,index,siblingIndex,components,componentCount,componentsTruncated:components.length<componentCount};
  });
  return {...base,nodes};
}
function native(d) {
  if (d.truncated) throw Error("Truncated hierarchy");
  return d.nodes.map(row=>({
    name:row.name, parentIndex:row.parentIndex,
    component:row.components.map(c=>c?.split(".").at(-1)).find(n=>component.test(n))
  }));
}
function offline(text) {
  const d=parseYaml(text,{maxAliasCount:0});
  const rows=[], stack=[], parts=new Map();
  // Generated names contain neither slashes nor brackets. Repeated node names
  // are emitted as full paths with optional Unity file IDs in the component map.
  for(const [key,components] of Object.entries(d.components??{})) {
    const name=key.replace(/ \[-?\d+\]$/,"").split("/").at(-1);
    if(!parts.has(name))parts.set(name,[]);
    parts.get(name).push(Object.keys(components??{}).find(t=>component.test(t)));
  }
  function add(name,parentIndex) {
    return rows.push({name,parentIndex,component:parts.get(name)?.shift()})-1;
  }
  function walk(node,parentIndex) {
    const index=add(node.name,parentIndex);
    for(const child of node.children??[]) walk(child,index);
  }
  if(typeof d.hierarchy==="string") {
    for(const line of d.hierarchy.trimEnd().split("\n")) {
      const match=/^((?:(?:│   |    ))*)([└├]── )?(.+)$/.exec(line);
      if(!match) throw Error("Invalid compact hierarchy");
      const depth=match[1].length/4+(match[2]?1:0);
      if(depth>stack.length) throw Error("Missing parent in hierarchy");
      stack.length=depth;
      const name=match[3].replace(/  # .+$/,"").replace(/ \((?:t|l|a): .*\)$/,"");
      stack.push(add(name,stack.at(-1)??-1));
    }
  } else for(const node of d.hierarchy??[])walk(node,-1);
  // A variant delta may still identify the root's new name.
  const source=d.variant_of;
  const renamed=source && (d.modifications??d.components)?.[source]?.GameObject?.name;
  if(renamed && (!rows.length || rows[0].name===source)) {
    if(!rows.length)add(renamed,-1);
    else rows[0].name=renamed;
  }
  return rows;
}
function openRows(text) {
  const d=JSON.parse(text);
  assert.equal(d._source,"offline");
  const parents=[];
  return d.tree.map((node,index)=>{
    if (!Number.isInteger(node.depth) || node.depth<0 || node.depth>parents.length)
      throw Error("Missing depth in tree response");
    parents.length=node.depth;
    const parentIndex=parents.at(-1)??-1;
    parents.push(index);
    const types=node.components??d.cmp?.[node.cmp]??[];
    return {name:node.name,parentIndex,component:types.find(t=>component.test(t))};
  });
}
// Parent names alone cannot distinguish repeated siblings. Structural addresses
// identify each occurrence even if a reader returns breadth-first rows.
function facts(rows) {
  const children=new Map(), addresses=[];
  for (const [i,row] of rows.entries()) {
    const p=row.parentIndex;
    assert.ok(p===-1 || (Number.isInteger(p) && p>=0 && p<i));
    if(!children.has(p))children.set(p,[]);
    const siblings=children.get(p);
    addresses.push((p===-1?"":addresses[p])+"/"+siblings.length);
    siblings.push(row.name);
  }
  return {
    nodeCount:rows.length, root:rows.filter(n=>n.parentIndex<0).map(n=>n.name),
    names:rows.map(n=>n.name).sort(),
    parents:rows.map(n=>JSON.stringify([n.name,rows[n.parentIndex]?.name??""])).sort(),
    siblingOrder:[...children].map(([i,names])=>JSON.stringify([addresses[i]??"",names])).sort(),
    // Sibling order has a separate score. Count name/type pairs with
    // multiplicity so a different traversal order is not penalized twice.
    colliders:rows.map(n=>JSON.stringify([n.name,n.component])).sort()
  };
}

const clients=[];
async function connect(name,dir,entry,env) {
  const start=performance.now();
  const client=new Client({name:"prefab-structural-benchmark",version:"2"});
  clients.push(client);
  await client.connect(new StdioClientTransport({command:process.execPath,args:[entry],cwd:dir,env,stderr:"inherit"}),{timeout:45000});
  results.setupMs[name]=+(performance.now()-start).toFixed(2);
  return client;
}
function median(nums) {
  const a=nums.filter(Number.isFinite).sort((x,y)=>x-y);
  return a.length ? +((a[Math.floor((a.length-1)/2)]+a[Math.floor(a.length/2)])/2).toFixed(3) : null;
}
function score(rows) {
  const first=rows.filter(r=>!r.round),warm=rows.filter(r=>r.round);
  return {correct:first.reduce((n,r)=>n+r.correct,0),total:first.length*6,
    correctRepeat:warm.reduce((n,r)=>n+r.correct,0),totalRepeat:warm.length*6,
    calls:rows.length,errors:rows.filter(r=>r.error).length,
    medianFirstMs:median(first.map(r=>r.ms)),medianWarmMs:median(warm.map(r=>r.ms)),
    medianTextBytes:median(first.map(r=>r.bytes)),medianResultBytes:median(first.map(r=>r.resultBytes))};
}
try {
  const unity=await connect("unity",project,path.join(root,"bin/launch.cjs"),{UNITY_PROJECT_PATH:project,UNITY_MCP_PROFILE:"full"});
  const deadline=Date.now()+25000;
  for(;;) {
    const r=await unity.callTool({name:"unity_get_status",arguments:{}});
    const s=r.structuredContent??JSON.parse(r.content[0].text);
    if (s.bridgeConnected&&s.editorState==="ready") {
      assert.equal(await realpath(s.connectedEditor.project),project);
      results.unityVersion=s.connectedEditor.unityVersion;
      break;
    }
    if(Date.now()>deadline) throw Error("Disposable Editor not ready");
    await new Promise(resolve=>setTimeout(resolve,300));
  }
  const yaml=await connect("parser",parser,path.join(parser,"dist","index.js"),{});
  const parse = preset => ({get:c=>yaml.callTool({name:"parse_unity_file",arguments:{filePath:c.copy,config:{preset}}}),decode:offline});
  const candidates={
    unity:{get:c=>unity.readResource({uri:"unity://project/prefab/"+c.guid+"/hierarchy"}),decode:t=>native(JSON.parse(t))},
    compact:{get:c=>unity.readResource({uri:"unity://project/prefab/"+c.guid+"/hierarchy/compact"}),decode:t=>native(unpack(JSON.parse(t)))},
    parser:parse("standard"),parserCompact:parse("compact")
  };
  if(open) {
    const reader=await connect("open",mirror,path.join(open,"dist","index.js"),{UNITY_PROJECT_PATH:mirror});
    const query = profile => ({get:c=>reader.callTool({name:"unity_open_mcp_read_asset",arguments:{asset_path:c.assetPath,profile}}),decode:openRows});
    candidates.open=query("full");
    candidates.openCompact=query("compact");
  }
  const store=Object.fromEntries(Object.keys(candidates).map(k=>[k,[]]));
  let equivalent=0;
  for(let round=0;round<3;round++) for(const [index,c] of cases.entries()) {
    const expected=facts(c.nodes);
    const names=Object.keys(candidates);
    if ((round+index)%2) names.reverse();
    const pivot=(round*2+Math.floor(index/2))%names.length;
    const pair={};
    for(const name of [...names.slice(pivot),...names.slice(0,pivot)]) {
      const entry={index,family:c.family,round,correct:0};
      const start=performance.now();
      try {
        const result=await candidates[name].get(c);
        entry.ms=+(performance.now()-start).toFixed(2);
        entry.resultBytes=Buffer.byteLength(JSON.stringify(result));
        if(result.isError)throw Error("Server returned an error");
        const text=(result.contents??result.content)[0].text;
        entry.bytes=Buffer.byteLength(text);
        if (name==="unity" || name==="compact") pair[name]=JSON.parse(text);
        const actual=facts(candidates[name].decode(text));
        entry.failed=Object.keys(expected).filter(k=>!isDeepStrictEqual(expected[k],actual[k]));
        entry.correct=6-entry.failed.length;
      } catch(error) {
        entry.error=String(error.message).slice(0,200);
      }
      store[name].push(entry);
    }
    if(pair.unity && pair.compact && isDeepStrictEqual(pair.unity,unpack(pair.compact))) equivalent++;
  }
  results.lossless={equivalent,total:3*cases.length};
  for(const [name,rows] of Object.entries(store)) {
    const families={};
    for(const family of new Set(cases.map(c=>c.family))) families[family]=score(rows.filter(r=>r.family===family));
    results.results[name]={...score(rows),families,rows};
  }
  for(const c of cases) for(const file of [c.file,c.copy])
    assert.deepEqual([digest(await readFile(file)),digest(await readFile(file+".meta"))],c.initial,"Fixture changed");
  results.sourcesUnchanged=true;
  process.stdout.write(JSON.stringify(results,null,2)+"\n");
  if(equivalent!==3*cases.length)process.exitCode=1;
} finally { await Promise.allSettled(clients.map(c=>c.close())); }
