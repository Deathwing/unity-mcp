import "./test-temp.js";
import assert from "node:assert/strict";
import test from "node:test";
import {
	isOwnClaudePluginId,
	isUnityPackageGitUrl,
	parseUnityPackageGitUrl,
	releaseTag,
	REPO_IDENTITY,
	repoIdentityFromManifest,
	UNITY_PACKAGE_GIT_URL,
	unityPackageGitUrlForVersion,
} from "./repo-identity.js";

test("a package at the repository root resolves the Unity package from unity-plugin", () => {
	const identity = repoIdentityFromManifest({ repository: { type: "git", url: "https://github.com/someone/unity-mcp" } });
	assert.equal(identity.repositoryUrl, "https://github.com/someone/unity-mcp");
	assert.equal(identity.unityPackageGitUrl, "https://github.com/someone/unity-mcp.git?path=unity-plugin");
});

test("a package in a subfolder prefixes the Unity package path with repository.directory", () => {
	const identity = repoIdentityFromManifest({ repository: { url: "https://github.com/someone/servers", directory: "/unity-mcp/" } });
	assert.equal(identity.unityPackageGitUrl, "https://github.com/someone/servers.git?path=unity-mcp/unity-plugin");
});

test("npm's git+ prefix, a .git suffix, a trailing slash and the string form are normalised", () => {
	const expected = "https://github.com/someone/unity-mcp.git?path=unity-plugin";
	assert.equal(repoIdentityFromManifest({ repository: { url: "git+https://github.com/someone/unity-mcp.git" } }).unityPackageGitUrl, expected);
	assert.equal(repoIdentityFromManifest({ repository: "https://github.com/someone/unity-mcp/" }).unityPackageGitUrl, expected);
});

test("a manifest without a repository URL is refused", () => {
	assert.throws(() => repoIdentityFromManifest({}), /repository URL/);
	assert.throws(() => repoIdentityFromManifest({ repository: { directory: "unity-mcp" } }), /repository URL/);
	assert.throws(() => repoIdentityFromManifest(null), /repository URL/);
});

test("this package's own manifest yields a GitHub URL for the Unity package", () => {
	assert.match(REPO_IDENTITY.repositoryUrl, /^https:\/\/github\.com\/[^/]+\/[^/]+$/);
	assert.match(UNITY_PACKAGE_GIT_URL, /^https:\/\/github\.com\/[^/]+\/[^/]+\.git\?path=(?:[^/]+\/)*unity-plugin$/);
	assert.equal(isUnityPackageGitUrl(UNITY_PACKAGE_GIT_URL), true);
});

const [, packagePath] = /\?path=(.+)$/.exec(UNITY_PACKAGE_GIT_URL) ?? [];
const ownerRepo = REPO_IDENTITY.repositoryUrl.replace(/^https:\/\/github\.com\//, "");

test("every spelling Unity accepts for the package's git URL is recognised, pinned or not", () => {
	const base = REPO_IDENTITY.repositoryUrl;
	const forms: Array<[string, string | null]> = [
		[`${base}.git?path=${packagePath}`, null],
		[`${base}?path=${packagePath}`, null],
		[`${base}/?path=${packagePath}`, null],
		[`${base}.git/?path=${packagePath}`, null],
		[`${base.replace("https://github.com", "HTTPS://GitHub.COM")}.git?path=${packagePath}`, null],
		[`${base}.git?path=/${packagePath}`, null],
		[`${base}.git?path=${packagePath}/`, null],
		[`${base}.git?path=/${packagePath}/`, null],
		[`git+${base}.git?path=${packagePath}`, null],
		[`git@github.com:${ownerRepo}.git?path=${packagePath}`, null],
		[`ssh://git@github.com/${ownerRepo}.git?path=${packagePath}`, null],
		[`http://github.com/${ownerRepo}.git?path=${packagePath}`, null],
		[`git://github.com/${ownerRepo}.git?path=${packagePath}`, null],
		[`${base}.git?path=${packagePath}#v1.0.0`, "v1.0.0"],
		[`${base}.git?path=/${packagePath}/#main`, "main"],
		[`${base}?path=${packagePath}#0123456789abcdef0123456789abcdef01234567`, "0123456789abcdef0123456789abcdef01234567"],
		[`${base}.git?path=${packagePath}#`, null],
	];
	for (const [form, revision] of forms) {
		assert.deepEqual(parseUnityPackageGitUrl(form), { revision }, form);
		assert.equal(isUnityPackageGitUrl(form), true, form);
	}
});

test("other repositories, folders and malformed URLs are not this package", () => {
	const base = REPO_IDENTITY.repositoryUrl;
	for (const form of [
		"https://github.com/someone/else.git?path=unity-plugin",
		`${base}.git?path=other`,
		`${base}.git`,
		`${base}.git#v1.0.0?path=${packagePath}`,
		`${base}.git?path=${packagePath}&ref=main`,
		`${base}/tree/main?path=${packagePath}`,
		"file:../unity-plugin",
		"1.0.0",
		"",
	]) {
		assert.equal(parseUnityPackageGitUrl(form), null, form);
	}
});

test("source:\"github\" pins the git URL to the release tag v<version>, path before the revision", () => {
	assert.equal(releaseTag("1.0.0"), "v1.0.0");
	assert.equal(unityPackageGitUrlForVersion("1.0.0"), `${UNITY_PACKAGE_GIT_URL}#v1.0.0`);
	assert.match(unityPackageGitUrlForVersion("1.0.0"), /\.git\?path=[^#]+#v1\.0\.0$/);
	assert.deepEqual(parseUnityPackageGitUrl(unityPackageGitUrlForVersion("1.0.0")), { revision: "v1.0.0" });
});

test("the Claude Code plugin is recognised under its own marketplace's id", () => {
	assert.equal(isOwnClaudePluginId("unity-mcp@unity-mcp"), true);
	assert.equal(isOwnClaudePluginId("unity@unity-agent-plugin"), false);
	assert.equal(isOwnClaudePluginId("unity-mcp@someone-else"), false);
});
