import "./test-temp.js";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { deflateSync } from "node:zlib";
import test from "node:test";
import { runDesignImport } from "./design-import.js";
import type { Obj } from "./player-scenario.js";

const example = JSON.parse(readFileSync("examples/design-sync/figma.json", "utf8"));
const frame = example.figma.nodes["42:1"].document;
const button = frame.children[0];
const label = button.children[0];
const convert = (args: Obj) => runDesignImport(args);
function rejects(args: Obj) {
	const result = convert(args);
	assert.equal(result.success, false);
	assert.equal(result.readyForPreview, false);
	assert.ok(result.error);
	assert.ok(!("design" in result));
}

test("Figma nodes example preserves IDs, hierarchy, offsets and explicit button semantics", () => {
	const result = convert(example);
	assert.equal(result.success, true);
	assert.equal(result.readyForPreview, true);
	assert.match(JSON.stringify(result.warnings), /typography/);
	assert.deepEqual(result.design, { layers: [
		{ key: "42:1", name: "Menu", kind: "frame", x: 0, y: 0, width: 384, height: 200 },
		{ key: "42:2", name: "Resume", parent: "42:1", kind: "button", x: 32, y: 96, width: 320, height: 72, color: "#80CCB3FF" },
		{ key: "42:3", name: "Caption", parent: "42:2", kind: "text", x: 4, y: 2, width: 312, height: 68, color: "#000000FF", text: "Continue", fontSize: 24 },
	] });
});

test("direct frame composes leaf alpha and does not infer a button", () => {
	const leaf = { ...button, children: undefined, type: "RECTANGLE", opacity: 0.5,
		fills: [{ visible: false }, { ...button.fills[0], opacity: 0.5 }] };
	const result = convert({ figma: { ...frame, children: [leaf] } });
	const layer = (result.design as { layers: Obj[] }).layers[1];
	assert.equal(layer.color, "#80CCB340");
	assert.equal(layer.kind, "image");
});

test("node selection is exact and never uses an inherited key or another document", () => {
	const figma = { nodes: { ...example.figma.nodes, missing: null, wrong: { document: frame } } };
	for (const nodeId of [undefined, "missing", "wrong", "constructor"]) rejects({ figma, nodeId });
	assert.deepEqual(convert({ figma, nodeId: frame.id }), convert({ figma: frame }));
	for (const buttonIds of [["missing"], [label.id], [frame.id], [button.id, button.id]]) rejects({ figma: frame, buttonIds });
	rejects({ figma: frame, path: "../file" });
});

test("unsupported geometry, paint and text never leak a partial handoff", () => {
	for (const change of [
		{ type: "VECTOR" }, { name: "a/b" }, { id: frame.id }, { visible: false }, { opacity: 0.3 },
		{ cornerRadius: 2 }, { effects: [{}] }, { strokes: [{}] }, { isMask: true }, { rotation: 1 },
		{ relativeTransform: [[-1, 0, 0], [0, 1, 0]] }, { layoutMode: "VERTICAL" },
		{ fills: [{ type: "IMAGE" }] }, { fills: [...button.fills, ...button.fills] },
		{ children: [{ ...label, style: { fontSize: 24.5 } }] }, { children: [{ ...label, characterStyleOverrides: [1] }] },
		{ children: [{ ...label, absoluteBoundingBox: { ...label.absoluteBoundingBox, x: -300 } }] },
		{ absoluteBoundingBox: { ...button.absoluteBoundingBox, width: 0 } },
	]) rejects({ figma: { ...frame, children: [{ ...button, ...change }] } });
	rejects({ figma: { ...frame, children: [button, { ...button, id: "99" }] } });
});

test("limits the entire subtree and the request, including metadata", () => {
	const children = Array.from({ length: 63 }, (_, i) => ({ ...label, id: String(i), name: String(i) }));
	assert.equal(convert({ figma: { ...frame, children } }).success, true);
	rejects({ figma: { ...frame, children: [{ ...button, children }] } });
	rejects({ figma: { ...frame, metadata: "x".repeat(262144) } });
});

function layers(args: Obj) {
	const result = convert(args);
	assert.equal(result.success, true, JSON.stringify(result));
	return (result.design as { layers: Obj[] }).layers;
}

test("stretch root, edge pins, centers and proportional constraints preserve the export at reference size", () => {
	for (const [horizontal, vertical, expected] of [
		["LEFT_RIGHT", "BOTTOM", [0, 1, 1, 1]], ["CENTER", "TOP_BOTTOM", [0.5, 0, 0.5, 1]],
		["RIGHT", "CENTER", [1, .5, 1, .5]], ["SCALE", "SCALE", [32 / 384, 96 / 200, 352 / 384, 168 / 200]],
	]) {
		const figma = { ...frame, children: [{ ...button, constraints: { horizontal, vertical } }] };
		const [root, child] = layers({ figma, rootSizing: "stretch" });
		assert.deepEqual(root.anchors, [0, 0, 1, 1]);
		assert.deepEqual(child.anchors, expected);
		assert.equal(child.x, 32);
	}
});

test("padded column and row resize a translated caption between two icons", () => {
	const box = (x: number, y: number, width: number, height: number) => ({ x, y, width, height });
	const icon = (x: number) => ({ id: String(x), name: String(x), type: "RECTANGLE", fills: button.fills,
		absoluteBoundingBox: box(x, 32, 32, 32) });
	const text = { ...label, characters: "Das zuletzt gespeicherte Abenteuer fortsetzen", layoutGrow: 1,
		layoutAlign: "STRETCH", absoluteBoundingBox: box(64, 16, 372, 64) };
	const row = { ...button, layoutMode: "HORIZONTAL", layoutSizingHorizontal: "FILL", itemSpacing: 16,
		counterAxisAlignItems: "CENTER", absoluteBoundingBox: box(16, 16, 468, 64), children: [icon(16), text, icon(452)] };
	const figma = { ...frame, absoluteBoundingBox: box(0, 0, 500, 300), children: [row],
		layoutMode: "VERTICAL", paddingLeft: 16, paddingRight: 16, paddingTop: 16 };
	const [root, bar, left, caption, right] = layers({ figma, rootSizing: "stretchX" });
	assert.deepEqual(root.anchors, [0, 0, 1, 0]);
	assert.deepEqual(bar.anchors, [0, 0, 1, 0]);
	assert.deepEqual(left.anchors, [0, .5, 0, .5]);
	assert.deepEqual(caption.anchors, [0, 0, 1, 1]);
	assert.deepEqual(right.anchors, [1, .5, 1, .5]);
	assert.equal(caption.text, text.characters);
	for (const width of [400, 900]) {
		const edges = (layer: Obj) => {
			const [l, , r] = layer.anchors as number[];
			return [Number(layer.x) + l * (width - 500), Number(layer.x) + Number(layer.width) + r * (width - 500)];
		};
		assert.deepEqual(edges(bar), [16, width - 16]);
		assert.equal(edges(caption)[0] - edges(left)[1], 16);
		assert.equal(edges(right)[0] - edges(caption)[1], 16);
		assert.equal(edges(right)[1], width - 32);
	}
	for (const change of [{ layoutWrap: "WRAP" }, { itemSpacing: 10 }, { maxWidth: 100 }, { layoutMode: "GRID" }])
		rejects({ figma: { ...figma, children: [{ ...row, ...change }] } });
});

test("mapped image button requires a precise signed 64-bit sprite identity", () => {
	const sprite = "f".repeat(32) + ":-9223372036854775808";
	const figma = { ...frame, children: [{ ...button, fills: [{ type: "IMAGE", scaleMode: "FIT", imageRef: "logo", opacity: .5 }] }] };
	const args = { figma, buttonIds: [button.id], spriteMap: { logo: sprite } };
	const layer = layers(args)[1];
	assert.equal(layer.sprite, sprite);
	assert.equal(layer.color, "#FFFFFF80");
	assert.equal(layer.kind, "button");
	for (const logo of [sprite + "0", sprite.replace("-", ""), "Assets/logo.png", sprite.slice(0, 33) + "0"])
		rejects({ ...args, spriteMap: { logo } });
	rejects({ figma });
	rejects({ ...args, spriteMap: { logo: sprite, extra: sprite } });
});

test("dynamic Figma export combines a hugging column, nested row, preferred text and flexible button", () => {
	const box = (x: number, y: number, width: number, height: number) => ({ x, y, width, height });
	const common = { paddingLeft: 6, paddingTop: 4, paddingRight: 6, paddingBottom: 4, itemSpacing: 8 };
	const caption = { ...label, absoluteBoundingBox: box(12, 8, 24, 32), layoutSizingHorizontal: "HUG", layoutSizingVertical: "HUG" };
	const action = { ...button, children: [], layoutGrow: 1, absoluteBoundingBox: box(44, 8, 444, 32) };
	const bar = { ...frame, ...common, id: "bar", layoutMode: "HORIZONTAL", layoutSizingHorizontal: "FILL",
		counterAxisSizingMode: "AUTO", counterAxisAlignItems: "CENTER", absoluteBoundingBox: box(6, 4, 488, 40), children: [caption, action] };
	const menu = { ...frame, ...common, layoutMode: "VERTICAL", layoutSizingVertical: "HUG",
		absoluteBoundingBox: box(0, 0, 500, 48), children: [bar] };
	const args = { figma: menu, buttonIds: [action.id], rootSizing: "stretchX", layoutMode: "dynamic" };
	const [root, row, text, btn] = layers(args);
	assert.deepEqual(root.anchors, [0, 0, 1, 0]);
	assert.deepEqual(root.sizing, ["fixed", "hug"]);
	assert.deepEqual(row.flow, { direction: "row", alignment: ["MIN", "CENTER"], padding: [6, 4, 6, 4], spacing: 8 });
	assert.deepEqual(row.sizing, ["fill", "hug"]);
	assert.equal(row.anchors, undefined);
	assert.deepEqual(text.sizing, ["hug", "hug"]);
	assert.deepEqual(btn.sizing, ["fill", "fixed"]);
	assert.equal(btn.kind, "button");
	assert.equal(layers({ ...args, layoutMode: "anchors" })[1].flow, undefined);
	rejects({ ...args, rootSizing: "stretch" });
	for (const change of [{ layoutSizingHorizontal: "HUG" }, { paddingBottom: 4.5 }, { primaryAxisAlignItems: "SPACE_BETWEEN" },
		{ children: [{ ...caption, layoutPositioning: "ABSOLUTE" }, action] }])
		rejects({ ...args, figma: { ...menu, children: [{ ...bar, ...change }] } });
});

// Small complete PSD with an RGB composite, raw planar pixels, a group,
// a hidden layer and a Unicode layer name. Build it without an image codec.
function layeredPsd(blend = "norm", groupBlend = "", divider = "lsct", planes?: [number, Buffer][], effect = false) {
	const cat = (...buffers: Buffer[]) => Buffer.concat(buffers);
	const ascii = (s: string) => Buffer.from(s);
	const long = (n: number) => { const b = Buffer.alloc(4); b.writeUInt32BE(n); return b; };
	const short = (n: number) => { const b = Buffer.alloc(2); b.writeUInt16BE(n); return b; };
	const block = (b: Buffer) => cat(long(b.length), b);
	const tag = (key: string, b: Buffer) => cat(ascii("8BIM" + key), block(b));
	const pixels: Buffer[] = [];
	function layer(id: number, name: string, section = 0, hidden = false) {
		const text = Buffer.from(name, "utf16le").swap16();
		const extra = cat(long(0), long(0), long(0), tag("lyid", long(id)), tag("luni", cat(long(name.length), text)),
			effect && id === 4 ? tag("lfx2", long(0)) : Buffer.alloc(0),
			section ? tag(divider, cat(long(section), ascii(section === 1 ? groupBlend : ""))) : Buffer.alloc(0));
		const rgb: [number, Buffer][] = [0, 1, 2].map(id => [id, cat(short(0), Buffer.alloc(4, id === 0 ? 255 : 0))]);
		const channels = section ? [] : (planes && id === 4 ? planes : rgb).map(([channel, data]) => {
			pixels.push(data);
			return cat(short(channel & 0xffff), long(data.length));
		});
		return cat(section ? Buffer.alloc(16) : cat(long(2), long(1), long(4), long(3)), short(channels.length),
			...channels, ascii("8BIM" + (section ? "norm" : blend)), Buffer.from([section ? 255 : 128, 0, hidden ? 2 : 0, 0]), block(extra));
	}
	const info = cat(short(5), layer(1, "Back"), layer(2, "divider", 3), layer(3, "Hidden", 0, true),
		layer(4, "Menü"), layer(5, "Panel", 1), ...pixels);
	return cat(ascii("8BPS"), short(1), Buffer.alloc(6), short(3), long(4), long(4), short(8), short(3),
		long(0), long(0), block(cat(block(info), long(0))), short(0), Buffer.alloc(48));
}

test("PSD discovers missing mappings, preserves draw order and opacity, and fails closed on malformed records", () => {
	const bytes = layeredPsd(), psdBase64 = bytes.toString("base64");
	const discovery = convert({ psdBase64 });
	assert.equal(discovery.readyForPreview, false);
	assert.equal(discovery.design, undefined);
	assert.deepEqual(discovery.requiredSprites, [
		{ key: "1", name: "Back", width: 2, height: 2 }, { key: "4", name: "Menü", width: 2, height: 2 },
	]);
	const sprite = "a".repeat(32) + ":123";
	const args = { psdBase64, spriteMap: { "1": sprite, "4": sprite }, buttonIds: ["4"] };
	const result = layers(args);
	assert.deepEqual(result.map(l => l.key), ["psd", "1", "5", "4"]);
	assert.deepEqual(result[3], { key: "4", parent: "5", name: "Menü", kind: "button", x: 1, y: 2, width: 2, height: 2,
		sprite, color: "#FFFFFF80" });
	for (const cut of [0, 1, 30, 150, bytes.length - 1]) rejects({ ...args, psdBase64: bytes.subarray(0, cut).toString("base64") });
	rejects({ ...args, psdBase64: psdBase64 + "\n" });
	rejects({ ...args, figma: frame });
	rejects({ ...args, buttonIds: ["3"] });
	rejects({ ...args, psdBase64: layeredPsd("mul ").toString("base64") });
	for (const divider of ["lsct", "lsdk"]) {
		const group = (value: string) => ({ ...args, psdBase64: layeredPsd("norm", value, divider).toString("base64") });
		for (const value of ["8BIMnorm", "8BIMpass", "8BIMpass\0\0\0\0"]) assert.deepEqual(layers(group(value)), result);
		for (const value of ["8BIMmul ", "BAD!norm", "8BIM"]) rejects(group(value));
	}
	const overflow = Buffer.from(bytes);
	overflow.writeUInt32BE(0xffffffff, 38);
	rejects({ ...args, psdBase64: overflow.toString("base64") });
});

test("PSD extraction reconstructs RGBA in document order from raw, PackBits, ZIP and ZIP prediction", () => {
	const bytes = layeredPsd("norm", "", "lsct", [
		[-1, Buffer.from([0, 0, 0, 50, 100, 255])],
		[2, Buffer.concat([Buffer.from([0, 3]), deflateSync(Buffer.from([40, 240, 13, 1]))])],
		[0, Buffer.from([0, 1, 0, 4, 0, 2, 128, 1, 10, 11, 255, 12])],
		[1, Buffer.concat([Buffer.from([0, 2]), deflateSync(Buffer.from([20, 21, 22, 23]))])],
	]);
	const args = { psdBase64: bytes.toString("base64"), extractPixels: true, buttonIds: ["4"] };
	const result = convert(args);
	assert.equal(result.success, true, JSON.stringify(result));
	assert.equal(result.readyForPreview, false);
	assert.equal(result.design, undefined);
	type Handoff = { layers: Obj[]; rasters: { key: string; rgbaBase64: string }[] };
	const handoff = result.spriteImport as Handoff;
	assert.deepEqual(handoff.rasters.map(r => r.key), ["1", "4"]);
	assert.deepEqual(Buffer.from(handoff.rasters[0].rgbaBase64, "base64"), Buffer.from([255, 0, 0, 255, 255, 0, 0, 255, 255, 0, 0, 255, 255, 0, 0, 255]));
	assert.deepEqual(Buffer.from(handoff.rasters[1].rgbaBase64, "base64"),
		Buffer.from([10, 20, 40, 0, 11, 21, 24, 50, 12, 22, 13, 100, 12, 23, 14, 255]));
	assert.equal(handoff.layers[3].kind, "button");
	assert.equal(handoff.layers[3].color, "#FFFFFF80");
	assert.deepEqual(convert(args), result);
	const sprite = "b".repeat(32) + ":21300000";
	const mixed = convert({ ...args, spriteMap: { "4": sprite } }).spriteImport as Handoff;
	assert.deepEqual(mixed.rasters, handoff.rasters.slice(0, 1));
	assert.equal(mixed.layers[3].sprite, sprite);
	const full = { ...args, spriteMap: { "4": sprite, "1": sprite } };
	assert.deepEqual(convert(full), convert({ ...full, extractPixels: false }));
});

test("pixel reconstruction bounds each plane and rejects damaged, masked or oversized artwork without a partial result", () => {
	const raw = Buffer.from([0, 0, 1, 2, 3, 4]);
	const invalid = [
		raw.subarray(0, 5), Buffer.concat([raw, Buffer.alloc(1)]),
		Buffer.from([0, 1, 0, 2, 0, 2, 254, 1, 255, 2]), // run crosses a row
		Buffer.from([0, 1, 0, 1, 0, 2, 128, 255, 2]), // no output in first row
		Buffer.from([0, 1, 0, 2, 0, 2, 1, 1, 255, 2]), // truncated literal
		Buffer.concat([Buffer.from([0, 2]), deflateSync(Buffer.alloc(1024 * 1024))]),
		Buffer.concat([Buffer.from([0, 3]), deflateSync(Buffer.alloc(4)), Buffer.alloc(1)]),
	];
	const files = invalid.map(data => layeredPsd("norm", "", "lsct", [[0, raw], [1, raw], [2, data]]));
	for (const ids of [[0, 1], [1, 1, 2], [0, 1, 2, -2]])
		files.push(layeredPsd("norm", "", "lsct", ids.map(id => [id, raw])));
	files.push(layeredPsd("norm", "", "lsct", undefined, true));
	const big = layeredPsd();
	big.writeUInt32BE(2000, 14);
	big.writeUInt32BE(2000, 18);
	big.writeUInt32BE(2000, 52);
	big.writeUInt32BE(2000, 56);
	big.writeUInt16BE(2, big.length - 50);
	files.push(big);
	for (const file of files) {
		const args = { psdBase64: file.toString("base64"), extractPixels: true };
		rejects(args);
		assert.equal(convert(args).spriteImport, undefined);
	}
	assert.match(String(convert({ psdBase64: big.toString("base64"), extractPixels: true }).error), /655360/);
	rejects({ figma: frame, extractPixels: true });
});
