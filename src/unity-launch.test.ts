import "./test-temp.js";
import assert from "node:assert/strict";
import test from "node:test";
import {projectProcess,mergeUnityEnvironment,unityLaunchEnvironment,editorLaunchArgs,hubProcessQuery,HUB_LAUNCH_ARGS,macAppBundle,macOpenArgs,findOpenedMacEditor} from "./unity-launch.js";
test("startup process detection prevents a duplicate without port or lock files",()=>{const result=projectProcess("/project/TEST/",[{pid:12,projectPath:"/project/test",isWorker:false,isHelper:false}],"win32");assert.equal(result?.pid,12);});
test("case-sensitive projects remain distinct off Windows",()=>{assert.equal(projectProcess("/project/TEST",[{pid:12,projectPath:"/project/test",isWorker:false,isHelper:false}],"linux"),undefined);});
test("import workers, helpers and other projects do not block launching",()=>{assert.equal(projectProcess("/project/test",[{pid:1,projectPath:"/project/test",isWorker:true,isHelper:false},{pid:2,projectPath:"/project/test",isWorker:false,isHelper:true},{pid:3,projectPath:"/project/test2",isWorker:false,isHelper:false}]),undefined);});
test("Unity environment recovers absent profile variables and preserves custom values",()=>{const input={appdata:"custom",PATH:"path",TOKEN:"private",TEMP:""};const result=mergeUnityEnvironment(input,{APPDATA:"default",LOCALAPPDATA:"local",TEMP:"temp",ALLUSERSPROFILE:"data"});assert.equal(result.appdata,"custom");assert.equal(result.APPDATA,undefined);assert.equal(result.LOCALAPPDATA,"local");assert.equal(result.TEMP,"temp");assert.equal(result.TOKEN,"private");assert.equal(input.TEMP,"");});
test("the image provider key stays out of Unity environments and macOS launch arguments",async()=>{
  const env={PATH:"bin",UNITY_MCP_IMAGE_KEY:"secret",Unity_Mcp_Image_Key:"other"};
  assert.deepEqual(mergeUnityEnvironment(env,{TEMP:"tmp"}),{PATH:"bin",TEMP:"tmp"});
  for(const platform of ["linux","darwin"] as const)
    assert.deepEqual(await unityLaunchEnvironment(platform,env),{PATH:"bin"});
  assert.deepEqual(macOpenArgs("Unity.app",[],env),["-n","-a","Unity.app","--env","PATH=bin","--args"]);
  assert.equal(env.UNITY_MCP_IMAGE_KEY,"secret");
});
test("non-Windows launch preserves environment without invoking PowerShell",async()=>{const env={HOME:"/test"};assert.deepEqual(await unityLaunchEnvironment("linux",env),env);});
test("editors launch through Hub's sign-in only while Hub runs",()=>{assert.deepEqual(editorLaunchArgs("C:/p",true),["-projectPath","C:/p","-useHub","-hubIPC","-cloudEnvironment","production"]);assert.deepEqual(editorLaunchArgs("C:/p",false),["-projectPath","C:/p"]);assert.ok(!HUB_LAUNCH_ARGS.some(a=>/token|session/i.test(a)),"the session token is never passed by this server");});
test("Hub detection reads the process list per platform",()=>{const win=hubProcessQuery("win32");assert.equal(win.file,"tasklist");assert.ok(win.matches('"Unity Hub.exe","123","Console","6","100.000 K"'));assert.ok(!win.matches("INFO: No tasks are running which match the specified criteria."));const mac=hubProcessQuery("darwin");assert.ok(mac.matches("/sbin/launchd\n/Applications/Unity Hub.app/Contents/MacOS/Unity Hub\n"));assert.ok(!mac.matches("/Applications/Unity/Hub/Editor/6000.6.4f1/Unity.app/Contents/MacOS/Unity\n"));assert.ok(hubProcessQuery("linux").matches("/opt/unityhub/unityhub\n"));});
const MAC_EDITOR="/Applications/Unity/Hub/Editor/6000.6.4f1/Unity.app/Contents/MacOS/Unity";
test("macOS launches name the editor's app bundle",()=>{assert.equal(macAppBundle(MAC_EDITOR),"/Applications/Unity/Hub/Editor/6000.6.4f1/Unity.app");assert.equal(macAppBundle("/opt/unity/Editor/Unity"),null);assert.equal(macAppBundle("C:/U/Unity.exe"),null);});
test("open(1) gets a new instance, the environment as --env and the editor's own arguments",()=>{
  const args=macOpenArgs("/A/Unity.app",["-projectPath","/p/My Game"],{PATH:"/usr/bin",UNITY_MCP_NATIVE_DIALOGS:"1",__CFBundleIdentifier:"com.host.app",XPC_SERVICE_NAME:"host",XPC_FLAGS:"0x0",EMPTY:"",GONE:undefined});
  assert.deepEqual(args,["-n","-a","/A/Unity.app","--env","PATH=/usr/bin","--env","UNITY_MCP_NATIVE_DIALOGS=1","--env","EMPTY=","--args","-projectPath","/p/My Game"],"the host's LaunchServices identity stays behind");
});
test("the opened editor is the new launchd child running exactly the launch arguments",()=>{
  const launch=["-projectPath","/p/My Game","-useHub"];
  const ps=[
    "  101     1 "+MAC_EDITOR+" -projectPath /p/My Game -useHub",
    "  202  4242 "+MAC_EDITOR+" -projectPath /p/My Game -useHub",
    "  303     1 "+MAC_EDITOR+" -projectPath /p/My Game Two -useHub",
    "  404     1 /Volumes/Fast/Hub/Editor/6000.6.4f1/Unity.app/Contents/MacOS/Unity -projectPath /p/My Game -useHub -psn_0_123",
    "  505   404 "+MAC_EDITOR+" -projectPath /p/My Game -useHub -batchMode -name AssetImportWorker0",
  ].join("\n");
  assert.equal(findOpenedMacEditor(ps,MAC_EDITOR,launch,new Set([101])),404,"not the earlier editor, not a child of another process, not another project; the real bundle path may differ");
  assert.equal(findOpenedMacEditor(ps,MAC_EDITOR,launch,new Set([101,404])),null);
  assert.equal(findOpenedMacEditor(ps,MAC_EDITOR,launch,new Set()),101);
});
