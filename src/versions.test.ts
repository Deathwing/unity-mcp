import "./test-temp.js";
import assert from "node:assert/strict";
import * as fs from "node:fs";
import * as path from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";
import { releaseTag, REPO_IDENTITY, unityPackageGitUrlForVersion } from "./repo-identity.js";

// The server, the Unity package and the unity-mcp-ui mod share one version
// number. A release bumps it in every manifest below, and the tag in the
// marketplace; these tests name the file that was missed.

const packageRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");

function readJson(file: string): Record<string, unknown> {
	return JSON.parse(fs.readFileSync(path.join(packageRoot, file), "utf8")) as Record<string, unknown>;
}

function versionOf(file: string, read: (manifest: Record<string, unknown>) => unknown): { file: string; version: unknown } {
	return { file, version: read(readJson(file)) };
}

test("every manifest carries the same version", () => {
	const versions = [
		versionOf("package.json", (m) => m.version),
		versionOf("package-lock.json", (m) => m.version),
		{ ...versionOf("package-lock.json", (m) => (m.packages as Record<string, Record<string, unknown>> | undefined)?.[""]?.version), file: 'package-lock.json (packages[""])' },
		versionOf(".claude-plugin/plugin.json", (m) => m.version),
		versionOf("unity-plugin/package.json", (m) => m.version),
		versionOf("claude-ui/.claude-plugin/plugin.json", (m) => m.version),
	];
	const expected = versions[0].version;
	assert.equal(typeof expected, "string", "package.json has no version");
	assert.match(expected as string, /^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?$/, `package.json version ${String(expected)} is not a semantic version`);
	for (const { file, version } of versions.slice(1)) {
		assert.equal(version, expected, `${file} has version ${String(version)}, package.json has ${String(expected)}`);
	}
});

test("the compiled PlayerBridge reports the Unity package release", () => {
	const file = "unity-plugin/Runtime/PlayerBridge.cs";
	const source = fs.readFileSync(path.join(packageRoot, file), "utf8");
	const version = /private const string PackageVersion = "([^"]+)";/.exec(source)?.[1];
	assert.equal(version, readJson("unity-plugin/package.json").version, `${file} must carry the Unity package version`);
});

// The marketplace pins both plugins to the release tag, so a plugin install is
// always a released version, never unreleased work on main.
test("the marketplace installs both plugins from this release's tag", () => {
	const tag = releaseTag(readJson("package.json").version as string);
	const plugins = readJson(".claude-plugin/marketplace.json").plugins as Array<Record<string, unknown>>;
	const ownerRepo = REPO_IDENTITY.repositoryUrl.replace(/^https:\/\/github\.com\//, "");
	assert.deepEqual(
		Object.fromEntries(plugins.map((plugin) => [plugin.name, plugin.source])),
		{
			"unity-mcp": { source: "github", repo: ownerRepo, ref: tag },
			"unity-mcp-ui": { source: "git-subdir", url: `${REPO_IDENTITY.repositoryUrl}.git`, path: "claude-ui", ref: tag },
		},
		`.claude-plugin/marketplace.json must install each plugin from this repository at ${tag}`,
	);
});

// No manifest carries these: the install guides quote the Unity package's git URL at the release tag, and the showcase names the server it was made with.
test("the install guides and the showcase name this release", () => {
	const version = readJson("package.json").version as string;
	const read = (file: string) => fs.readFileSync(path.join(packageRoot, file), "utf8");
	for (const file of ["README.md", "docs/install.md", "unity-plugin/README.md"]) {
		const pinned = (read(file).match(/https:\/\/[^\s)\]`'"<>]+\?path=unity-plugin#[^\s)\]`'"<>]+/g) ?? []).map((url) => url.replace(/\.$/, ""));
		assert.ok(pinned.length > 0, `${file} no longer shows the pinned git URL`);
		for (const url of pinned) assert.equal(url, unityPackageGitUrlForVersion(version), `${file} pins the Unity package to another release`);
	}
	const named = [...read("showcase/README.md").matchAll(/Unity MCP (\d+\.\d+\.\d+) server/g)].map((match) => match[1]);
	assert.ok(named.length > 0, "showcase/README.md no longer names the server version");
	assert.deepEqual([...new Set(named)], [version], "showcase/README.md names another server version");
});
