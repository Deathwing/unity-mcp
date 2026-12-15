import "./test-temp.js";
import assert from "node:assert/strict";
import test from "node:test";
import { assertOutboundFrame, FrameLimitError, InboundFrameBuffer } from "./ndjson-framing.js";

test("frame limits count UTF-8 bytes", () => {
	assert.doesNotThrow(() => assertOutboundFrame("é\n", 2));
	assert.throws(() => assertOutboundFrame("éé\n", 3), FrameLimitError);
});

test("inbound limit rejects complete oversized lines", () => {
	const inbound = new InboundFrameBuffer(3);
	assert.throws(() => inbound.append("éé\n"), FrameLimitError);
});

test("inbound limit rejects an oversized incomplete line", () => {
	const inbound = new InboundFrameBuffer(3);
	inbound.append("é");
	assert.throws(() => inbound.append("é"), FrameLimitError);
});

test("inbound framing returns complete lines and buffers the remainder", () => {
	const inbound = new InboundFrameBuffer(10);
	inbound.append("one");
	assert.deepEqual(inbound.append("\ntwo"), ["one"]);
	assert.deepEqual(inbound.append("-more\nthree\n"), ["two-more", "three"]);
});

test("inbound limit rejects a line assembled across many small chunks", () => {
	const inbound = new InboundFrameBuffer(5);
	inbound.append("ab");
	inbound.append("cd");
	inbound.append("e");
	assert.throws(() => inbound.append("f"), FrameLimitError);
});

test("completed lines release buffered bytes for the next frame", () => {
	const inbound = new InboundFrameBuffer(5);
	inbound.append("abcde");
	assert.deepEqual(inbound.append("\nfghij"), ["abcde"]);
	assert.deepEqual(inbound.append("\n"), ["fghij"]);
});

test("reset drops the buffered partial line", () => {
	const inbound = new InboundFrameBuffer(5);
	inbound.append("abcde");
	inbound.reset();
	assert.deepEqual(inbound.append("xyz\n"), ["xyz"]);
});