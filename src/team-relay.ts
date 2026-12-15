/** The collaboration endpoint accepts a closed schema. In particular no tool
 * name, command, detached option, scene edit, path to write or nested call can
 * be supplied by a relay client. Review this list when adding Editor actions. */
type Params = Record<string, unknown>;
const fields: Record<string, string[]> = {
	status: ["offset", "filterActor"], check: ["since"], history: ["filterActor"],
	inspect: ["resources", "since"], claim: ["resources", "ttlSeconds"],
	release: ["token"], renew: ["token", "ttlSeconds"],
};
const label = (v: unknown) => typeof v === "string" && /^[\w.-]{1,48}$/.test(v);

export function teamParams(v: unknown): v is Params {
	if (!v || typeof v !== "object" || Array.isArray(v)) return false;
	const args = v as Params;
	const { actor, action, resources, token, ttlSeconds, since, filterActor } = args;
	if (!label(actor) || typeof action !== "string" || !Object.hasOwn(fields, action) ||
		Object.keys(args).some(k => k !== "action" && k !== "actor" && !fields[action].includes(k))) return false;
	if (ttlSeconds !== undefined && !(typeof ttlSeconds === "number" && Number.isInteger(ttlSeconds) && ttlSeconds > 0 && ttlSeconds <= 600)) return false;
	if (since !== undefined && !(typeof since === "string" && /^[a-f0-9]{64}$/.test(since))) return false;
	if (filterActor !== undefined && !label(filterActor)) return false;
	if (args.offset !== undefined && !(typeof args.offset === "number" && Number.isInteger(args.offset) && args.offset >= 0 && args.offset <= 32)) return false;
	if (fields[action].includes("token") && !(typeof token === "string" && /^[a-f0-9]{64}$/.test(token))) return false;
	return !fields[action].includes("resources") || (Array.isArray(resources) && resources.length > 0 && resources.length <= 16 &&
		resources.every(r => typeof r === "string" && r.length <= 240 && (/^-?\d{1,20}$/.test(r) ||
			(r.startsWith("Assets/") && !/[\\:\x00-\x1f]/.test(r) && r.split("/").every(p => p && p !== "." && p !== "..")))));
}

type Job = { args: Params; key?: string; clients: Client[] };
type Client = { live: () => boolean; resolve: (value: unknown) => void; reject: (error: unknown) => void };

/** A queue belongs to one Editor connection generation. Only adjacent identical
 * inspections waiting to start can share a snapshot. Never cache after dispatch. */
export class TeamQueue {
	private running = false;
	private pending: Job[] = [];
	constructor(private run: (args: Params) => Promise<unknown>) {}

	submit(args: Params, live: () => boolean): Promise<unknown> {
		if (!teamParams(args)) return Promise.reject(new Error("Unsupported team request"));
		if (this.pending.length >= 12) return Promise.resolve({ error: "Shared Editor queue is full.", code: "TEAM_BUSY" });
		const key = args.action === "check" || args.action === "inspect"
			? JSON.stringify([args.actor, args.action, args.resources, args.since]) : undefined;
		const last = this.pending.at(-1);
		return new Promise((resolve, reject) => {
			const client = { live, resolve, reject };
			if (last && key && last.key === key && last.clients.length < 12) last.clients.push(client);
			else this.pending.push({ args, key, clients: [client] });
			void this.drain();
		});
	}

	private async drain() {
		if (this.running) return;
		this.running = true;
		try {
			while (this.pending.length) {
				const job = this.pending.shift()!;
				try {
					const active = job.clients.filter(c => {
						if (c.live()) return true;
						c.reject(new Error("Shared request expired before dispatch"));
						return false;
					});
					if (!active.length) continue;
					const value = await this.run(job.args);
					for (const c of active) c.resolve(value);
				} catch (error) {
					for (const c of job.clients) c.reject(error);
				}
			}
		} finally { this.running = false; }
	}
}
