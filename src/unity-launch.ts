import {execFile} from "node:child_process";
import {promisify} from "node:util";
import type {ParsedEditorProcess} from "./editor-log.js";
import * as path from "node:path";

export function projectProcess(projectPath:string,processes:readonly ParsedEditorProcess[],platform:NodeJS.Platform=process.platform):ParsedEditorProcess|undefined{
  const normalize=(p:string)=>{const resolved=path.resolve(p).replace(/[\\/]+$/g,"");return platform==="win32"?resolved.toLowerCase():resolved;};
  return processes.find(p=>!p.isWorker&&!p.isHelper&&p.projectPath!==undefined&&normalize(p.projectPath)===normalize(projectPath));
}
// Keep server-only provider credentials out of project scripts and macOS open(1) arguments.
function editorEnvironment(env:NodeJS.ProcessEnv):NodeJS.ProcessEnv{
  return Object.fromEntries(Object.entries(env).filter(([key])=>key.toUpperCase()!=="UNITY_MCP_IMAGE_KEY"));
}
export function mergeUnityEnvironment(env:NodeJS.ProcessEnv,folders:Record<string,string>):NodeJS.ProcessEnv{
  const result=editorEnvironment(env);for(const [key,value] of Object.entries(folders)){const existing=Object.keys(result).find(k=>k.toLowerCase()===key.toLowerCase());if(value&&(!existing||!result[existing]?.trim()))result[existing??key]=value;}return result;
}
let folders:Promise<Record<string,string>>|undefined;
export async function unityLaunchEnvironment(platform:NodeJS.Platform=process.platform,env:NodeJS.ProcessEnv=process.env):Promise<NodeJS.ProcessEnv>{
  if(platform!=="win32")return editorEnvironment(env);
  folders??=(async()=>{
    // MCP hosts sometimes omit profile/AppData variables. UPM then fails
    // with "path must be of type string. Received undefined" before loading.
    const script=`@{USERPROFILE=[Environment]::GetFolderPath('UserProfile');APPDATA=[Environment]::GetFolderPath('ApplicationData');LOCALAPPDATA=[Environment]::GetFolderPath('LocalApplicationData');PROGRAMDATA=[Environment]::GetFolderPath('CommonApplicationData');ALLUSERSPROFILE=[Environment]::GetFolderPath('CommonApplicationData');TEMP=[IO.Path]::GetTempPath();TMP=[IO.Path]::GetTempPath();SystemRoot=[Environment]::GetFolderPath('Windows');windir=[Environment]::GetFolderPath('Windows')} | ConvertTo-Json -Compress`;
    const {stdout}=await promisify(execFile)("powershell.exe",["-NoProfile","-NonInteractive","-EncodedCommand",Buffer.from(script,"utf16le").toString("base64")],{encoding:"utf8",windowsHide:true,timeout:10000});return JSON.parse(stdout.trim()) as Record<string,string>;
  })().catch(error=>{folders=undefined;throw error;});
  return mergeUnityEnvironment(env,await folders);
}

// Unity Hub's own launch flags. With them the editor asks the running Hub for
// its signed-in account over IPC (Asset Store, cloud services); this server
// never sees or passes the session token. Without Hub running they would leave
// the editor waiting for an IPC peer, so they are only added while Hub runs.
export const HUB_LAUNCH_ARGS:readonly string[]=["-useHub","-hubIPC","-cloudEnvironment","production"];
export function editorLaunchArgs(projectPath:string,useHub:boolean):string[]{return["-projectPath",projectPath,...(useHub?HUB_LAUNCH_ARGS:[])];}
/** The .app bundle of a macOS editor binary (…/Unity.app/Contents/MacOS/Unity), or null outside one. */
export function macAppBundle(editorPath:string):string|null{const m=/^(.*\.app)\/Contents\/MacOS\/[^/]+$/.exec(editorPath);return m?m[1]:null;}
// LaunchServices sets these per app; the host's values would mislabel the editor.
const LAUNCH_SERVICES_OWNED=new Set(["__CFBundleIdentifier","XPC_SERVICE_NAME","XPC_FLAGS"]);
/**
 * open(1) arguments that start the editor through LaunchServices, so macOS holds the editor itself responsible
 * (its own Accessibility grant) rather than the app that spawned this server. The environment travels as --env.
 */
export function macOpenArgs(bundle:string,launchArgs:readonly string[],env:NodeJS.ProcessEnv):string[]{
  const vars=Object.entries(editorEnvironment(env)).filter((e):e is [string,string]=>typeof e[1]==="string"&&e[0].length>0&&!e[0].includes("=")&&!LAUNCH_SERVICES_OWNED.has(e[0]));
  return["-n","-a",bundle,...vars.flatMap(([k,v])=>["--env",`${k}=${v}`]),"--args",...launchArgs];
}
/**
 * The editor open(1) just started, in `ps -axww -o pid=,ppid=,args=` output: a process launchd parents (ppid 1)
 * running the editor's executable (LaunchServices may report the bundle under its real path) with exactly these
 * arguments, absent from the listing taken before the launch.
 */
export function findOpenedMacEditor(psOut:string,editorPath:string,launchArgs:readonly string[],before:ReadonlySet<number>):number|null{
  const exe=`.app/Contents/MacOS/${path.posix.basename(editorPath)} `;
  const args=launchArgs.join(" ");
  for(const line of psOut.split("\n")){
    const m=/^\s*(\d+)\s+(\d+)\s+(.*)$/.exec(line);
    if(!m||Number(m[2])!==1||before.has(Number(m[1])))continue;
    const at=m[3].indexOf(exe);
    if(at<0)continue;
    const rest=m[3].slice(at+exe.length);
    if(rest===args||rest.startsWith(args+" "))return Number(m[1]);
  }
  return null;
}
export function hubProcessQuery(platform:NodeJS.Platform):{file:string;args:string[];matches:(stdout:string)=>boolean}{
  if(platform==="win32")return{file:"tasklist",args:["/FI","IMAGENAME eq Unity Hub.exe","/FO","CSV","/NH"],matches:out=>/"Unity Hub\.exe"/i.test(out)};
  return{file:"ps",args:["-axww","-o","comm="],matches:out=>out.split(/\r?\n/).some(line=>/(^|\/)(Unity Hub|unityhub)(\.AppImage)?$/i.test(line.trim()))};
}
export async function isUnityHubRunning(platform:NodeJS.Platform=process.platform):Promise<boolean>{
  const query=hubProcessQuery(platform);
  try{const {stdout}=await promisify(execFile)(query.file,query.args,{encoding:"utf8",windowsHide:true,timeout:5000});return query.matches(stdout);}catch{return false;}
}
