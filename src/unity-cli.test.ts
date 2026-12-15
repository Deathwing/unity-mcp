import "./test-temp.js";
import assert from "node:assert/strict";
import type * as child_process from "node:child_process";
import test from "node:test";
import {
	forgetRecompileUnsupported,
	listEditorsViaCli,
	parseEditorsJson,
	requestRecompileViaCli,
	resetRecompileState,
	resetUnityCliCache,
	setUnityCliLauncher,
	setUnityCliEnvironmentLoader,
	type UnityCliLauncher,
} from "./unity-cli.js";

/** One launch the code under test made, plus the handles to drive it. */
interface StubCall {
	args: string[];
	options: child_process.ExecFileOptions & { encoding: "utf8" };
	/** Signals the child received — the real execFile timeout sends SIGTERM. */
	signals: string[];
	finish(stdout: string, error?: child_process.ExecFileException | null): void;
}

/**
 * Stand in for the `unity` binary. The child is never spawned: what these
 * tests are about is whether it would be signalled and how long we wait on it,
 * both of which live on our side of execFile.
 */
function stubCli(): { calls: StubCall[]; restore: () => void } {
	const previousEnv = process.env.UNITY_CLI_PATH;
	// Any existing file satisfies findUnityCli's UNITY_CLI_PATH branch.
	process.env.UNITY_CLI_PATH = process.execPath;
	resetUnityCliCache();
	resetRecompileState();

	const calls: StubCall[] = [];
	const launcher: UnityCliLauncher = (_file, args, options, callback) => {
		const signals: string[] = [];
		calls.push({
			args,
			options,
			signals,
			finish: (stdout, error = null) => callback(error, stdout, ""),
		});
		return {
			kill: (signal?: string) => {
				signals.push(signal ?? "SIGTERM");
				return true;
			},
		} as unknown as child_process.ChildProcess;
	};
	setUnityCliLauncher(launcher);
	setUnityCliEnvironmentLoader(async()=>({...process.env,APPDATA:"fixture-appdata"}));

	return {
		calls,
		restore: () => {
			setUnityCliLauncher(null);
			setUnityCliEnvironmentLoader(null);
			resetRecompileState();
			if (previousEnv === undefined) delete process.env.UNITY_CLI_PATH;
			else process.env.UNITY_CLI_PATH = previousEnv;
			resetUnityCliCache();
		},
	};
}

function captureStderr(): { lines: string[]; restore: () => void } {
	const stream = process.stderr as unknown as { write: (chunk: unknown) => boolean };
	const original = stream.write;
	const lines: string[] = [];
	stream.write = (chunk: unknown) => {
		lines.push(String(chunk));
		return true;
	};
	return { lines, restore: () => { stream.write = original; } };
}

const tick = () => new Promise((resolve) => setTimeout(resolve, 0));

const OK = JSON.stringify({ success: true, command: "recompile" });

test("a recompile that outlives the soft deadline is answered without killing the child", async () => {
	// Regression: the call was execFile'd with a 15s timeout, so Unity — which
	// runs recompile on its main thread, exactly when the bridge is down — got
	// SIGTERM'd mid-request and logged "Unable to write data to the transport
	// connection" into the user's console on every outage.
	const stub = stubCli();
	const stderr = captureStderr();
	try {
		const outcome = await requestRecompileViaCli("/work/alpha", 20);
		assert.deepEqual(outcome, { requested: true });

		const call = stub.calls[0];
		assert.equal(stub.calls.length, 1);
		assert.equal(call.options.timeout, undefined, "no execFile timeout: the child must not be signalled");
		assert.equal(call.options.env?.APPDATA, "fixture-appdata", "Unity CLI inherits the restored launch environment");
		assert.deepEqual(call.signals, []);

		// The child is still ours to complete, and its real outcome is logged.
		call.finish(OK);
		await tick();
		assert.match(stderr.lines.join(""), /recompile requested earlier finished/);
	} finally {
		stderr.restore();
		stub.restore();
	}
});

test("the in-flight guard suppresses a second concurrent request", async () => {
	// The nudge loop fires every 8s while the bridge is down; without this the
	// requests stacked, up to MAX_NUDGES_PER_OUTAGE at a time.
	const stub = stubCli();
	try {
		const first = requestRecompileViaCli("/work/alpha", 5_000);
		await tick();

		const second = await requestRecompileViaCli("/work/alpha", 5_000);
		assert.equal(second.requested, false);
		assert.equal(second.pending, true);
		assert.equal(stub.calls.length, 1, "the pending request is reused, not re-launched");

		stub.calls[0].finish(OK);
		assert.deepEqual(await first, { requested: true });

		// Once it settles the guard lifts again.
		void requestRecompileViaCli("/work/alpha", 5_000);
		await tick();
		assert.equal(stub.calls.length, 2);
		stub.calls[1].finish(OK);
	} finally {
		stub.restore();
	}
});

test("a command-level failure is remembered until the server forgets it", async () => {
	// The CLI reports "this project has no Pipeline package" in the JSON
	// envelope with exit code 0, and it will not start working later in the
	// same outage — so the remaining attempts skip the CLI. The server
	// forgets it on the next successful connection.
	const stub = stubCli();
	try {
		const pending = requestRecompileViaCli("/work/alpha", 5_000);
		await tick();
		stub.calls[0].finish(JSON.stringify({
			success: false,
			errors: [{ message: "No Pipeline package in the project" }],
		}));
		assert.deepEqual(await pending, {
			requested: false,
			reason: "No Pipeline package in the project",
		});

		// Same reason, no second launch: nudgeUnityToCompile still logs it.
		assert.deepEqual(await requestRecompileViaCli("/work/alpha", 5_000), {
			requested: false,
			reason: "No Pipeline package in the project",
		});
		assert.equal(stub.calls.length, 1);

		// A reconnect ends the outage — the next one gets a fresh try.
		forgetRecompileUnsupported();
		const retry = requestRecompileViaCli("/work/alpha", 5_000);
		await tick();
		assert.equal(stub.calls.length, 2);
		stub.calls[1].finish(OK);
		assert.deepEqual(await retry, { requested: true });
	} finally {
		stub.restore();
	}
});

test("forgetting the capability flag does not release the in-flight guard", async () => {
	const stub = stubCli();
	try {
		const first = requestRecompileViaCli("/work/alpha", 5_000);
		await tick();
		forgetRecompileUnsupported();
		assert.deepEqual(await requestRecompileViaCli("/work/alpha", 5_000), {
			requested: false,
			pending: true,
			reason: "a recompile request is already in flight",
		});
		assert.equal(stub.calls.length, 1);
		stub.calls[0].finish(OK);
		assert.deepEqual(await first, { requested: true });
	} finally {
		stub.restore();
	}
});

test("a slow recompile never sets the capability flag", async () => {
	const stub = stubCli();
	const stderr = captureStderr();
	try {
		assert.deepEqual(await requestRecompileViaCli("/work/alpha", 20), { requested: true });
		// It ends badly — but only after we stopped waiting, which says nothing
		// about whether the command is supported.
		stub.calls[0].finish("", Object.assign(new Error("killed"), { code: 1 }));
		await tick();

		const next = requestRecompileViaCli("/work/alpha", 20);
		await tick();
		assert.equal(stub.calls.length, 2, "the next outage still tries the CLI");
		stub.calls[1].finish(OK);
		assert.deepEqual(await next, { requested: true });
	} finally {
		stderr.restore();
		stub.restore();
	}
});

test("listEditorsViaCli still runs under a killing timeout", async () => {
	// `unity editors` only reads local install metadata, so the deadline that
	// is wrong for recompile is right here.
	const stub = stubCli();
	try {
		const pending = listEditorsViaCli(1_234);
		await tick();
		assert.equal(stub.calls[0].options.timeout, 1_234);

		stub.calls[0].finish(JSON.stringify([{ version: "6000.2.10f1" }]));
		assert.deepEqual(await pending, [{ version: "6000.2.10f1" }]);
	} finally {
		stub.restore();
	}
});

// Regression: the current CLI wraps the list in a command envelope
// ({success, command, data:[…]}), which was not unwrapped — every editor was
// missed. Captured from `unity editors --format json` (Unity CLI, Windows).
const CAPTURED_EDITORS_ENVELOPE = `{
  "success": true,
  "command": "editors",
  "data": [
    { "version": "6000.7.0b2", "alias": "6.7.0b2", "architecture": "x86_64", "default": false },
    { "version": "6000.3.25f1", "alias": "6.3.25f1", "architecture": "x86_64", "default": false },
    { "version": "6000.6.4f1", "alias": "6.6.4f1", "architecture": "x86_64", "location": "C:\\\\Program Files\\\\Unity\\\\Hub\\\\Editor\\\\6000.6.4f1\\\\Editor\\\\Unity.exe", "modules": "", "default": false },
    { "version": "2022.3.62f2", "alias": "", "architecture": "x86_64", "location": "C:\\\\Program Files\\\\Unity\\\\Hub\\\\Editor\\\\2022.3.62f2\\\\Editor\\\\Unity.exe", "modules": "", "default": false }
  ],
  "errors": [],
  "warnings": []
}`;

test("listEditorsViaCli unwraps the CLI's {success, command, data} envelope", async () => {
	const stub = stubCli();
	try {
		const pending = listEditorsViaCli(1_234);
		await tick();
		stub.calls[0].finish(CAPTURED_EDITORS_ENVELOPE);
		const editors = await pending;
		assert.deepEqual(editors?.map((e) => e.version), ["6000.7.0b2", "6000.3.25f1", "6000.6.4f1", "2022.3.62f2"]);
		assert.equal(editors?.[2].location, "C:\\Program Files\\Unity\\Hub\\Editor\\6000.6.4f1\\Editor\\Unity.exe");
	} finally {
		stub.restore();
	}
});

test("parseEditorsJson accepts every known shape and rejects a failed envelope", () => {
	assert.deepEqual(parseEditorsJson([{ version: "a" }]), [{ version: "a" }]);
	assert.deepEqual(parseEditorsJson({ editors: [{ version: "b" }] }), [{ version: "b" }]);
	assert.deepEqual(parseEditorsJson({ success: true, data: [{ version: "c" }] }), [{ version: "c" }]);
	assert.deepEqual(parseEditorsJson({ success: true, data: { editors: [{ version: "d" }] } }), [{ version: "d" }]);
	assert.equal(parseEditorsJson({ success: false, data: [], errors: [{ message: "x" }] }), null);
	assert.equal(parseEditorsJson({ success: true }), null);
	assert.equal(parseEditorsJson("nope"), null);
});

test("a SIGTERM'd editors listing degrades to the Hub scan", async () => {
	const stub = stubCli();
	try {
		const pending = listEditorsViaCli(1_234);
		await tick();
		stub.calls[0].finish("", Object.assign(new Error("timed out"), { killed: true, signal: "SIGTERM" as const }));
		assert.equal(await pending, null);
	} finally {
		stub.restore();
	}
});
