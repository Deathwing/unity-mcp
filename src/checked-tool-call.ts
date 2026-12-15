import { LocalToolError } from "./error-envelope.js";
import type { UnityBridge } from "./unity-bridge.js";
/** Native tools may return structured errors inside a successful bridge envelope. */
export async function checkedToolCall(bridge:Pick<UnityBridge,"callTool">,tool:string,params:Record<string,unknown>={}):Promise<any>{
  const result=await bridge.callTool(tool,params);
  if(result && typeof result==="object" && "error" in result){
    // A tool the project disables stays TOOL_DISABLED (the one real block), not a plain error.
    const {error,code,retryable,...data}=result as Record<string,unknown>;
    if(code==="TOOL_DISABLED")throw new LocalToolError("TOOL_DISABLED",`${tool}: ${String(error)}`,data,{retryable:false});
    throw new Error(`${tool}: ${JSON.stringify(result)}`);
  }
  return result;
}
/** Like checkedToolCall, but the tool's own error keeps its code, retryable flag and fields (manage_dialog's INVALID_ARGS lists the real buttons). */
export async function structuredToolCall(bridge:Pick<UnityBridge,"callTool">,tool:string,params:Record<string,unknown>={}):Promise<any>{
  const result=await bridge.callTool(tool,params);
  if(result && typeof result==="object" && "error" in result){
    const {error,code,retryable,...data}=result as Record<string,unknown>;
    throw new LocalToolError(typeof code==="string"&&code.length>0?code:"TOOL_ERROR",String(error),data,{retryable:retryable===true});
  }
  return result;
}
