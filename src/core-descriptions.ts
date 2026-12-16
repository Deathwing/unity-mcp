import type { Tool } from "@modelcontextprotocol/sdk/types.js";

const cards: Record<string, { summary: string; fields: Record<string, string> }> = {
	unity_list_tools: {
		summary: 'Search visible and hidden tools with {query:"profiler",limit:3} or {query:"hierarchy"}. matchingActions gives call templates. Get full details with {tools:["manage_build"],includeSchemas:true}. Call hidden tools via unity_call. Unknown parameters fail with INVALID_ARGS.',
		fields: {
			includeSchemas: "Add input schemas (default false). Limit to named tools to avoid a huge response.",
			descriptions: "Defaults to full for named tools, summary otherwise. Incompatible with compact:true.",
			tools: "Exact names, bare, unity_-prefixed or pipeline:<command>. Also accepts comma-separated text. For action names, see notFound.actionOf and the suggested call.",
			names: "Alias for tools.",
			filter: "Case-insensitive search.",
			query: "Alias for filter.",
			tag: 'Match tags and their descendants. See live tags with {groupBy:"tag",compact:true}.',
			compact: "Omit descriptions but keep action hints (default false).",
			groupBy: "Group by tag tree or source.",
			offset: "Skip matches before grouping.",
			limit: "Maximum matches.",
			includePipeline: "Include pipeline:<name> commands (default true, one local HTTP call if installed).",
			advertised: "True for visible tools only, false for hidden only. Omit for both.",
		},
	},
	unity_get_status: {
		summary: "Check bridge connectivity and projectScope. If offline, check blockedByDialog (inspect with unity_manage_dialog), recentCrash, editorExited, Bug Reporter and Windows firewall prompts. Never submit bug reports or answer securityPrompt. Tell the user when userActionRequired. Check editorBlockedAnswerable before responding. PROJECT_SCOPE_RELEASED means routing was lost.",
		fields: {
			compact: "Use true for a smaller connection check. Omit for full diagnostics.",
			projectPath: "Absolute or relative project to inspect for package and host configuration. Does not reroute calls. Check projectMismatch.",
		},
	},
	unity_manage_tools: {
		summary: "Change which tools the client sees this session. Hidden tools remain callable via unity_call. UNITY_MCP_DISABLED_TOOLS overrides the profile. UNITY_MCP_PROFILE defaults to core and accepts full or comma-separated profiles, tags and names. Changes to the list emit notifications/tools/list_changed.",
		fields: {
			action: "Default status shows the profile and hidden counts. Activate or deactivate tags or tools. Reset restores the startup profile.",
			tags: "Include child tags. Use core or full for whole profiles.",
			tools: "Bare or unity_-prefixed tool names.",
		},
	},
	unity_job: {
		summary: "Track Unity calls submitted with detach:true, EDITOR_BUSY jobId or run_command TIMEOUT continuationJobId. While terminal:false follow next and wait on the same ID in the same Editor, even during reload, unreachable or unfamiliar states. Never resubmit. In EDITOR_BUSY, state describes the Editor and jobState the job.",
		fields: {
			action: "Default status. Canceling a wait leaves the job running. Use cancel to request cancellation.",
			jobId: "Required except for list.",
			timeoutMs: "Wait budget (default 50000, clamped to 1000–600000). Stay below client timeout. Wait again on waitTimedOut:true.",
		},
	},
	unity_call: {
		summary: "Call a local, Editor or pipeline tool by name when the client hides or refuses it. Prefer direct tools when available. Check parameters with unity_list_tools {tools:[name],includeSchemas:true}.",
		fields: {
			tool: "Required bare name, unity_<name> or pipeline:<command>.",
			params: "Arguments for the target tool.",
			compactRows: "Pack repeated rows as unity-mcp/rows-v1 when savings reach 10%. Errors and images stay unchanged.",
			detach: 'Return jobId immediately. Use unity_job {action:"wait",jobId} for Unity or unity_pipeline {action:"job",jobId} for pipeline commands.',
		},
	},
	unity_editor_log: {
		summary: "Read Editor.log from disk even if Unity freezes, reloads or loses the bridge. Check resolvedPath and resolution. Start with tail to get a cursor. For live console entries prefer unity_read_console.",
		fields: {
			action: "Default tail, or since if cursor supplied. Use paths to locate logs.",
			lines: "Tail lines or matching entries (default 100, max 5000).",
			cursor: "Previous cursor or byte offset. Required for since. Limits grep to newer text.",
			pattern: "Required JavaScript regex for grep. Slow matches may stop with timedOut:true.",
			caseSensitive: "Match case in grep (default false).",
			context: "Lines either side of grep hits (default 0, max 20).",
			maxMatches: "Newest grep hits (default 50, max 500).",
			section: "Required for section. Select compile diagnostics, reload timings or last crash.",
			maxEvents: "Recent reloads and refreshes (default 5, max 50).",
			level: "Minimum estimated severity, from warning to error to exception.",
			stripStackTraces: "Remove stack frames, source trailers and blank lines (default false).",
			maxChars: "Output cap (default 20000, range 500–200000). Tail keeps newest. Continue since with cursor if more:true.",
			scanMB: "Filtered tail, grep or section scan depth (default 16 MB, max 256).",
			previous: "Read the previous session’s -prev log for crashes.",
			projectPath: "Choose an Editor by project (default server scope).",
			path: "Override with a specific log file, e.g. a batch -logFile.",
		},
	},
	unity_open_project: {
		summary: "Open the requested Unity version or reuse a running or loading Editor. Inspect startup popups via unity_manage_dialog with processId. Windows only, after fixing script errors, refresh or restart a stuck Safe Mode Editor. For an Editor we did not launch, ask the user before every recovery.",
		fields: {
			projectPath: "Required absolute or relative project path.",
			useHub: "Use running Hub’s sign-in (default true). False launches without an account.",
			maxClients: "MCP client limit for new Editors only.",
			refresh: "Briefly focus the Editor to recompile, then restore focus. Keystrokes may reach the desktop.",
			restart: "Reopen with same flags in front. Never force exit. Cancel and report save prompts. Leave running after 45 s if still open.",
			confirm: "Set true only with user permission for this refresh or restart of their Editor. Ownership persists after restart.",
			waitMs: "Refresh outcome or total restart budget (default 30000). Closing can take 45 s. For pending check unity_get_status.",
		},
	},
	unity_run_command: {
		summary: "Execute C# in the Editor without reloading. Return values as JSON. Undo where supported. History is on by default. A TIMEOUT may leave a Task running. Wait on continuationJobId via unity_job, never resubmit. If resultTruncated, see resultNote and resultPath for recorded data.",
		fields: {
			action: "Default run. Replay accepts args, dryRun and timeoutMs overrides.",
			id: "History ID for get, export or replay.",
			query: "History substring across code, path, entry, error and ID.",
			onlyFailed: "History failures only.",
			hints: "Suggest native tools (default true).",
			record: "False for sensitive code or args. Disables history and resultPath.",
			code: "C# method body with common imports, e.g. return Application.isPlaying; Supply code or codePath.",
			codePath: "Absolute .cs path outside Assets. Overrides code.",
			raw: "Full compilation unit, default entry McpCommand.Run. Required for entry or args.",
			usings: "Extra namespaces in snippet mode.",
			entry: "Public static non-generic method, e.g. Ns.Type.Method. Overload by argument count.",
			args: "JSON array. Accepts primitives, enums, strings, vectors, Color, Quaternion and object handles.",
			dryRun: "Compile and return diagnostics without executing.",
			defines: "Extra scripting symbols.",
			useProjectDefines: "Include project defines (default true).",
			timeoutMs: "Task wait (default 30000, detached 30 min). Cannot interrupt synchronous code.",
			detach: "Return jobId now. Use unity_job wait.",
			ensureFresh: "Refuse stale code. Retry STALE_ASSEMBLIES once get_state reports ready and sourceFresh.",
			verificationBudgetMs: "Freshness budget only, capped to leave execution time.",
			report: "Return usage instead of running (UNITY_MCP_USAGE_LOG=1).",
		},
	},
	unity_reflect: {
		summary: "Inspect C# types, signatures or live state. get_value executes getters including project code. Use invoke_member for calls and writes.",
		fields: {
			action: "Lookup types, overloads or live members on target or static type.",
			typeName: "Full or unique type name for get_type or get_member.",
			query: "Type substring (min 3 chars) or list_members filter.",
			includeNonPublic: "Default true except get_type.",
			target: "Live object handle, ID, /Root/Child, asset path, GUID or name.",
			component: "Component type on target, e.g. BoxCollider[1] for the second.",
			type: "Static type without target, or alias for typeName or search query.",
			paths: "Up to 50 dotted paths with indexers for get_value, e.g. items[0].name.",
			depth: "Expansion depth (default 3, max 8). Use paths into Unity objects.",
			includeUnityBase: "Include Unity base class members (default false).",
		},
	},
	unity_manage_editor: {
		summary: "Control playback, imports and compilation. get_state works while blocked. Even when ready, sourceFresh:false means code may be stale. Use refresh_assets after external edits. Reloads resume automatically. Check is_compiling.compilationFailed.",
		fields: {
			action: "observe_artifact_quiescence samples import counters without refreshing.",
			stableMs: "Quiet window (500 ms, range 50–10000).",
			timeoutMs: "Observation budget (5000 ms, max 30000). Allow stableMs + 50.",
			root: "Session authoring folder under Assets. Restricts writes.",
			force: "Request compilation even with unchanged timestamps.",
			paths: "Additional project paths to import. Scripts, assembly inputs or folders can trigger compilation.",
			repairOmitted: "Re-register omitted scripts by renaming and restoring (default true). False reports only.",
			ensureFresh: "Refuse a menu item on stale sources and start compilation.",
			mode: "Auto ticks during MCP work. Always costs CPU, restore auto afterward.",
			intervalMs: "Forced tick interval (default 16 ms, min 4).",
			persist: "Keep tick settings over domain reloads (default true).",
		},
	},
	unity_read_console: {
		summary: "Read console logs, counts and groundTruth including compilationFailed and sourceFresh. Pass lastIndex as afterIndex with session to isolate new logs. Clearing resets indices.",
		fields: {
			afterIndex: "Return entries newer than this index.",
			contains: "Case-insensitive message substring.",
			refreshAssets: "Import changes first in idle Edit Mode (default true).",
			stripStackTraces: "Omit stack frames (default true).",
			maxCharsPerEntry: "Per message (default 2000, zero unlimited).",
			excludeCompileTimings: "Omit IL2CPP/Burst timing dumps mislabeled as errors (default true).",
			session: "Previous session. On mismatch ignore afterIndex and report cursorReset.",
		},
	},
};

/** Project prose only. Keep the original Tool for dispatch, full listings and other sessions. */
export function coreDescription(tool: Tool): Tool {
	const card = Object.hasOwn(cards, tool.name) ? cards[tool.name] : undefined;
	const props = tool.inputSchema.properties;
	if (!card || !props) return tool;
	// A partial or older Editor can expose a smaller schema. Never describe options it lacks.
	const properties = { ...props };
	for (const [key, description] of Object.entries(card.fields)) {
		const field = properties[key];
		if (!Object.hasOwn(properties, key) || !field || typeof field !== "object" || Array.isArray(field)) return tool;
		properties[key] = { ...field, description };
	}
	return {
		...tool,
		description: card.summary + (tool.name === "unity_list_tools" ? "" :
			` Details via unity_list_tools {"tools":["${tool.name.slice(6)}"],"includeSchemas":true}.`),
		inputSchema: { ...tool.inputSchema, properties },
	};
}
