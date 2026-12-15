// compile-nudge.ts — when may the server poke an unresponsive editor?
//
// The bridge emits `reconnect_failed` on EVERY failed connect attempt, and a
// socket drops for every domain reload a tool call triggers, so the first
// failed attempt lands about a second into every compile. Nudging there is
// wrong twice over: the editor is already doing exactly what a nudge would
// ask for, and the historical nudge (stealing foreground focus) pulled Unity
// over whatever the user was doing on every compile.
//
// This policy is pure so the timing rules can be tested without a bridge:
//
//  - an outage has to be older than MIN_OUTAGE_BEFORE_NUDGE_MS before the
//    first nudge — normal reloads finish well inside that and never nudge;
//  - later nudges follow a fixed schedule of outage ages (NUDGE_SCHEDULE_MS)
//    and are capped per outage, because the reconnect backoff retries forever
//    and a bridge that is down for a structural reason (plugin not in the open
//    project, stale port file) is not helped by poking the editor. The
//    schedule is by AGE, not by attempt count: the bridge redials on demand
//    (about once a second while a call waits and a port file is advertised),
//    which must not make the nudges come faster or give up sooner;
//  - a successful connection re-arms everything;
//  - `suspend()` covers the ambiguous-port-file case: an editor that serves a
//    different project is not stuck, so there is nothing to nudge. (A bound
//    server none of whose running editors is known to be its own is NOT
//    suspended: it wakes nobody (boundNudgeTargets) and looks again at the
//    next due nudge, in case its editor started meanwhile.)

/** Minimum spacing between two nudges inside one outage. */
export const NUDGE_INTERVAL_MS = 8_000;
/** Hard cap per outage; reset on every successful connection. */
export const MAX_NUDGES_PER_OUTAGE = 4;
/**
 * How old an outage must be before the first nudge. Reconnect attempts land
 * at roughly 1/3/7/15/31s (1s doubling to the 30s ceiling); 12s makes the 15s
 * attempt the first eligible one, comfortably past a normal domain reload.
 * A 15s floor would race the 15s attempt, whose timer fires a few ms late,
 * and push the first nudge out to 31s.
 */
export const MIN_OUTAGE_BEFORE_NUDGE_MS = 12_000;
/**
 * Earliest outage age of nudge 1, 2, 3, 4 — and of the give-up report (the
 * entry after the last nudge). They match the attempts of the old 1/3/7/15/
 * 31/61/91/121 s backoff, so each nudge still lands on the first attempt
 * after its slot whatever the attempt rate.
 */
export const NUDGE_SCHEDULE_MS: readonly number[] = [MIN_OUTAGE_BEFORE_NUDGE_MS, 30_000, 60_000, 90_000, 120_000];

export type NudgeDecision =
	| { action: "skip"; reason: "connected" | "suspended" | "gave_up" | "too_early" | "throttled" }
	/** `attempt` is the 1-based number this nudge would be within the outage. */
	| { action: "due"; attempt: number }
	/** Returned exactly once per outage, when the cap is first hit. */
	| { action: "gave_up"; attempts: number };

export interface CompileNudgeOptions {
	/** Shorthand for a one-slot schedule starting at this age. */
	minOutageMs: number;
	intervalMs: number;
	maxAttempts: number;
	/** Earliest outage age per nudge (and, one past maxAttempts, for giving up); slots past the end are intervalMs apart. */
	scheduleMs: readonly number[];
}

export class CompileNudgePolicy {
	private readonly minOutageMs: number;
	private readonly intervalMs: number;
	private readonly maxAttempts: number;
	private readonly scheduleMs: readonly number[];

	/** Null while connected. Server start counts as an outage start: the bridge never emits `disconnected` for "Unity not up yet". */
	private outageStartedAt: number | null;
	private lastNudgeAt: number | null = null;
	private nudgeCount = 0;
	private gaveUpReported = false;
	private suspended = false;

	constructor(now: number, options: Partial<CompileNudgeOptions> = {}) {
		this.intervalMs = options.intervalMs ?? NUDGE_INTERVAL_MS;
		this.maxAttempts = options.maxAttempts ?? MAX_NUDGES_PER_OUTAGE;
		this.scheduleMs = options.scheduleMs
			?? (options.minOutageMs !== undefined ? [options.minOutageMs] : NUDGE_SCHEDULE_MS);
		this.minOutageMs = this.scheduleMs[0] ?? MIN_OUTAGE_BEFORE_NUDGE_MS;
		this.outageStartedAt = now;
	}

	/** Earliest outage age for the nudge with 0-based index `n` (n === maxAttempts: the give-up report). */
	private dueAge(n: number): number {
		const s = this.scheduleMs;
		return n < s.length ? s[n] : s[s.length - 1] + (n - s.length + 1) * this.intervalMs;
	}

	/** Nudges made in the current outage. */
	get attempts(): number {
		return this.nudgeCount;
	}

	/** Starts the outage clock. Idempotent while already down. */
	onDisconnected(now: number): void {
		if (this.outageStartedAt !== null) return;
		this.outageStartedAt = now;
	}

	/** A successful connection ends the outage and re-arms the nudge. */
	onConnected(): void {
		this.outageStartedAt = null;
		this.lastNudgeAt = null;
		this.nudgeCount = 0;
		this.gaveUpReported = false;
		this.suspended = false;
	}

	/** Stop nudging until the next successful connection. */
	suspend(): void {
		this.suspended = true;
	}

	decide(now: number): NudgeDecision {
		if (this.outageStartedAt === null) return { action: "skip", reason: "connected" };
		if (this.suspended) return { action: "skip", reason: "suspended" };
		const age = now - this.outageStartedAt;
		if (this.nudgeCount >= this.maxAttempts) {
			if (this.gaveUpReported) return { action: "skip", reason: "gave_up" };
			if (age < this.dueAge(this.maxAttempts)) return { action: "skip", reason: "throttled" };
			this.gaveUpReported = true;
			return { action: "gave_up", attempts: this.nudgeCount };
		}
		if (age < this.minOutageMs) return { action: "skip", reason: "too_early" };
		if (age < this.dueAge(this.nudgeCount) || (this.lastNudgeAt !== null && now - this.lastNudgeAt < this.intervalMs)) {
			return { action: "skip", reason: this.nudgeCount === 0 ? "too_early" : "throttled" };
		}
		return { action: "due", attempt: this.nudgeCount + 1 };
	}

	/** Record that a nudge was made now. */
	markNudged(now: number): void {
		this.nudgeCount++;
		this.lastNudgeAt = now;
	}
}

/**
 * The editors a bound server's nudge may wake (and recompile through the CLI):
 * those whose command line names its project (`isOurs`: the same folder, also
 * through a junction, subst drive or 8.3 name), plus the pids known to serve it
 * (the editor it was connected to, its project's port file) unless their
 * command line names another project. Another project's editor is never
 * touched, nor one whose project is unknown on a guess: the wake once fell back
 * to every editor when the command line did not match (a short or linked path,
 * which the folder match covers now). Empty: nothing of this project's runs
 * that can be told apart.
 */
export function boundNudgeTargets(
	editors: ReadonlyArray<{ pid: number; project: string | null }>,
	knownPids: readonly number[],
	isOurs: (project: string) => boolean,
): number[] {
	const targets = new Set<number>();
	for (const editor of editors) if (editor.project !== null && isOurs(editor.project)) targets.add(editor.pid);
	for (const pid of knownPids) {
		const listed = editors.find((e) => e.pid === pid);
		if (!listed || listed.project === null || isOurs(listed.project)) targets.add(pid);
	}
	return [...targets];
}
