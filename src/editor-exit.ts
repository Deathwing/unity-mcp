import type { ChildProcess } from "node:child_process";
import { randomUUID } from "node:crypto";
import * as path from "node:path";
import { setTimeout as delay } from "node:timers/promises";
import { LocalToolError } from "./error-envelope.js";

export const EDITOR_LAUNCH_ID_ENV = "UNITY_MCP_EDITOR_LAUNCH_ID";

interface ChildObservation {
	pid: number;
	project: string;
	editorPath: string;
	exit: { code: number | null; signal: NodeJS.Signals | null; observedAt: number } | null;
}
const children = new Map<string, ChildObservation>();
export const newEditorLaunchId = () => randomUUID();

/** An editor this server started without being its parent (macOS open): it is ours, but its exit code is not observable. */
export function observeEditorLaunch(id: string, pid: number, project: string, editorPath: string): ChildObservation {
	const observation: ChildObservation = { pid, project, editorPath, exit: null };
	children.set(id, observation);
	if (children.size > 64) children.delete(children.keys().next().value!);
	return observation;
}

/** ChildProcess exit events belong to this spawn, even if its PID is subsequently reused. */
export function observeEditorChild(id: string, child: ChildProcess, project: string, editorPath: string): void {
	if (!child.pid) return;
	const observation = observeEditorLaunch(id, child.pid, project, editorPath);
	child.once("exit", (code, signal) => { observation.exit = { code, signal, observedAt: Date.now() }; });
}

export interface EditorSessionEvidence {
	pid: number;
	logPath?: string;
	logTarget?: "stdout";
	editorPath?: string;
	batchMode?: boolean;
	startedAtMs?: number;
	launchId?: string;
}

function localPath(value: unknown): value is string {
	return typeof value === "string" && path.isAbsolute(value) && value.length <= 4096 && !/[\x00-\x1f]/.test(value);
}

/** Read only the whitelisted fields. No raw arguments, credentials or arbitrary welcome data. */
export function readEditorSession(value: unknown, pid: number | null): EditorSessionEvidence | null {
	if (!value || typeof value !== "object" || !pid) return null;
	const data = value as Record<string, unknown>;
	if (data.pid !== pid) return null;
	const result: EditorSessionEvidence = { pid };
	if (data.logTarget === "stdout") result.logTarget = "stdout";
	else if (localPath(data.logPath)) result.logPath = data.logPath;
	if (localPath(data.editorPath)) result.editorPath = data.editorPath;
	if (typeof data.batchMode === "boolean") result.batchMode = data.batchMode;
	if (typeof data.startedAtMs === "number" && Number.isSafeInteger(data.startedAtMs) && data.startedAtMs > 0 && data.startedAtMs <= Date.now()) result.startedAtMs = data.startedAtMs;
	if (typeof data.launchId === "string" && /^[0-9a-f-]{36}$/i.test(data.launchId)) result.launchId = data.launchId;
	return result;
}

export function editorExitEvidence(session: EditorSessionEvidence | null, project: string | null) {
	const child = session?.launchId ? children.get(session.launchId) : undefined;
	const sameProject = project && child && path.relative(child.project, project) === "";
	const own = sameProject && child.pid === session?.pid ? child : undefined;
	return {
		processSource: own ? "spawned_by_this_server" : "attached_or_unobserved",
		...(session?.logPath && { logPath: session.logPath, logSource: "Application.consoleLogPath" }),
		...(session?.logTarget && { logTarget: session.logTarget }),
		...(session?.batchMode !== undefined && { batchMode: session.batchMode }),
		...(session?.editorPath && { editorPath: session.editorPath }),
		...(session?.startedAtMs && { processStartedAt: new Date(session.startedAtMs).toISOString() }),
		...(own && { editorPath: own.editorPath }),
		...(own?.exit && { exitCode: own.exit.code, exitSignal: own.exit.signal, exitObservedAt: new Date(own.exit.observedAt).toISOString() }),
	};
}

interface ExitWatch {
	pid: number;
	project: string;
	generation: number;
	expiresAt: number;
	quittingAt?: number;
	outcome?: "quit_observed_then_exited" | "exited_without_quit_witness";
}

/** Each caller owns its own short-lived watch. A new connection cannot supply a witness for an old one. */
export class EditorExitWatches {
	private readonly watches = new Map<string, ExitWatch>();
	constructor(private readonly now: () => number = Date.now) {}

	arm(pid: number, project: string, generation: number) {
		const now = this.now();
		for (const [id, watch] of this.watches) if (watch.expiresAt <= now) this.watches.delete(id);
		if (this.watches.size >= 64) throw new LocalToolError("EDITOR_WATCH_LIMIT", "Active Editor exit watch limit reached. Wait for an existing watch to expire.");
		const watchId = randomUUID();
		const expiresAt = now + 120_000;
		this.watches.set(watchId, { pid, project, generation, expiresAt });
		return { outcome: "armed", watchId, pid, project, expiresAt: new Date(expiresAt).toISOString(), closeRequested: false };
	}

	quitting(pid: number, generation: number): void {
		const now = this.now();
		for (const watch of this.watches.values()) {
			if (watch.pid === pid && watch.generation === generation && now < watch.expiresAt && !watch.outcome) watch.quittingAt ??= now;
		}
	}

	async wait(id: string, waitMs: number, alive: (pid: number) => boolean, signal?: AbortSignal) {
		const watch = this.watches.get(id);
		if (!watch) throw new LocalToolError("EDITOR_WATCH_NOT_FOUND", "This server has no such watch. Arm it on the same MCP server before the approved close.");
		const deadline = Math.min(this.now() + waitMs, watch.expiresAt);
		for (;;) {
			const now = this.now();
			if (!watch.outcome && now < watch.expiresAt) {
				try {
					if (!alive(watch.pid)) watch.outcome = watch.quittingAt !== undefined ? "quit_observed_then_exited" : "exited_without_quit_witness";
				} catch { /* inability to inspect a PID does not establish its exit */ }
			}
			if (watch.outcome || now >= deadline) return {
				watchId: id, pid: watch.pid, project: watch.project,
				outcome: watch.outcome ?? (now >= watch.expiresAt ? "expired" : "pending"),
				quittingEventObserved: watch.quittingAt !== undefined, processExitObserved: !!watch.outcome, closeRequested: false,
			};
			await delay(Math.min(100, deadline - now), undefined, { signal });
		}
	}
}
