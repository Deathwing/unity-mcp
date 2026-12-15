export const UNITY_TOOL_PREFIX = "unity_";

/** Converts bare and prefixed Unity tool names to the MCP-facing form. */
export function canonicalUnityToolName(name: string): string {
	const trimmed = name.trim();
	return trimmed.startsWith(UNITY_TOOL_PREFIX) ? trimmed : `${UNITY_TOOL_PREFIX}${trimmed}`;
}

/** Parses a comma-separated denylist without reading or mutating process state. */
export function parseDisabledUnityTools(value: string | undefined): ReadonlySet<string> {
	const disabled = new Set<string>();
	for (const entry of value?.split(",") ?? []) {
		if (entry.trim().length > 0) {
			disabled.add(canonicalUnityToolName(entry));
		}
	}
	// A staged model revision delegates its preview and write to asset_migrate.
	if (disabled.has("unity_asset_migrate")) disabled.add("unity_model_revision");
	return disabled;
}

export function isUnityToolDisabled(name: string, disabled: ReadonlySet<string>): boolean {
	return disabled.has(canonicalUnityToolName(name));
}

/**
 * The denylist is enforced here, on the top-level tool name — but a `batch`
 * runs other tools inside the editor. Pass the list along as the plugin's
 * `disabledTools` param so batched ops are refused too (the plugin merges it
 * with the editor's own UNITY_MCP_DISABLED_TOOLS).
 */
export function withBatchDenylist(unityTool: string, args: Record<string, unknown>, disabled: ReadonlySet<string>): Record<string, unknown> {
	if (disabled.size === 0 || unityTool.replace(/^unity_/, "") !== "batch") return args;
	const fromCaller = Array.isArray(args.disabledTools) ? (args.disabledTools as unknown[]).map(String) : [];
	return { ...args, disabledTools: [...new Set([...fromCaller, ...disabled])] };
}
