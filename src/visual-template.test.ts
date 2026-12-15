import "./test-temp.js";
import assert from "node:assert/strict";
import test from "node:test";
import { PNG } from "pngjs";
import { locateTemplate, prepareTemplate, visualTemplate, type TemplateCheck } from "./visual-template.js";

const check = { path: "Playtests/badge.png" };
const search = (frame: PNG, ref: PNG, args: Partial<TemplateCheck> = {}) =>
	locateTemplate(frame, prepareTemplate(ref, { ...check, ...args }), () => {});

function stamp(frame: PNG, x0: number, y0: number, scale = 1) {
	for (let y = 0; y < 8 * scale; y++) for (let x = 0; x < 8 * scale; x++) {
		const i = Math.floor(y / scale) * 8 + Math.floor(x / scale);
		frame.data.writeUInt32BE((i * 13 + Math.floor(i / 8) * 7) % 17 < 6 ? 0xf0faffff : 0x160827ff,
			4 * ((y0 + y) * frame.width + x0 + x));
	}
	return frame;
}
const badge = () => stamp(new PNG({ width: 8, height: 8 }), 0, 0);

test("exact search finds a moved, scaled crop at the very last offset and reports frame coordinates", () => {
	const source = stamp(new PNG({ width: 32, height: 16 }), 8, 8);
	const frame = stamp(new PNG({ width: 72, height: 48 }), 56, 32, 2);
	const result = search(frame, source, { crop: [0.25, 0.5, 0.25, 0.5], region: [0.5, 0.5, 0.5, 0.5],
		scales: [1, 2, 2.001], filter: "nearest", threshold: 1 });
	assert.equal(result.status, "matched");
	if (result.status !== "matched") return;
	assert.deepEqual(result.matches, [{ x: 56, y: 32, width: 16, height: 16, scale: 2, score: 1, center: [64/72, 40/48] }]);
	assert.equal(result.searchedScales, 2);
});

test("repeated badges are ambiguous until scoped and a negative assertion checks the same region", () => {
	const frame = stamp(stamp(new PNG({ width: 64, height: 32 }), 0, 0), 55, 24);
	const ref = badge();
	assert.equal(search(frame, ref).status, "ambiguous");
	assert.equal(search(frame, ref, { region: [0.5, 0, 0.5, 1] }).status, "matched");
	assert.equal(search(frame, ref, { expect: "absent" }).status, "mismatch");
	assert.equal(search(frame, ref, { expect: "absent", region: [0.25, 0, 0.5, 1] }).status, "matched");
	assert.equal(search(frame, ref, { expect: "absent", region: [0, 0, 0.1, 1] }).status, "inconclusive");
});

test("transparent reference pixels are masked and differences outside probes still matter", () => {
	const frame = badge(), ref = badge();
	frame.data.writeUInt32BE(0xff0000ff, 0);
	assert.equal(search(frame, ref, { threshold: 1 }).status, "mismatch");
	ref.data[3] = 0;
	assert.equal(search(frame, ref, { threshold: 1 }).status, "matched");
	frame.data[8]++;
	assert.equal(search(frame, ref, { threshold: 1 }).status, "mismatch");
	assert.equal(search(frame, ref).status, "matched");
});

test("bilinear expansion matches a smooth two-tone edge across adjacent offsets only once", () => {
	const ref = new PNG({width: 8, height: 8}), frame = new PNG({width: 16, height: 20});
	for (let i = 0; i < 64; i++) ref.data.writeUInt32BE(i % 8 < 4 ? 255 : 0xffffffff, i * 4);
	for (let i = 0; i < 320; i++) {
		const x = i % 16;
		frame.data.writeUInt32BE(x < 7 ? 255 : x === 7 ? 0x404040ff : x === 8 ? 0xbfbfbfff : 0xffffffff, i * 4);
	}
	assert.equal(search(frame, ref, { scales: [2], threshold: 1 }).status, "matched");
	assert.equal(search(frame, ref, { scales: [2], threshold: 1, filter: "nearest" }).status, "mismatch");
});

test("reject malformed settings, featureless or undersized templates before playback", () => {
	for (const bad of [{ crop: [0, 0.7, 1, 0.4] }, { scales: [] }, { scales: [5] }, { threshold: 0.1 },
		{ region: [0, 0, 0, 1] }, { filter: "bogus" }, { action: "click" }, { path: "a.jpg" }])
		assert.equal(visualTemplate.safeParse({ ...check, ...bad }).success, false);
	const flat = new PNG({ width: 40, height: 24 });
	assert.throws(() => prepareTemplate(flat, check), /opaque/);
	flat.data.fill(255);
	assert.throws(() => prepareTemplate(flat, check), /distinctive/);
	assert.throws(() => prepareTemplate(badge(), { ...check, scales: [0.25] }), /edges/);
});

test("an interrupted or crowded scan cannot establish absence", () => {
	const frame = new PNG({ width: 128, height: 128 });
	for (let y = 0; y < 128; y++) for (let x = 0; x < 128; x++)
		frame.data.writeUInt32BE((x + y) % 2 ? 255 : 0xffffffff, (y * 128 + x) * 4);
	const args = { ...check, expect: "absent" as const, crop: [0, 0, 0.0625, 0.0625] };
	const prepared = prepareTemplate(frame, args);
	assert.throws(() => locateTemplate(frame, prepared, () => { throw new Error("cancel"); }), /cancel/);
	assert.equal(locateTemplate(frame, prepared, () => {}).status, "inconclusive");
});
