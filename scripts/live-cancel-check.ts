/**
 * Live check (not a unit test): cooperative cancellation of a RUNNING wait_for,
 * a detached job round-trip (and a canceled detached execute_menu_item wait),
 * run_tests list and manage_build dryRun — all from
 * ONE bridge process so the in-flight request id is known.
 *
 *   npx tsx scripts/live-cancel-check.ts <projectPath>
 */
import { UnityBridge } from "../src/unity-bridge.js";

const projectPath = process.argv[2];
if (!projectPath) {
	console.error("usage: live-cancel-check.ts <projectPath>");
	process.exit(2);
}

const bridge = new UnityBridge({ projectPath });
const out = (label: string, value: unknown) => console.log(`### ${label}\n${JSON.stringify(value, null, 2).slice(0, 1600)}`);

async function main(): Promise<void> {
	await bridge.connect();

	// 0. Sync waits: immediately true, and a 2 s timeout.
	out("wait_for immediately met", await bridge.callTool("wait_for", {
		condition: { member: "UnityEditor.EditorApplication.isPlaying", op: "equals", value: false }, timeoutSeconds: 5,
	}));
	out("wait_for timed out", await bridge.callTool("wait_for", {
		condition: { member: "UnityEditor.EditorApplication.isPlaying", op: "equals", value: true }, timeoutSeconds: 2, pollIntervalMs: 250, returnHistory: true,
	}));
	out("wait_for permanent failure", await bridge.callTool("wait_for", {
		condition: { member: "UnityEditor.EditorApplication.noSuchMember", op: "equals", value: true }, timeoutSeconds: 5,
	}));

	// 1. Cooperative cancel of a running sync wait.
	const wait = bridge.callTool("wait_for", {
		condition: { member: "UnityEditor.EditorApplication.isPlaying", op: "equals", value: true },
		timeoutSeconds: 60,
	});
	await new Promise((r) => setTimeout(r, 2500));
	const pending = bridge.listPendingToolCalls();
	out("pending while wait runs", pending);
	const target = pending.find((p) => p.tool === "wait_for");
	if (!target) throw new Error("wait_for not in flight");
	out("cancel result", await bridge.cancelRequest(target.id));
	const waitResult = await wait as Record<string, unknown>;
	out("wait result after cancel", { state: waitResult.state, elapsedMs: waitResult.elapsedMs, framesObserved: waitResult.framesObserved });
	if (waitResult.state !== "canceled") throw new Error(`expected canceled, got ${String(waitResult.state)}`);

	// 2. Detached job round-trip with progress from run_command code.
	const submitted = await bridge.callTool("run_command", {
		code: "for (int i = 1; i <= 4; i++) { UnityMCP.McpProgress.Report(\"live job\", $\"step {i}/4\", i, 4); System.Threading.Thread.Sleep(400); UnityMCP.McpCancellation.ThrowIfCancellationRequested(); } return \"job done\";",
	}, { detach: true }) as Record<string, unknown>;
	out("detached submit", submitted);
	await new Promise((r) => setTimeout(r, 700));
	out("job status (running)", await bridge.jobStatus(String(submitted.jobId)));
	await new Promise((r) => setTimeout(r, 2500));
	const done = await bridge.jobStatus(String(submitted.jobId)) as Record<string, unknown>;
	out("job status (done)", done);
	if (done.state !== "completed") throw new Error(`expected completed job, got ${String(done.state)}`);

	// 3. Cancel a running detached job cooperatively.
	const slow = await bridge.callTool("run_command", {
		code: "for (int i = 0; i < 100; i++) { System.Threading.Thread.Sleep(200); UnityMCP.McpCancellation.ThrowIfCancellationRequested(); } return \"never\";",
	}, { detach: true }) as Record<string, unknown>;
	await new Promise((r) => setTimeout(r, 800));
	out("job cancel", await bridge.jobCancel(String(slow.jobId)));
	await new Promise((r) => setTimeout(r, 1200));
	const slowDone = await bridge.jobStatus(String(slow.jobId)) as Record<string, unknown>;
	out("job status after cancel", { state: slowDone.state, result: slowDone.result });

	// 3b. Cancel a detached execute_menu_item artifact wait: the item already
	// ran, so only the wait stops — canceled within ~1 s, not at its timeout.
	const menuWait = await bridge.callTool("execute_menu_item", {
		menuPath: "Window/General/Console", waitForArtifact: "Library/UnityMcpLiveNeverWritten.json", timeoutSeconds: 120,
	}, { detach: true }) as Record<string, unknown>;
	await new Promise((r) => setTimeout(r, 1500));
	out("menu wait (running)", await bridge.jobStatus(String(menuWait.jobId)));
	out("menu wait cancel", await bridge.jobCancel(String(menuWait.jobId)));
	await new Promise((r) => setTimeout(r, 1000));
	const menuDone = await bridge.jobStatus(String(menuWait.jobId)) as Record<string, unknown>;
	out("menu wait after cancel", menuDone);
	if (menuDone.state !== "canceled") throw new Error(`expected the menu wait canceled within 1 s, got ${String(menuDone.state)}`);

	// 4. run_tests list + manage_build dryRun/build_status (test bridge + build report).
	out("run_tests list", await bridge.callTool("run_tests", { action: "list", mode: "edit", filter: "MutationGate" }));
	out("manage_build dryRun", await bridge.callTool("manage_build", { action: "build", dryRun: true, platform: "StandaloneWindows64", outputPath: "Builds/Live/x.exe" }));
	out("manage_build build_status", await bridge.callTool("manage_build", { action: "build_status" }));
	out("manage_build bad target", await bridge.callTool("manage_build", { action: "build", platform: "Nope", outputPath: "x" }));

	// 5. Exit the editor from inside.
	try { await bridge.callTool("run_command", { code: "UnityEditor.EditorApplication.Exit(0); return \"bye\";" }); } catch { /* socket drops */ }
	bridge.destroy();
	console.log("### done");
}

main().catch((err) => {
	console.error(`live check failed: ${err instanceof Error ? err.message : String(err)}`);
	bridge.destroy();
	process.exit(1);
});
