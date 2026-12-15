import "./test-temp.js";
import assert from "node:assert/strict";
import test from "node:test";
import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { InMemoryTransport } from "@modelcontextprotocol/sdk/inMemory.js";
import { ResourceListChangedNotificationSchema, ResourceUpdatedNotificationSchema } from "@modelcontextprotocol/sdk/types.js";
import { setTimeout as delay } from "node:timers/promises";
import { ResourceSubscriptions } from "./resource-subscriptions.js";
import { parseDisabledUnityTools } from "./disabled-tools.js";
import { createUnityMcpCore } from "./server-core.js";
import { currentSessionScope } from "./session-scope.js";
import { UnityBridge } from "./unity-bridge.js";

const catalog = "unity://server/tools";
const instances = "unity://server/instances";
const builtin = "unity://project/info";
const summary = "unity://custom/summary";
const item = "unity://custom/items/42";
const template = { name: "Item", uriTemplate: "unity://custom/items/{id}", mimeType: "text/plain" };

class ResourceBridge extends UnityBridge {
	online = true;
	legacy = false;
	blocked = false;
	reply?: { uri: string; text?: string; blob?: string; mimeType: string };
	builtins = false;
	graphics = false;
	revision = "1";
	reads: unknown[] = [];
	scopes: Array<string | undefined> = [];

	override get isConnected() { return this.online; }
	override async send(message: Record<string, unknown>) {
		if (message.type === "_get_tools_metadata") return { tools: [] };
		this.scopes.push(currentSessionScope()?.sessionId);
		if (this.blocked) throw new Error("Editor blocked");
		if (message.type === "list_resources") {
			const resources = [{ uri: builtin, name: "Project" }];
			if (this.legacy) return { resources };
			resources.push({ uri: summary, name: "Summary" }, { uri: catalog, name: "Duplicate" });
			const extra = { name: "GameObject", uriTemplate: "unity://scene/gameobject/{instanceId}" };
			if (this.graphics) return {
				resources: [...resources, { name: "Volumes", uri: "unity://scene/volumes" }],
				resourceTemplates: [extra, { name: "Prefab", uriTemplate: "unity://project/prefab/{guid}" },
					{ name: "Compact", uriTemplate: "unity://project/prefab/{guid}/hierarchy/compact" }],
			};
			return { resources, resourceTemplates: this.builtins ? [template, extra] : [template] };
		}
		if (message.type === "resource_versions") {
			return { versions: (message.uris as string[]).map(uri => [summary, item, builtin].includes(uri) ? this.revision : null) };
		}
		if (message.type === "read_resource") {
			this.reads.push(message.uri);
			return this.reply ?? { uri: message.uri, text: message.uri === item ? "42" : "summary", mimeType: "text/plain" };
		}
		throw new Error("Unexpected bridge call");
	}
}

async function exercise(disabled: string, run: (client: Client, bridge: ResourceBridge) => Promise<void>) {
	const bridge = new ResourceBridge({ host: "127.0.0.1", port: 1 });
	const core = createUnityMcpCore({ bridge, version: "test", disabledTools: parseDisabledUnityTools(disabled), log: () => {} });
	core.attachBridgeEvents();
	const session = core.createSession({ id: "resource-session", rootsOnInitialize: false });
	const [clientSide, serverSide] = InMemoryTransport.createLinkedPair();
	const client = new Client({ name: "resource-test", version: "1" });
	try {
		await session.server.connect(serverSide);
		await client.connect(clientSide);
		await run(client, bridge);
	} finally {
		await client.close();
		core.dispose();
	}
}

test("unity_call packs only approved successful rows and rejects invalid flags before dispatch", () =>
	exercise("", async (client, bridge) => {
		const rows = Array.from({length: 50}, (_, index) => ({ index, objectName: "Tile", activeSelf: true }));
		let calls = 0;
		bridge.callTool = async (tool, args = {}) => {
			calls++;
			assert.equal(tool, "scene_query");
			assert.equal(Object.hasOwn(args, "compactRows"), false);
			return { rows };
		};
		const request = (compactRows?: unknown) => client.callTool({
			name: "unity_call", arguments: { tool: "scene_query", params: {}, compactRows }
		});
		const invalid = await request("yes");
		assert.ok(invalid.isError);
		assert.equal(calls,0);
		const full = await request();
		const packed = await request(true);
		assert.equal(calls,2);
		function read(content: unknown) {
			return JSON.parse((content as Array<{text:string}>)[0].text);
		}
		assert.deepEqual(read(full.content).rows,rows);
		const decoded = read(packed.content);
		assert.deepEqual(decoded.tables,[{ path:["rows"],columns:["index","objectName","activeSelf"] }]);
		assert.deepEqual(decoded.data.rows[1],[1,"Tile",true]);
		bridge.callTool = async () => ({ error:"fixture failure", rows });
		const rejected = await request(true);
		assert.ok(rejected.isError);
		assert.equal(read(rejected.content).format,undefined);
	}));

test("MCP lists and reads static and template resources in the requesting session", () => exercise("", async (client, bridge) => {
	assert.deepEqual((await client.listResources()).resources.map(r => r.uri), [catalog, instances, builtin, summary]);
	assert.deepEqual((await client.listResourceTemplates()).resourceTemplates, [template]);
	for (const [uri, text] of [[summary, "summary"], [item, "42"]]) {
		assert.deepEqual((await client.readResource({ uri })).contents, [{ uri, text, mimeType: "text/plain" }]);
	}
	assert.deepEqual(bridge.scopes, Array(4).fill("resource-session"));
	await assert.rejects(client.readResource({ uri: item + "x".repeat(512) }), /512/);
	assert.deepEqual(bridge.reads, [summary, item]);
}));

test("disabled project resources are absent and refused before dispatch", () => exercise("project_resources", async (client, bridge) => {
	assert.deepEqual((await client.listResources()).resources.map(r => r.uri), [catalog, instances, builtin]);
	assert.deepEqual((await client.listResourceTemplates()).resourceTemplates, []);
	for (const uri of [summary, item]) await assert.rejects(client.readResource({ uri }), /disabled/);
	await client.readResource({ uri: builtin });
	assert.deepEqual(bridge.reads, [builtin]);
}));

test("custom reads reject a different resource or too many UTF-8 bytes from the Editor", () => exercise("", async (client, bridge) => {
	bridge.reply = { uri: summary, text: "other", mimeType: "text/plain" };
	await assert.rejects(client.readResource({ uri: item }), /Invalid or oversized/);
	bridge.reply = { uri: item, text: "é".repeat(131073), mimeType: "text/plain" };
	await assert.rejects(client.readResource({ uri: item }), /Invalid or oversized/);
}));

test("reload invalidation and older, blocked or disconnected Editors leave no stale templates", () => exercise("", async (client, bridge) => {
	assert.deepEqual((await client.listResourceTemplates()).resourceTemplates, [template]);
	const changed = new Promise<void>(resolve => client.setNotificationHandler(ResourceListChangedNotificationSchema, () => resolve()));
	bridge.legacy = true;
	bridge.emit("message", { type: "tools_changed" });
	await changed;
	assert.deepEqual((await client.listResourceTemplates()).resourceTemplates, []);
	assert.deepEqual((await client.listResources()).resources.map(r => r.uri), [catalog, instances, builtin]);
	bridge.blocked = true;
	await assert.rejects(client.readResource({ uri: item }), /Editor blocked/);
	for (const online of [true, false]) {
		bridge.online = online;
		assert.deepEqual((await client.listResourceTemplates()).resourceTemplates, []);
		assert.deepEqual((await client.listResources()).resources.map(r => r.uri), [catalog, instances]);
	}
}));

test("project binary resources validate decoded size, canonical base64 and exclusive representation", () => exercise("", async (client, bridge) => {
	const blob = Buffer.alloc(256 * 1024, 66).toString("base64");
	const content = { uri: summary, mimeType: "application/octet-stream", blob };
	bridge.reply = content;
	assert.deepEqual((await client.readResource({ uri: summary })).contents, [content]);
	for (const bad of [{ ...content, text: "" }, { ...content, blob: "AA==" + "\n" },
		{ ...content, blob: Buffer.alloc(256 * 1024 + 1).toString("base64") }, { ...content, mimeType: "text/plain\n" },
		{ ...content, blob: "AB==" }, { ...content, uri: item }]) {
		bridge.reply = bad;
		await assert.rejects(client.readResource({ uri: summary }), /Invalid or oversized/);
	}
}));

test("MCP subscribes to a concrete route, notifies on revision changes and never reads the provider", () => exercise("", async (client, bridge) => {
	assert.equal(client.getServerCapabilities()?.resources?.subscribe, true);
	const update = new Promise<string>(resolve => {
		client.setNotificationHandler(ResourceUpdatedNotificationSchema, notification => resolve(notification.params.uri));
	});
	await client.subscribeResource({ uri: item });
	await client.subscribeResource({ uri: item });
	await assert.rejects(client.subscribeResource({ uri: template.uriTemplate }), /unsubscribable/);
	await assert.rejects(client.subscribeResource({ uri: catalog }), /concrete/);
	bridge.revision = "2";
	const timer = setTimeout(() => {}, 4000);
	try {
		assert.equal(await Promise.race([update, delay(3600, "expired", { ref: false })]), item);
	} finally { clearTimeout(timer); }
	await client.unsubscribeResource({ uri: item });
	assert.deepEqual(bridge.reads, []);
	assert.ok(bridge.scopes.every(s => s === "resource-session"));
}));

test("resource subscriptions respect project denylist while built-in templates remain available", () =>
	exercise("project_resources", async (client, bridge) => {
		await assert.rejects(client.subscribeResource({ uri: item }), /disabled/);
		assert.deepEqual(bridge.scopes, []);
		bridge.builtins = true;
		assert.deepEqual((await client.listResourceTemplates()).resourceTemplates.map(t => t.uriTemplate),
			["unity://scene/gameobject/{instanceId}"]);
		await client.subscribeResource({ uri: builtin });
		await client.unsubscribeResource({ uri: builtin });
	}));

test("resource lists, reads and subscriptions respect rendering, menu and prefab controls", () =>
	exercise("manage_rendering,manage_prefab,execute_menu_item", async (client, bridge) => {
		bridge.graphics = true;
		assert.deepEqual((await client.listResourceTemplates()).resourceTemplates.map(t => t.name), ["GameObject"]);
		assert.ok(!(await client.listResources()).resources.some(r => r.uri === "unity://scene/volumes"));
		const calls = bridge.scopes.length;
		for (const uri of ["unity://scene/volumes", "unity://pipeline/renderer-features", "unity://rendering/stats",
			"unity://editor/menu-items", "unity://editor/menu-items/2", "unity://project/prefab/" + "a".repeat(32) + "/hierarchy",
			"unity://project/prefab/" + "a".repeat(32) + "/hierarchy/compact"]) {
			await assert.rejects(client.readResource({ uri }), /disabled/);
			await assert.rejects(client.subscribeResource({ uri }), /disabled/);
		}
		assert.equal(bridge.scopes.length, calls);
	}));

test("disabled inventory and field readers are refused before dispatch", () =>
	exercise("editor_peers,scene_query,run_tests", async (client, bridge) => {
		assert.ok(!(await client.listResources()).resources.some(r => r.uri === instances));
		const calls=bridge.scopes.length;
		for (const uri of [instances,"unity://tests/editmode","unity://tests/playmode/0","unity://scene/component/18/1"]) {
			await assert.rejects(client.readResource({uri}),/disabled/);
			await assert.rejects(client.subscribeResource({uri}),/disabled/);
		}
		assert.equal(bridge.scopes.length,calls);
	}));

test("subscription batches stay per project and session and skip offline or overlapping polls", async () => {
	const updates: string[] = [];
	const requests: string[][] = [];
	let release: () => void = () => {};
	let hold = false;
	let version = 1;
	const fake = {
		isConnected: true, scopeReleasedHold: null, scopeProject: "/A",
		async send(request: Record<string, unknown>) {
			const batch = request.uris as string[];
			requests.push(batch);
			if (hold) await new Promise<void>(resolve => { release = resolve; });
			return { versions: batch.map(() => String(version)) };
		},
	};
	const a = new ResourceSubscriptions(fake, () => false, async uri => { updates.push("a:" + uri); }, 60000);
	const b = new ResourceSubscriptions(fake, () => false, async uri => { updates.push("b:" + uri); }, 60000);
	try {
		await a.subscribe(summary);
		await a.subscribe(item);
		await b.subscribe(item);
		await a.refresh();
		assert.deepEqual(requests.at(-1), [summary, item]);
		assert.deepEqual(updates, []);
		fake.isConnected = false;
		version++;
		await a.refresh();
		assert.equal(requests.length, 4);
		fake.isConnected = true;
		hold = true;
		const pending = a.refresh();
		await a.refresh();
		assert.equal(requests.length, 5);
		a.unsubscribe(summary);
		release();
		await pending;
		assert.deepEqual(updates, ["a:" + item]);
		hold = false;
		await b.refresh();
		assert.deepEqual(updates, ["a:" + item, "b:" + item]);
		fake.scopeProject = "/B";
		await a.refresh();
		await b.refresh();
		assert.equal(requests.length, 6);
		for (let i = 0; i < 32; i++) await a.subscribe(item + i);
		await assert.rejects(a.subscribe(summary), /32/);
		a.dispose();
		await a.refresh();
		assert.equal(requests.length, 38);
	} finally {
		a.dispose();
		b.dispose();
	}
});
