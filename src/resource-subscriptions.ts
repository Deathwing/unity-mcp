import type { UnityBridge } from "./unity-bridge.js";

export const PROJECT_RESOURCE_PREFIX = "unity://custom/";
const maxBytes = 256 * 1024;
const maxPending = 32;

export function projectResourceContents(uri: string, value: unknown) {
	const result = value as Record<string, unknown> | null;
	const invalid = new Error("Invalid or oversized project resource response.");
	if (!result || result.uri !== uri || typeof result.mimeType !== "string" ||
		!/^[a-z0-9.+_-]{1,32}\/[a-z0-9.+_-]{1,64}$/i.test(result.mimeType)) throw invalid;
	const { mimeType, text, blob } = result;
	if (typeof text === "string" && !("blob" in result) && Buffer.byteLength(text) <= maxBytes)
		return { uri, mimeType, text };
	if (typeof blob === "string" && !("text" in result) && blob.length <= Math.ceil(maxBytes / 3) * 4) {
		const bytes = Buffer.from(blob, "base64");
		if (bytes.length <= maxBytes && bytes.toString("base64") === blob) return { uri, mimeType, blob };
	}
	throw invalid;
}

export const editorTemplates = new Set([
	"unity://editor/menu-items/{page}",
	"unity://scene/component/{instanceId}",
	"unity://scene/component/{instanceId}/{page}",
	"unity://tests/{mode}/{page}",
	"unity://scene/gameobject/{instanceId}",
	"unity://scene/gameobject/{instanceId}/components",
	"unity://project/asset/{guid}",
	"unity://project/prefab/{guid}",
	"unity://project/prefab/{guid}/hierarchy",
	"unity://project/prefab/{guid}/hierarchy/compact",
]);

export function resourceOwner(uri: string) {
	if (uri === "unity://server/instances") return "editor_peers";
	if (uri.startsWith("unity://scene/component/")) return "manage_gameobject";
	if (uri.startsWith("unity://tests/")) return "run_tests";
	if (uri.startsWith(PROJECT_RESOURCE_PREFIX)) return "project_resources";
	if (uri === "unity://editor/menu-items" || uri.startsWith("unity://editor/menu-items/")) return "execute_menu_item";
	if (uri.startsWith("unity://project/prefab/")) return "manage_prefab";
	if (uri === "unity://pipeline/renderer-features" || uri === "unity://scene/volumes" ||
		uri === "unity://rendering/stats") return "manage_rendering";
	return undefined;
}

interface Entry { version?: string; }
type Bridge = Pick<UnityBridge, "send" | "isConnected" | "scopeProject" | "scopeReleasedHold">;

// One batch of version tokens per interested MCP client. Polling never reads
// resource bodies or invokes project methods. The timer only exists while needed.
export class ResourceSubscriptions {
	private readonly entries = new Map<string, Entry>();
	private readonly shutdown = new AbortController();
	private timer?: NodeJS.Timeout;
	private project?: string;
	private busy = false;

	constructor(private readonly bridge: Bridge, private readonly disabled: (uri: string) => boolean,
		private readonly notify: (uri: string) => Promise<void>, private readonly period = 1250) {}

	private checkScope() {
		if (this.entries.size && (this.bridge.scopeReleasedHold || this.project !== this.bridge.scopeProject)) this.clear();
	}

	private async versions(uris: string[]): Promise<unknown[]> {
		const result = await this.bridge.send({ type: "resource_versions", uris }, 5000, false, undefined,
			this.shutdown.signal) as { versions?: unknown[] } | undefined;
		if (!Array.isArray(result?.versions) || result.versions.length !== uris.length ||
			result.versions.some(v => v !== null && (typeof v !== "string" || !v || v.length > 128)))
			throw new Error("Editor resource subscriptions require an updated Unity MCP package.");
		return result.versions;
	}

	async subscribe(uri: string) {
		if (this.shutdown.signal.aborted) throw new Error("Session closed.");
		if (this.disabled(uri)) throw new Error("This resource is disabled by UNITY_MCP_DISABLED_TOOLS.");
		if (!uri.startsWith("unity://") || uri.length > 512 || uri.startsWith("unity://server/"))
			throw new Error("Subscribe to a concrete Unity Editor resource URI of at most 512 characters.");
		this.checkScope();
		if (!this.bridge.isConnected || this.bridge.scopeReleasedHold) throw new Error("Connect to the intended Editor first.");
		const existing = this.entries.get(uri);
		if (existing?.version) return;
		if (existing) throw new Error("A subscription to this URI is pending.");
		if (this.entries.size >= maxPending) throw new Error("At most 32 resource subscriptions per session.");
		this.project = this.bridge.scopeProject;
		const entry: Entry = {};
		this.entries.set(uri, entry);
		try {
			const [value] = await this.versions([uri]);
			this.checkScope();
			if (this.entries.get(uri) !== entry) throw new Error("Resource subscription was canceled or project changed.");
			if (typeof value !== "string") throw new Error("Unknown or unsubscribable Editor resource.");
			entry.version = value;
			if (!this.timer) this.timer = setInterval(() => { void this.refresh(); }, this.period).unref();
		} catch (error) {
			if (this.entries.get(uri) === entry) this.unsubscribe(uri);
			throw error;
		}
	}

	unsubscribe(uri: string) {
		this.entries.delete(uri);
		if (!this.entries.size) this.clear();
	}

	async refresh() {
		if (this.busy || this.shutdown.signal.aborted) return;
		this.checkScope();
		if (!this.bridge.isConnected) return;
		const active = [...this.entries].filter(([, entry]) => entry.version !== undefined);
		if (active.length === 0) return;
		this.busy = true;
		try {
			const versions = await this.versions(active.map(([uri]) => uri));
			this.checkScope();
			await Promise.all(active.map(async ([uri, entry], index) => {
				const next = versions[index];
				if (entry !== this.entries.get(uri) || entry.version === next) return;
				if (next === null) this.unsubscribe(uri);
				await this.notify(uri);
				if (typeof next === "string") entry.version = next;
			}));
		} catch {
			// A reload or a blocked Editor can interrupt a poll. Preserve the last
			// acknowledged version and retry only if the binding still matches.
		} finally { this.busy = false; }
	}

	private clear() {
		if (this.timer) clearInterval(this.timer);
		this.timer = undefined;
		this.entries.clear();
		this.project = undefined;
	}

	dispose() { this.shutdown.abort(); this.clear(); }
}
