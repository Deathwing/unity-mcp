import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import type { UnityBridge } from "./unity-bridge.js";
import { checkedToolCall } from "./checked-tool-call.js";
import { createWorkflowContext, type WorkflowContext } from "./workflow-context.js";
import { LocalToolError } from "./error-envelope.js";
export const ASSET_TRANSACTION_TOOL: Tool = {
  name:"unity_asset_transaction",
  description:"Checkpoint a reviewed sequence of asset and guarded prefab edits. Optional sceneChanges apply last as one Undo group. Dry runs preview the checkpoint and scene revisions. Asset arguments are checked during execution. Pause concurrent asset edits. On failure check rollback and recovery details.",
  inputSchema:{type:"object",required:["operations"],properties:{
    label:{type:"string"}, dryRun:{type:"boolean"},
    sceneChanges:{type:"array",minItems:1,maxItems:64,description:"Reviewed scene_session changes {handle,expectedRevision,active}.",items:{type:"object"}},
    operations:{type:"array",minItems:1,maxItems:100,items:{type:"object",required:["tool","params"],properties:{tool:{type:"string"},params:{type:"object"}}}}
  }},
};
// Only operations whose complete disk write set is the selected single asset are eligible.
const writes:Record<string,Record<string,string>>={
  manage_shader_graph:{create:"path",create_subgraph:"path",create_material:"path",edit_graph:"asset",set_property_default:"asset"},
  manage_vfx_graph:{create_asset:"path",create_subgraph:"path",edit_graph:"asset"},
  manage_animation:{create_controller:"assetPath",create_clip:"assetPath",set_curve:"assetPath",remove_curve:"assetPath",add_event:"assetPath",remove_event:"assetPath",set_events:"assetPath",add_layer:"assetPath",update_layer:"assetPath",remove_layer:"assetPath",add_state_machine:"assetPath",add_parameter:"assetPath",add_state:"assetPath",set_default_state:"assetPath",add_transition:"assetPath",create_blend_tree:"assetPath",create_override_controller:"path",set_overrides:"assetPath"},
  manage_timeline:{create:"assetPath",add_track:"assetPath",update_track:"assetPath",remove_track:"assetPath",add_clip:"assetPath",update_clip:"assetPath",remove_clip:"assetPath",create_signal:"signal",add_signal:"assetPath",update_signal:"assetPath",remove_signal:"assetPath"},
  manage_animation_import:{configure:"assetPath",bake_clip:"path"},
};
function isAssetFile(value:unknown):value is string {
  if(typeof value!=="string"||!value.startsWith("Assets/")||/[\\:\x00-\x1f]/.test(value))return false;
  const segments=value.split("/");
  return segments.every(segment=>segment.length>0 && !/[. ]$/.test(segment))
    && /^.+\.[^.]+$/.test(segments[segments.length-1]);
}
export function createAssetTransaction(bridge:UnityBridge,context:WorkflowContext=createWorkflowContext()) {
  let busy=false;
  return async(args:Record<string,unknown>):Promise<unknown>=>{
    if(busy)throw new Error("An asset transaction is already running on this server.");
    if(!Array.isArray(args.operations)||!args.operations.length||args.operations.length>100)throw new Error("operations must contain 1–100 objects.");
    const operations=args.operations.map((raw:unknown)=>{
      if(!raw||typeof raw!=="object")throw new Error("Invalid operation.");const op=raw as any;
      const tool=typeof op.tool==="string"?op.tool.replace(/^unity_/,""):"";const params=op.params;
      if(!params||typeof params!=="object"||Array.isArray(params))throw new Error("Operation params required.");
      if(tool==="guarded_edit" && params.action==="edit") {
        const path=params.target?.prefabPath;
        if(!isAssetFile(path)||!path.toLowerCase().endsWith(".prefab")||
          !/^[0-9a-f]{64}$/i.test(params.expectedPrefabSha256??"")||typeof params.expectedTargetId!=="string"||!params.expectedTargetId)
          throw new Error("Use a reviewed prefab edit with expectedPrefabSha256 and expectedTargetId from guarded_edit inspect.");
        return {tool,params,path};
      }
      const field=Object.hasOwn(writes,tool)&&Object.hasOwn(writes[tool],params.action)?writes[tool][params.action]:undefined;
      if(!field||!isAssetFile(params[field]))throw new Error("Transaction requires allowlisted authoring actions with explicit Assets/file.ext paths.");
      if(params.assignTo||params.camera)throw new Error("Scene bindings are outside disk checkpoint recovery; apply them separately.");
      return {tool,params,path:params[field] as string};
    });
    context.assertAllowed("manage_asset_checkpoint");for(const op of operations)context.assertAllowed(op.tool);
    const sceneChanges=args.sceneChanges;
    if(sceneChanges!==undefined) {
      context.assertAllowed("scene_session");
      if(!Array.isArray(sceneChanges)||!sceneChanges.length||sceneChanges.length>64)throw new Error("Provide 1–64 reviewed scene changes.");
    }
    const release=context.acquire();busy=true;let checkpoint:string|undefined;
    try {
      const paths=[...new Set(operations.map(op=>op.path))];
      const scenePreview=sceneChanges===undefined?undefined:await checkedToolCall(bridge,"scene_session",{action:"apply",dryRun:true,changes:sceneChanges});
      const snapshot=await checkedToolCall(bridge,"manage_asset_checkpoint",{action:"create",paths,label:args.label??"Asset transaction",dryRun:args.dryRun===true});
      if(args.dryRun===true)return {dryRun:true,paths,operations:operations.map(op=>({tool:op.tool,action:op.params.action})),checkpointPreview:snapshot,scenePreview};
      checkpoint=snapshot.checkpoint;if(typeof checkpoint!=="string")throw new Error("Checkpoint creation failed.");
      const results=[];for(const op of operations)results.push(await checkedToolCall(bridge,op.tool,op.params));
      if(sceneChanges===undefined)return {success:true,checkpoint,results};
      let scene:unknown;
      try {
        scene=await bridge.callTool("scene_session",{action:"apply",changes:sceneChanges});
      }catch(error) {
        // A dropped reply cannot tell us whether the final scene step ran. Never repeat it or assume rollback.
        return {success:false,checkpoint,results,resultKnown:false,rolledBack:false,
          error:"Scene outcome unknown. Inspect scene revisions and the asset checkpoint before recovering. "+String(error)};
      }
      if(!scene||typeof scene!=="object"||!("applied" in scene)) {
        if(scene&&typeof scene==="object"&&"error" in scene)throw new Error("Scene edit failed: "+String(scene.error));
        return {success:false,checkpoint,results,resultKnown:false,rolledBack:false,error:"No scene receipt. Verify the scene before recovery."};
      }
      return {success:true,checkpoint,results,scene};
    }catch(error){
      if(!checkpoint)throw error;
      // A structured failure (TOOL_DISABLED from the editor's disabledTools) keeps its code, retryable flag and fields.
      const structured=error instanceof LocalToolError?{code:error.code,retryable:error.retryable,...error.data}:{};
      const message=error instanceof LocalToolError?error.message:String(error);
      try{const restored=await checkedToolCall(bridge,"manage_asset_checkpoint",{action:"restore",checkpoint,confirm:true});return {success:false,...structured,error:message,checkpoint,rolledBack:true,restored};}
      catch(rollback){
        const text=`Asset transaction failed: ${message}; rollback failed: ${rollback}; recovery checkpoint=${checkpoint}`;
        if(error instanceof LocalToolError)throw new LocalToolError(error.code,text,{...error.data,checkpoint,rolledBack:false},{retryable:false});
        throw new Error(text);
      }
    }finally{busy=false;release();}
  };
}
