import "./test-temp.js";
import assert from "node:assert/strict";
import * as fs from "node:fs";
import { createRequire } from "node:module";
import * as path from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";

const packageRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
const require = createRequire(import.meta.url);
const launcher = require(path.join(packageRoot, "bin", "launch.cjs")) as {
	nodeVersionProblem(version: string): string | null;
	MIN_NODE_MAJOR: number;
};

// Regression: no engines field, while @hono/node-server 2.x (the SDK's
// HTTP stack) requires Node 20 — an old Node failed deep inside a dependency.
test("package.json engines and the launcher agree on Node.js 20+", () => {
	const pkg = JSON.parse(fs.readFileSync(path.join(packageRoot, "package.json"), "utf8")) as { engines?: { node?: string } };
	assert.equal(pkg.engines?.node, `>=${launcher.MIN_NODE_MAJOR}`);
	assert.equal(launcher.MIN_NODE_MAJOR, 20);
	assert.equal(launcher.nodeVersionProblem("v20.0.0"), null);
	assert.equal(launcher.nodeVersionProblem("v22.14.0"), null);
	assert.match(String(launcher.nodeVersionProblem("v18.20.4")), /Node\.js 20 or newer; this is v18\.20\.4/);
});

// Regression: the lockfile still carried version 2.4.1.
test("package-lock.json is in sync with package.json's version and engines", () => {
	const pkg = JSON.parse(fs.readFileSync(path.join(packageRoot, "package.json"), "utf8")) as { version: string; engines?: unknown };
	const lock = JSON.parse(fs.readFileSync(path.join(packageRoot, "package-lock.json"), "utf8")) as {
		version: string;
		packages: Record<string, { version?: string; engines?: unknown }>;
	};
	assert.equal(lock.version, pkg.version);
	assert.equal(lock.packages[""].version, pkg.version);
	assert.deepEqual(lock.packages[""].engines, pkg.engines);
});
