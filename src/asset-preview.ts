import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import type { UnityBridge } from "./unity-bridge.js";
import { checkedToolCall } from "./checked-tool-call.js";
import { createWorkflowContext, type WorkflowContext } from "./workflow-context.js";
import { randomUUID } from "node:crypto";

export const PREVIEW_ASSET_TOOL: Tool = {
  name: "unity_preview_asset",
  description: "Validate and preview a Shader/Material, AnimationClip or VFX asset in a temporary additive scene. Animation clips must have bindings applicable to the preview sphere; empty, humanoid or incompatible clips return NOT_SUPPORTED. Collects graph/compile diagnostics, samples or runs the asset, captures visible contribution and optional profiler counters, then restores play mode, auto-tick, background and scene state. VFX needs playMode:true (runs the loaded project's scripts). Starts only in stable edit mode. Editor performance is contextual, not an isolated GPU benchmark.",
  inputSchema: { type: "object", required: ["asset", "outputPath"], properties: {
    asset: { type: "string" }, outputPath: { type: "string", description: "PNG output path." },
    playMode: { type: "boolean", default: false }, time: { type: "number", minimum: 0, maximum: 30, default: 1 },
    width: { type: "integer", minimum: 1, maximum: 4096, default: 640 }, height: { type: "integer", minimum: 1, maximum: 4096, default: 360 },
    performance: { type: "boolean", default: false }, frames: { type: "integer", minimum: 1, maximum: 300, default: 15 },
  } },
};
type Args = Record<string, unknown>;
const delay = (ms: number) => new Promise<void>(resolve => setTimeout(resolve, ms));
export function createAssetPreview(bridge: UnityBridge,context:WorkflowContext=createWorkflowContext()) {
  let busy = false;
  return async (args: Args): Promise<unknown> => {
    if (busy) throw new Error("Another asset preview is running on this server.");
    for (const key of ["asset", "outputPath"]) if (typeof args[key] !== "string" || !(args[key] as string).trim()) throw new Error(`${key} is required.`);
    const time = args.time ?? 1, frames = args.frames ?? 15, width = args.width ?? 640, height = args.height ?? 360;
    for (const [key, value, max] of [["time", time, 30], ["frames", frames, 300], ["width", width, 4096], ["height", height, 4096]] as const)
      if (typeof value !== "number" || !Number.isFinite(value) || value < (key === "time" ? 0 : 1) || value > max || key !== "time" && !Number.isInteger(value)) throw new Error(`Invalid ${key}.`);
    const call = (name: string, params: Args = {}) => {context.assertAllowed(name);return checkedToolCall(bridge,name,params);};
    const settle = async (playing: boolean) => { for (let i=0;i<90;i++) { const state=await call("manage_editor",{action:"is_playing"}); if(state.isPlaying===playing && !state.inTransition)return;await delay(500); } throw new Error("Play transition timed out."); };
    for(const tool of ["manage_editor","asset_preview","read_console","capture_ab",...(args.performance===true?["manage_profiler"]:[])])context.assertAllowed(tool);
    const release=context.acquire();busy = true;
    let preview: any, tick: any, playRequested = false;
    const cleanupErrors: string[] = [];
    let result: any;
    let primaryFailure: unknown;
    try {
      const state = await call("manage_editor",{action:"get_state"});
      if(state.isPlaying || state.inTransition || state.compilationFailed) throw new Error("Preview requires stable edit mode with no C# compile errors.");
      const before = await call("read_console",{filter:"error",count:100});
      const inspected=await call("asset_preview",{action:"inspect",asset:args.asset});
      context.assertAllowed(inspected.kind==="shader"?"manage_shader_graph":inspected.kind==="vfx"?"manage_vfx_graph":"manage_animation");
      if(inspected.kind==="vfx" && args.playMode!==true)throw new Error("VFX preview requires playMode:true for reliable GPU simulation.");
      preview={...inspected,token:randomUUID().replaceAll("-","")};
      preview = await call("asset_preview",{action:"begin",asset:args.asset,token:preview.token});
      if(preview.kind==="vfx" && args.playMode!==true) throw new Error("VFX preview requires playMode:true for reliable GPU simulation.");
      const diagnostics = preview.kind==="shader" ? await call("manage_shader_graph",{action:"shader_info",shader:args.asset}) : preview.kind==="vfx" ? await call("manage_vfx_graph",{action:"get_graph",asset:args.asset}) : await call("manage_animation",{action:"get_clip_info",assetPath:args.asset});
      tick=await call("manage_editor",{action:"get_auto_tick"});
      await call("manage_editor",{action:"set_auto_tick",mode:"always",intervalMs:16});
      if(args.playMode===true) {playRequested=true;await call("manage_editor",{action:"play"});await settle(true);await call("asset_preview",{action:"background",token:preview.token});}
      if(preview.kind==="animation")await call("asset_preview",{action:"sample",token:preview.token,time});
      if(preview.kind==="vfx") {await call("manage_vfx_graph",{action:"play",target:preview.target});await delay((time as number)*1000);}
      const capture = await call("capture_ab",{target:preview.target,camera:preview.camera,mode:"hide",output:"with",width,height,outputPath:args.outputPath,includeInlineImage:false});
      const performance = args.performance===true ? await call("manage_profiler",{action:"counters",frames,timeoutSeconds:30}) : null;
      const runtime = preview.kind==="vfx" ? await call("manage_vfx_graph",{action:"get_info",target:preview.target}) : null;
      const after = await call("read_console",{filter:"error",count:100,session:before.session,afterIndex:before.lastIndex});
      const reasons=[...(diagnostics.hasErrors?["Shader compilation failed."]:[]),...(after.entries?.length?["Preview logged errors; inspect console evidence."]:[]),...(!capture.visible?["Asset contributed no visible pixels."]:[])];
      result={asset:args.asset,kind:preview.kind,diagnostics,capture,performance,runtime,console:after,priorConsole:before,visible:capture.visible,validation:{passed:reasons.length===0,reasons},context:"Additive preview; other loaded scenes may execute during play mode."};
    } catch(error) {primaryFailure=error;throw error;} finally {
      // Every restoration is attempted even if another cleanup step fails.
      if(playRequested) try {await call("manage_editor",{action:"stop"});await settle(false);}catch(error){cleanupErrors.push(`play mode: ${error}`);}
      if(preview)try {await call("asset_preview",{action:"end",token:preview.token});}catch(error){cleanupErrors.push(`scene/background: ${error}; recovery token=${preview.token}`);}
      if(tick)try {await call("manage_editor",{action:"set_auto_tick",mode:tick.mode,intervalMs:tick.intervalMs});}catch(error){cleanupErrors.push(`auto tick: ${error}`);}
      busy=false;release();
      if(cleanupErrors.length)throw new Error(`${primaryFailure ? `Preview failed: ${primaryFailure}; ` : ""}Preview restoration failed: ${cleanupErrors.join("; ")}`);
    }
    return {...result,restored:true};
  };
}
