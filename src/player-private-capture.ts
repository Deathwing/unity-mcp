import { spawn } from "node:child_process";
import { createHash } from "node:crypto";
import * as path from "node:path";
import { fileURLToPath } from "node:url";

const MAX_BYTES = 4 * 1024 * 1024;
const MAX_PENDING = 4;
let pending = 0;

/** Aggregate wire budget for private discovery handshakes and the selected player's reply. */
export class PrivatePlayerResponseBudget {
	constructor(private remaining = MAX_BYTES) {}
	consume(text: string): boolean {
		this.remaining -= Buffer.byteLength(text, "utf8");
		return this.remaining >= 0;
	}
}

export class PrivatePlayerResponseTooLarge extends Error {
	constructor(readonly commandSent: boolean) {
		super("The private capture response exceeded its transport byte limit.");
	}
}

function destination(name: unknown): { directory: string; name: string } | undefined {
	const configured = process.env.UNITY_MCP_PRIVATE_RESULT_DIR;
	if (!configured || !path.isAbsolute(configured) || typeof name !== "string") return;
	// One portable filename, no components, streams, shell options, or Win32 special device names.
	if (!/^[a-z0-9][a-z0-9._-]{0,114}\.json$/i.test(name) || /^(con|prn|aux|nul|com[0-9]|lpt[0-9])\./i.test(name)) return;
	const windows = process.platform === "win32";
	if (!windows && process.platform !== "linux") return;
	if (windows && !/^[a-z]:[\\/]/i.test(configured)) return;
	const segments = configured.split(windows ? /[\\/]/ : "/");
	if (segments.some(part => part === "." || part === "..")) return;
	const directory = path.resolve(configured);
	if (directory === path.parse(directory).root) return;
	return { directory, name };
}

function helper(directory: string, name: string) {
	const windows = process.platform === "win32";
	const script = fileURLToPath(new URL(windows ? "../scripts/private-player-capture.ps1" : "../scripts/private-player-capture.py", import.meta.url));
	// Avoid PATH and profiles. The private bytes are binary stdin, never helper arguments or diagnostics.
	const executable = windows ? path.join(process.env.SystemRoot ?? "C:\\Windows", "System32", "WindowsPowerShell", "v1.0", "powershell.exe") : "/usr/bin/python3";
	const args = windows ? ["-NoProfile", "-NonInteractive", "-File", script, directory, name] : ["-I", "-S", script, directory, name];
	return spawn(executable, args, { shell: false, windowsHide: true, stdio: ["pipe", "pipe", "ignore"] });
}

const rejected = () => ({
	success: false, code: "PRIVATE_CAPTURE_REJECTED",
	error: "Private capture could not reserve a new JSON file. Check the host's configured directory, owner-only permissions, platform support and available filename. The player command was not sent.",
});

const failed = () => ({
	success: false, code: "PRIVATE_CAPTURE_FAILED", retryable: false,
	error: "The player command may have run. Private capture did not finish. Verify the application state before sending the command again.",
});

/** Reserve before dispatch so missing permission or an existing name cannot cause a mutation followed by a rejected capture. */
export async function capturePrivatePlayerReply(name: unknown, dispatch: () => Promise<unknown>): Promise<unknown> {
	const target = destination(name);
	if (!target || pending >= MAX_PENDING) return rejected();
	pending++;
	let child: ReturnType<typeof helper> | undefined;
	let closed: Promise<boolean> | undefined;
	let dispatched = false;
	try {
		child = helper(target.directory, target.name);
		const writer = child;
		closed = new Promise<boolean>(resolve => {
			writer.once("error", () => resolve(false));
			writer.once("close", (code, signal) => resolve(code === 0 && !signal));
		});
		writer.stdin.on("error", () => { /* exit status reports write failure without echoing diagnostics */ });
		const ready = await new Promise<boolean>(resolve => {
			const timeout = setTimeout(() => { writer.kill(); resolve(false); }, 30_000);
			let handshake = "";
			writer.stdout.on("data", (chunk: Buffer) => {
				handshake += chunk.toString("ascii");
				if (handshake === "READY\n" || handshake === "READY\r\n") {
					clearTimeout(timeout);
					resolve(true);
				} else if (handshake.length > 7) {
					clearTimeout(timeout);
					writer.kill();
					resolve(false);
				}
			});
			void closed!.then(() => { clearTimeout(timeout); resolve(false); });
		});
		if (!ready) return rejected();

		dispatched = true;
		const json = JSON.stringify(await dispatch());
		if (!json || Buffer.byteLength(json, "utf8") > MAX_BYTES) return failed();
		const data = Buffer.from(json, "utf8");
		const length = Buffer.alloc(4);
		length.writeUInt32BE(data.length);
		writer.stdin.write(length);
		writer.stdin.end(data);
		const timeout = setTimeout(() => writer.kill(), 30_000);
		try {
			if (!(await closed)) return failed();
		} finally { clearTimeout(timeout); }
		return { resultPath: path.join(target.directory, target.name), sha256: createHash("sha256").update(data).digest("hex") };
	} catch (error) {
		if (error instanceof PrivatePlayerResponseTooLarge)
			return {
				success: false, code: "PRIVATE_CAPTURE_FAILED", transmitted: error.commandSent, retryable: false,
				error: error.commandSent
					? "The private response exceeded the capture limit after the command was sent. Verify the player state before retrying."
					: "The handshake exceeded the private capture limit. The player command was not sent.",
			};
		return dispatched ? failed() : rejected();
	} finally {
		// Missing frame/EOF tells the helper to roll back its exclusive reservation.
		if (child && closed) {
			child.stdin.end();
			const timer = setTimeout(() => child?.kill(), 5000);
			try { await closed; } finally { clearTimeout(timer); }
		}
		pending--;
	}
}
