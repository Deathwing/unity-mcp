import * as fs from "node:fs";
import * as path from "node:path";
import { chooseEditorLog, defaultEditorLogPath, parseLogProject, probeLogFile, projectLogPath, sameProject, stripExtendedLogPrefix, type LogProbe } from "./editor-log.js";
import type { UnityPresence } from "./editor-presence.js";

type Editor = UnityPresence["editors"][number];
const MAX_LOG_BYTES = 2 * 1024 * 1024;
const MAX_IDLE_MS = 30_000;

function importLogPath(editor: Editor, others: Editor[], defaultPath: string): string | undefined {
	if (!editor.project || editor.logFile === "-") return undefined;
	// A relative -logFile may be resolved against the launcher's working directory.
	if (editor.logFile && !path.isAbsolute(editor.logFile)) return undefined;
	let file = editor.logFile;
	let sharedDefault = false;
	if (!file) {
		const probes = new Map<string, LogProbe>();
		const probe = (name: string) => {
			const cached = probes.get(name);
			if (cached) return cached;
			const result = probeLogFile(name);
			probes.set(name, result);
			return result;
		};
		const resolved = chooseEditorLog({
			processes: [{ pid: editor.pid, projectPath: editor.project, isWorker: false, isHelper: false }],
			scope: { pid: editor.pid, projectPath: editor.project }, defaultPath, probe,
		});
		file = resolved.path;
		sharedDefault = resolved.source === "default";
		const redirect = probe(defaultPath).redirect;
		// The resolver may return the stub for display if its target is unavailable.
		// A stub or a redirect outside the identified project's Logs folder cannot prove import.
		if (sharedDefault && redirect) return undefined;
		if (resolved.source === "redirect" && (!redirect?.project || !sameProject(redirect.project, editor.project))) return undefined;
	}
	for (const other of others) {
		if (sharedDefault && !other.logFile) return undefined;
		const otherFile = other.logFile || (other.project && projectLogPath(other.project));
		if (otherFile && sameProject(file, otherFile)) return undefined;
	}
	return file;
}

function linuxProcessHasFile(pid: number, file: fs.Stats): boolean {
	if (process.platform !== "linux") return false;
	const handles = `/proc/${pid}/fd`;
	// The editor may have many open assets. Fail closed outside the inspection budget.
	const dir = fs.opendirSync(handles);
	try {
		for (let i = 0; i < 512; i++) {
			const entry = dir.readSync();
			if (!entry) break;
			try {
				const handle = fs.statSync(path.join(handles, entry.name));
				if (handle.dev === file.dev && handle.ino === file.ino) return true;
			} catch { /* The editor closed this handle. */ }
		}
	} finally { dir.closeSync(); }
	return false;
}

/** Evidence for a scoped, never-connected editor: its current log records a still-open initial refresh. */
export function hasActiveInitialImport(editor: Editor, others: Editor[], now = Date.now(), defaultPath = defaultEditorLogPath()): boolean {
	const file = importLogPath(editor, others, defaultPath);
	if (!file || !editor.project) return false;
	let fd: number | undefined;
	try {
		fd = fs.openSync(file, fs.constants.O_RDONLY | (fs.constants.O_NONBLOCK ?? 0));
		const stat = fs.fstatSync(fd);
		if (!stat.isFile() || stat.size === 0 || stat.size > MAX_LOG_BYTES || stat.mtimeMs > now + 1000 || now - stat.mtimeMs > MAX_IDLE_MS) return false;
		const bytes = Buffer.alloc(stat.size);
		if (fs.readSync(fd, bytes, 0, bytes.length, 0) !== bytes.length) return false;
		// Ignore partial writes, including the beginning of an Initial Refresh End record.
		if (bytes[bytes.length - 1] !== 10) return false;
		const log = stripExtendedLogPrefix(bytes.toString("utf8"));
		// Several startup headers mean multiple sessions may have contributed phases.
		if ((log.match(/^Date: /gm)?.length ?? 0) > 1) return false;
		const head = log.slice(0, 32 * 1024);
		const project = parseLogProject(head);
		if (!project || !sameProject(project, editor.project)) return false;
		const started = editor.startTimeMs;
		if (started === undefined) {
			if (!linuxProcessHasFile(editor.pid, stat)) return false;
		} else {
			const stamp = /^Date: (\S+)\s*$/m.exec(head);
			const date = stamp ? Date.parse(stamp[1]!) : NaN;
			if (!Number.isFinite(date) || date < started - 1000 || date > started + 60_000 || stat.mtimeMs < started) return false;
		}
		const phases = log.match(/^Application\.AssetDatabase Initial Refresh (?:Start|End)\r?$/gm);
		return phases?.at(-1)?.trimEnd().endsWith(" Start") === true;
	} catch { return false; }
	finally { if (fd !== undefined) fs.closeSync(fd); }
}