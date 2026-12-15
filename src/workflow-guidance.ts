// Curated, non-executing recipes. Availability is checked against the
// current server and selected Editor on every recommendation.
type Obj = Record<string, unknown>;
type Step = { tool: string; params: Obj; instruction: string; review?: boolean };
type Recipe = { title: string; match: RegExp; requires: string[]; dependencies?: string[]; steps: Step[] };
const call = (tool:string, params:Obj, instruction:string, review = false): Step =>
	({ tool: "unity_" + tool, params, instruction, ...(review && {review}) });
const actor = "reviewer";
const player = { pid: 1234, processStartedAt: "2026-03-01T10:00:00.000Z" };
const findPlayer = call("list_players", {}, "Replace the example pid and processStartedAt in every step with one live process.");
const asset = "Assets/Input/Controls.inputactions";
const edits = [{op:"rebind",map:"Gameplay",id:"<binding ID>",path:"<Gamepad>/buttonSouth"}];
const selection = { instanceId:"<root ID>", assetPath:"Assets/Walkway.asset" };
const check = call("team",{ action:"check", actor }, "Check dirty scenes, compilation and enabled build scenes.");
const checkpoint = "00000000-0000-4000-8000-000000000001";
const steps = [
	{ name:"refresh", tool:"manage_editor", params:{ action:"refresh_assets" } },
	{ name:"verify", tool:"team", params:{ action:"check", actor }, expect:{ path:"snapshot.dirtyCount", equals:0 } },
];
const workflow = "island.refresh";
const recipes: Recipe[] = [
	{ title:"Rebind a control", match:/\b(rebind|input actions?|inputactions|key bindings?|control bindings?)\b/, requires:["Input System 1.7+", "Close the target action editor. Substitute your path, map, binding ID and control."], steps:[
		call("manage_input_actions",{ action:"query",path:asset },"Select the existing map and binding ID."),
		call("manage_input_actions",{ action:"preview",path:asset,edits },"Review collisions and the proposed change."),
		call("manage_input_actions",{ action:"apply",path:asset,edits,expectedPlanHash:"<preview planHash>" },"Repeat the identical edits after approval.",true),
		call("manage_input_actions",{ action:"validate",path:asset },"Check the imported asset and binding conflicts."),
	] },
	{ title:"Bake a walkable surface and check a route", match:/\b(navmesh|nav mesh|pathfinding|walkable|navigation surface)\b/, requires:["AI Navigation for authoring","Use an active root with colliders, a new asset path and project-specific world coordinates."], steps:[
		call("navigation",{action:"agents"},"Confirm authoringAvailable and the intended agent."),
		call("navigation",{action:"preview_surface",...selection},"Review collider count, agent and bake bounds."),
		call("navigation",{action:"apply_surface",...selection,expectedPlanHash:"<preview planHash>"},"Approve the new bake asset before applying.",true),
		call("navigation",{action:"route",start:[0,0,0],end:[12,0,0]},"Require PathComplete for the intended endpoints."),
	] },
	{ title:"Find changed lines without test visits", match:/\b(coverage|opencover|changed lines|prioritize tests)\b/, requires:["OpenCover XML from a single source revision and test mode","Replace the example paths and use inclusive line ranges from the diff. Include the baseline and relevant test reports."], steps:[
		call("project_memory",{action:"plan_checks",sources:["Assets/Example/Fare.cs"],coverage:{report:["CodeCoverage/EditMode/TestCoverageResults_0000.xml","CodeCoverage/EditMode/TestCoverageResults_0001.xml"],mode:"edit",files:[{path:"Assets/Example/Fare.cs",lines:[[5,7]]}]}},"Check measuredCoverage and freshness. Supply a capture sha256 and testList for measured ranking."),
		call("run_tests",{action:"list",mode:"edit"},"Select exact non-explicit leaf names."),
		call("run_tests",{action:"run",mode:"edit",exactNames:["TicketTests.Nearby"],wait:false},"Replace the sample test name. Save runId.",true),
		call("run_tests",{action:"status",runId:"<runId>"},"Poll the same run through completion. Inspect failures."),
	] },
	{ title:"Review and selectively restore saved files", dependencies:["unity_team"], match:/\b(rollback|roll back|change review|review changes|revert files|undo changes)\b/, requires:["Choose the saved project scope before editing.","Replace the example checkpoint and paths. A clean, unreserved Editor is required for restoration."], steps:[
		call("change_review",{action:"start",paths:["Assets/Scenes"]},"Retain checkpoint, then make and save the intended edits."),
		call("change_review",{action:"review",checkpoint},"Check added, changed and removed files and follow reference changes."),
		call("change_review",{action:"preview",checkpoint,paths:["Assets/Scenes/Island.unity"]},"Review the selection including any paired metadata."),
		call("change_review",{action:"rollback",checkpoint,paths:["Assets/Scenes/Island.unity"],approve:"<preview approve>"},"Restore only the approved selection. Check verified and recovery.",true),
		call("change_review",{action:"close",checkpoint},"After verification, release the checkpoint slot and remove its baseline.",true),
	] },
	{ title:"Recover work across compilation", dependencies:["unity_manage_editor","unity_team","unity_job"], match:/\b(recover workflow|resume|recompilation|domain reload|editor restart|interrupted step)\b/, requires:["Use a new name for a new plan.","Keep the claim token private. Substitute each current revision."], steps:[
		call("workflow",{action:"claim",workflow,owner:actor,ttlMs:120000},"Keep token and revision."),
		call("workflow",{action:"preview",workflow,steps},"Review the exact plan."),
		call("workflow",{action:"run",workflow,steps,revision:1,token:"<claim token>",planHash:"<planHash>"},"Execute once. On WORKFLOW_PENDING call resume with the returned revision and identical plan.",true),
		call("workflow",{action:"status",workflow},"Verify completed steps. Never resubmit an unconfirmed write."),
	] },
	{ title:"Measure MCP call cost", match:/\b(response size|response budget|tool latency|tool performance|token usage|slow tools?|slow calls?|p95)\b/, requires:["Use one MCP session and comparable tasks.","Packing changes the format of eligible large JSON tables."], steps:[
		call("activity_history",{action:"configure",budget:{maxMs:2000,maxBytes:8192,autoCompact:true}},"Choose limits, then exercise the workflow at least three times.",true),
		call("activity_history",{action:"baseline"},"Repeat the workload after the change."),
		call("activity_history",{action:"compare"},"Check p95 deltas, bytes saved and regression counts."),
	] },
	{ title:"Assert rendered artwork", dependencies:["unity_player_command"], match:/\b(icon|icons|artwork|template matching|image matching|visual checkpoint|badge)\b/, requires:["Development player with capture support","Use a contrasting project PNG. Replace the example player identity and template path."], steps:[
		findPlayer,
		call("player_journey",{...player,journey:{name:"Badge",steps:[{name:"Observe",command:"player_info",checkpoint:{name:"Badge visible",template:{path:"Playtests/badge.png",scales:[1,2]}}}]}},"Review the returned frame and distinct location. Narrow the region for duplicate icons."),
	] },
	{ title:"Record an intermittent player incident", dependencies:["unity_player_command"], match:/\b(flight recorder|intermittent|gameplay incident|player crash)\b/, requires:["Development player with flight recorder support","Substitute the live identity and returned session."], steps:[
		findPlayer,
		call("flight_recorder",{...player,action:"start"},"Keep the session. Reproduce the issue.",true),
		call("flight_recorder",{...player,action:"status",session:"<session>"},"Wait for the recording to freeze or stop it."),
		call("flight_recorder",{...player,action:"export",session:"<session>"},"Review the exported timeline and replay evidence."),
	] },
	{ title:"Coordinate shared Editor work", match:/\b(reservation|reserve|claim|shared editor|multiple agents|multi agent)\b/, requires:["Use a unique actor and exact asset path. Keep tokens private."], steps:[
		call("team",{action:"status",actor},"Check existing claims and universalReservations."),
		call("team",{action:"claim",actor,resources:["Assets/Scenes/Island.unity"]},"Use teamToken on authorized edits during the lease.",true),
		call("team",{action:"release",actor,token:"<claim token>"},"Release the reservation when finished.",true),
	] },
	{ title:"Check a build workspace", match:/\b(preflight|build|release readiness|packaging)\b/, requires:["Select the intended project and desktop target."], steps:[
		check, call("manage_build",{action:"get_settings"},"Verify the current build target and settings before starting a build."),
	] },
	{ title:"Inspect inactive colliders", match:/\b(collider|trigger|inactive objects|scene query)\b/, requires:["Open the target scene. Adjust type and fields to the project."], steps:[
		call("scene_query",{components:[{type:"BoxCollider"}],discover:true,limit:1},"Check field paths in the current scene."),
		call("scene_query",{active:false,components:[{type:"BoxCollider",equals:{m_IsTrigger:true},fields:["m_Size","m_Center"]}],limit:10},"Inspect matching handles before planning any change."),
	] },
];

type Entry = { name:string; source:string; schema?:unknown };
export function workflowGuidance(task:string, available:Map<string,Entry>, disabled:(tool:string)=>boolean) {
	const prompt = task.toLowerCase().replace(/[-_]+/g," ");
	const recipe = recipes.find(r=>r.match.test(prompt));
	if (!recipe) return undefined;
	const missing = new Set<string>();
	for (const name of recipe.dependencies ?? []) if (disabled(name) || !available.has(name)) missing.add(name);
	for (const step of recipe.steps) {
		const entry = available.get(step.tool);
		if (!entry || disabled(step.tool)) { missing.add(step.tool); continue; }
		const schema = entry.schema as { required?:string[]; properties?:Record<string,{enum?:unknown[]}> } | undefined;
		const actions = schema?.properties?.action?.enum;
		if ((Array.isArray(actions) && step.params.action && !actions.includes(step.params.action)) ||
			(Array.isArray(schema?.required) && schema.required.some(k=>!Object.hasOwn(step.params,k)))) {
			missing.add(step.tool);
		}
	}
	const supported = !missing.size;
	return { objective: recipe.title, available: supported, requires: recipe.requires,
		...(supported ? { steps: recipe.steps, examplesOnly: true } :
			{ blockedBy: [...missing], hint: "Check connection, enabled tools and current schemas. No partial sequence was generated." }) };
}
