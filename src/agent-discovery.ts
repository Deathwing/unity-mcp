import { workflowGuidance } from "./workflow-guidance.js";
import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import type { UnityBridge } from "./unity-bridge.js";
import { z } from "zod";
import { canonicalMemoryProject, readMemoryFile } from "./project-memory-index.js";
import { canonicalUnityToolName, isUnityToolDisabled } from "./disabled-tools.js";
import { discoveryIntent, tagsForLocalTool, summarizeToolDescription } from "./tool-catalog.js";
import { toolSchema } from "./player-scenario.js";

const input = z.strictObject({
	task:z.string().trim().min(1).max(400),
	guide:z.boolean().default(true),
	limit:z.int().min(1).max(12).default(5),
});
export const RECOMMEND_TOOL: Tool = {
	name:"unity_recommend",
	description:"Plan a task with ranked tools, prerequisites and ordered examples for supported workflows. guide:false returns rankings only.",
	inputSchema:toolSchema(input),
};

// Terms add context for symptoms that do not appear in exact tool names.
const hints: Record<string,string> = {
	manage_input_actions:"key bindings controls rebind inputactions composite",
	navigation:"navmesh bake walkable pathfinding route links",
	change_review:"rollback review saved files diff restore selective changed",
	player_journey:"icons artwork badge template matching screen checkpoints",
	project_memory:"coverage opencover changed lines tests",
	flight_recorder:"intermittent crash incident",
	team:"claim reserve shared reservation multi agent",
	repair:"missing broken fix inactive restore bridge button unclickable disabled listener",
	project_context:"symbols classes source references git history documentation unresolved guid",
	game_explorer:"autonomous exploration learn blocked goal gameplay replay routes movement keys adapter free proximity",
	multiplayer_playmode:"mppm virtual host client scenario play mode",
	editor_peers:"clone parrelsync virtual tag mppm peer player",
	blender:"fbx armature rig skinned mesh animation",
	asset_generate:"procedural seamless tileable texture sprite normal map sound wav",
	asset_provider:"generate png image provider prompt quote",
	design_import:"figma constraints sprite responsive layout photoshop psd layers hug fill",
	play_agent:"autonomous exploration goal stuck collectible portal",
	scene_session:"watch changes subscribe object identity reload handle",
	scene_query:"filter join follow references serialized components objects",
	scene_query_edit:"bulk serialized field update scriptableobject assets materials renderer collider guarded preview undo",
	trace_ui_events:"runtime events actual execution callback duration delivery click thrown",
	retarget_animation:"animation clip rig bone skeleton path mapping curves",
	trace_uitk:"ui toolkit uidocument panel hit blocker callback ancestor source",
	game_view:"aspect ratio resolution simulator device rotate orientation restore",
	record:"analyze recording motion freezes flicker compare frames",
	manage_profiler:"record recording capture frame frames timing budget gameplay profiler marker allocation allocations stutter stuttering hitch hitches fps",
	analyze_profiler:"profile profiling gameplay frame frames marker markers timing spikes allocation allocations gc p95 budget compare stutter stuttering hitch hitches fps",
	activity_history:"recent calls slow errors blocked session history duration job response size budget latency p95",
	workflow:"lease cooperate coordinate resume report evidence",
	level_builder:"islands platform cave procedural road bridge build spline rail camera path",
	pixel_history:"renderdoc gpu shader depth pixel draw rejected capture",
	scene_perception:"visible hidden occlusion line sight camera",
	optimize:"performance shadow rendering faster",
	soak:"disconnect reconnect reduced motion timing gamepad repeated controller",
	replay:"rewind divergence recorded gameplay compare",
	build_matrix:"size growth budget release artifacts",
	quest_graph:"dialogue narrative route unreachable softlock",
};
const deps:Record<string,string> = {
	multiplayer_playmode:"com.unity.multiplayer.playmode",
	manage_cinemachine:"com.unity.cinemachine", manage_timeline:"com.unity.timeline",
	manage_shader_graph:"com.unity.shadergraph", manage_vfx_graph:"com.unity.visualeffectgraph",
	manage_probuilder:"com.unity.probuilder", manage_addressables:"com.unity.addressables",
	tilemap_authoring:"com.unity.2d.tilemap", localization:"com.unity.localization",
	navigation:"com.unity.ai.navigation", manage_input_actions:"com.unity.inputsystem", npc_lab:"com.unity.ai.navigation", manage_ugui:"com.unity.ugui",
};
const skip = new Set("i the and a an with in of how to for my on or are is do can help me what unity mcp using want from this that project".split(" "));
const words = (s:string) => s.toLowerCase().split(/[^a-z0-9]+/).filter(w=>w && !skip.has(w));
const registry = z.object({tools:z.array(z.object({name:z.string().max(120), description:z.string().optional(), inputSchema:z.unknown().optional(), tags:z.array(z.string()).optional()})).max(2048)});
type Bridge = Pick<UnityBridge,"isConnected"|"listTools"|"scopeProject"|"scopeReleasedHold"> & Partial<Pick<UnityBridge,"send">>;

export async function recommend(args:unknown, project:string, local:Tool[], bridge:Bridge, disabled:ReadonlySet<string>, signal?:AbortSignal) {
	const {task,limit,guide}=input.parse(args);
	const root=await canonicalMemoryProject(project);
	let declared:Set<string>|undefined;
	try {
		const manifest=JSON.parse((await readMemoryFile(root,"Packages/manifest.json",1024*1024,signal)).toString().replace(/^\uFEFF/,""));
		if (manifest.dependencies && typeof manifest.dependencies==="object") declared=new Set(Object.keys(manifest.dependencies));
	} catch { signal?.throwIfAborted(); }
	const entries = new Map<string,{name:string; source:string; description:string; tags:string[]; schema?:unknown}>();
	for (const t of local) entries.set(t.name,{name:t.name,source:"server",description:t.description??"",schema:t.inputSchema,tags:tagsForLocalTool(t.name)});
	let editor="offline";
	if (bridge.isConnected && !bridge.scopeReleasedHold && bridge.scopeProject &&
		await canonicalMemoryProject(bridge.scopeProject)===root) {
		const binding=bridge.scopeProject;
		try {
			// list_tools carries bare names. Request the same schema metadata used
			// by MCP discovery before suggesting parameters for a live Editor.
			const raw = bridge.send ? await bridge.send({type:"_get_tools_metadata"}) : await bridge.listTools();
			const live=registry.parse(Array.isArray(raw) ? {tools:raw.map(name=>({name}))} : raw);
			if (!bridge.isConnected || bridge.scopeReleasedHold || bridge.scopeProject!==binding) throw new Error("Binding changed");
			for (const t of live.tools) {
				const name=canonicalUnityToolName(t.name);
				if (!entries.has(name)) entries.set(name,{name,source:"editor",description:t.description??"",schema:t.inputSchema,tags:t.tags??[]});
			}
			editor="connected";
		} catch { editor="registry_unavailable"; }
	}
	signal?.throwIfAborted();
	const terms=[...new Set(words(task))];
	const results=[];
	for (const {name,source,description,tags,schema} of entries.values()) {
		if (isUnityToolDisabled(name,disabled) || name==="unity_recommend") continue;
		const bare=name.replace(/^unity_/,"");
		const primary=words(bare), subject=words((hints[bare]??"")+" "+tags.join(" ")), text=words(description);
		const matched:string[]=[];
		let score=0;
		for (const word of terms) {
			const points=primary.includes(word)?6:subject.includes(word)?4:text.includes(word)?1:0;
			if (points) {matched.push(word);score+=points;}
		}
		const intent=discoveryIntent(terms,name);
		const actions=(schema as Tool["inputSchema"] | undefined)?.properties?.action as {enum?:unknown} | undefined;
		if (intent && (!intent.action || !Array.isArray(actions?.enum) || actions.enum.includes(intent.action))) {
			score=40-4*intent.rank;
			for(const word of terms) if(!matched.includes(word)) matched.push(word);
		}
		if (!score)continue;
		const dep=deps[bare];
		const dependency=dep?{package:dep,declaredDirectly:declared?.has(dep)??null}:undefined;
		if (dependency?.declaredDirectly) score+=2;
		results.push({name,source,score,matched,dependency,description:summarizeToolDescription(description)});
	}
	results.sort((a,b)=>b.score-a.score || a.name.localeCompare(b.name));
	const plan = guide ? workflowGuidance(task,entries,tool=>isUnityToolDisabled(tool,disabled)) : undefined;
	return {success:true,editor,...(plan && { plan }),manifestRead:!!declared,results:results.slice(0,limit),
		hint:editor==="connected"?"Use unity_list_tools with the selected names and includeSchemas.":"Only server tools were ranked. Connect this project's Editor for live suggestions."};
}
