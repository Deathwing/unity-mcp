// Where this package is published. Everything that names the repository is
// derived here, so moving the package to another repository means changing
// package.json's `repository` field (and .claude-plugin/plugin.json) and
// nothing in the sources.

import * as fs from "node:fs";
import * as path from "node:path";
import { fileURLToPath } from "node:url";

export interface RepoIdentity {
	/** https://github.com/<owner>/<repo>, without a trailing slash or ".git". */
	repositoryUrl: string;
	/** Git URL Unity's Package Manager resolves the editor package from. */
	unityPackageGitUrl: string;
}

/** Folder of the Unity package, relative to this package's root. */
const UNITY_PACKAGE_DIR = "unity-plugin";

function isRecord(value: unknown): value is Record<string, unknown> {
	return typeof value === "object" && value !== null && !Array.isArray(value);
}

/**
 * Reads the identity from a package.json. `repository` is npm's field: a URL,
 * or `{ url, directory }` where `directory` is this package's folder inside a
 * repository that holds more than one package.
 */
export function repoIdentityFromManifest(manifest: unknown): RepoIdentity {
	const repository = isRecord(manifest) ? manifest.repository : undefined;
	const rawUrl = typeof repository === "string" ? repository : isRecord(repository) ? repository.url : undefined;
	if (typeof rawUrl !== "string" || rawUrl.trim() === "") {
		throw new Error("package.json has no repository URL");
	}
	const repositoryUrl = rawUrl.trim().replace(/^git\+/, "").replace(/\/+$/, "").replace(/\.git$/, "");
	const rawDirectory = isRecord(repository) && typeof repository.directory === "string" ? repository.directory : "";
	const directory = rawDirectory.replace(/\\/g, "/").replace(/^\/+|\/+$/g, "");
	const packagePath = directory ? `${directory}/${UNITY_PACKAGE_DIR}` : UNITY_PACKAGE_DIR;
	return { repositoryUrl, unityPackageGitUrl: `${repositoryUrl}.git?path=${packagePath}` };
}

const packageRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");

export const REPO_IDENTITY: RepoIdentity = repoIdentityFromManifest(
	JSON.parse(fs.readFileSync(path.join(packageRoot, "package.json"), "utf8")),
);

/**
 * The Unity package's git URL without a revision. `unity_install_package
 * {source:"github"}` writes it pinned to this release (unityPackageGitUrlForVersion).
 */
export const UNITY_PACKAGE_GIT_URL = REPO_IDENTITY.unityPackageGitUrl;

/** The release tag of a version: the server and the Unity package share it, so v<version>. */
export function releaseTag(version: string): string {
	return `v${version}`;
}

/** The git URL pinned to a release: `<UNITY_PACKAGE_GIT_URL>#v<version>` (the path comes before the revision). */
export function unityPackageGitUrlForVersion(version: string): string {
	return `${UNITY_PACKAGE_GIT_URL}#${releaseTag(version)}`;
}

interface GitUrlParts {
	/** host/owner/repo, lower case: GitHub resolves owner and repository case-insensitively. */
	repository: string;
	/** The ?path= value without leading or trailing slashes; null when the URL has no path parameter. */
	packagePath: string | null;
	/** Everything after #, or null. */
	revision: string | null;
}

/**
 * Splits a git URL the way Unity's Package Manager reads it:
 * `<repository>[.git][/]?path=<folder>#<revision>`, the path before the
 * revision. Accepts https, http, git://, ssh:// and scp-style (git@host:owner/repo)
 * URLs, an optional git+ prefix, any case in scheme and host, a leading or
 * trailing slash in the path value. Null for anything else.
 */
function splitGitUrl(reference: string): GitUrlParts | null {
	let rest = reference.trim().replace(/^git\+/i, "");
	let revision: string | null = null;
	const hash = rest.indexOf("#");
	if (hash >= 0) {
		revision = rest.slice(hash + 1).trim() || null;
		rest = rest.slice(0, hash);
	}
	let query = "";
	const question = rest.indexOf("?");
	if (question >= 0) {
		query = rest.slice(question + 1);
		rest = rest.slice(0, question);
	}
	const match = /^(?:(?:https?|git|ssh):\/\/(?:[^@/]+@)?([^/:]+)(?::\d+)?\/|[^@/:]+@([^/:]+):)(.+)$/i.exec(rest);
	if (!match) return null;
	const host = (match[1] ?? match[2]).toLowerCase();
	const repoPath = match[3].replace(/\/+$/, "").replace(/\.git$/i, "").replace(/^\/+/, "");
	if (!/^[^/]+\/[^/]+$/.test(repoPath)) return null;

	let packagePath: string | null = null;
	for (const pair of query.split("&").filter((p) => p.length > 0)) {
		const eq = pair.indexOf("=");
		const key = eq >= 0 ? pair.slice(0, eq) : pair;
		if (key !== "path" || packagePath !== null) return null;
		let value = eq >= 0 ? pair.slice(eq + 1) : "";
		try {
			value = decodeURIComponent(value);
		} catch {
			return null;
		}
		packagePath = value.replace(/\\/g, "/").replace(/^\/+|\/+$/g, "");
	}
	return { repository: `${host}/${repoPath.toLowerCase()}`, packagePath, revision };
}

/** What a recognised git URL of this package says. */
export interface UnityPackageGitReference {
	/** The #revision (tag, branch or commit), or null for an unpinned URL. */
	revision: string | null;
}

const CURRENT_LOCATION = splitGitUrl(UNITY_PACKAGE_GIT_URL);

/**
 * Reads a Packages/manifest.json value as a git URL of this package, in any
 * spelling Unity accepts for the same repository and folder, pinned or not.
 * Null when it is not one.
 */
export function parseUnityPackageGitUrl(reference: string): UnityPackageGitReference | null {
	const parts = splitGitUrl(reference);
	if (!parts || !CURRENT_LOCATION) return null;
	if (parts.repository !== CURRENT_LOCATION.repository || parts.packagePath !== CURRENT_LOCATION.packagePath) return null;
	return { revision: parts.revision };
}

export function isUnityPackageGitUrl(reference: string): boolean {
	return parseUnityPackageGitUrl(reference) !== null;
}

/** `<plugin>@<marketplace>` ids this server's Claude Code plugin is installed under: the repository's own marketplace. */
export const OWN_CLAUDE_PLUGIN_IDS: readonly string[] = ["unity-mcp@unity-mcp"];

export function isOwnClaudePluginId(id: string): boolean {
	return OWN_CLAUDE_PLUGIN_IDS.includes(id);
}
