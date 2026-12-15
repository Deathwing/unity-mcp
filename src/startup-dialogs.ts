import { execFile } from "node:child_process";
import { fileURLToPath } from "node:url";
import { createHash } from "node:crypto";
import { promisify } from "node:util";
import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import type { UnityBridge } from "./unity-bridge.js";
import { structuredToolCall } from "./checked-tool-call.js";
import { describeBugReporter, type BugReporterEntry, type BugReporterProcessInfo } from "./crash-context.js";
import { sameProject } from "./editor-log.js";
import { LocalToolError } from "./error-envelope.js";

type Args = Record<string, unknown>;
export interface StartupDialog { handle:string;processId:number;projectPath?:string;title:string;message:string;textComplete:boolean;buttons:Array<{handle:string;index:number;label:string;isDefault:boolean}>;id?:string;kind?:string;answerable?:boolean;advice?:string }
export type DialogExecutor=(args:Args,options?:{timeoutMs?:number})=>Promise<{dialogs?:StartupDialog[];bugReporters?:BugReporterProcessInfo[];status?:string;[key:string]:unknown}>;
export const STARTUP_DIALOG_TOOL:Tool={name:"unity_manage_dialog",description:"Inspect and answer Unity dialogs, including startup Package Manager errors and project-already-open errors BEFORE the editor plugin/bridge loads. Windows host get/list scans Unity.exe processes; select by processId/projectPath and answer using the inspected dialogId plus button/buttonIndex/key. Reports title, message and real native buttons; refuses ambiguous/stale targets. Bridge get_policy/set_policy remains available for editor save/reload policies. On other platforms uses the editor bridge. Unity-drawn windows without native buttons need the editor dialog tool. Windows get/list also report open Unity Bug Reporter windows (bugReporters, kind:\"bug_reporter\", answerable:false: the crash they belong to, report type, attachments): a separate app that blocks nothing — never submit it (that uploads the attachments, possibly the whole project, to Unity); tell the user. dismiss closes one WITHOUT sending (WM_CLOSE, needs its exact dialogId) — only when the user asks.",inputSchema:{type:"object",required:["action"],properties:{action:{type:"string",enum:["get","list","answer","dismiss","get_policy","set_policy"]},processId:{type:"integer",minimum:1},projectPath:{type:"string"},dialogId:{type:"string"},button:{type:"string"},buttonIndex:{type:"integer",minimum:0},key:{type:"string",enum:["default","cancel"]},saveChanges:{type:"string",enum:["ask","save","discard"]},externalChange:{type:"string",enum:["ask","reload"]}}}};
const h8=(v:unknown)=>createHash("sha256").update(JSON.stringify(v)).digest("hex").slice(0,8);
/**
 * win32-host:<pid>:<hwnd>:<title><message><buttons>:d<default>. The content part hashes title, message and the
 * buttons (handle + label) separately, so a stale id says which of them changed. The default button moves with
 * keyboard focus, so it is its own ":d" segment that only key:"default" answers enforce.
 */
export function dialogId(d:StartupDialog):string{const def=d.buttons.findIndex(b=>b.isDefault);return `win32-host:${d.processId}:${d.handle}:${h8(d.title)}${h8(d.message)}${h8(d.buttons.map(b=>[b.handle,b.label]))}:d${def<0?"-":def}`;}
/** The id without its default-button segment: what an explicit button / buttonIndex answer must match. */
export function dialogIdentity(id:string):string{return id.replace(/:d(?:-|\d+)$/,"");}
/** Which parts differ between an inspected id and the current one of the same window. */
export function dialogIdChanges(inspected:string,current:string):string[]{
  const parse=(id:string)=>/^win32-host:\d+:\d+:([0-9a-f]{8})([0-9a-f]{8})([0-9a-f]{8}):d(-|\d+)$/.exec(id);const a=parse(inspected),b=parse(current);
  if(!a||!b)return["unknown (the inspected id has an older format)"];
  return ["title","message","buttons","default button"].filter((_,i)=>a[i+1]!==b[i+1]);
}
const SAFE_MODE_ADVICE="Unity asks whether to open in Safe Mode because scripts have compile errors. For an editor YOU launched, answer Ignore: packages (unity-mcp included) load from the last successful compile, the bridge connects and edit_script / refresh_assets report the errors as you fix them; do not save scenes or prefabs while scripts are missing. If the project never compiled before, nothing loads after Ignore: fix the errors, then unity_open_project {projectPath, refresh:true}. In Safe Mode no package loads (no bridge, no unity_cli recompile); after fixing the errors, on Windows unity_open_project {projectPath, refresh:true} makes it recompile (restart:true reopens it); elsewhere the user clicks Exit Safe Mode. For the user's own editor, ask the user.";
const clean=(s:string)=>s.replace(/&/g,"").trim().toLowerCase();
export function chooseDialogButton(d:StartupDialog,a:Args):number{
  let matches:typeof d.buttons=[];
  if(a.key!==undefined){if(a.key==="default")matches=d.buttons.filter(b=>b.isDefault);else if(a.key==="cancel")matches=d.buttons.filter(b=>clean(b.label)==="cancel");else throw new Error("Unknown key intent.");if(a.key==="default"&&matches.length===0&&d.buttons.length===1)matches=d.buttons;}
  else if(a.buttonIndex!==undefined){if(!Number.isInteger(a.buttonIndex)||Number(a.buttonIndex)<0)throw new Error("Invalid buttonIndex.");matches=d.buttons.filter(b=>b.index===a.buttonIndex);}
  else if(typeof a.button==="string"){let name=clean(a.button);if(name==="discard")name="don't save";matches=d.buttons.filter(b=>clean(b.label)===name);}
  if(matches.length!==1)throw new Error(`Choose exactly one real button: ${d.buttons.map(b=>`${b.index}: ${b.label}`).join(", ")}`);return matches[0].index;
}
export const executeStartupDialog:DialogExecutor=async(args,options)=>{
  const payload=Buffer.from(JSON.stringify(args),"utf8").toString("base64");
  // The script outgrew -EncodedCommand's 32K command line: a short bootstrap loads it as a script block
  // (like -EncodedCommand, no script-file execution policy is involved).
  const scriptPath=fileURLToPath(new URL("./startup-dialogs.ps1",import.meta.url));
  const bootstrap=`$s=[IO.File]::ReadAllText('${scriptPath.replace(/'/g,"''")}').Replace('__PAYLOAD__','${payload}');& ([ScriptBlock]::Create($s))`;
  const {stdout}=await promisify(execFile)("powershell.exe",["-NoProfile","-NonInteractive","-ExecutionPolicy","Bypass","-EncodedCommand",Buffer.from(bootstrap,"utf16le").toString("base64")],{windowsHide:true,encoding:"utf8",timeout:options?.timeoutMs??20000,maxBuffer:4*1024*1024});return JSON.parse(stdout.trim());
};
/** Adds identity and kind; only complete native text is answerable. */
export function classifyStartupDialogs(dialogs:StartupDialog[]):StartupDialog[]{return dialogs.map(d=>{const text=d.title+" "+d.message;const kind=/another Unity instance|cannot open the same project/i.test(d.message)?"project_already_open":/Safe Mode/i.test(text)?"safe_mode_prompt":/Package Manager|resolve packages/i.test(text)?"package_manager_error":/Scene Backup/i.test(text)?"scene_backup":"native_dialog";return {...d,id:dialogId(d),kind,answerable:d.textComplete,...(kind==="safe_mode_prompt"&&{advice:SAFE_MODE_ADVICE})};});}
const reporterMatches=(r:BugReporterEntry,a:Args)=>(a.processId===undefined||r.processId===a.processId)&&(typeof a.projectPath!=="string"||!r.project||sameProject(r.project,a.projectPath));
/** One bounded host scan: native dialogs of Unity.exe plus Unity Bug Reporter windows (unity_get_status uses it too). */
export async function scanHostState(args:Args,execute:DialogExecutor=executeStartupDialog,options?:{timeoutMs?:number;uiaBudgetMs?:number}):Promise<{dialogs:StartupDialog[];bugReporters:BugReporterEntry[]}>{
  const scan=await execute({action:"list",...args,bugReporterDetail:args.bugReporters===true,...(options?.uiaBudgetMs!==undefined&&{uiaBudgetMs:options.uiaBudgetMs})},options);
  return {dialogs:classifyStartupDialogs(scan.dialogs??[]),bugReporters:(scan.bugReporters??[]).map(r=>describeBugReporter(r))};
}
export function createStartupDialogTool(bridge:Pick<UnityBridge,"callTool">,execute:DialogExecutor=executeStartupDialog,platform=process.platform){return async(a:Args):Promise<unknown>=>{
  const action=a.action??"get";
  if(platform!=="win32"||action==="get_policy"||action==="set_policy"){
    if(a.processId!==undefined||a.projectPath!==undefined||a.dialogId!==undefined)throw new Error("Host dialog selectors are Windows-only and cannot select a bridge policy. Select the editor with UNITY_PROJECT_PATH instead.");
    if(action==="dismiss")throw new Error("dismiss closes a Unity Bug Reporter window and is Windows-only.");
    return structuredToolCall(bridge,"manage_dialog",{...a,action:action==="list"?"get":action});
  }
  if(!["get","list","answer","dismiss"].includes(String(action)))throw new Error("Unknown dialog action.");
  if(a.processId!==undefined&&(!Number.isSafeInteger(a.processId)||Number(a.processId)<1))throw new Error("processId must be a positive integer.");
  if(a.projectPath!==undefined&&(typeof a.projectPath!=="string"||!a.projectPath.trim()))throw new Error("Invalid projectPath.");
  const target={processId:a.processId,projectPath:a.projectPath};
  if(typeof a.dialogId==="string"&&a.dialogId.startsWith("bug-reporter:")&&action==="answer")throw new Error("A Unity Bug Reporter is a separate app, not an editor dialog, and has no answer: submitting it uploads its attachments to Unity and is the user's decision. To close it WITHOUT sending, and only when the user asks, use action:\"dismiss\" with this dialogId.");
  if(action==="dismiss"){
    // Explicit and exact: never a guess, never Submit. The user decides; this only closes the window.
    if(typeof a.dialogId!=="string"||!a.dialogId.startsWith("bug-reporter:"))throw new Error("dismiss needs the exact dialogId of a bug reporter from action:\"list\" (bugReporters[].id). It only closes Unity Bug Reporter windows, without sending.");
    const raw=((await execute({action:"list",skipDialogs:true,bugReporters:true,bugReporterDetail:true})).bugReporters??[]).find(x=>describeBugReporter(x).id===a.dialogId);
    if(!raw)throw new Error("That bug reporter is gone or changed (pid/start time). Inspect again with action:\"list\".");
    const r=describeBugReporter(raw);
    if(!raw.windowHandle||raw.windowHandle==="0"||!raw.title)throw new Error("The bug reporter has no readable top-level window; nothing was closed.");
    const closed=await execute({action:"dismiss",expected:{processId:r.processId,startTime:raw.startTime,windowHandle:raw.windowHandle,title:raw.title}});
    return {...closed,dialogId:r.id,discarded:{reportNotSent:true,...(r.reportType&&{reportType:r.reportType}),...(r.crash&&{crash:r.crash}),attachments:r.attachments,note:"The unsent report was discarded. The crash folder (crash.dmp, log copy) and the project logs stay on disk."}};
  }
  const scan=action==="answer"?{dialogs:classifyStartupDialogs((await execute({action:"list",...target})).dialogs??[]),bugReporters:[] as BugReporterEntry[]}:await scanHostState({...target,bugReporters:true},execute);
  const dialogs=scan.dialogs;
  if(action!=="answer"){
    const reporters=scan.bugReporters.filter(r=>reporterMatches(r,a));
    const withReporters=(r:unknown)=>reporters.length>0&&r&&typeof r==="object"&&!Array.isArray(r)?{...r as Args,bugReporters:reporters}:r;
    if(dialogs.length===0&&action==="get"&&a.processId===undefined&&a.projectPath===undefined)try{return withReporters(await structuredToolCall(bridge,"manage_dialog",{action:"get"}));}catch{/* A startup-only process has no bridge. */}
    return {source:"win32-host",present:dialogs.length>0,ambiguous:dialogs.length>1,dialogs,...(dialogs.length===1?dialogs[0]:{}),advice:dialogs.length>1?"Select an inspected dialogId before answering.":undefined,...(reporters.length>0&&{bugReporters:reporters})};
  }
  // Preserve native bridge behavior for editor dialogs the host cannot read.
  // Never let a closed/stale host identity fall through to another target.
  if(dialogs.length===0&&a.processId===undefined&&a.projectPath===undefined&&(a.dialogId===undefined||(typeof a.dialogId==="string"&&!a.dialogId.startsWith("win32-host:"))))return structuredToolCall(bridge,"manage_dialog",a);
  // An explicit button ignores where the default sits (it moves with keyboard focus); key:"default" must match it too.
  const byDefault=a.key==="default";const wanted=typeof a.dialogId==="string"?a.dialogId:undefined;
  const selected=wanted===undefined?dialogs:dialogs.filter(d=>byDefault?d.id===wanted:dialogIdentity(d.id!)===dialogIdentity(wanted));
  if(selected.length!==1){
    // Same window, different content: never press it, but hand back what it shows now so no extra get is needed.
    const window=wanted?.startsWith("win32-host:")?wanted.split(":").slice(0,3).join(":")+":":undefined;
    const same=window?dialogs.filter(d=>d.id!.startsWith(window)):[];
    if(wanted&&same.length===1){const c=same[0];const changed=dialogIdChanges(wanted,c.id!);throw new LocalToolError("DIALOG_CHANGED",`The dialog changed since it was inspected (stale dialogId; changed: ${changed.join(", ")}). Nothing was pressed. Check currentDialogId's title, message and buttons, then answer with it.`,{currentDialogId:c.id,changed,processId:c.processId,title:c.title,message:c.message,buttons:c.buttons.map(b=>({index:b.index,label:b.label,isDefault:b.isDefault})),textComplete:c.textComplete});}
    throw new LocalToolError("DIALOG_NOT_FOUND",wanted?"Dialog target is stale or closed. Inspect again and pass dialogId.":"Dialog target is ambiguous, stale or closed. Inspect again and pass dialogId.");
  }
  const d=selected[0];if(!d.textComplete)throw new Error("Dialog text could not be read completely; no button pressed.");
  const index=chooseDialogButton(d,a);return {...await execute({action:"answer",...target,processId:d.processId,expected:d,buttonIndex:index,checkDefault:byDefault}),dialogId:d.id,requestedButton:d.buttons.find(b=>b.index===index)!.label};
};}
