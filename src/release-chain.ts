import { callPlayer, discoverPlayerPortFiles, newestPerPort, PlayerDiscoveryError, PlayerSelectionError, selectPlayer, type PlayerSelector } from "./player-bridge.js";
import { PrivatePlayerResponseBudget } from "./player-private-capture.js";
import { sameProjectFolder, type ConnectedEditor, type PortFileInfo } from "./unity-bridge.js";
import type { ServerProcessReport } from "./server-build.js";

type VersionEvidence = { version: string | null; verified: boolean };
type ReleaseAction = { layer: "server" | "editor" | "player"; fix: string };

function reportedString(value: unknown): string | null {
	return typeof value === "string" && value.trim() && value.length <= 256 ? value.trim() : null;
}

/** Project identity must be confirmed by the same live welcome that supplied the version. */
export function releaseEditorEvidence(project: string | null, connection: ConnectedEditor | null, records: readonly PortFileInfo[]) {
	const matches = (candidate?: string | null) => project !== null && !!candidate && sameProjectFolder(project, candidate);
	const connected = connection?.projectConfirmedByWelcome && matches(connection.project) ? connection : null;
	const matching = records.filter((record) => matches(record.project) &&
		(!connected || (record.port === connected.port && (!connected.pid || record.pid === connected.pid))));
	const record = matching.length === 1 ? matching[0] : undefined;
	const portVersion = reportedString(record?.pluginVersion);
	const version = reportedString(connected?.pluginVersion);
	return {
		project,
		pid: connected?.pid ?? null,
		port: connected?.port ?? null,
		version,
		verified: version !== null,
		source: version !== null ? "editorWelcome" as const : null,
		...(portVersion !== null && version === null && {
			lastReported: { version: portVersion, pid: record?.pid ?? null, port: record?.port ?? null, source: "portFile", verified: false },
		}),
	};
}

export async function inspectReleasePlayer(
	selector: PlayerSelector | undefined,
	directories: unknown,
	signal?: AbortSignal,
) {
	if (!selector) return { state: "notRequested", version: null, verified: false };
	const unavailable = (state: string, reason: string, pid?: number) => ({
		state, reason, pid: pid ?? selector.pid ?? null, playerId: selector.playerId ?? null, version: null, verified: false,
	});
	try {
		// Reuse discovery and exact selection. Superseded records cannot supply a token for the current endpoint.
		const records = discoverPlayerPortFiles(directories, { prune: false, maxEntries: 4096 });
		const target = selectPlayer(newestPerPort(records).current, selector);
		if (!target.token) return unavailable("unverified", "missingToken", target.pid);
		const { welcome } = await callPlayer(target, null, {}, 2_500, 2_500, new PrivatePlayerResponseBudget(), signal);
		const playerId = reportedString(welcome.playerId);
		if (playerId !== target.playerId || (welcome.pid !== undefined && welcome.pid !== target.pid))
			return unavailable("unverified", "identityMismatch", target.pid);

		// This release stamps both package version and pid. A legacy welcome can prove reachability but supplies no package version.
		const pidVerified = welcome.pid !== undefined && welcome.pid === target.pid;
		const version = pidVerified ? reportedString(welcome.packageVersion) : null;
		return {
			state: "connected",
			pid: target.pid ?? null,
			pidVerified,
			playerId,
			port: target.port,
			product: reportedString(welcome.product),
			applicationVersion: reportedString(welcome.applicationVersion),
			buildGuid: reportedString(welcome.buildGuid),
			unityVersion: reportedString(welcome.unityVersion),
			protocol: welcome.protocol ?? null,
			version,
			verified: version !== null,
			source: "playerWelcome",
		};
	} catch (error) {
		if (error instanceof PlayerSelectionError) return unavailable("unverified", error.code);
		if (error instanceof PlayerDiscoveryError) return unavailable("unverified", error.message);
		return unavailable("unverified", signal?.aborted ? "canceled" : "handshakeFailed");
	}
}

export function releaseActions(
	installed: { version: string | null; bundledEditorPackageVersion: string | null },
	process: ServerProcessReport | null,
	editor: VersionEvidence,
	editorFix: string | null,
	player: VersionEvidence & { state: string },
): ReleaseAction[] {
	const actions: ReleaseAction[] = [];
	const { version, bundledEditorPackageVersion: bundled } = installed;
	const installationMatches = !!version && version === bundled;
	if (!version || !bundled) {
		actions.push({ layer: "server", fix: "Check that the server and its bundled Editor package both have readable package.json version fields." });
	} else if (!installationMatches) {
		actions.push({ layer: "server", fix: `Repair this Unity MCP installation. The installed server is ${version} and its bundled Editor package is ${bundled}. Install both from the same release before changing the project or rebuilding.` });
	}
	if (process?.restartNeeded)
		actions.push({ layer: "server", fix: process.note ?? `Restart the MCP host to replace server pid ${process.pid}.` });
	if (installationMatches && editorFix)
		actions.push({ layer: "editor", fix: editorFix });

	if (player.state === "connected" && !player.verified) {
		actions.push({ layer: "player", fix: "This player did not report its Unity MCP package version. Launch a development build with a version-reporting PlayerBridge, or rebuild it after confirming the Editor package." });
	} else if (player.state === "unverified") {
		actions.push({ layer: "player", fix: "Check the player ID or PID with unity_list_players and reconnect to the intended running development build." });
	} else if (player.verified && installationMatches && player.version !== version) {
		const precondition = editor.verified && editor.version === version ? "" : `After verifying the Editor package is ${version}, `;
		const remedy = precondition ? "launch" : "Launch";
		actions.push({ layer: "player", fix: `${precondition}${remedy} the ${version} development build or rebuild and replace the running player. Its PlayerBridge reports ${player.version}.` });
	}
	return actions;
}
