// Windows live regression: actual startup dialogs, answered through stdio MCP.
// Uses disposable projects and never closes an existing working editor.
import assert from "node:assert/strict";
import {spawn,type ChildProcess} from "node:child_process";
import {mkdtemp,mkdir,writeFile} from "node:fs/promises";
import {tmpdir} from "node:os";
import path from "node:path";
import {fileURLToPath} from "node:url";
import {Client} from "@modelcontextprotocol/sdk/client/index.js";
import {StdioClientTransport} from "@modelcontextprotocol/sdk/client/stdio.js";
import {unityLaunchEnvironment} from "../src/unity-launch.js";
assert.equal(process.platform,"win32");
assert(process.env.UNITY_EDITOR_PATH&&process.env.UNITY_DUPLICATE_TEST_PROJECT,"Set UNITY_EDITOR_PATH and UNITY_DUPLICATE_TEST_PROJECT to an installed editor and an OPEN disposable project.");
const root=await mkdtemp(path.join(tmpdir(),"unity-mcp-startup-dialog-"));
const output=path.resolve("artifacts/startup-dialogs");await mkdir(output,{recursive:true});
const evidence:any[]=[];const children:ChildProcess[]=[];
let repairedProcessId:number|undefined;
const brokenProject=path.join(root,"broken");
const client=new Client({name:"startup-dialog-validation",version:"1"});
const env=Object.fromEntries(Object.entries(process.env).filter((e):e is[string,string]=>e[1]!==undefined));
// Force these tests to operate without a bridge connected to the test process.
env.UNITY_PROJECT_PATH=brokenProject;
for(const key of Object.keys(env))if(["appdata","localappdata","userprofile","allusersprofile","programdata"].includes(key.toLowerCase()))delete env[key];
const transport=new StdioClientTransport({command:process.execPath,args:[fileURLToPath(new URL("../bin/launch.cjs",import.meta.url))],env,stderr:"inherit"});
async function call(name:string,args:Record<string,unknown>,error=false):Promise<any>{const r=await client.callTool({name,arguments:args},undefined,{timeout:120000});const message=(r.content as any[]).find(c=>c.type==="text").text;let data:any;try{data=JSON.parse(message);}catch{data={error:message};}evidence.push({name,args,error:!!r.isError,result:data});await writeFile(path.join(output,"evidence.json"),JSON.stringify({root,evidence},null,2));assert.equal(!!r.isError,error,JSON.stringify(data));console.log(`${evidence.length}. ${name} ${args.action??""} ${error?"rejected as expected":"passed"}`);return data;}
async function dialog(pid:number){for(let i=0;i<20;i++){const r=await call("unity_manage_dialog",{action:"list",processId:pid});if(r.dialogs.length)return r.dialogs[0];await new Promise(r=>setTimeout(r,500));}throw new Error("Startup dialog did not appear for "+pid);}
function launch(project:string,create:boolean,childEnv:NodeJS.ProcessEnv){const child=spawn(process.env.UNITY_EDITOR_PATH!,[create?"-createProject":"-projectPath",project,"-logFile",path.join(root,create?"package-error.log":"duplicate-error.log")],{env:childEnv,cwd:root,windowsHide:true,stdio:"ignore"});children.push(child);child.on("error",e=>console.error(e));return child;}
try{
  await client.connect(transport);
  const existing=await call("unity_open_project",{projectPath:process.env.UNITY_DUPLICATE_TEST_PROJECT});assert.equal(existing.launched,false);assert(existing.processId);
  const duplicate=launch(process.env.UNITY_DUPLICATE_TEST_PROJECT!,false,await unityLaunchEnvironment());assert(duplicate.pid);
  const duplicateDialog=await dialog(duplicate.pid);
  assert.equal(duplicateDialog.kind,"project_already_open");assert(duplicateDialog.message.includes("Multiple Unity instances"));
  await call("unity_manage_dialog",{action:"answer",dialogId:duplicateDialog.id,button:"Not a button"},true);
  const closed=await call("unity_manage_dialog",{action:"answer",dialogId:duplicateDialog.id,button:"OK"});assert(closed.closed&&closed.status==="clicked");
  const again=await call("unity_open_project",{projectPath:process.env.UNITY_DUPLICATE_TEST_PROJECT});assert.equal(again.processId,existing.processId);assert.equal(again.launched,false);
  await mkdir(path.join(brokenProject,"ProjectSettings"),{recursive:true});await mkdir(path.join(brokenProject,"Packages"),{recursive:true});await mkdir(path.join(brokenProject,"Assets"),{recursive:true});
  await writeFile(path.join(brokenProject,"ProjectSettings","ProjectVersion.txt"),"m_EditorVersion: 6000.0.84f1\n");
  await writeFile(path.join(brokenProject,"Packages","manifest.json"),JSON.stringify({dependencies:{"com.example.popup-test":"file:./missing-package"}},null,2));
  const broken=launch(brokenProject,false,await unityLaunchEnvironment());assert(broken.pid);
  const packageDialog=await dialog(broken.pid);assert.equal(packageDialog.kind,"package_manager_error");assert(/resolv(?:e|ing) packages/.test(packageDialog.message));assert(packageDialog.buttons.some((b:any)=>b.label.replaceAll("&","")==="Quit"));
  const quit=await call("unity_manage_dialog",{action:"answer",dialogId:packageDialog.id,button:"Quit"});assert(quit.closed);
  for(let i=0;i<30&&broken.exitCode===null;i++)await new Promise(r=>setTimeout(r,200));assert.notEqual(broken.exitCode,null,"Faulty scratch process should exit after Quit");
  await writeFile(path.join(brokenProject,"Packages","manifest.json"),JSON.stringify({dependencies:{}},null,2));
  await call("unity_install_package",{projectPath:brokenProject,source:"local",configureWorkspaceMcp:false,installAgentSkill:false,installWorkerAgent:false});
  const [opened,concurrent]=await Promise.all([call("unity_open_project",{projectPath:brokenProject}),call("unity_open_project",{projectPath:brokenProject})]);
  assert(opened.launched&&opened.processId);repairedProcessId=opened.processId;assert.equal(concurrent.processId,repairedProcessId,"Concurrent launch requests must share one process");
  let ready=false;for(let i=0;i<45;i++){const state=await call("unity_get_status",{});if(state.bridgeConnected){ready=true;break;}await new Promise(r=>setTimeout(r,4000));}assert(ready,"Unity should load the bridge with a recovered Windows environment");
  const editor=await call("unity_call",{tool:"manage_editor",params:{action:"get_state"}});assert(!editor.error);
  const catalog=await call("unity_list_tools",{filter:"unity_manage_dialog",includeSchemas:true,includePipeline:false});assert(!catalog.unityToolsUnavailable);const dialogTools=catalog.tools.filter((t:any)=>t.name==="unity_manage_dialog");assert.equal(dialogTools.length,1);assert.equal(dialogTools[0].source,"local");assert(dialogTools[0].inputSchema.properties.dialogId);
  const clean=await call("unity_manage_dialog",{action:"list",processId:repairedProcessId});assert.equal(clean.dialogs.length,0);
  const remaining=await call("unity_manage_dialog",{action:"list"});assert.equal(remaining.dialogs.length,0);
  console.log("Live startup dialogs validated: duplicate project and Package Manager errors inspected and dismissed through MCP; sanitized-environment launch recovered and concurrent launch deduplicated.");
}finally{for(const child of children)if(child.exitCode===null&&!child.killed)child.kill();if(repairedProcessId)try{process.kill(repairedProcessId);}catch{}await writeFile(path.join(output,"evidence.json"),JSON.stringify({root,evidence},null,2));await client.close();}
