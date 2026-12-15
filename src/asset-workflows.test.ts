import "./test-temp.js";
import assert from "node:assert/strict";
import test from "node:test";
import type { UnityBridge } from "./unity-bridge.js";
import { createAssetTransaction } from "./asset-transaction.js";
import { createAssetPreview } from "./asset-preview.js";
import { createWorkflowContext } from "./workflow-context.js";
import { checkedToolCall } from "./checked-tool-call.js";
import { LocalToolError } from "./error-envelope.js";

const operation={tool:"manage_animation",params:{action:"create_clip",assetPath:"Assets/Test.anim"}};
test("noncanonical checkpoint paths fail before any Editor dispatch",async()=>{
  let calls=0;
  const workflow=createAssetTransaction(fake(()=>{calls++;return {};}));
  for(const prefix of ["Assets/../","Assets/sub/../","Assets//","Assets/./","Assets/.. /","Assets/sub\\","Assets/c:"]) {
    const guarded={tool:"guarded_edit",params:{action:"edit",target:{prefabPath:prefix+"Bridge.prefab"},expectedTargetId:"bound",expectedPrefabSha256:"f".repeat(64)}};
    await assert.rejects(workflow({operations:[operation,guarded]}),/reviewed prefab/);
    await assert.rejects(workflow({operations:[{...operation,params:{...operation.params,assetPath:prefix+"clip.anim"}}]}),/explicit Assets/);
  }
  assert.equal(calls,0);
});
test("scene changes run last, known conflicts roll back assets, unknown outcomes never replay",async()=>{
  for(const mode of ["success","stale","disconnected"]) {
    const calls:string[]=[];
    const workflow=createAssetTransaction(fake((tool,p)=>{
      calls.push(tool+":"+p.action+(p.dryRun?"?":""));
      if(tool==="manage_asset_checkpoint")return {checkpoint:"snapshot"};
      if(tool==="scene_session"&&!p.dryRun) {
        if(mode==="disconnected")throw new Error("offline");
        if(mode==="stale")return {error:"stale"};
        return {applied:true};
      }
      return {applied:false};
    }));
    const guarded={tool:"guarded_edit",params:{action:"edit",target:{prefabPath:"Assets/Bridge.prefab"},expectedTargetId:"bound",expectedPrefabSha256:"f".repeat(64)}};
    const result=await workflow({operations:[operation,guarded],sceneChanges:[{}]}) as any;
    assert.equal(result.success,mode==="success");
    assert.equal(result.checkpoint,"snapshot");
    if(mode==="disconnected")assert.equal(result.resultKnown,false);
    assert.deepEqual(calls,["scene_session:apply?","manage_asset_checkpoint:create","manage_animation:create_clip","guarded_edit:edit","scene_session:apply",
      ...(mode==="stale"?["manage_asset_checkpoint:restore"]:[])]);
  }
});
function fake(handler:(tool:string,params:any)=>Promise<any>|any){return {callTool:handler} as unknown as UnityBridge;}
test("transaction refuses disabled constituent tools before checkpoint writes",async()=>{
  let calls=0;const workflow=createAssetTransaction(fake(()=>{calls++;}),createWorkflowContext(new Set(["unity_manage_animation"])));
  await assert.rejects(workflow({operations:[operation]}),(error:unknown)=>error instanceof LocalToolError&&error.code==="TOOL_DISABLED"&&!error.retryable&&/disabled/.test(error.message));assert.equal(calls,0);
});
test("an editor TOOL_DISABLED answer stays TOOL_DISABLED through a composite tool",async()=>{
  const bridge=fake(()=>({error:"Tool unity_manage_animation is disabled for this project by disabledTools in ProjectSettings/UnityMCP.json.",code:"TOOL_DISABLED",retryable:false,tool:"manage_animation"}));
  await assert.rejects(checkedToolCall(bridge,"manage_animation",{}),(error:unknown)=>error instanceof LocalToolError&&error.code==="TOOL_DISABLED"&&error.data.tool==="manage_animation");
  const other=fake(()=>({error:"boom",code:"INVALID_ARGS"}));
  await assert.rejects(checkedToolCall(other,"manage_animation",{}),(error:unknown)=>!(error instanceof LocalToolError)&&/INVALID_ARGS/.test(String(error)));
});
test("preview refuses disabled capture before creating a scene",async()=>{
  let calls=0;const workflow=createAssetPreview(fake(()=>{calls++;}),createWorkflowContext(new Set(["unity_capture_ab"])));
  await assert.rejects(workflow({asset:"Assets/Test.shadergraph",outputPath:"test.png"}),/disabled/);assert.equal(calls,0);
});
test("transaction rolls back native structured errors and releases the workflow lease",async()=>{
  const calls:string[]=[];const context=createWorkflowContext();const workflow=createAssetTransaction(fake((tool,p)=>{
    calls.push(`${tool}:${p.action}`);if(p.action==="create")return {checkpoint:"recovery"};if(tool==="manage_animation")return {error:"invalid curve",code:"INVALID_ARGS"};return {restored:"recovery"};
  }),context);
  const result=await workflow({operations:[operation]}) as any;
  assert.equal(result.success,false);assert.equal(result.rolledBack,true);assert.equal(result.checkpoint,"recovery");
  assert.deepEqual(calls,["manage_asset_checkpoint:create","manage_animation:create_clip","manage_asset_checkpoint:restore"]);
  const release=context.acquire();release();
});
test("an editor TOOL_DISABLED answer after the checkpoint rolls back and stays TOOL_DISABLED",async()=>{
  const disabled={error:"Tool unity_manage_animation is disabled for this project by disabledTools in ProjectSettings/UnityMCP.json.",code:"TOOL_DISABLED",retryable:false,tool:"manage_animation"};
  const workflow=createAssetTransaction(fake((tool,p)=>{if(p.action==="create")return {checkpoint:"recovery"};if(tool==="manage_animation")return disabled;return {restored:"recovery"};}));
  const result=await workflow({operations:[operation]}) as any;
  assert.deepEqual([result.success,result.code,result.retryable,result.tool,result.rolledBack,result.checkpoint],[false,"TOOL_DISABLED",false,"manage_animation",true,"recovery"]);
  assert.match(result.error,/^manage_animation: Tool unity_manage_animation is disabled/);
  const failedRollback=createAssetTransaction(fake((tool,p)=>{if(p.action==="create")return {checkpoint:"keep-me"};if(tool==="manage_animation")return disabled;return {error:"disk locked"};}));
  await assert.rejects(failedRollback({operations:[operation]}),(error:unknown)=>error instanceof LocalToolError&&error.code==="TOOL_DISABLED"&&error.data.checkpoint==="keep-me"&&/rollback failed.*disk locked/.test(error.message));
});
test("failed rollback preserves the recovery checkpoint in the error",async()=>{
  const workflow=createAssetTransaction(fake((tool,p)=>{if(p.action==="create")return {checkpoint:"keep-me"};if(tool==="manage_animation")return {error:"primary"};return {error:"disk locked"};}));
  await assert.rejects(workflow({operations:[operation]}),/primary.*disk locked.*recovery checkpoint=keep-me/);
});
test("shared lease prevents a preview while a transaction is in flight",async()=>{
  let resume!:(result:any)=>void;const pending=new Promise(resolve=>{resume=resolve;});const context=createWorkflowContext();
  const transaction=createAssetTransaction(fake(()=>pending),context);const running=transaction({operations:[operation],dryRun:true});
  const preview=createAssetPreview(fake(()=>{throw new Error("must not call Unity");}),context);
  await assert.rejects(preview({asset:"Assets/Test.anim",outputPath:"test.png"}),/Another asset workflow/);
  resume({dryRun:true});await running;
});
test("preview attempts scene and tick restoration after capture failure, preserving all errors",async()=>{
  const cleanup:string[]=[];
  const preview=createAssetPreview(fake((tool,p)=>{
    if(tool==="manage_editor"&&p.action==="get_state")return {isPlaying:false};
    if(tool==="read_console")return {session:0,lastIndex:-1,entries:[]};
    if(tool==="asset_preview"&&p.action==="inspect")return {kind:"animation"};
    if(tool==="asset_preview"&&p.action==="begin")return {kind:"animation",token:p.token,target:"subject",camera:"camera"};
    if(tool==="manage_editor"&&p.action==="get_auto_tick")return {mode:"auto",intervalMs:16};
    if(tool==="capture_ab")throw new Error("capture failed");
    if(tool==="asset_preview"&&p.action==="end"){cleanup.push("scene");throw new Error("scene close failed");}
    if(tool==="manage_editor"&&p.action==="set_auto_tick"&&p.mode==="auto")cleanup.push("tick");
    return {};
  }));
  await assert.rejects(preview({asset:"Assets/Test.anim",outputPath:"test.png"}),/capture failed.*scene close failed/);assert.deepEqual(cleanup,["scene","tick"]);
});
