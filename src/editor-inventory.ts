import path from "node:path";
import { listUnityProcessesCached, parseEditorProcess } from "./editor-log.js";

export const instancesUri = "unity://server/instances";

// Only publish identity and whether it is the requested project. Cross-project
// logs, executable names, credentials and OS command lines stay local.
export async function editorInventory(scope?: string, list = listUnityProcessesCached) {
	const normalize = (p:string) => process.platform === "win32" ? path.resolve(p).toLowerCase() : path.resolve(p);
	const editors = (await list()).map(parseEditorProcess).filter(e=>!e.isHelper && !e.isWorker)
		.sort((a,b)=>a.pid-b.pid);
	return {
		total:editors.length, truncated:editors.length>64,
		instances:editors.slice(0,64).map(e=>({
			pid:e.pid, startTimeMs:e.startTimeMs,
			matchesScope:scope && e.projectPath && path.isAbsolute(e.projectPath) ? normalize(scope)===normalize(e.projectPath) : null,
		})),
	};
}
