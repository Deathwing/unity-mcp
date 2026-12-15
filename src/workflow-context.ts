import { isUnityToolDisabled, parseDisabledUnityTools } from "./disabled-tools.js";
import { LocalToolError } from "./error-envelope.js";
export interface WorkflowContext { assertAllowed:(tool:string)=>void; acquire:()=>()=>void; }
export function createWorkflowContext(disabled:ReadonlySet<string>=parseDisabledUnityTools(process.env.UNITY_MCP_DISABLED_TOOLS)):WorkflowContext {
  let occupied=false;
  return {assertAllowed(tool){if(isUnityToolDisabled(tool,disabled))throw new LocalToolError("TOOL_DISABLED",`Tool ${tool} is disabled by UNITY_MCP_DISABLED_TOOLS.`,{tool},{retryable:false});},acquire(){if(occupied)throw new Error("Another asset workflow is running on this server.");occupied=true;return ()=>{occupied=false;};}};
}
