import "./test-temp.js";
import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { mkdir, mkdtemp, readFile, readdir, realpath, symlink, writeFile } from "node:fs/promises";
import { createServer, type ServerResponse } from "node:http";
import type { AddressInfo } from "node:net";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test, { type TestContext } from "node:test";
import { PNG } from "pngjs";
import { runAssetProvider } from "./asset-provider.js";

const args = { action: "quote", name: "Lagoon", prompt: "sea foam", size: "1024x1024" };
const png = PNG.sync.write(new PNG({ width: 1024, height: 1024 }));
const inline = (bytes: Buffer) => JSON.stringify({ data: [{ b64_json: bytes.toString("base64") }] });

async function setup(t: TestContext) {
	const project = await realpath(await mkdtemp(join(tmpdir(), "provider-")));
	const folder = join(project, "Assets", "UnityMcpStage");
	await mkdir(folder, { recursive: true });
	const mock = {
		calls: 0, body: "", auth: "" as string | undefined,
		send: (res: ServerResponse) => { res.end(inline(png)); },
	};
	const server = createServer(async (req, res) => {
		mock.calls++;
		mock.auth = req.headers.authorization;
		for await (const chunk of req) mock.body += chunk;
		res.setHeader("Content-Type", "application/json");
		mock.send(res);
	});
	await new Promise<void>(ok => server.listen(0, "127.0.0.1", ok));
	const origin = "http://127.0.0.1:" + (server.address() as AddressInfo).port;
	const config = { UNITY_MCP_IMAGE_ENDPOINT: origin + "/private-path", UNITY_MCP_IMAGE_MODEL: "demo", UNITY_MCP_IMAGE_KEY: "private-token" };
	const before = new Map(Object.keys(config).map(key => [key, process.env[key]]));
	Object.assign(process.env, config);
	t.after(() => {
		server.close();
		server.closeAllConnections();
		for (const [key, value] of before) {
			if (value === undefined) delete process.env[key];
			else process.env[key] = value;
		}
	});
	const run = (overrides = {}, signal?: AbortSignal) => runAssetProvider({ ...args, ...overrides }, project, signal);
	const generate = async () => ({ action: "generate", confirm: true, expectedPlanHash: (await run()).planHash });
	return { project, folder, origin, mock, run, generate };
}

test("quotes offline and publishes one approved PNG despite concurrent replays", async t => {
	const { folder, origin, mock, run } = await setup(t);
	const quote = await run();
	assert.deepEqual(quote.plan, {
		operation: "images.generate", origin, provider: "loopback", model: "demo", size: args.size, count: 1,
		destination: "Assets/UnityMcpStage/Lagoon.png", inputSha256: createHash("sha256").update(args.prompt).digest("hex"),
		cost: "Unknown. The provider may charge for this request.",
	});
	assert.equal(mock.calls, 0);
	const approval = { action: "generate", expectedPlanHash: quote.planHash, confirm: true };
	const outcomes = await Promise.all([run(approval), run(approval)]);
	assert.equal(outcomes.filter(o => o.success).length, 1);
	assert.equal(mock.calls, 1);
	assert.equal(mock.auth, "Bearer private-token");
	assert.deepEqual(JSON.parse(mock.body), { prompt: args.prompt, model: "demo", n: 1, size: args.size });
	assert.doesNotMatch(JSON.stringify([quote, outcomes]), /private-|sea foam/);
	const staged = await readFile(join(folder, "Lagoon.png"));
	assert.equal(createHash("sha256").update(staged).digest("hex"), outcomes.find(o => o.success)?.sha256);
	assert.deepEqual(await readdir(folder), ["Lagoon.png"]);
});

test("rejects changed plans, untrusted arguments, absent config and cancellation before dispatch", async t => {
	const { run, generate, mock } = await setup(t);
	const approval = await generate();
	for (const edit of [{ confirm: false }, { name: "Other" }, { size: "1024x1536" }, { prompt: "changed" },
		{ name: "../out" }, { name: "NUL" }, { prompt: "https://example.invalid" }, { endpoint: "private-url" },
		{ apiKey: "private-key" }, { files: ["Assets/a"] }]) {
		const result = await run({ ...approval, ...edit });
		assert.equal(result.success, false);
		assert.doesNotMatch(JSON.stringify(result), /private-/);
	}
	assert.equal((await run(approval, AbortSignal.abort())).code, "CANCELED");
	process.env.UNITY_MCP_IMAGE_KEY = "other";
	assert.equal((await run(approval)).code, "APPROVAL_REQUIRED");
	process.env.UNITY_MCP_IMAGE_ENDPOINT = "http://example.invalid";
	assert.equal((await run()).code, "PROVIDER_CONFIG");
	delete process.env.UNITY_MCP_IMAGE_ENDPOINT;
	assert.equal((await run()).code, "PROVIDER_CONFIG");
	assert.equal(mock.calls, 0);
});

test("rejects redirects, errors, URL responses, malformed images and oversized bodies without retry", async t => {
	const { run, generate, mock, folder, origin } = await setup(t);
	const wrongSize = Buffer.from(png);
	wrongSize.writeUInt32BE(0xffffffff, 16);
	const corrupt = Buffer.from(png);
	corrupt[29] ^= 1;
	const responses: Array<(res: ServerResponse) => void> = [
		res => res.writeHead(307, { location: origin + "/other" }).end(),
		res => res.writeHead(429).end("private-error"),
		res => res.end(JSON.stringify({ data: [{ url: origin }] })),
		res => res.end(inline(wrongSize)), res => res.end(inline(corrupt)),
		res => res.end(inline(Buffer.concat([png, png]))),
		res => res.end(Buffer.alloc(12 * 1024 * 1024 + 1)),
	];
	for (const send of responses) {
		mock.send = send;
		const approval = await generate();
		const result = await run(approval);
		assert.equal(result.success, false);
		assert.equal(result.providerAttempted, true);
		assert.doesNotMatch(JSON.stringify(result), /private-/);
		assert.equal((await run(approval)).code, "APPROVAL_REQUIRED");
	}
	assert.equal(mock.calls, responses.length);
	assert.deepEqual(await readdir(folder), []);
});

test("checks links, metadata and concurrent writes before publication", async t => {
	const { run, generate, mock, folder, project } = await setup(t);
	await writeFile(join(folder, "Other.png.meta"), "existing");
	assert.equal((await run({ name: "Other" })).code, "STAGE_CONFLICT");
	const alias = join(tmpdir(), "alias-" + Date.now());
	await symlink(project, alias, "junction");
	assert.equal((await runAssetProvider(args, alias)).code, "STAGE_PATH");
	assert.equal(mock.calls, 0);
	const target = join(folder, "Lagoon.png");
	mock.send = async res => { await writeFile(target, "new"); res.end(inline(png)); };
	assert.equal((await run(await generate())).code, "STAGE_CONFLICT");
	assert.equal(await readFile(target, "utf8"), "new");
});
